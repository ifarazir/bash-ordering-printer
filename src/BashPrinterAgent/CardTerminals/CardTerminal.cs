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

        return await ReadAnswerAsync(stream, null, ct);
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
            return await ReadAnswerAsync(stream, port, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>How long the line may stay quiet, once the reader has started answering, before
    /// what arrived is taken as the whole answer.</summary>
    private static readonly TimeSpan AnswerQuiet = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Read the reader's answer the way the reference client does: whatever it sends, parsed by
    /// its real size. The four digits in front are only a hint of when it is complete; a reader
    /// whose count is off, or that hangs up straight after answering, still has its answer
    /// read. The wait for the first byte is the long one (the customer at the reader); after
    /// that the answer ends at its declared size, when the reader hangs up, or after a second
    /// of quiet.
    /// </summary>
    /// <param name="serial">The COM port behind <paramref name="stream"/>, if it is one.</param>
    private static async Task<byte[]> ReadAnswerAsync(Stream stream, SerialPort? serial, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var collected = new List<byte>();
        var buffer = new byte[1024];

        int first;
        try
        {
            first = await stream.ReadAsync(buffer, ct);
        }
        catch (IOException) when (serial is null && !ct.IsCancellationRequested)
        {
            first = 0; // reset rather than closed: the same thing to the cashier
        }

        if (first == 0)
            throw new IOException(
                $"The card reader hung up without answering, {(DateTime.UtcNow - started).TotalSeconds:0}s after the amount was sent. " +
                "Check the reader's slip: if it printed a successful payment, record it by hand.");
        collected.AddRange(buffer.AsSpan(0, first).ToArray());

        while (!Complete(collected))
        {
            var more = serial is null
                ? await ReadMoreAsync(stream, buffer, ct)
                : await ReadSerialMoreAsync(serial, ct);
            if (more.Length == 0)
                break;
            collected.AddRange(more);
        }

        return collected.ToArray();
    }

    /// <summary>The declared size has arrived: four ASCII digits, that many bytes, two CRC bytes.</summary>
    private static bool Complete(List<byte> received)
    {
        if (received.Count < 4)
            return false;

        var header = Encoding.ASCII.GetString(received.GetRange(0, 4).ToArray());
        return header.All(char.IsAsciiDigit) && received.Count >= 4 + int.Parse(header) + 2;
    }

    /// <summary>The next bytes off a TCP stream, or none once it is closed or quiet.</summary>
    private static async Task<byte[]> ReadMoreAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(AnswerQuiet);

        try
        {
            var n = await stream.ReadAsync(buffer, idle.Token);
            return buffer.AsSpan(0, n).ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Array.Empty<byte>();
        }
        catch (IOException)
        {
            // Hung up mid-answer: what arrived is what there is.
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// The same for a COM port. A pending read on a serial stream ignores cancellation on
    /// Windows, so this only takes what <see cref="SerialPort.BytesToRead"/> says has arrived.
    /// </summary>
    private static async Task<byte[]> ReadSerialMoreAsync(SerialPort port, CancellationToken ct)
    {
        var quietSince = DateTime.UtcNow;

        while (DateTime.UtcNow - quietSince < AnswerQuiet)
        {
            ct.ThrowIfCancellationRequested();

            var available = port.IsOpen ? port.BytesToRead : 0;
            if (available > 0)
            {
                var buffer = new byte[available];
                var n = port.Read(buffer, 0, available);
                return buffer.AsSpan(0, n).ToArray();
            }

            await Task.Delay(50, ct);
        }

        return Array.Empty<byte>();
    }

    private static CardChargeResult Failed(string error) =>
        new(CardChargeOutcome.Failed, null, null, null, error);
}
