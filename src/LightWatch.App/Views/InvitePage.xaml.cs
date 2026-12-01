// File: Project-LightWatch-App/src/LightWatch.App/Views/InvitePage.xaml.cs
// Purpose: State-driven Squad page code-behind — removes legacy dummy Add Friend stub,
//          wires randomized 6-of-18 Animal Lock + 3-try lockout, live Change Lock,
//          Disband / Promote / Kick, and actionable Share on Discord feedback.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LightWatch.App.Controls;
using LightWatch.App.Services;
using LightWatch.Core.Models;
using LightWatch.Core.Network;
using LightWatch.Core.Squad;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace LightWatch.App.Views;

public sealed class AnimalCardItem : ObservableObject
{
    private bool _isSelected;
    private SolidColorBrush _cardBgBrush = new(Color.FromArgb(60, 15, 23, 42));
    private SolidColorBrush _cardBorderBrush = new(Color.FromArgb(80, 100, 116, 139));

    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string FallbackEmoji { get; init; } = "🦊";
    public ImageSource? ThumbnailSource { get; init; }

    public SolidColorBrush CardBgBrush { get => _cardBgBrush; set => SetProperty(ref _cardBgBrush, value); }
    public SolidColorBrush CardBorderBrush { get => _cardBorderBrush; set => SetProperty(ref _cardBorderBrush, value); }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                CardBgBrush = value
                    ? new SolidColorBrush(Color.FromArgb(75, 40, 200, 255))
                    : new SolidColorBrush(Color.FromArgb(60, 15, 23, 42));
                CardBorderBrush = value
                    ? new SolidColorBrush(Color.FromArgb(255, 103, 232, 249))
                    : new SolidColorBrush(Color.FromArgb(80, 100, 116, 139));
            }
        }
    }
}

public sealed class PartyMemberRowItem
{
    public int Slot { get; init; }
    public string ClientId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string PingSummary { get; init; } = string.Empty;
    public string Initials { get; init; } = "LW";
    public ImageSource? AvatarSource { get; init; }
    public Visibility AvatarVisibility { get; init; } = Visibility.Collapsed;
    public Visibility LeaderActionsVisibility { get; init; } = Visibility.Collapsed;
    public SolidColorBrush RingBrush { get; init; } = new(Color.FromArgb(255, 40, 200, 255));
    public SolidColorBrush AvatarBgBrush { get; init; } = new(Color.FromArgb(48, 40, 200, 255));
    public SolidColorBrush RoleBadgeBgBrush { get; init; } = new(Color.FromArgb(35, 148, 163, 184));
    public SolidColorBrush RoleBadgeFgBrush { get; init; } = new(Color.FromArgb(255, 203, 213, 225));
}

public sealed partial class InvitePage : Page
{
    private readonly ObservableCollection<PartyMemberRowItem> _members = new();
    private readonly ObservableCollection<AnimalCardItem> _createAnimals = new();
    private readonly ObservableCollection<AnimalCardItem> _liveAnimals = new();
    private readonly ObservableCollection<AnimalCardItem> _joinAnimals = new();

    private CancellationTokenSource? _inspectCts;
    private bool _isInitializing = true;
    private string _selectedCreateAnimalId = string.Empty;
    private string _selectedLiveAnimalId = string.Empty;
    private string _selectedJoinAnimalId = string.Empty;
    private PartyLockMode _detectedJoinLockMode = PartyLockMode.None;

