// File: Project-LightWatch-App/src/LightWatch.App/Views/InvitePage.xaml.cs
// Purpose: InvitePage code-behind — manages Identity Preview, Passcode & Animal Picture
//          party locks, and live Cloudflare PartyRoom WebSocket connect/disconnect.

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

public sealed partial class InvitePage : Page
{
    private readonly ObservableCollection<SquadMember> _members = new();
    private readonly ObservableCollection<AnimalCardItem> _createAnimals = new();
    private readonly ObservableCollection<AnimalCardItem> _joinAnimals = new();

    private bool _isInitializing = true;
    private string _selectedCreateAnimalId = "fox";
    private string _selectedJoinAnimalId = string.Empty;
    private PartyLockMode _detectedJoinLockMode = PartyLockMode.None;

    public InvitePage()
    {
        InitializeComponent();
        PartyMembersListView.ItemsSource = _members;
        CreateAnimalGrid.ItemsSource = _createAnimals;
        JoinAnimalGrid.ItemsSource = _joinAnimals;

        PopulateAnimalGrids();
        LoadIdentityAndPrefs();
        CreateLockModeCombo.SelectedIndex = 0;
        _isInitializing = false;

        RefreshUi();

        App.Runtime.PartyRosterChanged += OnPartyRosterChanged;
        Unloaded += (_, _) => App.Runtime.PartyRosterChanged -= OnPartyRosterChanged;
    }

    private void OnPartyRosterChanged() => DispatcherQueue?.TryEnqueue(RefreshUi);

    private void PopulateAnimalGrids()
    {
        _createAnimals.Clear();
        _joinAnimals.Clear();

        foreach (AnimalLockOption opt in SquadConfigCodec.AnimalCatalog)
        {
            ImageSource? thumb = null;
            try { thumb = new BitmapImage(new Uri(opt.ImageUrl)); } catch { }

            _createAnimals.Add(new AnimalCardItem
            {
                Id = opt.Id,
                DisplayName = opt.DisplayName,
                FallbackEmoji = opt.FallbackEmoji,
                ThumbnailSource = thumb,
                IsSelected = opt.Id == _selectedCreateAnimalId
            });

            _joinAnimals.Add(new AnimalCardItem
            {
                Id = opt.Id,
                DisplayName = opt.DisplayName,
                FallbackEmoji = opt.FallbackEmoji,
                ThumbnailSource = thumb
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
                : "Base Profile (Discord Not Linked)");

        Color accent = PartyDockBar.ParseHexColor(id.AccentColorHex, Color.FromArgb(255, 40, 200, 255));
        PreviewAvatarRing.BorderBrush = new SolidColorBrush(accent);
        PreviewAvatarRing.Background = new SolidColorBrush(Color.FromArgb(52, accent.R, accent.G, accent.B));
        IdentityPreviewChip.BorderBrush = new SolidColorBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));

        BaseIdentityControlsPanel.Visibility = id.IsDiscordProfile ? Visibility.Collapsed : Visibility.Visible;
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
        InviteFeedbackText.Text = $"Updated your party identity to {name}.";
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
    }

