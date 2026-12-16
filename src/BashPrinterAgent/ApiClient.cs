using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using BashPrinterAgent.CardTerminals;

namespace BashPrinterAgent;

public sealed record PrintCopy(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("delay_after_ms")] int DelayAfterMs,
    [property: JsonPropertyName("image_url")] string ImageUrl);

public sealed record PrintJob(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("order_id")] long? OrderId,
    [property: JsonPropertyName("printer")] string Printer,
    [property: JsonPropertyName("copies")] List<PrintCopy> Copies);

public sealed record HeartbeatResult(
    [property: JsonPropertyName("selected_printer")] string? SelectedPrinter,
    [property: JsonPropertyName("selected_printers")] List<string>? SelectedPrinters,
    [property: JsonPropertyName("poll_interval_ms")] int PollIntervalMs,
    [property: JsonPropertyName("receipt_width_dots")] int ReceiptWidthDots,
    [property: JsonPropertyName("card_terminals")] List<CardTerminalSettings>? CardTerminals,
    [property: JsonPropertyName("push")] PushSettings? Push);

/// <summary>An amount a cashier sent to one of this PC's card readers.</summary>
public sealed record CardPaymentRequest(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("amount")] long Amount,
    [property: JsonPropertyName("timeout_seconds")] int TimeoutSeconds,
    [property: JsonPropertyName("terminal")] CardTerminalSettings Terminal);

/// <summary>
/// How this program talks to the outside world: outbound HTTPS, nothing listening. (The push
/// socket in PushClient is outbound too.) A till on a shop network has no port to forward and
/// no certificate to manage that way.
/// </summary>
public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http;

    public ApiClient(AgentConfig config)
    {
        _http = new HttpClient { BaseAddress = new Uri(config.ApiBaseUrl + "/") };
        _http.DefaultRequestHeaders.Add("X-Print-Agent-Key", config.AgentKey);
        _http.DefaultRequestHeaders.Add("Accept", "application/json");
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private sealed record Envelope<T>([property: JsonPropertyName("data")] T? Data);

    /// <summary>
    /// Announce the machine and its printers, and learn which one receipts go to. This is
    /// also what keeps the connection light in the POS lit.
    /// </summary>
    public async Task<HeartbeatResult?> HeartbeatAsync(
        IReadOnlyList<string> printers,
        IReadOnlyList<string> serialPorts,
        CancellationToken ct)
    {
        var response = await _http.PostAsJsonAsync("api/v1/print-agent/heartbeat", new
        {
            machine_name = Environment.MachineName,
            app_version = Program.Version,
            printers,
            // So the panel can offer the COM port a USB card reader shows up as.
            serial_ports = serialPorts,
        }, ct);

        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<Envelope<HeartbeatResult>>(cancellationToken: ct);
        return envelope?.Data;
    }

    /// <summary>Claims the next receipt, or null when the queue is empty (204).</summary>
    public async Task<PrintJob?> NextJobAsync(CancellationToken ct)
    {
        var response = await _http.GetAsync("api/v1/print-agent/jobs/next", ct);

        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;

        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<Envelope<PrintJob>>(cancellationToken: ct);
        return envelope?.Data;
    }

    public async Task<byte[]> DownloadCopyAsync(string imageUrl, CancellationToken ct)
    {
        // Absolute, because the server builds it from its own APP_URL.
        var response = await _http.GetAsync(imageUrl, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task CompleteAsync(long jobId, bool ok, string? error, CancellationToken ct)
    {
        var response = await _http.PostAsJsonAsync(
            $"api/v1/print-agent/jobs/{jobId}/complete",
            new { ok, error },
            ct);

        response.EnsureSuccessStatusCode();
    }

    /// <summary>Claims the next amount to put on a card reader, or null when none is waiting.</summary>
    public async Task<CardPaymentRequest?> NextCardPaymentAsync(CancellationToken ct)
    {
        var response = await _http.GetAsync("api/v1/print-agent/card-payments/next", ct);

        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;

        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<Envelope<CardPaymentRequest>>(cancellationToken: ct);
        return envelope?.Data;
    }

    public async Task CompleteCardPaymentAsync(long paymentId, CardChargeResult result, CancellationToken ct)
    {
        var response = await _http.PostAsJsonAsync(
            $"api/v1/print-agent/card-payments/{paymentId}/complete",
            new
            {
                status = result.Outcome switch
                {
                    CardChargeOutcome.Approved => "approved",
                    CardChargeOutcome.Declined => "declined",
                    _ => "failed",
                },
                response_code = result.ResponseCode,
                amount = result.Amount,
                raw_response = result.RawResponse,
                error = result.Error,
            },
            ct);

        response.EnsureSuccessStatusCode();
    }

    private sealed record PushAuth([property: JsonPropertyName("auth")] string? Auth);

    /// <summary>The server's signature that lets this websocket join this PC's own channel.</summary>
    public async Task<string> AuthorizePushAsync(string socketId, string channel, CancellationToken ct)
    {
        var response = await _http.PostAsJsonAsync(
            "api/v1/print-agent/push/auth",
            new { socket_id = socketId, channel_name = channel },
            ct);

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<PushAuth>(cancellationToken: ct);
        return body?.Auth ?? throw new InvalidOperationException("the server sent no channel signature");
    }

    public void Dispose() => _http.Dispose();
}
