// File: Project-LightWatch-App/src/LightWatch.Core/Squad/WebSocketPartyRelayClient.cs
// Purpose: Hardened Cloudflare Workers WebSocket & REST client for LWS + ServerIntelHub + LWDB:
//          - Short 6-char room inspection & 3-try lock verification (/info, /join)
//          - Leader Disband, Kick, Promote, and live UpdateAuth commands
//          - Direct Team-Up History Discord DM invites (/api/discord/invite-user)
//          - Zero-PII community server reliability sync & feedback (/api/db/reliability, /feedback)

using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightWatch.Core.Models;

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
    string? UserId,
    string? Username,
    string? Callsign,
    string? GuildId,
    string? AvatarUrl,
    string? ActionToken,
    string? Message);

public sealed record ShortRoomInfoResult(
    bool Active,
    string LeaderName,
    string DbVersion,
    int BlockedCount,
    PartyLockMode LockMode,
    bool AllowPublic,
    int MemberCount,
    string? Message,
    IReadOnlyList<string>? AnimalChoices = null);

public sealed record ShortRoomJoinResult(
    bool Ok,
    string RoomToken,
    string DbVersion,
    IReadOnlyList<string> BlockedCodes,
    PartyLockMode LockMode,
    bool AllowPublic,
    string LeaderName,
    string? Message,
    int AttemptsRemaining = 3,
    IReadOnlyList<string>? PreferredCodes = null);

public sealed record DiscordShareResult(
    bool Ok,
    string Delivery,
    string Message);

