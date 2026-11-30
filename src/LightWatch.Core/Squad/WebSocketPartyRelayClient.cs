// File: Project-LightWatch-App/src/LightWatch.Core/Squad/WebSocketPartyRelayClient.cs
// Purpose: Hardened Cloudflare Workers WebSocket client for Project LightWatch Party Sync
//          (LWS): sends X-LightWatch-Token auth headers, stable clientId for reconnect
//          deduplication, 0-cost edge "ping" keepalives, and /api/bind/redeem verification.

using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightWatch.Core.Squad;

public enum RelayConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Reconnecting = 3
}

public sealed record LiveDiscordBindResult(
    bool Bound,
    string? Callsign,
    string? AvatarUrl,
    string? Message);

public sealed class WebSocketPartyRelayClient : IDisposable
{
    public const string DefaultRelayBaseUrl = "https://lightwatch-relay.project-lightwatch.workers.dev";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly string _clientId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));

    private CancellationTokenSource? _roomCts;
    private ClientWebSocket? _socket;
    private Task? _connectionLoopTask;

    private string? _activeRoomId;
    private string _activeRoomToken = string.Empty;
    private string _localName = "Agent";
    private string _localRole = "MEMBER";
    private string _localColorHex = "#28C8FF";
    private string? _localAvatarUrl;
    private Dictionary<string, double> _localPings = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _localBlockedCodes = new();
    private RelayConnectionState _connectionState = RelayConnectionState.Disconnected;
    private bool _disposed;

    public string BaseUrl { get; }
    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public RelayConnectionState ConnectionState => _connectionState;
    public string? ActiveRoomId => _activeRoomId;

    public event Action<RelayConnectionState>? ConnectionStateChanged;
    public event Action<IReadOnlyList<SquadMember>, bool>? RosterReceived;
    public event Action<string, IReadOnlyList<string>, string>? RulesSyncReceived;
    public event Action<string>? RemotePanicReceived;
    public event Action<string>? LogMessage;

    public WebSocketPartyRelayClient(string? baseUrl = null)
    {
        BaseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultRelayBaseUrl : baseUrl).TrimEnd('/');
    }

    public async Task ConnectRoomAsync(
        string roomId,
        string displayName,
        bool isLeader,
        string accentColorHex,
        string? avatarUrl,
        IReadOnlyDictionary<string, double>? initialPings,
        IReadOnlyCollection<string>? initialBlockedCodes,
        string? roomToken = null)
    {
        await DisconnectRoomAsync().ConfigureAwait(false);

        string cleanRoomId = roomId.Trim().ToUpperInvariant();
        string effectiveToken = !string.IsNullOrWhiteSpace(roomToken)
            ? roomToken.Trim()
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"LW-FALLBACK:{cleanRoomId}")))[..32];

        lock (_stateLock)
        {
            _activeRoomId = cleanRoomId;
            _activeRoomToken = effectiveToken;
            _localName = string.IsNullOrWhiteSpace(displayName) ? "Agent" : displayName.Trim();
            _localRole = isLeader ? "LEADER" : "MEMBER";
            _localColorHex = string.IsNullOrWhiteSpace(accentColorHex) ? "#28C8FF" : accentColorHex.Trim();
            _localAvatarUrl = avatarUrl;
            _localPings = initialPings != null
                ? new Dictionary<string, double>(initialPings, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            _localBlockedCodes = initialBlockedCodes != null
                ? initialBlockedCodes.Select(c => c.ToLowerInvariant()).Distinct().ToList()
                : new List<string>();
            _roomCts = new CancellationTokenSource();
        }

        SetConnectionState(RelayConnectionState.Connecting);
        CancellationToken ct = _roomCts!.Token;
        _connectionLoopTask = Task.Run(() => RunRoomLoopAsync(ct), ct);
    }

    public async Task DisconnectRoomAsync()
    {
        CancellationTokenSource? oldCts;
        ClientWebSocket? oldSocket;
        Task? oldTask;

        lock (_stateLock)
        {
            oldCts = _roomCts;
            oldSocket = _socket;
            oldTask = _connectionLoopTask;
            _roomCts = null;
            _socket = null;
            _connectionLoopTask = null;
            _activeRoomId = null;
            _activeRoomToken = string.Empty;
        }

        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
        }

        if (oldSocket != null)
        {
            try
            {
                if (oldSocket.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                    await oldSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Left party", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            finally { oldSocket.Dispose(); }
        }

        if (oldTask != null)
        {
            try { await oldTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }

        oldCts?.Dispose();
        SetConnectionState(RelayConnectionState.Disconnected);
    }

    public Task SendPingsAsync(IReadOnlyDictionary<string, double> pings, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _localPings = new Dictionary<string, double>(pings, StringComparer.OrdinalIgnoreCase);
        }

        var rounded = pings
            .Where(kv => kv.Value > 0 && kv.Value < 1500)
            .ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => (int)Math.Round(kv.Value));

        return SendJsonAsync(new { type = "pings", pings = rounded }, ct);
    }

    public Task SendRulesAsync(IReadOnlyCollection<string> blockedCodes, string dbVersion, CancellationToken ct = default)
    {
        List<string> normalized = blockedCodes
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToList();

        lock (_stateLock)
        {
            _localBlockedCodes = normalized;
        }

        return SendJsonAsync(new { type = "rules", blockedCodes = normalized, dbVersion }, ct);
    }

    public async Task SendPanicAsync(string roomId, string triggeredBy, CancellationToken ct = default, string? roomToken = null)
    {
        if (IsConnected)
        {
            await SendJsonAsync(new { type = "panic", triggeredBy }, ct).ConfigureAwait(false);
            return;
        }

        string effectiveToken;
        lock (_stateLock)
        {
            effectiveToken = !string.IsNullOrWhiteSpace(roomToken) ? roomToken.Trim() : _activeRoomToken;
        }

        if (string.IsNullOrWhiteSpace(effectiveToken)) return;

        try
        {
            string url = $"{BaseUrl}/api/room/{Uri.EscapeDataString(roomId.ToUpperInvariant())}/panic";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new { roomId, triggeredBy })
            };
            req.Headers.Add("X-LightWatch-Token", effectiveToken);
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<LiveDiscordBindResult> RedeemDiscordBindCodeAsync(string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new LiveDiscordBindResult(false, null, null, "Paste a code generated by /lw bind in Discord.");
        }

        try
        {
            using var res = await Http.PostAsJsonAsync($"{BaseUrl}/api/bind/redeem", new { code = code.Trim() }, ct).ConfigureAwait(false);
            BindRedeemResponse? body = await res.Content.ReadFromJsonAsync<BindRedeemResponse>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null)
            {
                return new LiveDiscordBindResult(body.Bound, body.Callsign, body.AvatarUrl, body.Message);
            }

            return new LiveDiscordBindResult(false, null, null, $"Relay returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new LiveDiscordBindResult(false, null, null, $"Could not reach LightWatch Relay: {ex.Message}");
        }
    }

    private async Task RunRoomLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1500;

        while (!ct.IsCancellationRequested)
        {
            string? roomId;
            string token, name, role, color;
            string? avatar;
            Dictionary<string, double> pings;
            List<string> blocked;

            lock (_stateLock)
            {
                roomId = _activeRoomId;
                token = _activeRoomToken;
                name = _localName;
                role = _localRole;
                color = _localColorHex;
                avatar = _localAvatarUrl;
                pings = new Dictionary<string, double>(_localPings, StringComparer.OrdinalIgnoreCase);
                blocked = new List<string>(_localBlockedCodes);
            }

            if (string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(token)) break;

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
            ws.Options.SetRequestHeader("X-LightWatch-Token", token);

            try
            {
                string wsBase = BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? "wss://" + BaseUrl["https://".Length..]
                    : "ws://" + BaseUrl["http://".Length..];

                string wsUrl = $"{wsBase}/room/{Uri.EscapeDataString(roomId)}" +
                               $"?cid={Uri.EscapeDataString(_clientId)}&name={Uri.EscapeDataString(name)}&role={Uri.EscapeDataString(role)}&color={Uri.EscapeDataString(color)}";

                await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
                lock (_stateLock) { _socket = ws; }
                backoffMs = 1500;
                SetConnectionState(RelayConnectionState.Connected);

                LogMessage?.Invoke($"Connected to authenticated LWS PartyRoom {roomId}.");

                var roundedPings = pings
                    .Where(kv => kv.Value > 0 && kv.Value < 1500)
                    .ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => (int)Math.Round(kv.Value));

                await SendJsonOnSocketAsync(ws, new
                {
                    type = "hello",
                    displayName = name,
                    role,
                    accentColorHex = color,
                    avatarUrl = avatar,
                    pings = roundedPings,
                    blockedCodes = blocked
                }, ct).ConfigureAwait(false);

                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task keepaliveTask = RunKeepaliveLoopAsync(ws, keepaliveCts.Token);

                await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);

                keepaliveCts.Cancel();
                try { await keepaliveTask.ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                SetConnectionState(RelayConnectionState.Reconnecting);
                LogMessage?.Invoke($"PartyRoom {roomId} reconnecting ({ex.Message})...");
            }
            finally
            {
                lock (_stateLock)
                {
                    if (_socket == ws) _socket = null;
                }
            }

            if (!ct.IsCancellationRequested)
            {
                SetConnectionState(RelayConnectionState.Reconnecting);
                try
                {
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                    backoffMs = Math.Min(backoffMs * 2, 12000);
                }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunKeepaliveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(25));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (ws.State != WebSocketState.Open) break;
            await SendRawTextOnSocketAsync(ws, "ping", ct).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        var sb = new StringBuilder();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            sb.Clear();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            } while (!result.EndOfMessage);

            string text = sb.ToString();
            if (string.IsNullOrWhiteSpace(text) || text.Equals("pong", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DispatchIncomingMessage(text);
        }
    }

    private void DispatchIncomingMessage(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl)) return;
            string? msgType = typeEl.GetString();

            switch (msgType)
            {
                case "roster":
                {
                    var list = new List<SquadMember>();
                    int slot = 1;
                    if (doc.RootElement.TryGetProperty("members", out JsonElement membersEl) &&
                        membersEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement m in membersEl.EnumerateArray())
                        {
                            var pings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            if (m.TryGetProperty("pings", out JsonElement pingsEl) && pingsEl.ValueKind == JsonValueKind.Object)
                            {
                                foreach (JsonProperty prop in pingsEl.EnumerateObject())
                                {
                                    if (prop.Value.TryGetDouble(out double ms)) pings[prop.Name] = ms;
                                }
                            }

                            list.Add(new SquadMember
                            {
                                Slot = slot++,
                                Label = m.TryGetProperty("displayName", out JsonElement n) ? (n.GetString() ?? $"Teammate {slot - 1}") : $"Teammate {slot - 1}",
                                Role = m.TryGetProperty("role", out JsonElement r) ? (r.GetString() ?? "MEMBER") : "MEMBER",
                                AccentColorHex = m.TryGetProperty("accentColorHex", out JsonElement c) ? (c.GetString() ?? "#28C8FF") : "#28C8FF",
                                AvatarUrl = m.TryGetProperty("avatarUrl", out JsonElement a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null,
                                PingByDatacenter = pings
                            });
                        }
                    }

                    bool mismatch = doc.RootElement.TryGetProperty("hasRuleMismatch", out JsonElement mmEl) && mmEl.GetBoolean();
                    RosterReceived?.Invoke(list, mismatch);
                    break;
                }

                case "rules_sync":
                {
                    string from = doc.RootElement.TryGetProperty("from", out JsonElement f) ? (f.GetString() ?? "Teammate") : "Teammate";
                    string dbVer = doc.RootElement.TryGetProperty("dbVersion", out JsonElement db) ? (db.GetString() ?? string.Empty) : string.Empty;
                    var codes = new List<string>();
                    if (doc.RootElement.TryGetProperty("blockedCodes", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in bEl.EnumerateArray())
                        {
                            string? code = item.GetString();
                            if (!string.IsNullOrWhiteSpace(code)) codes.Add(code.ToLowerInvariant());
                        }
                    }
                    RulesSyncReceived?.Invoke(from, codes, dbVer);
                    break;
                }

                case "panic":
                {
                    string by = doc.RootElement.TryGetProperty("triggeredBy", out JsonElement t) ? (t.GetString() ?? "Teammate") : "Teammate";
                    RemotePanicReceived?.Invoke(by);
                    break;
                }

                case "error":
                {
                    string err = doc.RootElement.TryGetProperty("message", out JsonElement msgEl) ? (msgEl.GetString() ?? "Relay error") : "Relay error";
                    LogMessage?.Invoke($"LWS warning: {err}");
                    break;
                }
            }
        }
        catch { }
    }

    private void SetConnectionState(RelayConnectionState state)
    {
        if (_connectionState == state) return;
        _connectionState = state;
        ConnectionStateChanged?.Invoke(state);
    }

    private Task SendJsonAsync(object payload, CancellationToken ct)
    {
        ClientWebSocket? ws;
        lock (_stateLock) { ws = _socket; }
        if (ws == null || ws.State != WebSocketState.Open) return Task.CompletedTask;
        return SendJsonOnSocketAsync(ws, payload, ct);
    }

    private Task SendJsonOnSocketAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload);
        return SendRawTextOnSocketAsync(ws, json, ct);
    }

    private async Task SendRawTextOnSocketAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { DisconnectRoomAsync().GetAwaiter().GetResult(); } catch { }
        _sendLock.Dispose();
    }

    private sealed class BindRedeemResponse
    {
        [JsonPropertyName("bound")] public bool Bound { get; set; }
        [JsonPropertyName("callsign")] public string? Callsign { get; set; }
        [JsonPropertyName("avatarUrl")] public string? AvatarUrl { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}