    public InvitePage()
    {
        InitializeComponent();
        PartyMembersListView.ItemsSource = _members;
        CreateAnimalGrid.ItemsSource = _createAnimals;
        LiveAnimalGrid.ItemsSource = _liveAnimals;
        JoinAnimalGrid.ItemsSource = _joinAnimals;

        ShuffleAnimalGrid(_createAnimals, ref _selectedCreateAnimalId, autoSelectFirst: true);
        ShuffleAnimalGrid(_liveAnimals, ref _selectedLiveAnimalId, autoSelectFirst: true);

        LoadIdentityAndPrefs();
        CreateLockModeCombo.SelectedIndex = 0;
        LiveLockModeCombo.SelectedIndex = 0;
        _isInitializing = false;

        RefreshUi();
        UpdateRelayBadge(App.Runtime.LiveRelay.ConnectionState);

        App.Runtime.PartyRosterChanged += OnPartyRosterChanged;
        App.Runtime.RelayConnectionStateChanged += OnRelayConnectionStateChanged;
        App.Runtime.DiscordIdentityChanged += OnDiscordIdentityChanged;
        Unloaded += OnPageUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string prefillCode && !string.IsNullOrWhiteSpace(prefillCode))
        {
            if (App.Runtime.SquadCodec.IsActive)
            {
                InviteFeedbackText.Text = "Leave or disband your current squad before joining " + (SquadConfigCodec.FormatShortCode(prefillCode) ?? prefillCode) + ".";
            }
            else
            {
                JoinCodeBox.Text = SquadConfigCodec.FormatShortCode(prefillCode) ?? prefillCode;
            }
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        App.Runtime.PartyRosterChanged -= OnPartyRosterChanged;
        App.Runtime.RelayConnectionStateChanged -= OnRelayConnectionStateChanged;
        App.Runtime.DiscordIdentityChanged -= OnDiscordIdentityChanged;
    }

    private void OnPartyRosterChanged() => DispatcherQueue?.TryEnqueue(RefreshUi);
    private void OnDiscordIdentityChanged() => DispatcherQueue?.TryEnqueue(() => { RefreshIdentityPreview(); RefreshUi(); });
    private void OnRelayConnectionStateChanged(RelayConnectionState state) => DispatcherQueue?.TryEnqueue(() => UpdateRelayBadge(state));

