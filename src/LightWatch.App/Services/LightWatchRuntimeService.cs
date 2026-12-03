// File: Project-LightWatch-App/src/LightWatch.App/Services/LightWatchRuntimeService.cs
// Purpose: Central Pass D1 runtime orchestrator — thread-safe Settings access, Cloud + LWS
//          ServerIntelHub reliability sync & zero-PII feedback, BlizzardRelayService (30m refresh),
//          live Squad management (Disband/Kick/Promote/UpdateLock), TeamSpeak-style audio cues,
//          progressive ping streaming, Stage-2 New-IP guesses, and non-blocking shutdown.

using System.Net;
using System.Net.Sockets;
using LightWatch.Core.Audio;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Models;
using LightWatch.Core.Native;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using LightWatch.Core.Storage;

namespace LightWatch.App.Services;

public sealed record NotificationActionOption(string Key, string Label, bool IsPrimary = false);

public sealed class InAppNotificationRequest
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public NotificationTriggerType Trigger { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public bool RequiresResponse { get; init; }
    public int AutoDismissMs { get; init; } = 4200;
    public List<NotificationActionOption> Actions { get; init; } = new();
    public Action<string>? OnActionSelected { get; init; }
    public Action? OnDismissed { get; init; }
}

public sealed record LocalPlayerIdentity(
    string DisplayName,
    string AccentColorHex,
    string? AvatarUrl,
    bool IsDiscordProfile);

public sealed class LightWatchRuntimeService : IDisposable
{
    private readonly ServerDatabaseService _dbService = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _debounceLock = new();
    private readonly object _settingsLock = new();
    private readonly HashSet<string> _knownRosterClientIds = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _wfpDebounceCts;
    private Task? _backgroundLoopTask;
    private bool _initialized;
    private bool _disposed;
    private bool _rosterHydrated;
    private bool _wasOverwatchRunning;
    private bool _autoArmedThisLaunch;
    private bool _syncDeferredUntilMatchEnd;
    private bool _hasPendingMatchEndWfpApply;
    private bool _midMatchPromptShownForActiveMatch;
    private DateTime _lastAutoSyncCheckUtc = DateTime.UtcNow;
    private DateTime _lastRamTrimCheckUtc = DateTime.UtcNow;
    private DateTime _lastBnetRefreshUtc = DateTime.UtcNow;
    private DateTime _lastLocalPanicUtc = DateTime.MinValue;

    // Multi-downvote session recovery tracking
    private int _sessionDownvoteOrExcludeCount;
    private bool _recoveryPromptShownThisSession;
    private readonly HashSet<string> _sessionFlaggedIps = new(StringComparer.OrdinalIgnoreCase);

    // Preserved state for Reconnect after Panic Reset clears rows to Default
    private Dictionary<string, ServerSelectionState>? _prePanicStates;
    private int? _prePanicProfileSlot;

    // Active New-IP 2-Stage prompt context (gates Ctrl+Alt+1..4 and Ctrl+Alt+Down)
    private MatchRecord? _activeNewIpMatch;
    private List<string> _activeNewIpCandidateCodes = new();
    private bool _isNewIpStage2;

    public string AppBaseDirectory { get; }
    public string LocalDbPath { get; }
    public string CloudCachePath { get; }
    public string LocalHistoryPath { get; }
    public string SettingsPath { get; }
    public string ExportsDirectory { get; }
    public string AudioDirectory { get; }
    public string FlagsDirectory { get; }

    public EnvironmentStatus Environment { get; private set; }
    public CpuIsolationResult? CpuIsolation { get; private set; }
    public AppSettings Settings { get; private set; }
    public ServerDatabase Database { get; private set; }
    public List<string> OverwatchExePaths { get; set; } = new();

    public WfpController Wfp { get; } = new();
    public OwEtwMatchMonitor MatchMonitor { get; } = new();
    public RawInputHotkeyListener Hotkeys { get; } = new();
    public ProberEngine Prober { get; } = new();
    public CloudRangeSyncService CloudSync { get; } = new();
    public ResourceGuardService Resources { get; } = new();
    public LiveLogService Logs { get; } = new();
    public LocalHistoryService History { get; }
    public AudioCueService Audio { get; } = new();
    public SquadConfigCodec SquadCodec { get; } = new();
    public WebSocketPartyRelayClient LiveRelay { get; } = new();

    public string FilterState { get; private set; } = "MONITOR_ONLY";
    public string EstimatedRegion { get; private set; } = "Unknown";
    public LatencySweepReport? LastSweep { get; private set; }
    public CloudFeedSyncResult? LastCloudSync { get; private set; }
    public List<MatchRecord> PendingDownvotes { get; } = new();

    // Events consumed by MainWindow & Views
    public event Action<InAppNotificationRequest>? NotificationRequested;
    public event Action? DismissNewIpNotificationRequested;
    public event Action<string>? FilterStateChanged;
    public event Action? ServerStatesChanged;
    public event Action<int?>? ActiveProfileChanged;
    public event Action<string>? GameModeChanged;
    public event Action<MatchRecord?>? ActiveMatchChanged;
    public event Action<ProbeResult>? ServerProbed;
    public event Action<LatencySweepReport>? SweepCompleted;
    public event Action<RelayConnectionState>? RelayConnectionStateChanged;
    public event Action? DiscordIdentityChanged;
    public event Action? PendingDownvotesChanged;
    public event Action? PartyRosterChanged;
    public event Action? DatabaseUpdated;
    public event Action<bool, string>? DatabaseSyncStatusChanged;
    public event Action<bool, string>? DatabaseUpdateAvailableChanged;
    public bool IsDatabaseSyncing { get; private set; }
    public bool IsDatabaseUpdateAvailable { get; private set; }
    public string? AvailableDatabaseVersion { get; private set; }
    public event Action<bool>? AdvancedLogModeChanged;

    public LightWatchRuntimeService()
    {
        AppBaseDirectory = AppContext.BaseDirectory;
        LocalDbPath = ResolveSeedDatabasePath(AppBaseDirectory);
        CloudCachePath = Path.Combine(AppBaseDirectory, "data", "cloud_ranges_cache.json");
        LocalHistoryPath = Path.Combine(AppBaseDirectory, "data", "local_history.json");
        SettingsPath = Path.Combine(AppBaseDirectory, "config", "app_settings.json");
        ExportsDirectory = Path.Combine(AppBaseDirectory, "exports");
        AudioDirectory = Path.Combine(AppBaseDirectory, "Assets", "Audio");
        FlagsDirectory = Path.Combine(AppBaseDirectory, "Assets", "Flags");

        Environment = SystemInterop.CheckEnvironment();
        Settings = _dbService.LoadOrCreateSettings(SettingsPath);
        Database = _dbService.LoadLocalDatabase(LocalDbPath);
        History = new LocalHistoryService(LocalHistoryPath);

        if (History.TotalPartyCount == 0 && Settings.TeamUpHistory.Count > 0)
        {
            foreach (TeamUpHistoryEntry entry in Settings.TeamUpHistory)
            {
                History.UpsertPartySession(entry);
            }
        }

        lock (_settingsLock)
        {
            if (Settings.ServerStates.Count > 0 && Settings.LastSessionServerStates.Count == 0)
            {
                Settings.LastSessionServerStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
            }
            Settings.ServerStates.Clear();
            Settings.ActiveProfileSlot = null;
        }

        int baselineMerged = CloudSync.ApplyCachedOrBaselineRanges(Database, CloudCachePath);
        MatchMonitor.CurrentGameModeTag = Settings.CurrentGameModeTag;

        WireLiveRelayEvents();

        Logs.Log("Runtime", $"Windows Build {Environment.OsBuild} x64 | Admin: {Environment.IsAdministrator} | BFE Active: {Environment.BfeServiceActive}");
        Logs.Log("Cloud", $"Loaded {Database.DbVersion} ({Database.Datacenters.Count} datacenters; {baselineMerged} cached/baseline cloud CIDR(s) merged).");
        Logs.Log("Runtime", $"Local History Archive: {History.TotalMatchCount} match(es), {History.TotalPartyCount} party session(s) stored client-side.");
    }

