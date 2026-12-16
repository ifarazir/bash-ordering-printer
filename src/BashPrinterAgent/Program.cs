using System.Reflection;
using BashPrinterAgent.CardTerminals;

namespace BashPrinterAgent;

public static class Program
{
    /// <summary>
    /// How many card readers the panel assigned to this PC, from the last heartbeat. The card
    /// loop only polls while this is above zero, so a PC with only printers sends nothing extra.
    /// </summary>
    private static volatile int _cardTerminalCount;
    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Contains("--version"))
        {
            Console.WriteLine(Version);
            return 0;
        }

        if (args.Contains("--list-printers"))
        {
            foreach (var name in ReceiptPrinter.InstalledPrinters())
                Console.WriteLine(name);

            return 0;
        }

        if (args.Contains("--list-ports"))
        {
            var ports = CardTerminal.SerialPorts();
            if (ports.Count == 0)
                Console.WriteLine("No COM ports. A USB card reader needs its driver installed to show up here.");
            foreach (var name in ports)
                Console.WriteLine(name);

            return 0;
        }

        if (args.Contains("--self-test"))
            return SelfTest();

        var testCard = Array.IndexOf(args, "--test-card");
        if (testCard >= 0)
            return await TestCardAsync(args.Skip(testCard + 1).ToArray());

        AgentConfig config;
        try
        {
            config = AgentConfig.Load();
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            Console.WriteLine("\nPress any key to close…");
            Console.ReadKey();
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        Log($"Bash printer agent {Version} — {config.ApiBaseUrl}");
        Log("Ctrl+C to stop.");

        using var api = new ApiClient(config);
        var push = new PushClient(api, Log);

        // Two loops, not one: a card payment waits up to a couple of minutes for the customer,
        // and the kitchen ticket for the next order must not wait behind it. The push socket is
        // a third that only wakes the other two.
        await Task.WhenAll(
            RunAsync(api, config, push, cancellation.Token),
            RunCardPaymentsAsync(api, config, push, cancellation.Token),
            push.RunAsync(cancellation.Token));

        Log("Stopped.");
        return 0;
    }

    private static async Task RunAsync(ApiClient api, AgentConfig config, PushClient push, CancellationToken ct)
    {
        var pollInterval = config.PollIntervalMs;
        string? lastReportedState = null;
        var sinceBeat = System.Diagnostics.Stopwatch.StartNew();
        var beaten = false;

        while (!ct.IsCancellationRequested)
        {
            // With push up, the server says when a receipt is waiting, so this loop only needs to
            // run often enough to stay "online" in the panel and to catch a lost message.
            var interval = CurrentInterval(push, pollInterval);

            try
            {
                // A nudge only means "a receipt is waiting": the heartbeat keeps its own pace.
                if (!beaten || sinceBeat.ElapsedMilliseconds >= interval - 250)
                {
                    var beat = await api.HeartbeatAsync(ReceiptPrinter.InstalledPrinters(), CardTerminal.SerialPorts(), ct);
                    beaten = true;
                    sinceBeat.Restart();

                    if (beat is not null && beat.PollIntervalMs >= 500)
                        pollInterval = beat.PollIntervalMs;

                    push.Configure(beat?.Push);
                    var readersBefore = _cardTerminalCount;
                    ReportState(beat, ref lastReportedState);

                    // A reader just assigned should be asked about now, not a slow poll from now.
                    if (_cardTerminalCount != readersBefore)
                        push.CardPayments.Set();
                }

                // Drain the queue before sleeping: one order sends a job to each printer on this
                // PC, and the kitchen copy should not wait a poll interval behind the till's.
                while (!ct.IsCancellationRequested && await api.NextJobAsync(ct) is { } job)
                    await PrintJobAsync(api, config, job, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var state = $"offline — {ex.Message}";
                if (state != lastReportedState)
                {
                    Log(state);
                    lastReportedState = state;
                }
            }

            try
            {
                await push.Jobs.WaitAsync(TimeSpan.FromMilliseconds(CurrentInterval(push, pollInterval)), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>The slow, server-chosen pace while push is connected; the usual one otherwise.</summary>
    private static int CurrentInterval(PushClient push, int pollInterval) =>
        push.IsConnected && push.Settings is { PollIntervalMs: >= 1000 } settings
            ? settings.PollIntervalMs
            : pollInterval;

    private static void ReportState(HeartbeatResult? beat, ref string? lastReportedState)
    {
        var terminals = beat?.CardTerminals ?? new List<CardTerminalSettings>();
        _cardTerminalCount = terminals.Count;

        // Only speak when something changes. A line every three seconds turns the
        // window into noise nobody reads, which is where real errors go to hide.
        // One PC can drive several printers (till + kitchen); older servers send one name.
        var selected = beat?.SelectedPrinters
            ?? (beat?.SelectedPrinter is null ? new List<string>() : new List<string> { beat.SelectedPrinter });
        var state = selected.Count == 0
            ? "connected — no printer on this PC is assigned in the panel yet"
            : $"connected — printing to {string.Join(", ", selected.Select(p => $"\"{p}\""))}";

        if (terminals.Count > 0)
            state += $"; card reader{(terminals.Count > 1 ? "s" : "")}: " +
                string.Join(", ", terminals.Select(t => $"\"{t.Name}\" ({t.Describe()})"));

        if (state != lastReportedState)
        {
            Log(state);
            lastReportedState = state;
        }
    }

    private static async Task PrintJobAsync(ApiClient api, AgentConfig config, PrintJob job, CancellationToken ct)
    {
        Log($"Job #{job.Id}{(job.OrderId is null ? "" : $" (order #{job.OrderId})")} — {job.Copies.Count} copies to \"{job.Printer}\"");

        try
        {
            foreach (var copy in job.Copies)
            {
                var png = await api.DownloadCopyAsync(copy.ImageUrl, ct);
                ReceiptPrinter.Print(job.Printer, png, config.PrinterDpi);
                Log($"  printed {copy.Kind}");

                // The gap the brand asked for between the customer copy and the kitchen
                // one. It rides on the job rather than on this program's config, so the
                // number an operator set in the panel is the number that gets honoured.
                if (copy.DelayAfterMs > 0)
                    await Task.Delay(copy.DelayAfterMs, ct);
            }

            await api.CompleteAsync(job.Id, ok: true, error: null, ct);
            Log($"Job #{job.Id} done");
        }
        catch (Exception ex)
        {
            Log($"Job #{job.Id} failed: {ex.Message}");

            // Reported even when it fails, so the panel shows why rather than leaving the
            // job stuck at "printing" with nobody the wiser.
            try
            {
                await api.CompleteAsync(job.Id, ok: false, error: ex.Message, ct);
            }
            catch (Exception reportFailure)
            {
                Log($"  could not report the failure: {reportFailure.Message}");
            }
        }
    }

    private static async Task RunCardPaymentsAsync(ApiClient api, AgentConfig config, PushClient push, CancellationToken ct)
    {
        string? lastError = null;
        var woken = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Woken means the server (or a change of reader) says to look now: ask even if the
                // last heartbeat has not told us about the reader yet.
                if ((_cardTerminalCount > 0 || woken) && await api.NextCardPaymentAsync(ct) is { } payment)
                {
                    lastError = null;
                    await ChargeAsync(api, config, payment, ct);
                    continue;
                }

                lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The print loop already reports the connection going down; only say
                // something here when the card side fails on its own.
                if (ex.Message != lastError)
                {
                    Log($"card payments: {ex.Message}");
                    lastError = ex.Message;
                }
            }

            try
            {
                // Short on purpose without push: the cashier is standing at the till waiting
                // for the amount to appear on the reader. With push the server wakes this loop
                // at once, and the slow poll only catches a message that got lost.
                var delay = push.IsConnected && push.Settings is { CardPollIntervalMs: >= 1000 } settings
                    ? settings.CardPollIntervalMs
                    : config.CardPollIntervalMs;

                woken = await push.CardPayments.WaitAsync(TimeSpan.FromMilliseconds(delay), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task ChargeAsync(ApiClient api, AgentConfig config, CardPaymentRequest payment, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(payment.TimeoutSeconds > 0 ? payment.TimeoutSeconds : config.CardPaymentTimeoutSeconds);
        Log($"Card payment #{payment.Id} — {payment.Amount:N0} rials to \"{payment.Terminal.Name}\" ({payment.Terminal.Describe()})");

        var result = await CardTerminal.ChargeAsync(payment.Terminal, payment.Amount, payment.Id, timeout, ct);

        Log(result.Outcome switch
        {
            CardChargeOutcome.Approved => $"Card payment #{payment.Id} approved",
            _ => $"Card payment #{payment.Id} {result.Outcome.ToString().ToLowerInvariant()}: {result.Error}",
        });

        // Every answer, approved ones too: Behpardakht does not publish the protocol, so these
        // lines are how a reader that answers differently gets understood.
        if (result.RawResponse is not null)
            Log($"  reader answered: {result.RawResponse}");

        // An approved charge that never reaches the panel leaves a customer who has paid and a
        // cashier who thinks they have not. Worth a few tries before giving up.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await api.CompleteCardPaymentAsync(payment.Id, result, ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < 6)
            {
                Log($"  could not report card payment #{payment.Id} (try {attempt}): {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log($"  gave up reporting card payment #{payment.Id}: {ex.Message}. Outcome was {result.Outcome}.");
                return;
            }
        }
    }

    /// <summary>
    /// --test-card 192.168.1.50[:1024] 10000   or   --test-card COM3[@115200] 10000
    ///
    /// Talks to the reader directly, no panel involved: the first thing to try on site when
    /// the panel says the reader does not answer.
    /// </summary>
    private static async Task<int> TestCardAsync(string[] rest)
    {
        if (rest.Length < 2 || !long.TryParse(rest[1], out var amount) || amount <= 0)
        {
            Console.WriteLine("Usage: BashPrinterAgent.exe --test-card <ip[:port] | COMn[@baud]> <amount in rials>");
            return 2;
        }

        var target = rest[0];
        CardTerminalSettings terminal;

        if (target.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            var parts = target.Split('@');
            terminal = new CardTerminalSettings(0, "test", "behpardakht", "serial", null, null, parts[0],
                parts.Length > 1 && int.TryParse(parts[1], out var baud) ? baud : null);
        }
        else
        {
            var parts = target.Split(':');
            terminal = new CardTerminalSettings(0, "test", "behpardakht", "lan", parts[0],
                parts.Length > 1 && int.TryParse(parts[1], out var port) ? port : null, null, null);
        }

        Log($"Sending {amount:N0} rials to {terminal.Describe()} — complete it on the reader…");
        var result = await CardTerminal.ChargeAsync(terminal, amount, 0, TimeSpan.FromSeconds(120), CancellationToken.None);

        Log($"Outcome: {result.Outcome}");
        if (result.ResponseCode is not null) Log($"Response code: {result.ResponseCode}");
        if (result.Amount is not null) Log($"Amount: {result.Amount:N0}");
        if (result.Error is not null) Log($"Error: {result.Error}");
        if (result.RawResponse is not null) Log($"Raw: {result.RawResponse}");

        return result.Outcome == CardChargeOutcome.Approved ? 0 : 1;
    }

    /// <summary>Checks the frame encoder against a known vector. Needs no device.</summary>
    private static int SelfTest()
    {
        var crcOk = BehpardakhtPacket.Crc16Arc("123456789"u8.ToArray()) == 0xBB3D;
        var frame = Convert.ToHexString(BehpardakhtPacket.BuildSale(120000, 7));
        const string expected = "30303137B003120000B10107A20101A404353236338CF9";
        var frameOk = frame == expected;

        // A made-up approval for the same amount: status "00", amount 120000.
        var body = new byte[] { 0xC0, 0x02, 0x30, 0x30, 0xB0, 0x03, 0x12, 0x00, 0x00 };
        var crc = BehpardakhtPacket.Crc16Arc(body);
        var answer = "0009"u8.ToArray().Concat(body).Append((byte)(crc & 0xFF)).Append((byte)(crc >> 8)).ToArray();
        var parsed = BehpardakhtPacket.Parse(answer);
        var parseOk = parsed is { Status: 0, Amount: 120000, CrcOk: true };

        Console.WriteLine($"crc16/arc   {(crcOk ? "ok" : "FAIL")}");
        Console.WriteLine($"sale frame  {(frameOk ? "ok" : $"FAIL {frame}")}");
        Console.WriteLine($"parse       {(parseOk ? "ok" : $"FAIL {parsed}")}");

        return crcOk && frameOk && parseOk ? 0 : 1;
    }

    private static void Log(string message) =>
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}
