using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordRpc.Services;

/// <summary>
/// Manages one user's lazy Discord Gateway (v10) WebSocket connection using
/// an official Discord Social SDK OAuth2 Bearer token (intents: 0).
/// </summary>
public sealed class DiscordGatewaySession : IAsyncDisposable
{
    private const string DefaultGatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan MinUpdateInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MinClearInterval = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan IdleDisconnectAfter = TimeSpan.FromSeconds(15);

    private readonly Guid _userId;
    private readonly Func<CancellationToken, Task<string?>> _refreshTokenAsync;
    private readonly ILogger _logger;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    private string _accessToken;
    private bool _enabled;
    private bool _authError;
    private bool _attemptedRefreshOn4004;
    private long _configGeneration;
    private string? _desiredActivityJson;
    private long _desiredVersion;
    private volatile string _status = "Idle";

    public DiscordGatewaySession(
        Guid userId,
        string accessToken,
        bool enabled,
        Func<CancellationToken, Task<string?>> refreshTokenAsync,
        ILogger logger)
    {
        _userId = userId;
        _accessToken = accessToken;
        _enabled = enabled;
        _refreshTokenAsync = refreshTokenAsync;
        _logger = logger;
        _status = enabled && !string.IsNullOrEmpty(accessToken) ? "Idle" : "Off";
        _loopTask = Task.Run(RunAsync);
    }

    public string Status => _status;

    public void UpdateConfig(string accessToken, bool enabled)
    {
        lock (_stateLock)
        {
            var tokenChanged = !string.Equals(_accessToken, accessToken, StringComparison.Ordinal);
            var enabledChanged = _enabled != enabled;
            if (!tokenChanged && !enabledChanged)
            {
                return;
            }

            _accessToken = accessToken;
            _enabled = enabled;
            if (tokenChanged)
            {
                _authError = false;
                _attemptedRefreshOn4004 = false;
            }

            _configGeneration++;
            if (!enabled || string.IsNullOrEmpty(accessToken))
            {
                _desiredActivityJson = null;
                _desiredVersion++;
            }
        }

        Wake();
    }

    public void SetActivity(JsonObject? activity)
    {
        var json = activity?.ToJsonString();
        lock (_stateLock)
        {
            if (string.Equals(_desiredActivityJson, json, StringComparison.Ordinal))
            {
                return;
            }

            _desiredActivityJson = json;
            _desiredVersion++;
        }

        Wake();
    }