    private void OnCreateAnimalCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string animalId }) return;
        _selectedCreateAnimalId = animalId;
        foreach (AnimalCardItem card in _createAnimals)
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

    private void OnJoinCodeTextChanged(object sender, TextChangedEventArgs e)
    {
        string raw = JoinCodeBox.Text.Trim();
        if (raw.Length < 12)
        {
            _detectedJoinLockMode = PartyLockMode.None;
            JoinPasscodeBox.Visibility = Visibility.Collapsed;
            JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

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
            InviteFeedbackText.Text = "Enter a passcode before creating a Passcode-Locked party.";
            return;
        }

        List<string> effectiveBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(
            App.Runtime.Database, App.Runtime.Settings.ServerStates);

        LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
        SquadShareResult share = App.Runtime.SquadCodec.CreateShareCode(
            dbVersion: App.Runtime.Database.DbVersion,
            blockedCodes: effectiveBlocks,
            leaderLabel: id.DisplayName,
            lockMode: lockMode,
            lockSecret: secret,
            allowPublicLinkOnRequest: AllowPublicLinkToggle.IsOn,
            leaderAccentColorHex: id.AccentColorHex,
            leaderAvatarUrl: id.AvatarUrl,
            leaderPings: App.Runtime.GetLocalPingSnapshot());

        _ = App.Runtime.ConnectLivePartyAsync(share.RoomId, isLeader: true);
        RecordTeamUpSession(share.RoomId);

        string lockSummary = lockMode switch
        {
            PartyLockMode.Passcode => " • Passcode Locked",
            PartyLockMode.AnimalPicture => $" • Animal Lock ({_selectedCreateAnimalId.ToUpperInvariant()})",
            _ => string.Empty
        };

        App.Runtime.NotifyPartyActivity("PARTY CREATED", $"Room {share.RoomId} live on Cloudflare Relay ({effectiveBlocks.Count} server rule(s){lockSummary}).");
        InviteFeedbackText.Text = $"Party {share.RoomId} is live{lockSummary} — share the code above with your teammates.";
        RefreshUi();
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(App.Runtime.SquadCodec.ShareCode)) return;

        var pkg = new DataPackage();
        pkg.SetText(App.Runtime.SquadCodec.ShareCode);
        Clipboard.SetContent(pkg);
        InviteFeedbackText.Text = "Copied invite code to clipboard!";
    }

    private void OnLeavePartyClick(object sender, RoutedEventArgs e)
    {
        App.Runtime.SquadCodec.LeaveSquad();
        _ = App.Runtime.DisconnectLivePartyAsync();
        App.Runtime.NotifyPartyActivity("LEFT PARTY", "Returned to solo play.");
        InviteFeedbackText.Text = "Left party.";
        RefreshUi();
    }

    private void OnJoinPartyClick(object sender, RoutedEventArgs e)
    {
        string raw = JoinCodeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        string? unlockSecret = _detectedJoinLockMode switch
        {
            PartyLockMode.Passcode => JoinPasscodeBox.Text.Trim(),
            PartyLockMode.AnimalPicture => _selectedJoinAnimalId,
            _ => null
        };

        try
        {
            LocalPlayerIdentity id = App.Runtime.GetLocalIdentity();
            SquadImportResult res = App.Runtime.SquadCodec.ImportShareCode(
                rawCodeOrUri: raw,
                localDb: App.Runtime.Database,
                memberLabel: id.DisplayName,
                unlockSecret: unlockSecret,
                memberAccentColorHex: id.AccentColorHex,
                memberAvatarUrl: id.AvatarUrl,
                memberPings: App.Runtime.GetLocalPingSnapshot());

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

            App.Runtime.NotifyPartyActivity("JOINED PARTY", $"Connected to live Room {res.RoomId} ({res.BlockedCodes.Count} server rule(s) synced).");
            InviteFeedbackText.Text = $"Joined Room {res.RoomId} — synced {res.BlockedCodes.Count} server rule(s).";

            JoinCodeBox.Text = string.Empty;
            JoinPasscodeBox.Text = string.Empty;
            _selectedJoinAnimalId = string.Empty;
            JoinPasscodeBox.Visibility = Visibility.Collapsed;
            JoinAnimalPickerPanel.Visibility = Visibility.Collapsed;
            RefreshUi();
        }
        catch (Exception ex)
        {
            InviteFeedbackText.Text = ex.Message;
        }
    }

    private void OnAddFriendClick(object sender, RoutedEventArgs e)
    {
        int nextSlot = App.Runtime.SquadCodec.GetMembersSnapshot().Count + 1;
        string name = string.IsNullOrWhiteSpace(AddFriendBox.Text)
            ? $"Teammate {nextSlot}"
            : AddFriendBox.Text.Trim();

        SquadAddMemberResult res = App.Runtime.SquadCodec.AddTeammate(name);
        InviteFeedbackText.Text = res.Reason;

        if (res.Added)
        {
            AddFriendBox.Text = string.Empty;
            if (!string.IsNullOrWhiteSpace(App.Runtime.SquadCodec.RoomId))
            {
                RecordTeamUpSession(App.Runtime.SquadCodec.RoomId);
            }
            App.Runtime.NotifyPartyActivity("FRIEND JOINED PARTY", $"{name} joined your party ({res.SquadCount}/{res.MaxSquadSize}).");
        }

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
        InviteCodeBox.Text = codec.ShareCode ?? string.Empty;
        InviteUriBox.Text = codec.ShareUri ?? string.Empty;
        CopyCodeButton.IsEnabled = codec.IsActive && !string.IsNullOrWhiteSpace(codec.ShareCode);
        LeavePartyButton.IsEnabled = codec.IsActive;

        _members.Clear();
        IReadOnlyList<SquadMember> list = codec.GetMembersSnapshot();
        foreach (SquadMember m in list) _members.Add(m);

        string roomTag = codec.IsActive ? $"Room {codec.RoomId} • " : string.Empty;
        PartyHeaderText.Text = $"{roomTag}Active Party ({list.Count} / {SquadConfigCodec.MaxSquadSize})";
    }
}