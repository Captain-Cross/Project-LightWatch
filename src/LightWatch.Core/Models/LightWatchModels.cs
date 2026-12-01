// File: Project-LightWatch-App/src/LightWatch.Core/Models/LightWatchModels.cs
// Purpose: Strongly typed data contracts shared across LightWatch.Core and LightWatch.App.

using System.Text.Json.Serialization;

namespace LightWatch.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerSelectionState
{
    Default = 0,
    Preferred = 1,
    Blocked = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PartyLockMode
{
    None = 0,
    Passcode = 1,
    AnimalPicture = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationTriggerType
{
    PingTestDone,
    NewServerFound,
    ProfileChanged,
    PanicDeactivated,
    PartyActivity,
    GameLaunched,
    GameClosed,
    GameStarted,
    GameEnded,
    RecoverySuggestion
}

public sealed class ServerDatabase
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "1.0.0";

    [JsonPropertyName("db_version")]
    public string DbVersion { get; set; } = "unknown";

    [JsonPropertyName("generated_utc")]
    public string GeneratedUtc { get; set; } = string.Empty;

    [JsonPropertyName("signature_algorithm")]
    public string SignatureAlgorithm { get; set; } = "Ed25519";

    [JsonPropertyName("datacenters")]
    public List<DatacenterEntry> Datacenters { get; set; } = new();
}

public sealed class DatacenterEntry
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("region_group")]
    public string RegionGroup { get; set; } = string.Empty;

    [JsonPropertyName("country_code")]
    public string CountryCode { get; set; } = string.Empty;

    [JsonPropertyName("map_x")]
    public double MapX { get; set; } = 0.5;

    [JsonPropertyName("map_y")]
    public double MapY { get; set; } = 0.5;

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("gcp_region")]
    public string? GcpRegion { get; set; }

    [JsonPropertyName("asn")]
    public string Asn { get; set; } = string.Empty;

    [JsonPropertyName("probe_endpoint")]
    public ProbeEndpoint? ProbeEndpoint { get; set; }

    [JsonPropertyName("cidrs_v4")]
    public List<string> CidrsV4 { get; set; } = new();

    [JsonPropertyName("cidrs_v6")]
    public List<string> CidrsV6 { get; set; } = new();

        [JsonPropertyName("confidence_score")]
    public double ConfidenceScore { get; set; } = 0.85;

    [JsonPropertyName("reliability_score")]
    public int ReliabilityScore { get; set; } = 85;

    [JsonPropertyName("community_upvotes")]
    public int CommunityUpvotes { get; set; }

    [JsonPropertyName("community_downvotes")]
    public int CommunityDownvotes { get; set; }

    [JsonPropertyName("community_leaks")]
    public int CommunityLeaks { get; set; }

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = string.Empty;
}

public sealed class ProbeEndpoint
{
    [JsonPropertyName("host")]
    public string Host { get; set; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; set; } = 443;

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "TCP";
}

public sealed class ServerProfile
{
    [JsonPropertyName("slot")]
    public int Slot { get; set; } = 1; // 1, 2, or 3

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Profile 1";

    [JsonPropertyName("server_states")]
    public Dictionary<string, ServerSelectionState> ServerStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("is_default_on_launch")]
    public bool IsDefaultOnLaunch { get; set; }
}

public sealed class HotkeyBinding
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("ctrl")]
    public bool Ctrl { get; set; }

    [JsonPropertyName("alt")]
    public bool Alt { get; set; }

    [JsonPropertyName("shift")]
    public bool Shift { get; set; }

    [JsonPropertyName("require_right_modifiers")]
    public bool RequireRightModifiers { get; set; }

    [JsonPropertyName("vkey")]
    public ushort VKey { get; set; }

    [JsonPropertyName("allow_numpad_alias")]
    public bool AllowNumpadAlias { get; set; }

    [JsonPropertyName("context_only_new_ip")]
    public bool ContextOnlyNewIp { get; set; }

    [JsonPropertyName("display_label")]
    public string DisplayLabel { get; set; } = string.Empty;
}

public sealed class MatchTeammate
{
    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = "Teammate 1";

    [JsonPropertyName("discord_linked")]
    public bool DiscordLinked { get; set; }

    [JsonPropertyName("discord_user_id")]
    public string? DiscordUserId { get; set; }

    [JsonPropertyName("avatar_url")]
    public string? AvatarUrl { get; set; }

    [JsonPropertyName("accent_color_hex")]
    public string AccentColorHex { get; set; } = "#28C8FF";
}

public sealed class TeamUpHistoryEntry
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("timestamp_utc")]
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("room_id")]
    public string RoomId { get; set; } = string.Empty;

    [JsonPropertyName("teammates")]
    public List<MatchTeammate> Teammates { get; set; } = new();

    [JsonPropertyName("matches_played")]
    public int MatchesPlayed { get; set; }
}

