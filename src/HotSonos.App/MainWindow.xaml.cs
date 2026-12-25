using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HotSonos.App.Infrastructure;
using HotSonos.App.Library;
using HotSonos.Core;
using HotSonos.Core.Models;
using HotSonos.App.Mcp;
using HotSonos.App.Models;
using HotSonos.App.Services;
using HotSonos.Remote.Protocol;
using TextBox = System.Windows.Controls.TextBox;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using MenuItem = System.Windows.Controls.MenuItem;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;

namespace HotSonos.App;

public partial class MainWindow : Window
{
    private const string NoneLabel = "(none)";

    private readonly SonosManager _sonos;
    private readonly ConfigStore _store;
    private readonly AppSettings _settings;
    private readonly LibraryService? _library;
    private readonly Func<IReadOnlyList<HotsonosAction>> _applyBindings;
    private readonly Action<string> _onRoomChanged;
    private readonly Func<HotsonosAction, Task> _runAction;
    private readonly Func<string?> _mcpEndpoint;
    private readonly Func<string?> _remoteEndpoint;
    private readonly Action? _onRemoteSettingsChanged;
    private readonly Action? _showQuickTag;
    private readonly Func<string, Task<string>>? _applyLayout;
    private readonly HotkeyConfig _cycleLayouts;
    private bool _suppressLayoutUi;
    private readonly List<CheckBox> _layoutRoomChecks = [];
    private DispatcherTimer? _libraryStatusTimer;
    private bool _mcpUiHooked;

    /// <summary>
    /// Short-timeout client used only to ask each speaker "are you actually there?".
    /// Topology membership comes from a peer's ZoneGroupState, which keeps listing a
    /// speaker long after it stops answering — that is how a dead coordinator showed
    /// as a healthy green card while every command timed out.
    /// </summary>
    private static readonly HttpClient ReachabilityHttp = new() { Timeout = TimeSpan.FromSeconds(2) };

    /// <summary>Last reachability probe result, keyed by speaker IP. Empty = not probed yet.</summary>
    private readonly Dictionary<string, bool> _topologyReachable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The single reachability ping in flight, so open/switch/button never double-fire.</summary>
    private Task? _topologyPingTask;

    /// <summary>Clickable name cells in the Speakers list, keyed by IP (for selection highlight).</summary>
    private readonly Dictionary<string, Border> _speakerNameHosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>IP of the speaker whose detail panel is open, or null when none.</summary>
    private string? _selectedSpeakerIp;

    /// <summary>Working master mappings edited in Library paths UI (committed on Save).</summary>
    private readonly ObservableCollection<MasterLibraryMapping> _masterMappings = [];

    /// <summary>Working library folders list (path + Daily checkbox). No free-text path lists.</summary>
    private readonly ObservableCollection<LibraryFolderRow> _libraryFolders = [];

    // Working copies edited by the UI; copied back into _settings on Save.
    private readonly HotkeyConfig _levelVolumes;
    private readonly HotkeyConfig _freshStart;
    private readonly HotkeyConfig _shuffle;
    private readonly HotkeyConfig _playPause;
    private readonly HotkeyConfig _next;
    private readonly HotkeyConfig _previous;
    private readonly HotkeyConfig _volumeUp;
    private readonly HotkeyConfig _volumeDown;
    private readonly HotkeyConfig _mute;
    private readonly HotkeyConfig _quickTag;
    private readonly HotkeyConfig _quickPlay;
    private readonly HotkeyConfig _failureDiagnostic;
    private readonly HotkeyConfig _deleteTrack;
    private readonly HotkeyConfig[] _favHotkeys;

    private readonly Dictionary<TextBox, HotkeyConfig> _boxToConfig = [];
    private readonly Dictionary<string, (TextBox Box, HotkeyConfig Config)> _byTag = [];
    private ComboBox[] _favCombos = [];
    private bool _loadingStartupPreference;
    private bool _suppressRoomChange;
    private bool _refreshInProgress;
    private bool _loaded;
    private bool _controlPlayBusy;
    private IReadOnlyList<string> _sonosPlayableTitles = [];

    public event EventHandler? HideToTrayRequested;

    /// <summary>Raised after settings were saved from this window (Save or Hide).</summary>
    public event EventHandler? SettingsSaved;

    public MainWindow(
        SonosManager sonos,
        ConfigStore store,
        AppSettings settings,
        LibraryService? library,
        Func<IReadOnlyList<HotsonosAction>> applyBindings,
        Action<string> onRoomChanged,
        Func<HotsonosAction, Task> runAction,
        Func<string?>? mcpEndpoint = null,
        Func<string?>? remoteEndpoint = null,
        Action? onRemoteSettingsChanged = null,
        Action? showQuickTag = null,
        Func<string, Task<string>>? applyLayout = null)
    {
        _sonos = sonos;
        _store = store;
        _settings = settings.EnsureShape();
        _library = library;
        _applyBindings = applyBindings;
        _onRoomChanged = onRoomChanged;
        _runAction = runAction;
        _mcpEndpoint = mcpEndpoint ?? (() => null);
        _remoteEndpoint = remoteEndpoint ?? (() => null);
        _onRemoteSettingsChanged = onRemoteSettingsChanged;
        _showQuickTag = showQuickTag;
        _applyLayout = applyLayout;

        _levelVolumes = Clone(_settings.LevelVolumes);
        _freshStart = Clone(_settings.FreshStart);
        _shuffle = Clone(_settings.ShuffleLibrary);
        _playPause = Clone(_settings.PlayPause);
        _next = Clone(_settings.Next);
        _previous = Clone(_settings.Previous);
        _volumeUp = Clone(_settings.VolumeUp);
        _volumeDown = Clone(_settings.VolumeDown);
        _mute = Clone(_settings.Mute);
        _quickTag = Clone(_settings.QuickTag);
        _quickPlay = Clone(_settings.QuickPlay);
        _failureDiagnostic = Clone(_settings.FailureDiagnostic);
        _deleteTrack = Clone(_settings.DeleteTrack);
        _cycleLayouts = Clone(_settings.CycleLayouts);
        _favHotkeys = _settings.FavoriteSlots.Select(s => Clone(s.Hotkey)).ToArray();

        InitializeComponent();
        Title = AppVersion.DisplayName;
        ReportsHostControl.Bind(_sonos.Activity);
        RestoreWindowGeometry();
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
        StateChanged += OnWindowStateChanged;
        Closed += OnClosed;
        _sonos.NowPlayingChanged += OnControlNowPlayingChanged;
        _sonos.Heard.Changed += OnHeardOutsideLibraryChanged;
    }