public sealed record DatacenterReliabilityStats(
    string Code,
    int Upvotes,
    int Downvotes,
    int Leaks,
    int ReliabilityScore);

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
    private string? _localDiscordUserId;
    private string _localDbVersion = string.Empty;
    private int _localLockMode;
    private string? _localLockSalt;
    private string? _localLockHash;
    private List<string> _localAnimalChoices = new();
    private bool _localAllowPublic;
    private Dictionary<string, double> _localPings = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _localBlockedCodes = new();
    private List<string> _localPreferredCodes = new();
    private RelayConnectionState _connectionState = RelayConnectionState.Disconnected;
    private bool _disposed;

    public string BaseUrl { get; }
    public string LocalClientId => _clientId;
    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public RelayConnectionState ConnectionState => _connectionState;
    public string? ActiveRoomId => _activeRoomId;

    public event Action<RelayConnectionState>? ConnectionStateChanged;
    public event Action<IReadOnlyList<SquadMember>, bool>? RosterReceived;
    public event Action<string, IReadOnlyList<string>, IReadOnlyList<string>, string>? RulesSyncReceived;
    public event Action<string>? RemotePanicReceived;
    public event Action<string>? SquadDisbandedReceived;
    public event Action<string>? KickedFromSquadReceived;
    public event Action<string, string>? LeaderChangedReceived; // (newLeaderClientId, newLeaderName)
    public event Action<PartyLockMode, bool, string>? AuthUpdatedReceived;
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
        IReadOnlyCollection<string>? initialPreferredCodes = null,
        string? roomToken = null,
        string? dbVersion = null,
        PartyLockMode lockMode = PartyLockMode.None,
        string? lockSalt = null,
        string? lockHash = null,
        bool allowPublic = false,
        IReadOnlyList<string>? animalChoices = null,
        string? discordUserId = null)
    {
        await DisconnectRoomAsync().ConfigureAwait(false);

        string cleanRoomId = roomId.Trim().Replace("-", "").ToUpperInvariant();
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
            _localDiscordUserId = discordUserId;
            _localDbVersion = dbVersion ?? string.Empty;
            _localLockMode = (int)lockMode;
            _localLockSalt = lockSalt;
            _localLockHash = lockHash;
            _localAnimalChoices = animalChoices != null ? animalChoices.ToList() : new List<string>();
            _localAllowPublic = allowPublic;
            _localPings = initialPings != null
                ? new Dictionary<string, double>(initialPings, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            _localBlockedCodes = initialBlockedCodes != null
                ? initialBlockedCodes.Select(c => c.ToLowerInvariant()).Distinct().ToList()
                : new List<string>();
            _localPreferredCodes = initialPreferredCodes != null
                ? initialPreferredCodes.Select(c => c.ToLowerInvariant()).Distinct().ToList()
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
                    await oldSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Left squad", closeCts.Token).ConfigureAwait(false);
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

    public async Task<ShortRoomInfoResult> InspectShortRoomAsync(string shortCode, CancellationToken ct = default)
    {
        string clean = shortCode.Trim().Replace("-", "").ToUpperInvariant();
        try
        {
            using var res = await Http.GetAsync($"{BaseUrl}/api/room/{Uri.EscapeDataString(clean)}/info", ct).ConfigureAwait(false);
            ShortRoomInfoWire? body = await res.Content.ReadFromJsonAsync<ShortRoomInfoWire>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null && body.Active)
            {
                PartyLockMode mode = Enum.IsDefined(typeof(PartyLockMode), body.LockMode)
                    ? (PartyLockMode)body.LockMode
                    : PartyLockMode.None;
                return new ShortRoomInfoResult(
                    true, body.LeaderName ?? "Squad Leader", body.DbVersion ?? "",
                    body.BlockedCount, mode, body.AllowPublic, body.MemberCount, null, body.AnimalChoices);
            }

            return new ShortRoomInfoResult(false, "", "", 0, PartyLockMode.None, false, 0, body?.Message ?? "Squad room not found or leader has disbanded it.");
        }
        catch (Exception ex)
        {
            return new ShortRoomInfoResult(false, "", "", 0, PartyLockMode.None, false, 0, $"Could not reach LWS: {ex.Message}");
        }
    }

    public async Task<ShortRoomJoinResult> JoinShortRoomAsync(string shortCode, string? unlockSecret = null, CancellationToken ct = default)
    {
        string clean = shortCode.Trim().Replace("-", "").ToUpperInvariant();
        try
        {
            using var res = await Http.PostAsJsonAsync(
                $"{BaseUrl}/api/room/{Uri.EscapeDataString(clean)}/join",
                new { unlockSecret = unlockSecret ?? "", clientId = _clientId },
                ct).ConfigureAwait(false);

            ShortRoomJoinWire? body = await res.Content.ReadFromJsonAsync<ShortRoomJoinWire>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null && body.Ok && !string.IsNullOrWhiteSpace(body.RoomToken))
            {
                PartyLockMode mode = Enum.IsDefined(typeof(PartyLockMode), body.LockMode)
                    ? (PartyLockMode)body.LockMode
                    : PartyLockMode.None;
                return new ShortRoomJoinResult(
                    true, body.RoomToken, body.DbVersion ?? "",
                    body.BlockedCodes ?? [], mode, body.AllowPublic,
                    body.LeaderName ?? "Squad Leader", null, body.AttemptsRemaining ?? 3, body.PreferredCodes ?? []);
            }

            PartyLockMode errMode = body != null && Enum.IsDefined(typeof(PartyLockMode), body.LockMode)
                ? (PartyLockMode)body.LockMode
                : PartyLockMode.None;

            return new ShortRoomJoinResult(
                false, "", "", [], errMode, false, "",
                body?.Message ?? $"Join rejected (HTTP {(int)res.StatusCode}).",
                body?.AttemptsRemaining ?? 0);
        }
        catch (Exception ex)
        {
            return new ShortRoomJoinResult(false, "", "", [], PartyLockMode.None, false, "", $"Could not reach LWS: {ex.Message}");
        }
    }

    public async Task<DiscordShareResult> SharePartyOnDiscordAsync(
        string actionToken,
        string shortCode,
        string displayCode,
        PartyLockMode lockMode,
        IReadOnlyCollection<string> blockedCodes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actionToken))
        {
            return new DiscordShareResult(false, "unlinked", "Link (or re-link) your Discord account via /lw bind in Discord to share directly.");
        }

        try
        {
            using var res = await Http.PostAsJsonAsync(
                $"{BaseUrl}/api/discord/share-party",
                new { actionToken, code = shortCode, displayCode, lockMode = (int)lockMode, blockedCodes = blockedCodes.ToArray() },
                ct).ConfigureAwait(false);

            DiscordShareWire? body = await res.Content.ReadFromJsonAsync<DiscordShareWire>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null)
            {
                return new DiscordShareResult(body.Ok, body.Delivery ?? "unknown", body.Message ?? (body.Ok ? "Shared on Discord!" : "Share failed."));
            }
            return new DiscordShareResult(false, "error", $"Relay returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new DiscordShareResult(false, "error", $"Could not reach LWS: {ex.Message}");
        }
    }

    public async Task<DiscordShareResult> InviteDiscordUserAsync(
        string actionToken,
        string targetUserId,
        string shortCode,
        string displayCode,
        PartyLockMode lockMode,
        IReadOnlyCollection<string> blockedCodes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actionToken))
        {
            return new DiscordShareResult(false, "unlinked", "Link your Discord account via /lw bind first to invite past teammates.");
        }

        try
        {
            using var res = await Http.PostAsJsonAsync(
                $"{BaseUrl}/api/discord/invite-user",
                new { actionToken, targetUserId, code = shortCode, displayCode, lockMode = (int)lockMode, blockedCodes = blockedCodes.ToArray() },
                ct).ConfigureAwait(false);

            DiscordShareWire? body = await res.Content.ReadFromJsonAsync<DiscordShareWire>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null)
            {
                return new DiscordShareResult(body.Ok, "dm", body.Message ?? (body.Ok ? "Invite sent!" : "Invite failed."));
            }
            return new DiscordShareResult(false, "error", $"Relay returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new DiscordShareResult(false, "error", $"Could not reach LWS: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // LWS Server IP Reliability Hub (/api/db/reliability & /api/db/feedback)
    // -------------------------------------------------------------------------
    public async Task<Dictionary<string, DatacenterReliabilityStats>> FetchServerReliabilityAsync(CancellationToken ct = default)
    {
        var map = new Dictionary<string, DatacenterReliabilityStats>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var res = await Http.GetAsync($"{BaseUrl}/api/db/reliability", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return map;

            ReliabilityEnvelopeWire? env = await res.Content.ReadFromJsonAsync<ReliabilityEnvelopeWire>(JsonOpts, ct).ConfigureAwait(false);
            if (env?.Datacenters == null) return map;

            foreach (var kv in env.Datacenters)
            {
                map[kv.Key] = new DatacenterReliabilityStats(
                    kv.Key.ToLowerInvariant(),
                    kv.Value.Upvotes,
                    kv.Value.Downvotes,
                    kv.Value.Leaks,
                    kv.Value.ReliabilityScore);
            }
        }
        catch { }

        return map;
    }

    public async Task SubmitServerFeedbackAsync(
        string datacenterCode,
        string? confirmedCode,
        string remoteServerIp,
        string feedback,
        bool isUnmappedIp,
        bool blockedLeakDetected,
        CancellationToken ct = default)
    {
        try
        {
            using var res = await Http.PostAsJsonAsync(
                $"{BaseUrl}/api/db/feedback",
                new
                {
                    datacenterCode,
                    confirmedCode,
                    remoteServerIp,
                    feedback,
                    isUnmappedIp,
                    blockedLeakDetected
                },
                ct).ConfigureAwait(false);
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // Live Squad Room Commands (Leader & Member)
    // -------------------------------------------------------------------------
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

    public Task SendRulesAsync(IReadOnlyCollection<string> blockedCodes, string dbVersion, CancellationToken ct = default, IReadOnlyCollection<string>? preferredCodes = null)
    {
        List<string> normalized = blockedCodes
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToList();

        List<string> normPref = (preferredCodes ?? [])
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToList();

        lock (_stateLock)
        {
            _localBlockedCodes = normalized;
            _localPreferredCodes = normPref;
            _localDbVersion = dbVersion;
        }

        return SendJsonAsync(new { type = "rules", blockedCodes = normalized, preferredCodes = normPref, dbVersion }, ct);
    }

    public Task SendDisbandAsync(CancellationToken ct = default)
        => SendJsonAsync(new { type = "disband" }, ct);

    public Task SendKickAsync(string targetClientId, CancellationToken ct = default)
        => SendJsonAsync(new { type = "kick", targetClientId }, ct);

    public Task SendPromoteAsync(string targetClientId, CancellationToken ct = default)
        => SendJsonAsync(new { type = "promote", targetClientId }, ct);

    public Task SendUpdateAuthAsync(
        PartyLockMode lockMode,
        string? lockSalt,
        string? lockHash,
        IReadOnlyList<string>? animalChoices,
        bool allowPublic,
        CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            _localLockMode = (int)lockMode;
            _localLockSalt = lockSalt;
            _localLockHash = lockHash;
            _localAnimalChoices = animalChoices != null ? animalChoices.ToList() : new List<string>();
            _localAllowPublic = allowPublic;
        }

        return SendJsonAsync(new
        {
            type = "update_auth",
            lockMode = (int)lockMode,
            lockSalt,
            lockHash,
            animalChoices = animalChoices?.ToArray() ?? [],
            allowPublic
        }, ct);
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
            return new LiveDiscordBindResult(false, null, null, null, null, null, null, "Paste a code generated by /lw bind in Discord.");
        }

        try
        {
            using var res = await Http.PostAsJsonAsync($"{BaseUrl}/api/bind/redeem", new { code = code.Trim() }, ct).ConfigureAwait(false);
            BindRedeemResponse? body = await res.Content.ReadFromJsonAsync<BindRedeemResponse>(JsonOpts, ct).ConfigureAwait(false);
            if (body != null)
            {
                return new LiveDiscordBindResult(
                    body.Bound, body.UserId, body.Username, body.Callsign,
                    body.GuildId, body.AvatarUrl, body.ActionToken, body.Message);
            }

            return new LiveDiscordBindResult(false, null, null, null, null, null, null, $"Relay returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new LiveDiscordBindResult(false, null, null, null, null, null, null, $"Could not reach LightWatch Relay: {ex.Message}");
        }
    }

    private async Task RunRoomLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1500;

        while (!ct.IsCancellationRequested)
        {
            string? roomId;
            string token, name, role, color, dbVer;
            string? avatar, discordUid, lockSalt, lockHash;
            int lockMode;
            bool allowPublic;
            List<string> animalChoices;
            Dictionary<string, double> pings;
            List<string> blocked;
            List<string> preferred;

            lock (_stateLock)
            {
                roomId = _activeRoomId;
                token = _activeRoomToken;
                name = _localName;
                role = _localRole;
                color = _localColorHex;
                avatar = _localAvatarUrl;
                discordUid = _localDiscordUserId;
                dbVer = _localDbVersion;
                lockMode = _localLockMode;
                lockSalt = _localLockSalt;
                lockHash = _localLockHash;
                animalChoices = new List<string>(_localAnimalChoices);
                allowPublic = _localAllowPublic;
                pings = new Dictionary<string, double>(_localPings, StringComparer.OrdinalIgnoreCase);
                blocked = new List<string>(_localBlockedCodes);
                preferred = new List<string>(_localPreferredCodes);
            }

            if (string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(token)) break;

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
            ws.Options.SetRequestHeader("X-LightWatch-Token", token);

            bool shouldStopReconnecting = false;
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
                    discordUserId = discordUid,
                    dbVersion = dbVer,
                    pings = roundedPings,
                    blockedCodes = blocked,
                    preferredCodes = preferred,
                    lockMode,
                    lockSalt,
                    lockHash,
                    animalChoices,
                    allowPublic
                }, ct).ConfigureAwait(false);

                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task keepaliveTask = RunKeepaliveLoopAsync(ws, keepaliveCts.Token);

                shouldStopReconnecting = await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);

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

            if (shouldStopReconnecting || ct.IsCancellationRequested)
            {
                SetConnectionState(RelayConnectionState.Disconnected);
                break;
            }

            SetConnectionState(RelayConnectionState.Reconnecting);
            try
            {
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 12000);
            }
            catch (OperationCanceledException) { break; }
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

    // Returns true if the room closed permanently (4000 disbanded / 4001 kicked)
    private async Task<bool> ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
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
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    int closeCode = (int)(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure);
                    return closeCode is 4000 or 4001;
                }
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            } while (!result.EndOfMessage);

            string text = sb.ToString();
            if (string.IsNullOrWhiteSpace(text) || text.Equals("pong", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (DispatchIncomingMessage(text)) return true;
        }

        return false;
    }

    private bool DispatchIncomingMessage(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl)) return false;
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
                                ClientId = m.TryGetProperty("clientId", out JsonElement cid) ? (cid.GetString() ?? string.Empty) : string.Empty,
                                DiscordUserId = m.TryGetProperty("discordUserId", out JsonElement duid) && duid.ValueKind == JsonValueKind.String ? duid.GetString() : null,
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
                    var prefCodes = new List<string>();
                    if (doc.RootElement.TryGetProperty("preferredCodes", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in pEl.EnumerateArray())
                        {
                            string? code = item.GetString();
                            if (!string.IsNullOrWhiteSpace(code)) prefCodes.Add(code.ToLowerInvariant());
                        }
                    }
                    RulesSyncReceived?.Invoke(from, codes, prefCodes, dbVer);
                    break;
                }

                case "panic":
                {
                    string by = doc.RootElement.TryGetProperty("triggeredBy", out JsonElement t) ? (t.GetString() ?? "Teammate") : "Teammate";
                    RemotePanicReceived?.Invoke(by);
                    break;
                }

                case "disbanded":
                {
                    string by = doc.RootElement.TryGetProperty("by", out JsonElement b) ? (b.GetString() ?? "Squad Leader") : "Squad Leader";
                    SquadDisbandedReceived?.Invoke(by);
                    return true;
                }

                case "kicked":
                {
                    string by = doc.RootElement.TryGetProperty("by", out JsonElement b) ? (b.GetString() ?? "Squad Leader") : "Squad Leader";
                    KickedFromSquadReceived?.Invoke(by);
                    return true;
                }

                case "leader_changed":
                {
                    string newCid = doc.RootElement.TryGetProperty("newLeaderClientId", out JsonElement nc) ? (nc.GetString() ?? "") : "";
                    string newName = doc.RootElement.TryGetProperty("newLeaderName", out JsonElement nn) ? (nn.GetString() ?? "Teammate") : "Teammate";
                    LeaderChangedReceived?.Invoke(newCid, newName);
                    break;
                }

                case "auth_updated":
                {
                    int lm = doc.RootElement.TryGetProperty("lockMode", out JsonElement lEl) ? lEl.GetInt32() : 0;
                    bool pub = doc.RootElement.TryGetProperty("allowPublic", out JsonElement pEl) && pEl.GetBoolean();
                    string by = doc.RootElement.TryGetProperty("by", out JsonElement bEl) ? (bEl.GetString() ?? "Squad Leader") : "Squad Leader";
                    PartyLockMode mode = Enum.IsDefined(typeof(PartyLockMode), lm) ? (PartyLockMode)lm : PartyLockMode.None;
                    AuthUpdatedReceived?.Invoke(mode, pub, by);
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

        return false;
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
        [JsonPropertyName("userId")] public string? UserId { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("callsign")] public string? Callsign { get; set; }
        [JsonPropertyName("guildId")] public string? GuildId { get; set; }
        [JsonPropertyName("avatarUrl")] public string? AvatarUrl { get; set; }
        [JsonPropertyName("actionToken")] public string? ActionToken { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class ShortRoomInfoWire
    {
        [JsonPropertyName("active")] public bool Active { get; set; }
        [JsonPropertyName("leaderName")] public string? LeaderName { get; set; }
        [JsonPropertyName("dbVersion")] public string? DbVersion { get; set; }
        [JsonPropertyName("blockedCount")] public int BlockedCount { get; set; }
        [JsonPropertyName("lockMode")] public int LockMode { get; set; }
        [JsonPropertyName("animalChoices")] public List<string>? AnimalChoices { get; set; }
        [JsonPropertyName("allowPublic")] public bool AllowPublic { get; set; }
        [JsonPropertyName("memberCount")] public int MemberCount { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class ShortRoomJoinWire
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("roomToken")] public string? RoomToken { get; set; }
        [JsonPropertyName("dbVersion")] public string? DbVersion { get; set; }
        [JsonPropertyName("blockedCodes")] public List<string>? BlockedCodes { get; set; }
        [JsonPropertyName("preferredCodes")] public List<string>? PreferredCodes { get; set; }
        [JsonPropertyName("lockMode")] public int LockMode { get; set; }
        [JsonPropertyName("allowPublic")] public bool AllowPublic { get; set; }
        [JsonPropertyName("leaderName")] public string? LeaderName { get; set; }
        [JsonPropertyName("attemptsRemaining")] public int? AttemptsRemaining { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class DiscordShareWire
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("delivery")] public string? Delivery { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class ReliabilityEnvelopeWire
    {
        [JsonPropertyName("datacenters")] public Dictionary<string, ReliabilityEntryWire>? Datacenters { get; set; }
    }

    private sealed class ReliabilityEntryWire
    {
        [JsonPropertyName("upvotes")] public int Upvotes { get; set; }
        [JsonPropertyName("downvotes")] public int Downvotes { get; set; }
        [JsonPropertyName("leaks")] public int Leaks { get; set; }
        [JsonPropertyName("reliabilityScore")] public int ReliabilityScore { get; set; }
    }
}