public sealed class AppSettings
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; set; } = "2.4.0";

    [JsonPropertyName("has_completed_onboarding")]
    public bool HasCompletedOnboarding { get; set; } = false;

    [JsonPropertyName("prompt_restore_last_blockers_on_launch")]
    public bool PromptRestoreLastBlockersOnLaunch { get; set; } = true;

    [JsonPropertyName("auto_restore_last_blockers")]
    public bool? AutoRestoreLastBlockers { get; set; }

    [JsonPropertyName("pin_to_last_cpu_thread")]
    public bool PinToLastCpuThread { get; set; } = true;

    [JsonPropertyName("enable_eco_qos_when_idle")]
    public bool EnableEcoQoSWhenIdle { get; set; } = true;

    [JsonPropertyName("enable_resource_caps")]
    public bool EnableResourceCaps { get; set; } = true;

    [JsonPropertyName("strict_relay_containment")]
    public bool StrictRelayContainment { get; set; } = false;

    [JsonPropertyName("advanced_log_mode")]
    public bool AdvancedLogMode { get; set; } = false;

    [JsonPropertyName("dynamic_blocked_subnets")]
    public List<string> DynamicBlockedSubnets { get; set; } = new();

    [JsonPropertyName("audio_feedback_enabled")]
    public bool AudioFeedbackEnabled { get; set; } = true;

    [JsonPropertyName("audio_cue_mode")]
    public string AudioCueMode { get; set; } = "Both"; // Both | VoiceOnly | ChimesOnly

    [JsonPropertyName("audio_volume")]
    public double AudioVolume { get; set; } = 0.85;

    [JsonPropertyName("auto_arm_on_overwatch_launch")]
    public bool AutoArmOnOverwatchLaunch { get; set; } = false;

    [JsonPropertyName("launch_at_windows_startup")]
    public bool LaunchAtWindowsStartup { get; set; } = false;

    [JsonPropertyName("minimize_to_tray")]
    public bool MinimizeToTray { get; set; } = true;

    [JsonPropertyName("backdrop_style")]
    public string BackdropStyle { get; set; } = "MicaAlt";

    [JsonPropertyName("remote_db_url")]
    public string RemoteDbUrl { get; set; } = "https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json";

    [JsonPropertyName("remote_db_sig_url")]
    public string RemoteDbSigUrl { get; set; } = "https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json.sig";

    [JsonPropertyName("ed25519_public_key_b64")]
    public string Ed25519PublicKeyB64 { get; set; } = "REPLACE_WITH_PRODUCTION_ED25519_PUBLIC_KEY_B64";

    [JsonPropertyName("telemetry_sealed_box_pubkey_b64")]
    public string TelemetrySealedBoxPubKeyB64 { get; set; } = "REPLACE_WITH_PRODUCTION_P256_PUBLIC_KEY_B64";

    [JsonPropertyName("last_db_sync_utc")]
    public DateTime? LastDbSyncUtc { get; set; }

    [JsonPropertyName("samples_per_datacenter")]
    public int SamplesPerDatacenter { get; set; } = 20;

    [JsonPropertyName("custom_overwatch_paths")]
    public List<string> CustomOverwatchPaths { get; set; } = new();

    [JsonPropertyName("current_game_mode_tag")]
    public string CurrentGameModeTag { get; set; } = "Competitive";

    [JsonPropertyName("last_armed_block_codes")]
    public List<string> LastArmedBlockCodes { get; set; } = new();

    [JsonPropertyName("server_states")]
    public Dictionary<string, ServerSelectionState> ServerStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("last_session_server_states")]
    public Dictionary<string, ServerSelectionState> LastSessionServerStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("active_profile_slot")]
    public int? ActiveProfileSlot { get; set; }

    [JsonPropertyName("profiles")]
    public List<ServerProfile> Profiles { get; set; } = CreateDefaultProfiles();

    [JsonPropertyName("custom_hotkeys")]
    public List<HotkeyBinding> CustomHotkeys { get; set; } = new();

    [JsonPropertyName("strip_traceroute_initial_hops")]
    public int StripTracerouteInitialHops { get; set; } = 4;

    // Invite Identity & Party Link Preferences
    [JsonPropertyName("use_discord_profile_identity")]
    public bool UseDiscordProfileIdentity { get; set; } = true;

    [JsonPropertyName("custom_display_name")]
    public string CustomDisplayName { get; set; } = "Agent";

    [JsonPropertyName("custom_accent_color_hex")]
    public string CustomAccentColorHex { get; set; } = "#28C8FF";

    [JsonPropertyName("allow_public_party_link_on_request")]
    public bool AllowPublicPartyLinkOnRequest { get; set; } = false;

    // LWDB Discord zero-OAuth bind state (public display name & avatar URL only — no OAuth token)
        [JsonPropertyName("discord_user_id")]
    public string? DiscordUserId { get; set; }

    [JsonPropertyName("discord_username")]
    public string? DiscordUsername { get; set; }

    [JsonPropertyName("discord_guild_id")]
    public string? DiscordGuildId { get; set; }

    [JsonPropertyName("discord_action_token")]
    public string? DiscordActionToken { get; set; }

    [JsonPropertyName("discord_callsign")]
    public string? DiscordCallsign { get; set; }

    [JsonPropertyName("discord_avatar_url")]
    public string? DiscordAvatarUrl { get; set; }

    [JsonPropertyName("discord_derived_color_hex")]
    public string DiscordDerivedColorHex { get; set; } = "#5865F2";

    [JsonPropertyName("team_up_history")]
    public List<TeamUpHistoryEntry> TeamUpHistory { get; set; } = new();

    public static List<ServerProfile> CreateDefaultProfiles() =>
    [
        new ServerProfile
        {
            Slot = 1,
            Name = "East Asia",
            ServerStates = new Dictionary<string, ServerSelectionState>(StringComparer.OrdinalIgnoreCase)
            {
                ["gtk1"] = ServerSelectionState.Preferred,
                ["gsg1"] = ServerSelectionState.Preferred,
                ["tpe1"] = ServerSelectionState.Preferred
            }
        },
        new ServerProfile
        {
            Slot = 2,
            Name = "EU Ranked",
            ServerStates = new Dictionary<string, ServerSelectionState>(StringComparer.OrdinalIgnoreCase)
            {
                ["ams1"] = ServerSelectionState.Preferred,
                ["cdg1"] = ServerSelectionState.Preferred,
                ["gew2"] = ServerSelectionState.Preferred,
                ["gen1"] = ServerSelectionState.Preferred
            }
        },
        new ServerProfile
        {
            Slot = 3,
            Name = "Custom",
            ServerStates = new Dictionary<string, ServerSelectionState>(StringComparer.OrdinalIgnoreCase)
        }
    ];
}

