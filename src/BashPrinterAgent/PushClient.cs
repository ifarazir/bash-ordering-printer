using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BashPrinterAgent;

/// <summary>Where the server's websocket is, sent with every heartbeat (null while push is off).</summary>
public sealed record PushSettings(
    [property: JsonPropertyName("scheme")] string Scheme,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("app_key")] string AppKey,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("poll_interval_ms")] int PollIntervalMs,
    [property: JsonPropertyName("card_poll_interval_ms")] int CardPollIntervalMs)
{
    public Uri SocketUri(string version) => new(
        $"{(Scheme == "http" ? "ws" : "wss")}://{Host}:{Port}/app/{Uri.EscapeDataString(AppKey)}" +
        $"?protocol=7&client=bash-printer-agent&version={Uri.EscapeDataString(version)}&flash=false");
}

/// <summary>
/// A wake-up call that can also time out. Several signals before anyone waits count as one,
/// which is right here: "go and look" twice is the same as once.
/// </summary>
public sealed class Wakeup
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Set()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already set.
        }
    }

    /// <returns>True when woken, false when the time ran out.</returns>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>
/// Keeps a websocket open to the server's Reverb (Pusher protocol) and wakes the print and card
/// loops the moment something is waiting for this PC.
///
/// It only ever says "ask now": the receipt or the amount is still collected through the normal
/// authenticated API calls. So a lost message costs one poll interval, and a duplicated one costs
/// a poll that finds nothing. While the socket is down the loops poll as fast as they always did.
/// The connection is outbound, like everything else here: still nothing listens on the shop PC.
/// </summary>
public sealed class PushClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    private readonly ApiClient _api;
    private readonly Action<string> _log;
    private volatile PushSettings? _settings;
    private volatile bool _connected;

    public PushClient(ApiClient api, Action<string> log)
    {
        _api = api;
        _log = log;
    }

    /// <summary>Set when a receipt is waiting, and whenever polling speed should be looked at again.</summary>
    public Wakeup Jobs { get; } = new();

    /// <summary>Set when an amount is waiting for a card reader, and on any change of connection.</summary>
    public Wakeup CardPayments { get; } = new();

    public bool IsConnected => _connected;

    public PushSettings? Settings => _settings;

    /// <summary>From each heartbeat. A change of host, key or channel reconnects.</summary>
    public void Configure(PushSettings? settings) => _settings = settings;

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(2);
        string? lastError = null;

        while (!ct.IsCancellationRequested)
        {
            var settings = _settings;
            if (settings is null)
            {
                await DelayAsync(TimeSpan.FromSeconds(5), ct);
                continue;
            }

            var wasConnected = false;

            try
            {
                await SessionAsync(settings, ct);
                lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Once per distinct error: a firewall that blocks the socket all day should not
                // fill the window. Polling carries on regardless.
                if (ex.Message != lastError)
                {
                    _log($"push: {ex.Message} — polling every few seconds instead");
                    lastError = ex.Message;
                }
            }
            finally
            {
                if (_connected)
                {
                    _connected = false;
                    wasConnected = true;
                    _log("push disconnected — polling every few seconds until it is back");
                }

                // The loops may be asleep on the slow interval; make them pick the fast one now.
                Jobs.Set();
                CardPayments.Set();
            }

            // A connection that worked starts over at a short wait; one that keeps failing backs
            // off. The random part keeps every shop PC from reconnecting in the same instant
            // when the server restarts.
            if (wasConnected)
                backoff = TimeSpan.FromSeconds(2);

            await DelayAsync(backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 3000)), ct);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task SessionAsync(PushSettings settings, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();

        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(ConnectTimeout);
            try
            {
                await ws.ConnectAsync(settings.SocketUri(Program.Version), connect.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no answer from {settings.Host}:{settings.Port}");
            }
        }

        // Pusher says how long a quiet connection may stay quiet before the client should ping.
        var activityTimeout = TimeSpan.FromSeconds(120);
        var pingSent = false;
        Task<string?>? pending = null;

        while (!ct.IsCancellationRequested)
        {
            // Not cancelled on timeout: cancelling a receive aborts a ClientWebSocket. The same
            // receive is simply waited on again.
            pending ??= ReceiveAsync(ws, ct);
            var wait = pingSent ? PongTimeout : activityTimeout;

            if (await Task.WhenAny(pending, Task.Delay(wait, ct)) != pending)
            {
                ct.ThrowIfCancellationRequested();

                if (pingSent)
                    throw new TimeoutException("the server stopped answering");

                await SendAsync(ws, new { @event = "pusher:ping", data = new { } }, ct);
                pingSent = true;
                continue;
            }

            var raw = await pending;
            pending = null;
            pingSent = false;

            if (raw is null)
                return; // Closed by the server; the caller reconnects.

            using var message = JsonDocument.Parse(raw);
            var root = message.RootElement;
            var name = root.TryGetProperty("event", out var e) ? e.GetString() : null;
            var data = ReadData(root);

            switch (name)
            {
                case "pusher:connection_established":
                {
                    var socketId = data?.GetProperty("socket_id").GetString()
                        ?? throw new InvalidOperationException("no socket id from the server");

                    if (data?.TryGetProperty("activity_timeout", out var timeout) == true
                        && timeout.TryGetInt32(out var seconds) && seconds > 0)
                        activityTimeout = TimeSpan.FromSeconds(seconds);

                    var auth = await _api.AuthorizePushAsync(socketId, settings.Channel, ct);
                    await SendAsync(ws, new
                    {
                        @event = "pusher:subscribe",
                        data = new { channel = settings.Channel, auth },
                    }, ct);
                    break;
                }

                case "pusher_internal:subscription_succeeded":
                    _connected = true;
                    _log("push connected — new receipts and card payments arrive at once");

                    // Anything queued while the socket was down was only announced to nobody.
                    Jobs.Set();
                    CardPayments.Set();
                    break;

                case "pusher:ping":
                    await SendAsync(ws, new { @event = "pusher:pong", data = new { } }, ct);
                    break;

                case "pusher:error":
                    throw new InvalidOperationException(
                        data?.TryGetProperty("message", out var m) == true ? m.GetString() : "rejected by the server");

                case "nudge":
                    var kind = data?.TryGetProperty("kind", out var k) == true ? k.GetString() : null;
                    if (kind != "card_payment") Jobs.Set();
                    if (kind != "job") CardPayments.Set();
                    break;
            }

            // A heartbeat that moved push elsewhere (new host, rotated app key) takes effect here.
            // Records compare by value, so an unchanged heartbeat does not count as a change.
            if (_settings != settings)
            {
                await CloseQuietlyAsync(ws);
                return;
            }
        }
    }

    /// <summary>Pusher sends `data` as a JSON string inside the JSON; some servers send an object.</summary>
    private static JsonElement? ReadData(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
            return null;

        if (data.ValueKind == JsonValueKind.String)
        {
            var text = data.GetString();
            if (string.IsNullOrEmpty(text))
                return null;

            using var inner = JsonDocument.Parse(text);
            return inner.RootElement.Clone();
        }

        return data.ValueKind == JsonValueKind.Object ? data.Clone() : null;
    }

    private static async Task<string?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();

        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseQuietlyAsync(ws);
                return null;
            }

            message.Write(buffer, 0, result.Count);

            // Nudges are tens of bytes; anything this big is not for us.
            if (message.Length > 64 * 1024)
                throw new InvalidOperationException("oversized message from the server");

            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private static Task SendAsync(ClientWebSocket ws, object payload, CancellationToken ct) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, true, ct);

    private static async Task CloseQuietlyAsync(ClientWebSocket ws)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch
        {
            // Going away anyway.
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            // The caller's loop checks the token.
        }
    }
}