    /// <summary>Select a main-window tab by name, including Reports.</summary>
    public void SelectTab(string tab)
    {
        if (string.Equals(tab, "library", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = LibraryTab;
        else if (string.Equals(tab, "control", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "settings", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = ControlTab;
        else if (string.Equals(tab, "play", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "folders", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "folder", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = LibraryPlayTab;
        else if (string.Equals(tab, "tags", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "tag", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = TagsTab;
        else if (string.Equals(tab, "topology", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "topo", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "speakers", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = TopologyTab;
        else if (string.Equals(tab, "reports", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "report", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "history", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = ReportsTab;
        else if (string.Equals(tab, "logs", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "log", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = LogsTab;
        else if (string.Equals(tab, "mcp", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "debug", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tab, "mcp debug", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = McpTab;
        else if (string.Equals(tab, "shuffle", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = MainTabs.Items.OfType<TabItem>()
                .FirstOrDefault(t => string.Equals(t.Header?.ToString(), "Shuffle", StringComparison.OrdinalIgnoreCase))
                ?? MainTabs.Items[3] as TabItem;
        else if (string.Equals(tab, "hotkeys", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = MainTabs.Items.OfType<TabItem>()
                .FirstOrDefault(t => string.Equals(t.Header?.ToString(), "Hotkeys", StringComparison.OrdinalIgnoreCase))
                ?? MainTabs.Items[2] as TabItem;
        else if (string.Equals(tab, "wake", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = MainTabs.Items.OfType<TabItem>()
                .FirstOrDefault(t => string.Equals(t.Header?.ToString(), "Wake", StringComparison.OrdinalIgnoreCase));
        else if (string.Equals(tab, "options", StringComparison.OrdinalIgnoreCase))
            MainTabs.SelectedItem = MainTabs.Items.OfType<TabItem>()
                .FirstOrDefault(t => string.Equals(t.Header?.ToString(), "Options", StringComparison.OrdinalIgnoreCase));
        else
            MainTabs.SelectedItem = ControlTab; // Control / Settings default
    }

    /// <summary>Applies the last saved position/size, if any; otherwise keeps the XAML defaults.</summary>
    private void RestoreWindowGeometry()
    {
        if (_settings.MainWindowWidth is double w && w > 300)
            Width = Math.Clamp(w, 400, SystemParameters.VirtualScreenWidth);
        if (_settings.MainWindowHeight is double h && h > 300)
            Height = Math.Clamp(h, 300, SystemParameters.VirtualScreenHeight);
        if (_settings.MainWindowLeft is { } left && _settings.MainWindowTop is { } top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var vx = SystemParameters.VirtualScreenLeft;
            var vy = SystemParameters.VirtualScreenTop;
            var vw = SystemParameters.VirtualScreenWidth;
            var vh = SystemParameters.VirtualScreenHeight;
            // Multi-monitor saved coords can land off-screen after layout changes.
            Left = Math.Clamp(left, vx, vx + vw - Math.Max(Width, 400));
            Top = Math.Clamp(top, vy, vy + vh - Math.Max(Height, 300));
        }
    }

    /// <summary>Captures the current position/size (while not minimized/maximized) for next launch.</summary>
    private void CaptureWindowGeometry()
    {
        if (WindowState != WindowState.Normal)
            return;

        _settings.MainWindowLeft = Left;
        _settings.MainWindowTop = Top;
        _settings.MainWindowWidth = Width;
        _settings.MainWindowHeight = Height;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Window is usually cancelled into a Hide-to-tray; still persist edits.
        CaptureWindowGeometry();
        if (HotkeyDuplicateError() is { } duplicateError)
        {
            // Never persist duplicate hotkeys (e.g. carried in from an older settings file).
            AppLog.Warn($"Skipped settings save on close: {duplicateError}");
            base.OnClosing(e);
            return;
        }

        try
        {
            CommitWorkingValuesToSettings();
            _store.Save(_settings);
            _ = _applyBindings();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings window close save failed", ex);
        }
        base.OnClosing(e);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _favCombos = [Fav1NameCombo, Fav2NameCombo, Fav3NameCombo, Fav4NameCombo, Fav5NameCombo, Fav6NameCombo];

        _boxToConfig[LevelVolumesHotkeyBox] = _levelVolumes;
        _boxToConfig[FreshStartHotkeyBox] = _freshStart;
        _boxToConfig[ShuffleHotkeyBox] = _shuffle;
        _boxToConfig[PlayPauseHotkeyBox] = _playPause;
        _boxToConfig[NextHotkeyBox] = _next;
        _boxToConfig[PreviousHotkeyBox] = _previous;
        _boxToConfig[DeleteTrackHotkeyBox] = _deleteTrack;
        _boxToConfig[VolumeUpHotkeyBox] = _volumeUp;
        _boxToConfig[VolumeDownHotkeyBox] = _volumeDown;
        _boxToConfig[MuteHotkeyBox] = _mute;
        _boxToConfig[QuickTagHotkeyBox] = _quickTag;
        _boxToConfig[QuickPlayHotkeyBox] = _quickPlay;
        _boxToConfig[FailureDiagnosticHotkeyBox] = _failureDiagnostic;
        _boxToConfig[CycleLayoutsHotkeyBox] = _cycleLayouts;
        _boxToConfig[Fav1HotkeyBox] = _favHotkeys[0];
        _boxToConfig[Fav2HotkeyBox] = _favHotkeys[1];
        _boxToConfig[Fav3HotkeyBox] = _favHotkeys[2];
        _boxToConfig[Fav4HotkeyBox] = _favHotkeys[3];
        _boxToConfig[Fav5HotkeyBox] = _favHotkeys[4];
        _boxToConfig[Fav6HotkeyBox] = _favHotkeys[5];

        _byTag["LevelVolumes"] = (LevelVolumesHotkeyBox, _levelVolumes);
        _byTag["FreshStart"] = (FreshStartHotkeyBox, _freshStart);
        _byTag["Shuffle"] = (ShuffleHotkeyBox, _shuffle);
        _byTag["PlayPause"] = (PlayPauseHotkeyBox, _playPause);
        _byTag["Next"] = (NextHotkeyBox, _next);
        _byTag["Previous"] = (PreviousHotkeyBox, _previous);
        _byTag["DeleteTrack"] = (DeleteTrackHotkeyBox, _deleteTrack);
        _byTag["VolumeUp"] = (VolumeUpHotkeyBox, _volumeUp);
        _byTag["VolumeDown"] = (VolumeDownHotkeyBox, _volumeDown);
        _byTag["Mute"] = (MuteHotkeyBox, _mute);
        _byTag["QuickTag"] = (QuickTagHotkeyBox, _quickTag);
        _byTag["QuickPlay"] = (QuickPlayHotkeyBox, _quickPlay);
        _byTag["FailureDiagnostic"] = (FailureDiagnosticHotkeyBox, _failureDiagnostic);
        _byTag["CycleLayouts"] = (CycleLayoutsHotkeyBox, _cycleLayouts);
        _byTag["Fav1"] = (Fav1HotkeyBox, _favHotkeys[0]);
        _byTag["Fav2"] = (Fav2HotkeyBox, _favHotkeys[1]);
        _byTag["Fav3"] = (Fav3HotkeyBox, _favHotkeys[2]);
        _byTag["Fav4"] = (Fav4HotkeyBox, _favHotkeys[3]);
        _byTag["Fav5"] = (Fav5HotkeyBox, _favHotkeys[4]);
        _byTag["Fav6"] = (Fav6HotkeyBox, _favHotkeys[5]);

        foreach (var (box, cfg) in _boxToConfig)
            box.Text = cfg.ToString();

        FlyoutOnTrackChangeCheckBox.IsChecked = _settings.ShowFlyoutOnTrackChange;
        FlyoutOnActionCheckBox.IsChecked = _settings.ShowFlyoutOnAction;
        VolumeStepBox.Text = _settings.VolumeStep.ToString();
        LevelPercentBox.Text = _settings.LevelVolumePercent.ToString();
        NightlyResetCheckBox.IsChecked = _settings.NightlyResetEnabled;
        NightlyResetTimeBox.Text = MinutesToHhmm(_settings.NightlyResetMinutes);
        NightlyResetReshuffleCheckBox.IsChecked = _settings.NightlyResetReshuffle;
        GenaEnabledCheckBox.IsChecked = _settings.GenaEnabled;
        SpeakerOfflineNotificationsCheckBox.IsChecked = _settings.ShowSpeakerOfflineNotifications;
        McpEnabledCheckBox.IsChecked = _settings.McpEnabled;
        McpPortBox.Text = _settings.McpPort.ToString();
        RemoteEnabledCheckBox.IsChecked = _settings.RemoteEnabled;
        RemotePortBox.Text = _settings.RemotePort.ToString();
        RemotePinBox.Text = _settings.RemotePin ?? "";
        RefreshRemoteEndpointText();
        ShuffleQueueTracksBox.Text = _settings.ShuffleQueueTracks.ToString();
        ShuffleTopUpTracksBox.Text = _settings.ShuffleTopUpTracks.ToString();
        ShuffleHistoryDaysBox.Text = _settings.ShuffleHistoryDays.ToString();
        ShuffleTopUpRemainingBox.Text = _settings.ShuffleTopUpWhenRemaining.ToString();
        ShuffleExcludePlayedCheckBox.IsChecked = _settings.ShuffleExcludePlayed;
        ShuffleAutoTopUpCheckBox.IsChecked = _settings.ShuffleAutoTopUp;
        ContinueShuffleAfterSpecialPlayCheckBox.IsChecked = _settings.ContinueLibraryShuffleAfterSpecialPlay;
        ShuffleArtistSpreadCheckBox.IsChecked = _settings.ShuffleArtistSpread;
        ShowGenresInPlaySourcesCheckBox.IsChecked = _settings.ShowGenresInPlaySources;
        RefreshPlayHistoryStatus();
        LoadMasterMappingsUi(_settings.MasterLibraryMappings);
        if (MasterMappingsList is not null)
            MasterMappingsList.ItemsSource = _masterMappings;
        if (LibraryFoldersList is not null)
            LibraryFoldersList.ItemsSource = _libraryFolders;
        RebuildLibraryFoldersUi(preserveDailyChecks: false);
        RefreshMasterMapSonosCombo();
        LoadWakeUiFromSettings();
        LoadStartupPreference();
        RefreshLibraryStatusUi();
        RebuildLibraryPresetButtons();
        RefreshTagsCatalogGrid();
        StartLibraryStatusTimer();
        HookMcpActivityUi();
        HookTopologyUi();
        HookVolumesUi();
        BuildTopologyIconLegend();
        ApplyControlTransportIcons();
        RefreshMcpEndpointUi();
        RefreshMcpActivityList(scrollToEnd: true);
        RefreshTopologyUi(scrollToEnd: true);

        PopulateRooms();
        _ = LoadFavoritesAsync();
        _ = LoadSpeakerVolumesAsync();
        RefreshControlShuffleSourceCombo();
        RefreshLibrarySearchScopeCombo();
        RefreshControlDailySpeakersUi();
        RefreshLayoutsUi();
        RefreshControlPlayList();
        // Seed from live cache (poll/GENA already running). Null only if truly unknown.
        ApplyControlNowPlaying(_sonos.LastNowPlaying);
        RefreshHeardOutsideLibrary();
        _ = RefreshControlNowPlayingAsync();
        _loaded = true;

        // Only re-discover if groups are still empty. Startup already ran RefreshAsync once;
        // a second concurrent discovery used to race GENA subscribe and hard-crash the process.
        if (_sonos.Groups.Count == 0)
            RefreshDevicesInBackground();
        else
            AppLog.Info($"Settings open: reusing {_sonos.Groups.Count} group(s) from startup discovery");
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _sonos.NowPlayingChanged -= OnControlNowPlayingChanged;
        _sonos.Heard.Changed -= OnHeardOutsideLibraryChanged;
        if (_mcpUiHooked)
        {
            McpActivityLog.Changed -= OnMcpActivityChanged;
            McpActivityLog.LibrarySearchPublished -= OnLibrarySearchFromMcp;
            _mcpUiHooked = false;
        }
        if (_topologyUiHooked)
        {
            _sonos.TopologyEvents.Changed -= OnTopologyEventsChanged;
            _sonos.TopologyChanged -= OnTopologyUiTopologyChanged;
            _topologyUiThrottle?.Stop();
            _topologyUiThrottle = null;
            _topologyUiHooked = false;
        }
        if (_volumesUiHooked)
        {
            _sonos.VolumesChanged -= OnSonosVolumesChanged;
            _volumesUiHooked = false;
        }
        _libraryStatusTimer?.Stop();
    }

    private static readonly HttpClient ControlArtHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private HotSonos.Core.Models.NowPlaying? _controlNowPlaying;
    private int _controlArtGeneration;

    private void OnControlNowPlayingChanged(HotSonos.Core.Models.NowPlaying np) =>
        Dispatcher.InvokeAsync(() => ApplyControlNowPlaying(np));

    /// <summary>
    /// Control UI only updates on <see cref="SonosManager.NowPlayingChanged"/>. That event
    /// is coalesced by signature — opening Settings mid-track never re-fires. Seed from cache
    /// and one-shot SOAP so the panel is never stuck on "Nothing playing" while music plays.
    /// </summary>
    private async Task RefreshControlNowPlayingAsync()
    {
        try
        {
            // Immediate: whatever poll/GENA last saw
            await Dispatcher.InvokeAsync(() =>
            {
                if (_sonos.LastNowPlaying is { } cached && !cached.IsEmpty)
                    ApplyControlNowPlaying(cached);
            });

            var live = await _sonos.FetchNowPlayingAsync().ConfigureAwait(true);
            if (live is not null)
                ApplyControlNowPlaying(live);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Control now-playing refresh failed", ex);
        }
    }

    private void ApplyControlNowPlaying(HotSonos.Core.Models.NowPlaying? np)
    {
        _controlNowPlaying = np;
        if (ControlNowPlayingTitle is null)
            return;

        if (np is null || np.IsEmpty)
        {
            ControlNowPlayingTitle.Text = "Nothing playing";
            ControlNowPlayingArtist.Text = "";
            ControlNowPlayingState.Text = "";
            if (ControlNowPlayingSource is not null)
            {
                ControlNowPlayingSource.Text = "";
                ControlNowPlayingSource.ToolTip = null;
            }
            if (ControlTransportPlayPauseButton is not null)
                ControlTransportPlayPauseButton.Content = "▶";
            SetControlNowPlayingArt(null);
            return;
        }

        ControlNowPlayingTitle.Text = string.IsNullOrWhiteSpace(np.Title) ? "(unknown title)" : np.Title!;
        ControlNowPlayingArtist.Text = string.IsNullOrWhiteSpace(np.Artist)
            ? (np.Album ?? "")
            : (string.IsNullOrWhiteSpace(np.Album) ? np.Artist! : $"{np.Artist} — {np.Album}");
        ControlNowPlayingState.Text = np.State.ToString();
        if (ControlNowPlayingSource is not null)
        {
            var src = np.SourceLabel;
            ControlNowPlayingSource.Text = string.IsNullOrEmpty(src) ? "" : $"Source: {src}";
            ControlNowPlayingSource.ToolTip = string.IsNullOrWhiteSpace(np.TrackUri)
                ? src
                : np.TrackUri;
        }
        if (ControlTransportPlayPauseButton is not null)
        {
            ControlTransportPlayPauseButton.Content =
                np.State is HotSonos.Core.Models.SonosTransportState.Playing
                    or HotSonos.Core.Models.SonosTransportState.Transitioning
                    ? "⏸"
                    : "▶";
        }

        SetControlNowPlayingArt(np.AlbumArtUri);
    }

    private void OnHeardOutsideLibraryChanged() =>
        Dispatcher.InvokeAsync(RefreshHeardOutsideLibrary);

    private void RefreshHeardOutsideLibrary()
    {
        if (HeardOutsideLibraryList is null || HeardOutsideLibraryEmpty is null)
            return;

        var rows = _sonos.Heard.GetRecent(200).Select(ToHeardRow).ToList();
        HeardOutsideLibraryList.ItemsSource = rows;
        var empty = rows.Count == 0;
        HeardOutsideLibraryEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        HeardOutsideLibraryList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private static HeardRow ToHeardRow(HeardTrack track)
    {
        var title = string.IsNullOrWhiteSpace(track.Title) ? "(unknown title)" : track.Title.Trim();
        var titleLine = string.IsNullOrWhiteSpace(track.Artist) ? title : $"{title} — {track.Artist.Trim()}";
        var last = track.LastUtc.ToLocalTime();
        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(track.Source))
            bits.Add(track.Source.Trim());
        if (!string.IsNullOrWhiteSpace(track.Album))
            bits.Add(track.Album.Trim());
        bits.Add(last.ToString("yyyy-MM-dd HH:mm"));
        if (track.Plays > 1)
            bits.Add($"{track.Plays} plays");

        var tip = new List<string> { titleLine };
        var first = track.FirstUtc.ToLocalTime();
        if (first.ToString("yyyy-MM-dd HH:mm") != last.ToString("yyyy-MM-dd HH:mm"))
            tip.Add($"First heard {first:yyyy-MM-dd HH:mm}");
        tip.Add($"Last heard {last:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(track.Uri))
            tip.Add(track.Uri.Trim());

        return new HeardRow
        {
            Key = track.Key,
            TitleLine = titleLine,
            Detail = string.Join(" · ", bits),
            CopyText = titleLine,
            ToolTipText = string.Join(Environment.NewLine, tip),
        };
    }

    private void HeardCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string text || string.IsNullOrWhiteSpace(text))
            return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            if (HeardOutsideLibraryStatus is not null)
                HeardOutsideLibraryStatus.Text = "Copied";
        }
        catch (Exception ex)
        {
            AppLog.Warn("Copy heard track failed", ex);
            if (HeardOutsideLibraryStatus is not null)
                HeardOutsideLibraryStatus.Text = "Copy failed";
        }
    }

    private void HeardRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string key)
            return;
        _sonos.Heard.Remove(key);
        if (HeardOutsideLibraryStatus is not null)
            HeardOutsideLibraryStatus.Text = "";
    }

    private sealed class HeardRow
    {
        public required string Key { get; init; }
        public required string TitleLine { get; init; }
        public required string Detail { get; init; }
        public required string CopyText { get; init; }
        public required string ToolTipText { get; init; }
    }

    /// <summary>
    /// Load album art the same way as the flyout: fetch bytes ourselves so URI failures
    /// never crash the UI thread.
    /// </summary>
    private async void SetControlNowPlayingArt(string? uri)
    {
        var generation = ++_controlArtGeneration;
        if (ControlNowPlayingArt is null)
            return;

        if (string.IsNullOrWhiteSpace(uri))
        {
            ControlNowPlayingArt.Source = null;
            return;
        }

        try
        {
            var bytes = await ControlArtHttp.GetByteArrayAsync(uri).ConfigureAwait(true);
            if (generation != _controlArtGeneration)
                return;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 144; // 72dp @ 2x
            bmp.EndInit();
            bmp.Freeze();
            ControlNowPlayingArt.Source = bmp;
        }
        catch (Exception ex)
        {
            if (generation == _controlArtGeneration)
            {
                ControlNowPlayingArt.Source = null;
                AppLog.Warn($"Control album art load failed ({uri})", ex);
            }
        }
    }

    private void ControlTransportPlayPause_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.PlayPause);

    private void ControlTransportNext_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.Next);

    private void ControlTransportPrevious_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.Previous);

    private void ControlQuickTag_Click(object sender, RoutedEventArgs e)
    {
        if (_showQuickTag is null)
        {
            SetStatus("Quick tag is not available.", warn: true);
            return;
        }

        _showQuickTag();
    }

    private void ControlTransportVolUp_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.VolumeUp);

    private void ControlTransportVolDown_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.VolumeDown);

    private void ControlTransportMute_Click(object sender, RoutedEventArgs e) =>
        _ = _runAction(HotsonosAction.Mute);

    private void ControlDeleteNowPlaying_Click(object sender, RoutedEventArgs e) =>
        _ = DeletePlayingTrackAsync(fromHotkey: false);

    /// <summary>
    /// Delete the currently playing library track. Same flow for the Control trash button
    /// and the Delete playing track global hotkey (which can fire while the window is hidden).
    /// </summary>
    public async Task DeletePlayingTrackAsync(bool fromHotkey)
    {
        if (fromHotkey || _controlNowPlaying is null || string.IsNullOrWhiteSpace(_controlNowPlaying.TrackUri))
        {
            try
            {
                var live = await _sonos.FetchNowPlayingAsync().ConfigureAwait(true);
                if (live is not null && !live.IsEmpty)
                    ApplyControlNowPlaying(live);
                else if (_sonos.LastNowPlaying is { IsEmpty: false } cached)
                    ApplyControlNowPlaying(cached);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Delete track: live now-playing fetch failed", ex);
                if (_sonos.LastNowPlaying is { IsEmpty: false } cached)
                    ApplyControlNowPlaying(cached);
            }
        }

        var owner = PrepareDeleteDialogOwner(fromHotkey);
        try
        {
        if (_library is null)
        {
            SetStatus("Library service not available.", warn: true);
            return;
        }

        var np = _controlNowPlaying;
        if (np is null || string.IsNullOrWhiteSpace(np.TrackUri))
        {
            MessageBox.Show(owner, "Nothing is playing (or no track URI yet).",
                "Delete track", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var track = _library.ResolvePlayingLibraryTrack(np.TrackUri);
        var path = track?.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(owner,
                "Could not match the playing track to a library file path.\n\n" +
                "Rescan the library, or delete from the Library tab after search.",
                "Delete track",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var title = string.IsNullOrWhiteSpace(np.Title)
            ? (track?.Title ?? System.IO.Path.GetFileName(path))
            : np.Title;
        var artist = np.Artist ?? track?.Artist ?? "";

        var body =
            "PERMANENTLY DELETE the currently playing track from disk?\n\n" +
            $"• {title}" + (string.IsNullOrWhiteSpace(artist) ? "" : $" — {artist}") + "\n" +
            $"{path}\n\n" +
            "This cannot be undone.\n\n" +
            "• Sonos library file will be deleted\n" +
            "• Linked or matched master/hi-res twin will also be deleted when a master mapping applies\n\n" +
            "Continue?";

        var confirm = MessageBox.Show(
            owner, body, "Confirm permanent delete",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        var confirm2 = MessageBox.Show(
            owner,
            "Last chance: delete this track from disk (Sonos + master when linked)?\n\nPress No to cancel.",
            "Final confirmation",
            MessageBoxButton.YesNo, MessageBoxImage.Stop, MessageBoxResult.No);
        if (confirm2 != MessageBoxResult.Yes)
            return;

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                // Skip past this track so Sonos isn't holding the file open as hard.
                try { await _sonos.ExecuteAsync(HotsonosAction.Next, _settings).ConfigureAwait(true); }
                catch (Exception ex) { AppLog.Warn("Next before delete failed (continuing)", ex); }

                var result = _library.DeleteTrack(path, deleteMaster: true);
                SetStatus(result.Message, warn: !result.Ok);
                if (result.Ok || result.SonosDeleted)
                {
                    // Drop from library grid if visible
                    if (_libraryRows is not null)
                    {
                        for (var i = _libraryRows.Count - 1; i >= 0; i--)
                        {
                            if (string.Equals(_libraryRows[i].Path, path, StringComparison.OrdinalIgnoreCase))
                                _libraryRows.RemoveAt(i);
                        }
                    }
                    RefreshLibraryStatusUi();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Control delete now-playing failed", ex);
                SetStatus(ex.Message, warn: true);
            }
        }), DispatcherPriority.Background);
            }
        finally
        {
            ReleaseDeleteDialogOwner(owner);
        }
    }

    private Window? _deleteDialogOwner;

    /// <summary>
    /// Owner for the delete confirmation dialogs. When the hotkey fires while the main window
    /// is hidden or minimized, a small topmost owner keeps the dialogs visible and in front.
    /// </summary>
    private Window PrepareDeleteDialogOwner(bool fromHotkey)
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            if (fromHotkey)
                Activate();
            return this;
        }

        var owner = new Window
        {
            Width = 1,
            Height = 1,
            Left = SystemParameters.WorkArea.Left + SystemParameters.WorkArea.Width / 2,
            Top = SystemParameters.WorkArea.Top + SystemParameters.WorkArea.Height / 2,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = true,
            Topmost = true,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            Opacity = 0,
        };
        owner.Show();
        owner.Activate();
        _deleteDialogOwner = owner;
        return owner;
    }

    private void ReleaseDeleteDialogOwner(Window owner)
    {
        if (!ReferenceEquals(owner, _deleteDialogOwner))
            return;
        _deleteDialogOwner = null;
        try { owner.Close(); } catch { /* ignore */ }
    }

    private void HookMcpActivityUi()
    {
        if (_mcpUiHooked) return;
        McpActivityLog.BindDispatcher(Dispatcher);
        McpActivityLog.Changed += OnMcpActivityChanged;
        McpActivityLog.LibrarySearchPublished += OnLibrarySearchFromMcp;
        _mcpUiHooked = true;
    }

    private bool _topologyUiHooked;
    private DispatcherTimer? _topologyUiThrottle;
    private bool _topologyUiDirty;
    private bool _topologyUiScrollToEnd;
    private bool _volumesUiHooked;
    private int _volumesReloadInFlight;
    private int _volumesReloadDirty;
    /// <summary>A volume event arrived while the window was hidden or minimized; reload once it shows.</summary>
    private bool _volumesStaleWhileHidden;

    private void HookVolumesUi()
    {
        if (_volumesUiHooked) return;
        _sonos.VolumesChanged += OnSonosVolumesChanged;
        _volumesUiHooked = true;
    }

    private void OnSonosVolumesChanged()
    {
        // GENA + our writes raise this off the UI thread; coalesce concurrent reloads.
        Volatile.Write(ref _volumesReloadDirty, 1);
        if (Interlocked.Exchange(ref _volumesReloadInFlight, 1) == 1)
            return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                while (Interlocked.Exchange(ref _volumesReloadDirty, 0) == 1)
                {
                    if (!_loaded) break;
                    // Hidden to the tray or minimized: nobody sees the rows. Skip the per-speaker
                    // GetVolume/GetMute reads and reload once when the window is shown again.
                    if (!IsVisible || WindowState == WindowState.Minimized)
                    {
                        _volumesStaleWhileHidden = true;
                        break;
                    }
                    await LoadSpeakerVolumesAsync().ConfigureAwait(true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Live speaker volume refresh failed", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _volumesReloadInFlight, 0);
                // A notify landed after we cleared the gate — schedule another pass.
                if (Volatile.Read(ref _volumesReloadDirty) == 1)
                    OnSonosVolumesChanged();
            }
        });
    }

    private void HookTopologyUi()
    {
        if (_topologyUiHooked) return;
        _sonos.TopologyEvents.Changed += OnTopologyEventsChanged;
        _sonos.TopologyChanged += OnTopologyUiTopologyChanged;
        // Coalesce GENA floods: rebuild map at most ~1×/sec, only while Topology tab open AND monitor ON.
        _topologyUiThrottle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _topologyUiThrottle.Tick += (_, _) =>
        {
            if (!_topologyUiDirty) return;
            _topologyUiDirty = false;
            if (MainTabs.SelectedItem != TopologyTab) return;
            if (!_settings.TopologyMonitorEnabled) return;
            RefreshTopologyUi(scrollToEnd: _topologyUiScrollToEnd);
            _topologyUiScrollToEnd = false;
        };
        _topologyUiThrottle.Start();

        _suppressTopologyMonitorToggle = true;
        TopologyMonitorEnabledCheck.IsChecked = _settings.TopologyMonitorEnabled;
        _suppressTopologyMonitorToggle = false;
        _suppressKeepHouseGroupedToggle = true;
        KeepHouseGroupedCheck.IsChecked = _settings.KeepHouseGrouped;
        _suppressKeepHouseGroupedToggle = false;
        RefreshTopologySummaryOnly();

        _topologyUiHooked = true;
    }

    private bool _suppressTopologyMonitorToggle;
    private bool _suppressKeepHouseGroupedToggle;

    private void KeepHouseGroupedCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressKeepHouseGroupedToggle || !_loaded) return;
        var on = KeepHouseGroupedCheck.IsChecked == true;
        _settings.KeepHouseGrouped = on;
        try
        {
            _store.Save(_settings.EnsureShape());
            AppLog.Info($"Keep house grouped {(on ? "ON" : "OFF")}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not save KeepHouseGrouped", ex);
        }

        SetStatus(on
            ? "Keep house grouped ON — a split regroups after 8 seconds."
            : "Keep house grouped OFF.", warn: false);
    }

    private void TopologyMonitorEnabledCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTopologyMonitorToggle || !_loaded) return;
        var on = TopologyMonitorEnabledCheck.IsChecked == true;
        _settings.TopologyMonitorEnabled = on;
        try
        {
            _store.Save(_settings.EnsureShape());
            AppLog.Info($"Topology monitor {(on ? "ON" : "OFF")}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not save TopologyMonitorEnabled", ex);
        }

        if (on)
        {
            SetStatus("Topology monitor ON — logging events (heavier).", warn: false);
            _ = TopologyRefreshLightAsync();
        }
        else
        {
            // Stop continuous event trail; keep last map if we have one (Refresh still works).
            TopologyEventList.ItemsSource = null;
            RefreshTopologyUi(scrollToEnd: false);
            SetStatus("Topology monitor OFF — Refresh now still updates the map.", warn: false);
        }
    }

    private async Task TopologyRefreshLightAsync()
    {
        try
        {
            await _sonos.RefreshAsync(_settings.ActiveRoom);
            RefreshTopologyUi(scrollToEnd: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Topology monitor enable refresh failed", ex);
        }
    }

    private void OnTopologyEventsChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.TopologyMonitorEnabled) return;
            _topologyUiDirty = true;
            if (TopologyAutoScrollCheck.IsChecked == true)
                _topologyUiScrollToEnd = true;
        });

    private void OnTopologyUiTopologyChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            RefreshLiveGrouping();
            if (!_settings.TopologyMonitorEnabled) return;
            if (MainTabs.SelectedItem != TopologyTab) return;
            _topologyUiDirty = true;
        });

    private void RefreshTopologyUi(bool scrollToEnd)
    {
        RefreshTopologySummaryOnly();
        // Map always rebuilds when we have a snapshot (Monitor OFF still allows Refresh now).
        RebuildTopologyMap();

        if (!_settings.TopologyMonitorEnabled)
        {
            TopologyEventList.ItemsSource = null;
            return;
        }

        var snap = _sonos.TopologyEvents.GetRecent(200);
        var selected = TopologyEventList.SelectedItem as TopologyEventLog.TopologyEvent;
        TopologyEventList.ItemsSource = snap;
        if (selected is not null)
        {
            var match = snap.FirstOrDefault(e =>
                e.Utc == selected.Utc && string.Equals(e.Display, selected.Display, StringComparison.Ordinal));
            if (match is not null)
                TopologyEventList.SelectedItem = match;
        }

        if (scrollToEnd && snap.Count > 0)
        {
            TopologyEventList.SelectedItem = snap[^1];
            TopologyEventList.ScrollIntoView(snap[^1]);
        }
    }

    private void RefreshTopologySummaryOnly()
    {
        var mon = _settings.TopologyMonitorEnabled ? "Monitor ON" : "Monitor OFF";
        var t = _sonos.LastTopology;
        if (t is null)
        {
            TopologySummaryText.Text =
                $"{mon} · {_sonos.Groups.Count} group(s) · click Refresh now for full room/Sub map" +
                ( _settings.TopologyMonitorEnabled ? " + event trail." : " (event trail only when Monitor ON).");
            return;
        }

        var groups = _sonos.Groups.Select(g => g.DisplayName).ToList();
        var subs = t.Subs.Select(s => s.DisplayLabel).ToList();
        var subLine = subs.Count == 0 ? "Sub: (none in topology)" : "Sub: " + string.Join(", ", subs);
        var van = t.VanishedRooms.Count == 0
            ? "none reported vanished by Sonos"
            : "Sonos reports vanished: " + string.Join(", ", t.VanishedRooms);
        TopologySummaryText.Text =
            $"{mon} · {t.VisibleCount} room(s), {t.InvisibleCount} bonded · {t.GroupCount} group(s): {string.Join(" · ", groups)}  |  {subLine}  |  {van}  |  {ReachabilitySummary(t)}";

        // Red the whole line when we cannot reach a coordinator — that is the case
        // where every transport command fails while the map still looks healthy.
        TopologySummaryText.Foreground = UnreachableCoordinators(t).Count > 0
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x25, 0x36));
    }

    /// <summary>Coordinators that did not answer the last reachability probe.</summary>
    private List<string> UnreachableCoordinators(HotSonos.Core.Models.SonosTopologySnapshot t) =>
        t.Members
            .Where(m => m.IsCoordinator && !m.Invisible && IsReachable(m.IpAddress) == false)
            .Select(m => m.RoomName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Probe result for an IP: true/false, or null when not probed yet.</summary>
    private bool? IsReachable(string ip) =>
        _topologyReachable.TryGetValue(ip, out var ok) ? ok : null;

    /// <summary>Human summary of who actually answered, with coordinators called out.</summary>
    private string ReachabilitySummary(HotSonos.Core.Models.SonosTopologySnapshot t)
    {
        if (_topologyReachable.Count == 0)
            return "reachability: not checked yet";

        var probed = t.Members.Where(m => IsReachable(m.IpAddress) is not null).ToList();
        if (probed.Count == 0)
            return "reachability: not checked yet";

        var dead = probed.Where(m => IsReachable(m.IpAddress) == false).ToList();
        if (dead.Count == 0)
            return $"✅ all {probed.Count} responded";

        var deadCoords = UnreachableCoordinators(t);
        var names = string.Join(", ", dead
            .Select(m => m.IsCoordinator && !m.Invisible ? $"{m.RoomName} (COORDINATOR)" : m.RoomName)
            .Distinct(StringComparer.OrdinalIgnoreCase));

        var head = deadCoords.Count > 0
            ? $"⛔ UNREACHABLE — {names}. The coordinator is not responding, so play/pause/next will fail for the whole group."
            : $"⚠ UNREACHABLE — {names}";
        return $"{head}  ({probed.Count - dead.Count}/{probed.Count} responded)";
    }

    /// <summary>
    /// One reachability ping for the Topology tab: pulls topology first only if
    /// none is known yet, pings every speaker once, and redraws the summary.
    /// Concurrent callers share the ping already running. No polling loop.
    /// </summary>
    private Task PingTopologyOnceAsync()
    {
        if (_topologyPingTask is { IsCompleted: false })
            return _topologyPingTask;
        _topologyPingTask = PingTopologyOnceCoreAsync();
        return _topologyPingTask;
    }

    private async Task PingTopologyOnceCoreAsync()
    {
        try
        {
            if (_sonos.LastTopology is null || _sonos.LastTopology.Members.Count == 0)
                await _sonos.ObserveTopologyAsync("ui").ConfigureAwait(true);

            await ProbeTopologyReachabilityAsync().ConfigureAwait(true);
            if (MainTabs.SelectedItem == TopologyTab)
                RefreshTopologyUi(scrollToEnd: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Topology reachability ping failed", ex);
        }
    }

    /// <summary>Ping once when the Topology screen comes into view.</summary>
    private void PingTopologyIfShowing()
    {
        if (_loaded && IsVisible && MainTabs.SelectedItem == TopologyTab)
            _ = PingTopologyOnceAsync();
    }

    private async void TopologyPing_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(sender, "⏳ Pinging…", async () =>
        {
            await PingTopologyOnceAsync();
            var t = _sonos.LastTopology;
            if (t is null || _topologyReachable.Count == 0)
            {
                SetStatus("No speakers to ping yet.", warn: false);
                return;
            }
            var dead = UnreachableCoordinators(t);
            SetStatus(
                dead.Count > 0
                    ? $"⛔ Coordinator not responding: {string.Join(", ", dead)} — play/pause/next will fail until it is power-cycled."
                    : $"Ping: {ReachabilitySummary(t)}",
                warn: dead.Count > 0);
        }, TopologyTab);
    }

    /// <summary>
    /// Asks every known speaker IP for its device description. Membership in the
    /// Sonos topology is not proof of life; this is.
    /// </summary>
    private async Task ProbeTopologyReachabilityAsync()
    {
        var t = _sonos.LastTopology;
        if (t is null || t.Members.Count == 0)
            return;

        var ips = t.Members
            .Select(m => m.IpAddress)
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = await Task.WhenAll(ips.Select(async ip =>
        {
            try
            {
                using var resp = await ReachabilityHttp.GetAsync(
                    $"http://{ip}:1400/xml/device_description.xml",
                    HttpCompletionOption.ResponseHeadersRead);
                return (ip, ok: resp.IsSuccessStatusCode);
            }
            catch
            {
                return (ip, ok: false);
            }
        }));

        _topologyReachable.Clear();
        foreach (var (ip, ok) in results)
            _topologyReachable[ip] = ok;

        var dead = results.Where(r => !r.ok).Select(r => r.ip).ToList();
        AppLog.Info(dead.Count == 0
            ? $"Reachability probe: all {results.Length} speaker(s) responded"
            : $"Reachability probe: {results.Length - dead.Count}/{results.Length} responded; no answer from {string.Join(", ", dead)}");
    }

    /// <summary>
    /// Builds a card-per-group map: rooms, Sub/bonded (blue), Port/Theater (purple),
    /// solo groups amber, vanished strip red.
    /// </summary>
    private void RebuildTopologyMap()
    {
        TopologyMapPanel.Children.Clear();
        var t = _sonos.LastTopology;
        if (t is null || t.Members.Count == 0)
        {
            TopologyMapPanel.Children.Add(new TextBlock
            {
                Text = "No topology yet — click Refresh now.",
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(8),
                FontSize = 13,
            });
            return;
        }

        var activeCoord = _sonos.ActiveRoom;
        var groups = t.Members
            .GroupBy(m => m.GroupId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count(x => !x.Invisible))
            .ThenBy(g => g.FirstOrDefault(x => x.IsCoordinator && !x.Invisible)?.RoomName
                         ?? g.First().RoomName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var g in groups)
        {
            var members = g.OrderBy(m => m.Invisible)
                .ThenByDescending(m => m.IsCoordinator)
                .ThenBy(m => m.RoomName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var coordName = members.FirstOrDefault(m => m.IsCoordinator && !m.Invisible)?.RoomName
                            ?? members.FirstOrDefault(m => !m.Invisible)?.RoomName
                            ?? members[0].RoomName;
            var visibleCount = members.Count(m => !m.Invisible);
            var isActive = !string.IsNullOrEmpty(activeCoord)
                           && members.Any(m =>
                               !m.Invisible
                               && string.Equals(m.RoomName, activeCoord, StringComparison.OrdinalIgnoreCase)
                               && m.IsCoordinator);
            // Prefer active coordinator match; else largest group is "main" if only one group.
            if (!isActive && groups.Count == 1)
                isActive = true;
            else if (!isActive && !string.IsNullOrEmpty(activeCoord))
            {
                isActive = members.Any(m =>
                    string.Equals(m.RoomName, activeCoord, StringComparison.OrdinalIgnoreCase));
            }

            var solo = visibleCount <= 1;
            TopologyMapPanel.Children.Add(BuildTopologyGroupCard(coordName, visibleCount, members, isActive, solo));
        }

        if (t.VanishedRooms.Count > 0)
            TopologyMapPanel.Children.Add(BuildTopologyOfflineCard(t.VanishedRooms));
    }

    private UIElement BuildTopologyGroupCard(
        string coordName,
        int visibleCount,
        IReadOnlyList<HotSonos.Core.Models.SonosTopologyMember> members,
        bool isActive,
        bool solo)
    {
        System.Windows.Media.Color border;
        System.Windows.Media.Color headerBg;
        System.Windows.Media.Color headerFg;
        if (isActive)
        {
            border = System.Windows.Media.Color.FromRgb(0x2E, 0xCC, 0x71);
            headerBg = System.Windows.Media.Color.FromRgb(0xE8, 0xF8, 0xEF);
            headerFg = System.Windows.Media.Color.FromRgb(0x1C, 0x8E, 0x54);
        }
        else if (solo)
        {
            border = System.Windows.Media.Color.FromRgb(0xE6, 0xA2, 0x3C);
            headerBg = System.Windows.Media.Color.FromRgb(0xFF, 0xF4, 0xE5);
            headerFg = System.Windows.Media.Color.FromRgb(0xB8, 0x82, 0x1A);
        }
        else
        {
            border = System.Windows.Media.Color.FromRgb(0xA0, 0xB0, 0xC0);
            headerBg = System.Windows.Media.Color.FromRgb(0xF0, 0xF4, 0xF8);
            headerFg = System.Windows.Media.Color.FromRgb(0x3D, 0x4F, 0x5F);
        }

        var card = new Border
        {
            Width = 200,
            MinHeight = 100,
            Margin = new Thickness(0, 0, 10, 10),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(border),
            BorderThickness = new Thickness(isActive ? 2.5 : 1.5),
            CornerRadius = new CornerRadius(8),
            SnapsToDevicePixels = true,
        };

        var stack = new StackPanel();
        var title = visibleCount <= 1
            ? coordName
            : $"{coordName} + {visibleCount - 1}";
        if (isActive)
            title = "▶ " + title;
        title += "  ·  COORD: " + coordName;

        stack.Children.Add(new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(headerBg),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Child = new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new System.Windows.Media.SolidColorBrush(headerFg),
                TextWrapping = TextWrapping.Wrap,
                ToolTip = $"Group coordinator: {coordName}",
            },
        });

        var body = new StackPanel { Margin = new Thickness(8, 6, 8, 8) };
        foreach (var m in members)
            body.Children.Add(BuildTopologyMemberChip(m));
        stack.Children.Add(body);
        card.Child = stack;
        return card;
    }

    private UIElement BuildTopologyMemberChip(HotSonos.Core.Models.SonosTopologyMember m)
    {
        var kind = m.ProductKind;
        var isSub = kind == "Sub";
        var isPort = kind is "Port" or "Amp";
        // Link badge for any bond member (primary + RF mate + Sub), not only the invisible mate.
        var showBondLink = m.IsBonded;
        var isBondedMate = m.IsBondedMate;

        System.Windows.Media.Color bg, fg, edge;
        var thick = 1.0;
        var unreachable = IsReachable(m.IpAddress) == false;
        // Not responding beats every other style: a speaker we cannot reach must never
        // render as a healthy green coordinator card.
        if (unreachable)
        {
            bg = System.Windows.Media.Color.FromRgb(0xFD, 0xEC, 0xEC);
            fg = System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B);
            edge = System.Windows.Media.Color.FromRgb(0xE7, 0x4C, 0x3C);
            thick = 2;
        }
        // Coordinator always wins over Port/purple styling so Theater-as-boss is visible.
        else if (m.IsCoordinator && !m.Invisible)
        {
            bg = System.Windows.Media.Color.FromRgb(0xD5, 0xF5, 0xE3);
            fg = System.Windows.Media.Color.FromRgb(0x0E, 0x66, 0x3A);
            edge = System.Windows.Media.Color.FromRgb(0x27, 0xAE, 0x60);
            thick = 2;
        }
        else if (isSub)
        {
            bg = System.Windows.Media.Color.FromRgb(0xE8, 0xEE, 0xF8);
            fg = System.Windows.Media.Color.FromRgb(0x3D, 0x5A, 0x80);
            edge = System.Windows.Media.Color.FromRgb(0x5B, 0x7C, 0x99);
        }
        else if (isPort)
        {
            bg = System.Windows.Media.Color.FromRgb(0xF3, 0xE8, 0xFA);
            fg = System.Windows.Media.Color.FromRgb(0x7D, 0x3C, 0x98);
            edge = System.Windows.Media.Color.FromRgb(0x9B, 0x59, 0xB6);
        }
        else if (isBondedMate)
        {
            // Stereo/bonded Era etc. — speaker styling, link badge at end.
            bg = System.Windows.Media.Color.FromRgb(0xE8, 0xEE, 0xF8);
            fg = System.Windows.Media.Color.FromRgb(0x3D, 0x5A, 0x80);
            edge = System.Windows.Media.Color.FromRgb(0x5B, 0x7C, 0x99);
        }
        else
        {
            bg = System.Windows.Media.Color.FromRgb(0xF8, 0xFA, 0xFC);
            fg = System.Windows.Media.Color.FromRgb(0x2E, 0x3A, 0x48);
            edge = System.Windows.Media.Color.FromRgb(0xD8, 0xDE, 0xE4);
        }

        var productTip = string.IsNullOrWhiteSpace(m.ProductName) ? m.ProductKind : m.ProductName;
        // Icon order: product → connection → bonded → coordinator
        // Bonded Era: speaker → ethernet/wifi → link
        var iconKeys = new List<string>();
        if (isBondedMate)
            iconKeys.Add(AppIcons.Speaker); // always speaker icon for bonded pair mate
        else
            iconKeys.Add(m.ProductIconKey);
        if (m.ConnectionIconKey is { } ck)
            iconKeys.Add(ck);
        if (showBondLink)
            iconKeys.Add(AppIcons.Link);
        if (m.IsCoordinator && !m.Invisible)
            iconKeys.Add(AppIcons.Star);

        // Text without trailing " · ETH" emoji baggage — connection shown as icon only.
        var labelText = m.DisplayLabel;
        if (m.ConnectionLabel is not null && labelText.EndsWith(" · " + m.ConnectionLabel, StringComparison.Ordinal))
            labelText = labelText[..^(m.ConnectionLabel.Length + 3)];
        if (unreachable)
            labelText = "⛔ " + labelText + " — NO RESPONSE";

        var child = AppIcons.Row(
            labelText,
            fontSize: 11,
            foreground: new System.Windows.Media.SolidColorBrush(fg),
            weight: m.IsCoordinator && !m.Invisible ? FontWeights.Bold : FontWeights.Normal,
            iconNames: iconKeys.ToArray());

        var border = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(bg),
            BorderBrush = new System.Windows.Media.SolidColorBrush(edge),
            BorderThickness = new Thickness(thick),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 4),
            Child = child,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"{m.DisplayLabel}\n{productTip} · {m.ConnectionDetail}\n{m.IpAddress}\nUUID {m.Uuid}"
                      + (m.Invisible ? "\n(bonded/invisible)" : "")
                      + (m.IsCoordinator
                          ? "\n★ GROUP COORDINATOR (pulls library / leads group)"
                          : "\n(follower)")
                      + "\nRight-click: Rename / Restart",
        };

        border.ContextMenu = BuildTopologyMemberContextMenu(m);
        return border;
    }

    private ContextMenu BuildTopologyMemberContextMenu(HotSonos.Core.Models.SonosTopologyMember m) =>
        BuildSpeakerContextMenu(m.RoomName, m.IpAddress);

    /// <summary>
    /// Shared right-click menu for Topology chips and Control speaker rows:
    /// Rename, Restart (with confirm), Copy IP.
    /// </summary>
    private ContextMenu BuildSpeakerContextMenu(string roomName, string ip)
    {
        var menu = new ContextMenu();
        var display = string.IsNullOrWhiteSpace(roomName) ? ip : roomName;

        var rename = new MenuItem
        {
            Header = $"Rename “{display}”…",
            ToolTip = "Local UPnP SetZoneAttributes (same as Sonos app room rename)",
            IsEnabled = !string.IsNullOrWhiteSpace(ip),
        };
        rename.Click += async (_, _) => await RenameSpeakerAsync(roomName, ip).ConfigureAwait(true);
        menu.Items.Add(rename);

        var restart = new MenuItem
        {
            Header = $"Restart “{display}”…",
            ToolTip = "GET http://{ip}:1400/reboot — speaker drops briefly then rejoins",
            IsEnabled = !string.IsNullOrWhiteSpace(ip),
        };
        restart.Click += async (_, _) => await RestartSpeakerAsync(roomName, ip).ConfigureAwait(true);
        menu.Items.Add(restart);

        menu.Items.Add(new Separator());

        var copyIp = new MenuItem
        {
            Header = string.IsNullOrWhiteSpace(ip) ? "Copy IP" : $"Copy IP {ip}",
            IsEnabled = !string.IsNullOrWhiteSpace(ip),
        };
        copyIp.Click += (_, _) =>
        {
            try
            {
                System.Windows.Clipboard.SetText(ip);
                SetStatus($"Copied {ip}", warn: false);
            }
            catch (Exception ex)
            {
                SetStatus($"Clipboard failed: {ex.Message}", warn: true);
            }
        };
        menu.Items.Add(copyIp);

        return menu;
    }

    private async Task TopologyRenameMemberAsync(HotSonos.Core.Models.SonosTopologyMember m) =>
        await RenameSpeakerAsync(m.RoomName, m.IpAddress).ConfigureAwait(true);

    private async Task TopologyRestartMemberAsync(HotSonos.Core.Models.SonosTopologyMember m) =>
        await RestartSpeakerAsync(m.RoomName, m.IpAddress).ConfigureAwait(true);

    private async Task RenameSpeakerAsync(string roomName, string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            SetStatus("No IP for this player — refresh topology first.", warn: true);
            return;
        }

        var newName = PromptText(
            title: "Rename speaker",
            prompt: $"New room name for {roomName} ({ip}):",
            initial: roomName);
        if (newName is null)
            return;
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            SetStatus("Name cannot be empty.", warn: true);
            return;
        }
        if (string.Equals(newName, roomName, StringComparison.Ordinal))
        {
            SetStatus("Name unchanged.", warn: false);
            return;
        }

        try
        {
            SetStatus($"Renaming “{roomName}” → “{newName}”…", warn: false);
            await _sonos.RenameZoneAsync(ip, newName).ConfigureAwait(true);

            // Keep settings in sync if this room was the active / preferred coordinator.
            var old = roomName;
            var changed = false;
            if (string.Equals(_settings.ActiveRoom, old, StringComparison.OrdinalIgnoreCase))
            {
                _settings.ActiveRoom = newName;
                changed = true;
            }
            if (string.Equals(_settings.PreferredHouseCoordinatorRoom, old, StringComparison.OrdinalIgnoreCase))
            {
                _settings.PreferredHouseCoordinatorRoom = newName;
                changed = true;
            }
            // Room volume offset key is by room name.
            var off = _settings.GetVolumeOffset(old);
            if (off != 0 && _settings.GetVolumeOffset(newName) == 0)
            {
                _settings.SetVolumeOffset(newName, off);
                _settings.SetVolumeOffset(old, 0);
                changed = true;
            }
            if (changed)
            {
                try { _store.Save(_settings); }
                catch (Exception ex) { AppLog.Warn("Save after rename failed", ex); }
            }

            await Task.Delay(400).ConfigureAwait(true);
            await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(true);
            PopulateRooms();
            RefreshTopologyUi(scrollToEnd: false);
            try { await LoadSpeakerVolumesAsync().ConfigureAwait(true); }
            catch { /* ignore */ }
            SetStatus($"Renamed “{old}” → “{newName}”.", warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Rename failed for {roomName} @ {ip}", ex);
            SetStatus($"Rename failed: {ex.Message}", warn: true);
        }
    }

    private async Task RestartSpeakerAsync(string roomName, string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            SetStatus("No IP for this player — refresh topology first.", warn: true);
            return;
        }

        // Always confirm — reboot drops the player (and may stop the whole group if it is coordinator).
        var confirm = MessageBox.Show(
            this,
            $"Are you sure you want to restart “{roomName}”?\n\n"
            + $"IP: {ip}\n\n"
            + "The speaker will drop offline for ~30–60s, then rejoin the group.\n"
            + "Music on that player (or the whole group if it is the coordinator) will stop.",
            "Confirm restart",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            SetStatus($"Restarting “{roomName}” @ {ip}…", warn: false);
            var status = await _sonos.RebootPlayerAsync(ip).ConfigureAwait(true);
            SetStatus(status, warn: false);
            // Soft refresh shortly after — device may still be down.
            _ = Task.Run(async () =>
            {
                await Task.Delay(8000).ConfigureAwait(false);
                try
                {
                    await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(false);
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        PopulateRooms();
                        RefreshTopologyUi(scrollToEnd: false);
                        try { await LoadSpeakerVolumesAsync().ConfigureAwait(true); }
                        catch { /* ignore */ }
                        SetStatus($"Topology refreshed after restart of “{roomName}”.", warn: false);
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Post-reboot refresh failed", ex);
                }
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Restart failed for {roomName} @ {ip}", ex);
            SetStatus($"Restart failed: {ex.Message}", warn: true);
        }
    }

    /// <summary>Tiny modal text prompt (WPF). Returns null if cancelled.</summary>
    private string? PromptText(string title, string prompt, string initial)
    {
        var win = new Window
        {
            Title = title,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Width = 420,
            Height = 160,
            ShowInTaskbar = false,
            Background = System.Windows.Media.Brushes.White,
        };

        var root = new DockPanel { Margin = new Thickness(14) };
        var label = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(label, Dock.Top);
        root.Children.Add(label);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        DockPanel.SetDock(buttons, Dock.Bottom);

        var tb = new TextBox
        {
            Text = initial ?? "",
            Height = 28,
            Padding = new Thickness(4, 2, 4, 2),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        string? result = null;
        var ok = new System.Windows.Controls.Button
        {
            Content = "OK",
            Width = 80,
            Height = 28,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
        };
        ok.Click += (_, _) =>
        {
            result = tb.Text;
            win.DialogResult = true;
            win.Close();
        };
        var cancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            Width = 80,
            Height = 28,
            IsCancel = true,
        };
        cancel.Click += (_, _) =>
        {
            result = null;
            win.DialogResult = false;
            win.Close();
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        root.Children.Add(tb);
        win.Content = root;
        win.Loaded += (_, _) =>
        {
            tb.Focus();
            tb.SelectAll();
        };

        return win.ShowDialog() == true ? result : null;
    }

    private void BuildTopologyIconLegend()
    {
        if (TopologyIconLegendPanel is null)
            return;
        TopologyIconLegendPanel.Children.Clear();
        var ink = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x25, 0x36));
        void Chip(string label, params string[] icons)
        {
            var border = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xF4, 0xF8)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x60, 0x70, 0x7F)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 8, 0),
                Child = AppIcons.Row(label, fontSize: 10, foreground: ink, weight: FontWeights.SemiBold, iconNames: icons),
            };
            TopologyIconLegendPanel.Children.Add(border);
        }

        Chip("Ethernet", AppIcons.Ethernet);
        Chip("Wi‑Fi", AppIcons.Wifi);
        Chip("Sub", AppIcons.Sub);
        Chip("Port", AppIcons.Port);
        Chip("Speaker", AppIcons.Speaker);
        Chip("Amp", AppIcons.Amp);
        Chip("Bonded", AppIcons.Link);
        Chip("Coordinator", AppIcons.Star);
    }

    private void ApplyControlTransportIcons()
    {
        void IconOnly(System.Windows.Controls.Button? btn, string icon, double size = 16)
        {
            if (btn is null) return;
            var img = AppIcons.CreateImage(icon, size);
            img.Margin = new Thickness(0);
            btn.Content = img;
        }

        void IconText(System.Windows.Controls.Button? btn, string icon, string text, double size = 14)
        {
            if (btn is null) return;
            var sp = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var img = AppIcons.CreateImage(icon, size);
            img.Margin = new Thickness(0, 0, 4, 0);
            sp.Children.Add(img);
            sp.Children.Add(new TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
            });
            btn.Content = sp;
        }

        if (ControlTransportPreviousButton is not null)
            ControlTransportPreviousButton.Content = AppIcons.CreateSkipImage(previous: true, 15);
        IconOnly(ControlTransportPlayPauseButton, AppIcons.Speaker, 18);
        if (ControlTransportNextButton is not null)
            ControlTransportNextButton.Content = AppIcons.CreateSkipImage(previous: false, 15);
        IconOnly(ControlDeleteNowPlayingButton, AppIcons.Trash, 15);
        IconOnly(ControlTransportVolDownButton, AppIcons.ArrowDown, 15);
        IconOnly(ControlTransportVolUpButton, AppIcons.ArrowUp, 15);
        IconText(ControlTransportMuteButton, AppIcons.NoWifi, "Mute", 14);

        if (RefreshVolumesButton is not null)
            IconText(RefreshVolumesButton, AppIcons.Refresh, "Refresh volumes", 14);
        if (RefreshButton is not null)
            IconText(RefreshButton, AppIcons.Discovery, "Refresh devices", 14);
    }

    private static UIElement BuildTopologyOfflineCard(IReadOnlyList<string> vanished)
    {
        var card = new Border
        {
            Width = 200,
            MinHeight = 80,
            Margin = new Thickness(0, 0, 10, 10),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFD, 0xEC, 0xEC)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE7, 0x4C, 0x3C)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
        };
        var stack = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        stack.Children.Add(new TextBlock
        {
            Text = "⚠ Offline / vanished",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B)),
            Margin = new Thickness(0, 0, 0, 6),
        });
        foreach (var room in vanished.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            stack.Children.Add(new Border
            {
                Background = System.Windows.Media.Brushes.White,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE7, 0x4C, 0x3C)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 0, 4),
                Child = new TextBlock
                {
                    Text = room,
                    FontSize = 11,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B)),
                },
            });
        }

        card.Child = stack;
        return card;
    }

    private async void TopologyRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(sender, "⏳ Refreshing…", async () =>
        {
            try
            {
                SetStatus("Refreshing topology…", warn: false);
                await _sonos.RefreshAsync(_settings.ActiveRoom);

                SetStatus("Checking which speakers actually respond…", warn: false);
                await ProbeTopologyReachabilityAsync();

                RefreshTopologyUi(scrollToEnd: _settings.TopologyMonitorEnabled);

                var t = _sonos.LastTopology;
                List<string> deadCoords = t is null ? new() : UnreachableCoordinators(t);
                if (deadCoords.Count > 0)
                {
                    SetStatus(
                        $"⛔ Coordinator not responding: {string.Join(", ", deadCoords)} — "
                        + "play/pause/next will fail until it is power-cycled.",
                        warn: true);
                    return;
                }

                var mon = _settings.TopologyMonitorEnabled ? "" : " (monitor off — map only, no event trail)";
                SetStatus(
                    $"Topology: {_sonos.Groups.Count} group(s), bonded={_sonos.LastTopology?.InvisibleCount ?? 0}{mon}.",
                    warn: false);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Topology refresh failed", ex);
                SetStatus(ex.Message, warn: true);
            }
        }, TopologyTab);
    }

    private async void TopologyRegroup_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(sender, "⏳ Regrouping…", TopologyRegroupAsync, TopologyTab);
    }

    private async Task TopologyRegroupAsync()
    {
        try
        {
            var preferred = _settings.PreferredHouseCoordinatorRoom
                            ?? _sonos.ActiveRoom
                            ?? _settings.ActiveRoom;
            SetStatus(
                string.IsNullOrWhiteSpace(preferred)
                    ? "Regrouping…"
                    : $"Regrouping under preferred coordinator: {preferred}…",
                warn: false);
            AppLog.Info($"Topology UI: regroup all (preferred={preferred ?? "(none)"})");

            string? detail;
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                detail = await _sonos.SetHouseCoordinatorAsync(preferred).ConfigureAwait(true);
                _settings.PreferredHouseCoordinatorRoom = preferred;
                _settings.ActiveRoom = preferred;
                _store.Save(_settings);
            }
            else
            {
                await _sonos.GroupAllSpeakersAsync().ConfigureAwait(true);
                detail = null;
            }

            await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(true);
            await ProbeTopologyReachabilityAsync().ConfigureAwait(true);
            PopulateRooms();
            RefreshTopologyUi(scrollToEnd: true);
            var n = _sonos.Groups.OrderByDescending(x => x.MemberCount).FirstOrDefault()?.MemberCount ?? 0;
            var g = _sonos.Groups.Count;
            var leader = _sonos.Groups.OrderByDescending(x => x.MemberCount).FirstOrDefault()?.CoordinatorRoom;
            SetStatus(
                detail
                ?? (g <= 1
                    ? $"Regrouped → {_sonos.ActiveGroupLabel ?? "one group"} ({n} rooms)."
                    : $"Regroup finished with {g} group(s); largest leader={leader} ({n} rooms)."),
                warn: g > 2 || (leader is not null
                    && !string.IsNullOrWhiteSpace(preferred)
                    && !string.Equals(leader, preferred, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Topology regroup failed", ex);
            SetStatus($"Regroup failed (topology not verified): {ex.Message}", warn: true);
            try
            {
                await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(true);
                RefreshTopologyUi(scrollToEnd: true);
            }
            catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Restarts every reachable speaker. The coordinator is rebooted last: rebooting
    /// it first drops the group and the remaining reboot requests then race a
    /// re-election. Unreachable players are skipped and reported, since a reboot
    /// request to a silent speaker just burns the timeout.
    /// </summary>
    private async void TopologyRebootAll_Click(object sender, RoutedEventArgs e)
    {
        var t = _sonos.LastTopology;
        if (t is null || t.Members.Count == 0)
        {
            SetStatus("No topology yet — click Refresh now first.", warn: true);
            return;
        }

        // One entry per device (bonded mates included — they are separate players).
        var players = t.Members
            .Where(m => !string.IsNullOrWhiteSpace(m.IpAddress))
            .GroupBy(m => m.IpAddress, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.IsCoordinator && !m.Invisible) // false first → coordinator last
            .ThenBy(m => m.RoomName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var coordName = players.FirstOrDefault(m => m.IsCoordinator && !m.Invisible)?.RoomName;
        var confirm = MessageBox.Show(
            this,
            $"Restart all {players.Count} speaker(s)?\n\n"
            + string.Join(", ", players.Select(m => m.RoomName).Distinct(StringComparer.OrdinalIgnoreCase))
            + "\n\nMusic stops everywhere. Each speaker drops for ~30–60s, then rejoins.\n"
            + (coordName is null ? "" : $"The coordinator ({coordName}) is restarted last.\n")
            + "\nThis does not change grouping — use Regroup all afterwards if needed.",
            "Confirm reboot of ALL speakers",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(sender, "⏳ Rebooting…", async () =>
        {
            AppLog.Info($"Reboot all: {players.Count} player(s) requested from Topology UI");
            var ok = 0;
            var skipped = new List<string>();

            for (var i = 0; i < players.Count; i++)
            {
                var m = players[i];
                var isCoord = m.IsCoordinator && !m.Invisible;
                SetStatus(
                    $"Restarting {i + 1}/{players.Count}: {m.RoomName}{(isCoord ? " (coordinator, last)" : "")}…",
                    warn: false);

                // Skip players that are not answering — the request would only time out.
                if (IsReachable(m.IpAddress) == false)
                {
                    skipped.Add(m.RoomName);
                    AppLog.Warn($"Reboot all: skipped {m.RoomName} @ {m.IpAddress} (not responding)");
                    continue;
                }

                try
                {
                    var status = await _sonos.RebootPlayerAsync(m.IpAddress).ConfigureAwait(true);
                    AppLog.Info($"Reboot all → {m.RoomName}: {status}");
                    ok++;
                }
                catch (Exception ex)
                {
                    skipped.Add(m.RoomName);
                    AppLog.Warn($"Reboot all: {m.RoomName} failed", ex);
                }

                // Small gap so the mesh is not hit with every reboot at once.
                await Task.Delay(600).ConfigureAwait(true);
            }

            var tail = skipped.Count == 0 ? "" : $" Skipped (no response): {string.Join(", ", skipped)}.";
            SetStatus(
                $"Reboot requested for {ok}/{players.Count} speaker(s).{tail} They return in ~30–60s — then click Refresh now.",
                warn: skipped.Count > 0);
        }, TopologyTab);
    }

    private void TopologyOpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _sonos.TopologyEvents.FilePath;
            if (!File.Exists(path))
                File.WriteAllText(path, "");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open topology log: {ex.Message}", warn: true);
        }
    }

    private void TopologyEventList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TopologyEventList.SelectedItem is TopologyEventLog.TopologyEvent evt)
        {
            var lines = new List<string>
            {
                evt.Display,
                $"kind={evt.Kind}  utc={evt.Utc:o}  src={evt.Source}",
            };
            if (!string.IsNullOrWhiteSpace(evt.RoomName))
                lines.Add($"room={evt.RoomName}  uuid={evt.Uuid}  ip={evt.IpAddress}");
            if (evt.Invisible)
                lines.Add($"bonded/invisible  channelRole={evt.ChannelRole ?? "(none)"}");
            if (evt.GroupCount is int gc)
                lines.Add($"groupCount={gc}");
            if (!string.IsNullOrWhiteSpace(evt.Detail))
                lines.Add(evt.Detail);

            // Always append live membership for context.
            var t = _sonos.LastTopology;
            if (t is not null)
            {
                lines.Add("");
                lines.Add("--- current members ---");
                foreach (var m in t.Members.OrderBy(x => x.Invisible).ThenBy(x => x.RoomName, StringComparer.OrdinalIgnoreCase))
                    lines.Add($"{m.DisplayLabel}  {m.IpAddress}  group={m.GroupId}");
            }

            TopologyDetailBox.Text = string.Join(Environment.NewLine, lines);
        }
    }

    private void OnMcpActivityChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            RefreshMcpActivityList(scrollToEnd: McpAutoScrollCheck.IsChecked == true);
            RefreshMcpEndpointUi();
        });

    private void OnLibrarySearchFromMcp(object? sender, LibrarySearchPublishedEventArgs e) =>
        Dispatcher.BeginInvoke(() => ApplyMcpLibraryPayload(e.Tool, e.ResultJson));

    private void StartLibraryStatusTimer()
    {
        _libraryStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _libraryStatusTimer.Tick += (_, _) =>
        {
            RefreshLibraryStatusUi();
            if (MainTabs.SelectedItem == McpTab)
                RefreshMcpEndpointUi();
        };
        _libraryStatusTimer.Start();
    }

    private void RefreshLibraryStatusUi()
    {
        if (_library is null)
        {
            var missing = "Library cache: service not available.";
            LibraryStatusText.Text = missing;
            LibTabStatusText.Text = missing;
            return;
        }

        var st = _library.GetStatus();
        string line;
        if (st.IsScanning)
        {
            line =
                $"Scanning… {st.Phase ?? ""}  |  tracks in cache: {st.TrackCount}  |  last seen {st.LastScanFilesSeen}, updated {st.LastScanFilesUpdated}";
            if (LibraryRescanButton is not null)
                LibraryRescanButton.IsEnabled = false;
        }
        else
        {
            if (LibraryRescanButton is not null)
                LibraryRescanButton.IsEnabled = true;
            var last = st.LastScanFinishedUtc is { } t
                ? t.ToLocalTime().ToString("g")
                : "never";
            var err = string.IsNullOrWhiteSpace(st.LastScanError) ? "" : $"  |  error: {st.LastScanError}";
            line =
                $"Cache: {st.TrackCount} track(s)  |  roots: {st.RootsConfigured}  |  last scan: {last}  |  updated {st.LastScanFilesUpdated}, skipped {st.LastScanFilesSkippedUnchanged}, removed {st.LastScanFilesRemoved}{err}";
        }

        if (st.SonosUnplayableCount > 0)
            line += $"  |  ⚠ Sonos-unplayable (format): {st.SonosUnplayableCount}";
        if (_library?.NeedsAudioPropsRescan() == true)
            line += "  |  re-scan needed for bitrates (Force re-read tags)";

        LibraryStatusText.Text = line;
        LibTabStatusText.Text = line + (string.IsNullOrWhiteSpace(st.DatabasePath) ? "" : $"\nDB: {st.DatabasePath}");
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        // SelectionChanged bubbles from every ComboBox/DataGrid inside tabs.
        // Only react when the left TabControl itself changed pages — otherwise
        // e.g. TagsCatalogGrid selection re-enters RefreshTagsCatalogGrid forever
        // (System.StackOverflowException / process dies, tray gone).
        if (!ReferenceEquals(e.OriginalSource, MainTabs))
            return;

        if (MainTabs.SelectedItem == McpTab)
        {
            RefreshMcpEndpointUi();
            RefreshMcpActivityList(scrollToEnd: false);
        }
        else if (MainTabs.SelectedItem == ReportsTab)
            ReportsHostControl.RefreshActive();
        else if (MainTabs.SelectedItem == LogsTab)
        {
            if (LogsAutoRefreshCheck?.IsChecked != false)
                RefreshLogsUi(scrollToEnd: true);
        }
        else if (MainTabs.SelectedItem == TopologyTab)
        {
            RefreshTopologyUi(scrollToEnd: false);
            PingTopologyIfShowing();
        }
        else if (MainTabs.SelectedItem == LibraryTab)
        {
            RefreshLibraryStatusUi();
            RefreshLibrarySearchScopeCombo();
        }
        else if (MainTabs.SelectedItem == TagsTab)
            RefreshTagsCatalogGrid();
        else if (MainTabs.SelectedItem == ControlTab || MainTabs.SelectedItem == LibraryPlayTab)
        {
            RefreshControlShuffleSourceCombo();
            RefreshControlPlayList();
        }
    }

    private void LogsRefresh_Click(object sender, RoutedEventArgs e) =>
        RefreshLogsUi(scrollToEnd: true);

    private void LogsCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = LogsTextBox?.Text;
            if (string.IsNullOrWhiteSpace(text))
                text = AppLog.GetRecentText(500);
            System.Windows.Clipboard.SetText(text);
            SetStatus("Log copied to clipboard.", warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Copy logs failed", ex);
            SetStatus(ex.Message, warn: true);
        }
    }

    private void LogsOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        AppLog.OpenLogFolder();
        SetStatus($"Opened log folder: {AppLog.DirectoryPath}", warn: false);
    }

    private void RefreshLogsUi(bool scrollToEnd)
    {
        if (LogsTextBox is null)
            return;

        try
        {
            var ring = AppLog.GetRecentText(500);
            var today = Path.Combine(AppLog.DirectoryPath, $"hotsonos-{DateTime.Now:yyyyMMdd}.log");
            if (LogsPathText is not null)
            {
                LogsPathText.Text = File.Exists(today)
                    ? $"In-memory ring (last 500) · today’s file: {today}"
                    : $"In-memory ring (last 500) · folder: {AppLog.DirectoryPath}";
            }

            // Prefer file tail when it is longer (covers lines before process start).
            string body = ring;
            if (File.Exists(today))
            {
                try
                {
                    var fileText = ReadFileTail(today, maxChars: 120_000);
                    if (fileText.Length > ring.Length)
                        body = fileText;
                }
                catch
                {
                    // Ring is fine.
                }
            }

            LogsTextBox.Text = body;
            if (scrollToEnd && body.Length > 0)
                LogsTextBox.ScrollToEnd();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Refresh logs UI failed", ex);
            if (LogsTextBox is not null)
                LogsTextBox.Text = $"(failed to load logs: {ex.Message})";
        }
    }

    private static string ReadFileTail(string path, int maxChars)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length <= maxChars)
        {
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }

        fs.Seek(-maxChars, SeekOrigin.End);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var nl = text.IndexOf('\n');
        return nl >= 0 && nl + 1 < text.Length
            ? "… (earlier lines truncated)\r\n" + text[(nl + 1)..]
            : text;
    }

    private void RefreshMcpEndpointUi()
    {
        var ep = _mcpEndpoint();
        var enabled = _settings.McpEnabled;
        if (!string.IsNullOrWhiteSpace(ep))
            McpEndpointText.Text = $"Endpoint: {ep}  ·  listening";
        else if (enabled)
            McpEndpointText.Text = $"Endpoint: http://127.0.0.1:{_settings.McpPort}/mcp  ·  starting or not bound yet";
        else
            McpEndpointText.Text = "MCP disabled in Settings (enable + restart if needed).";
    }

    private void RefreshMcpActivityList(bool scrollToEnd)
    {
        var snap = McpActivityLog.Snapshot();
        var selected = McpActivityList.SelectedItem as McpActivityEntry;
        McpActivityList.ItemsSource = snap;
        if (selected is not null)
        {
            var match = snap.FirstOrDefault(e =>
                e.TimeLocal == selected.TimeLocal && e.Tool == selected.Tool && e.DurationMs == selected.DurationMs);
            if (match is not null)
                McpActivityList.SelectedItem = match;
        }

        if (scrollToEnd && snap.Count > 0)
        {
            McpActivityList.SelectedItem = snap[^1];
            McpActivityList.ScrollIntoView(snap[^1]);
            McpDetailBox.Text = snap[^1].DetailText;
        }
    }

    private void McpActivityList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (McpActivityList.SelectedItem is McpActivityEntry entry)
            McpDetailBox.Text = entry.DetailText;
    }

    private void McpClearLog_Click(object sender, RoutedEventArgs e)
    {
        McpActivityLog.Clear();
        McpDetailBox.Text = "";
        RefreshMcpActivityList(scrollToEnd: false);
    }

    private void McpCopyEndpoint_Click(object sender, RoutedEventArgs e)
    {
        var ep = _mcpEndpoint() ?? $"http://127.0.0.1:{_settings.McpPort}/mcp";
        try
        {
            System.Windows.Clipboard.SetText(ep);
            SetStatus($"Copied {ep}", warn: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard failed: {ex.Message}", warn: true);
        }
    }

    private async void ForceAutoRecover_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Forcing auto-recover…", warn: false);
        try
        {
            var result = await _sonos.ForceRecoverPlaybackAsync().ConfigureAwait(true);
            SetStatus(result, warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Force auto-recover failed", ex);
            SetStatus(ex.Message, warn: true);
        }
    }

    private void LibrarySearchButton_Click(object sender, RoutedEventArgs e) =>
        RunLibrarySearch(LibrarySearchBox.Text, browse: false);

    private void LibraryBrowseButton_Click(object sender, RoutedEventArgs e) =>
        RunLibrarySearch(null, browse: true);

    private void LibrarySearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            RunLibrarySearch(LibrarySearchBox.Text, browse: false);
        }
    }

    private void LibraryUnplayableButton_Click(object sender, RoutedEventArgs e)
    {
        LibraryUnplayableOnlyCheck.IsChecked = true;
        RunLibrarySearch(LibrarySearchBox.Text, browse: true);
    }

    private void ClearPlayHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CommitWorkingValuesToSettings();
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Save before clear history failed", ex);
        }

        var removed = _sonos.PlayHistory.Clear();
        RefreshPlayHistoryStatus();
        SetStatus(
            removed == 0
                ? "Play history was already empty."
                : $"Cleared {removed} history entries. Shuffle again to build a fresh queue.",
            warn: false);
    }

    private void RefreshPlayHistoryStatus()
    {
        try
        {
            var n = _sonos.PlayHistory.PlayedDistinctCount;
            var days = _settings.ShuffleHistoryDays;
            PlayHistoryStatusText.Text = $"History: {n} distinct played track(s) (last {days} days)";
        }
        catch
        {
            PlayHistoryStatusText.Text = "History: (unavailable)";
        }
    }

    private bool _libraryTempoUiBusy;
    private bool _libraryTempoUiSyncing;
    /// <summary>Live library grid rows — mutated in place so tag updates don't rebind/jump selection.</summary>
    private ObservableCollection<LibraryResultRow>? _libraryRows;

    private void LibraryResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SyncLibraryPresetButtonsFromSelection();

    /// <summary>
    /// Per-row tooltip: last plays from play-events trail (up to 5 started events).
    /// play-history.json only keeps one “played” key per track for shuffle exclude.
    /// </summary>
    private void LibraryResultsGrid_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not LibraryResultRow row || string.IsNullOrWhiteSpace(row.Path))
        {
            e.Row.ToolTip = null;
            return;
        }

        try
        {
            e.Row.ToolTip = _sonos.PlayEvents.FormatRecentPlaysTooltip(row.Path, max: 5);
        }
        catch
        {
            e.Row.ToolTip = "Play history unavailable.";
        }
    }

    private void LibraryPlayNowButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Content is not null)
            return;
        var img = AppIcons.CreateImage(AppIcons.Lightning, 14);
        img.Margin = new Thickness(0);
        btn.Content = img;
    }

    /// <summary>
    /// Library ⚡ Play now: insert this track next and play immediately without
    /// RemoveAllTracksFromQueue (shuffle remainder stays put). MCP play_library_track
    /// does this; queue_track only queues (no seek).
    /// </summary>
    private async void LibraryPlayNowButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button btn)
            return;
        var row = btn.DataContext as LibraryResultRow
                  ?? (btn.TemplatedParent as FrameworkElement)?.DataContext as LibraryResultRow;
        // DataGrid cell: DataContext is usually the row item.
        if (row is null && btn.DataContext is null)
        {
            var fe = btn as FrameworkElement;
            while (fe is not null && row is null)
            {
                fe = System.Windows.Media.VisualTreeHelper.GetParent(fe) as FrameworkElement;
                row = fe?.DataContext as LibraryResultRow;
            }
        }

        if (row is null || string.IsNullOrWhiteSpace(row.Path))
        {
            MessageBox.Show(this, "No track path on this row.", "Play now",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.Equals(row.SonosOk, "NO", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                "This track is marked Sonos-unplayable. Fix format/path first.",
                "Play now", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        btn.IsEnabled = false;
        try
        {
            var toast = await _sonos.PlayLibraryTrackNowAsync(row.Path, row.Title, row.Artist)
                .ConfigureAwait(true);
            if (StatusText is not null) StatusText.Text = toast;
            if (LibraryStatusText is not null) LibraryStatusText.Text = toast;
            AppLog.Info(toast);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Play now failed", ex);
            if (StatusText is not null) StatusText.Text = "Play now failed.";
            if (LibraryStatusText is not null) LibraryStatusText.Text = "Play now failed.";
            MessageBox.Show(this, ex.Message, "Play now",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    /// <summary>Build toggle buttons from the flat tag catalog (labels only; keys stay internal).</summary>
    private void RebuildLibraryPresetButtons()
    {
        LibraryPresetButtonsHost.Children.Clear();
        var tags = _settings.EnsureShape().Tags.ToList();
        for (var i = 0; i < tags.Count; i++)
        {
            var t = tags[i];
            var digitHint = i < 9 ? $"{i + 1}  " : "";
            var btn = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = $"{digitHint}{t.Label}",
                Tag = t.Key,
                MinWidth = 72,
                Height = 28,
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(10, 0, 10, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = i < 9
                    ? $"Toggle “{t.Label}” (key {i + 1}). Select-all on multi-select."
                    : $"Toggle “{t.Label}”. Select-all on multi-select.",
                Focusable = false,
            };
            btn.Click += LibraryTagButton_Click;
            LibraryPresetButtonsHost.Children.Add(btn);
        }

        SyncLibraryPresetButtonsFromSelection();
    }

    /// <summary>
    /// Lit = every selected track has that tag key. Multi: select-all style (not invert).
    /// </summary>
    private void SyncLibraryPresetButtonsFromSelection()
    {
        if (_libraryTempoUiSyncing)
            return;

        var rows = LibraryResultsGrid.SelectedItems.OfType<LibraryResultRow>().ToList();
        _libraryTempoUiSyncing = true;
        try
        {
            var tracks = new List<LibraryTrack?>();
            if (_library is not null)
            {
                foreach (var r in rows)
                {
                    if (string.IsNullOrWhiteSpace(r.Path))
                    {
                        tracks.Add(null);
                        continue;
                    }

                    tracks.Add(_library.GetTrack(r.Path!) ?? _library.FindBySonosUri(r.Path));
                }
            }

            foreach (var child in LibraryPresetButtonsHost.Children)
            {
                if (child is not System.Windows.Controls.Primitives.ToggleButton { Tag: string key } btn)
                    continue;
                if (rows.Count == 0 || tracks.Count == 0)
                {
                    btn.IsChecked = false;
                    continue;
                }

                btn.IsChecked = tracks.All(t => t is not null && t.HasTagKey(key));
            }

            if (rows.Count == 0)
            {
                LibraryTempoSelectionHint.Text =
                    "Select track(s) — click tags (or keys 1–9 for first nine). Lit = all selected have that tag.";
            }
            else if (rows.Count == 1)
            {
                var t = tracks.FirstOrDefault();
                LibraryTempoSelectionHint.Text = t is null
                    ? "Selected row not in cache — rescan?"
                    : LibraryService.FormatCurrentTags(t, _settings);
            }
            else
            {
                LibraryTempoSelectionHint.Text =
                    $"{rows.Count} selected — lit = all have tag; click turns on for all (or off if all already have it)";
            }
        }
        finally
        {
            _libraryTempoUiSyncing = false;
        }
    }

    private void LibraryTagButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.ToggleButton { Tag: string key })
        {
            SyncLibraryPresetButtonsFromSelection();
            return;
        }

        ApplyLibraryTagToSelection(key);
    }

    /// <summary>
    /// Keys 1–9 toggle the first nine catalog tags when Library tab is active.
    /// </summary>
    private void LibraryTab_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox)
            return;

        var index = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            Key.D5 or Key.NumPad5 => 4,
            Key.D6 or Key.NumPad6 => 5,
            Key.D7 or Key.NumPad7 => 6,
            Key.D8 or Key.NumPad8 => 7,
            Key.D9 or Key.NumPad9 => 8,
            _ => -1,
        };
        if (index < 0)
            return;
        var tags = _settings.EnsureShape().Tags;
        if (index >= tags.Count)
            return;

        e.Handled = true;
        ApplyLibraryTagToSelection(tags[index].Key);
    }

    /// <summary>Select-all style toggle for one tag key on the grid selection.</summary>
    private void ApplyLibraryTagToSelection(string tagKey)
    {
        if (_libraryTempoUiBusy)
            return;

        if (_library is null)
        {
            SetStatus("Library service not available.", warn: true);
            SyncLibraryPresetButtonsFromSelection();
            return;
        }

        var def = _settings.EnsureShape().FindTag(tagKey);
        if (def is null)
        {
            SetStatus("Unknown tag.", warn: true);
            return;
        }

        var rows = LibraryResultsGrid.SelectedItems.OfType<LibraryResultRow>()
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .ToList();
        if (rows.Count == 0)
        {
            SetStatus("Select one or more tracks first.", warn: true);
            SyncLibraryPresetButtonsFromSelection();
            return;
        }

        // Select-all: if every selected already has tag → turn OFF for all; else turn ON for all.
        var tracks = rows
            .Select(r => _library.GetTrack(r.Path!) ?? _library.FindBySonosUri(r.Path))
            .ToList();
        var allHave = tracks.Count > 0 && tracks.All(t => t is not null && t.HasTagKey(tagKey));
        var turnOn = !allHave;
        var verb = turnOn ? "on" : "off";

        KeepLibraryGridKeyboardFocus();
        var heavy = rows.Count > 1;
        SetLibraryTagBusy(true, $"“{def.Label}” {verb} ({rows.Count})…", heavy);

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var ok = 0;
                var fail = 0;
                var queued = 0;
                string? lastMsg = null;
                var updated = new Dictionary<string, LibraryTrack>(StringComparer.OrdinalIgnoreCase);
                var total = rows.Count;
                var i = 0;

                foreach (var row in rows)
                {
                    i++;
                    if (heavy)
                        SetLibraryBusyProgress(i, total, $"“{def.Label}” {verb} — {i} of {total}…");
                    else
                        LibraryTempoActionFeedback.Text = "Working…";

                    var result = _library.SetTagFlag(
                        row.Path!, tagKey, forceEnable: turnOn,
                        dryRun: false, updateMaster: _settings.TagUpdateMasterDefault);
                    if (result.Ok)
                    {
                        ok++;
                        if (result.Queued) queued++;
                        lastMsg = result.Message;
                        var after = result.TrackAfter ?? (result.Queued ? null : _library.GetTrack(row.Path!));
                        if (after is not null)
                            updated[row.Path!] = after;
                    }
                    else
                    {
                        fail++;
                        lastMsg = result.Error ?? result.Message;
                    }
                }

                if (updated.Count > 0)
                    PatchLibraryGridRows(updated);

                var msg = fail == 0
                    ? (queued > 0
                        ? $"“{def.Label}” {verb}: {ok} ok ({queued} queued). {lastMsg}"
                        : $"“{def.Label}” {verb}: updated {ok}. {lastMsg}")
                    : $"“{def.Label}” {verb}: {ok} ok, {fail} failed. {lastMsg}";
                SetStatus(msg, warn: fail > 0);
                LibraryTempoActionFeedback.Text = fail == 0
                    ? (queued > 0 ? $"Queued {queued}/{ok}" : $"Done ({ok})")
                    : $"Failed {fail}";
                LibraryTempoActionFeedback.Foreground = fail > 0
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x70, 0x20))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x8E, 0x54));
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, warn: true);
                LibraryTempoActionFeedback.Text = "Error";
            }
            finally
            {
                SetLibraryTagBusy(false, null, heavy: false);
                SyncLibraryPresetButtonsFromSelection();
                KeepLibraryGridKeyboardFocus();
            }
        }), DispatcherPriority.Background);
    }

    /// <summary>
    /// Busy chrome. Light = status text only; heavy = multi progress banner.
    /// Never disables the grid (keeps selection + arrow keys stable).
    /// </summary>
    private void SetLibraryTagBusy(bool busy, string? message, bool heavy)
    {
        _libraryTempoUiBusy = busy;
        foreach (var child in LibraryPresetButtonsHost.Children)
        {
            if (child is System.Windows.Controls.Primitives.ToggleButton btn)
                btn.IsHitTestVisible = !busy;
        }

        if (busy)
        {
            LibraryTempoActionFeedback.Text = message ?? "Working…";
            LibraryTempoActionFeedback.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x1C, 0x8E, 0x54));
            SetStatus(message ?? "Working…", warn: false);

            if (heavy)
            {
                LibraryBusyBanner.Visibility = Visibility.Visible;
                LibraryBusyProgress.IsIndeterminate = true;
                LibraryBusyBannerText.Text = message ?? "Working…";
            }
            else
            {
                LibraryBusyBanner.Visibility = Visibility.Collapsed;
            }

            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        }
        else
        {
            LibraryBusyBanner.Visibility = Visibility.Collapsed;
            LibraryBusyProgress.IsIndeterminate = false;
            LibraryBusyBannerText.Text = "";
            Mouse.OverrideCursor = null;
        }
    }

    private void SetLibraryBusyProgress(int current, int total, string message)
    {
        LibraryBusyBanner.Visibility = Visibility.Visible;
        LibraryBusyProgress.IsIndeterminate = false;
        LibraryBusyProgress.Minimum = 0;
        LibraryBusyProgress.Maximum = Math.Max(1, total);
        LibraryBusyProgress.Value = current;
        LibraryBusyBannerText.Text = message;
        LibraryTempoActionFeedback.Text = $"{current}/{total}";
        Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    /// <summary>Put keyboard focus on the grid without changing which row is selected.</summary>
    private void KeepLibraryGridKeyboardFocus()
    {
        try
        {
            if (LibraryResultsGrid.IsKeyboardFocusWithin)
                return;
            LibraryResultsGrid.Focus();
            Keyboard.Focus(LibraryResultsGrid);
        }
        catch { /* ignore */ }
    }

    private void RunLibrarySearch(string? query, bool browse)
    {
        if (_library is null)
        {
            SetStatus("Library service not available.", warn: true);
            return;
        }

        var q = browse || string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var unplayableOnly = LibraryUnplayableOnlyCheck.IsChecked == true;
        var scopeToken = ResolveLibrarySearchScopeToken();
        var tracks = _library.Search(q, limit: 100, offset: 0, sonosUnplayableOnly: unplayableOnly, scopeToken: scopeToken);
        _libraryRows = new ObservableCollection<LibraryResultRow>(tracks.Select(ToLibraryResultRow));
        LibraryResultsGrid.ItemsSource = _libraryRows;
        var st = _library.GetStatus();
        var filter = unplayableOnly ? " [Sonos-unplayable only]" : "";
        var scopeLabel = LibrarySearchScopeCombo?.SelectedItem is ControlShufflePick p
            ? $" · From {p.Display}"
            : $" · From {scopeToken}";
        var (field, _) = LibrarySearchQuery.Parse(q);
        var mode = field switch
        {
            LibrarySearchField.Title => " [title]",
            LibrarySearchField.Artist => " [artist]",
            LibrarySearchField.Tags => " [tags]",
            LibrarySearchField.Format => " [format]",
            _ => "",
        };
        LibraryResultsMetaText.Text = q is null
            ? $"Browse{filter}{scopeLabel}: {tracks.Count} shown · cache {st.TrackCount} · unplayable {st.SonosUnplayableCount}."
            : $"Search “{q}”{mode}{filter}{scopeLabel}: {tracks.Count} hit(s) · cache {st.TrackCount} · unplayable {st.SonosUnplayableCount}.";
        LibraryMcpResultBox.Visibility = Visibility.Collapsed;
        SetStatus(LibraryResultsMetaText.Text, warn: false);
        SyncLibraryPresetButtonsFromSelection();
    }

    private void ApplyMcpLibraryPayload(string tool, string? json)
    {
        LibraryMcpResultBox.Visibility = Visibility.Visible;
        LibraryMcpResultBox.Text = json ?? "";
        LibraryResultsMetaText.Text = $"Last MCP library tool: {tool} @ {DateTime.Now:T}";

        if (string.IsNullOrWhiteSpace(json))
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                var rows = new ObservableCollection<LibraryResultRow>();
                foreach (var t in tracksEl.EnumerateArray())
                    rows.Add(LibraryResultRow.FromJson(t, k => _settings.TagLabel(k)));
                _libraryRows = rows;
                LibraryResultsGrid.ItemsSource = _libraryRows;
                LibraryResultsMetaText.Text =
                    $"MCP {tool}: {rows.Count} track row(s) · {DateTime.Now:T}";
            }
            else if (root.TryGetProperty("track", out var one) && one.ValueKind == JsonValueKind.Object)
            {
                _libraryRows = new ObservableCollection<LibraryResultRow>
                {
                    LibraryResultRow.FromJson(one, k => _settings.TagLabel(k)),
                };
                LibraryResultsGrid.ItemsSource = _libraryRows;
            }

            // Soft-hint: if user is on Settings, status line still updates; switch optional.
            if (MainTabs.SelectedItem != LibraryTab && tool is "library_search" or "library_get_track")
                SetStatus($"MCP {tool} → see Library tab for results", warn: false);
        }
        catch
        {
            // JSON parse soft-fail; raw box still shows payload.
        }
    }

    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private void LibraryContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        LibraryApplyPresetMenu.Items.Clear();
        var tags = _settings.EnsureShape().Tags.ToList();
        if (tags.Count == 0)
        {
            LibraryApplyPresetMenu.Items.Add(new MenuItem { Header = "(no tags)", IsEnabled = false });
            return;
        }

        foreach (var t in tags)
        {
            var item = new MenuItem
            {
                Header = t.Label,
                Tag = t.Key,
            };
            item.Click += LibraryApplyTagMenuItem_Click;
            LibraryApplyPresetMenu.Items.Add(item);
        }
    }

    private void LibraryApplyTagMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string key })
            return;
        ApplyLibraryTagToSelection(key);
    }

    private void LibraryDeleteTracks_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null)
        {
            SetStatus("Library service not available.", warn: true);
            return;
        }

        var rows = LibraryResultsGrid.SelectedItems.OfType<LibraryResultRow>()
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this,
                "Select one or more tracks in the library grid first.",
                "Delete tracks",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var sample = rows.Take(8)
            .Select(r =>
            {
                var title = string.IsNullOrWhiteSpace(r.Title) ? System.IO.Path.GetFileName(r.Path) : r.Title;
                var artist = string.IsNullOrWhiteSpace(r.Artist) ? "" : $" — {r.Artist}";
                return $"• {title}{artist}";
            });
        var more = rows.Count > 8 ? $"\n… and {rows.Count - 8} more" : "";

        var body =
            "PERMANENTLY DELETE from disk?\n\n" +
            $"Tracks: {rows.Count}\n\n" +
            string.Join("\n", sample) + more + "\n\n" +
            "This cannot be undone.\n\n" +
            "• Files under your Sonos library folders will be deleted\n" +
            "• Linked or matched master/hi-res twins will also be deleted when a master mapping applies\n" +
            "• Rows are removed from the HotSonos cache\n\n" +
            "Continue?";

        var confirm = MessageBox.Show(
            this,
            body,
            "Confirm permanent delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
            return;

        // Second gate — major action
        var confirm2 = MessageBox.Show(
            this,
            $"Last chance: delete {rows.Count} track(s) from disk (Sonos + master when linked)?\n\nPress No to cancel.",
            "Final confirmation",
            MessageBoxButton.YesNo,
            MessageBoxImage.Stop,
            MessageBoxResult.No);

        if (confirm2 != MessageBoxResult.Yes)
            return;

        SetLibraryTagBusy(true, $"Deleting {rows.Count} track(s)…", heavy: rows.Count > 1);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var ok = 0;
                var fail = 0;
                var masterHits = 0;
                string? lastMsg = null;
                var pathsToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (rows.Count > 1)
                        SetLibraryBusyProgress(i + 1, rows.Count, $"Deleting {i + 1} of {rows.Count}…");

                    var result = _library.DeleteTrack(row.Path, deleteMaster: true);
                    lastMsg = result.Message;
                    if (result.Ok || result.SonosDeleted)
                    {
                        ok++;
                        pathsToRemove.Add(row.Path);
                        if (result.MasterDeleted) masterHits++;
                    }
                    else
                    {
                        fail++;
                    }
                }

                if (_libraryRows is not null && pathsToRemove.Count > 0)
                {
                    for (var i = _libraryRows.Count - 1; i >= 0; i--)
                    {
                        if (pathsToRemove.Contains(_libraryRows[i].Path))
                            _libraryRows.RemoveAt(i);
                    }
                }

                var summary = fail == 0
                    ? $"Deleted {ok} track(s)" + (masterHits > 0 ? $" ({masterHits} with master twin)." : ".")
                    : $"Deleted {ok}, failed {fail}. {lastMsg}";
                SetStatus(summary, warn: fail > 0);
                LibraryTempoActionFeedback.Text = fail == 0 ? $"Deleted {ok}" : $"Fail {fail}";
                LibraryResultsMetaText.Text = summary;
                RefreshLibraryStatusUi();
            }
            catch (Exception ex)
            {
                AppLog.Error("Library delete failed", ex);
                SetStatus(ex.Message, warn: true);
            }
            finally
            {
                SetLibraryTagBusy(false, null, heavy: false);
                SyncLibraryPresetButtonsFromSelection();
            }
        }), DispatcherPriority.Background);
    }

    // ---- Tags catalog maintenance tab ---------------------------------------

    private ObservableCollection<TagCatalogRow> _tagCatalogRows = [];
    private bool _tagsCatalogSyncing;

    private void RefreshTagsCatalogGrid(string? selectKey = null)
    {
        _settings.EnsureShape();
        _tagsCatalogSyncing = true;
        try
        {
            var keepKey = selectKey
                          ?? (TagsCatalogGrid.SelectedItem as TagCatalogRow)?.Key;
            _tagCatalogRows = new ObservableCollection<TagCatalogRow>(
                _settings.Tags.Select((t, i) => new TagCatalogRow(i + 1, t.Key, t.Label)));
            TagsCatalogGrid.ItemsSource = _tagCatalogRows;
            if (!string.IsNullOrWhiteSpace(keepKey))
            {
                var row = _tagCatalogRows.FirstOrDefault(r =>
                    string.Equals(r.Key, keepKey, StringComparison.OrdinalIgnoreCase));
                if (row is not null)
                    TagsCatalogGrid.SelectedItem = row;
            }

            TagsCatalogStatusText.Text =
                $"{_tagCatalogRows.Count} tag(s) · edit Label in place · order drives chips & keys 1–9";
        }
        finally
        {
            _tagsCatalogSyncing = false;
        }
    }

    private bool PersistTagCatalog(string okMessage)
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            SetStatus($"Tag catalog save failed: {ex.Message}", warn: true);
            TagsCatalogStatusText.Text = $"Save failed: {ex.Message}";
            return false;
        }

        RebuildLibraryPresetButtons();
        SetStatus(okMessage, warn: false);
        return true;
    }

    private bool AddTagAndPersist(string label, out string? error)
    {
        error = null;
        var tag = _settings.AddTag(label);
        if (tag is null)
        {
            error = "Enter a non-empty label.";
            return false;
        }

        if (!PersistTagCatalog($"Tag “{tag.Label}” added."))
        {
            error = "Save failed.";
            return false;
        }

        RefreshTagsCatalogGrid(tag.Key);
        return true;
    }

    private void TagsAddButton_Click(object sender, RoutedEventArgs e)
    {
        var label = TagsNewLabelBox.Text?.Trim() ?? "";
        if (label.Length == 0)
        {
            TagsCatalogStatusText.Text = "Enter a label to add.";
            SetStatus("Enter a tag name first.", warn: true);
            return;
        }

        if (!AddTagAndPersist(label, out var err))
        {
            TagsCatalogStatusText.Text = err ?? "Could not add tag.";
            return;
        }

        TagsNewLabelBox.Text = "";
        TagsNewLabelBox.Focus();
    }

    private void TagsNewLabelBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TagsAddButton_Click(sender, e);
        }
    }

    private void TagsDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (TagsCatalogGrid.SelectedItem is not TagCatalogRow row)
        {
            TagsCatalogStatusText.Text = "Select a tag to delete.";
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete “{row.Label}”?\n\n" +
            "This removes it from the catalog and from every library track that has it " +
            "(writes HOTSONOS_TAGS on each file; locked/playing files are queued).",
            "Delete tag",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        var key = row.Key;
        var label = row.Label;
        TagsDeleteButton.IsEnabled = false;
        TagsCatalogStatusText.Text = $"Removing “{label}” from library files…";
        SetStatus($"Deleting tag “{label}” from library…", warn: false);

        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                TagPurgeResult? purge = null;
                if (_library is not null)
                {
                    purge = _library.PurgeTagKey(
                        key,
                        updateMaster: _settings.TagUpdateMasterDefault,
                        progress: (done, total) =>
                        {
                            Dispatcher.Invoke(() =>
                            {
                                TagsCatalogStatusText.Text =
                                    $"Removing “{label}” — {done} of {total}…";
                            });
                        });
                }

                if (!_settings.RemoveTag(key))
                {
                    TagsCatalogStatusText.Text = "Tag not found in catalog.";
                    return;
                }

                var catalogMsg = $"Tag “{label}” deleted.";
                if (purge is not null)
                    catalogMsg += " " + purge.Message;
                else
                    catalogMsg += " (library offline — catalog only.)";

                PersistTagCatalog(catalogMsg);
                TagsCatalogStatusText.Text = catalogMsg;
                RefreshTagsCatalogGrid();

                // Refresh library grid labels if rows are showing.
                if (_libraryRows is { Count: > 0 } && _library is not null)
                {
                    var updated = new Dictionary<string, LibraryTrack>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in _libraryRows)
                    {
                        if (string.IsNullOrWhiteSpace(r.Path)) continue;
                        var t = _library.GetTrack(r.Path!);
                        if (t is not null)
                            updated[r.Path!] = t;
                    }
                    if (updated.Count > 0)
                        PatchLibraryGridRows(updated);
                }
            }
            catch (Exception ex)
            {
                TagsCatalogStatusText.Text = $"Delete failed: {ex.Message}";
                SetStatus(ex.Message, warn: true);
            }
            finally
            {
                TagsDeleteButton.IsEnabled = true;
            }
        }), DispatcherPriority.Background);
    }

    private void TagsMoveUpButton_Click(object sender, RoutedEventArgs e) => MoveSelectedTag(-1);

    private void TagsMoveDownButton_Click(object sender, RoutedEventArgs e) => MoveSelectedTag(1);

    private void MoveSelectedTag(int delta)
    {
        if (TagsCatalogGrid.SelectedItem is not TagCatalogRow row)
        {
            TagsCatalogStatusText.Text = "Select a tag to reorder.";
            return;
        }

        if (!_settings.MoveTag(row.Key, delta))
        {
            TagsCatalogStatusText.Text = delta < 0 ? "Already at top." : "Already at bottom.";
            return;
        }

        PersistTagCatalog($"Moved “{row.Label}”.");
        RefreshTagsCatalogGrid(row.Key);
    }

    private void TagsCatalogGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_tagsCatalogSyncing) return;
        if (TagsCatalogGrid.SelectedItem is TagCatalogRow row)
            TagsCatalogStatusText.Text = $"Selected “{row.Label}”";
    }

    private void TagsCatalogGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (_tagsCatalogSyncing || e.EditAction != DataGridEditAction.Commit)
            return;
        if (e.Row.Item is not TagCatalogRow row)
            return;
        if (e.Column is not DataGridTextColumn { Header: "Label" })
            return;

        // Read the edited value from the TextBox (binding may not have pushed yet).
        var newLabel = row.Label;
        if (e.EditingElement is TextBox tb)
            newLabel = tb.Text?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(newLabel))
        {
            e.Cancel = true;
            TagsCatalogStatusText.Text = "Label cannot be empty.";
            return;
        }

        if (string.Equals(newLabel, _settings.FindTag(row.Key)?.Label, StringComparison.Ordinal))
            return;

        if (!_settings.RenameTag(row.Key, newLabel))
        {
            e.Cancel = true;
            TagsCatalogStatusText.Text = "Rename failed.";
            return;
        }

        row.Label = newLabel;
        PersistTagCatalog($"Renamed to “{newLabel}”.");
        // Defer grid refresh so edit commit finishes.
        Dispatcher.BeginInvoke(() => RefreshTagsCatalogGrid(row.Key), DispatcherPriority.Background);
    }

    private sealed class TagCatalogRow : INotifyPropertyChanged
    {
        private string _label;

        public TagCatalogRow(int index, string key, string label)
        {
            Index = index;
            Key = key;
            _label = label;
        }

        public int Index { get; }
        public string Key { get; }
        public string HotkeyHint => Index is >= 1 and <= 9 ? Index.ToString() : "—";

        public string Label
        {
            get => _label;
            set
            {
                if (_label == value) return;
                _label = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// Update existing grid rows in place by path — never rebind ItemsSource
    /// (rebind jumps selection / eats arrow-key navigation).
    /// </summary>
    private void PatchLibraryGridRows(IReadOnlyDictionary<string, LibraryTrack> updatedByPath)
    {
        if (_libraryRows is null || _libraryRows.Count == 0 || updatedByPath.Count == 0)
            return;

        for (var i = 0; i < _libraryRows.Count; i++)
        {
            var path = _libraryRows[i].Path;
            if (path is null || !updatedByPath.TryGetValue(path, out var track))
                continue;
            // Replace item in ObservableCollection — selection stays on the same indices.
            _libraryRows[i] = ToLibraryResultRow(track);
        }

        SyncLibraryPresetButtonsFromSelection();
    }

    private LibraryResultRow ToLibraryResultRow(LibraryTrack t)
    {
        var labels = _settings.NormalizeTagKeys(t.TagKeys)
            .Select(k => _settings.TagLabel(k))
            .Where(l => l.Length > 0);
        return new(
            t.Title,
            t.Artist,
            t.Album,
            t.AudioFormatLabel,
            t.SonosPlayable ? "OK" : "NO",
            t.SonosPlayIssue,
            string.Join(" · ", labels),
            t.Path);
    }

    private sealed record LibraryResultRow(
        string? Title,
        string? Artist,
        string? Album,
        string? Format,
        string SonosOk,
        string? Issue,
        string? Tags,
        string Path)
    {
        public static LibraryResultRow FromJson(JsonElement t, Func<string, string>? labelForKey = null)
        {
            var playable = true;
            if (t.TryGetProperty("SonosPlayable", out var sp) || t.TryGetProperty("sonosPlayable", out sp))
            {
                if (sp.ValueKind is JsonValueKind.False) playable = false;
                else if (sp.ValueKind is JsonValueKind.True) playable = true;
                else if (sp.ValueKind is JsonValueKind.Number) playable = sp.GetInt32() != 0;
            }

            string? tags = GetStr(t, "tagsLabel") ?? GetStr(t, "Tags") ?? GetStr(t, "tags");
            if (tags is null && t.TryGetProperty("tagKeys", out var keysEl) && keysEl.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var k in keysEl.EnumerateArray())
                {
                    var key = k.GetString();
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    parts.Add(labelForKey?.Invoke(key) ?? key);
                }
                tags = string.Join(" · ", parts);
            }

            return new LibraryResultRow(
                GetStr(t, "Title") ?? GetStr(t, "title"),
                GetStr(t, "Artist") ?? GetStr(t, "artist"),
                GetStr(t, "Album") ?? GetStr(t, "album"),
                GetStr(t, "audio") ?? GetStr(t, "Audio") ?? GetStr(t, "Codec") ?? GetStr(t, "codec"),
                playable ? "OK" : "NO",
                GetStr(t, "SonosPlayIssue") ?? GetStr(t, "sonosPlayIssue"),
                tags,
                GetStr(t, "Path") ?? GetStr(t, "path") ?? "");
        }
    }

    private async void LibraryReindexSonosButton_Click(object sender, RoutedEventArgs e)
    {
        LibraryReindexSonosButton.IsEnabled = false;
        try
        {
            var (ok, message) = await _sonos.ReindexSonosLibraryAsync();
            SetStatus(message, warn: !ok);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sonos reindex button failed", ex);
            SetStatus($"Sonos reindex failed: {ex.Message}", warn: true);
        }
        finally
        {
            LibraryReindexSonosButton.IsEnabled = true;
        }
    }
    private void LibraryRescanButton_Click(object sender, RoutedEventArgs e) => StartLibraryRescan(forceAll: false);

    private void LibraryForceRescanButton_Click(object sender, RoutedEventArgs e) => StartLibraryRescan(forceAll: true);

    private async void DiscoverLibraryRootsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null)
        {
            SetLibraryFeedback("Library service not available.", warn: true);
            return;
        }

        var btn = sender as System.Windows.Controls.Button;
        var prevContent = btn?.Content;
        if (btn is not null)
        {
            btn.IsEnabled = false;
            btn.Content = "Discovering…";
        }

        // Paths live in a collapsed expander — open it so the result is visible.
        if (LibraryPathsExpander is not null)
            LibraryPathsExpander.IsExpanded = true;

        SetLibraryFeedback("Discovering Music Library roots from Sonos (browsing A:TRACKS — may take a minute)…", warn: false);
        try
        {
            var (ok, message, roots) = await _library.DiscoverRootsFromSonosAsync().ConfigureAwait(true);
            // Settings object already updated by discover; refresh UI list (Daily defaults applied in EnsureShape).
            _settings.EnsureShape();
            RebuildLibraryFoldersUi(preserveDailyChecks: false);
            RefreshMasterMapSonosCombo();

            var daily = SnapshotDailyLibraryRoots();
            if (daily.Count == 0)
                daily = _settings.GetEffectiveDailyLibraryRoots().ToList();
            var dailyLine = daily.Count == 0
                ? "Daily mix: (none checked — house shuffle uses all folders until you check some)"
                : $"Daily mix: {string.Join(", ", daily.Select(p => System.IO.Path.GetFileName(p.TrimEnd('\\', '/'))))}";
            var detail = roots.Count == 0
                ? message
                : $"{message}\n{string.Join("\n", roots)}\n{dailyLine}";
            SetLibraryFeedback(detail, warn: !ok);
            RefreshLibraryStatusUi();

            // Keep master mapping Sonos combo in sync with newly discovered roots.
            if (ok && roots.Count > 0 && MasterMapSonosCombo is not null
                && string.IsNullOrWhiteSpace(MasterMapSonosCombo.Text)
                && MasterMapSonosCombo.Items.Count > 0)
            {
                MasterMapSonosCombo.SelectedIndex = 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Discover library roots UI failed", ex);
            SetLibraryFeedback(ex.Message, warn: true);
        }
        finally
        {
            if (btn is not null)
            {
                btn.IsEnabled = true;
                btn.Content = prevContent ?? "Discover from Sonos";
            }
        }
    }

    /// <summary>Library tab banner + window status line (Discover/rescan feedback).</summary>
    private void SetLibraryFeedback(string message, bool warn)
    {
        SetStatus(message.Replace('\n', ' '), warn);
        if (LibTabStatusText is not null)
        {
            LibTabStatusText.Text = message;
            LibTabStatusText.Foreground = warn
                ? System.Windows.Media.Brushes.IndianRed
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x46));
        }
    }

    private void StartLibraryRescan(bool forceAll)
    {
        // Persist any manual path edits first (discovery also saves).
        try
        {
            CommitWorkingValuesToSettings();
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("Save before library rescan failed", ex);
            SetStatus($"Could not save settings: {ex.Message}", warn: true);
            return;
        }

        if (_library is null)
        {
            SetStatus("Library service not available.", warn: true);
            return;
        }

        // Empty roots → discover from Sonos inside the scan pipeline.
        var rediscover = _settings.SonosLibraryRoots.Count == 0;
        var (started, message) = _library.RequestRescan(forceAll, rediscoverRoots: rediscover);
        SetStatus(message, warn: !started);
        RefreshLibraryStatusUi();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Re-discover whenever Settings becomes visible from the tray (not only volumes).
        if (_loaded && e.NewValue is true)
        {
            // Seed now-playing immediately (events may have been coalesced while hidden).
            if (_sonos.LastNowPlaying is { } cached)
                ApplyControlNowPlaying(cached);
            _ = RefreshControlNowPlayingAsync();
            RefreshDevicesInBackground();
            PingTopologyIfShowing();
            ReloadVolumesIfStaleWhileHidden();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_loaded && IsVisible && WindowState != WindowState.Minimized)
            ReloadVolumesIfStaleWhileHidden();
    }

    private void ReloadVolumesIfStaleWhileHidden()
    {
        if (!_volumesStaleWhileHidden || WindowState == WindowState.Minimized)
            return;
        _volumesStaleWhileHidden = false;
        // Showing the window already runs RefreshDevicesInBackground, which reloads volumes.
        if (!_refreshInProgress)
            _ = LoadSpeakerVolumesAsync();
    }

    private void LoadWakeUiFromSettings()
    {
        WakeEnabledCheckBox.IsChecked = _settings.WakeEnabled;
        WakeTimeBox.Text = MinutesToHhmm(_settings.WakeMinutes);
        WakeDaySu.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Sunday);
        WakeDayMo.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Monday);
        WakeDayTu.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Tuesday);
        WakeDayWe.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Wednesday);
        WakeDayTh.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Thursday);
        WakeDayFr.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Friday);
        WakeDaySa.IsChecked = _settings.WakeIncludesDay(DayOfWeek.Saturday);
        WakeStartVolumeBox.Text = _settings.WakeStartVolume.ToString();
        WakeEndVolumeBox.Text = _settings.WakeEndVolume.ToString();
        WakeStepBox.Text = _settings.WakeVolumeStep.ToString();
        WakeIntervalBox.Text = _settings.WakeStepIntervalMinutes.ToString();
        WakeExpandCheckBox.IsChecked = _settings.WakeExpandToHouse;

        WakeSourceComboBox.Items.Clear();
        WakeSourceComboBox.Items.Add("Shuffle Music Library");
        WakeSourceComboBox.Items.Add("Favorite / playlist");
        WakeSourceComboBox.SelectedIndex =
            string.Equals(_settings.WakeSource, AppSettings.WakeSourceFavorite, StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;
        UpdateWakeFavoriteEnabled();
    }

    private void WakeSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateWakeFavoriteEnabled();

    private void UpdateWakeFavoriteEnabled()
    {
        var fav = WakeSourceComboBox.SelectedIndex == 1;
        WakeFavoriteComboBox.IsEnabled = fav;
    }

    /// <summary>
    /// Full device discovery + favorites + speaker volumes, non-blocking.
    /// Used when Settings opens and for the manual Refresh button.
    /// </summary>
    public void RefreshDevicesInBackground() => _ = RefreshDevicesAsync();

    /// <summary>Legacy name kept for App callers; now runs full discovery.</summary>
    public void RefreshSpeakers() => RefreshDevicesInBackground();

    private async Task RefreshDevicesAsync()
    {
        if (_refreshInProgress)
            return;

        _refreshInProgress = true;
        RefreshButton.IsEnabled = false;
        SetStatus("Discovering Sonos devices…", warn: false);
        try
        {
            var preferred = (RoomComboBox.SelectedItem as SonosGroup)?.CoordinatorRoom
                ?? _settings.ActiveRoom
                ?? _sonos.ActiveRoom;
            await _sonos.RefreshAsync(preferred);
            PopulateRooms();
            await LoadFavoritesAsync();
            await LoadSpeakerVolumesAsync();
            SetStatus($"Found {_sonos.Groups.Count} group(s).", warn: false);
            AppLog.Info($"Settings auto-refresh: {_sonos.Groups.Count} group(s)");
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings refresh discovery failed", ex);
            SetStatus($"Discovery failed: {ex.Message}", warn: true);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _refreshInProgress = false;
        }
    }

    private SpeakerListReloadQueue? _speakerListReloads;

    /// <summary>Reloads the speaker rows; serialized so overlapping callers never duplicate rows.</summary>
    private Task LoadSpeakerVolumesAsync() =>
        (_speakerListReloads ??= new SpeakerListReloadQueue(ReloadSpeakerVolumesCoreAsync)).RequestAsync();

    /// <summary>Refresh volumes: always runs a pass that starts after this call.</summary>
    private Task RefreshSpeakerVolumesForcedAsync() =>
        (_speakerListReloads ??= new SpeakerListReloadQueue(ReloadSpeakerVolumesCoreAsync)).RequestAsync(force: true);

    private async Task ReloadSpeakerVolumesCoreAsync()
    {

        // Topology supplies product / ETH-Wi‑Fi / bond / coordinator icons for the name column.
        try
        {
            if (_sonos.LastTopology is null || _sonos.LastTopology.Members.Count == 0)
                await _sonos.ObserveTopologyAsync("ui").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Topology probe for speaker icons failed", ex);
        }

        IReadOnlyList<SpeakerVolume> volumes;
        try
        {
            volumes = await _sonos.GetSpeakerVolumesAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Speaker volume list load failed", ex);
            return; // Non-fatal: keep the current rows; the user can Refresh once a speaker is reachable.
        }

        // Rows are rebuilt, so the old name-cell references are stale.
        _speakerNameHosts.Clear();
        // Build off-panel, then swap in one synchronous step: no await between clear and add.
        var rows = volumes.Select(BuildSpeakerRow).ToList();
        SpeakerRowsRenderer.Replace(SpeakersPanel, rows);
    }

    private readonly RefreshVolumesClickGuard _refreshVolumesClicks =
        new(TimeSpan.FromMilliseconds(750));

    private async void RefreshVolumesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_refreshVolumesClicks.TryEnter())
            return;
        SetRefreshVolumesBusy(true);
        try
        {
            SetStatus("Reading speaker volumes…", warn: false);
            await RefreshSpeakerVolumesForcedAsync().ConfigureAwait(true);
            SetStatus($"Volumes refreshed ({SpeakersPanel.Children.Count} speaker(s)).", warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Refresh volumes failed", ex);
            SetStatus(ex.Message, warn: true);
        }
        finally
        {
            SetRefreshVolumesBusy(false);
            _refreshVolumesClicks.Exit();
        }
    }

    /// <summary>Disables Refresh volumes and shows "Refreshing…" while a manual refresh runs.</summary>
    private void SetRefreshVolumesBusy(bool busy)
    {
        if (RefreshVolumesButton is null)
            return;
        RefreshVolumesButton.IsEnabled = !busy;
        var sp = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var img = AppIcons.CreateImage(AppIcons.Refresh, 14);
        img.Margin = new Thickness(0, 0, 4, 0);
        sp.Children.Add(img);
        sp.Children.Add(new TextBlock
        {
            Text = busy ? "Refreshing…" : "Refresh volumes",
            VerticalAlignment = VerticalAlignment.Center,
        });
        RefreshVolumesButton.Content = sp;
        RefreshVolumesButton.Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    /// <summary>
    /// Shared name-column width so every volume slider starts on the same vertical line
    /// (icons + longest room name). Tuned for ~3 icons + “Master Bath” / “Sun Room”.
    /// </summary>
    private const double SpeakerNameColumnWidth = 168;

    /// <summary>Tints the selected speaker's name cell so the open panel has an obvious owner.</summary>
    private void ApplySpeakerRowHighlight(string ip)
    {
        if (!_speakerNameHosts.TryGetValue(ip, out var host))
            return;
        host.Background = string.Equals(ip, _selectedSpeakerIp, StringComparison.OrdinalIgnoreCase)
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD5, 0xF5, 0xE3))
            : System.Windows.Media.Brushes.Transparent;
    }

    /// <summary>
    /// Opens the per-speaker panel beside the volume list. Clicking the already
    /// selected room closes it again.
    /// </summary>
    private async Task SelectSpeakerAsync(SpeakerVolume speaker)
    {
        if (string.Equals(_selectedSpeakerIp, speaker.IpAddress, StringComparison.OrdinalIgnoreCase))
        {
            CloseSpeakerDetail();
            return;
        }

        _selectedSpeakerIp = speaker.IpAddress;
        foreach (var ip in _speakerNameHosts.Keys.ToList())
            ApplySpeakerRowHighlight(ip);

        await BuildSpeakerDetailAsync(speaker);
    }

    private void CloseSpeakerDetail()
    {
        _selectedSpeakerIp = null;
        foreach (var ip in _speakerNameHosts.Keys.ToList())
            ApplySpeakerRowHighlight(ip);
        SpeakerDetailPanel.Children.Clear();
        SpeakerDetailBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Builds the detail panel: identity, then EQ read live from the speaker.
    /// Anything else that is per-speaker rather than house-wide belongs here.
    /// </summary>
    private async Task BuildSpeakerDetailAsync(SpeakerVolume speaker)
    {
        var member = FindTopologyMember(speaker.IpAddress, speaker.RoomName);
        SpeakerDetailPanel.Children.Clear();
        SpeakerDetailBox.Visibility = Visibility.Visible;

        // Header: room name + close button
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 2) };
        var close = new System.Windows.Controls.Button
        {
            Content = "✕",
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            FontSize = 11,
            ToolTip = "Close (or click the room name again)",
        };
        close.Click += (_, _) => CloseSpeakerDetail();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock
        {
            Text = speaker.RoomName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        SpeakerDetailPanel.Children.Add(header);

        var subtitle = member is null
            ? speaker.IpAddress
            : $"{(string.IsNullOrWhiteSpace(member.ProductName) ? member.ProductKind : member.ProductName)}"
              + $" · {member.ConnectionLabel ?? "link ?"} · {speaker.IpAddress}"
              + (member.IsCoordinator && !member.Invisible ? "  ★ COORD" : "");
        SpeakerDetailPanel.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = System.Windows.Media.Brushes.DimGray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });

        if (!speaker.Reachable)
        {
            SpeakerDetailPanel.Children.Add(new TextBlock
            {
                Text = "⛔ This speaker is not responding — settings cannot be read or changed.",
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B)),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        var loading = new TextBlock
        {
            Text = "Reading EQ from speaker…",
            FontSize = 11,
            Foreground = System.Windows.Media.Brushes.DimGray,
        };
        SpeakerDetailPanel.Children.Add(loading);

        var eq = await _sonos.GetSpeakerEqAsync(speaker.IpAddress).ConfigureAwait(true);

        // The user may have closed or switched rooms while the read was in flight.
        if (!string.Equals(_selectedSpeakerIp, speaker.IpAddress, StringComparison.OrdinalIgnoreCase))
            return;

        SpeakerDetailPanel.Children.Remove(loading);

        if (eq is null)
        {
            SpeakerDetailPanel.Children.Add(new TextBlock
            {
                Text = "This product does not report EQ settings.",
                FontSize = 11,
                Foreground = System.Windows.Media.Brushes.DimGray,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        SpeakerDetailPanel.Children.Add(BuildEqSlider(
            "Bass", eq.Bass, v => _sonos.SetSpeakerBassAsync(speaker.IpAddress, v)));
        SpeakerDetailPanel.Children.Add(BuildEqSlider(
            "Treble", eq.Treble, v => _sonos.SetSpeakerTrebleAsync(speaker.IpAddress, v)));

        if (eq.Loudness is bool loud)
        {
            var loudness = new System.Windows.Controls.CheckBox
            {
                Content = "Loudness",
                IsChecked = loud,
                Margin = new Thickness(0, 8, 0, 0),
                FontSize = 12,
                ToolTip = "Sonos loudness compensation — boosts bass and treble at low volume.",
            };
            loudness.Checked += async (_, _) => await _sonos.SetSpeakerLoudnessAsync(speaker.IpAddress, true);
            loudness.Unchecked += async (_, _) => await _sonos.SetSpeakerLoudnessAsync(speaker.IpAddress, false);
            SpeakerDetailPanel.Children.Add(loudness);
        }
    }

    /// <summary>One −10…+10 EQ row: label, live value, slider that writes on release.</summary>
    private static UIElement BuildEqSlider(string label, int value, Func<int, Task> commit)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };

        var head = new DockPanel { LastChildFill = false };
        var valueText = new TextBlock
        {
            Text = value > 0 ? $"+{value}" : value.ToString(),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 28,
            TextAlignment = TextAlignment.Right,
        };
        DockPanel.SetDock(valueText, Dock.Right);
        head.Children.Add(valueText);
        head.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        panel.Children.Add(head);

        var slider = new Slider
        {
            Minimum = -10,
            Maximum = 10,
            Value = value,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            SmallChange = 1,
            LargeChange = 2,
        };
        slider.ValueChanged += (_, e) =>
        {
            var v = (int)e.NewValue;
            valueText.Text = v > 0 ? $"+{v}" : v.ToString();
        };
        slider.PreviewMouseLeftButtonUp += async (_, _) => await commit((int)slider.Value);
        slider.LostKeyboardFocus += async (_, _) => await commit((int)slider.Value);
        panel.Children.Add(slider);

        return panel;
    }

    private UIElement BuildSpeakerRow(SpeakerVolume speaker)
    {
        // Name (fixed width, left-aligned) | slider (*) | % | Offset | Mute
        var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(SpeakerNameColumnWidth),
            MinWidth = SpeakerNameColumnWidth,
        });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var member = FindTopologyMember(speaker.IpAddress, speaker.RoomName);
        var iconKeys = member is not null
            ? TopologyMemberIconKeys(member)
            : FallbackSpeakerIconKeys(speaker);

        var label = speaker.Reachable ? speaker.RoomName : $"{speaker.RoomName} (offline)";
        var fg = speaker.Reachable
            ? System.Windows.Media.Brushes.Black
            : System.Windows.Media.Brushes.Gray;
        var weight = member is { IsCoordinator: true, Invisible: false }
            ? FontWeights.SemiBold
            : FontWeights.Normal;

        // Same icon order as Topology chips: product → connection → bond → star
        var name = AppIcons.Row(
            label,
            fontSize: 12,
            foreground: fg,
            weight: weight,
            iconNames: iconKeys.ToArray());
        name.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        name.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Left);
        name.SetValue(FrameworkElement.ToolTipProperty,
            (member is null
                ? $"{speaker.RoomName}\n{speaker.IpAddress}"
                : $"{member.DisplayLabel}\n{(string.IsNullOrWhiteSpace(member.ProductName) ? member.ProductKind : member.ProductName)}"
                  + $" · {member.ConnectionDetail}\n{member.IpAddress}"
                  + (member.IsCoordinator && !member.Invisible ? "\n★ GROUP COORDINATOR" : ""))
            + "\n\nClick for bass / treble and per-speaker settings.");

        // Clicking the room name opens the detail panel for that speaker.
        var nameHost = new Border
        {
            Child = name,
            Cursor = System.Windows.Input.Cursors.Hand,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(-4, 0, 2, 0),
            Background = System.Windows.Media.Brushes.Transparent,
        };
        nameHost.MouseLeftButtonUp += async (_, _) => await SelectSpeakerAsync(speaker);
        _speakerNameHosts[speaker.IpAddress] = nameHost;
        ApplySpeakerRowHighlight(speaker.IpAddress);
        Grid.SetColumn(nameHost, 0);

        var valueLabel = new TextBlock
        {
            Text = $"{speaker.Volume}%",
            MinWidth = 36,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };

        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = speaker.Volume,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = speaker.Reachable,
            Margin = new Thickness(0, 0, 4, 0),
        };
        slider.ValueChanged += (_, e) => valueLabel.Text = $"{(int)e.NewValue}%";
        slider.PreviewMouseLeftButtonUp += async (_, _) => await CommitSpeakerVolumeAsync(speaker.IpAddress, (int)slider.Value);
        slider.LostKeyboardFocus += async (_, _) => await CommitSpeakerVolumeAsync(speaker.IpAddress, (int)slider.Value);
        Grid.SetColumn(slider, 1);

        Grid.SetColumn(valueLabel, 2);

        var currentOffset = _settings.GetVolumeOffset(speaker.RoomName);
        var offsetPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            ToolTip = "Added to house logical level on write (Level all, Wake, volume ±). Example: logical 20 + offset 60 → Port 80%. Slider still shows raw Sonos %. Port is never the primary for ± toasts.",
        };
        offsetPanel.Children.Add(new TextBlock
        {
            Text = "Off",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Foreground = System.Windows.Media.Brushes.DimGray,
            FontSize = 11,
        });
        var offsetBox = new TextBox
        {
            Text = currentOffset == 0 ? "0" : currentOffset.ToString(),
            Width = 40,
            Padding = new Thickness(4, 2, 4, 2),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Right,
            ToolTip = "Volume offset % (−100…+100). 0 = none.",
        };
        offsetBox.LostKeyboardFocus += (_, _) => CommitSpeakerOffset(speaker.RoomName, offsetBox);
        offsetBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitSpeakerOffset(speaker.RoomName, offsetBox);
                e.Handled = true;
            }
        };
        offsetPanel.Children.Add(offsetBox);
        Grid.SetColumn(offsetPanel, 3);

        var muteCheck = new System.Windows.Controls.CheckBox
        {
            Content = "Mute",
            IsChecked = speaker.Muted,
            IsEnabled = speaker.Reachable,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 4, 0),
        };
        muteCheck.Checked += async (_, _) => await _sonos.SetSpeakerMuteAsync(speaker.IpAddress, true);
        muteCheck.Unchecked += async (_, _) => await _sonos.SetSpeakerMuteAsync(speaker.IpAddress, false);
        Grid.SetColumn(muteCheck, 4);

        row.Children.Add(nameHost);
        row.Children.Add(slider);
        row.Children.Add(valueLabel);
        row.Children.Add(offsetPanel);
        row.Children.Add(muteCheck);

        // Same right-click as Topology: Rename / Restart (confirm) / Copy IP.
        var menu = BuildSpeakerContextMenu(speaker.RoomName, speaker.IpAddress);
        row.ContextMenu = menu;
        // Hand cursor + tip on the name so it's discoverable.
        name.SetValue(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand);
        var tip = name.GetValue(FrameworkElement.ToolTipProperty) as string ?? speaker.RoomName;
        name.SetValue(FrameworkElement.ToolTipProperty, tip + "\nRight-click row: Rename / Restart");
        return row;
    }

    private void CommitSpeakerOffset(string roomName, TextBox box)
    {
        if (!int.TryParse(box.Text.Trim(), out var offset))
        {
            box.Text = _settings.GetVolumeOffset(roomName).ToString();
            return;
        }

        offset = Math.Clamp(offset, -100, 100);
        box.Text = offset.ToString();
        if (_settings.GetVolumeOffset(roomName) == offset)
            return;

        _settings.SetVolumeOffset(roomName, offset);
        try
        {
            _store.Save(_settings.EnsureShape());
            AppLog.Info($"Volume offset for '{roomName}' → {offset:+#;-#;0}%");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not save volume offset for '{roomName}'", ex);
        }
    }

    /// <summary>Match Control speaker row to topology for product/connection/bond icons.</summary>
    private HotSonos.Core.Models.SonosTopologyMember? FindTopologyMember(string ip, string roomName)
    {
        var members = _sonos.LastTopology?.Members;
        if (members is null || members.Count == 0)
            return null;

        // Prefer visible member by IP, then room name (skip pure bonded invisibles for volume rows).
        HotSonos.Core.Models.SonosTopologyMember? byIp = null;
        HotSonos.Core.Models.SonosTopologyMember? byRoom = null;
        foreach (var m in members)
        {
            if (!string.IsNullOrWhiteSpace(ip)
                && string.Equals(m.IpAddress, ip, StringComparison.OrdinalIgnoreCase))
            {
                if (!m.Invisible)
                    return m;
                byIp ??= m;
            }
            if (string.Equals(m.RoomName, roomName, StringComparison.OrdinalIgnoreCase) && !m.Invisible)
                byRoom ??= m;
        }

        return byIp ?? byRoom;
    }

    /// <summary>Icon keys matching Topology chips: product → connection → bond → coordinator.</summary>
    private static List<string> TopologyMemberIconKeys(HotSonos.Core.Models.SonosTopologyMember m)
    {
        var keys = new List<string>();
        if (m.IsBondedMate)
            keys.Add(AppIcons.Speaker);
        else
            keys.Add(m.ProductIconKey);
        if (m.ConnectionIconKey is { } ck)
            keys.Add(ck);
        if (m.IsBonded)
            keys.Add(AppIcons.Link);
        if (m.IsCoordinator && !m.Invisible)
            keys.Add(AppIcons.Star);
        return keys;
    }

    private List<string> FallbackSpeakerIconKeys(SpeakerVolume speaker)
    {
        var keys = new List<string> { AppIcons.Speaker };
        // Still show star when this room is a known group coordinator even without full topology.
        if (_sonos.Groups.Any(g =>
                string.Equals(g.CoordinatorRoom, speaker.RoomName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g.CoordinatorIp, speaker.IpAddress, StringComparison.OrdinalIgnoreCase)))
            keys.Add(AppIcons.Star);
        return keys;
    }

    private async Task CommitSpeakerVolumeAsync(string ip, int percent)
    {
        try
        {
            await _sonos.SetSpeakerVolumeAsync(ip, percent);
        }
        catch (Exception ex)
        {
            // Non-fatal; next Refresh will show the true value.
            AppLog.Warn($"Set speaker volume failed ({ip} → {percent}%)", ex);
        }
    }

    private sealed class HouseCoordinatorPick
    {
        public required string Room { get; init; }
        public required string Ip { get; init; }
        public required string Uuid { get; init; }
        public bool IsLeading { get; init; }

        /// <summary>ETH / Wi‑Fi, or null when topology did not report it.</summary>
        public string? Link { get; init; }

        /// <summary>Product short name (Port, One SL, Era 100) when known.</summary>
        public string? Product { get; init; }

        /// <summary>
        /// A coordinator feeds every other speaker, so the link type is the single
        /// most useful thing to see when choosing one — wired beats Wi‑Fi.
        /// </summary>
        public override string ToString()
        {
            var parts = new List<string> { Room };
            if (!string.IsNullOrWhiteSpace(Product))
                parts.Add(Product!);
            if (!string.IsNullOrWhiteSpace(Link))
                parts.Add(Link!);
            parts.Add($"({Ip})");
            var text = string.Join("  ·  ", parts);
            return IsLeading ? text + "  · leading now" : text;
        }
    }

    private void PopulateRooms()
    {
        _suppressRoomChange = true;
        RoomComboBox.Items.Clear();
        WakeRoomComboBox.Items.Clear();
        foreach (var group in _sonos.Groups)
        {
            RoomComboBox.Items.Add(group);
            WakeRoomComboBox.Items.Add(group);
        }

        var active = _settings.ActiveRoom ?? _sonos.ActiveRoom;
        var match = _sonos.Groups.FirstOrDefault(g =>
            string.Equals(g.CoordinatorRoom, active, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            RoomComboBox.SelectedItem = match;
        else if (RoomComboBox.Items.Count > 0)
            RoomComboBox.SelectedIndex = 0;

        var wakeRoom = _settings.WakeRoom ?? active;
        var wakeMatch = _sonos.Groups.FirstOrDefault(g =>
            string.Equals(g.CoordinatorRoom, wakeRoom, StringComparison.OrdinalIgnoreCase));
        if (wakeMatch is not null)
            WakeRoomComboBox.SelectedItem = wakeMatch;
        else if (WakeRoomComboBox.Items.Count > 0)
            WakeRoomComboBox.SelectedIndex = 0;

        PopulateHouseCoordinatorCombo();
        UpdateHouseCoordinatorStatus();
        RefreshControlDailySpeakersUi();

        _suppressRoomChange = false;
    }

    private void PopulateHouseCoordinatorCombo()
    {
        if (HouseCoordinatorComboBox is null)
            return;

        var preferred = _settings.PreferredHouseCoordinatorRoom;
        var items = _sonos.GetCoordinatorCandidates()
            .Select(c =>
            {
                var m = FindTopologyMember(c.Ip, c.Room);
                return new HouseCoordinatorPick
                {
                    Room = c.Room,
                    Ip = c.Ip,
                    Uuid = c.Uuid,
                    IsLeading = c.IsLeading,
                    Link = m?.ConnectionLabel,
                    Product = m?.ProductName,
                };
            })
            .ToList();

        HouseCoordinatorComboBox.Items.Clear();
        foreach (var item in items)
            HouseCoordinatorComboBox.Items.Add(item);

        HouseCoordinatorPick? sel = null;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            sel = items.FirstOrDefault(i =>
                string.Equals(i.Room, preferred, StringComparison.OrdinalIgnoreCase));
        }

        sel ??= items.FirstOrDefault(i => i.IsLeading)
                ?? items.FirstOrDefault(i =>
                    string.Equals(i.Room, _sonos.ActiveRoom, StringComparison.OrdinalIgnoreCase))
                ?? items.FirstOrDefault();

        if (sel is not null)
            HouseCoordinatorComboBox.SelectedItem = sel;
    }

    private void UpdateHouseCoordinatorStatus()
    {
        if (HouseCoordinatorStatusText is null)
            return;

        var leading = _sonos.GetCoordinatorCandidates().FirstOrDefault(c => c.IsLeading);
        var preferred = _settings.PreferredHouseCoordinatorRoom;
        if (!string.IsNullOrWhiteSpace(preferred) && leading.Room is not null)
        {
            var match = string.Equals(preferred, leading.Room, StringComparison.OrdinalIgnoreCase);
            HouseCoordinatorStatusText.Text = match
                ? $"Now: {leading.Room} ({leading.Ip}) — preferred coordinator"
                : $"Now leading: {leading.Room} ({leading.Ip}) · preferred: {preferred} (Apply to switch)";
        }
        else if (leading.Room is not null)
        {
            HouseCoordinatorStatusText.Text =
                $"Now leading: {leading.Room} ({leading.Ip}) — pick preferred + Apply";
        }
        else
        {
            HouseCoordinatorStatusText.Text = "No rooms — Refresh devices.";
        }
    }

    private async void ApplyHouseCoordinator_Click(object sender, RoutedEventArgs e)
    {
        if (HouseCoordinatorComboBox?.SelectedItem is not HouseCoordinatorPick pick)
        {
            MessageBox.Show("Pick a room as preferred coordinator.", "HotSonos",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ApplyHouseCoordinatorButton.IsEnabled = false;
        try
        {
            HouseCoordinatorStatusText.Text = $"Setting preferred coordinator → {pick.Room}…";
            var msg = await _sonos.SetHouseCoordinatorAsync(pick.Room).ConfigureAwait(true);
            _settings.PreferredHouseCoordinatorRoom = pick.Room;
            _settings.ActiveRoom = pick.Room;
            _store.Save(_settings);
            _onRoomChanged(pick.Room);
            PopulateRooms();
            HouseCoordinatorStatusText.Text = msg;
            AppLog.Info(msg);
            if (TopologyMapPanel is not null)
                RefreshTopologyUi(scrollToEnd: false);
            // Result stays on the Control status line + logs — no modal popup.
        }
        catch (Exception ex)
        {
            AppLog.Warn("Set preferred coordinator failed", ex);
            HouseCoordinatorStatusText.Text = $"Failed: {ex.Message}";
            try { RefreshTopologyUi(scrollToEnd: false); } catch { /* ignore */ }
        }
        finally
        {
            ApplyHouseCoordinatorButton.IsEnabled = true;
        }
    }

    private async Task LoadFavoritesAsync()
    {
        IReadOnlyList<string> titles = [];
        try
        {
            var favorites = await _sonos.GetFavoritesAsync();
            titles = favorites.Where(f => f.IsPlayable).Select(f => f.Title).ToList();
        }
        catch (Exception ex)
        {
            // Leave titles empty; the user can Refresh once a room is reachable.
            AppLog.Warn("Favorites load failed", ex);
        }

        _sonosPlayableTitles = titles;

        for (var i = 0; i < _favCombos.Length; i++)
            PopulateSlotCombo(_favCombos[i], titles, _settings.FavoriteSlots[i]);

        PopulateFavoriteCombo(WakeFavoriteComboBox, titles, _settings.WakeFavoriteName);

        RefreshControlPlayList();

        var genreCount = GetPlayGenres().Count;
        if (titles.Count == 0 && _settings.Tags.Count == 0 && genreCount == 0)
            SetStatus("No tags, genres, or Sonos playlists yet. Rescan Library; add tags on Tags tab; Refresh for Sonos favorites.", warn: true);

        RefreshControlShuffleSourceCombo();
    }

    /// <summary>Genres for UI pickers when the option is enabled; empty when disabled.</summary>
    private IReadOnlyList<(string Genre, int Count)> GetPlayGenres()
    {
        if (!_settings.ShowGenresInPlaySources || _library is null)
            return [];
        return _library.ListGenres();
    }

    /// <summary>Slot picker entry: folder, tag, genre, or Sonos favorite/playlist.</summary>
    private sealed record SlotPick(
        string Display,
        string Source,
        string? SonosName,
        string? TagKey,
        string? GenreName = null,
        string? FolderPath = null)
    {
        public override string ToString() => Display;
    }

    private sealed record ControlShufflePick(string Display, string Token)
    {
        public override string ToString() => Display;
    }

    private bool _suppressControlShufflePick;
    private bool _suppressLibrarySearchScopePick;
    private bool _suppressDailySpeakerUi;

    /// <summary>Control tab: All speakers checkbox + expandable per-room list for Daily group.</summary>
    private void RefreshControlDailySpeakersUi()
    {
        if (ControlDailyAllSpeakersCheck is null || ControlDailySpeakersExpander is null
            || ControlDailySpeakersPanel is null)
            return;

        _suppressDailySpeakerUi = true;
        try
        {
            var all = _settings.EnsureShape().DailyGroupAllSpeakers;
            ControlDailyAllSpeakersCheck.IsChecked = all;
            // Expand only when All is unchecked (pick-list mode).
            ControlDailySpeakersExpander.IsExpanded = !all;
            ControlDailySpeakersExpander.Visibility = Visibility.Visible;
            ControlDailySpeakersExpander.IsEnabled = !all;

            ControlDailySpeakersPanel.Children.Clear();
            var rooms = _sonos.GetCoordinatorCandidates()
                .Select(c => c.Room)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Prefer topology visible rooms if candidates are thin (single group).
            if (rooms.Count == 0 && _sonos.LastTopology is { Members: { Count: > 0 } members })
            {
                rooms = members
                    .Where(m => !m.Invisible && !string.IsNullOrWhiteSpace(m.RoomName))
                    .Select(m => m.RoomName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var selected = _settings.DailyGroupRooms
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Seed selection: if empty and not-all, check preferred + active so user has a starting set.
            if (!all && selected.Count == 0)
            {
                var seed = _settings.PreferredHouseCoordinatorRoom
                           ?? _settings.ActiveRoom
                           ?? _sonos.ActiveRoom;
                if (!string.IsNullOrWhiteSpace(seed))
                    selected.Add(seed.Trim());
            }

            var activePreset = !all
                ? _settings.DailySpeakerPresets.FirstOrDefault(p => DailyGroupLogic.SameRooms(p.Rooms, selected))
                : null;

            if (ControlDailySpeakersHint is not null)
            {
                ControlDailySpeakersHint.Text = all
                    ? "All speakers join Daily shuffle / Fresh Start / house regroup."
                    : activePreset is not null
                        ? $"{activePreset.Name} · {selected.Count} room(s) · unchecked rooms leave the Daily group on shuffle."
                        : selected.Count == 0
                            ? "Check at least one room (or turn All speakers back on)."
                            : $"{selected.Count} room(s) selected · unchecked rooms leave the Daily group on shuffle.";
            }

            if (ControlFreshStartHint is not null)
            {
                ControlFreshStartHint.Text = all
                    ? "Re-discover, regroup every speaker, and start a new shuffle."
                    : activePreset is not null
                        ? $"Re-discover, regroup {activePreset.Name} ({selected.Count} rooms), and start a new shuffle."
                        : $"Re-discover, regroup the {selected.Count} checked room(s), and start a new shuffle.";
            }

            if (ControlDailyPresetHost is not null)
            {
                ControlDailyPresetHost.Children.Clear();
                foreach (var preset in _settings.DailySpeakerPresets)
                {
                    var name = preset.Name;
                    var presetBox = new System.Windows.Controls.CheckBox
                    {
                        Content = name,
                        IsChecked = activePreset is not null
                            && string.Equals(activePreset.Name, name, StringComparison.OrdinalIgnoreCase),
                        Margin = new Thickness(0, 2, 14, 2),
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = name,
                        ToolTip = string.Join(", ", preset.Rooms) + "\nRight-click to remove this group.",
                    };
                    var remove = new MenuItem { Header = "Remove group", Tag = name };
                    remove.Click += ControlDailyPresetRemove_Click;
                    presetBox.ContextMenu = new ContextMenu { Items = { remove } };
                    presetBox.Checked += ControlDailyPresetCheck_Changed;
                    presetBox.Unchecked += ControlDailyPresetCheck_Changed;
                    ControlDailyPresetHost.Children.Add(presetBox);
                }
            }

            foreach (var room in rooms)
            {
                var included = all || selected.Contains(room);
                var cb = new System.Windows.Controls.CheckBox
                {
                    Content = room,
                    IsChecked = included,
                    Margin = new Thickness(0, 2, 0, 2),
                    Tag = room,
                    IsEnabled = !all,
                };
                cb.Checked += ControlDailySpeakerRoomCheck_Changed;
                cb.Unchecked += ControlDailySpeakerRoomCheck_Changed;
                ControlDailySpeakersPanel.Children.Add(cb);
            }

            if (rooms.Count == 0 && ControlDailySpeakersHint is not null)
                ControlDailySpeakersHint.Text = "No rooms discovered yet — refresh devices, then re-open Control.";
        }
        finally
        {
            _suppressDailySpeakerUi = false;
        }

        RefreshLiveGrouping();
    }

    /// <summary>Control tab and tray share this: live topology, then the Daily preset, then drift.</summary>
    public void RefreshLiveGrouping()
    {
        if (ControlLiveGroupingText is null)
            return;

        var grouping = GroupingDisplay.From(_sonos, _settings);
        ControlLiveGroupingText.Text = string.IsNullOrWhiteSpace(grouping.Summary)
            ? "Grouped now: discovering…"
            : "Grouped now: " + grouping.Summary;
        var drift = grouping.MatchesDaily == false;
        if (ControlGroupingDriftText is not null)
        {
            ControlGroupingDriftText.Text = drift ? LiveGrouping.DriftMessage : "";
            ControlGroupingDriftText.Visibility = drift ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ControlRegroupButton is not null)
            ControlRegroupButton.Visibility = drift ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ControlRegroup_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(sender, "⏳ Regrouping…", TopologyRegroupAsync);
    }

    private void ControlDailyAllSpeakersCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressDailySpeakerUi || !_loaded || ControlDailyAllSpeakersCheck is null)
            return;

        var all = ControlDailyAllSpeakersCheck.IsChecked == true;
        var model = SnapshotDaily();
        var seed = _settings.PreferredHouseCoordinatorRoom
                   ?? _settings.ActiveRoom
                   ?? _sonos.ActiveRoom;
        DailyGroupLogic.SetAll(model, all, seed);
        StoreDaily(model);

        try { _store.Save(_settings.EnsureShape()); }
        catch (Exception ex) { AppLog.Warn("Save Daily speakers (All) failed", ex); }

        // Expand when not-all; collapse when all.
        if (ControlDailySpeakersExpander is not null)
        {
            ControlDailySpeakersExpander.IsExpanded = !all;
            ControlDailySpeakersExpander.IsEnabled = !all;
        }

        RefreshControlDailySpeakersUi();
    }

    private void ControlDailySpeakersExpander_Expanded(object sender, RoutedEventArgs e)
    {
        // If user expands while All is on, switch to pick mode.
        if (_suppressDailySpeakerUi || !_loaded)
            return;
        if (ControlDailyAllSpeakersCheck?.IsChecked == true)
        {
            ControlDailyAllSpeakersCheck.IsChecked = false;
        }
        else
        {
            RefreshControlDailySpeakersUi();
        }
    }

    private void ControlDailySpeakerRoomCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressDailySpeakerUi || !_loaded)
            return;
        if (_settings.DailyGroupAllSpeakers)
            return;

        PersistDailySpeakerRoomChecksFromUi();
    }

    private void ControlDailySpeakersCheckAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _settings.DailyGroupAllSpeakers)
            return;
        SetAllDailySpeakerRoomChecks(included: true);
    }

    private void ControlDailySpeakersUncheckAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _settings.DailyGroupAllSpeakers)
            return;
        SetAllDailySpeakerRoomChecks(included: false);
    }

    private void SetAllDailySpeakerRoomChecks(bool included)
    {
        if (ControlDailySpeakersPanel is null)
            return;

        _suppressDailySpeakerUi = true;
        try
        {
            foreach (var cb in ControlDailySpeakersPanel.Children.OfType<System.Windows.Controls.CheckBox>())
                cb.IsChecked = included;
        }
        finally
        {
            _suppressDailySpeakerUi = false;
        }

        PersistDailySpeakerRoomChecksFromUi();
    }

    private void PersistDailySpeakerRoomChecksFromUi()
    {
        if (ControlDailySpeakersPanel is null)
            return;

        var selected = ControlDailySpeakersPanel.Children
            .OfType<System.Windows.Controls.CheckBox>()
            .Where(c => c.IsChecked == true && c.Tag is string)
            .Select(c => (string)c.Tag!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _settings.DailyGroupRooms = selected;

        try { _store.Save(_settings.EnsureShape()); }
        catch (Exception ex) { AppLog.Warn("Save Daily speaker list failed", ex); }

        if (ControlDailySpeakersHint is not null)
        {
            ControlDailySpeakersHint.Text = selected.Count == 0
                ? "Check at least one room (or turn All speakers back on)."
                : $"{selected.Count} room(s) selected · unchecked rooms leave the Daily group on shuffle.";
        }

        RefreshControlDailySpeakersUi();
    }

    private void ControlDailyPresetSave_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded || ControlDailyPresetNameBox is null)
            return;

        var name = ControlDailyPresetNameBox.Text.Trim();
        if (name.Length == 0)
        {
            SetStatus("Type a name for the speaker group.", warn: true);
            return;
        }

        var rooms = CheckedDailySpeakerRooms();
        var model = SnapshotDaily();
        var error = DailyGroupLogic.SavePreset(model, name, rooms);
        if (error is not null)
        {
            SetStatus(error, warn: true);
            return;
        }

        StoreDaily(model);

        try { _store.Save(_settings.EnsureShape()); }
        catch (Exception ex) { AppLog.Warn("Save Daily speaker group failed", ex); }

        ControlDailyPresetNameBox.Clear();
        AppLog.Info($"Daily speaker group saved: {name} ({rooms.Count} rooms)");
        SetStatus($"Saved group {name} ({rooms.Count} rooms). It is on the All speakers line.", warn: false);
        RefreshControlDailySpeakersUi();
    }

    private void ControlDailyPresetCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressDailySpeakerUi || !_loaded)
            return;
        if (sender is not System.Windows.Controls.CheckBox box || box.Tag is not string name)
            return;

        var model = SnapshotDaily();
        var presetError = DailyGroupLogic.SelectPreset(model, name, box.IsChecked == true);
        if (presetError is not null)
        {
            SetStatus(presetError, warn: true);
            RefreshControlDailySpeakersUi();
            return;
        }

        StoreDaily(model);
        if (box.IsChecked != true)
        {
            try { _store.Save(_settings.EnsureShape()); }
            catch (Exception ex) { AppLog.Warn("Save Daily speakers (preset off) failed", ex); }
            AppLog.Info($"Daily speaker group off: {name} — All speakers");
            RefreshControlDailySpeakersUi();
            return;
        }
        try { _store.Save(_settings.EnsureShape()); }
        catch (Exception ex) { AppLog.Warn("Save Daily speaker group pick failed", ex); }
        AppLog.Info($"Daily speaker group on: {name} ({string.Join(", ", model.Rooms)})");
        SetStatus($"Daily group: {name} ({model.Rooms.Count} rooms). Next shuffle uses these rooms.", warn: false);
        RefreshControlDailySpeakersUi();
    }

    private void ControlDailyPresetRemove_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded || sender is not MenuItem item || item.Tag is not string name)
            return;

        var removeModel = SnapshotDaily();
        var removeError = DailyGroupLogic.RemovePreset(removeModel, name);
        if (removeError is not null)
        {
            SetStatus(removeError, warn: true);
            return;
        }

        StoreDaily(removeModel);
        try { _store.Save(_settings.EnsureShape()); }
        catch (Exception ex) { AppLog.Warn("Remove Daily speaker group failed", ex); }
        AppLog.Info($"Daily speaker group removed: {name}");
        SetStatus($"Removed group {name}.", warn: false);
        RefreshControlDailySpeakersUi();
    }

    private List<string> CheckedDailySpeakerRooms()
    {
        if (ControlDailySpeakersPanel is null)
            return [];

        return ControlDailySpeakersPanel.Children
            .OfType<System.Windows.Controls.CheckBox>()
            .Where(c => c.IsChecked == true && c.Tag is string)
            .Select(c => ((string)c.Tag!).Trim())
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private DailyGroupModel SnapshotDaily() => new()
    {
        AllSpeakers = _settings.DailyGroupAllSpeakers,
        Rooms = _settings.DailyGroupRooms?.ToList() ?? [],
        Presets = (_settings.DailySpeakerPresets ?? [])
            .Select(p => new DailyPresetModel { Name = p.Name, Rooms = p.Rooms?.ToList() ?? [] })
            .ToList(),
    };

    private void StoreDaily(DailyGroupModel model)
    {
        _settings.DailyGroupAllSpeakers = model.AllSpeakers;
        _settings.DailyGroupRooms = model.Rooms.ToList();
        _settings.DailySpeakerPresets = model.Presets
            .Select(p => new DailySpeakerPreset { Name = p.Name, Rooms = p.Rooms.ToList() })
            .ToList();
    }

    private void RefreshControlShuffleSourceCombo()
    {
        if (ControlShuffleSourceCombo is null)
            return;

        var want = (_settings.ControlShuffleSource ?? AppSettings.ControlShuffleAll).Trim();
        FillShuffleSourceCombo(ControlShuffleSourceCombo, want, ref _suppressControlShufflePick);
    }

    private void RefreshLibrarySearchScopeCombo()
    {
        if (LibrarySearchScopeCombo is null)
            return;

        // Keep prior Library selection when refreshing list; default All.
        var want = LibrarySearchScopeCombo.SelectedItem is ControlShufflePick cur
            ? cur.Token
            : AppSettings.ControlShuffleAll;
        FillShuffleSourceCombo(LibrarySearchScopeCombo, want, ref _suppressLibrarySearchScopePick);
    }

    /// <summary>
    /// Shared All / folder / tag / genre list used by Control shuffle From and Library search From.
    /// </summary>
    private void FillShuffleSourceCombo(ComboBox combo, string wantToken, ref bool suppressFlag)
    {
        suppressFlag = true;
        try
        {
            var want = string.IsNullOrWhiteSpace(wantToken)
                ? AppSettings.ControlShuffleAll
                : wantToken.Trim();
            combo.Items.Clear();
            combo.Items.Add(new ControlShufflePick("All · Daily mix", AppSettings.ControlShuffleAll));

            foreach (var folder in _settings.EnsureShape().SonosLibraryRoots)
            {
                var name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(name)) name = folder;
                var count = _library?.CountTracksUnderFolder(folder) ?? 0;
                combo.Items.Add(new ControlShufflePick(
                    count > 0 ? $"Folder · {name} ({count})" : $"Folder · {name}",
                    AppSettings.FolderShuffleToken(folder)));
            }

            foreach (var t in _settings.EnsureShape().Tags)
            {
                var count = _library?.GetTracksWithTag(t.Key).Count ?? 0;
                combo.Items.Add(new ControlShufflePick(
                    count > 0 ? $"Tag · {t.Label} ({count})" : $"Tag · {t.Label}",
                    $"tag:{t.Key}"));
            }

            foreach (var (genre, count) in GetPlayGenres())
            {
                combo.Items.Add(new ControlShufflePick(
                    $"Genre · {genre} ({count})",
                    $"genre:{genre}"));
            }

            object? select = combo.Items.OfType<ControlShufflePick>()
                .FirstOrDefault(p => string.Equals(p.Token, want, StringComparison.OrdinalIgnoreCase));

            if (select is null && AppSettings.TryParseFolderShuffleToken(want, out var folderPath))
            {
                var name = System.IO.Path.GetFileName(folderPath.TrimEnd('\\', '/'));
                select = new ControlShufflePick($"Folder · {name}", want);
                combo.Items.Add(select);
            }
            else if (select is null && want.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            {
                var key = want["tag:".Length..].Trim();
                var label = _settings.FindTag(key)?.Label ?? key;
                select = new ControlShufflePick($"Tag · {label}", want);
                combo.Items.Add(select);
            }
            else if (select is null && want.StartsWith("genre:", StringComparison.OrdinalIgnoreCase))
            {
                var name = want["genre:".Length..].Trim();
                select = new ControlShufflePick($"Genre · {name}", want);
                combo.Items.Add(select);
            }

            combo.SelectedItem = select ?? (combo.Items.Count > 0 ? combo.Items[0] : null);
        }
        finally
        {
            suppressFlag = false;
        }
    }

    private void ControlShuffleSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressControlShufflePick || !_loaded)
            return;
        if (ControlShuffleSourceCombo.SelectedItem is not ControlShufflePick pick)
            return;

        _settings.ControlShuffleSource = pick.Token;
        try { _store.Save(_settings); }
        catch (Exception ex) { AppLog.Warn("Save ControlShuffleSource failed", ex); }
    }

    private void LibrarySearchScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLibrarySearchScopePick || !_loaded)
            return;
        // Re-run current Go/Browse intent so From changes take effect immediately.
        if (_libraryRows is not null)
            RunLibrarySearch(LibrarySearchBox?.Text, browse: string.IsNullOrWhiteSpace(LibrarySearchBox?.Text));
    }

    /// <summary>Library From combo token (defaults to Daily mix / all).</summary>
    private string ResolveLibrarySearchScopeToken()
    {
        if (LibrarySearchScopeCombo?.SelectedValue is string sv && !string.IsNullOrWhiteSpace(sv))
            return sv.Trim();
        if (LibrarySearchScopeCombo?.SelectedItem is ControlShufflePick pick)
            return pick.Token;
        return AppSettings.ControlShuffleAll;
    }

    private void PopulateSlotCombo(ComboBox combo, IReadOnlyList<string> sonosTitles, FavoriteSlot bound)
    {
        combo.Items.Clear();
        combo.Items.Add(new SlotPick(NoneLabel, FavoriteSlot.SourceSonos, null, null));

        foreach (var folder in _settings.EnsureShape().SonosLibraryRoots)
        {
            var name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(name)) name = folder;
            var count = _library?.CountTracksUnderFolder(folder) ?? 0;
            combo.Items.Add(new SlotPick(
                count > 0 ? $"Folder · {name} ({count})" : $"Folder · {name}",
                FavoriteSlot.SourceFolder,
                null,
                null,
                FolderPath: folder));
        }

        foreach (var t in _settings.EnsureShape().Tags)
            combo.Items.Add(new SlotPick($"Tag · {t.Label}", FavoriteSlot.SourceTag, null, t.Key));

        foreach (var (genre, count) in GetPlayGenres())
        {
            combo.Items.Add(new SlotPick(
                $"Genre · {genre} ({count})",
                FavoriteSlot.SourceGenre,
                null,
                null,
                genre));
        }

        foreach (var title in sonosTitles)
            combo.Items.Add(new SlotPick($"Sonos · {title}", FavoriteSlot.SourceSonos, title, null));

        object? select = combo.Items[0];
        if (bound.IsFolder)
        {
            select = combo.Items.OfType<SlotPick>()
                .FirstOrDefault(p => p.Source == FavoriteSlot.SourceFolder
                    && string.Equals(p.FolderPath, bound.FolderPath, StringComparison.OrdinalIgnoreCase))
                ?? select;
            if (select == combo.Items[0] && !string.IsNullOrWhiteSpace(bound.FolderPath))
            {
                var name = System.IO.Path.GetFileName(bound.FolderPath.TrimEnd('\\', '/'));
                var orphan = new SlotPick(
                    $"Folder · {name}",
                    FavoriteSlot.SourceFolder,
                    null,
                    null,
                    FolderPath: bound.FolderPath);
                combo.Items.Insert(1, orphan);
                select = orphan;
            }
        }
        else if (bound.IsTag)
        {
            select = combo.Items.OfType<SlotPick>()
                .FirstOrDefault(p => p.Source == FavoriteSlot.SourceTag
                    && string.Equals(p.TagKey, bound.TagKey, StringComparison.OrdinalIgnoreCase))
                ?? select;
        }
        else if (bound.IsGenre)
        {
            select = combo.Items.OfType<SlotPick>()
                .FirstOrDefault(p => p.Source == FavoriteSlot.SourceGenre
                    && string.Equals(p.GenreName, bound.GenreName, StringComparison.OrdinalIgnoreCase))
                ?? select;
            if (select == combo.Items[0] && !string.IsNullOrWhiteSpace(bound.GenreName))
            {
                var orphan = new SlotPick(
                    $"Genre · {bound.GenreName}",
                    FavoriteSlot.SourceGenre,
                    null,
                    null,
                    bound.GenreName);
                combo.Items.Insert(1, orphan);
                select = orphan;
            }
        }
        else if (bound.IsSonos)
        {
            select = combo.Items.OfType<SlotPick>()
                .FirstOrDefault(p => p.Source == FavoriteSlot.SourceSonos
                    && string.Equals(p.SonosName, bound.FavoriteName, StringComparison.OrdinalIgnoreCase))
                ?? select;
        }

        combo.SelectedItem = select;
    }

    /// <summary>Fill Play-tab folders, tags, and genres, plus Control-tab Sonos and Spotify.</summary>
    private void RefreshControlPlayList()
    {
        if (ControlFolderList is null)
            return;

        var settings = _settings.EnsureShape();
        var genres = GetPlayGenres();
        var showGenres = settings.ShowGenresInPlaySources;
        if (LibraryPlayColumns is not null && LibraryPlayColumns.ColumnDefinitions.Count > 2)
        {
            LibraryPlayColumns.ColumnDefinitions[2].Width = showGenres
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
        }

        if (ControlGenreColumn is not null)
            ControlGenreColumn.Visibility = showGenres ? Visibility.Visible : Visibility.Collapsed;

        var folders = new List<ControlPlayRow>();
        foreach (var folder in settings.SonosLibraryRoots)
        {
            var name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(name)) name = folder;
            var count = _library?.CountTracksUnderFolder(folder) ?? 0;
            folders.Add(new ControlPlayRow(
                Kind: ControlPlayKind.Folder,
                KindLabel: "Folder",
                Title: name,
                Detail: count == 0
                    ? "No tracks in cache — Rescan library after Discover"
                    : $"{count} track(s) · folder shuffle · stays in folder for top-up",
                Payload: folder));
        }

        var tags = new List<ControlPlayRow>();
        foreach (var t in settings.Tags)
        {
            var count = _library?.GetTracksWithTag(t.Key).Count ?? 0;
            tags.Add(new ControlPlayRow(
                Kind: ControlPlayKind.Tag,
                KindLabel: "Tag",
                Title: t.Label,
                Detail: count == 0
                    ? "No tracks tagged yet — tag music in Library / Quick tag"
                    : $"{count} track(s) · shuffled play · library top-up if enabled",
                Payload: t.Key));
        }

        var genreRows = new List<ControlPlayRow>();
        foreach (var (genre, count) in genres)
        {
            genreRows.Add(new ControlPlayRow(
                Kind: ControlPlayKind.Genre,
                KindLabel: "Genre",
                Title: genre,
                Detail: $"{count} track(s) · shuffled play · library top-up if enabled",
                Payload: genre));
        }

        var sonosRows = _sonosPlayableTitles.Select(title => new ControlPlayRow(
            Kind: ControlPlayKind.Sonos,
            KindLabel: "Sonos",
            Title: title,
            Detail: "Sonos favorite or playlist",
            Payload: title)).ToList();

        var spotifyRows = settings.SavedSpotifyLinks.Select(link => new ControlPlayRow(
            Kind: ControlPlayKind.Spotify,
            KindLabel: "Spotify",
            Title: link.Name,
            Detail: $"{link.Reference} · switches the group off the library queue",
            Payload: link.Reference)).ToList();

        ControlFolderList.ItemsSource = folders;
        ControlTagList.ItemsSource = tags;
        if (ControlGenreList is not null)
            ControlGenreList.ItemsSource = genreRows;
        if (ControlSonosList is not null)
            ControlSonosList.ItemsSource = sonosRows;
        if (ControlSonosEmpty is not null)
            ControlSonosEmpty.Visibility = sonosRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ControlSpotifyList is not null)
            ControlSpotifyList.ItemsSource = spotifyRows;

        var genreBit = showGenres ? $" · {genreRows.Count} genre(s)" : " · genres hidden";
        if (LibraryPlayStatus is not null)
            LibraryPlayStatus.Text = $"{folders.Count} folder(s) · {tags.Count} tag(s){genreBit}";
        if (ControlPlayListStatus is not null)
            ControlPlayListStatus.Text = $"{sonosRows.Count} Sonos · {spotifyRows.Count} Spotify";
    }

    private void ShowPlayStatus(ControlPlayKind kind, string text)
    {
        var library = kind is ControlPlayKind.Folder or ControlPlayKind.Tag or ControlPlayKind.Genre;
        var target = library ? LibraryPlayStatus : ControlPlayListStatus;
        if (target is not null)
            target.Text = text;
    }

    private async void ControlPlayListRefresh_Click(object sender, RoutedEventArgs e)
    {
        var btn = ControlSonosRefreshButton ?? sender as System.Windows.Controls.Button;
        var prev = btn?.Content;
        if (btn is not null)
        {
            btn.IsEnabled = false;
            btn.Content = "…";
        }

        ControlPlayListStatus.Text = "Loading Sonos favorites…";
        ControlPlayListStatus.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x46));
        SetStatus("Refreshing Sonos favorites…", warn: false);

        try
        {
            RefreshControlShuffleSourceCombo();
            RefreshControlPlayList();
            await LoadFavoritesAsync().ConfigureAwait(true);
            ControlPlayListStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x46));
            SetStatus(ControlPlayListStatus.Text, warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Control play list refresh failed", ex);
            ControlPlayListStatus.Text = $"Refresh failed: {ex.Message}";
            ControlPlayListStatus.Foreground = System.Windows.Media.Brushes.IndianRed;
            SetStatus(ex.Message, warn: true);
        }
        finally
        {
            if (btn is not null)
            {
                btn.IsEnabled = true;
                btn.Content = prev ?? "Refresh";
            }
        }
    }

    private void ControlPlayItem_Click(object sender, RoutedEventArgs e)
    {
        if (_controlPlayBusy)
            return;
        if (sender is not FrameworkElement { Tag: ControlPlayRow row })
            return;

        _controlPlayBusy = true;
        ShowPlayStatus(row.Kind, $"Starting “{row.Title}”…");
        SetStatus($"Playing “{row.Title}”…", warn: false);

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                string toast;
                if (row.Kind is ControlPlayKind.Folder or ControlPlayKind.Tag or ControlPlayKind.Genre)
                {
                    if (_library is null)
                    {
                        SetStatus("Library service not available.", warn: true);
                        ShowPlayStatus(row.Kind, "Library not available.");
                        return;
                    }

                    toast = row.Kind switch
                    {
                        ControlPlayKind.Folder => await _sonos.PlayLibraryFolderAsync(_library, row.Payload, shuffle: true),
                        ControlPlayKind.Tag => await _sonos.PlayTaggedTracksAsync(_library, row.Payload, shuffle: true),
                        _ => await _sonos.PlayGenreTracksAsync(_library, row.Payload, shuffle: true),
                    };
                }
                else if (row.Kind == ControlPlayKind.Spotify)
                {
                    toast = await _sonos.PlaySpotifyAsync(row.Payload);
                }
                else
                {
                    toast = await _sonos.PlaySonosFavoriteByNameAsync(row.Payload);
                }

                ShowPlayStatus(row.Kind, toast);
                SetStatus(toast, warn: false);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Control play failed", ex);
                ShowPlayStatus(row.Kind, ex.Message);
                SetStatus(ex.Message, warn: true);
            }
            finally
            {
                _controlPlayBusy = false;
            }
        }), DispatcherPriority.Background);
    }

    /// <summary>Save the name and link boxes. Returns the canonical id, or null when the boxes are not a link.</summary>
    private string? RememberSpotifyFromBoxes(out string? error)
    {
        error = null;
        var reference = ControlSpotifyLinkBox?.Text?.Trim() ?? "";
        if (reference.Length == 0)
        {
            error = "Paste a Spotify link first.";
            return null;
        }

        if (!SpotifyItem.TryParse(reference, out var item) || item is null)
        {
            error = "That is not a Spotify playlist, album, show, or track link.";
            return null;
        }

        var settings = _settings.EnsureShape();
        var existing = settings.SavedSpotifyLinks.FirstOrDefault(s =>
            string.Equals(s.Reference, item.Canonical, StringComparison.OrdinalIgnoreCase));
        var name = ControlSpotifyNameBox?.Text?.Trim() ?? "";
        if (name.Length == 0)
            name = string.IsNullOrWhiteSpace(existing?.Name)
                ? SavedSpotifyLink.DefaultName(item)
                : existing!.Name;

        if (existing is null)
        {
            settings.SavedSpotifyLinks.Add(new SavedSpotifyLink
            {
                Name = name,
                Reference = item.Canonical,
            });
        }
        else
        {
            existing.Name = name;
            existing.Reference = item.Canonical;
        }

        _store.Save(settings.EnsureShape());
        if (ControlSpotifyNameBox is not null)
            ControlSpotifyNameBox.Text = "";
        if (ControlSpotifyLinkBox is not null)
            ControlSpotifyLinkBox.Text = "";
        RefreshControlPlayList();
        return item.Canonical;
    }

    private void ControlSpotifyRemember_Click(object sender, RoutedEventArgs e)
    {
        var canonical = RememberSpotifyFromBoxes(out var error);
        if (canonical is null)
        {
            SetStatus(error ?? "Paste a Spotify link first.", warn: true);
            ControlPlayListStatus.Text = error;
            return;
        }

        var saved = _settings.FindSavedSpotify(canonical);
        var label = saved?.Name ?? canonical;
        SetStatus($"Saved Spotify · {label}", warn: false);
        ControlPlayListStatus.Text = $"Saved Spotify · {label}";
    }

    private async void ControlSpotifyPlayLink_Click(object sender, RoutedEventArgs e)
    {
        var canonical = RememberSpotifyFromBoxes(out var error);
        if (canonical is null)
        {
            SetStatus(error ?? "Paste a Spotify link first.", warn: true);
            ControlPlayListStatus.Text = error;
            return;
        }

        try
        {
            SetStatus("Playing Spotify…", warn: false);
            var toast = await _sonos.PlaySpotifyAsync(canonical).ConfigureAwait(true);
            ControlPlayListStatus.Text = toast;
            SetStatus(toast, warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Spotify play link failed", ex);
            ControlPlayListStatus.Text = ex.Message;
            SetStatus(ex.Message, warn: true);
        }
    }

    private void ControlSpotifyName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box || box.DataContext is not ControlPlayRow row)
            return;

        var saved = _settings.SavedSpotifyLinks.FirstOrDefault(s =>
            string.Equals(s.Reference, row.Payload, StringComparison.OrdinalIgnoreCase));
        if (saved is null)
            return;

        var name = box.Text.Trim();
        if (name.Length == 0)
        {
            box.Text = saved.Name;
            return;
        }

        if (string.Equals(saved.Name, name, StringComparison.Ordinal))
            return;

        saved.Name = name;
        _store.Save(_settings.EnsureShape());
        SetStatus($"Renamed Spotify link to {name}.", warn: false);
    }

    private void ControlSpotifyRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ControlPlayRow row })
            return;

        _settings.SavedSpotifyLinks.RemoveAll(s =>
            string.Equals(s.Reference, row.Payload, StringComparison.OrdinalIgnoreCase));
        _store.Save(_settings.EnsureShape());
        RefreshControlPlayList();
        SetStatus("Removed saved Spotify link.", warn: false);
    }

    private enum ControlPlayKind
    {
        Folder,
        Tag,
        Genre,
        Sonos,
        Spotify,
    }

    private sealed record ControlPlayRow(
        ControlPlayKind Kind,
        string KindLabel,
        string Title,
        string Detail,
        string Payload);

    private static void PopulateFavoriteCombo(ComboBox combo, IReadOnlyList<string> titles, string? selected)
    {
        combo.Items.Clear();
        combo.Items.Add(NoneLabel);
        foreach (var title in titles)
            combo.Items.Add(title);

        combo.SelectedItem = !string.IsNullOrWhiteSpace(selected) && titles.Contains(selected)
            ? selected
            : NoneLabel;
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) =>
        RefreshDevicesInBackground();

    private async void RoomComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRoomChange || RoomComboBox.SelectedItem is not SonosGroup group)
            return;

        _sonos.SetActiveRoom(group.CoordinatorRoom);
        _onRoomChanged(group.CoordinatorRoom);
        await LoadFavoritesAsync();
    }

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
            box.SelectAll();
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not TextBox box || !_boxToConfig.TryGetValue(box, out var cfg))
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            ResetConfig(cfg);
            box.Text = "";
            return;
        }

        if (IsModifierKey(key))
            return; // wait for a non-modifier key

        var candidate = new HotkeyConfig
        {
            Control = (Keyboard.Modifiers & ModifierKeys.Control) != 0,
            Alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0,
            Shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
            Win = (Keyboard.Modifiers & ModifierKeys.Windows) != 0,
            Key = key.ToString(),
        };

        var conflict = HotkeyDuplicateChecker.FindConflict(CurrentHotkeySlots(), SlotIdForBox(box, cfg), candidate);
        if (conflict is not null)
        {
            // Keep the previous chord in this box.
            box.Text = cfg.IsSet ? cfg.ToString() : "";
            SetStatus(HotkeyDuplicateChecker.CaptureMessage(candidate, conflict), warn: true);
            return;
        }

        cfg.Control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        cfg.Alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        cfg.Shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        cfg.Win = (Keyboard.Modifiers & ModifierKeys.Windows) != 0;
        cfg.Key = key.ToString();
        box.Text = cfg.ToString();
    }

    /// <summary>Every hotkey slot as currently edited in this window (working copies + per-layout hotkeys).</summary>
    private List<HotkeySlot> CurrentHotkeySlots()
    {
        var slots = new List<HotkeySlot>
        {
            new("shuffle", "Shuffle library", _shuffle),
            new("freshStart", "Restart fresh", _freshStart),
            new("playPause", "Play / Pause", _playPause),
            new("next", "Next track", _next),
            new("previous", "Previous track", _previous),
            new("deleteTrack", "Delete playing track", _deleteTrack),
            new("volumeUp", "Volume up", _volumeUp),
            new("volumeDown", "Volume down", _volumeDown),
            new("mute", "Mute", _mute),
            new("levelVolumes", "Level volumes", _levelVolumes),
            new("quickTag", "Quick tag", _quickTag),
            new("quickPlay", "Quick play", _quickPlay),
            new("failureDiagnostic", "Failure diagnostic", _failureDiagnostic),
            new("cycleLayouts", "Cycle layouts", _cycleLayouts),
        };

        for (var i = 0; i < _favHotkeys.Length; i++)
            slots.Add(new HotkeySlot($"fav:{i}", $"Slot {i + 1}", _favHotkeys[i]));

        var settings = _settings.EnsureShape();
        foreach (var (id, hotkey) in settings.LayoutHotkeys)
        {
            var layout = settings.SpeakerLayouts.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
            var name = string.IsNullOrWhiteSpace(layout?.Name) ? id : layout!.Name;
            slots.Add(new HotkeySlot(HotkeySlots.LayoutSlotId(id), $"Layout: {name}", hotkey ?? new HotkeyConfig()));
        }

        return slots;
    }

    /// <summary>Stable slot id for the hotkey box being edited, or null when unknown.</summary>
    private string? SlotIdForBox(TextBox box, HotkeyConfig cfg)
    {
        if (ReferenceEquals(box, ControlLayoutHotkeyBox))
        {
            foreach (var (id, hotkey) in _settings.EnsureShape().LayoutHotkeys)
            {
                if (ReferenceEquals(hotkey, cfg))
                    return HotkeySlots.LayoutSlotId(id);
            }
            return null;
        }

        if (ReferenceEquals(box, ShuffleHotkeyBox)) return "shuffle";
        if (ReferenceEquals(box, FreshStartHotkeyBox)) return "freshStart";
        if (ReferenceEquals(box, PlayPauseHotkeyBox)) return "playPause";
        if (ReferenceEquals(box, NextHotkeyBox)) return "next";
        if (ReferenceEquals(box, PreviousHotkeyBox)) return "previous";
        if (ReferenceEquals(box, DeleteTrackHotkeyBox)) return "deleteTrack";
        if (ReferenceEquals(box, VolumeUpHotkeyBox)) return "volumeUp";
        if (ReferenceEquals(box, VolumeDownHotkeyBox)) return "volumeDown";
        if (ReferenceEquals(box, MuteHotkeyBox)) return "mute";
        if (ReferenceEquals(box, LevelVolumesHotkeyBox)) return "levelVolumes";
        if (ReferenceEquals(box, QuickTagHotkeyBox)) return "quickTag";
        if (ReferenceEquals(box, QuickPlayHotkeyBox)) return "quickPlay";
        if (ReferenceEquals(box, FailureDiagnosticHotkeyBox)) return "failureDiagnostic";
        if (ReferenceEquals(box, CycleLayoutsHotkeyBox)) return "cycleLayouts";
        for (var i = 0; i < _favHotkeys.Length; i++)
        {
            if (ReferenceEquals(cfg, _favHotkeys[i]))
                return $"fav:{i}";
        }
        return null;
    }

    /// <summary>Duplicate pairs among the hotkeys as currently edited, or null when there are none.</summary>
    private string? HotkeyDuplicateError()
    {
        var duplicates = HotkeyDuplicateChecker.FindDuplicates(CurrentHotkeySlots());
        return duplicates.Count == 0 ? null : HotkeyDuplicateChecker.SaveMessage(duplicates);
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && _byTag.TryGetValue(tag, out var entry))
        {
            ResetConfig(entry.Config);
            entry.Box.Text = "";
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (HotkeyDuplicateError() is { } duplicateError)
        {
            SetStatus(duplicateError, warn: true);
            return;
        }

        if (!CommitAndPersist(out var error, out var failures))
        {
            SetStatus(error!, warn: true);
            return;
        }

        if (failures.Count > 0)
        {
            SetStatus($"Saved, but these hotkeys are in use elsewhere: {string.Join(", ", failures)}", warn: true);
        }
        else
        {
            SetStatus("Saved. Hotkeys are active.", warn: false);
        }

        // Genre visibility / shuffle picker may have changed.
        RefreshControlShuffleSourceCombo();
        RefreshControlPlayList();
        _ = LoadFavoritesAsync();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e)
    {
        // Apply working hotkeys/checkboxes the same way as Save so Hide does not drop edits.
        if (HotkeyDuplicateError() is { } duplicateError)
        {
            SetStatus(duplicateError, warn: true);
            return;
        }

        if (!CommitAndPersist(out var error, out _))
            SetStatus(error!, warn: true);

        HideToTrayRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Copies UI working state into <see cref="_settings"/>, writes JSON, and re-registers hotkeys.
    /// </summary>
    private bool CommitAndPersist(out string? error, out IReadOnlyList<HotsonosAction> failures)
    {
        error = null;
        failures = [];
        CaptureWindowGeometry();
        CommitWorkingValuesToSettings();

        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            error = $"Could not save settings: {ex.Message}";
            return false;
        }

        failures = _applyBindings();
        _sonos.ApplyGenaEnabled(_settings.GenaEnabled);
        RefreshRemoteEndpointText();
        _onRemoteSettingsChanged?.Invoke();
        SettingsSaved?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void RefreshRemoteEndpointText()
    {
        var live = _remoteEndpoint();
        RemoteEndpointText.Text = string.IsNullOrWhiteSpace(live)
            ? $"URL: http://<this-pc>:{_settings.RemotePort}  ·  not listening yet"
            : $"URL: {live}";
    }

    private void RemoteRegeneratePin_Click(object sender, RoutedEventArgs e) =>
        RegenerateRemotePin();

    private PhonePairingWindow? _phoneWindow;

    private void PhoneButton_Click(object sender, RoutedEventArgs e) => ShowPhonePairing();

    public void ShowPhonePairing()
    {
        if (_phoneWindow is { IsVisible: true })
        {
            _phoneWindow.Refresh();
            _phoneWindow.Activate();
            return;
        }

        _phoneWindow = new PhonePairingWindow(_settings, _remoteEndpoint, RegenerateRemotePin, PromptRemoteFirewall, ChangePairingPassword);
        _phoneWindow.Owner = this;
        _phoneWindow.Closed += (_, _) => _phoneWindow = null;
        _phoneWindow.Show();
    }

    /// <summary>Push phone-edited settings into the open form so Save does not write the old boxes back.</summary>
    public void RefreshFromSharedSettings()
    {
        if (!_loaded)
            return;

        _suppressKeepHouseGroupedToggle = true;
        try
        {
            if (KeepHouseGroupedCheck is not null)
                KeepHouseGroupedCheck.IsChecked = _settings.KeepHouseGrouped;
            VolumeStepBox.Text = _settings.VolumeStep.ToString();
            LevelPercentBox.Text = _settings.LevelVolumePercent.ToString();
            NightlyResetCheckBox.IsChecked = _settings.NightlyResetEnabled;
            NightlyResetTimeBox.Text = MinutesToHhmm(_settings.NightlyResetMinutes);
            NightlyResetReshuffleCheckBox.IsChecked = _settings.NightlyResetReshuffle;
            GenaEnabledCheckBox.IsChecked = _settings.GenaEnabled;
            SpeakerOfflineNotificationsCheckBox.IsChecked = _settings.ShowSpeakerOfflineNotifications;
            ShuffleQueueTracksBox.Text = _settings.ShuffleQueueTracks.ToString();
            ShuffleTopUpTracksBox.Text = _settings.ShuffleTopUpTracks.ToString();
            ShuffleHistoryDaysBox.Text = _settings.ShuffleHistoryDays.ToString();
            ShuffleTopUpRemainingBox.Text = _settings.ShuffleTopUpWhenRemaining.ToString();
            ShuffleExcludePlayedCheckBox.IsChecked = _settings.ShuffleExcludePlayed;
            ShuffleAutoTopUpCheckBox.IsChecked = _settings.ShuffleAutoTopUp;
            ContinueShuffleAfterSpecialPlayCheckBox.IsChecked = _settings.ContinueLibraryShuffleAfterSpecialPlay;
            ShuffleArtistSpreadCheckBox.IsChecked = _settings.ShuffleArtistSpread;
            ShowGenresInPlaySourcesCheckBox.IsChecked = _settings.ShowGenresInPlaySources;
            LoadWakeUiFromSettings();
            RefreshControlShuffleSourceCombo();
            RefreshLayoutsUi();
        }
        finally
        {
            _suppressKeepHouseGroupedToggle = false;
        }

        RefreshControlDailySpeakersUi();
        RefreshRemoteEndpointText();
    }

    private string? ChangePairingPassword(PairingPasswordRecord record)
    {
        _settings.PairingPasswordSalt = record.Salt;
        _settings.PairingPasswordIterations = record.Iterations;
        _settings.PairingPasswordHash = record.Hash;
        _settings.RemotePin = AppSettings.GenerateRemotePin();
        RemotePinBox.Text = _settings.RemotePin ?? "";
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not save the pairing password", ex);
            return "Could not save the password.";
        }

        AppLog.Info("Pairing password changed. Remote PIN rotated.");
        SetStatus("Pairing password changed. Phones need to pair again.", warn: false);
        _phoneWindow?.Refresh();
        return null;
    }

    private void RegenerateRemotePin()
    {
        _settings.RemotePin = AppSettings.GenerateRemotePin();
        RemotePinBox.Text = _settings.RemotePin;
        try
        {
            _store.Save(_settings);
            SetStatus("New remote PIN saved. Enter it on the phone.", warn: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not save the new PIN: {ex.Message}", warn: true);
        }

        _phoneWindow?.Refresh();
    }

    private void RemoteFirewall_Click(object sender, RoutedEventArgs e) => PromptRemoteFirewall();

    private void PromptRemoteFirewall()
    {
        var port = _settings.RemotePort;
        if (int.TryParse(RemotePortBox.Text, out var typed) && typed is >= 1024 and <= 65535)
            port = typed;

        // One elevated prompt. Private profile only — do not open Public.
        // No RemoteAddress filter: an emulator's source address is the virtual switch, not the house subnet.
        var discover = HotSonos.Remote.Protocol.RemoteDiscovery.Port;
        var args =
            "/c netsh advfirewall firewall delete rule name=\"HotSonos Remote\" " +
            $"& netsh advfirewall firewall add rule name=\"HotSonos Remote\" dir=in action=allow protocol=TCP localport={port} profile=private " +
            "& netsh advfirewall firewall delete rule name=\"HotSonos Remote Discover\" " +
            $"& netsh advfirewall firewall add rule name=\"HotSonos Remote Discover\" dir=in action=allow protocol=UDP localport={discover} profile=private";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            SetStatus($"Allow HotSonos remote TCP {port} and UDP {discover} on Private networks (approve the prompt).", warn: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Firewall prompt was not started: {ex.Message}", warn: true);
        }
    }

    /// <summary>Copies hotkey boxes, checkboxes, and combos into the live settings object.</summary>
    private void CommitWorkingValuesToSettings()
    {
        _settings.LevelVolumes = _levelVolumes;
        _settings.FreshStart = _freshStart;
        _settings.ShuffleLibrary = _shuffle;
        _settings.PlayPause = _playPause;
        _settings.Next = _next;
        _settings.Previous = _previous;
        _settings.DeleteTrack = _deleteTrack;
        _settings.VolumeUp = _volumeUp;
        _settings.VolumeDown = _volumeDown;
        _settings.Mute = _mute;
        _settings.QuickTag = _quickTag;
        _settings.QuickPlay = _quickPlay;
        _settings.FailureDiagnostic = _failureDiagnostic;
        _settings.CycleLayouts = _cycleLayouts;
        if (int.TryParse(VolumeStepBox.Text, out var step) && step is >= 1 and <= 50)
            _settings.VolumeStep = step;
        if (int.TryParse(LevelPercentBox.Text, out var level) && level is >= 0 and <= 100)
            _settings.LevelVolumePercent = level;
        // Topology monitor is live-toggled on the Topology tab; keep settings in sync if present.
        if (TopologyMonitorEnabledCheck is not null)
            _settings.TopologyMonitorEnabled = TopologyMonitorEnabledCheck.IsChecked == true;
        if (KeepHouseGroupedCheck is not null)
            _settings.KeepHouseGrouped = KeepHouseGroupedCheck.IsChecked == true;
        _settings.ShowFlyoutOnTrackChange = FlyoutOnTrackChangeCheckBox.IsChecked == true;
        _settings.ShowFlyoutOnAction = FlyoutOnActionCheckBox.IsChecked == true;
        _settings.NightlyResetEnabled = NightlyResetCheckBox.IsChecked == true;
        if (TryParseHhmm(NightlyResetTimeBox.Text, out var minutes))
            _settings.NightlyResetMinutes = minutes;
        _settings.NightlyResetReshuffle = NightlyResetReshuffleCheckBox.IsChecked == true;
        if (RoomComboBox.SelectedItem is SonosGroup group)
            _settings.ActiveRoom = group.CoordinatorRoom;

        for (var i = 0; i < _favCombos.Length; i++)
        {
            _settings.FavoriteSlots[i].Hotkey = _favHotkeys[i];
            if (_favCombos[i].SelectedItem is SlotPick slotPick
                && !string.Equals(slotPick.Display, NoneLabel, StringComparison.Ordinal))
            {
                if (slotPick.Source == FavoriteSlot.SourceFolder && !string.IsNullOrWhiteSpace(slotPick.FolderPath))
                {
                    _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceFolder;
                    _settings.FavoriteSlots[i].FolderPath = slotPick.FolderPath;
                    _settings.FavoriteSlots[i].TagKey = null;
                    _settings.FavoriteSlots[i].GenreName = null;
                    _settings.FavoriteSlots[i].FavoriteName = null;
                }
                else if (slotPick.Source == FavoriteSlot.SourceTag && !string.IsNullOrWhiteSpace(slotPick.TagKey))
                {
                    _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceTag;
                    _settings.FavoriteSlots[i].TagKey = slotPick.TagKey;
                    _settings.FavoriteSlots[i].FavoriteName = null;
                    _settings.FavoriteSlots[i].GenreName = null;
                    _settings.FavoriteSlots[i].FolderPath = null;
                }
                else if (slotPick.Source == FavoriteSlot.SourceGenre && !string.IsNullOrWhiteSpace(slotPick.GenreName))
                {
                    _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceGenre;
                    _settings.FavoriteSlots[i].GenreName = slotPick.GenreName;
                    _settings.FavoriteSlots[i].FavoriteName = null;
                    _settings.FavoriteSlots[i].TagKey = null;
                    _settings.FavoriteSlots[i].FolderPath = null;
                }
                else if (!string.IsNullOrWhiteSpace(slotPick.SonosName))
                {
                    _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceSonos;
                    _settings.FavoriteSlots[i].FavoriteName = slotPick.SonosName;
                    _settings.FavoriteSlots[i].TagKey = null;
                    _settings.FavoriteSlots[i].GenreName = null;
                    _settings.FavoriteSlots[i].FolderPath = null;
                }
                else
                {
                    _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceSonos;
                    _settings.FavoriteSlots[i].FavoriteName = null;
                    _settings.FavoriteSlots[i].TagKey = null;
                    _settings.FavoriteSlots[i].GenreName = null;
                    _settings.FavoriteSlots[i].FolderPath = null;
                }
            }
            else
            {
                _settings.FavoriteSlots[i].Source = FavoriteSlot.SourceSonos;
                _settings.FavoriteSlots[i].FavoriteName = null;
                _settings.FavoriteSlots[i].TagKey = null;
                _settings.FavoriteSlots[i].GenreName = null;
                _settings.FavoriteSlots[i].FolderPath = null;
            }
        }

        _settings.GenaEnabled = GenaEnabledCheckBox.IsChecked == true;
        _settings.ShowSpeakerOfflineNotifications = SpeakerOfflineNotificationsCheckBox.IsChecked == true;
        _settings.McpEnabled = McpEnabledCheckBox.IsChecked == true;
        if (int.TryParse(McpPortBox.Text, out var mcpPort) && mcpPort is >= 1024 and <= 65535)
            _settings.McpPort = mcpPort;
        _settings.RemoteEnabled = RemoteEnabledCheckBox.IsChecked == true;
        if (int.TryParse(RemotePortBox.Text, out var remotePort) && remotePort is >= 1024 and <= 65535)
            _settings.RemotePort = remotePort;
        if (AppSettings.IsValidRemotePin(RemotePinBox.Text))
            _settings.RemotePin = RemotePinBox.Text.Trim();

        if (int.TryParse(ShuffleQueueTracksBox.Text, out var qn) && qn is >= 20 and <= 500)
            _settings.ShuffleQueueTracks = qn;
        if (int.TryParse(ShuffleTopUpTracksBox.Text, out var tu) && tu is >= 10 and <= 300)
            _settings.ShuffleTopUpTracks = tu;
        if (int.TryParse(ShuffleHistoryDaysBox.Text, out var hd) && hd is >= 1 and <= 90)
            _settings.ShuffleHistoryDays = hd;
        if (int.TryParse(ShuffleTopUpRemainingBox.Text, out var rem) && rem is >= 1 and <= 30)
            _settings.ShuffleTopUpWhenRemaining = rem;
        _settings.ShuffleExcludePlayed = ShuffleExcludePlayedCheckBox.IsChecked == true;
        _settings.ShuffleAutoTopUp = ShuffleAutoTopUpCheckBox.IsChecked == true;
        _settings.ContinueLibraryShuffleAfterSpecialPlay = ContinueShuffleAfterSpecialPlayCheckBox.IsChecked == true;
        _settings.ShowGenresInPlaySources = ShowGenresInPlaySourcesCheckBox.IsChecked == true;
        if (ControlShuffleSourceCombo.SelectedItem is ControlShufflePick shufflePick)
            _settings.ControlShuffleSource = shufflePick.Token;
        _settings.ShuffleArtistSpread = ShuffleArtistSpreadCheckBox.IsChecked == true;

        _settings.SonosLibraryRoots = SnapshotLibraryRoots();
        _settings.DailyLibraryRoots = SnapshotDailyLibraryRoots();
        _settings.MasterLibraryMappings = SnapshotMasterMappings();
        // Legacy single field kept in sync by EnsureShape from first mapping.
        _settings.MasterLibraryRoot = _settings.MasterLibraryMappings.FirstOrDefault()?.MasterRoot;

        CommitWakeUiToSettings();
    }

    private void LoadMasterMappingsUi(IEnumerable<MasterLibraryMapping>? mappings)
    {
        _masterMappings.Clear();
        if (mappings is null)
            return;
        foreach (var m in mappings)
        {
            if (string.IsNullOrWhiteSpace(m.SonosPath) || string.IsNullOrWhiteSpace(m.MasterRoot))
                continue;
            _masterMappings.Add(new MasterLibraryMapping
            {
                SonosPath = m.SonosPath.Trim().TrimEnd('\\', '/'),
                MasterRoot = m.MasterRoot.Trim().TrimEnd('\\', '/'),
            });
        }
    }

    private List<MasterLibraryMapping> SnapshotMasterMappings() =>
        _masterMappings
            .Where(m => !string.IsNullOrWhiteSpace(m.SonosPath) && !string.IsNullOrWhiteSpace(m.MasterRoot))
            .Select(m => new MasterLibraryMapping
            {
                SonosPath = m.SonosPath.Trim().TrimEnd('\\', '/'),
                MasterRoot = m.MasterRoot.Trim().TrimEnd('\\', '/'),
            })
            .GroupBy(m => m.SonosPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

    private List<string> SnapshotLibraryRoots() =>
        _libraryFolders
            .Where(f => !string.IsNullOrWhiteSpace(f.Path))
            .Select(f => f.Path.Trim().TrimEnd('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private List<string> SnapshotDailyLibraryRoots() =>
        _libraryFolders
            .Where(f => f.InDaily && !string.IsNullOrWhiteSpace(f.Path))
            .Select(f => f.Path.Trim().TrimEnd('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void RebuildLibraryFoldersUi(bool preserveDailyChecks)
    {
        HashSet<string> dailyChecked;
        if (preserveDailyChecks)
        {
            dailyChecked = _libraryFolders
                .Where(f => f.InDaily)
                .Select(f => f.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            var s = _settings.EnsureShape();
            dailyChecked = s.DailyLibraryRoots.Count > 0
                ? s.DailyLibraryRoots.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : s.GetEffectiveDailyLibraryRoots().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var roots = _settings.EnsureShape().SonosLibraryRoots.ToList();
        if (roots.Count == 0 && _libraryFolders.Count > 0 && preserveDailyChecks)
            roots = SnapshotLibraryRoots();

        _libraryFolders.Clear();
        foreach (var r in roots.Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var path = r.Trim().TrimEnd('\\', '/');
            var inDaily = dailyChecked.Count == 0
                ? roots.Count <= 1
                : dailyChecked.Contains(path)
                  || dailyChecked.Any(c =>
                      path.StartsWith(c.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                      || c.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
            _libraryFolders.Add(new LibraryFolderRow
            {
                Path = path,
                InDaily = inDaily,
            });
        }
    }

    private void RefreshMasterMapSonosCombo()
    {
        if (MasterMapSonosCombo is null)
            return;

        var selectedPath = (MasterMapSonosCombo.SelectedItem as LibraryFolderRow)?.Path;
        MasterMapSonosCombo.ItemsSource = null;
        MasterMapSonosCombo.ItemsSource = _libraryFolders.ToList();

        if (!string.IsNullOrWhiteSpace(selectedPath))
        {
            var match = _libraryFolders.FirstOrDefault(f =>
                string.Equals(f.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                MasterMapSonosCombo.SelectedItem = match;
        }
        else if (MasterMapSonosCombo.Items.Count > 0 && MasterMapSonosCombo.SelectedIndex < 0)
        {
            MasterMapSonosCombo.SelectedIndex = 0;
        }
    }

    private void LibraryFolderAdd_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select a music library folder",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;

        var path = dlg.SelectedPath.Trim().TrimEnd('\\', '/');
        if (_libraryFolders.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "That folder is already in the list.",
                "Library folders", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _libraryFolders.Add(new LibraryFolderRow
        {
            Path = path,
            InDaily = _libraryFolders.Count == 0, // first folder → daily by default
        });
        // Keep settings roots in sync for other code paths during this session
        _settings.SonosLibraryRoots = SnapshotLibraryRoots();
        RefreshMasterMapSonosCombo();
    }

    private void LibraryFolderRemove_Click(object sender, RoutedEventArgs e)
    {
        var selected = LibraryFoldersList.SelectedItems.OfType<LibraryFolderRow>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Select one or more folders in the list to remove.",
                "Library folders", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (var row in selected)
            _libraryFolders.Remove(row);
        _settings.SonosLibraryRoots = SnapshotLibraryRoots();
        RefreshMasterMapSonosCombo();
    }

    private void LibraryFolderShuffle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: LibraryFolderRow row })
            return;
        if (string.IsNullOrWhiteSpace(row.Path))
            return;
        if (_library is null)
        {
            SetLibraryFeedback("Library service not available.", warn: true);
            return;
        }

        // Persist Daily checks / roots before long ops (same as other library actions).
        try
        {
            _settings.SonosLibraryRoots = SnapshotLibraryRoots();
            _settings.DailyLibraryRoots = SnapshotDailyLibraryRoots();
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Save before folder shuffle failed", ex);
        }

        var name = row.DisplayName;
        SetLibraryFeedback($"Shuffling folder “{name}”…", warn: false);
        if (sender is System.Windows.Controls.Button btn)
            btn.IsEnabled = false;

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await _sonos.GroupAllSpeakersAsync().ConfigureAwait(true);
                var toast = await _sonos.PlayLibraryFolderAsync(_library, row.Path, shuffle: true)
                    .ConfigureAwait(true);
                SetLibraryFeedback(toast, warn: false);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Library folder shuffle failed", ex);
                SetLibraryFeedback(ex.Message, warn: true);
            }
            finally
            {
                if (sender is System.Windows.Controls.Button b)
                    b.IsEnabled = true;
            }
        }), DispatcherPriority.Background);
    }

    private void MasterMappingsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MasterMappingsList.SelectedItem is not MasterLibraryMapping m)
            return;
        var row = _libraryFolders.FirstOrDefault(f =>
            string.Equals(f.Path, m.SonosPath, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
            MasterMapSonosCombo.SelectedItem = row;
        else
        {
            // Mapping points at a path not in the folder list — show path in readonly master box only
            MasterMapSonosCombo.SelectedItem = null;
        }

        MasterMapMasterBox.Text = m.MasterRoot;
    }

    private void MasterMapBrowseMaster_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select master (hi-res) library folder",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        var start = (MasterMapMasterBox.Text ?? "").Trim();
        if (start.Length > 0)
        {
            try { dlg.SelectedPath = start; }
            catch { /* ignore invalid start path */ }
        }

        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;
        MasterMapMasterBox.Text = dlg.SelectedPath;
    }

    private void MasterMapAddUpdate_Click(object sender, RoutedEventArgs e)
    {
        var folder = MasterMapSonosCombo.SelectedItem as LibraryFolderRow;
        var sonos = folder?.Path?.Trim().TrimEnd('\\', '/') ?? "";
        var master = (MasterMapMasterBox.Text ?? "").Trim().TrimEnd('\\', '/');
        if (sonos.Length == 0)
        {
            MessageBox.Show(this, "Choose a library folder from the list (Discover or Add folder first).",
                "Master mapping", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (master.Length == 0)
        {
            MessageBox.Show(this, "Browse to the master (hi-res) folder.",
                "Master mapping", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var existing = _masterMappings.FirstOrDefault(m =>
            string.Equals(m.SonosPath, sonos, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var idx = _masterMappings.IndexOf(existing);
            _masterMappings.RemoveAt(idx);
            _masterMappings.Insert(idx, new MasterLibraryMapping { SonosPath = sonos, MasterRoot = master });
            MasterMappingsList.SelectedIndex = idx;
        }
        else
        {
            _masterMappings.Add(new MasterLibraryMapping { SonosPath = sonos, MasterRoot = master });
            MasterMappingsList.SelectedIndex = _masterMappings.Count - 1;
        }
    }

    private void MasterMapRemove_Click(object sender, RoutedEventArgs e)
    {
        if (MasterMappingsList.SelectedItem is MasterLibraryMapping m)
        {
            _masterMappings.Remove(m);
            return;
        }

        MessageBox.Show(this, "Select a mapping in the list to remove.",
            "Master mapping", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private sealed class LibraryFolderRow : INotifyPropertyChanged
    {
        private bool _inDaily;
        public string Path { get; set; } = "";
        public string DisplayName =>
            string.IsNullOrWhiteSpace(Path)
                ? ""
                : System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));

        public bool InDaily
        {
            get => _inDaily;
            set
            {
                if (_inDaily == value) return;
                _inDaily = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InDaily)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private void CommitWakeUiToSettings()
    {
        _settings.WakeEnabled = WakeEnabledCheckBox.IsChecked == true;
        if (TryParseHhmm(WakeTimeBox.Text, out var wakeMinutes))
            _settings.WakeMinutes = wakeMinutes;
        _settings.SetWakeDay(DayOfWeek.Sunday, WakeDaySu.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Monday, WakeDayMo.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Tuesday, WakeDayTu.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Wednesday, WakeDayWe.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Thursday, WakeDayTh.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Friday, WakeDayFr.IsChecked == true);
        _settings.SetWakeDay(DayOfWeek.Saturday, WakeDaySa.IsChecked == true);
        if (WakeRoomComboBox.SelectedItem is SonosGroup wakeRoom)
            _settings.WakeRoom = wakeRoom.CoordinatorRoom;
        _settings.WakeSource = WakeSourceComboBox.SelectedIndex == 1
            ? AppSettings.WakeSourceFavorite
            : AppSettings.WakeSourceShuffle;
        var wakeFav = WakeFavoriteComboBox.SelectedItem as string;
        _settings.WakeFavoriteName =
            string.Equals(wakeFav, NoneLabel, StringComparison.Ordinal) ? null : wakeFav;
        if (int.TryParse(WakeStartVolumeBox.Text, out var start) && start is >= 0 and <= 100)
            _settings.WakeStartVolume = start;
        if (int.TryParse(WakeEndVolumeBox.Text, out var end) && end is >= 0 and <= 100)
            _settings.WakeEndVolume = end;
        if (int.TryParse(WakeStepBox.Text, out var wstep) && wstep is >= 1 and <= 100)
            _settings.WakeVolumeStep = wstep;
        if (int.TryParse(WakeIntervalBox.Text, out var interval) && interval is >= 1 and <= 120)
            _settings.WakeStepIntervalMinutes = interval;
        _settings.WakeExpandToHouse = WakeExpandCheckBox.IsChecked == true;
    }

    private bool _controlShuffleBusy;

    private async void ShuffleLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_controlShuffleBusy)
        {
            SetControlShuffleFeedback("Already working — wait for this shuffle to finish.", warn: true);
            SetStatus("Shuffle already in progress — please wait.", warn: true);
            return;
        }

        // Persist picker selection immediately.
        if (ControlShuffleSourceCombo.SelectedItem is ControlShufflePick pick)
            _settings.ControlShuffleSource = pick.Token;

        var token = (_settings.ControlShuffleSource ?? AppSettings.ControlShuffleAll).Trim();
        if (string.IsNullOrEmpty(token) ||
            string.Equals(token, AppSettings.ControlShuffleAll, StringComparison.OrdinalIgnoreCase))
        {
            await RunControlShuffleBusyAsync(
                "⏳ Starting full library shuffle (scanning / building queue)…",
                async () =>
                {
                    await _runAction(HotsonosAction.ShuffleLibrary).ConfigureAwait(true);
                    return "✓ Full library shuffle started — music should be playing.";
                }).ConfigureAwait(true);
            return;
        }

        if (AppSettings.TryParseFolderShuffleToken(token, out var folderPath))
        {
            if (_library is null)
            {
                SetStatus("Library service not available.", warn: true);
                return;
            }

            var name = System.IO.Path.GetFileName(folderPath.TrimEnd('\\', '/'));
            await RunControlShuffleBusyAsync(
                $"⏳ Shuffling folder “{name}”…",
                async () =>
                {
                    await _sonos.GroupAllSpeakersAsync().ConfigureAwait(true);
                    return await _sonos.PlayLibraryFolderAsync(_library, folderPath, shuffle: true).ConfigureAwait(true);
                }).ConfigureAwait(true);
            return;
        }

        if (token.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
        {
            var key = token["tag:".Length..].Trim();
            if (key.Length == 0)
            {
                SetStatus("Pick a tag in the shuffle From list.", warn: true);
                return;
            }

            if (_library is null)
            {
                SetStatus("Library service not available.", warn: true);
                return;
            }

            var label = _settings.FindTag(key)?.Label ?? key;
            await RunControlShuffleBusyAsync(
                $"⏳ Shuffling tag “{label}”…",
                async () => await _sonos.PlayTaggedTracksAsync(_library, key, shuffle: true).ConfigureAwait(true))
                .ConfigureAwait(true);
            return;
        }

        if (token.StartsWith("genre:", StringComparison.OrdinalIgnoreCase))
        {
            var genre = token["genre:".Length..].Trim();
            if (genre.Length == 0)
            {
                SetStatus("Pick a genre in the shuffle From list.", warn: true);
                return;
            }

            if (_library is null)
            {
                SetStatus("Library service not available.", warn: true);
                return;
            }

            await RunControlShuffleBusyAsync(
                $"⏳ Shuffling genre “{genre}”…",
                async () => await _sonos.PlayGenreTracksAsync(_library, genre, shuffle: true).ConfigureAwait(true))
                .ConfigureAwait(true);
            return;
        }

        await RunControlShuffleBusyAsync(
            "⏳ Starting full library shuffle…",
            async () =>
            {
                await _runAction(HotsonosAction.ShuffleLibrary).ConfigureAwait(true);
                return "✓ Full library shuffle started — music should be playing.";
            }).ConfigureAwait(true);
    }

    private async void FreshStartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_controlShuffleBusy)
        {
            SetControlShuffleFeedback("Already working — wait for current shuffle/fresh start.", warn: true);
            SetStatus("Already busy — please wait.", warn: true);
            return;
        }

        await RunControlShuffleBusyAsync(
            "⏳ Fresh start: re-discovering, regrouping, building shuffle…",
            async () =>
            {
                await _runAction(HotsonosAction.FreshStart).ConfigureAwait(true);
                return "✓ Fresh start complete — new shuffle should be playing.";
            },
            isFreshStart: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Disables shuffle/fresh buttons, shows progress under Control shuffle, then result.
    /// Prevents double-clicks while scanning/enqueuing.
    /// </summary>
    private async Task RunControlShuffleBusyAsync(
        string workingMessage,
        Func<Task<string?>> work,
        bool isFreshStart = false)
    {
        _controlShuffleBusy = true;
        SetControlShuffleBusyChrome(true, workingMessage, isFreshStart);
        SetStatus(workingMessage, warn: false);
        try
        {
            var result = await work().ConfigureAwait(true);
            var ok = string.IsNullOrWhiteSpace(result)
                ? "✓ Done."
                : (result!.StartsWith('✓') || result.StartsWith("🔀") || result.StartsWith("🔄")
                    ? result
                    : "✓ " + result);
            SetControlShuffleFeedback(ok, warn: false);
            SetStatus(ok, warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Control shuffle/fresh failed", ex);
            SetControlShuffleFeedback("✗ " + ex.Message, warn: true);
            SetStatus(ex.Message, warn: true);
        }
        finally
        {
            _controlShuffleBusy = false;
            SetControlShuffleBusyChrome(false, null, isFreshStart);
        }
    }

    private void SetControlShuffleBusyChrome(bool busy, string? workingMessage, bool isFreshStart)
    {
        if (ControlShuffleStartButton is not null)
        {
            ControlShuffleStartButton.IsEnabled = !busy;
            ControlShuffleStartButton.Content = busy && !isFreshStart
                ? "⏳  Working…"
                : "🔀  Start shuffle now";
            ControlShuffleStartButton.Opacity = busy ? 0.7 : 1.0;
        }

        if (ControlFreshStartButton is not null)
        {
            ControlFreshStartButton.IsEnabled = !busy;
            ControlFreshStartButton.Content = busy && isFreshStart
                ? "⏳  Working…"
                : "🔄  Restart fresh now";
            ControlFreshStartButton.Opacity = busy ? 0.7 : 1.0;
        }

        if (ControlShuffleSourceCombo is not null)
            ControlShuffleSourceCombo.IsEnabled = !busy;

        if (busy && workingMessage is not null)
            SetControlShuffleFeedback(workingMessage, warn: false);
    }

    private void SetControlShuffleFeedback(string message, bool warn)
    {
        if (ControlShuffleFeedback is null) return;
        ControlShuffleFeedback.Text = message;
        ControlShuffleFeedback.Foreground = warn
            ? System.Windows.Media.Brushes.IndianRed
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x8E, 0x54));
    }

    private async void LevelVolumesButton_Click(object sender, RoutedEventArgs e)
    {
        var pct = int.TryParse(LevelPercentBox.Text, out var p) && p is >= 0 and <= 100 ? p : 20;
        SetStatus($"Setting all speakers to {pct}%…", warn: false);
        if (_settings.LevelVolumePercent != pct)
        {
            _settings.LevelVolumePercent = pct; // honor the field value even if not yet Saved
            TrySaveLevelPercent();
        }

        try
        {
            await _runAction(HotsonosAction.LevelVolumes).ConfigureAwait(true);
            await LoadSpeakerVolumesAsync().ConfigureAwait(true);
            var off = _settings.RoomVolumeOffsets?.Count(o => o.OffsetPercent != 0) ?? 0;
            SetStatus(off > 0
                ? $"Set speakers to {pct}% (with {off} room offset(s)) — list refreshed."
                : $"Set speakers to {pct}% — list refreshed.", warn: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Level all volumes failed", ex);
            SetStatus(ex.Message, warn: true);
        }
    }

    private void TrySaveLevelPercent()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("Level-percent save failed", ex);
        }
    }

    private void StartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingStartupPreference)
            return;

        try
        {
            WindowsStartupManager.SetEnabled(StartWithWindowsCheckBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            _loadingStartupPreference = true;
            StartWithWindowsCheckBox.IsChecked = WindowsStartupManager.IsEnabled();
            _loadingStartupPreference = false;
            MessageBox.Show(this, $"Unable to update the Windows startup setting.\n\n{ex.Message}",
                "HotSonos", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadStartupPreference()
    {
        _loadingStartupPreference = true;
        StartWithWindowsCheckBox.IsChecked = WindowsStartupManager.IsEnabled();
        _loadingStartupPreference = false;
    }

    /// <summary>
    /// Runs a slow click handler with visible feedback: the button disables and shows
    /// busy text, and only <paramref name="scope"/> (e.g. the Topology toolbar) takes a
    /// wait cursor. Sonos calls can block for many seconds, and without this a click
    /// looks like nothing happened, so people click again and queue up more work.
    /// The work is async — the rest of the app stays live, so the busy affordance is
    /// deliberately scoped rather than window-wide.
    /// </summary>
    private static async Task RunBusyAsync(
        object? sender,
        string busyText,
        Func<Task> work,
        FrameworkElement? scope = null)
    {
        var btn = sender as System.Windows.Controls.Button;
        object? originalContent = null;
        System.Windows.Input.Cursor? previousCursor = null;

        if (btn is not null)
        {
            originalContent = btn.Content;
            btn.Content = busyText;
            btn.IsEnabled = false;
        }
        if (scope is not null)
        {
            previousCursor = scope.Cursor;
            scope.Cursor = System.Windows.Input.Cursors.Wait;
        }

        try
        {
            await work();
        }
        finally
        {
            if (scope is not null)
                scope.Cursor = previousCursor;
            if (btn is not null)
            {
                btn.Content = originalContent;
                btn.IsEnabled = true;
            }
        }
    }

    private void SetStatus(string message, bool warn)
    {
        StatusText.Text = message;
        StatusText.Foreground = warn
            ? System.Windows.Media.Brushes.IndianRed
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x46));
    }

    private static string MinutesToHhmm(int minutes) =>
        $"{minutes / 60:D2}:{minutes % 60:D2}";

    private static bool TryParseHhmm(string? text, out int minutes)
    {
        minutes = 0;
        var parts = (text ?? "").Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m)
            && h is >= 0 and <= 23 && m is >= 0 and <= 59)
        {
            minutes = h * 60 + m;
            return true;
        }
        return false;
    }

    private static HotkeyConfig Clone(HotkeyConfig c) => new()
    {
        Control = c.Control,
        Alt = c.Alt,
        Shift = c.Shift,
        Win = c.Win,
        Key = c.Key,
    };

    private static void ResetConfig(HotkeyConfig c)
    {
        c.Control = c.Alt = c.Shift = c.Win = false;
        c.Key = "";
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin or
        Key.System;

    private void RefreshLayoutsUi()
    {
        if (ControlLayoutsList is null)
            return;

        _suppressLayoutUi = true;
        try
        {
            var selectedId = (ControlLayoutsList.SelectedItem as LayoutListItem)?.Id;
            var items = _settings.EnsureShape().SpeakerLayouts
                .Select(l => new LayoutListItem(l.Id, l.Name))
                .ToList();
            ControlLayoutsList.ItemsSource = items;
            var keep = items.FirstOrDefault(i => i.Id == selectedId);
            ControlLayoutsList.SelectedItem = keep ?? items.FirstOrDefault();
        }
        finally
        {
            _suppressLayoutUi = false;
        }

        LoadSelectedLayoutIntoEditor();
    }

    private SpeakerLayout? SelectedLayout()
    {
        var id = (ControlLayoutsList?.SelectedItem as LayoutListItem)?.Id;
        if (id is null)
            return null;
        return _settings.EnsureShape().SpeakerLayouts
            .FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private IReadOnlyList<string> VisibleRoomNames()
    {
        var names = _sonos.LastTopology?.Members
            .Where(m => !m.Invisible)
            .Select(m => m.RoomName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (names.Count == 0)
        {
            names = _sonos.Groups
                .Select(g => g.CoordinatorRoom)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return names;
    }

    private List<string> CheckedLayoutRooms() =>
        _layoutRoomChecks
            .Where(c => c.IsChecked == true && c.Tag is string name)
            .Select(c => (string)c.Tag)
            .ToList();

    private void RebuildLayoutRoomChecks(IReadOnlyCollection<string>? checkedRooms)
    {
        if (ControlLayoutRoomsHost is null)
            return;
        var selected = new HashSet<string>(checkedRooms ?? [], StringComparer.OrdinalIgnoreCase);
        var rooms = VisibleRoomNames().ToList();
        foreach (var extra in selected)
        {
            if (!rooms.Any(r => string.Equals(r, extra, StringComparison.OrdinalIgnoreCase)))
                rooms.Add(extra);
        }

        ControlLayoutRoomsHost.Children.Clear();
        _layoutRoomChecks.Clear();
        foreach (var room in rooms)
        {
            var box = new CheckBox
            {
                Content = room,
                Tag = room,
                IsChecked = selected.Contains(room) || (selected.Count == 0 && rooms.Count <= 2),
                Margin = new Thickness(0, 0, 12, 4),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _layoutRoomChecks.Add(box);
            ControlLayoutRoomsHost.Children.Add(box);
        }

        RebuildLayoutSubRoomPicker(SonosBonding.SubHostRoom(SelectedLayout() ?? new SpeakerLayout()));
    }

    private void RebuildLayoutSubRoomPicker(string? subRoom)
    {
        if (ControlLayoutSubRoomBox is null)
            return;
        var rooms = CheckedLayoutRooms();
        if (rooms.Count == 0)
            rooms = VisibleRoomNames().ToList();
        ControlLayoutSubRoomBox.ItemsSource = rooms;
        if (!string.IsNullOrWhiteSpace(subRoom) && rooms.Any(r => string.Equals(r, subRoom, StringComparison.OrdinalIgnoreCase)))
            ControlLayoutSubRoomBox.SelectedItem = rooms.First(r => string.Equals(r, subRoom, StringComparison.OrdinalIgnoreCase));
        else if (ControlLayoutSubRoomBox.SelectedItem is null && rooms.Count > 0)
            ControlLayoutSubRoomBox.SelectedIndex = 0;
    }

    private void LoadSelectedLayoutIntoEditor()
    {
        var layout = SelectedLayout();
        if (ControlLayoutNameBox is not null)
            ControlLayoutNameBox.Text = layout?.Name ?? "";
        RebuildLayoutRoomChecks(layout?.Rooms.Select(r => r.RoomName).ToList());
        BindLayoutHotkeyBox(layout);
    }

    private void BindLayoutHotkeyBox(SpeakerLayout? layout)
    {
        if (ControlLayoutHotkeyBox is null)
            return;
        if (layout is null)
        {
            _boxToConfig[ControlLayoutHotkeyBox] = new HotkeyConfig();
            ControlLayoutHotkeyBox.Text = "";
            ControlLayoutHotkeyBox.IsEnabled = false;
            return;
        }

        ControlLayoutHotkeyBox.IsEnabled = true;
        var settings = _settings.EnsureShape();
        if (!settings.LayoutHotkeys.TryGetValue(layout.Id, out var cfg) || cfg is null)
        {
            cfg = new HotkeyConfig();
            settings.LayoutHotkeys[layout.Id] = cfg;
        }

        _boxToConfig[ControlLayoutHotkeyBox] = cfg;
        ControlLayoutHotkeyBox.Text = cfg.IsSet ? cfg.ToString() : "";
    }

    private void ControlLayoutsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLayoutUi)
            return;
        LoadSelectedLayoutIntoEditor();
    }

    private void ControlLayoutHotkeyClear_Click(object sender, RoutedEventArgs e)
    {
        if (ControlLayoutHotkeyBox is null)
            return;
        if (!_boxToConfig.TryGetValue(ControlLayoutHotkeyBox, out var cfg))
            return;
        cfg.Control = cfg.Alt = cfg.Shift = cfg.Win = false;
        cfg.Key = "";
        ControlLayoutHotkeyBox.Text = "";
    }

    private void ControlLayoutSaveFromCurrent_Click(object sender, RoutedEventArgs e)
    {
        var snap = _sonos.LastTopology;
        if (snap is null || snap.Members.Count == 0)
        {
            SetLayoutStatus("No topology yet.");
            return;
        }

        var rooms = CheckedLayoutRooms();
        if (rooms.Count == 0)
        {
            SetLayoutStatus("Check at least one room.");
            return;
        }

        var name = ControlLayoutNameBox?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = "New layout";

        var layout = SonosBonding.Snapshot(snap, name, rooms);
        if (layout.Rooms.Count == 0)
        {
            SetLayoutStatus("None of the checked rooms are on the network.");
            return;
        }

        var subRoom = ControlLayoutSubRoomBox?.SelectedItem as string;
        if (!string.IsNullOrWhiteSpace(subRoom)
            && layout.Rooms.Any(r => string.Equals(r.RoomName, subRoom, StringComparison.OrdinalIgnoreCase)))
        {
            var currentHost = SonosBonding.SubHostRoom(layout);
            if (!string.Equals(currentHost, subRoom, StringComparison.OrdinalIgnoreCase)
                && layout.Rooms.Any(r => !string.IsNullOrWhiteSpace(r.SubUuid) || ChannelMaps.HasSub(r.ChannelMapSet)))
            {
                try
                {
                    layout = SonosBonding.RelocateSub(layout, subRoom);
                    layout.Name = name;
                }
                catch (Exception ex)
                {
                    SetLayoutStatus(ex.Message);
                    return;
                }
            }
        }

        var existing = SelectedLayout();
        if (existing is not null && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            layout.Id = existing.Id;
            var idx = _settings.SpeakerLayouts.FindIndex(l => l.Id == existing.Id);
            if (idx >= 0)
                _settings.SpeakerLayouts[idx] = layout;
            else
                _settings.SpeakerLayouts.Add(layout);
        }
        else
        {
            _settings.EnsureShape().SpeakerLayouts.Add(layout);
        }

        PersistLayouts();
        RefreshLayoutsUi();
        _suppressLayoutUi = true;
        try
        {
            ControlLayoutsList.SelectedItem = ((IEnumerable<LayoutListItem>)ControlLayoutsList.ItemsSource)
                .FirstOrDefault(i => i.Id == layout.Id);
        }
        finally
        {
            _suppressLayoutUi = false;
        }
        LoadSelectedLayoutIntoEditor();
        SetLayoutStatus($"Saved {layout.Name}.");
    }

    private async void ControlLayoutApply_Click(object sender, RoutedEventArgs e)
    {
        var layout = SelectedLayout();
        if (layout is null)
        {
            SetLayoutStatus("Pick a layout.");
            return;
        }

        if (_applyLayout is null)
        {
            SetLayoutStatus("Apply isn't wired.");
            return;
        }

        SetLayoutStatus("Applying…");
        var toast = await _applyLayout(layout.Id);
        SetLayoutStatus(toast);
    }

    private void ControlLayoutDelete_Click(object sender, RoutedEventArgs e)
    {
        var layout = SelectedLayout();
        if (layout is null)
            return;
        _settings.EnsureShape().SpeakerLayouts.RemoveAll(l => l.Id == layout.Id);
        _settings.LayoutHotkeys.Remove(layout.Id);
        PersistLayouts();
        RefreshLayoutsUi();
        SetLayoutStatus($"Deleted {layout.Name}.");
    }

    private void PersistLayouts()
    {
        try
        {
            _store.Save(_settings.EnsureShape());
            _ = _applyBindings();
        }
        catch (Exception ex)
        {
            SetLayoutStatus($"Save failed: {ex.Message}");
        }
    }

    private void SetLayoutStatus(string text)
    {
        if (ControlLayoutStatus is not null)
            ControlLayoutStatus.Text = text;
    }

    private sealed record LayoutListItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }

}