public sealed class ProbeResult
{
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RegionGroup { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string? ResolvedIp { get; set; }
    public int SamplesRequested { get; set; }
    public int SamplesSucceeded { get; set; }
    public int SamplesLost { get; set; }
    public double LossPercent { get; set; }
    public double AvgMs { get; set; } = -1;
    public double MinMs { get; set; } = -1;
    public double MaxMs { get; set; } = -1;
    public double JitterMs { get; set; } = -1;
    public double ConfidenceScore { get; set; }
    public bool Reachable { get; set; }
    public bool IsDegraded { get; set; }
    public string? ErrorNote { get; set; }
}

public sealed class TraceHop
{
    public int HopNumber { get; set; }
    public string HopIp { get; set; } = "*";
    public long RttMs { get; set; } = -1;
    public string Status { get; set; } = string.Empty;
}

public sealed class RawTracerouteRecord
{
    public string TargetKey { get; set; } = string.Empty;
    public string TargetHostOrIp { get; set; } = string.Empty;
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public bool IsSanitized { get; set; }
    public List<TraceHop> Hops { get; set; } = new();
}

public sealed class ResolvedDatacenterInfo
{
    public string RemoteIp { get; set; } = string.Empty;
    public string DatacenterCode { get; set; } = "UNKNOWN";
    public string DisplayName { get; set; } = "Unmapped / New Spillover Subnet";
    public string Provider { get; set; } = "Unknown";
    public string Asn { get; set; } = "Unknown";
    public string? MatchedCidr { get; set; }
    public bool IsUnmappedIp { get; set; } = true;
}

public sealed class MatchRecord
{
        public string MatchId { get; set; } = Guid.NewGuid().ToString("N");
    public string? RoomId { get; set; }
    public DateTime StartUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndUtc { get; set; }
    public double DurationSeconds { get; set; }
    public string RemoteIp { get; set; } = string.Empty;
    public int RemotePort { get; set; }
    public string DetectedDatacenter { get; set; } = "UNKNOWN";
    public string DisplayName { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string? MatchedCidr { get; set; }
    public bool IsUnmappedIp { get; set; }
    public bool IsRelayedConnection { get; set; }
    public string? RelayPtrHostname { get; set; }
    public bool BlockedDatacenterLeak { get; set; }
    public string GameModeTag { get; set; } = "Competitive";
    public List<string> ActiveBlockedDatacenters { get; set; } = new();
    public List<MatchTeammate> Teammates { get; set; } = new();
    public long TotalPackets { get; set; }
    public long TotalBytes { get; set; }
    public string? UserFeedback { get; set; }
    public string? UserConfirmedServerCode { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}


