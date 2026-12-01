// File: Project-LightWatch-App/src/LightWatch.Core/Squad/SquadConfigCodec.cs
// Purpose: Clean 6-char lookalike-free party codes (K7M-9P2) + legacy LW1- offline codes,
//          18-animal randomized Animal Picture Lock, live auth update support, leadership
//          tracking, and Overwatch Party Predicted Server math.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightWatch.Core.Models;

namespace LightWatch.Core.Squad;

public sealed class SquadMember
{
    public int Slot { get; init; }
    public string ClientId { get; init; } = string.Empty;
    public string? DiscordUserId { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Role { get; init; } = "MEMBER"; // LEADER | MEMBER
    public string AccentColorHex { get; init; } = "#28C8FF";
    public string? AvatarUrl { get; init; }
    public Dictionary<string, double> PingByDatacenter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record AnimalLockOption(
    string Id,
    string DisplayName,
    string ImageUrl,
    string FallbackEmoji);

public sealed record PartyServerPrediction(
    string DatacenterCode,
    string DisplayName,
    double GroupAvgPingMs,
    double GroupMaxPingMs,
    double CompositeScore,
    int PlayersSampled);

public sealed record SquadCodeInspection(
    bool Valid,
    string RoomId,
    string DbVersion,
    int BlockedCount,
    PartyLockMode LockMode,
    bool AllowPublicLinkOnRequest,
    string? Error);

public sealed record SquadShareResult(
    string RoomId,
    string ShareCode,
    string ShareUri,
    string DbVersion,
    IReadOnlyList<string> BlockedCodes,
    PartyLockMode LockMode = PartyLockMode.None,
    bool AllowPublicLinkOnRequest = false,
    string RoomToken = "",
    string DisplayCode = "");

public sealed record SquadImportResult(
    string RoomId,
    string DbVersion,
    IReadOnlyList<string> BlockedCodes,
    bool DbVersionMatches,
    PartyLockMode LockMode = PartyLockMode.None,
    bool AllowPublicLinkOnRequest = false,
    string RoomToken = "",
    IReadOnlyList<string>? PreferredCodes = null)
{
    public string? DbVersionWarning => DbVersionMatches
        ? null
        : $"Party leader is on DB {DbVersion}; consider running Force Sync.";
}

public sealed record SquadAddMemberResult(
    bool Added,
    int SquadCount,
    int MaxSquadSize,
    string Reason);

public sealed class SquadConfigCodec
{
    public const int MaxSquadSize = 6;
    private const string SafeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // 18 distinct animals (original 6 kept first for backwards test compatibility)
    public static readonly IReadOnlyList<AnimalLockOption> AnimalCatalog =
    [
        new("fox",      "Red Fox",        "https://upload.wikimedia.org/wikipedia/commons/thumb/1/16/Fox_-_British_Wildlife_Centre_%2817429406401%29.jpg/320px-Fox_-_British_Wildlife_Centre_%2817429406401%29.jpg", "🦊"),
        new("owl",      "Snowy Owl",      "https://upload.wikimedia.org/wikipedia/commons/thumb/3/39/Snowy_Owl_%28240866707%29.jpeg/320px-Snowy_Owl_%28240866707%29.jpeg", "🦉"),
        new("wolf",     "Gray Wolf",      "https://upload.wikimedia.org/wikipedia/commons/thumb/5/5f/Kolm%C3%A5rden_Wolf.jpg/320px-Kolm%C3%A5rden_Wolf.jpg", "🐺"),
        new("otter",    "Sea Otter",      "https://upload.wikimedia.org/wikipedia/commons/thumb/0/02/Sea_Otter_%28Enhydra_lutris%29_%2825169790524%29_crop.jpg/320px-Sea_Otter_%28Enhydra_lutris%29_%2825169790524%29_crop.jpg", "🦦"),
        new("panda",    "Giant Panda",    "https://upload.wikimedia.org/wikipedia/commons/thumb/0/0f/Grosser_Panda.JPG/320px-Grosser_Panda.JPG", "🐼"),
        new("lynx",     "Eurasian Lynx",  "https://upload.wikimedia.org/wikipedia/commons/thumb/6/68/Lynx_lynx_poing.jpg/320px-Lynx_lynx_poing.jpg", "🐱"),
        new("tiger",    "Bengal Tiger",   "https://upload.wikimedia.org/wikipedia/commons/thumb/5/56/Tiger.50.jpg/320px-Tiger.50.jpg", "🐯"),
        new("eagle",    "Bald Eagle",     "https://upload.wikimedia.org/wikipedia/commons/thumb/1/1a/About_to_Launch_%2826075320352%29.jpg/320px-About_to_Launch_%2826075320352%29.jpg", "🦅"),
        new("penguin",  "Emperor Penguin","https://upload.wikimedia.org/wikipedia/commons/thumb/0/07/Emperor_Penguin_Manchot_empereur.jpg/320px-Emperor_Penguin_Manchot_empereur.jpg", "🐧"),
        new("koala",    "Koala",          "https://upload.wikimedia.org/wikipedia/commons/thumb/4/49/Koala_climbing_tree.jpg/320px-Koala_climbing_tree.jpg", "🐨"),
        new("dolphin",  "Dolphin",        "https://upload.wikimedia.org/wikipedia/commons/thumb/1/10/Tursiops_truncatus_01.jpg/320px-Tursiops_truncatus_01.jpg", "🐬"),
        new("falcon",   "Peregrine Falcon","https://upload.wikimedia.org/wikipedia/commons/thumb/9/9a/Falco_peregrinus_good_-_Christopher_Watson.jpg/320px-Falco_peregrinus_good_-_Christopher_Watson.jpg", "🐦"),
        new("bear",     "Grizzly Bear",   "https://upload.wikimedia.org/wikipedia/commons/thumb/a/a9/GrizzlyBearJeanBeaufort.jpg/320px-GrizzlyBearJeanBeaufort.jpg", "🐻"),
        new("deer",     "Red Deer",       "https://upload.wikimedia.org/wikipedia/commons/thumb/4/4b/Cervus_elaphus_Luc_Viatour_6.jpg/320px-Cervus_elaphus_Luc_Viatour_6.jpg", "🦌"),
        new("turtle",   "Sea Turtle",     "https://upload.wikimedia.org/wikipedia/commons/thumb/b/bb/Hawaii_turtle_2.JPG/320px-Hawaii_turtle_2.JPG", "🐢"),
        new("octopus",  "Octopus",        "https://upload.wikimedia.org/wikipedia/commons/thumb/5/57/Octopus2.jpg/320px-Octopus2.jpg", "🐙"),
        new("shark",    "White Shark",    "https://upload.wikimedia.org/wikipedia/commons/thumb/5/56/White_shark.jpg/320px-White_shark.jpg", "🦈"),
        new("redpanda", "Red Panda",      "https://upload.wikimedia.org/wikipedia/commons/thumb/f/fe/Ailurus_fulgens_RoterPanda_LesserPanda.jpg/320px-Ailurus_fulgens_RoterPanda_LesserPanda.jpg", "🦝")
    ];

    private sealed class WirePayload
    {
        [JsonPropertyName("v")] public int Version { get; set; } = 2;
        [JsonPropertyName("r")] public string RoomId { get; set; } = string.Empty;
        [JsonPropertyName("rt")] public string? RoomToken { get; set; }
        [JsonPropertyName("db")] public string DbVersion { get; set; } = string.Empty;
        [JsonPropertyName("b")] public List<string> Blocked { get; set; } = new();
        [JsonPropertyName("lm")] public int LockMode { get; set; }
        [JsonPropertyName("ls")] public string? LockSalt { get; set; }
        [JsonPropertyName("lh")] public string? LockHash { get; set; }
        [JsonPropertyName("pub")] public bool AllowPublicLink { get; set; }
        [JsonPropertyName("lp")] public Dictionary<string, int>? LeaderPings { get; set; }
    }

    private readonly object _lock = new();
    private readonly List<SquadMember> _members = new();

    public bool IsActive { get; private set; }
    public bool IsLocalLeader { get; private set; }
    public string? RoomId { get; private set; }
    public string? DisplayShortCode => FormatShortCode(RoomId);
    public string? ShortJoinLink => string.IsNullOrWhiteSpace(RoomId)
        ? null
        : $"{WebSocketPartyRelayClient.DefaultRelayBaseUrl}/open#squad={RoomId}";
    public string? RoomToken { get; private set; }
    public string? ShareCode { get; private set; }
    public string? ShareUri { get; private set; }
    public PartyLockMode ActiveLockMode { get; private set; } = PartyLockMode.None;
    public string? ActiveLockSalt { get; private set; }
    public string? ActiveLockHash { get; private set; }
    public IReadOnlyList<string> ActiveAnimalChoices { get; private set; } = [];
    public bool AllowPublicLinkOnRequest { get; private set; }
    public bool HasRuleMismatchWarning { get; set; }

    /// <summary>
    /// Returns a freshly randomized set of count animals from the 18-animal catalog,
    /// guaranteeing requiredAnimalId is included if provided.
    /// </summary>
    public static List<AnimalLockOption> GetRandomizedAnimalGrid(string? requiredAnimalId = null, int count = 6)
    {
        count = Math.Clamp(count, 2, AnimalCatalog.Count);
        var pool = AnimalCatalog.ToList();
        Shuffle(pool);

        List<AnimalLockOption> chosen = new(count);
        if (!string.IsNullOrWhiteSpace(requiredAnimalId))
        {
            AnimalLockOption? req = pool.FirstOrDefault(a => a.Id.Equals(requiredAnimalId, StringComparison.OrdinalIgnoreCase));
            if (req != null)
            {
                chosen.Add(req);
                pool.Remove(req);
            }
        }

        foreach (AnimalLockOption item in pool)
        {
            if (chosen.Count >= count) break;
            chosen.Add(item);
        }

        Shuffle(chosen);
        return chosen;
    }

    public static List<AnimalLockOption> ResolveAnimalChoicesOrRandom(IReadOnlyList<string>? ids, int count = 6)
    {
        if (ids == null || ids.Count == 0) return GetRandomizedAnimalGrid(null, count);

        var byId = AnimalCatalog.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var resolved = ids
            .Where(id => byId.ContainsKey(id))
            .Select(id => byId[id])
            .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (resolved.Count < 2) return GetRandomizedAnimalGrid(null, count);
        Shuffle(resolved);
        return resolved;
    }

    private static void Shuffle<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    public static string? TryNormalizeShortCode(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        string s = rawInput.Trim();

        const string joinPrefix = "lightwatch://join/";
        const string syncPrefix = "lightwatch://sync/v1/";
        if (s.StartsWith(joinPrefix, StringComparison.OrdinalIgnoreCase)) s = s[joinPrefix.Length..];
        else if (s.StartsWith(syncPrefix, StringComparison.OrdinalIgnoreCase)) s = s[syncPrefix.Length..];
        else if (s.Contains("#squad=", StringComparison.OrdinalIgnoreCase))
        {
            int idx = s.IndexOf("#squad=", StringComparison.OrdinalIgnoreCase);
            s = Uri.UnescapeDataString(s[(idx + 7)..]);
        }

        if (s.StartsWith("LW1-", StringComparison.OrdinalIgnoreCase)) return null;

        string stripped = new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return stripped.Length is >= 6 and <= 8 ? stripped : null;
    }

    public static string? FormatShortCode(string? roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId)) return null;
        string clean = roomId.Trim().ToUpperInvariant();
        return clean.Length == 6 ? $"{clean[..3]}-{clean[3..]}" : clean;
    }

