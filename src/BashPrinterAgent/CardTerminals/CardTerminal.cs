using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;

namespace BashPrinterAgent.CardTerminals;

/// <summary>How the panel says to reach one card reader. Comes down with every heartbeat.</summary>
public sealed record CardTerminalSettings(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("provider")] string Provider,
    /// <summary>"lan" (the reader's own IP on the shop network) or "serial" (USB, seen as a COM port).</summary>
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("host")] string? Host,
    [property: JsonPropertyName("port")] int? Port,
    [property: JsonPropertyName("serial_port")] string? SerialPort,
    [property: JsonPropertyName("baud_rate")] int? BaudRate)
{
    public string Describe() => Connection == "serial"
        ? $"{SerialPort} @ {BaudRate ?? CardTerminal.DefaultBaudRate}"
        : $"{Host}:{Port ?? CardTerminal.DefaultTcpPort}";
}

public enum CardChargeOutcome
{
    /// <summary>The reader says the card was charged the amount asked.</summary>
    Approved,
    /// <summary>The reader answered, and the answer is no (wrong PIN, no balance, cancelled on the reader).</summary>
    Declined,
    /// <summary>No answer we can trust: unreachable, timed out, garbled.</summary>
    Failed,
}

public sealed record CardChargeResult(
    CardChargeOutcome Outcome,
    string? ResponseCode,
    long? Amount,
    string? RawResponse,
    string? Error);

/// <summary>
/// Puts an amount on a card reader and waits for the customer.
///
/// One request, one answer, then the connection closes. The wait is long on purpose: the
/// answer only comes once the customer has put their card in and typed a PIN.
/// </summary>
public static class CardTerminal
{
    /// <summary>The port the reference Behpardakht client uses on the reader's LAN address.</summary>
    public const int DefaultTcpPort = 1024;
    public const int DefaultBaudRate = 115200;