    private void UpdateRelayBadge(RelayConnectionState state)
    {
        switch (state)
        {
            case RelayConnectionState.Connected:
                RelayStatusText.Text = "LWS: CONNECTED";
                RelayStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
                RelayStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 34, 197, 94));
                break;
            case RelayConnectionState.Connecting:
            case RelayConnectionState.Reconnecting:
                RelayStatusText.Text = "LWS: SYNCING...";
                RelayStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
                RelayStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 245, 158, 11));
                break;
            default:
                RelayStatusText.Text = "LWS: OFFLINE";
                RelayStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 159, 176, 199));
                RelayStatusBadge.Background = new SolidColorBrush(Color.FromArgb(38, 148, 163, 184));
                break;
        }
    }

    private static void ShuffleAnimalGrid(ObservableCollection<AnimalCardItem> target, ref string selectedId, bool autoSelectFirst, IReadOnlyList<string>? fixedIds = null)
    {
        target.Clear();
        List<AnimalLockOption> chosen = fixedIds != null && fixedIds.Count >= 2
            ? SquadConfigCodec.ResolveAnimalChoicesOrRandom(fixedIds, 6)
            : SquadConfigCodec.GetRandomizedAnimalGrid(null, 6);

        if (autoSelectFirst && chosen.Count > 0) selectedId = chosen[0].Id;
        else if (!autoSelectFirst) selectedId = string.Empty;

        foreach (AnimalLockOption opt in chosen)
        {
            ImageSource? thumb = null;
            try { thumb = new BitmapImage(new Uri(opt.ImageUrl)); } catch { }

            target.Add(new AnimalCardItem
            {
                Id = opt.Id,
                DisplayName = opt.DisplayName,
                FallbackEmoji = opt.FallbackEmoji,
                ThumbnailSource = thumb,
                IsSelected = !string.IsNullOrEmpty(selectedId) && opt.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase)
            });
        }
    }

    private void LoadIdentityAndPrefs()
    {
        AppSettings s = App.Runtime.Settings;
        UseDiscordIdentityToggle.IsOn = s.UseDiscordProfileIdentity;
        CustomNameBox.Text = s.CustomDisplayName;
        AllowPublicLinkToggle.IsOn = s.AllowPublicPartyLinkOnRequest;
        RefreshIdentityPreview();
    }

    private void RefreshIdentityPreview()
    {
        LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
        PreviewNameText.Text = id.DisplayName;
        PreviewInitialsText.Text = id.DisplayName.Length >= 2
            ? id.DisplayName[..2].ToUpperInvariant()
            : id.DisplayName.ToUpperInvariant();
        PreviewModeText.Text = id.IsDiscordProfile
            ? "Discord Profile (LWDB)"
            : (!string.IsNullOrWhiteSpace(App.Runtime.Settings.DiscordCallsign)
                ? "Base Profile (Custom)"
                : "Base Profile");

        if (id.IsDiscordProfile && !string.IsNullOrWhiteSpace(id.AvatarUrl))
        {
            try
            {
                PreviewAvatarBrush.ImageSource = new BitmapImage(new Uri(id.AvatarUrl));
                PreviewAvatarEllipse.Visibility = Visibility.Visible;
            }
            catch
            {
                PreviewAvatarEllipse.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            PreviewAvatarEllipse.Visibility = Visibility.Collapsed;
        }

        Color accent = PartyDockBar.ParseHexColor(id.AccentColorHex, Color.FromArgb(255, 40, 200, 255));
        PreviewAvatarRing.BorderBrush = new SolidColorBrush(accent);
        PreviewAvatarRing.Background = new SolidColorBrush(Color.FromArgb(52, accent.R, accent.G, accent.B));
        IdentityPreviewButton.BorderBrush = new SolidColorBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));

        BaseIdentityControlsPanel.Visibility = id.IsDiscordProfile ? Visibility.Collapsed : Visibility.Visible;

        bool hasLegacyBind = !string.IsNullOrWhiteSpace(App.Runtime.Settings.DiscordCallsign) &&
                             string.IsNullOrWhiteSpace(App.Runtime.Settings.DiscordActionToken);
        LegacyDiscordLinkInfoBar.IsOpen = hasLegacyBind;
    }

    private void OnToggleIdentityEditorClick(object sender, RoutedEventArgs e)
    {
        IdentityEditorDrawer.Visibility = IdentityEditorDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnOpenDiscordTabClick(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToDiscordHistory(null);
    }

    private void OnIdentityModeToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.Settings.UseDiscordProfileIdentity = UseDiscordIdentityToggle.IsOn;
        App.Runtime.SaveSettings();
        RefreshIdentityPreview();
    }

    private void OnSaveIdentityClick(object sender, RoutedEventArgs e)
    {
        string name = string.IsNullOrWhiteSpace(CustomNameBox.Text) ? "Agent" : CustomNameBox.Text.Trim();
        App.Runtime.Settings.CustomDisplayName = name;
        App.Runtime.SaveSettings();
        RefreshIdentityPreview();
        InviteFeedbackText.Text = "Updated your squad display name to " + name + ".";
    }

    private void OnColorSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
        {
            App.Runtime.Settings.CustomAccentColorHex = hex;
            App.Runtime.SaveSettings();
            RefreshIdentityPreview();
        }
    }

    private void OnAllowPublicLinkToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Runtime.Settings.AllowPublicPartyLinkOnRequest = AllowPublicLinkToggle.IsOn;
        App.Runtime.SaveSettings();
    }

    private void OnCreateLockModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        int idx = CreateLockModeCombo.SelectedIndex;
        CreatePasscodeBox.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        CreateAnimalPickerPanel.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (idx == 2)
        {
            ShuffleAnimalGrid(_createAnimals, ref _selectedCreateAnimalId, autoSelectFirst: true);
        }
    }

    private void OnShuffleCreateAnimalsClick(object sender, RoutedEventArgs e)
        => ShuffleAnimalGrid(_createAnimals, ref _selectedCreateAnimalId, autoSelectFirst: true);

    private void OnCreateAnimalCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string animalId }) return;
        _selectedCreateAnimalId = animalId;
        foreach (AnimalCardItem card in _createAnimals)
        {
            card.IsSelected = card.Id.Equals(animalId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnLiveLockModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        int idx = LiveLockModeCombo.SelectedIndex;
        LivePasscodeBox.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        LiveAnimalPickerPanel.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (idx == 2)
        {
            ShuffleAnimalGrid(_liveAnimals, ref _selectedLiveAnimalId, autoSelectFirst: true);
        }
    }

    private void OnShuffleLiveAnimalsClick(object sender, RoutedEventArgs e)
        => ShuffleAnimalGrid(_liveAnimals, ref _selectedLiveAnimalId, autoSelectFirst: true);

    private void OnLiveAnimalCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string animalId }) return;
        _selectedLiveAnimalId = animalId;
        foreach (AnimalCardItem card in _liveAnimals)
        {
            card.IsSelected = card.Id.Equals(animalId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnJoinAnimalCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string animalId }) return;
        _selectedJoinAnimalId = animalId;
        foreach (AnimalCardItem card in _joinAnimals)
        {
            card.IsSelected = card.Id.Equals(animalId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async void OnJoinCodeTextChanged(object sender, TextChangedEventArgs e)
    {
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = null;

        string raw = JoinCodeBox.Text.Trim();
        if (raw.Length < 6)
        {
            _detectedJoinLockMode = PartyLockMode.None;
            JoinPasscodeBox.Visibility = Visibility.Collapsed;
            JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        string? shortCode = SquadConfigCodec.TryNormalizeShortCode(raw);
        if (!string.IsNullOrWhiteSpace(shortCode))
        {
            var cts = new CancellationTokenSource();
            _inspectCts = cts;
            try
            {
                await Task.Delay(250, cts.Token);
                ShortRoomInfoResult info = await App.Runtime.LiveRelay.InspectShortRoomAsync(shortCode, cts.Token);
                if (cts.IsCancellationRequested) return;

                if (!info.Active)
                {
                    _detectedJoinLockMode = PartyLockMode.None;
                    JoinPasscodeBox.Visibility = Visibility.Collapsed;
                    JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
                    InviteFeedbackText.Text = info.Message ?? "Squad room not found or leader has disbanded it.";
                    return;
                }

                _detectedJoinLockMode = info.LockMode;
                JoinPasscodeBox.Visibility = info.LockMode == PartyLockMode.Passcode ? Visibility.Visible : Visibility.Collapsed;
                JoinAnimalPickerPanel.Visibility = info.LockMode == PartyLockMode.AnimalPicture ? Visibility.Visible : Visibility.Collapsed;

                if (info.LockMode == PartyLockMode.AnimalPicture)
                {
                    ShuffleAnimalGrid(_joinAnimals, ref _selectedJoinAnimalId, autoSelectFirst: false, fixedIds: info.AnimalChoices);
                    JoinAnimalPromptText.Text = "Animal Picture Lock — pick the secret animal your leader named (3 tries max):";
                }

                string lockNote = info.LockMode switch
                {
                    PartyLockMode.Passcode => " • Passcode Required",
                    PartyLockMode.AnimalPicture => " • Animal Picture Lock",
                    _ => string.Empty
                };
                InviteFeedbackText.Text = string.Format(
                    "Found Squad {0} hosted by {1} ({2}/6 • {3} filtered server(s){4}).",
                    SquadConfigCodec.FormatShortCode(shortCode), info.LeaderName, info.MemberCount, info.BlockedCount, lockNote);
            }
            catch (OperationCanceledException) { }
            return;
        }

        // Legacy LW1-... offline code inspection
        SquadCodeInspection inspect = SquadConfigCodec.InspectShareCode(raw);
        if (!inspect.Valid)
        {
            _detectedJoinLockMode = PartyLockMode.None;
            JoinPasscodeBox.Visibility = Visibility.Collapsed;
            JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _detectedJoinLockMode = inspect.LockMode;
        JoinPasscodeBox.Visibility = inspect.LockMode == PartyLockMode.Passcode ? Visibility.Visible : Visibility.Collapsed;
        JoinAnimalPickerPanel.Visibility = inspect.LockMode == PartyLockMode.AnimalPicture ? Visibility.Visible : Visibility.Collapsed;
        if (inspect.LockMode == PartyLockMode.AnimalPicture)
        {
            ShuffleAnimalGrid(_joinAnimals, ref _selectedJoinAnimalId, autoSelectFirst: false, fixedIds: ["fox", "owl", "wolf", "otter", "panda", "lynx"]);
        }
    }

    private void OnCreateInviteClick(object sender, RoutedEventArgs e)
    {
        PartyLockMode lockMode = CreateLockModeCombo.SelectedIndex switch
        {
            1 => PartyLockMode.Passcode,
            2 => PartyLockMode.AnimalPicture,
            _ => PartyLockMode.None
        };

        string? secret = lockMode switch
        {
            PartyLockMode.Passcode => CreatePasscodeBox.Text.Trim(),
            PartyLockMode.AnimalPicture => _selectedCreateAnimalId,
            _ => null
        };

        if (lockMode == PartyLockMode.Passcode && string.IsNullOrWhiteSpace(secret))
        {
            InviteFeedbackText.Text = "Enter a passcode before creating a Passcode-Locked squad.";
            return;
        }

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
            App.Runtime.Database, App.Runtime.GetServerStatesSnapshot());

        LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
        string[] animalChoices = lockMode == PartyLockMode.AnimalPicture
            ? _createAnimals.Select(a => a.Id).ToArray()
            : [];

        SquadShareResult share = App.Runtime.SquadCodec.CreateShareCode(
            dbVersion: App.Runtime.Database.DbVersion,
            blockedCodes: effectiveBlocks,
            leaderLabel: id.DisplayName,
            lockMode: lockMode,
            lockSecret: secret,
            allowPublicLinkOnRequest: AllowPublicLinkToggle.IsOn,
            leaderAccentColorHex: id.AccentColorHex,
            leaderAvatarUrl: id.AvatarUrl,
            leaderPings: App.Runtime.GetLocalPingSnapshot(),
            animalChoices: animalChoices,
            leaderDiscordUserId: App.Runtime.Settings.DiscordUserId,
            leaderClientId: App.Runtime.LiveRelay.LocalClientId);

        _ = App.Runtime.ConnectLivePartyAsync(share.RoomId, isLeader: true);
        RecordTeamUpSession(share.RoomId);

        App.Runtime.NotifyPartyActivity("SQUAD CREATED", string.Format("Code {0} is live ({1} filtered server(s)).", share.DisplayCode, effectiveBlocks.Count));
        InviteFeedbackText.Text = string.Format("Squad {0} is live — read the 6-char code aloud or click Share on Discord.", share.DisplayCode);
        RefreshUi();
    }

    private void OnToggleChangeLockClick(object sender, RoutedEventArgs e)
    {
        bool opening = LiveLockEditorPanel.Visibility != Visibility.Visible;
        LiveLockEditorPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening)
        {
            _isInitializing = true;
            LiveLockModeCombo.SelectedIndex = (int)App.Runtime.SquadCodec.ActiveLockMode;
            LivePasscodeBox.Visibility = LiveLockModeCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            LiveAnimalPickerPanel.Visibility = LiveLockModeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            _isInitializing = false;
            if (LiveLockModeCombo.SelectedIndex == 2)
            {
                ShuffleAnimalGrid(_liveAnimals, ref _selectedLiveAnimalId, autoSelectFirst: true);
            }
        }
    }

    private async void OnApplyLiveLockClick(object sender, RoutedEventArgs e)
    {
        PartyLockMode mode = LiveLockModeCombo.SelectedIndex switch
        {
            1 => PartyLockMode.Passcode,
            2 => PartyLockMode.AnimalPicture,
            _ => PartyLockMode.None
        };

        string? secret = mode switch
        {
            PartyLockMode.Passcode => LivePasscodeBox.Text.Trim(),
            PartyLockMode.AnimalPicture => _selectedLiveAnimalId,
            _ => null
        };

        if (mode == PartyLockMode.Passcode && string.IsNullOrWhiteSpace(secret))
        {
            InviteFeedbackText.Text = "Enter a passcode before applying Passcode Lock.";
            return;
        }

        string[] choices = mode == PartyLockMode.AnimalPicture ? _liveAnimals.Select(a => a.Id).ToArray() : [];
        await App.Runtime.UpdateSquadLockAsync(mode, secret, AllowPublicLinkToggle.IsOn, choices);

        LiveLockEditorPanel.Visibility = Visibility.Collapsed;
        LivePasscodeBox.Text = string.Empty;
        InviteFeedbackText.Text = "Updated live squad lock to " + mode + " (failed-attempt counters reset).";
        RefreshUi();
    }

    private async void OnShareOnDiscordClick(object sender, RoutedEventArgs e)
    {
        SquadConfigCodec codec = App.Runtime.SquadCodec;
        string? actionToken = App.Runtime.Settings.DiscordActionToken;

        if (!codec.IsActive || string.IsNullOrWhiteSpace(codec.RoomId))
        {
            InviteFeedbackText.Text = "Create a squad first before sharing on Discord.";
            return;
        }

        if (string.IsNullOrWhiteSpace(actionToken))
        {
            LegacyDiscordLinkInfoBar.IsOpen = true;
            InviteFeedbackText.Text = !string.IsNullOrWhiteSpace(App.Runtime.Settings.DiscordCallsign)
                ? "Your Discord link is from an older version — open the Discord tab, unlink, and run /lw bind once to unlock Share on Discord."
                : "Link your Discord account first (run /lw bind in Discord) to enable 1-click Discord sharing.";
            return;
        }

        ShareDiscordButton.IsEnabled = false;
        ShareDiscordButtonText.Text = "Sharing...";

        try
        {
            List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
                App.Runtime.Database, App.Runtime.GetServerStatesSnapshot());

            DiscordShareResult res = await App.Runtime.LiveRelay.SharePartyOnDiscordAsync(
                actionToken: actionToken,
                shortCode: codec.RoomId,
                displayCode: codec.DisplayShortCode ?? codec.RoomId,
                lockMode: codec.ActiveLockMode,
                blockedCodes: effectiveBlocks);

            InviteFeedbackText.Text = res.Message;
            if (res.Ok) App.Runtime.PlaySemanticCue("server_confirmed", "chime_confirm");
        }
        finally
        {
            ShareDiscordButton.IsEnabled = true;
            ShareDiscordButtonText.Text = "Share on Discord";
        }
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        string? codeToCopy = App.Runtime.SquadCodec.DisplayShortCode ?? App.Runtime.SquadCodec.ShareCode;
        if (string.IsNullOrWhiteSpace(codeToCopy)) return;

        var pkg = new DataPackage();
        pkg.SetText(codeToCopy);
        Clipboard.SetContent(pkg);
        InviteFeedbackText.Text = "Copied squad code " + codeToCopy + " to clipboard!";
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        string? link = App.Runtime.SquadCodec.ShortJoinLink;
        if (string.IsNullOrWhiteSpace(link)) return;

        var pkg = new DataPackage();
        pkg.SetText(link);
        Clipboard.SetContent(pkg);
        InviteFeedbackText.Text = "Copied 1-click join link to clipboard!";
    }

    private async void OnDisbandSquadClick(object sender, RoutedEventArgs e)
    {
        await App.Runtime.DisbandSquadAsync();
        LiveLockEditorPanel.Visibility = Visibility.Collapsed;
        InviteFeedbackText.Text = "Squad disbanded.";
        RefreshUi();
    }

    private void OnLeavePartyClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.SquadCodec.LeaveSquad();
        _ = App.Runtime.DisconnectLivePartyAsync();
        App.Runtime.NotifyPartyActivity("LEFT SQUAD", "Returned to solo play.");
        InviteFeedbackText.Text = "Left squad.";
        RefreshUi();
    }

    private async void OnPromoteMemberClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string targetCid } && !string.IsNullOrWhiteSpace(targetCid))
        {
            await App.Runtime.PromoteSquadLeaderAsync(targetCid);
            InviteFeedbackText.Text = "Transferred Squad Leadership.";
        }
    }

    private async void OnKickMemberClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string targetCid } && !string.IsNullOrWhiteSpace(targetCid))
        {
            await App.Runtime.KickSquadMemberAsync(targetCid);
            InviteFeedbackText.Text = "Removed teammate from squad.";
        }
    }

    private async void OnJoinPartyClick(object sender, RoutedEventArgs e)
    {
        string raw = JoinCodeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        string? unlockSecret = _detectedJoinLockMode switch
        {
            PartyLockMode.Passcode => JoinPasscodeBox.Text.Trim(),
            PartyLockMode.AnimalPicture => _selectedJoinAnimalId,
            _ => null
        };

        JoinPartyButton.IsEnabled = false;
        try
        {
            LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
            string? shortCode = SquadConfigCodec.TryNormalizeShortCode(raw);

            if (!string.IsNullOrWhiteSpace(shortCode))
            {
                InviteFeedbackText.Text = "Joining squad " + SquadConfigCodec.FormatShortCode(shortCode) + "...";
                ShortRoomJoinResult joinRes = await App.Runtime.LiveRelay.JoinShortRoomAsync(shortCode, unlockSecret);
                if (!joinRes.Ok)
                {
                    if (joinRes.LockMode == PartyLockMode.Passcode)
                    {
                        _detectedJoinLockMode = PartyLockMode.Passcode;
                        JoinPasscodeBox.Visibility = Visibility.Visible;
                    }
                    else if (joinRes.LockMode == PartyLockMode.AnimalPicture)
                    {
                        _detectedJoinLockMode = PartyLockMode.AnimalPicture;
                        JoinAnimalPickerPanel.Visibility = Visibility.Visible;
                        if (_joinAnimals.Count == 0)
                        {
                            ShuffleAnimalGrid(_joinAnimals, ref _selectedJoinAnimalId, autoSelectFirst: false);
                        }
                        JoinAnimalPromptText.Text = string.Format(
                            "Animal Picture Lock — pick the secret animal ({0} attempt(s) remaining):",
                            joinRes.AttemptsRemaining);
                    }

                    InviteFeedbackText.Text = joinRes.Message ?? "Could not join squad room.";
                    return;
                }

                SquadImportResult imported = App.Runtime.SquadCodec.ActivateJoinedShortRoom(
                    roomId: shortCode,
                    roomToken: joinRes.RoomToken,
                    remoteDbVersion: joinRes.DbVersion,
                    remoteBlockedCodes: joinRes.BlockedCodes,
                    lockMode: joinRes.LockMode,
                    allowPublicLink: joinRes.AllowPublic,
                    leaderLabel: joinRes.LeaderName,
                    localDb: App.Runtime.Database,
                    memberLabel: id.DisplayName,
                    memberAccentColorHex: id.AccentColorHex,
                    memberAvatarUrl: id.AvatarUrl,
                    memberPings: App.Runtime.GetLocalPingSnapshot(),
                    memberDiscordUserId: App.Runtime.Settings.DiscordUserId,
                    memberClientId: App.Runtime.LiveRelay.LocalClientId,
                    remotePreferredCodes: joinRes.PreferredCodes);

                ApplyJoinedRulesAndConnect(imported);
                return;
            }

            // Legacy LW1-... offline code join
            SquadImportResult res = App.Runtime.SquadCodec.ImportShareCode(
                rawCodeOrUri: raw,
                localDb: App.Runtime.Database,
                memberLabel: id.DisplayName,
                unlockSecret: unlockSecret,
                memberAccentColorHex: id.AccentColorHex,
                memberAvatarUrl: id.AvatarUrl,
                memberPings: App.Runtime.GetLocalPingSnapshot());

            ApplyJoinedRulesAndConnect(res);
        }
        catch (Exception ex)
        {
            InviteFeedbackText.Text = ex.Message;
        }
        finally
        {
            JoinPartyButton.IsEnabled = true;
        }
    }

    private void ApplyJoinedRulesAndConnect(SquadImportResult res)
    {
        App.Runtime.Settings.ActiveProfileSlot = null;
        App.Runtime.Settings.ServerStates.Clear();
        foreach (string code in res.BlockedCodes)
        {
            App.Runtime.Settings.ServerStates[code] = ServerSelectionState.Blocked;
        }
        App.Runtime.SaveSettings();
        App.Runtime.ArmBlockedDatacenters(res.BlockedCodes, broadcastToParty: false);

        _ = App.Runtime.ConnectLivePartyAsync(res.RoomId, isLeader: false);
        RecordTeamUpSession(res.RoomId);

        string displayRoom = SquadConfigCodec.FormatShortCode(res.RoomId) ?? res.RoomId;
        App.Runtime.NotifyPartyActivity("JOINED SQUAD", string.Format("Connected to Squad {0} ({1} server rule(s) synced).", displayRoom, res.BlockedCodes.Count));
        InviteFeedbackText.Text = string.Format("Joined Squad {0} — synced {1} server rule(s).", displayRoom, res.BlockedCodes.Count);

        JoinCodeBox.Text = string.Empty;
        JoinPasscodeBox.Text = string.Empty;
        _selectedJoinAnimalId = string.Empty;
        JoinPasscodeBox.Visibility = Visibility.Collapsed;
        JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
        RefreshUi();
    }

    private void RecordTeamUpSession(string roomId)
    {
        App.Runtime.PersistPartySession(new TeamUpHistoryEntry
        {
            RoomId = roomId,
            TimestampUtc = DateTime.UtcNow,
            Teammates = App.Runtime.BuildCurrentPartyTeammates(),
            MatchesPlayed = 0
        });
    }

    private void RefreshUi()
    {
        SquadConfigCodec codec = App.Runtime.SquadCodec;
        bool active = codec.IsActive;
        bool isLeader = codec.IsLocalLeader;

        SoloModeGrid.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        ActiveSquadContainer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (!active)
        {
            LiveLockEditorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ActiveCodeHeroText.Text = codec.DisplayShortCode ?? codec.RoomId ?? "—";
        ActiveJoinLinkText.Text = codec.ShortJoinLink ?? string.Empty;
        ActiveLockBadgeText.Text = codec.ActiveLockMode switch
        {
            PartyLockMode.Passcode      => "PASSCODE LOCKED",
            PartyLockMode.AnimalPicture => "ANIMAL LOCK (3 TRIES)",
            _                           => "OPEN SQUAD"
        };

        DisbandSquadButton.Visibility = isLeader ? Visibility.Visible : Visibility.Collapsed;
        LeaveSquadButton.Visibility = isLeader ? Visibility.Collapsed : Visibility.Visible;
        ToggleChangeLockButton.Visibility = isLeader ? Visibility.Visible : Visibility.Collapsed;
        if (!isLeader) LiveLockEditorPanel.Visibility = Visibility.Collapsed;

        // Keep Share on Discord clickable whenever active so missing/legacy links show actionable guidance
        ShareDiscordButton.IsEnabled = true;

        _members.Clear();
        string localCid = App.Runtime.LiveRelay.LocalClientId;
        IReadOnlyList<SquadMember> list = codec.GetMembersSnapshot();

        foreach (SquadMember m in list)
        {
            bool mIsLeader = string.Equals(m.Role, "LEADER", StringComparison.OrdinalIgnoreCase);
            bool isSelf = !string.IsNullOrWhiteSpace(m.ClientId) &&
                          string.Equals(m.ClientId, localCid, StringComparison.OrdinalIgnoreCase);

            Color ringColor = PartyDockBar.ParseHexColor(
                m.AccentColorHex,
                mIsLeader ? Color.FromArgb(255, 217, 179, 95) : Color.FromArgb(255, 40, 200, 255));

            ImageSource? avatarImg = null;
            if (!string.IsNullOrWhiteSpace(m.AvatarUrl))
            {
                try { avatarImg = new BitmapImage(new Uri(m.AvatarUrl)); } catch { }
            }

            string pingSummary = "Waiting for ping test...";
            if (m.PingByDatacenter.Count > 0)
            {
                var best = m.PingByDatacenter.OrderBy(kv => kv.Value).First();
                pingSummary = string.Format("Best ping: {0} ({1:0} ms)", best.Key.ToUpperInvariant(), best.Value);
            }

            bool showLeaderActions = isLeader && !isSelf && !string.IsNullOrWhiteSpace(m.ClientId);

            _members.Add(new PartyMemberRowItem
            {
                Slot = m.Slot,
                ClientId = m.ClientId,
                Label = isSelf ? m.Label + " (You)" : m.Label,
                Role = mIsLeader ? "LEADER" : "MEMBER",
                PingSummary = pingSummary,
                Initials = m.Label.Length >= 2 ? m.Label[..2].ToUpperInvariant() : m.Label.ToUpperInvariant(),
                AvatarSource = avatarImg,
                AvatarVisibility = avatarImg != null ? Visibility.Visible : Visibility.Collapsed,
                LeaderActionsVisibility = showLeaderActions ? Visibility.Visible : Visibility.Collapsed,
                RingBrush = new SolidColorBrush(ringColor),
                AvatarBgBrush = new SolidColorBrush(Color.FromArgb(48, ringColor.R, ringColor.G, ringColor.B)),
                RoleBadgeBgBrush = mIsLeader
                    ? new SolidColorBrush(Color.FromArgb(45, 217, 179, 95))
                    : new SolidColorBrush(Color.FromArgb(35, 148, 163, 184)),
                RoleBadgeFgBrush = mIsLeader
                    ? new SolidColorBrush(Color.FromArgb(255, 253, 224, 71))
                    : new SolidColorBrush(Color.FromArgb(255, 203, 213, 225))
            });
        }

        PartyHeaderText.Text = string.Format("Active Squad ({0} / {1})", list.Count, SquadConfigCodec.MaxSquadSize);
    }
}