    public static string GenerateShortRoomCode(int length = 6)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(length);
        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = SafeAlphabet[bytes[i] % SafeAlphabet.Length];
        }
        return new string(chars);
    }

    public IReadOnlyList<SquadMember> GetMembersSnapshot()
    {
        lock (_lock) { return _members.ToArray(); }
    }

    public void ApplyRemoteRoster(IReadOnlyList<SquadMember> remoteMembers, bool hasRuleMismatch, string? localClientId = null)
    {
        lock (_lock)
        {
            if (!IsActive || remoteMembers.Count == 0) return;

            _members.Clear();
            foreach (SquadMember m in remoteMembers.Take(MaxSquadSize))
            {
                _members.Add(m);
            }
            HasRuleMismatchWarning = hasRuleMismatch;

            if (!string.IsNullOrWhiteSpace(localClientId))
            {
                SquadMember? self = _members.FirstOrDefault(m =>
                    string.Equals(m.ClientId, localClientId, StringComparison.OrdinalIgnoreCase));
                if (self != null)
                {
                    IsLocalLeader = string.Equals(self.Role, "LEADER", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    /// <summary>
    /// Updates lock settings on an already-active squad room (leader only).
    /// </summary>
    public (string? Salt, string? Hash, IReadOnlyList<string> AnimalChoices) UpdateActiveLock(
        PartyLockMode newMode,
        string? lockSecret,
        bool allowPublicLink,
        IReadOnlyList<string>? animalChoices = null)
    {
        string? salt = null;
        string? hash = null;
        IReadOnlyList<string> choices = [];

        if (newMode != PartyLockMode.None)
        {
            if (string.IsNullOrWhiteSpace(lockSecret))
            {
                throw new ArgumentException("A passcode or secret animal must be chosen when Party Lock is enabled.");
            }
            salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            hash = ComputeLockHash(salt, lockSecret);
            if (newMode == PartyLockMode.AnimalPicture)
            {
                choices = animalChoices != null && animalChoices.Contains(lockSecret, StringComparer.OrdinalIgnoreCase)
                    ? animalChoices.ToArray()
                    : GetRandomizedAnimalGrid(lockSecret, 6).Select(a => a.Id).ToArray();
            }
        }

        lock (_lock)
        {
            ActiveLockMode = newMode;
            ActiveLockSalt = salt;
            ActiveLockHash = hash;
            ActiveAnimalChoices = choices;
            AllowPublicLinkOnRequest = allowPublicLink;
        }

        return (salt, hash, choices);
    }

    public void ApplyRemoteAuthMetadata(PartyLockMode mode, bool allowPublic)
    {
        lock (_lock)
        {
            ActiveLockMode = mode;
            AllowPublicLinkOnRequest = allowPublic;
        }
    }

    public SquadShareResult CreateShareCode(
        string dbVersion,
        IEnumerable<string> blockedCodes,
        string leaderLabel = "Squad Leader",
        PartyLockMode lockMode = PartyLockMode.None,
        string? lockSecret = null,
        bool allowPublicLinkOnRequest = false,
        string leaderAccentColorHex = "#D9B35F",
        string? leaderAvatarUrl = null,
        IReadOnlyDictionary<string, double>? leaderPings = null,
        IReadOnlyList<string>? animalChoices = null,
        string? leaderDiscordUserId = null,
        string? leaderClientId = null)
    {
        List<string> normalized = blockedCodes
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        string? salt = null;
        string? hash = null;
        IReadOnlyList<string> resolvedChoices = [];
        if (lockMode != PartyLockMode.None)
        {
            if (string.IsNullOrWhiteSpace(lockSecret))
            {
                throw new ArgumentException("A passcode or secret animal must be chosen when Party Lock is enabled.");
            }
            salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            hash = ComputeLockHash(salt, lockSecret);
            if (lockMode == PartyLockMode.AnimalPicture)
            {
                resolvedChoices = animalChoices != null && animalChoices.Contains(lockSecret, StringComparer.OrdinalIgnoreCase)
                    ? animalChoices.ToArray()
                    : GetRandomizedAnimalGrid(lockSecret, 6).Select(a => a.Id).ToArray();
            }
        }

        string roomId = GenerateShortRoomCode(6);
        string roomToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var payload = new WirePayload
        {
            Version = 2,
            RoomId = roomId,
            RoomToken = roomToken,
            DbVersion = dbVersion,
            Blocked = normalized,
            LockMode = (int)lockMode,
            LockSalt = salt,
            LockHash = hash,
            AllowPublicLink = allowPublicLinkOnRequest,
            LeaderPings = leaderPings != null && leaderPings.Count > 0
                ? leaderPings.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => (int)Math.Round(kv.Value))
                : null
        };

        string b64 = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
        string checksum = ComputeShortChecksum(b64);
        string code = $"LW1-{b64}-{checksum}";
        string uri = $"lightwatch://sync/v1/{code}";

        lock (_lock)
        {
            IsActive = true;
            IsLocalLeader = true;
            RoomId = roomId;
            RoomToken = roomToken;
            ShareCode = code;
            ShareUri = uri;
            ActiveLockMode = lockMode;
            ActiveLockSalt = salt;
            ActiveLockHash = hash;
            ActiveAnimalChoices = resolvedChoices;
            AllowPublicLinkOnRequest = allowPublicLinkOnRequest;
            HasRuleMismatchWarning = false;

            _members.Clear();
            _members.Add(new SquadMember
            {
                Slot = 1,
                ClientId = leaderClientId ?? string.Empty,
                DiscordUserId = leaderDiscordUserId,
                Label = string.IsNullOrWhiteSpace(leaderLabel) ? "Squad Leader" : leaderLabel.Trim(),
                Role = "LEADER",
                AccentColorHex = leaderAccentColorHex,
                AvatarUrl = leaderAvatarUrl,
                PingByDatacenter = leaderPings != null
                    ? new Dictionary<string, double>(leaderPings, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            });
        }

        return new SquadShareResult(
            roomId, code, uri, dbVersion, normalized, lockMode,
            allowPublicLinkOnRequest, roomToken, FormatShortCode(roomId) ?? roomId);
    }

    public SquadImportResult ActivateJoinedShortRoom(
        string roomId,
        string roomToken,
        string remoteDbVersion,
        IEnumerable<string> remoteBlockedCodes,
        PartyLockMode lockMode,
        bool allowPublicLink,
        string leaderLabel,
        ServerDatabase localDb,
        string memberLabel,
        string memberAccentColorHex,
        string? memberAvatarUrl,
        IReadOnlyDictionary<string, double>? memberPings,
        string? memberDiscordUserId = null,
        string? memberClientId = null,
        IEnumerable<string>? remotePreferredCodes = null)
    {
        var validCodes = new HashSet<string>(localDb.Datacenters.Select(d => d.Code), StringComparer.OrdinalIgnoreCase);
        List<string> acceptedBlocks = remoteBlockedCodes
            .Where(c => validCodes.Contains(c))
            .Select(c => c.ToLowerInvariant())
            .Distinct()
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        string cleanRoom = roomId.Trim().ToUpperInvariant();

        lock (_lock)
        {
            IsActive = true;
            IsLocalLeader = false;
            RoomId = cleanRoom;
            RoomToken = roomToken;
            ShareCode = FormatShortCode(cleanRoom);
            ShareUri = $"lightwatch://join/{cleanRoom}";
            ActiveLockMode = lockMode;
            ActiveLockSalt = null;
            ActiveLockHash = null;
            ActiveAnimalChoices = [];
            AllowPublicLinkOnRequest = allowPublicLink;
            HasRuleMismatchWarning = false;

            _members.Clear();
            _members.Add(new SquadMember
            {
                Slot = 1,
                Label = string.IsNullOrWhiteSpace(leaderLabel) ? "Party Leader" : leaderLabel.Trim(),
                Role = "LEADER",
                AccentColorHex = "#D9B35F"
            });
            _members.Add(new SquadMember
            {
                Slot = 2,
                ClientId = memberClientId ?? string.Empty,
                DiscordUserId = memberDiscordUserId,
                Label = string.IsNullOrWhiteSpace(memberLabel) ? "Teammate" : memberLabel.Trim(),
                Role = "MEMBER",
                AccentColorHex = memberAccentColorHex,
                AvatarUrl = memberAvatarUrl,
                PingByDatacenter = memberPings != null
                    ? new Dictionary<string, double>(memberPings, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            });
        }

        bool dbMatches = string.Equals(remoteDbVersion, localDb.DbVersion, StringComparison.OrdinalIgnoreCase);
        List<string> acceptedPreferred = (remotePreferredCodes ?? [])
            .Where(c => validCodes.Contains(c))
            .Select(c => c.ToLowerInvariant())
            .Distinct()
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
        return new SquadImportResult(cleanRoom, remoteDbVersion, acceptedBlocks, dbMatches, lockMode, allowPublicLink, roomToken, acceptedPreferred);
    }

    public static SquadCodeInspection InspectShareCode(string rawCodeOrUri)
    {
        try
        {
            WirePayload payload = DecodeWirePayload(rawCodeOrUri);
            PartyLockMode mode = Enum.IsDefined(typeof(PartyLockMode), payload.LockMode)
                ? (PartyLockMode)payload.LockMode
                : PartyLockMode.None;

            return new SquadCodeInspection(
                Valid: true,
                RoomId: payload.RoomId,
                DbVersion: payload.DbVersion,
                BlockedCount: payload.Blocked.Count,
                LockMode: mode,
                AllowPublicLinkOnRequest: payload.AllowPublicLink,
                Error: null);
        }
        catch (Exception ex)
        {
            return new SquadCodeInspection(false, string.Empty, string.Empty, 0, PartyLockMode.None, false, ex.Message);
        }
    }

    public SquadImportResult ImportShareCode(
        string rawCodeOrUri,
        ServerDatabase localDb,
        string memberLabel = "Teammate",
        string? unlockSecret = null,
        string memberAccentColorHex = "#28C8FF",
        string? memberAvatarUrl = null,
        IReadOnlyDictionary<string, double>? memberPings = null)
    {
        WirePayload payload = DecodeWirePayload(rawCodeOrUri);
        PartyLockMode mode = Enum.IsDefined(typeof(PartyLockMode), payload.LockMode)
            ? (PartyLockMode)payload.LockMode
            : PartyLockMode.None;

        if (mode != PartyLockMode.None)
        {
            if (string.IsNullOrWhiteSpace(unlockSecret))
            {
                throw new UnauthorizedAccessException(mode == PartyLockMode.AnimalPicture
                    ? "This party is protected by an Animal Picture Lock — pick the secret animal."
                    : "This party is protected by a Passcode — enter the party passcode.");
            }

            string expectedHash = ComputeLockHash(payload.LockSalt ?? string.Empty, unlockSecret);
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expectedHash),
                    Encoding.UTF8.GetBytes(payload.LockHash ?? string.Empty)))
            {
                throw new UnauthorizedAccessException(mode == PartyLockMode.AnimalPicture
                    ? "Wrong animal selected — ask your party leader for the right picture."
                    : "Incorrect party passcode — please try again.");
            }
        }

        var validCodes = new HashSet<string>(localDb.Datacenters.Select(d => d.Code), StringComparer.OrdinalIgnoreCase);
        List<string> acceptedBlocks = payload.Blocked
            .Where(c => validCodes.Contains(c))
            .Select(c => c.ToLowerInvariant())
            .Distinct()
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        string cleanCode = ExtractCleanCode(rawCodeOrUri);
        string resolvedToken = !string.IsNullOrWhiteSpace(payload.RoomToken)
            ? payload.RoomToken.Trim()
            : DeriveFallbackRoomToken(payload.RoomId, cleanCode);

        lock (_lock)
        {
            IsActive = true;
            IsLocalLeader = false;
            RoomId = payload.RoomId;
            RoomToken = resolvedToken;
            ShareCode = cleanCode;
            ShareUri = $"lightwatch://sync/v1/{cleanCode}";
            ActiveLockMode = mode;
            ActiveLockSalt = payload.LockSalt;
            ActiveLockHash = payload.LockHash;
            ActiveAnimalChoices = [];
            AllowPublicLinkOnRequest = payload.AllowPublicLink;
            HasRuleMismatchWarning = false;

            _members.Clear();
            _members.Add(new SquadMember
            {
                Slot = 1,
                Label = "Party Leader",
                Role = "LEADER",
                AccentColorHex = "#D9B35F",
                PingByDatacenter = payload.LeaderPings != null
                    ? payload.LeaderPings.ToDictionary(kv => kv.Key, kv => (double)kv.Value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            });
            _members.Add(new SquadMember
            {
                Slot = 2,
                Label = string.IsNullOrWhiteSpace(memberLabel) ? "Teammate" : memberLabel.Trim(),
                Role = "MEMBER",
                AccentColorHex = memberAccentColorHex,
                AvatarUrl = memberAvatarUrl,
                PingByDatacenter = memberPings != null
                    ? new Dictionary<string, double>(memberPings, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            });
        }

        bool dbMatches = string.Equals(payload.DbVersion, localDb.DbVersion, StringComparison.OrdinalIgnoreCase);
        return new SquadImportResult(payload.RoomId, payload.DbVersion, acceptedBlocks, dbMatches, mode, payload.AllowPublicLink, resolvedToken);
    }

    public SquadAddMemberResult AddTeammate(
        string label,
        string accentColorHex = "#28C8FF",
        IReadOnlyDictionary<string, double>? pingSnapshot = null)
    {
        lock (_lock)
        {
            if (!IsActive)
            {
                return new SquadAddMemberResult(false, _members.Count, MaxSquadSize, "Create or join a party first.");
            }

            if (_members.Count >= MaxSquadSize)
            {
                return new SquadAddMemberResult(false, _members.Count, MaxSquadSize, $"Party is full ({MaxSquadSize}/{MaxSquadSize} players max).");
            }

            int nextSlot = _members.Count + 1;
            string cleanName = string.IsNullOrWhiteSpace(label) ? $"Teammate {nextSlot}" : label.Trim();
            _members.Add(new SquadMember
            {
                Slot = nextSlot,
                Label = cleanName,
                Role = "MEMBER",
                AccentColorHex = accentColorHex,
                PingByDatacenter = pingSnapshot != null
                    ? new Dictionary<string, double>(pingSnapshot, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            });

            return new SquadAddMemberResult(true, _members.Count, MaxSquadSize, $"Added {cleanName} (slot {nextSlot}/{MaxSquadSize}).");
        }
    }

    public void UpdateLocalMemberPings(IReadOnlyDictionary<string, double> pings)
    {
        lock (_lock)
        {
            if (_members.Count == 0 || pings.Count == 0) return;

            SquadMember target = _members.Count == 1 ? _members[0] : _members[^1];
            foreach (var kv in pings)
            {
                target.PingByDatacenter[kv.Key] = kv.Value;
            }
        }
    }

    public PartyServerPrediction? PredictPartyMatchServer(
        ServerDatabase db,
        IReadOnlyCollection<string> blockedCodes,
        IReadOnlyDictionary<string, double>? localFallbackPings = null)
    {
        List<Dictionary<string, double>> memberVectors;
        lock (_lock)
        {
            memberVectors = _members
                .Where(m => m.PingByDatacenter.Count > 0)
                .Select(m => m.PingByDatacenter)
                .ToList();
        }

        if (memberVectors.Count == 0 && localFallbackPings != null && localFallbackPings.Count > 0)
        {
            memberVectors.Add(new Dictionary<string, double>(localFallbackPings, StringComparer.OrdinalIgnoreCase));
        }

        if (memberVectors.Count == 0) return null;

        var blockedSet = new HashSet<string>(blockedCodes, StringComparer.OrdinalIgnoreCase);
        PartyServerPrediction? best = null;

        foreach (DatacenterEntry dc in db.Datacenters)
        {
            if (blockedSet.Contains(dc.Code)) continue;
            if (dc.Code.Equals("icn1", StringComparison.OrdinalIgnoreCase)) continue;

            var pingsForDc = new List<double>();
            foreach (var vec in memberVectors)
            {
                if (vec.TryGetValue(dc.Code, out double ms) && ms > 0 && ms < 999)
                {
                    pingsForDc.Add(ms);
                }
            }

            if (pingsForDc.Count == 0) continue;

            double avg = pingsForDc.Average();
            double max = pingsForDc.Max();
            double score = (0.6 * avg) + (0.4 * max);

            if (best == null || score < best.CompositeScore)
            {
                best = new PartyServerPrediction(
                    DatacenterCode: dc.Code,
                    DisplayName: dc.DisplayName.Split('(')[0].Trim(),
                    GroupAvgPingMs: Math.Round(avg, 0),
                    GroupMaxPingMs: Math.Round(max, 0),
                    CompositeScore: Math.Round(score, 1),
                    PlayersSampled: pingsForDc.Count);
            }
        }

        return best;
    }

    public void LeaveSquad()
    {
        lock (_lock)
        {
            IsActive = false;
            IsLocalLeader = false;
            RoomId = null;
            RoomToken = null;
            ShareCode = null;
            ShareUri = null;
            ActiveLockMode = PartyLockMode.None;
            ActiveLockSalt = null;
            ActiveLockHash = null;
            ActiveAnimalChoices = [];
            AllowPublicLinkOnRequest = false;
            HasRuleMismatchWarning = false;
            _members.Clear();
        }
    }

    private static string DeriveFallbackRoomToken(string roomId, string cleanCode)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"LW-ROOM-V2:{roomId}:{cleanCode}"));
        return Convert.ToHexString(hash)[..32];
    }

    private static string ExtractCleanCode(string rawCodeOrUri)
    {
        string trimmed = rawCodeOrUri.Trim();
        const string prefix = "lightwatch://sync/v1/";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[prefix.Length..];
        }
        return trimmed;
    }

    private static WirePayload DecodeWirePayload(string rawCodeOrUri)
    {
        string clean = ExtractCleanCode(rawCodeOrUri);
        if (!clean.StartsWith("LW1-", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Invite code must start with LW1- or be a 6-character party code.");
        }

        string body = clean[4..];
        int lastDash = body.LastIndexOf('-');
        if (lastDash <= 0)
        {
            throw new FormatException("Invite code is missing its integrity checksum.");
        }

        string b64 = body[..lastDash];
        string providedCheck = body[(lastDash + 1)..];
        string expectedCheck = ComputeShortChecksum(b64);

        if (!string.Equals(providedCheck, expectedCheck, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Invite code checksum mismatch — code may be truncated or tampered.");
        }

        byte[] jsonBytes = Base64UrlDecode(b64);
        WirePayload? payload = JsonSerializer.Deserialize<WirePayload>(jsonBytes);
        if (payload == null || string.IsNullOrWhiteSpace(payload.RoomId))
        {
            throw new InvalidDataException("Invite payload is malformed.");
        }

        return payload;
    }

    private static string ComputeLockHash(string salt, string secret)
    {
        string normalized = $"{salt.Trim().ToUpperInvariant()}:{secret.Trim().ToLowerInvariant()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16];
    }

    private static string ComputeShortChecksum(string data)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(hash)[..4];
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string b64Url)
    {
        string s = b64Url.Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        return Convert.FromBase64String(s);
    }
}