    public static IReadOnlyList<string> SerialPorts()
    {
        try
        {
            return System.IO.Ports.SerialPort.GetPortNames().Distinct().OrderBy(p => p).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static async Task<CardChargeResult> ChargeAsync(
        CardTerminalSettings terminal,
        long amountRial,
        long reference,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!string.Equals(terminal.Provider, "behpardakht", StringComparison.OrdinalIgnoreCase))
            return Failed($"Unsupported card reader provider \"{terminal.Provider}\".");

        byte[] request;
        try
        {
            request = BehpardakhtPacket.BuildSale(amountRial, reference);
        }
        catch (Exception ex)
        {
            return Failed(ex.Message);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        byte[] frame;
        try
        {
            frame = terminal.Connection == "serial"
                ? await ExchangeSerialAsync(terminal, request, deadline.Token)
                : await ExchangeTcpAsync(terminal, request, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed($"No answer from the card reader within {timeout.TotalSeconds:0}s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(ex.Message);
        }

        var response = BehpardakhtPacket.Parse(frame);

        if (response.Status is null)
            return new CardChargeResult(CardChargeOutcome.Failed, null, response.Amount, response.RawHex,
                "The card reader's answer had no status field.");

        var code = response.Status.Value.ToString();

        if (response.Status != 0)
            return new CardChargeResult(CardChargeOutcome.Declined, code, response.Amount, response.RawHex,
                $"Card reader declined (code {code}).");

        // Like the reference client, a success only counts with the amount echoed back: without
        // it nothing says what the card was charged.
        if (response.Amount is not { } charged)
            return new CardChargeResult(CardChargeOutcome.Failed, code, null, response.RawHex,
                "Card reader reported success without an amount.");

        // A success for a different amount is not a success for this order.
        if (charged != amountRial)
            return new CardChargeResult(CardChargeOutcome.Failed, code, charged, response.RawHex,
                $"Card reader reported {charged} rials, expected {amountRial}.");

        return new CardChargeResult(CardChargeOutcome.Approved, code, charged, response.RawHex, null);
    }

    private static async Task<byte[]> ExchangeTcpAsync(CardTerminalSettings terminal, byte[] request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(terminal.Host))
            throw new InvalidOperationException("The card reader has no IP address set in the panel.");

        using var client = new TcpClient { NoDelay = true };

        // Connecting gets a short leash of its own: a reader that is off should fail in
        // seconds, not after the customer's full two minutes.
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await client.ConnectAsync(terminal.Host, terminal.Port ?? DefaultTcpPort, connect.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"Could not reach the card reader at {terminal.Describe()}.");
            }
        }

        var stream = client.GetStream();
        await stream.WriteAsync(request, ct);
        await stream.FlushAsync(ct);

        return await ReadFrameAsync(stream, null, ct);
    }

    private static async Task<byte[]> ExchangeSerialAsync(CardTerminalSettings terminal, byte[] request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(terminal.SerialPort))
            throw new InvalidOperationException("The card reader has no COM port set in the panel.");

        using var port = new SerialPort(terminal.SerialPort, terminal.BaudRate ?? DefaultBaudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
        };

        port.Open();

        // Async reads on a COM port do not honour cancellation on Windows; closing the port does.
        using var closeOnCancel = ct.Register(() =>
        {
            try { port.Close(); } catch { /* already closed */ }
        });

        var stream = port.BaseStream;
        await stream.WriteAsync(request, ct);
        await stream.FlushAsync(ct);

        try
        {
            return await ReadFrameAsync(stream, port, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// Read one answer: four length digits, that many bytes, two CRC bytes. If the first four
    /// bytes are not digits the reader is speaking something else; whatever arrives until the
    /// line goes quiet is returned so it can at least be logged.
    /// </summary>
    /// <param name="serial">The COM port behind <paramref name="stream"/>, if it is one.</param>
    private static async Task<byte[]> ReadFrameAsync(Stream stream, SerialPort? serial, CancellationToken ct)
    {
        var header = await ReadExactlyAsync(stream, 4, ct);
        var headerText = Encoding.ASCII.GetString(header);

        if (!int.TryParse(headerText, out var length) || headerText.Any(c => !char.IsAsciiDigit(c)))
        {
            var quiet = TimeSpan.FromMilliseconds(500);
            var rest = serial is null
                ? await ReadUntilQuietAsync(stream, quiet, ct)
                : await ReadSerialUntilQuietAsync(serial, quiet, ct);
            return header.Concat(rest).ToArray();
        }

        var body = await ReadExactlyAsync(stream, length + 2, ct);
        return header.Concat(body).ToArray();
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;

        while (read < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct);
            if (n == 0)
                throw new IOException("The card reader closed the connection before answering.");
            read += n;
        }

        return buffer;
    }

    private static async Task<byte[]> ReadUntilQuietAsync(Stream stream, TimeSpan quiet, CancellationToken ct)
    {
        var collected = new List<byte>();
        var buffer = new byte[512];

        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(quiet);

            int n;
            try
            {
                n = await stream.ReadAsync(buffer, idle.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return collected.ToArray();
            }

            if (n == 0)
                return collected.ToArray();

            collected.AddRange(buffer.AsSpan(0, n).ToArray());
        }
    }

    /// <summary>
    /// The same quiet-line read for a COM port. A pending read on a serial stream ignores
    /// cancellation on Windows, so instead of reading and waiting to be interrupted, this only
    /// reads what <see cref="SerialPort.BytesToRead"/> says has already arrived.
    /// </summary>
    private static async Task<byte[]> ReadSerialUntilQuietAsync(SerialPort port, TimeSpan quiet, CancellationToken ct)
    {
        var collected = new List<byte>();
        var lastByteAt = DateTime.UtcNow;

        while (DateTime.UtcNow - lastByteAt < quiet)
        {
            ct.ThrowIfCancellationRequested();

            var available = port.BytesToRead;
            if (available > 0)
            {
                var buffer = new byte[available];
                var n = port.Read(buffer, 0, available);
                collected.AddRange(buffer.AsSpan(0, n).ToArray());
                lastByteAt = DateTime.UtcNow;
                continue;
            }

            await Task.Delay(50, ct);
        }

        return collected.ToArray();
    }

    private static CardChargeResult Failed(string error) =>
        new(CardChargeOutcome.Failed, null, null, null, error);
}