    private void WireLiveRelayEvents()
    {
        LiveRelay.LogMessage += msg => Logs.Log("Party", msg);
        LiveRelay.ConnectionStateChanged += state => RelayConnectionStateChanged?.Invoke(state);

        LiveRelay.RosterReceived += (members, hasMismatch) =>
        {
            var incomingIds = new HashSet<string>(
                members.Select(m => m.ClientId).Where(c => !string.IsNullOrWhiteSpace(c)),
                StringComparer.OrdinalIgnoreCase);

            bool someoneJoined = false;
            bool someoneLeft = false;
            lock (_settingsLock)
            {
                if (_rosterHydrated)
                {
                    someoneJoined = incomingIds.Any(id =>
                        !id.Equals(LiveRelay.LocalClientId, StringComparison.OrdinalIgnoreCase) &&
                        !_knownRosterClientIds.Contains(id));
                    someoneLeft = _knownRosterClientIds.Any(id =>
                        !id.Equals(LiveRelay.LocalClientId, StringComparison.OrdinalIgnoreCase) &&
                        !incomingIds.Contains(id));
                }
                _knownRosterClientIds.Clear();
                foreach (string id in incomingIds) _knownRosterClientIds.Add(id);
                _rosterHydrated = true;
            }

            SquadCodec.ApplyRemoteRoster(members, hasMismatch, LiveRelay.LocalClientId);

            if (someoneJoined) PlaySemanticCue("teammate_joined", "chime_ts_join");
            else if (someoneLeft) PlaySemanticCue("teammate_left", "chime_ts_leave");

            if (!string.IsNullOrWhiteSpace(SquadCodec.RoomId))
            {
                PersistPartySession(new TeamUpHistoryEntry
                {
                    RoomId = SquadCodec.RoomId,
                    TimestampUtc = DateTime.UtcNow,
                    Teammates = BuildCurrentPartyTeammates(),
                    MatchesPlayed = 0
                });
            }
            PartyRosterChanged?.Invoke();
        };

        LiveRelay.SquadDisbandedReceived += by =>
        {
            Logs.Log("Party", $"Squad disbanded by {by}.");
            SquadCodec.LeaveSquad();
            lock (_settingsLock) { _knownRosterClientIds.Clear(); _rosterHydrated = false; }
            PartyRosterChanged?.Invoke();
            PlaySemanticCue("squad_disbanded", "chime_ts_disband");
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.PartyActivity,
                Title = "SQUAD DISBANDED",
                Subtitle = $"{by} disbanded the squad. You are back in solo play.",
                AutoDismissMs = 4500
            });
        };

        LiveRelay.KickedFromSquadReceived += by =>
        {
            Logs.Log("Party", $"Removed from squad by {by}.");
            SquadCodec.LeaveSquad();
            lock (_settingsLock) { _knownRosterClientIds.Clear(); _rosterHydrated = false; }
            PartyRosterChanged?.Invoke();
            PlaySemanticCue("kicked_from_squad", "chime_ts_disband");
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.PartyActivity,
                Title = "REMOVED FROM SQUAD",
                Subtitle = $"{by} removed you from the squad.",
                AutoDismissMs = 4500
            });
        };

        LiveRelay.LeaderChangedReceived += (newCid, newName) =>
        {
            bool amNewLeader = string.Equals(newCid, LiveRelay.LocalClientId, StringComparison.OrdinalIgnoreCase);
            Logs.Log("Party", $"Squad leadership transferred to {newName}.");
            if (amNewLeader)
            {
                PlaySemanticCue("promoted_leader", "chime_confirm");
                RaiseNotification(new InAppNotificationRequest
                {
                    Trigger = NotificationTriggerType.PartyActivity,
                    Title = "YOU ARE SQUAD LEADER",
                    Subtitle = "Leadership was transferred to you. You can now manage locks, members, and disband.",
                    AutoDismissMs = 4500
                });
            }
            PartyRosterChanged?.Invoke();
        };

        LiveRelay.AuthUpdatedReceived += (mode, allowPub, by) =>
        {
            SquadCodec.ApplyRemoteAuthMetadata(mode, allowPub);
            Logs.Log("Party", $"{by} updated squad lock mode to {mode}.");
            PartyRosterChanged?.Invoke();
        };

        LiveRelay.RulesSyncReceived += (fromName, blockedCodes, preferredCodes, _) =>
        {
            List<string> localEffective = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
            var localSet = new HashSet<string>(localEffective, StringComparer.OrdinalIgnoreCase);
            var incomingSet = new HashSet<string>(blockedCodes, StringComparer.OrdinalIgnoreCase);
            if (localSet.SetEquals(incomingSet)) return;

            Logs.Log("Party", $"{fromName} updated squad server rules ({blockedCodes.Count} blocked server(s)).");
            PlaySemanticCue(null, "ow_party");

            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.PartyActivity,
                Title = "SQUAD RULES UPDATED",
                Subtitle = $"{fromName} updated the squad's server rules ({blockedCodes.Count} server(s) filtered). Sync yours now?",
                RequiresResponse = true,
                AutoDismissMs = 0,
                Actions =
                [
                    new("SYNC", "SYNC RULES", IsPrimary: true),
                    new("IGNORE", "IGNORE", IsPrimary: false)
                ],
                OnActionSelected = key =>
                {
                    if (key != "SYNC") return;
                    lock (_settingsLock)
                    {
                        Settings.ActiveProfileSlot = null;
                        Settings.ServerStates.Clear();
                        foreach (string code in blockedCodes)
                        {
                            Settings.ServerStates[code] = ServerSelectionState.Blocked;
                        }
                        foreach (string code in preferredCodes)
                        {
                            Settings.ServerStates[code] = ServerSelectionState.Preferred;
                        }
                    }
                    SaveSettings();
                    ArmBlockedDatacenters(blockedCodes, broadcastToParty: false);
                    ActiveProfileChanged?.Invoke(null);
                    ServerStatesChanged?.Invoke();
                    PlaySemanticCue("reconnected", "chime_confirm");
                }
            });
        };

        LiveRelay.RemotePanicReceived += triggeredBy =>
        {
            if ((DateTime.UtcNow - _lastLocalPanicUtc).TotalSeconds < 3.0) return;

            Logs.Log("Party", $"REMOTE PANIC RESET received from {triggeredBy} — flushing local WFP rules immediately.");
            lock (_settingsLock)
            {
                if (Settings.ServerStates.Count > 0)
                {
                    _prePanicStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
                    _prePanicProfileSlot = Settings.ActiveProfileSlot;
                }
            }

            WfpOperationResult res = Wfp.PanicUnblock();
            FilterState = "MONITOR_ONLY";
            lock (_settingsLock)
            {
                Settings.ServerStates.Clear();
                Settings.ActiveProfileSlot = null;
            }
            SaveSettings();

            FilterStateChanged?.Invoke(FilterState);
            ActiveProfileChanged?.Invoke(null);
            ServerStatesChanged?.Invoke();

            PlaySemanticCue("all_blocks_cleared", "ow_panic");
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.PanicDeactivated,
                Title = "SQUAD PANIC RESET",
                Subtitle = $"{triggeredBy} cleared all squad server blocks ({res.FiltersChanged} filters flushed).",
                AutoDismissMs = 4500
            });
        };
    }

    public Task ConnectLivePartyAsync(string roomId, bool isLeader)
    {
        lock (_settingsLock) { _knownRosterClientIds.Clear(); _rosterHydrated = false; }
        LocalPlayerIdentity id = GetLocalIdentity();
        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
        return LiveRelay.ConnectRoomAsync(
            roomId: roomId,
            displayName: id.DisplayName,
            isLeader: isLeader,
            accentColorHex: id.AccentColorHex,
            avatarUrl: id.AvatarUrl,
            initialPings: GetLocalPingSnapshot(),
            initialBlockedCodes: effectiveBlocks,
            initialPreferredCodes: GetServerStatesSnapshot().Where(kv => kv.Value == ServerSelectionState.Preferred).Select(kv => kv.Key).ToList(),
            roomToken: SquadCodec.RoomToken,
            dbVersion: Database.DbVersion,
            lockMode: SquadCodec.ActiveLockMode,
            lockSalt: SquadCodec.ActiveLockSalt,
            lockHash: SquadCodec.ActiveLockHash,
            allowPublic: SquadCodec.AllowPublicLinkOnRequest,
            animalChoices: SquadCodec.ActiveAnimalChoices,
            discordUserId: Settings.DiscordUserId);
    }

    public Task DisconnectLivePartyAsync()
    {
        lock (_settingsLock) { _knownRosterClientIds.Clear(); _rosterHydrated = false; }
        return LiveRelay.DisconnectRoomAsync();
    }

    public async Task DisbandSquadAsync()
    {
        if (LiveRelay.IsConnected && SquadCodec.IsLocalLeader)
        {
            await LiveRelay.SendDisbandAsync(_shutdownCts.Token).ConfigureAwait(false);
        }
        SquadCodec.LeaveSquad();
        await DisconnectLivePartyAsync().ConfigureAwait(false);
        Logs.Log("Party", "Disbanded squad.");
        PartyRosterChanged?.Invoke();
    }

    public Task KickSquadMemberAsync(string targetClientId)
        => LiveRelay.SendKickAsync(targetClientId, _shutdownCts.Token);

    public Task PromoteSquadLeaderAsync(string targetClientId)
        => LiveRelay.SendPromoteAsync(targetClientId, _shutdownCts.Token);

    public async Task UpdateSquadLockAsync(PartyLockMode mode, string? secret, bool allowPublic, IReadOnlyList<string>? animalChoices = null)
    {
        var (salt, hash, choices) = SquadCodec.UpdateActiveLock(mode, secret, allowPublic, animalChoices);
        if (LiveRelay.IsConnected)
        {
            await LiveRelay.SendUpdateAuthAsync(mode, salt, hash, choices, allowPublic, _shutdownCts.Token).ConfigureAwait(false);
        }
        PartyRosterChanged?.Invoke();
    }

    public Dictionary<string, ServerSelectionState> GetServerStatesSnapshot()
    {
        lock (_settingsLock)
        {
            return new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Start()
    {
        if (_initialized) return;
        _initialized = true;

        int cuesLoaded = Audio.PreloadDirectory(AudioDirectory);
        Logs.Log("Runtime", $"Preloaded {cuesLoaded} local audio cue(s) into memory (Mode: {Settings.AudioCueMode}).");

        CpuIsolation = SystemInterop.ApplyCpuIsolation(
            pinLastThread: Settings.PinToLastCpuThread,
            enableEcoQoS: Settings.EnableEcoQoSWhenIdle);

        if (Settings.EnableResourceCaps)
        {
            bool capped = Resources.ApplyCpuHardCap(ResourceGuardService.DefaultCpuCapPercent);
            ResourceSnapshot snap = Resources.GetSnapshot();
            Logs.Log("Resource", $"CPU Thread #{CpuIsolation.PinnedThreadIndex + 1}/{CpuIsolation.TotalThreads} | EcoQoS: {CpuIsolation.EcoQoSEnabled} | 5% CPU Hard Cap: {capped} | RAM Budget: {snap.TargetRamMb} MB ({snap.TotalSystemRamGb:0.0} GB system RAM).");
        }

        OverwatchExePaths = SystemInterop.FindOverwatchExecutables(Settings.CustomOverwatchPaths);
        Logs.Log("Runtime", OverwatchExePaths.Count > 0
            ? $"App-Scoped Target(s): {string.Join("; ", OverwatchExePaths)}"
            : "Overwatch.exe not found automatically — add custom path in Settings.");

        if (Environment.ReadyForWfp)
        {
            Wfp.OpenSession();
            Logs.Log("WFP", "Dynamic WFP session open (FWPM_SESSION_FLAG_DYNAMIC | UDP >= 10000 | Strict Relay Containment: " + (Settings.StrictRelayContainment ? "ON" : "OFF") + ").");
        }
        else
        {
            Logs.Log("Warning", "WFP unavailable (requires Administrator + running BFE service).");
        }

        OverwatchProcessStatus initialOw = SystemInterop.GetOverwatchProcessStatus();
        _wasOverwatchRunning = initialOw.IsRunning;

        MatchMonitor.MatchStarted += OnMatchStarted;
        MatchMonitor.MatchEnded += OnMatchEnded;
        MatchMonitor.MatchRelayPtrDecoded += OnMatchRelayPtrDecoded;
        if (Environment.IsAdministrator)
        {
            try
            {
                MatchMonitor.Start(initialOw.ProcessId ?? 0);
                Logs.Log("ETW", $"Passive Overwatch UDP match monitor active (Initial PID: {initialOw.ProcessId ?? 0}).");
            }
            catch (Exception ex)
            {
                Logs.Log("Warning", $"ETW match monitor failed to start: {ex.Message}");
            }
        }

        Hotkeys.SetBindings(Settings.CustomHotkeys);
        Hotkeys.HotkeyTriggered += OnHotkeyTriggered;
        try
        {
            Hotkeys.Start();
            Logs.Log("Runtime", "Global Win32 Raw Input hotkey sink active (AltGr-safe, Exclusive Fullscreen compatible).");
        }
        catch (Exception ex)
        {
            Logs.Log("Warning", $"Raw Input hotkeys failed to start: {ex.Message}");
        }

        _ = Task.Run(() => BootstrapNetworkIntelligenceAsync(_shutdownCts.Token));

        ServerProfile? defaultProfile = Settings.Profiles.FirstOrDefault(p => p.IsDefaultOnLaunch);
        if (defaultProfile != null)
        {
            ActivateProfile(defaultProfile.Slot, playAudio: false, showNotification: false);
        }
        else if (Settings.AutoRestoreLastBlockers == true && Settings.LastSessionServerStates.Count > 0)
        {
            ApplyRestoredLastSessionRules(rememberChoice: true);
        }

        _ = Task.Run(() => SyncDatabaseAsync(_shutdownCts.Token, reason: Database.Datacenters.Count == 0 ? "Downloading latest Overwatch Server Database from LWS..." : "Checking LWS Server Database..."));
        _backgroundLoopTask = Task.Run(() => BackgroundMonitorLoopAsync(_shutdownCts.Token));
    }

    private async Task BootstrapNetworkIntelligenceAsync(CancellationToken ct)
    {
        try
        {
            string[] loginIps = await BlizzardRelayService.ResolveBattleNetLoginIpsAsync(ct).ConfigureAwait(false);
            _lastBnetRefreshUtc = DateTime.UtcNow;
            Logs.Log("WFP", loginIps.Length > 0
                ? $"Resolved {loginIps.Length} Battle.net login IP(s) for weight-15 WFP PERMIT exemption."
                : "Battle.net login DNS exemption lookup returned 0 IPs (TCP login ports remain open regardless).");

            CloudFeedSyncResult cloudRes = await CloudSync.SyncOfficialFeedsAsync(
                Database, CloudCachePath, forceRefresh: false, ct).ConfigureAwait(false);
            LastCloudSync = cloudRes;
            Logs.Log("Cloud", cloudRes.Summary);

            var relStats = await LiveRelay.FetchServerReliabilityAsync(ct).ConfigureAwait(false);
            if (relStats.Count > 0)
            {
                int relMerged = ServerDatabaseService.MergeCommunityReliability(Database, relStats);
                Logs.Log("Cloud", $"Merged live LWS community reliability rankings for {relMerged} datacenter(s).");
                DatabaseUpdated?.Invoke();
            }

            Dictionary<string, ServerSelectionState> snap = GetServerStatesSnapshot();
            if (FilterState == "ARMED" && snap.Count > 0)
            {
                List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snap);
                ArmBlockedDatacenters(effectiveBlocks, broadcastToParty: false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logs.Log("Warning", $"Network intelligence bootstrap warning: {ex.Message}");
        }
    }

    public void SaveSettings()
    {
        lock (_settingsLock)
        {
            _dbService.SaveSettings(SettingsPath, Settings);
        }
    }

    public void NotifyDiscordIdentityChanged(bool? isNowLinked = null)
    {
        bool linked = isNowLinked ?? !string.IsNullOrWhiteSpace(Settings.DiscordCallsign);
        PlaySemanticCue(linked ? "discord_linked" : "discord_unlinked", linked ? "chime_ts_link" : "chime_ts_unlink");
        DiscordIdentityChanged?.Invoke();
    }

    // -------------------------------------------------------------------------
    // Semantic Audio Engine
    // -------------------------------------------------------------------------
    public void PlaySemanticCue(string? voiceKey, string? chimeKey, bool forcePlay = false)
    {
        if (!forcePlay && !Settings.AudioFeedbackEnabled) return;

        string mode = Settings.AudioCueMode ?? "Both";
        double vol = Settings.AudioVolume;

        if (mode.Equals("ChimesOnly", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(chimeKey)) Audio.PlayCue(chimeKey, true, vol);
            return;
        }

        if (mode.Equals("VoiceOnly", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(voiceKey)) Audio.PlayCue(voiceKey, true, vol);
            return;
        }

        if (!string.IsNullOrWhiteSpace(chimeKey) && !string.IsNullOrWhiteSpace(voiceKey))
        {
            Audio.PlayCue(chimeKey, true, vol);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(220, _shutdownCts.Token).ConfigureAwait(false);
                    Audio.PlayCue(voiceKey, true, vol);
                }
                catch { }
            });
        }
        else if (!string.IsNullOrWhiteSpace(voiceKey))
        {
            Audio.PlayCue(voiceKey, true, vol);
        }
        else if (!string.IsNullOrWhiteSpace(chimeKey))
        {
            Audio.PlayCue(chimeKey, true, vol);
        }
    }

    // -------------------------------------------------------------------------
    // Startup Restore Last Blockers Helpers
    // -------------------------------------------------------------------------
    public bool ShouldPromptRestoreLastBlockers()
    {
        if (FilterState == "ARMED") return false;
        if (!Settings.PromptRestoreLastBlockersOnLaunch) return false;
        if (Settings.AutoRestoreLastBlockers.HasValue) return false;
        if (Settings.Profiles.Any(p => p.IsDefaultOnLaunch)) return false;
        return Settings.LastSessionServerStates.Count > 0;
    }

    public void ApplyRestoredLastSessionRules(bool rememberChoice)
    {
        lock (_settingsLock)
        {
            if (rememberChoice) Settings.AutoRestoreLastBlockers = true;
            Settings.ServerStates = new Dictionary<string, ServerSelectionState>(Settings.LastSessionServerStates, StringComparer.OrdinalIgnoreCase);
        }
        SaveSettings();

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
        ArmBlockedDatacenters(effectiveBlocks);
        ServerStatesChanged?.Invoke();
        PlaySemanticCue("reconnected", "chime_confirm");
    }

    public void DeclineRestoredLastSessionRules(bool rememberChoice)
    {
        if (rememberChoice)
        {
            Settings.AutoRestoreLastBlockers = false;
            SaveSettings();
        }
        Logs.Log("Runtime", "Startup rule restore declined — staying Disengaged.");
    }

    // -------------------------------------------------------------------------
    // Local Identity & History Persistence Helpers
    // -------------------------------------------------------------------------
    public LocalPlayerIdentity GetLocalIdentity()
    {
        bool useDiscord = Settings.UseDiscordProfileIdentity && !string.IsNullOrWhiteSpace(Settings.DiscordCallsign);
        if (useDiscord)
        {
            return new LocalPlayerIdentity(
                DisplayName: Settings.DiscordCallsign!,
                AccentColorHex: string.IsNullOrWhiteSpace(Settings.DiscordDerivedColorHex) ? "#5865F2" : Settings.DiscordDerivedColorHex,
                AvatarUrl: Settings.DiscordAvatarUrl,
                IsDiscordProfile: true);
        }

        return new LocalPlayerIdentity(
            DisplayName: string.IsNullOrWhiteSpace(Settings.CustomDisplayName) ? "Agent" : Settings.CustomDisplayName.Trim(),
            AccentColorHex: string.IsNullOrWhiteSpace(Settings.CustomAccentColorHex) ? "#28C8FF" : Settings.CustomAccentColorHex,
            AvatarUrl: null,
            IsDiscordProfile: false);
    }

    public Dictionary<string, double> GetLocalPingSnapshot()
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (LastSweep == null) return map;
        foreach (ProbeResult r in LastSweep.Results)
        {
            if (r.Reachable && r.AvgMs > 0) map[r.Code] = r.AvgMs;
        }
        return map;
    }

    public void PersistMatchUpdate(MatchRecord match) => History.UpsertMatch(match);

    public void PersistPartySession(TeamUpHistoryEntry entry)
    {
        History.UpsertPartySession(entry);

        lock (_settingsLock)
        {
            TeamUpHistoryEntry? existing = Settings.TeamUpHistory
                .FirstOrDefault(t => string.Equals(t.RoomId, entry.RoomId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Teammates = entry.Teammates;
                existing.TimestampUtc = entry.TimestampUtc;
            }
            else
            {
                Settings.TeamUpHistory.Insert(0, entry);
                if (Settings.TeamUpHistory.Count > 30)
                {
                    Settings.TeamUpHistory.RemoveRange(30, Settings.TeamUpHistory.Count - 30);
                }
            }
        }
        SaveSettings();
    }

    // -------------------------------------------------------------------------
    // Factory Reset (Preserves Local Match/Party History)
    // -------------------------------------------------------------------------
    public void ResetToSafeDefaults()
    {
        Wfp.PanicUnblock();
        FilterState = "MONITOR_ONLY";

        lock (_settingsLock)
        {
            Settings.ServerStates.Clear();
            Settings.LastSessionServerStates.Clear();
            Settings.LastArmedBlockCodes.Clear();
            Settings.DynamicBlockedSubnets.Clear();
            Settings.ActiveProfileSlot = null;
            Settings.Profiles = AppSettings.CreateDefaultProfiles();
            Settings.CustomHotkeys = RawInputHotkeyListener.GetDefaultBindings();
            Settings.BackdropStyle = "MicaAlt";
            Settings.StrictRelayContainment = false;
            Settings.EnableResourceCaps = true;
            Settings.PinToLastCpuThread = true;
            Settings.EnableEcoQoSWhenIdle = true;
            Settings.AudioFeedbackEnabled = true;
            Settings.AudioCueMode = "Both";
            Settings.AudioVolume = 0.85;
            Settings.MinimizeToTray = true;
            Settings.PromptRestoreLastBlockersOnLaunch = true;
            Settings.AutoRestoreLastBlockers = null;
        }
        SaveSettings();

        Hotkeys.SetBindings(Settings.CustomHotkeys);
        SystemInterop.ApplyCpuIsolation(true, true);
        Resources.ApplyCpuHardCap(ResourceGuardService.DefaultCpuCapPercent);

        Logs.Log("Runtime", "Reset LightWatch to safe defaults (local match & party history preserved).");
        FilterStateChanged?.Invoke(FilterState);
        ActiveProfileChanged?.Invoke(null);
        ServerStatesChanged?.Invoke();
        PlaySemanticCue("all_blocks_cleared", "chime_confirm");
    }

    public void SetAdvancedLogMode(bool enabled)
    {
        Settings.AdvancedLogMode = enabled;
        SaveSettings();
        Logs.Log("Runtime", $"Advanced Log Mode {(enabled ? "enabled" : "disabled")}.");
        AdvancedLogModeChanged?.Invoke(enabled);
    }

    public void SetStrictRelayContainment(bool enabled)
    {
        Settings.StrictRelayContainment = enabled;
        SaveSettings();
        Logs.Log("Relay", $"Strict Blizzard AS57976 Relay Containment set to {(enabled ? "ON" : "OFF")}.");

        Dictionary<string, ServerSelectionState> snap = GetServerStatesSnapshot();
        if (FilterState == "ARMED" && snap.Count > 0)
        {
            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snap);
            ArmBlockedDatacenters(effectiveBlocks, broadcastToParty: false);
        }
    }

    public void SetResourceCapsEnabled(bool enabled)
    {
        Settings.EnableResourceCaps = enabled;
        SaveSettings();

        if (enabled)
        {
            bool applied = Resources.ApplyCpuHardCap(ResourceGuardService.DefaultCpuCapPercent);
            Logs.Log("Resource", $"Resource caps enabled (5% CPU Hard Cap: {applied}, RAM Budget: {Resources.TargetRamMb} MB).");
        }
        else
        {
            Resources.RemoveCpuHardCap();
            Logs.Log("Resource", "Resource caps disabled by user.");
        }
    }

    public void ClearDynamicBlockedSubnets()
    {
        int count;
        lock (_settingsLock)
        {
            count = Settings.DynamicBlockedSubnets.Count;
            Settings.DynamicBlockedSubnets.Clear();
        }
        SaveSettings();
        Logs.Log("Relay", $"Cleared {count} escalated downvoted /24 subnet(s).");

        Dictionary<string, ServerSelectionState> snap = GetServerStatesSnapshot();
        if (FilterState == "ARMED" && snap.Count > 0)
        {
            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snap);
            ArmBlockedDatacenters(effectiveBlocks, broadcastToParty: false);
        }
    }

    // -------------------------------------------------------------------------
    // Instant 3-State Server Selection + Zero-Trap Safety Guards
    // -------------------------------------------------------------------------
    public ServerSelectionState GetServerState(string code)
    {
        lock (_settingsLock)
        {
            return Settings.ServerStates.TryGetValue(code, out ServerSelectionState state)
                ? state
                : ServerSelectionState.Default;
        }
    }

    public ServerSelectionState ToggleServerState(string code)
    {
        ServerSelectionState current = GetServerState(code);
        ServerSelectionState next = current switch
        {
            ServerSelectionState.Default => ServerSelectionState.Preferred,
            ServerSelectionState.Preferred => ServerSelectionState.Blocked,
            _ => ServerSelectionState.Default
        };

        SetServerState(code, next);
        return next;
    }

    public void ResetServerToDefault(string code) => SetServerState(code, ServerSelectionState.Default);

    public void SetServerState(string code, ServerSelectionState state)
    {
        Dictionary<string, ServerSelectionState> snapshot;
        lock (_settingsLock)
        {
            if (state == ServerSelectionState.Default)
                Settings.ServerStates.Remove(code);
            else
                Settings.ServerStates[code] = state;

            if (Settings.ServerStates.Count > 0)
            {
                Settings.LastSessionServerStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
            }

            if (Settings.ActiveProfileSlot is int slot)
            {
                ServerProfile? activeProf = Settings.Profiles.FirstOrDefault(p => p.Slot == slot);
                if (activeProf != null)
                {
                    activeProf.ServerStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
                }
            }

            snapshot = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
        }

        SaveSettings();
        ServerStatesChanged?.Invoke();

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snapshot);
        int playableTotal = Database.Datacenters.Count(d => !d.Code.Equals("icn1", StringComparison.OrdinalIgnoreCase));
        int playableBlocked = effectiveBlocks.Count(c => !c.Equals("icn1", StringComparison.OrdinalIgnoreCase));

        if (playableTotal > 0 && playableBlocked >= playableTotal)
        {
            string fastestCode = LastSweep?.LikelyLockOnServers.FirstOrDefault()?.Code ?? "gsg1";
            Logs.Log("Warning", "All playable servers were marked Blocked — alerting user before arming.");
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.RecoverySuggestion,
                Title = "ALL SERVERS BLOCKED",
                Subtitle = "Overwatch won't be able to find a match if every server is blocked.",
                RequiresResponse = true,
                AutoDismissMs = 0,
                Actions =
                [
                    new("KEEP_FASTEST", $"KEEP {fastestCode.ToUpperInvariant()} OPEN", IsPrimary: true),
                    new("RESET_ALL", "RESET ALL", IsPrimary: false)
                ],
                OnActionSelected = key =>
                {
                    if (key == "KEEP_FASTEST") SetServerState(fastestCode, ServerSelectionState.Default);
                    else DeactivateProfile(playAudio: false, showNotification: false);
                }
            });
            return;
        }

        if (MatchMonitor.ActiveMatch != null)
        {
            _hasPendingMatchEndWfpApply = true;
            if (!_midMatchPromptShownForActiveMatch)
            {
                _midMatchPromptShownForActiveMatch = true;
                RaiseNotification(new InAppNotificationRequest
                {
                    Trigger = NotificationTriggerType.RecoverySuggestion,
                    Title = "MATCH IN PROGRESS",
                    Subtitle = "Server rules changed while in a live game. Apply safely after the match ends?",
                    RequiresResponse = true,
                    AutoDismissMs = 0,
                    Actions =
                    [
                        new("AFTER_MATCH", "APPLY AFTER MATCH", IsPrimary: true),
                        new("APPLY_NOW", "APPLY NOW", IsPrimary: false)
                    ],
                    OnActionSelected = key =>
                    {
                        if (key == "APPLY_NOW")
                        {
                            _hasPendingMatchEndWfpApply = false;
                            ScheduleDebouncedWfpApply();
                        }
                        else
                        {
                            Logs.Log("WFP", "Server rule update queued — will apply automatically when match ends.");
                        }
                    }
                });
            }
            return;
        }

        ScheduleDebouncedWfpApply();
    }

    private void ScheduleDebouncedWfpApply()
    {
        CancellationTokenSource cts;
        lock (_debounceLock)
        {
            _wfpDebounceCts?.Cancel();
            _wfpDebounceCts?.Dispose();
            _wfpDebounceCts = new CancellationTokenSource();
            cts = _wfpDebounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
                ArmBlockedDatacenters(effectiveBlocks);
            }
            catch (OperationCanceledException) { }
        });
    }

    // -------------------------------------------------------------------------
    // Customizable Server Profiles
    // -------------------------------------------------------------------------
    public void ActivateProfile(int slot, bool playAudio = true, bool showNotification = true)
    {
        ServerProfile? profile = Settings.Profiles.FirstOrDefault(p => p.Slot == slot);
        if (profile == null) return;

        if (Settings.ActiveProfileSlot == slot && showNotification)
        {
            DeactivateProfile(playAudio, showNotification);
            return;
        }

        lock (_settingsLock)
        {
            Settings.ActiveProfileSlot = slot;
            Settings.ServerStates = new Dictionary<string, ServerSelectionState>(profile.ServerStates, StringComparer.OrdinalIgnoreCase);
            if (Settings.ServerStates.Count > 0)
            {
                Settings.LastSessionServerStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
            }
        }
        SaveSettings();

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
        ArmBlockedDatacenters(effectiveBlocks);

        Logs.Log("Runtime", $"Activated Profile {slot} ({profile.Name}) — filtering {effectiveBlocks.Count} datacenter(s).");

        ActiveProfileChanged?.Invoke(slot);
        ServerStatesChanged?.Invoke();

        if (playAudio)
        {
            string? voice = slot is >= 1 and <= 3 ? $"profile_{slot}_active" : null;
            string chime = slot is >= 1 and <= 3 ? $"chime_profile{slot}" : "chime_confirm";
            PlaySemanticCue(voice, chime);
        }
        if (showNotification)
        {
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.ProfileChanged,
                Title = $"PROFILE {slot} ACTIVE",
                Subtitle = $"{profile.Name} rules applied ({effectiveBlocks.Count} server(s) filtered).",
                AutoDismissMs = 3400
            });
        }
    }

    public void DeactivateProfile(bool playAudio = true, bool showNotification = true)
    {
        lock (_settingsLock)
        {
            Settings.ActiveProfileSlot = null;
            Settings.ServerStates.Clear();
        }
        SaveSettings();

        ArmBlockedDatacenters([]);
        Logs.Log("Runtime", "Profile deactivated — all servers reset to Default.");

        ActiveProfileChanged?.Invoke(null);
        ServerStatesChanged?.Invoke();

        if (playAudio) PlaySemanticCue("profiles_off", "chime_exclude");
        if (showNotification)
        {
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.ProfileChanged,
                Title = "PROFILE DEACTIVATED",
                Subtitle = "All servers reset to Default (no blocking or forcing).",
                AutoDismissMs = 3400
            });
        }
    }

    public void SetDefaultLaunchProfile(int? slot)
    {
        lock (_settingsLock)
        {
            foreach (ServerProfile p in Settings.Profiles)
            {
                p.IsDefaultOnLaunch = slot.HasValue && p.Slot == slot.Value;
            }
        }
        SaveSettings();
    }

    // -------------------------------------------------------------------------
    // WFP Operations + Live Squad Broadcast
    // -------------------------------------------------------------------------
    public WfpOperationResult ArmBlockedDatacenters(IEnumerable<string> blockCodes, bool broadcastToParty = true)
    {
        if (OverwatchExePaths.Count == 0)
        {
            OverwatchExePaths = SystemInterop.FindOverwatchExecutables(Settings.CustomOverwatchPaths);
            if (OverwatchExePaths.Count == 0)
            {
                Logs.Log("Warning", "Cannot arm WFP: Overwatch.exe path not found.");
                return new WfpOperationResult("ARM_FAILED", FilterState, Wfp.ActiveFilterCount, 0, 0, []);
            }
        }

        List<string> normalized = blockCodes
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0)
            .Distinct()
            .ToList();

        var extraCidrs = new List<string>();
        if (normalized.Count > 0)
        {
            extraCidrs.AddRange(BlizzardRelayService.GetStrictRelayContainmentCidrs(
                Settings.StrictRelayContainment,
                hasAnyBlockedDatacenters: true));

            lock (_settingsLock)
            {
                if (Settings.DynamicBlockedSubnets.Count > 0)
                {
                    extraCidrs.AddRange(Settings.DynamicBlockedSubnets);
                }
            }
        }

        string[] exemptLoginIps = normalized.Count > 0 ? BlizzardRelayService.GetCachedLoginIps() : [];

        WfpOperationResult res = Wfp.ArmDatacenters(
            OverwatchExePaths,
            Database,
            normalized,
            extraBlockedCidrs: extraCidrs,
            exemptLoginIps: exemptLoginIps);

        FilterState = res.State;
        lock (_settingsLock) { Settings.LastArmedBlockCodes = normalized; }
        SaveSettings();

        Logs.Log("WFP", res.State == "ARMED"
            ? $"ENGAGED {res.ActiveFilterCount} kernel filter(s) in {res.ElapsedMs} ms | Blocked DCs: [{string.Join(", ", normalized)}] | Relay Containment: {(Settings.StrictRelayContainment ? "ON (Safe Mode)" : "OFF")} | Login Exemptions: {exemptLoginIps.Length}"
            : $"DISENGAGED (0 active filters flushed in {res.ElapsedMs} ms).");

        if (broadcastToParty && LiveRelay.IsConnected)
        {
            List<string> preferredNow = GetServerStatesSnapshot().Where(kv => kv.Value == ServerSelectionState.Preferred).Select(kv => kv.Key).ToList();
            _ = LiveRelay.SendRulesAsync(normalized, Database.DbVersion, _shutdownCts.Token, preferredNow);
        }

        FilterStateChanged?.Invoke(FilterState);
        PartyRosterChanged?.Invoke();
        return res;
    }

    public WfpOperationResult TriggerPanicDisconnect()
    {
        _lastLocalPanicUtc = DateTime.UtcNow;

        lock (_settingsLock)
        {
            if (Settings.ServerStates.Count > 0)
            {
                _prePanicStates = new Dictionary<string, ServerSelectionState>(Settings.ServerStates, StringComparer.OrdinalIgnoreCase);
                _prePanicProfileSlot = Settings.ActiveProfileSlot;
            }
            Settings.ServerStates.Clear();
            Settings.ActiveProfileSlot = null;
        }

        WfpOperationResult res = Wfp.PanicUnblock();
        FilterState = "MONITOR_ONLY";
        SaveSettings();

        Logs.Log("WFP", $"PANIC RESET flushed {res.FiltersChanged} filter(s) in {res.ElapsedMs} ms — all servers reset to Default.");

        FilterStateChanged?.Invoke(FilterState);
        ActiveProfileChanged?.Invoke(null);
        ServerStatesChanged?.Invoke();

        PlaySemanticCue("all_blocks_cleared", "ow_panic");
        RaiseNotification(new InAppNotificationRequest
        {
            Trigger = NotificationTriggerType.PanicDeactivated,
            Title = "PANIC RESET",
            Subtitle = $"Flushed {res.FiltersChanged} filters in {res.ElapsedMs} ms — all servers reset to Default.",
            AutoDismissMs = 4200
        });

        if (SquadCodec.IsActive && !string.IsNullOrWhiteSpace(SquadCodec.RoomId))
        {
            _ = LiveRelay.SendPanicAsync(SquadCodec.RoomId, GetLocalIdentity().DisplayName, _shutdownCts.Token, SquadCodec.RoomToken);
        }

        return res;
    }

    public WfpOperationResult TriggerReconnect()
    {
        if (_prePanicStates != null && _prePanicStates.Count > 0)
        {
            lock (_settingsLock)
            {
                Settings.ServerStates = new Dictionary<string, ServerSelectionState>(_prePanicStates, StringComparer.OrdinalIgnoreCase);
                Settings.ActiveProfileSlot = _prePanicProfileSlot;
            }
            SaveSettings();

            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, GetServerStatesSnapshot());
            WfpOperationResult res = ArmBlockedDatacenters(effectiveBlocks);
            ActiveProfileChanged?.Invoke(Settings.ActiveProfileSlot);
            ServerStatesChanged?.Invoke();
            PlaySemanticCue("reconnected", "chime_confirm");
            return res;
        }

        WfpOperationResult fallback = Wfp.Reconnect(restoreEcoQoS: Settings.EnableEcoQoSWhenIdle);
        FilterState = fallback.State;
        FilterStateChanged?.Invoke(FilterState);
        if (fallback.State == "ARMED")
        {
            Logs.Log("WFP", $"RECONNECTED {fallback.ActiveFilterCount} filter(s) in {fallback.ElapsedMs} ms.");
            PlaySemanticCue("reconnected", "chime_confirm");
        }
        return fallback;
    }

    // -------------------------------------------------------------------------
    // Progressive Ping Sweep + Live Squad Ping Sharing
    // -------------------------------------------------------------------------
    public async Task<LatencySweepReport> RunSweepAsync(CancellationToken ct = default)
    {
        Logs.Log("Prober", $"Starting progressive {Settings.SamplesPerDatacenter}-sample latency sweep across {Database.Datacenters.Count} datacenters...");

        LatencySweepReport report = await Prober.RunLatencySweepAsync(
            Database,
            samplesPerDatacenter: Settings.SamplesPerDatacenter,
            timeoutMs: 1500,
            maxParallel: 8,
            liftEcoQoSDuringSweep: true,
            cancellationToken: ct,
            onServerProbed: r => ServerProbed?.Invoke(r)).ConfigureAwait(false);

        LastSweep = report;
        EstimatedRegion = report.EstimatedRegion;
        Dictionary<string, double> pingSnap = GetLocalPingSnapshot();
        SquadCodec.UpdateLocalMemberPings(pingSnap);

        if (LiveRelay.IsConnected && pingSnap.Count > 0)
        {
            _ = LiveRelay.SendPingsAsync(pingSnap, _shutdownCts.Token);
        }

        SweepCompleted?.Invoke(report);
        PartyRosterChanged?.Invoke();

        int reachableCount = report.Results.Count(r => r.Reachable);
        string bestText = report.LikelyLockOnServers.Count > 0
            ? $"Fastest: {report.LikelyLockOnServers[0].DisplayName.Split('(')[0].Trim()} ({report.LikelyLockOnServers[0].AvgMs:0} ms)"
            : $"{reachableCount}/{report.Results.Count} servers reachable";

        Logs.Log("Prober", $"Sweep complete — Region: {report.EstimatedRegion} | {bestText} | Reachable: {reachableCount}/{report.Results.Count}");

        PlaySemanticCue("ping_done", "ow_notify");
        RaiseNotification(new InAppNotificationRequest
        {
            Trigger = NotificationTriggerType.PingTestDone,
            Title = "PING TEST COMPLETE",
            Subtitle = $"{bestText} • {reachableCount}/{report.Results.Count} servers online.",
            AutoDismissMs = 3800
        });

        if (report.LikelyLockOnServers.Count > 0 && !string.IsNullOrWhiteSpace(report.LikelyLockOnServers[0].ResolvedIp))
        {
            ProbeResult top = report.LikelyLockOnServers[0];
            _ = Task.Run(async () =>
            {
                try { await Prober.RunLocalTracerouteAsync($"anchor_{top.Code}", top.ResolvedIp!, ct: _shutdownCts.Token); }
                catch { }
            });
        }

        return report;
    }

    // -------------------------------------------------------------------------
    // Locked Database + Official Cloud Feed + LWS Community Reliability Sync
    // -------------------------------------------------------------------------
    public async Task<DatabaseSyncResult> SyncDatabaseAsync(CancellationToken ct = default, string? reason = null)
    {
        if (IsDatabaseSyncing)
        {
            return new DatabaseSyncResult(false, "Database sync already in progress.", Database.DbVersion, Database.Datacenters.Count, "BUSY");
        }

        IsDatabaseSyncing = true;
        string bannerMsg = reason ?? "Updating Overwatch Server Database from LWS...";
        DatabaseSyncStatusChanged?.Invoke(true, bannerMsg);

        try
        {
            DatabaseSyncResult dbRes = await SyncDatabaseInternalAsync(forceSync: true, ct).ConfigureAwait(false);
            if (dbRes.Updated) DatabaseUpdated?.Invoke();

            CloudFeedSyncResult cloudRes = await CloudSync.SyncOfficialFeedsAsync(
                Database, CloudCachePath, forceRefresh: true, ct).ConfigureAwait(false);
            LastCloudSync = cloudRes;
            Logs.Log("Cloud", cloudRes.Summary);

            var relStats = await LiveRelay.FetchServerReliabilityAsync(ct).ConfigureAwait(false);
            if (relStats.Count > 0)
            {
                int relMerged = ServerDatabaseService.MergeCommunityReliability(Database, relStats);
                Logs.Log("Cloud", "Merged live LWS community reliability rankings for " + relMerged + " datacenter(s).");
                DatabaseUpdated?.Invoke();
            }

            IsDatabaseUpdateAvailable = false;
            AvailableDatabaseVersion = null;
            DatabaseUpdateAvailableChanged?.Invoke(false, Database.DbVersion);

            Dictionary<string, ServerSelectionState> snap = GetServerStatesSnapshot();
            if (FilterState == "ARMED" && snap.Count > 0 && MatchMonitor.ActiveMatch == null)
            {
                List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snap);
                ArmBlockedDatacenters(effectiveBlocks, broadcastToParty: false);
            }

            return cloudRes.Success && !dbRes.Updated
                ? new DatabaseSyncResult(true, cloudRes.Summary, Database.DbVersion, Database.Datacenters.Count, "CLOUD_FEEDS_SYNCED")
                : dbRes;
        }
        finally
        {
            IsDatabaseSyncing = false;
            DatabaseSyncStatusChanged?.Invoke(false, string.Empty);
        }
    }

    private async Task<DatabaseSyncResult> SyncDatabaseInternalAsync(bool forceSync, CancellationToken ct)
    {
        bool matchActive = MatchMonitor.ActiveMatch != null;
        DatabaseSyncResult res = await _dbService.SyncLockedDatabaseAsync(
            Settings, LocalDbPath, isMatchActive: matchActive, forceSync: forceSync, ct).ConfigureAwait(false);

        if (res.SignatureStatus == "DEFERRED_IN_MATCH")
        {
            _syncDeferredUntilMatchEnd = true;
            return res;
        }

        _syncDeferredUntilMatchEnd = false;
        _lastAutoSyncCheckUtc = DateTime.UtcNow;

        if (res.Updated)
        {
            Database = _dbService.LoadLocalDatabase(LocalDbPath);
            CloudSync.ApplyCachedOrBaselineRanges(Database, CloudCachePath);
            SaveSettings();
            Logs.Log("Cloud", $"Updated server database to {res.NewVersion} ({res.DatacenterCount} datacenters).");
            DatabaseUpdated?.Invoke();
        }

        return res;
    }

    // -------------------------------------------------------------------------
    // Party / Invite Notifications
    // -------------------------------------------------------------------------
    public void NotifyPartyActivity(string title, string subtitle, bool isInvitePrompt = false, Action<bool>? onInviteResponse = null)
    {
        Logs.Log("Party", $"{title}: {subtitle}");
        PartyRosterChanged?.Invoke();
        PlaySemanticCue(null, "ow_party");
        var req = new InAppNotificationRequest
        {
            Trigger = NotificationTriggerType.PartyActivity,
            Title = title,
            Subtitle = subtitle,
            RequiresResponse = isInvitePrompt,
            AutoDismissMs = isInvitePrompt ? 0 : 4000,
            Actions = isInvitePrompt
                ? [new("YES", "JOIN SQUAD", true), new("NO", "DECLINE", false)]
                : [],
            OnActionSelected = key => onInviteResponse?.Invoke(key == "YES")
        };
        RaiseNotification(req);
    }

    public List<MatchTeammate> BuildCurrentPartyTeammates()
    {
        IReadOnlyList<SquadMember> members = SquadCodec.GetMembersSnapshot();
        var list = new List<MatchTeammate>();
        int genericIndex = 1;

        foreach (SquadMember m in members)
        {
            bool hasName = !string.IsNullOrWhiteSpace(m.Label) &&
                           !m.Label.StartsWith("Teammate", StringComparison.OrdinalIgnoreCase) &&
                           !m.Label.Equals("Squad Leader", StringComparison.OrdinalIgnoreCase) &&
                           !m.Label.Equals("Leader", StringComparison.OrdinalIgnoreCase);

            list.Add(new MatchTeammate
            {
                DisplayName = hasName ? m.Label : $"Teammate {genericIndex++}",
                DiscordLinked = !string.IsNullOrWhiteSpace(m.AvatarUrl) || !string.IsNullOrWhiteSpace(m.DiscordUserId),
                DiscordUserId = m.DiscordUserId,
                AvatarUrl = m.AvatarUrl,
                AccentColorHex = m.AccentColorHex
            });
        }

        return list;
    }

    // -------------------------------------------------------------------------
    // Game Mode Switching
    // -------------------------------------------------------------------------
    public void SetGameMode(string mode, bool playAudio = true)
    {
        MatchMonitor.CurrentGameModeTag = mode;
        Settings.CurrentGameModeTag = mode;
        SaveSettings();
        Logs.Log("Runtime", $"Game Mode switched to {mode}.");
        GameModeChanged?.Invoke(mode);

        if (playAudio)
        {
            string cueKey = mode.ToLowerInvariant() switch
            {
                "competitive" => "mode_competitive",
                "quickplay" => "mode_quickplay",
                "arcade" => "mode_arcade",
                _ => "mode_custom"
            };
            PlaySemanticCue(cueKey, "chime_mode");
        }
    }

    // -------------------------------------------------------------------------
    // Hotkey Dispatch & 2-Stage New-IP Guesses + Multi-Downvote Escalation
    // -------------------------------------------------------------------------
    private void OnHotkeyTriggered(HotkeyEvent ev)
    {
        switch (ev.Action)
        {
            case "PANIC_DISCONNECT": TriggerPanicDisconnect(); break;
            case "RECONNECT":        TriggerReconnect(); break;
            case "PROFILE_1":        ActivateProfile(1); break;
            case "PROFILE_2":        ActivateProfile(2); break;
            case "PROFILE_3":        ActivateProfile(3); break;
            case "MODE_COMPETITIVE": SetGameMode("Competitive"); break;
            case "MODE_QUICKPLAY":   SetGameMode("QuickPlay"); break;
            case "MODE_ARCADE":      SetGameMode("Arcade"); break;
            case "MODE_CUSTOM":      SetGameMode("Custom"); break;

            case "UPVOTE":
            {
                PlaySemanticCue("server_confirmed", "chime_confirm");
                MatchRecord? snap = MatchMonitor.GetCurrentOrLastMatch();
                if (snap != null)
                {
                    snap.UserFeedback = "UPVOTE";
                    snap.UserConfirmedServerCode = snap.DetectedDatacenter;
                    History.UpsertMatch(snap);
                    Logs.Log("Match", $"UPVOTE confirmed {snap.DetectedDatacenter.ToUpperInvariant()} ({snap.RemoteIp}).");
                    _ = LiveRelay.SubmitServerFeedbackAsync(
                        snap.DetectedDatacenter, snap.DetectedDatacenter, snap.RemoteIp,
                        "UPVOTE", snap.IsUnmappedIp, snap.BlockedDatacenterLeak, _shutdownCts.Token);
                }
                break;
            }

            case "DOWNVOTE":
            {
                PlaySemanticCue("server_flagged", "chime_flag");
                MatchRecord? snap = MatchMonitor.GetCurrentOrLastMatch();
                if (snap != null)
                {
                    snap.UserFeedback = "DOWNVOTE";
                    History.UpsertMatch(snap);
                    lock (PendingDownvotes)
                    {
                        if (!PendingDownvotes.Contains(snap)) PendingDownvotes.Add(snap);
                    }
                    PendingDownvotesChanged?.Invoke();
                    Logs.Log("Discovery", $"DOWNVOTE flagged {snap.RemoteIp} (Detected: {snap.DetectedDatacenter.ToUpperInvariant()}).");
                    RegisterSessionFlaggedIp(snap.RemoteIp);
                    _ = LiveRelay.SubmitServerFeedbackAsync(
                        snap.DetectedDatacenter, null, snap.RemoteIp,
                        "DOWNVOTE", snap.IsUnmappedIp, snap.BlockedDatacenterLeak, _shutdownCts.Token);
                }
                break;
            }

            case "NEW_IP_TAG_1": ResolveActiveNewIpChoice(0); break;
            case "NEW_IP_TAG_2": ResolveActiveNewIpChoice(1); break;
            case "NEW_IP_TAG_3": ResolveActiveNewIpChoice(2); break;
            case "NEW_IP_TAG_4": ResolveActiveNewIpChoice(3); break;
            case "NEW_IP_NONE":  ResolveActiveNewIpNone(); break;
        }
    }

    private void ResolveActiveNewIpChoice(int index)
    {
        if (_activeNewIpMatch == null || index < 0 || index >= _activeNewIpCandidateCodes.Count) return;

        string chosenCode = _activeNewIpCandidateCodes[index];
        string ip = _activeNewIpMatch.RemoteIp;
        bool wasStage2 = _isNewIpStage2;

        _activeNewIpMatch.UserFeedback = wasStage2 ? "DOWNVOTE" : "UPVOTE";
        _activeNewIpMatch.UserConfirmedServerCode = chosenCode;
        History.UpsertMatch(_activeNewIpMatch);

        Logs.Log("Discovery", $"User tagged IP {ip} as {chosenCode.ToUpperInvariant()} (Stage {(wasStage2 ? 2 : 1)}).");
        _ = LiveRelay.SubmitServerFeedbackAsync(
            _activeNewIpMatch.DetectedDatacenter, chosenCode, ip,
            "TAG", _activeNewIpMatch.IsUnmappedIp, _activeNewIpMatch.BlockedDatacenterLeak, _shutdownCts.Token);

        PlaySemanticCue("server_tagged", "chime_confirm");
        CloseNewIpContext();

        if (wasStage2) RegisterSessionFlaggedIp(ip);
    }

    private void ResolveActiveNewIpNone()
    {
        if (_activeNewIpMatch == null) return;

        if (!_isNewIpStage2)
        {
            var excludeSet = new HashSet<string>(_activeNewIpCandidateCodes, StringComparer.OrdinalIgnoreCase) { "icn1" };
            List<string> guesses = BuildClosestGuessCodes(excludeSet, maxCount: 4);

            if (guesses.Count > 0)
            {
                _isNewIpStage2 = true;
                _activeNewIpCandidateCodes = guesses;
                Hotkeys.IsNewIpPromptActive = true;

                var actions = new List<NotificationActionOption>();
                for (int i = 0; i < guesses.Count; i++)
                {
                    actions.Add(new NotificationActionOption($"TAG_{i}", $"[{i + 1}] {guesses[i].ToUpperInvariant()}", IsPrimary: i == 0));
                }
                actions.Add(new NotificationActionOption("NONE", "SKIP / TAG LATER", IsPrimary: false));

                PlaySemanticCue("server_flagged", "chime_flag");
                RaiseNotification(new InAppNotificationRequest
                {
                    Trigger = NotificationTriggerType.NewServerFound,
                    Title = "WHICH SERVER WAS IT?",
                    Subtitle = $"Pick closest guess for {_activeNewIpMatch.RemoteIp} (Ctrl+Alt+1..{guesses.Count}) or Ctrl+Alt+Down to skip.",
                    RequiresResponse = true,
                    AutoDismissMs = 0,
                    Actions = actions,
                    OnActionSelected = key =>
                    {
                        if (key.StartsWith("TAG_") && int.TryParse(key[4..], out int idx))
                            ResolveActiveNewIpChoice(idx);
                        else
                            ResolveActiveNewIpNone();
                    },
                    OnDismissed = () =>
                    {
                        Hotkeys.IsNewIpPromptActive = false;
                        _activeNewIpMatch = null;
                        _isNewIpStage2 = false;
                    }
                });
                return;
            }
        }

        string flaggedIp = _activeNewIpMatch.RemoteIp;
        _activeNewIpMatch.UserFeedback = "EXCLUDED_NONE";
        _activeNewIpMatch.UserConfirmedServerCode = "NONE_EXCLUDED";
        History.UpsertMatch(_activeNewIpMatch);

        _ = LiveRelay.SubmitServerFeedbackAsync(
            _activeNewIpMatch.DetectedDatacenter, null, flaggedIp,
            "EXCLUDED_NONE", _activeNewIpMatch.IsUnmappedIp, _activeNewIpMatch.BlockedDatacenterLeak, _shutdownCts.Token);

        lock (PendingDownvotes)
        {
            if (!PendingDownvotes.Contains(_activeNewIpMatch)) PendingDownvotes.Add(_activeNewIpMatch);
        }
        PendingDownvotesChanged?.Invoke();
        Logs.Log("Discovery", $"User excluded IP {flaggedIp} from preferred pool.");
        PlaySemanticCue("server_excluded", "chime_exclude");
        CloseNewIpContext();
        RegisterSessionFlaggedIp(flaggedIp);
    }

    private List<string> BuildClosestGuessCodes(HashSet<string> excludeCodes, int maxCount)
    {
        if (LastSweep != null && LastSweep.Results.Count > 0)
        {
            List<string> byPing = LastSweep.Results
                .Where(r => r.Reachable && !excludeCodes.Contains(r.Code))
                .OrderBy(r => r.AvgMs)
                .Select(r => r.Code)
                .Take(maxCount)
                .ToList();
            if (byPing.Count > 0) return byPing;
        }

        return Database.Datacenters
            .Where(d => !excludeCodes.Contains(d.Code))
            .Select(d => d.Code)
            .Take(maxCount)
            .ToList();
    }

    private void RegisterSessionFlaggedIp(string ip)
    {
        _sessionFlaggedIps.Add(ip);
        _sessionDownvoteOrExcludeCount++;

        if (_sessionDownvoteOrExcludeCount >= 2 && !_recoveryPromptShownThisSession)
        {
            _recoveryPromptShownThisSession = true;
            Logs.Log("Relay", $"Multiple flagged IPs ({_sessionDownvoteOrExcludeCount}) detected this session — offering Aggressive Blocking + restart guidance.");

            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.RecoverySuggestion,
                Title = "MULTIPLE UNWANTED SERVERS FLAGGED",
                Subtitle = "Enable Aggressive Blocking (blocks flagged /24 subnets + AS57976 edge relays) or restart Overwatch between matches to flush cached ping routes.",
                RequiresResponse = true,
                AutoDismissMs = 0,
                Actions =
                [
                    new("AGGRESSIVE", "ENABLE AGGRESSIVE BLOCKS", IsPrimary: true),
                    new("RESTART_TIP", "I'LL RESTART OVERWATCH", IsPrimary: false)
                ],
                OnActionSelected = key =>
                {
                    if (key == "AGGRESSIVE") ApplyAggressiveEscalation();
                    else Logs.Log("Relay", "User opted to restart Overwatch between matches to flush Blizzard cached routes.");
                }
            });
        }
    }

    private void ApplyAggressiveEscalation()
    {
        int addedSubnets = 0;
        lock (_settingsLock)
        {
            Settings.StrictRelayContainment = true;
            foreach (string ip in _sessionFlaggedIps)
            {
                string? slash24 = ToIpv4Slash24(ip);
                if (!string.IsNullOrWhiteSpace(slash24) &&
                    !Settings.DynamicBlockedSubnets.Contains(slash24, StringComparer.OrdinalIgnoreCase))
                {
                    Settings.DynamicBlockedSubnets.Add(slash24);
                    addedSubnets++;
                }
            }
        }

        SaveSettings();
        Logs.Log("Relay", $"Aggressive Blocking activated: Strict Relay Containment ON + {addedSubnets} flagged /24 subnet(s) added.");

        Dictionary<string, ServerSelectionState> snap = GetServerStatesSnapshot();
        if (snap.Count > 0)
        {
            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(Database, snap);
            ArmBlockedDatacenters(effectiveBlocks);
        }

        PlaySemanticCue("reconnected", "chime_confirm");
    }

    private static string? ToIpv4Slash24(string ipStr)
    {
        if (!IPAddress.TryParse(ipStr, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;

        byte[] b = ip.GetAddressBytes();
        return $"{b[0]}.{b[1]}.{b[2]}.0/24";
    }

    private void CloseNewIpContext()
    {
        Hotkeys.IsNewIpPromptActive = false;
        _activeNewIpMatch = null;
        _activeNewIpCandidateCodes.Clear();
        _isNewIpStage2 = false;
        DismissNewIpNotificationRequested?.Invoke();
    }

    // -------------------------------------------------------------------------
    // Match Lifecycle Events
    // -------------------------------------------------------------------------
    private void OnMatchStarted(MatchRecord match)
    {
        _midMatchPromptShownForActiveMatch = false;
        match.Teammates = BuildCurrentPartyTeammates();
        match.RoomId = SquadCodec.RoomId;
        match.IsRelayedConnection = BlizzardRelayService.IsBlizzardRelayIp(match.RemoteIp);
        ActiveMatchChanged?.Invoke(match);

        string routeType = match.IsRelayedConnection ? "RELAYED (AS57976)" : "DIRECT";
        Logs.Log("Match", $"START | {routeType} | {match.DetectedDatacenter.ToUpperInvariant()} ({match.DisplayName}) | {match.RemoteIp}:{match.RemotePort} | CIDR: {match.MatchedCidr ?? "UNMAPPED"} | Mode: {match.GameModeTag}");

        if (match.IsUnmappedIp && !match.IsRelayedConnection)
        {
            Logs.Log("Discovery", $"Unmapped/Relay IP detected ({match.RemoteIp}:{match.RemotePort}) — awaiting user tag or PTR decode.");

            List<string> allowedCandidates = GetServerStatesSnapshot()
                .Where(kv => kv.Value == ServerSelectionState.Preferred)
                .Select(kv => kv.Key)
                .Take(4)
                .ToList();

            _activeNewIpMatch = match;
            _activeNewIpCandidateCodes = allowedCandidates;
            _isNewIpStage2 = false;
            Hotkeys.IsNewIpPromptActive = true;

            var actions = new List<NotificationActionOption>();
            if (allowedCandidates.Count > 0)
            {
                for (int i = 0; i < allowedCandidates.Count; i++)
                {
                    string code = allowedCandidates[i];
                    actions.Add(new NotificationActionOption($"TAG_{i}", $"[{i + 1}] {code.ToUpperInvariant()}", IsPrimary: i == 0));
                }
                actions.Add(new NotificationActionOption("NONE", "NONE OF THEM", IsPrimary: false));
            }
            else
            {
                actions.Add(new NotificationActionOption("UPVOTE", "YES (CONFIRM)", IsPrimary: true));
                actions.Add(new NotificationActionOption("NONE", "NO (GUESS SERVER)", IsPrimary: false));
            }

            PlaySemanticCue("new_server", "ow_notify");
            RaiseNotification(new InAppNotificationRequest
            {
                Trigger = NotificationTriggerType.NewServerFound,
                Title = match.IsRelayedConnection ? "BLIZZARD RELAY DETECTED" : "NEW SERVER DETECTED",
                Subtitle = allowedCandidates.Count > 0
                    ? $"IP {match.RemoteIp} — is this one of your selected servers? (Ctrl+Alt+1..{allowedCandidates.Count} or Ctrl+Alt+Down)"
                    : $"Unmapped server IP {match.RemoteIp}. Confirm or pick which server it is?",
                RequiresResponse = true,
                AutoDismissMs = 0,
                Actions = actions,
                OnActionSelected = key =>
                {
                    if (key.StartsWith("TAG_") && int.TryParse(key[4..], out int idx))
                        ResolveActiveNewIpChoice(idx);
                    else if (key == "UPVOTE")
                    {
                        match.UserFeedback = "UPVOTE";
                        History.UpsertMatch(match);
                        PlaySemanticCue("server_confirmed", "chime_confirm");
                        CloseNewIpContext();
                    }
                    else
                        ResolveActiveNewIpNone();
                },
                OnDismissed = () =>
                {
                    Hotkeys.IsNewIpPromptActive = false;
                    _activeNewIpMatch = null;
                    _isNewIpStage2 = false;
                }
            });
            return;
        }

        PlaySemanticCue(null, "ow_notify");
        RaiseNotification(new InAppNotificationRequest
        {
            Trigger = NotificationTriggerType.GameStarted,
            Title = "MATCH STARTED",
            Subtitle = $"Connected to {match.DisplayName} ({match.DetectedDatacenter.ToUpperInvariant()}) • {match.GameModeTag}",
            AutoDismissMs = 4200
        });
    }

    private void OnMatchRelayPtrDecoded(MatchRecord match, RelayFacilityInfo ptr)
    {
        match.RelayPtrHostname = ptr.PtrHostname;
        Logs.Log("Relay", !string.IsNullOrWhiteSpace(ptr.PtrHostname)
            ? $"PTR Decoded {ptr.IpAddress} -> {ptr.PtrHostname} | Facility: {ptr.CityName} ({ptr.DatacenterCode.ToUpperInvariant()})"
            : $"PTR Lookup {ptr.IpAddress} -> no reverse hostname published (Blizzard AS57976 relay).");

        if (MatchMonitor.ActiveMatch == match) ActiveMatchChanged?.Invoke(match);
    }

    private void OnMatchEnded(MatchRecord match)
    {
        ActiveMatchChanged?.Invoke(null);
        if (_activeNewIpMatch == match) CloseNewIpContext();

        History.UpsertMatch(match);

        int mins = Math.Max(1, (int)Math.Round(match.DurationSeconds / 60.0));
        Logs.Log("Match", $"END | {match.DetectedDatacenter.ToUpperInvariant()} ({match.RemoteIp}) | Duration: {match.DurationSeconds:0.0}s | Session Games: {MatchMonitor.GetMatchHistorySnapshot().Count}");

        PlaySemanticCue(null, "chime_confirm");
        RaiseNotification(new InAppNotificationRequest
        {
            Trigger = NotificationTriggerType.GameEnded,
            Title = "MATCH ENDED",
            Subtitle = $"Finished on {match.DisplayName} ({match.DetectedDatacenter.ToUpperInvariant()}) • ~{mins} min",
            AutoDismissMs = 3800
        });

        if (_hasPendingMatchEndWfpApply)
        {
            _hasPendingMatchEndWfpApply = false;
            Logs.Log("WFP", "Applying queued server rule changes now that match ended.");
            ScheduleDebouncedWfpApply();
        }

        if (_syncDeferredUntilMatchEnd)
        {
            _ = Task.Run(() => SyncDatabaseInternalAsync(forceSync: false, _shutdownCts.Token));
        }
    }

    private async Task BackgroundMonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
        int tickCount = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                tickCount++;
                MatchMonitor.PollMatchState(Database, Wfp.ArmedDatacenterCodes);

                OverwatchProcessStatus ow = SystemInterop.GetOverwatchProcessStatus();
                if (ow.IsRunning && !_wasOverwatchRunning)
                {
                    _wasOverwatchRunning = true;

                    if (Settings.AutoArmOnOverwatchLaunch && !_autoArmedThisLaunch &&
                        FilterState == "MONITOR_ONLY" && Settings.LastArmedBlockCodes.Count > 0)
                    {
                        _autoArmedThisLaunch = true;
                        ArmBlockedDatacenters(Settings.LastArmedBlockCodes);
                    }

                    string modeLabel = FilterState == "ARMED"
                        ? (Settings.ActiveProfileSlot is int slot
                            ? $"Engaged • Profile {slot} active"
                            : $"Engaged • {Wfp.ArmedDatacenterCodes.Count} server(s) filtered")
                        : "Disengaged (no server filters active)";

                    Logs.Log("Runtime", $"Overwatch.exe launched (PID {ow.ProcessId}) — {modeLabel}.");
                    PlaySemanticCue(FilterState == "ARMED" ? "lw_armed" : "lw_passive", "ow_launch");
                    RaiseNotification(new InAppNotificationRequest
                    {
                        Trigger = NotificationTriggerType.GameLaunched,
                        Title = "OVERWATCH LAUNCHED",
                        Subtitle = $"Game detected • {modeLabel}",
                        AutoDismissMs = 4200
                    });
                }
                else if (!ow.IsRunning && _wasOverwatchRunning)
                {
                    _wasOverwatchRunning = false;
                    _autoArmedThisLaunch = false;

                    int sessionGames = MatchMonitor.GetMatchHistorySnapshot().Count;
                    Logs.Log("Runtime", $"Overwatch.exe closed — {sessionGames} match(es) recorded this session. Auto-syncing LWS server database...");
                    _ = Task.Run(() => SyncDatabaseAsync(_shutdownCts.Token, reason: "Overwatch closed — syncing latest Server Database from LWS..."), ct);
                    PlaySemanticCue(null, "ow_close");
                    RaiseNotification(new InAppNotificationRequest
                    {
                        Trigger = NotificationTriggerType.GameClosed,
                        Title = "OVERWATCH CLOSED",
                        Subtitle = $"Session complete • {sessionGames} match(es) recorded.",
                        AutoDismissMs = 4000
                    });
                }

                if (Settings.EnableResourceCaps && (DateTime.UtcNow - _lastRamTrimCheckUtc).TotalSeconds >= 60.0)
                {
                    _lastRamTrimCheckUtc = DateTime.UtcNow;
                    if (Resources.TrimMemoryIfNeeded(force: false))
                    {
                        ResourceSnapshot snap = Resources.GetSnapshot();
                        Logs.Log("Resource", $"Trimmed cold working set -> {snap.WorkingSetMb:0.0} MB (Target: {snap.TargetRamMb} MB).");
                    }
                }

                // Refresh Battle.net login exemption IPs every 30 minutes while engaged
                if (FilterState == "ARMED" && (DateTime.UtcNow - _lastBnetRefreshUtc).TotalMinutes >= 30.0)
                {
                    _lastBnetRefreshUtc = DateTime.UtcNow;
                    _ = BlizzardRelayService.ResolveBattleNetLoginIpsAsync(ct);
                }

                if (tickCount % 120 == 0 && !IsDatabaseSyncing)
                {
                    var (hasNewDb, remoteVer) = await _dbService.CheckRemoteDatabaseVersionAsync(Database.DbVersion, ct).ConfigureAwait(false);
                    if (hasNewDb && !string.Equals(AvailableDatabaseVersion, remoteVer, StringComparison.OrdinalIgnoreCase))
                    {
                        IsDatabaseUpdateAvailable = true;
                        AvailableDatabaseVersion = remoteVer;
                        DatabaseUpdateAvailableChanged?.Invoke(true, remoteVer);
                        Logs.Log("Cloud", "Server Database update available on LWS: " + remoteVer + " (current: " + Database.DbVersion + ").");
                        RaiseNotification(new InAppNotificationRequest
                        {
                            Trigger = NotificationTriggerType.RecoverySuggestion,
                            Title = "SERVER DATABASE UPDATE AVAILABLE",
                            Subtitle = "New server IP database (" + remoteVer + ") is live on LWS. Update now or let it auto-sync when Overwatch closes.",
                            AutoDismissMs = 5500
                        });
                    }
                }

                if (tickCount % 20 == 0 &&
                    (DateTime.UtcNow - _lastAutoSyncCheckUtc).TotalHours >= ServerDatabaseService.AutoSyncIntervalHours)
                {
                    _lastAutoSyncCheckUtc = DateTime.UtcNow;
                    _ = Task.Run(() => SyncDatabaseInternalAsync(forceSync: false, ct), ct);
                    _ = Task.Run(() => CloudSync.SyncOfficialFeedsAsync(Database, CloudCachePath, forceRefresh: false, ct), ct);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RaiseNotification(InAppNotificationRequest req) => NotificationRequested?.Invoke(req);

    private static string ResolveSeedDatabasePath(string baseDir)
    {
        string direct = Path.Combine(baseDir, "data", "servers.json");
        if (File.Exists(direct)) return direct;

        string? dir = baseDir;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "data", "servers.json");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return direct;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Non-blocking shutdown: immediately cancel background loops and flush WFP
        _shutdownCts.Cancel();
        try { _backgroundLoopTask?.Wait(500); } catch { }

        lock (_debounceLock)
        {
            _wfpDebounceCts?.Cancel();
            _wfpDebounceCts?.Dispose();
        }

        LiveRelay.Dispose();
        Hotkeys.Dispose();
        MatchMonitor.Dispose();
        Wfp.Dispose();
        Audio.Dispose();
        Resources.Dispose();
        _shutdownCts.Dispose();
    }
}