    private async Task ClearAndStopAsync()
    {
        lock (_stateLock)
        {
            _desiredActivityJson = null;
            _desiredVersion++;
        }

        Wake();
        _cts.Cancel();
        try
        {
            await _loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignore shutdown timeout/cancellation
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ClearAndStopAsync().ConfigureAwait(false);
        _cts.Dispose();
        _signal.Dispose();
    }

    private void Wake()
    {
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    private async Task RunAsync()
    {
        string? sessionId = null;
        string? resumeUrl = null;
        long? lastSeq = null;
        var backoffSec = 3;

        while (!_cts.IsCancellationRequested)
        {
            string token;
            bool enabled, authErr, hasActivity;
            long gen;
            lock (_stateLock)
            {
                token = _accessToken;
                enabled = _enabled;
                authErr = _authError;
                gen = _configGeneration;
                hasActivity = _desiredActivityJson is not null;
            }

            if (!enabled || string.IsNullOrEmpty(token))
            {
                sessionId = null;
                resumeUrl = null;
                lastSeq = null;
                _status = "Off";
                await WaitSignalAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                continue;
            }

            if (authErr)
            {
                await WaitSignalAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                continue;
            }

            if (!hasActivity)
            {
                _status = "Idle";
                await WaitSignalAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                continue;
            }

            _status = "Connecting";
            var canResume = !string.IsNullOrEmpty(sessionId) && lastSeq.HasValue && !string.IsNullOrEmpty(resumeUrl);
            var targetUrl = canResume ? EnsureGatewayQuery(resumeUrl!) : DefaultGatewayUrl;

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("User-Agent", DiscordOAuthClient.OAuthUserAgent);

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                _logger.LogInformation("Discord Gateway connecting for user {UserId} (resume={CanResume})", _userId, canResume);
                await ws.ConnectAsync(new Uri(targetUrl), connectCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!_cts.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Discord Gateway connect failed for user {UserId}", _userId);
                _status = "Reconnecting";
                await DelayBackoffAsync(backoffSec, gen).ConfigureAwait(false);
                backoffSec = Math.Min(backoffSec * 2, 30);
                continue;
            }

            var ready = false;
            var gotHello = false;
            var hbAcked = true;
            var hbInterval = TimeSpan.FromSeconds(41.25);
            var nextHbAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            var lastSentVersion = 0L;
            var lastPresenceSendAt = DateTimeOffset.MinValue;
            DateTimeOffset? idleSince = null;
            var shouldReconnect = false;
            var tryRefreshAfterClose = false;
            var fatalAuth = false;

            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            Task<string?>? receiveTask = ReceiveMessageAsync(ws, connCts.Token);

            try
            {
                while (!_cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var now = DateTimeOffset.UtcNow;
                    long curGen, curVer;
                    string? curActivity;
                    bool disabledNow;
                    lock (_stateLock)
                    {
                        curGen = _configGeneration;
                        curVer = _desiredVersion;
                        curActivity = _desiredActivityJson;
                        disabledNow = !_enabled || string.IsNullOrEmpty(_accessToken) || _authError;
                    }

                    if (disabledNow || curGen != gen)
                    {
                        if (ready)
                        {
                            await SendPresenceAsync(ws, null, CancellationToken.None).ConfigureAwait(false);
                        }

                        break;
                    }

                    if (ready && curVer != lastSentVersion)
                    {
                        var minWait = curActivity is not null ? MinUpdateInterval : MinClearInterval;
                        if (now - lastPresenceSendAt >= minWait)
                        {
                            await SendPresenceAsync(ws, curActivity, connCts.Token).ConfigureAwait(false);
                            _logger.LogInformation(
                                "Discord OP 3 presence sent for user {UserId} (active={Active})",
                                _userId,
                                curActivity is not null);
                            lastPresenceSendAt = now;
                            lastSentVersion = curVer;
                            idleSince = curActivity is null ? now : null;
                        }
                    }

                    if (ready && curActivity is null && idleSince.HasValue && now - idleSince.Value >= IdleDisconnectAfter)
                    {
                        _logger.LogInformation("Discord Gateway idle disconnect for user {UserId}", _userId);
                        sessionId = null;
                        resumeUrl = null;
                        lastSeq = null;
                        _status = "Idle";
                        break;
                    }

                    if (gotHello && now >= nextHbAt)
                    {
                        if (!hbAcked)
                        {
                            _logger.LogWarning("Discord heartbeat ACK missed for user {UserId}", _userId);
                            shouldReconnect = true;
                            break;
                        }

                        hbAcked = false;
                        await SendHeartbeatAsync(ws, lastSeq, connCts.Token).ConfigureAwait(false);
                        nextHbAt = now + hbInterval;
                    }

                    if (receiveTask is null)
                    {
                        receiveTask = ReceiveMessageAsync(ws, connCts.Token);
                    }

                    var completed = await Task.WhenAny(receiveTask, Task.Delay(250, connCts.Token)).ConfigureAwait(false);
                    if (completed != receiveTask)
                    {
                        continue;
                    }

                    var text = await receiveTask.ConfigureAwait(false);
                    receiveTask = null;

                    if (text is null)
                    {
                        var closeCode = (int?)ws.CloseStatus;
                        _logger.LogWarning(
                            "Discord Gateway closed for user {UserId}: code={Code} reason={Reason}",
                            _userId,
                            closeCode,
                            ws.CloseStatusDescription);
                        if (closeCode == 4004)
                        {
                            sessionId = null;
                            resumeUrl = null;
                            lastSeq = null;
                            lock (_stateLock)
                            {
                                if (!_attemptedRefreshOn4004)
                                {
                                    _attemptedRefreshOn4004 = true;
                                    tryRefreshAfterClose = true;
                                }
                                else
                                {
                                    _authError = true;
                                    _status = "Authorization expired";
                                    fatalAuth = true;
                                }
                            }
                        }
                        else if (closeCode is 4001 or 4002 or 4010 or 4011 or 4012 or 4013 or 4014)
                        {
                            lock (_stateLock)
                            {
                                _authError = true;
                            }

                            _status = $"Error ({closeCode})";
                            fatalAuth = true;
                        }
                        else
                        {
                            if (closeCode is 4007 or 4009)
                            {
                                sessionId = null;
                                resumeUrl = null;
                                lastSeq = null;
                            }

                            shouldReconnect = true;
                        }

                        break;
                    }

                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;
                    var op = root.TryGetProperty("op", out var opEl) && opEl.ValueKind == JsonValueKind.Number
                        ? opEl.GetInt32()
                        : -1;

                    if (root.TryGetProperty("s", out var sEl) && sEl.ValueKind == JsonValueKind.Number)
                    {
                        lastSeq = sEl.GetInt64();
                    }

                    var eventType = root.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString()
                        : null;
                    var hasData = root.TryGetProperty("d", out var data);

                    switch (op)
                    {
                        case 10: // Hello
                        {
                            var ms = hasData && data.TryGetProperty("heartbeat_interval", out var hiEl) &&
                                     hiEl.ValueKind == JsonValueKind.Number
                                ? hiEl.GetDouble()
                                : 41250.0;
                            hbInterval = TimeSpan.FromMilliseconds(Math.Max(ms, 5000.0));
                            nextHbAt = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(hbInterval.TotalMilliseconds * 0.3);
                            hbAcked = true;
                            gotHello = true;
                            _logger.LogInformation("Discord Gateway HELLO received for user {UserId} (intervalMs={Ms})", _userId, ms);

                            if (canResume)
                            {
                                await SendResumeAsync(ws, token, sessionId!, lastSeq!.Value, connCts.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                await SendIdentifyAsync(ws, token, connCts.Token).ConfigureAwait(false);
                            }

                            break;
                        }

                        case 11: // Heartbeat ACK
                            hbAcked = true;
                            break;

                        case 1: // Immediate heartbeat request
                            await SendHeartbeatAsync(ws, lastSeq, connCts.Token).ConfigureAwait(false);
                            break;

                        case 7: // Reconnect
                            shouldReconnect = true;
                            connCts.Cancel();
                            break;

                        case 9: // Invalid Session
                        {
                            var resumable = hasData && data.ValueKind == JsonValueKind.True;
                            if (!resumable)
                            {
                                sessionId = null;
                                resumeUrl = null;
                                lastSeq = null;
                            }

                            shouldReconnect = true;
                            await Task.Delay(2000, connCts.Token).ConfigureAwait(false);
                            connCts.Cancel();
                            break;
                        }

                        case 0 when string.Equals(eventType, "READY", StringComparison.Ordinal):
                            if (hasData)
                            {
                                if (data.TryGetProperty("session_id", out var sidEl) && sidEl.ValueKind == JsonValueKind.String)
                                {
                                    sessionId = sidEl.GetString();
                                }

                                if (data.TryGetProperty("resume_gateway_url", out var rurlEl) && rurlEl.ValueKind == JsonValueKind.String)
                                {
                                    resumeUrl = rurlEl.GetString();
                                }
                            }

                            ready = true;
                            backoffSec = 3;
                            lastSentVersion = 0;
                            lastPresenceSendAt = DateTimeOffset.MinValue;
                            lock (_stateLock)
                            {
                                _attemptedRefreshOn4004 = false;
                            }

                            _status = "Connected";
                            _logger.LogInformation("Discord Gateway READY for user {UserId}", _userId);
                            break;

                        case 0 when string.Equals(eventType, "RESUMED", StringComparison.Ordinal):
                            ready = true;
                            backoffSec = 3;
                            lastSentVersion = 0;
                            lastPresenceSendAt = DateTimeOffset.MinValue;
                            lock (_stateLock)
                            {
                                _attemptedRefreshOn4004 = false;
                            }

                            _status = "Connected";
                            _logger.LogInformation("Discord Gateway RESUMED for user {UserId}", _userId);
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
            {
                // Intentional reconnect
            }
            catch (Exception ex) when (!_cts.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Discord Gateway error for user {UserId}", _userId);
                shouldReconnect = true;
            }
            finally
            {
                connCts.Cancel();
                if (ws.State == WebSocketState.Open && _cts.IsCancellationRequested && ready)
                {
                    try
                    {
                        using var clearCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        await SendPresenceAsync(ws, null, clearCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", closeCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            if (_cts.IsCancellationRequested)
            {
                break;
            }

            if (tryRefreshAfterClose)
            {
                _logger.LogInformation("Attempting OAuth2 token refresh after Gateway 4004 for user {UserId}", _userId);
                var refreshed = await _refreshTokenAsync(_cts.Token).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(refreshed))
                {
                    lock (_stateLock)
                    {
                        _accessToken = refreshed;
                        _authError = false;
                    }

                    continue;
                }

                lock (_stateLock)
                {
                    _authError = true;
                }

                _status = "Authorization expired";
                continue;
            }

            if (fatalAuth)
            {
                continue;
            }

            if (shouldReconnect)
            {
                lock (_stateLock)
                {
                    if (!_enabled || string.IsNullOrEmpty(_accessToken) || _authError || _desiredActivityJson is null)
                    {
                        continue;
                    }
                }

                _status = "Reconnecting";
                await DelayBackoffAsync(backoffSec, gen).ConfigureAwait(false);
                backoffSec = Math.Min(backoffSec * 2, 30);
            }
        }
    }

    private async Task WaitSignalAsync(TimeSpan timeout)
    {
        try
        {
            await _signal.WaitAsync(timeout, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DelayBackoffAsync(int seconds, long gen)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!_cts.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            lock (_stateLock)
            {
                if (_configGeneration != gen)
                {
                    return;
                }
            }

            try
            {
                await Task.Delay(250, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string EnsureGatewayQuery(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.Contains('?', StringComparison.Ordinal)
            ? trimmed
            : $"{trimmed}/?v=10&encoding=json";
    }

    private static async Task<string?> ReceiveMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        using var ms = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (result.Count > 0)
                {
                    if (ms.Length + result.Count > MaxMessageBytes)
                    {
                        return null;
                    }

                    ms.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    }

                    ms.SetLength(0);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Task SendJsonAsync(ClientWebSocket ws, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static Task SendHeartbeatAsync(ClientWebSocket ws, long? seq, CancellationToken ct)
    {
        var d = seq.HasValue ? seq.Value.ToString() : "null";
        return SendJsonAsync(ws, $"{{\"op\":1,\"d\":{d}}}", ct);
    }

    private static Task SendIdentifyAsync(ClientWebSocket ws, string accessToken, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["op"] = 2,
            ["d"] = new JsonObject
            {
                ["token"] = $"Bearer {accessToken}",
                ["compress"] = false,
                ["intents"] = 0,
                ["properties"] = new JsonObject
                {
                    ["os"] = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
                    ["browser"] = "JellyCord",
                    ["device"] = "JellyCord",
                },
            },
        };
        return SendJsonAsync(ws, payload.ToJsonString(), ct);
    }

    private static Task SendResumeAsync(ClientWebSocket ws, string accessToken, string sessionId, long seq, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["op"] = 6,
            ["d"] = new JsonObject
            {
                ["token"] = $"Bearer {accessToken}",
                ["session_id"] = sessionId,
                ["seq"] = seq,
            },
        };
        return SendJsonAsync(ws, payload.ToJsonString(), ct);
    }

    private static Task SendPresenceAsync(ClientWebSocket ws, string? activityJson, CancellationToken ct)
    {
        var activities = string.IsNullOrEmpty(activityJson) ? "[]" : $"[{activityJson}]";
        var json = $"{{\"op\":3,\"d\":{{\"since\":0,\"activities\":{activities},\"status\":\"online\",\"afk\":true}}}}";
        return SendJsonAsync(ws, json, ct);
    }
}
