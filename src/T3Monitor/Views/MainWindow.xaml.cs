using static T3Monitor.Services.UiText;
using T3Monitor.Sync;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using T3Monitor.Models;
using T3Monitor.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using TextBlock = System.Windows.Controls.TextBlock;

namespace T3Monitor.Views;

public sealed record OffscreenHudLayoutMetrics(
    HudViewMode Mode,
    double WindowLeftDip,
    double WindowTopDip,
    double WindowWidthDip,
    double WindowHeightDip,
    double WindowBottomDip,
    bool IsOpenDetailButtonVisible,
    double OpenDetailButtonTopDip,
    double OpenDetailButtonBottomDip,
    double OpenDetailButtonHeightDip,
    double ExpandedScrollBottomDip,
    double MinTitleActualWidthDip,
    bool AnyThreadTimerClipped);

public sealed record SettingsDialogRollbackSnapshot(
    MonitorSettings SettingsBackup,
    ProjectOrderState OrderBackup,
    MonitorSnapshot? RawSnapshotBackup, MonitorSnapshot? Failure = null, string? EnvironmentFilterId = null);

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private readonly SettingsStore _settingsStore;
    private readonly HudViewStateMachine _viewState = new();
    private readonly ProjectOrderStabilizer _orderStabilizer = new();

    private MonitorSettings _settings;
    // A preview replaces the displayed reader, never the committed source identity.
    private readonly record struct SourceKey(string Directory, bool Sync, bool Local, string Hub)
    {
        public static SourceKey From(T3StateReader reader, MonitorSettings settings) =>
            new(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(reader.UserDataDir)),
                settings.SyncEnabled, settings.LocalReadEnabled, settings.HubUrl);
    }

    private SourceKey _committedSource;
    private SettingsDialogRollbackSnapshot? _beforePreview;
    private T3StateReader _reader;
    private WalWatcher? _watcher;

    private readonly DispatcherTimer _liveClockTimer;
    private readonly DispatcherTimer _hoverExpandTimer;
    private readonly DispatcherTimer _hoverCollapseTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _errorRetryTimer;

    // Coalesced refresh coordination:
    // - _settingsRevision increments ONLY on UI settings changes (prevents stale settings flash after click/preview)
    // - _refreshGeneration + _lastRenderedGen guarantee monotonic rendering WITHOUT starving UI under continuous WAL writes
    private readonly object _refreshLock = new();
    private bool _refreshInFlight;
    private bool _refreshPending;
    private long _refreshGeneration;
    private long _lastRenderedGen;
    private long _settingsRevision;

    private MonitorSnapshot? _latestRawSnapshot;
    private MonitorSnapshot? _latestSnapshot;
    private bool _isSettingsOpen;
    private bool _isContextMenuOpen;
    private bool _isDragging;
    private bool _dragMoved;
    private bool _allowRealClose;
    private POINT _dragStartCursorPx;
    private int _dragStartWinLeftPx;
    private int _dragStartWinTopPx;
    private int _clockTickCounter;
    private string _activeFilter = "all"; // all | attention | working

    // P2-1 anti-pointer-loss guards while inside Detail mode (cleared on leaving Detail)
    private double _detailFloorHeightDip;
    private double? _detailTempMinWidthDip;
    private double? _detailAnchorCursorXDip;

    // Optional offscreen test hooks (null in production -> uses real WinForms screens & Win32 GetCursorPos)
    private Func<(double WaLeftDip, double WaTopDip, double WaWidthDip, double WaHeightDip, double ScaleX, double ScaleY)>? _testWorkingAreaProvider;
    private Func<double?>? _testLiveCursorXDipProvider;

    private readonly List<(TextBlock Target, DateTimeOffset StartedAt, string Prefix)> _liveTimerTargets = new();
    private readonly List<(TextBlock Target, DateTimeOffset At, string Prefix)> _relativeAgoTargets = new();

    public event Action<MonitorSnapshot>? SnapshotUpdated;
    public event Action<string, DateTimeOffset?>? ReadErrorOccurred;

    public MainWindow(SettingsStore settingsStore, MonitorSettings settings)
    {
        UiText.Apply(settings.UiLanguage);
        InitializeComponent();
        _settingsStore = settingsStore;
        _settings = settings;
        _reader = new T3StateReader(_settings.CustomT3UserDataDir);
        _committedSource = SourceKey.From(_reader, _settings);

        HeaderBar.ContextMenu = BuildHeaderContextMenu();

        _liveClockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveClockTimer.Tick += LiveClockTimer_Tick;

        _hoverExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _hoverExpandTimer.Tick += (_, _) =>
        {
            _hoverExpandTimer.Stop();
            if (IsMouseOver && _viewState.OnHoverEnter(_settings.HoverAutoExpand))
            {
                ClearDetailSessionGuards();
                ApplyViewModeVisuals();
            }
        };

        _hoverCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _hoverCollapseTimer.Tick += (_, _) =>
        {
            _hoverCollapseTimer.Stop();
            var blocked = EnvironmentFilter.IsDropDownOpen || IsMouseOver || _isSettingsOpen || _isContextMenuOpen || _isDragging;
            if (_viewState.OnHoverLeave(blocked))
            {
                ClearDetailSessionGuards();
                ApplyViewModeVisuals();
            }
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBar.Visibility = Visibility.Collapsed;
            ApplyDockPosition();
        };

        _errorRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _errorRetryTimer.Tick += (_, _) =>
        {
            if (!_allowRealClose)
            {
                RequestRefreshNow();
            }
        };

        Loaded += MainWindow_Loaded;
    }

    private double Scale => DisplayFormatter.EffectiveScale(_settings.FontScale);
    private double Fs(double baseDip) => Math.Round(baseDip * Scale, 1);

    private void ClearDetailSessionGuards()
    {
        _detailFloorHeightDip = 0;
        _detailTempMinWidthDip = null;
        _detailAnchorCursorXDip = null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
    }

    /// <summary>Regular close (e.g. Alt+F4) hides to tray rather than disposing the single-instance HUD.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplySettingsToWindow();
        RestartSources();
        if (_settings.SyncEnabled) MergeAndRender();
        _liveClockTimer.Start();
        RequestRefreshNow();
    }

    private void StartWatcher()
    {
        _watcher?.Dispose();
        _watcher = new WalWatcher(_reader.UserDataDir, () => RequestRefreshNow());
        _watcher.Start();
    }

    public void RequestRefreshNow()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RequestRefreshNow);
            return;
        }

        if (_allowRealClose) return;

        if (_sync != null && !_preview)
        {
            _sync.Refresh();
            return;
        }
        if (_settings.SyncEnabled && !_settings.LocalReadEnabled) return;
        long gen;
        long capturedSettingsRev;
        MonitorSettings settingsSnapshot;
        T3StateReader readerSnapshot;

        lock (_refreshLock)
        {
            if (_refreshInFlight)
            {
                _refreshPending = true;
                return;
            }
            _refreshInFlight = true;
            _refreshPending = false;
            gen = ++_refreshGeneration;
            capturedSettingsRev = _settingsRevision;
        }

        try
        {
            settingsSnapshot = _settings.Clone();
            readerSnapshot = _reader;
        }
        catch
        {
            CompleteRefreshCycle();
            return;
        }

        _ = Task.Run(() =>
        {
            MonitorSnapshot? snap = null;
            try
            {
                snap = readerSnapshot.ReadSnapshot(settingsSnapshot);
            }
            catch (Exception)
            {
                snap = new MonitorSnapshot
                {
                    CapturedAt = DateTimeOffset.UtcNow,
                    EnvironmentId = "",
                    T3Origin = "http://127.0.0.1:3773",
                    Summary = new SummaryCounts(),
                    Projects = Array.Empty<ProjectItem>(),
                    AllActiveTopLevelThreads = Array.Empty<ThreadItem>(),
                    ReadError = L("RefreshError")
                };
            }
            finally
            {
                var captured = snap;
                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        bool shouldApply;
                        lock (_refreshLock)
                        {
                            shouldApply = !_allowRealClose
                                          && captured is not null
                                          && capturedSettingsRev == _settingsRevision
                                          && gen > _lastRenderedGen;
                            if (shouldApply)
                            {
                                _lastRenderedGen = gen;
                            }
                        }

                        if (shouldApply && captured is not null)
                        {
                            if (_preview && _settings.SyncEnabled)
                            {
                                var previewLocal = captured.ReadError == null ? captured : null;
                                RenderSources(previewLocal);
                            }
                            else HandleRefreshResult(captured);
                        }
                    }
                    finally
                    {
                        CompleteRefreshCycle();
                    }
                });
            }
        });
    }

    private void HandleRefreshResult(MonitorSnapshot captured)
    {
        _failedRead = string.IsNullOrEmpty(captured.ReadError) ? null : captured;
        if (!string.IsNullOrEmpty(captured.ReadError))
        {
            if (!_errorRetryTimer.IsEnabled && !_allowRealClose)
            {
                _errorRetryTimer.Start();
            }

            if (_latestSnapshot is not null)
            {
                TxtErrorBanner.Text = L("Stale", captured.ReadError, _latestSnapshot.CapturedAt.ToLocalTime());
                ErrorBanner.Visibility = Visibility.Visible;
                ApplyDockPosition();
                ReadErrorOccurred?.Invoke(captured.ReadError, _latestSnapshot.CapturedAt);
            }
            else
            {
                TxtErrorBanner.Text = L("Retry", captured.ReadError);
                ErrorBanner.Visibility = Visibility.Visible;
                RenderUnknownErrorState(captured);
                ApplyDockPosition();
                ReadErrorOccurred?.Invoke(captured.ReadError, null);
            }
            return;
        }

        _errorRetryTimer.Stop();
        ErrorBanner.Visibility = Visibility.Collapsed;

        if (!_preview && !_settings.SyncEnabled && _settings.LocalDispositions.Count != 0)
        {
            // Prune only positively observed replacements. Hidden data is not proof of deletion.
            foreach (var row in captured.AllActiveTopLevelThreads)
            {
                var key = DispositionPolicy.LocalKey(captured.EnvironmentId,row.ThreadId);
                if (row.MessageFingerprint != null && _settings.LocalDispositions.TryGetValue(key,out var entry)
                    && entry.MessageFingerprint != row.MessageFingerprint) _settings.LocalDispositions.Remove(key);
            }
        }
        _latestRawSnapshot = captured;
        var stabilized = _orderStabilizer.Apply(captured, _settings.BlockedAlwaysAboveNeedsAction);
        _latestSnapshot = stabilized;
        RenderSnapshot(stabilized);
        ApplyDockPosition();
        SnapshotUpdated?.Invoke(stabilized);
    }

    private void CompleteRefreshCycle()
    {
        bool runAgain;
        lock (_refreshLock)
        {
            _refreshInFlight = false;
            runAgain = _refreshPending && !_allowRealClose;
            _refreshPending = false;
        }

        if (runAgain)
        {
            Dispatcher.BeginInvoke(RequestRefreshNow);
        }
    }

    public void PrepareForExit()
    {
        _allowRealClose = true;
        ++_session;
        _sync?.Dispose();
        _liveClockTimer.Stop();
        _hoverExpandTimer.Stop();
        _hoverCollapseTimer.Stop();
        _toastTimer.Stop();
        _errorRetryTimer.Stop();
        _watcher?.Dispose();
    }

    public void ToggleVisibility()
    {
        if (Visibility == Visibility.Visible)
        {
            Hide();
        }
        else
        {
            Show();
            ApplyDockPosition();
            RequestRefreshNow();
        }
    }

    public void TogglePinnedExpand()
    {
        var changed = _viewState.TogglePin(IsMouseOver);
        UpdatePinButtonStyle();
        if (changed)
        {
            if (_viewState.Mode != HudViewMode.Detail)
            {
                ClearDetailSessionGuards();
            }
            ApplyViewModeVisuals();
        }
    }

    public void ResetProjectOrder()
    {
        _orderStabilizer.Reset();
        if (_latestRawSnapshot is not null)
        {
            _latestSnapshot = _orderStabilizer.Apply(_latestRawSnapshot, _settings.BlockedAlwaysAboveNeedsAction);
            RenderSnapshot(_latestSnapshot);
            ApplyDockPosition();
        }
        RequestRefreshNow();
        ShowToast(L("Reordered"));
    }

    public void SetQuickDock(int screenIndex, DockEdge edge)
    {
        if (_isSettingsOpen)
        {
            ShowToast(L("CloseSettings"));
            return;
        }

        var candidate = _settings.Clone();
        candidate.ScreenIndex = screenIndex;
        candidate.DockEdge = edge;
        candidate.EdgeOffset = edge == DockEdge.Top ? 180 : 120;
        if (TrySaveAndApplySettings(candidate, out var err))
        {
            ShowToast(L("Docked", screenIndex + 1, edge));
        }
        else
        {
            ShowToast(L("SaveFailed", err));
        }
    }

    private bool TrySaveAndApplySettings(MonitorSettings candidate, out string? error)
    {
        try
        {
            _settingsStore.Save(candidate);
            _preview = false;
            ApplyInMemorySettings(candidate);
            error = null;
            return true;
        }
        catch (Exception)
        {
            error = L("BadSettings");
            return false;
        }
    }

    private void ApplyInMemorySettings(MonitorSettings candidate, bool requestRefresh = true)
    {
        var languageChanged = candidate.UiLanguage != _settings.UiLanguage;
        _settings = candidate;
        ClearDetailSessionGuards();
        lock (_refreshLock)
        {
            _settingsRevision++;
        }

        _reader = new T3StateReader(_settings.CustomT3UserDataDir);
        bool resetDisplay = false;
        if (requestRefresh && !_preview)
        {
            var source = SourceKey.From(_reader, candidate);
            var switched = source != _committedSource;
            _committedSource = source;
            if (switched || candidate.SyncEnabled)
            {
                _latestRawSnapshot = _latestSnapshot = _failedRead = _local = null;
                _environmentFilter = null;
                _orderStabilizer.Reset();
                RestartSources(); // also invalidates actions captured by the previous session
                resetDisplay = true;
            }
            else
            {
                if (_beforePreview is { } prior)
                {
                    RestoreCommittedFrame(prior);
                    resetDisplay = true;
                }
                if (_watcher == null || _watcher.UserDataDir != _reader.UserDataDir)
                    StartWatcher();
            }
            _beforePreview = null;
        }

        ApplySettingsToWindow();
        if (_latestRawSnapshot is not null)
        {
            _latestSnapshot = _orderStabilizer.Apply(_latestRawSnapshot, _settings.BlockedAlwaysAboveNeedsAction);
            RenderSnapshot(_latestSnapshot);
            ApplyDockPosition();
        }
        if (resetDisplay)
        {
            if (_latestRawSnapshot == null) RenderPending();
            else if (_failedRead != null) HandleRefreshResult(_failedRead);
            else
            {
                ErrorBanner.Visibility = Visibility.Collapsed;
                SnapshotUpdated?.Invoke(_latestSnapshot!);
            }
        }
        if (languageChanged)
        {
            ToastBar.Visibility = Visibility.Collapsed;
            if (_settings.SyncEnabled && _sync != null) RenderSources(_local);
            else if (_failedRead != null) HandleRefreshResult(_failedRead);
        }
        if (requestRefresh)
        {
            RequestRefreshNow();
        }
    }

    private SettingsDialogRollbackSnapshot CaptureSettingsRollbackSnapshot() =>
        new(_settings.Clone(), _orderStabilizer.CaptureState(), _latestRawSnapshot, _failedRead, _environmentFilter);

    private void RestoreCommittedFrame(SettingsDialogRollbackSnapshot rollback)
    {
        _orderStabilizer.RestoreState(rollback.OrderBackup);
        _latestRawSnapshot = rollback.RawSnapshotBackup;
        if (_latestRawSnapshot is null)
        {
            _latestSnapshot = null;
        }
        _failedRead = rollback.Failure;
        _environmentFilter = rollback.EnvironmentFilterId;
    }

    private void RestoreSettingsAfterCancel(SettingsDialogRollbackSnapshot rollback, bool requestRefresh = true)
    {
        RestoreCommittedFrame(rollback);
        _beforePreview = null;
        _preview = false;
        ApplyInMemorySettings(rollback.SettingsBackup, false);
        if (_latestRawSnapshot == null) RenderPending();
        else if (_failedRead != null) HandleRefreshResult(_failedRead);
        else if (_latestSnapshot != null)
        {
            _errorRetryTimer.Stop();
            ErrorBanner.Visibility = Visibility.Collapsed;
            ApplyDockPosition();
            SnapshotUpdated?.Invoke(_latestSnapshot);
        }
        if (requestRefresh)
        {
            if (_sync != null) MergeAndRender();
            RequestRefreshNow();
        }
    }

    public void OpenSettingsDialog(int initialTabIndex = 0)
    {
        if (_isSettingsOpen) return;
        _isSettingsOpen = true;
        if (_sync != null) _sync.Preview = true;
        var rollback = CaptureSettingsRollbackSnapshot();
        var activeThreads = _latestSnapshot?.AllActiveTopLevelThreads ?? Array.Empty<ThreadItem>();
        var saved = false;
        try
        {
            var dlg = new SettingsWindow(
                rollback.SettingsBackup,
                activeThreads,
                onPreview: previewSettings =>
                {
                    _beforePreview = rollback;
                    _preview = true;
                    previewSettings.SyncEnabled = rollback.SettingsBackup.SyncEnabled;
                    previewSettings.LocalReadEnabled = rollback.SettingsBackup.LocalReadEnabled;
                    ApplyInMemorySettings(previewSettings);
                },
                onSave: (finalSettings, token) =>
                {
                    if (!SaveDialog(finalSettings, token, out var err))
                    {
                        MessageBox.Show(this, L("ConfigFailed", err), "T3 Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
                        return false;
                    }
                    saved = true;
                    return true;
                },
                initialTabIndex: initialTabIndex);
            dlg.Owner = this;
            dlg.ShowDialog();

            if (!saved)
            {
                RestoreSettingsAfterCancel(rollback);
            }
        }
        finally
        {
            _isSettingsOpen = false;
            if (_sync != null) _sync.Preview = false;
            if (!IsMouseOver && !_viewState.IsPinned && _viewState.Mode != HudViewMode.Slim)
            {
                _hoverCollapseTimer.Start();
            }
        }
    }

    private void ApplySettingsToWindow()
    {
        UiText.Apply(_settings.UiLanguage);
        HeaderBar.ContextMenu = BuildHeaderContextMenu();
        Topmost = _settings.Topmost;
        ApplyFontScaleToStaticChrome();
        RootBorder.CornerRadius = _settings.DockEdge switch
        {
            DockEdge.Top => new CornerRadius(0, 0, 12, 12),
            DockEdge.Left => new CornerRadius(0, 12, 12, 0),
            DockEdge.Right => new CornerRadius(12, 0, 0, 12),
            _ => new CornerRadius(10)
        };
        SyncPanelsToViewMode();
        UpdatePinButtonStyle();
        ApplyDockPosition();
    }

    private void ApplyFontScaleToStaticChrome()
    {
        TxtBrandTitle.FontSize = Fs(14);
        TxtBlockedDot.FontSize = Fs(11);
        TxtActionDot.FontSize = Fs(11);
        TxtWorkingDot.FontSize = Fs(11);
        TxtBlockedCount.FontSize = Fs(13.5);
        TxtActionCount.FontSize = Fs(13.5);
        TxtWorkingCount.FontSize = Fs(13.5);
        TxtBlockedLabel.FontSize = Fs(12.5);
        TxtActionLabel.FontSize = Fs(12.5);
        TxtWorkingLabel.FontSize = Fs(12.5);
        TxtProjectCount.FontSize = Fs(13);

        var iconFontSize = Fs(14);
        var iconMinW = Math.Round(26 * Scale);
        var iconMinH = Math.Round(24 * Scale);
        foreach (var btn in new[] { BtnPin, BtnRefresh, BtnSettings, BtnHide })
        {
            btn.FontSize = iconFontSize;
            btn.MinWidth = iconMinW;
            btn.MinHeight = iconMinH;
        }

        TxtErrorBanner.FontSize = Fs(12.5);
        TxtOpenDetailLabel.FontSize = Fs(14);
        BtnOpenDetail.MinHeight = Math.Max(38, Math.Round(38 * Scale));

        var filterFontSize = Fs(12.5);
        EnvironmentFilter.FontSize = filterFontSize;
        // Leave room for the localized selection and the drop-down arrow at large scales.
        EnvironmentFilter.MaxWidth = Math.Max(190, Math.Ceiling(7 * filterFontSize));
        EnvironmentFilter.DropDownClosed -= EnvironmentDropDownClosed;
        EnvironmentFilter.DropDownClosed += EnvironmentDropDownClosed;
        BtnFilterAll.FontSize = filterFontSize;
        BtnFilterAttention.FontSize = filterFontSize;
        BtnFilterWorking.FontSize = filterFontSize;
        BtnCollapseDetail.FontSize = filterFontSize;

        TxtLastSync.FontSize = Fs(12);
        TxtToast.FontSize = Fs(12.5);
    }

    private void SyncPanelsToViewMode()
    {
        var mode = _viewState.Mode;
        PeekFooterBar.Visibility = mode == HudViewMode.Peek ? Visibility.Visible : Visibility.Collapsed;
        if (mode != HudViewMode.Peek)
        {
            CollapsedScroll.Visibility = Visibility.Collapsed;
        }
        ExpandedToolbar.Visibility = mode == HudViewMode.Detail ? Visibility.Visible : Visibility.Collapsed;
        ExpandedScroll.Visibility = mode == HudViewMode.Detail ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyViewModeVisuals()
    {
        SyncPanelsToViewMode();
        // Pre-apply target horizontal width BEFORE rendering so Peek column count & Detail stacked-header
        // threshold both see the true target width of the new tier!
        PreApplyTargetWidth();
        if (_latestSnapshot is not null)
        {
            RenderSnapshot(_latestSnapshot);
        }
        ApplyDockPosition();
    }

    private (double WaLeftDip, double WaTopDip, double WaWidthDip, double WaHeightDip, double ScaleX, double ScaleY) GetCurrentScreenMetrics()
    {
        if (_testWorkingAreaProvider is not null)
        {
            return _testWorkingAreaProvider();
        }

        var screens = GetOrderedScreens();
        var idx = Math.Clamp(_settings.ScreenIndex, 0, screens.Length - 1);
        var screen = screens[idx];
        var waPx = screen.WorkingArea;
        var (scaleX, scaleY) = GetMonitorDpiScale(screen);
        return (waPx.Left / scaleX, waPx.Top / scaleY, waPx.Width / scaleX, waPx.Height / scaleY, scaleX, scaleY);
    }

    private double? TryReadLiveCursorXDip(double scaleX)
    {
        if (_testLiveCursorXDipProvider is not null)
        {
            return _testLiveCursorXDipProvider();
        }

        return GetCursorPos(out var curPx) ? curPx.X / scaleX : null;
    }

    private void PreApplyTargetWidth()
    {
        var (waLeftDip, _, waWidthDip, _, _, _) = GetCurrentScreenMetrics();
        var horiz = DisplayFormatter.ComputeHudHorizontalGeometry(
            _viewState.Mode,
            _settings.DockEdge,
            waLeftDip,
            waWidthDip,
            _settings.EdgeOffset,
            _settings.CollapsedWidth,
            _settings.ExpandedWidth,
            _settings.FontScale,
            _detailTempMinWidthDip,
            cursorXDip: null,
            isDragging: _isDragging);
        Width = horiz.WidthDip;
    }

    /// <summary>
    /// Measures REAL non-scrolling chrome &amp; scroll content heights against the target width (zero fixed overhead constants!)
    /// and positions the window in physical screen pixels via target monitor DPI + Win32 SetWindowPos.
    /// </summary>
    private void ApplyDockPosition()
    {
        var (waLeftDip, waTopDip, waWidthDip, waHeightDip, scaleX, scaleY) = GetCurrentScreenMetrics();

        ApplyMeasuredGeometryForWorkingArea(
            waLeftDip,
            waTopDip,
            waWidthDip,
            waHeightDip,
            scaleX,
            scaleY,
            _detailAnchorCursorXDip,
            applyWin32: true);
    }

    private (DisplayFormatter.HudHorizontalGeometry Horiz, DisplayFormatter.HudVerticalGeometry Vert)
        ApplyMeasuredGeometryForWorkingArea(
            double waLeftDip,
            double waTopDip,
            double waWidthDip,
            double waHeightDip,
            double scaleX,
            double scaleY,
            double? cursorXDip,
            bool applyWin32)
    {
        var mode = _viewState.Mode;
        var horiz = DisplayFormatter.ComputeHudHorizontalGeometry(
            mode,
            _settings.DockEdge,
            waLeftDip,
            waWidthDip,
            _settings.EdgeOffset,
            _settings.CollapsedWidth,
            _settings.ExpandedWidth,
            _settings.FontScale,
            _detailTempMinWidthDip,
            cursorXDip,
            _isDragging);

        Width = horiz.WidthDip;

        var narrow = Width < 400 * Scale;
        Grid.SetColumnSpan(SummaryPanel, narrow ? 2 : 1);
        Grid.SetRow(ControlPanel, narrow ? 1 : 0);
        Grid.SetColumn(ControlPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(ControlPanel, narrow ? 2 : 1);

        // Clear transient scroll limits before taking real WPF desired measurements
        CollapsedScroll.MaxHeight = double.PositiveInfinity;
        ExpandedScroll.MaxHeight = double.PositiveInfinity;

        var innerWidth = Math.Max(1.0, horiz.WidthDip - RootBorder.BorderThickness.Left - RootBorder.BorderThickness.Right);
        var unboundedSize = new Size(innerWidth, double.PositiveInfinity);

        double MeasureIfVisible(UIElement el)
        {
            if (el.Visibility != Visibility.Visible) return 0.0;
            if (ReferenceEquals(el, PeekFooterBar))
                BtnOpenDetail.ApplyTemplate();
            InvalidateMeasureTree(el);
            el.Measure(unboundedSize);
            return el.DesiredSize.Height;
        }

        var chromeHeightDip = FitFixedRows(mode, waHeightDip, MeasureIfVisible);

        double contentDesiredDip = 0.0;
        if (mode == HudViewMode.Peek && CollapsedScroll.Visibility == Visibility.Visible)
        {
            InvalidateMeasureTree(CollapsedScroll);
            CollapsedScroll.Measure(unboundedSize);
            contentDesiredDip = CollapsedScroll.DesiredSize.Height;
        }
        else if (mode == HudViewMode.Detail && ExpandedScroll.Visibility == Visibility.Visible)
        {
            InvalidateMeasureTree(ExpandedScroll);
            ExpandedScroll.Measure(unboundedSize);
            contentDesiredDip = Math.Min(ExpandedScroll.DesiredSize.Height, _settings.ExpandedMaxHeight);
        }

        var measuredDesiredHeightDip = chromeHeightDip + contentDesiredDip;

        var vert = DisplayFormatter.ComputeHudVerticalGeometry(
            mode,
            _settings.DockEdge,
            waHeightDip,
            _settings.EdgeOffset,
            _settings.ExpandedMaxHeight,
            measuredDesiredHeightDip,
            chromeHeightDip,
            _detailFloorHeightDip);

        MinHeight = vert.WindowMinHeightDip;
        MaxHeight = vert.WindowMaxHeightDip;
        CollapsedScroll.MaxHeight = vert.PeekScrollMaxHeightDip;
        ExpandedScroll.MaxHeight = vert.DetailScrollMaxHeightDip;

        // The probes above used an unbounded height and may have moved rows.
        // Reflow the final tree under the actual scroll and window constraints.
        InvalidateMeasureTree(RootBorder);

        if (!_isDragging)
        {
            var targetLeftPx = (int)Math.Round(horiz.LeftDip * scaleX);
            var targetTopPx = (int)Math.Round((waTopDip + vert.TopOffsetDip) * scaleY);

            var hwnd = applyWin32 ? new WindowInteropHelper(this).Handle : IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, targetLeftPx, targetTopPx, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else
            {
                Left = horiz.LeftDip;
                Top = waTopDip + vert.TopOffsetDip;
            }
        }

        return (horiz, vert);
    }

    // A font change dirties the leaf immediately, but its ancestors can still
    // report valid sizes until the dispatcher processes the measure queue.
    // Synchronous layout probes cannot wait for that asynchronous propagation.
    private static void InvalidateMeasureTree(DependencyObject root)
    {
        int count = root is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetChildrenCount(root) : 0;
        for (int i = 0; i < count; i++)
            InvalidateMeasureTree(VisualTreeHelper.GetChild(root, i));
        if (count == 0 && root is FrameworkElement or FrameworkContentElement)
        {
            // Templated controls may have logical content before their first layout.
            foreach (var child in LogicalTreeHelper.GetChildren(root))
                if (child is DependencyObject node) InvalidateMeasureTree(node);
        }
        if (root is UIElement element) element.InvalidateMeasure();
    }

    private double FitFixedRows(HudViewMode mode, double workHeight, Func<UIElement, double> measure)
    {
        // Probe the original sticky layout afresh. Only move the interactive toolbar
        // if its destination changes, preserving focus and an open source picker.
        static void Place(FrameworkElement element, System.Windows.Controls.Panel host, bool first = false)
        {
            if (element.Parent == host) return;
            ((System.Windows.Controls.Panel)element.Parent).Children.Remove(element);
            if (first) host.Children.Insert(0, element);
            else host.Children.Add(element);
        }

        Place(SummaryPanel, HeaderGrid, first: true);
        TxtOpenDetailLabel.Visibility = Visibility.Visible;
        CompactDetailLabel.Visibility = Visibility.Collapsed;

        double fixedHeight = RootBorder.Margin.Top + RootBorder.Margin.Bottom
            + RootBorder.BorderThickness.Top + RootBorder.BorderThickness.Bottom + measure(ToastBar);
        double header = measure(HeaderBar);
        double footer = measure(PeekFooterBar);
        double error = measure(ErrorBanner);
        double toolbar = measure(ExpandedToolbar);
        bool detail = mode == HudViewMode.Detail;
        bool peek = mode == HudViewMode.Peek;
        var viewer = detail ? ExpandedScroll : CollapsedScroll;
        var slot = detail ? DetailScrollHeader : PeekScrollHeader;

        // Budget for the actual viewport, including viewer padding and the four
        // DIPs reserved by ComputeHudVerticalGeometry for the scroll host.
        double inset = viewer.Margin.Top + viewer.Margin.Bottom + viewer.Padding.Top + viewer.Padding.Bottom + 4;
        double Available() => workHeight - fixedHeight - header - footer - error - toolbar - inset;
        const double detailReserve = 160;
        const double peekReserve = 100;
        double reserve = detail ? detailReserve : peekReserve;
        bool scrollToolbar = detail && Available() < reserve;
        Place(ExpandedToolbar, scrollToolbar ? DetailScrollHeader : RootLayoutGrid, first: scrollToolbar);
        double toolbarHeight = toolbar;
        if (scrollToolbar) toolbar = 0;

        // Keep the drag area and the four window controls fixed. Make room for
        // the collapse action as well as the list when the toolbar scrolls.
        if ((detail || peek) && Available() < Math.Max(reserve, scrollToolbar ? toolbarHeight : 0))
        {
            Place(SummaryPanel, slot);
            header = measure(HeaderBar);
        }
        bool scrollError = (detail || peek) && error > 0 && Available() < reserve;
        Place(ErrorBanner, scrollError ? slot : RootLayoutGrid);
        if (scrollError) error = 0;

        if (peek)
        {
            CollapsedScroll.Visibility = CollapsedProjectsList.Children.Count > 0 || slot.Children.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            if (Available() < reserve)
            {
                // Keep the full localized summary available on hover.
                TxtOpenDetailLabel.Visibility = Visibility.Collapsed;
                CompactDetailLabel.Visibility = Visibility.Visible;
                footer = measure(PeekFooterBar);
            }
        }

        // A direct Measure above can have used the wider sticky slot. Force
        // the scrolling content to measure at its final, padded viewport width.
        InvalidateMeasureTree(PeekScrollHeader);
        InvalidateMeasureTree(DetailScrollHeader);
        return fixedHeight + header + footer + error + toolbar;
    }

    private void CapturePeekGuardsBeforeOpeningDetail(double waLeftDip, double waWidthDip, double? cursorXDip)
    {
        // Floor height preserves Peek's vertical footprint so empty/short Detail never shrinks above pointer Y
        var currentPeekHeight = ActualHeight > 0
            ? ActualHeight
            : (RootBorder.ActualHeight > 0
                ? RootBorder.ActualHeight + RootBorder.Margin.Top + RootBorder.Margin.Bottom
                : RootBorder.DesiredSize.Height);
        if (currentPeekHeight > 0 && double.IsFinite(currentPeekHeight))
        {
            _detailFloorHeightDip = currentPeekHeight;
        }

        var maxScreenWidthDip = Math.Max(320.0, waWidthDip - 16.0);
        var peekEffectiveWidth = Math.Min(_settings.CollapsedWidth, maxScreenWidthDip);
        var detailBaseWidth = Math.Min(_settings.ExpandedWidth, maxScreenWidthDip);
        _detailTempMinWidthDip = DisplayFormatter.ComputeSideDetailCursorWidthDip(
            _settings.DockEdge,
            waLeftDip,
            waWidthDip,
            detailBaseWidth,
            peekEffectiveWidth,
            cursorXDip);

        // Capture Top narrow-Detail horizontal anchor ONCE on Peek -> Detail entry so Detail never drifts
        // with subsequent live cursor movement across refreshes, filter switches, or toasts.
        _detailAnchorCursorXDip = _settings.DockEdge == DockEdge.Top
                                  && _settings.ExpandedWidth < _settings.CollapsedWidth
                                  && cursorXDip is { } cx
                                  && double.IsFinite(cx)
            ? cx
            : null;
    }

    /// <summary>
    /// Runs the EXACT production rendering + real WPF Measure/Arrange pipeline offscreen (never calls Show())
    /// against an explicit synthetic WorkingArea so automated tests can assert sub-pixel screen coordinates.
    /// </summary>
    public OffscreenHudLayoutMetrics SimulateOffscreenLayoutForTest(
        MonitorSnapshot rawSnapshot,
        MonitorSettings settings,
        HudViewMode targetMode,
        double waLeftDip,
        double waTopDip,
        double waWidthDip,
        double waHeightDip,
        string activeFilter = "all",
        double? clickCursorXDip = null,
        bool transitionFromCurrentPeek = false)
    {
        _settings = settings.Clone();
        UiText.Apply(_settings.UiLanguage);
        _activeFilter = activeFilter;
        ApplyFontScaleToStaticChrome();

        if (transitionFromCurrentPeek && _viewState.Mode == HudViewMode.Peek && targetMode == HudViewMode.Detail)
        {
            CapturePeekGuardsBeforeOpeningDetail(waLeftDip, waWidthDip, clickCursorXDip);
            _viewState.OpenDetail();
        }
        else
        {
            ClearDetailSessionGuards();
            switch (targetMode)
            {
                case HudViewMode.Slim:
                    _viewState.OnHoverLeave(isBlockedByPopupOrDrag: false);
                    break;
                case HudViewMode.Peek:
                    if (_viewState.Mode == HudViewMode.Slim) _viewState.OnHoverEnter(hoverAutoExpandEnabled: true);
                    else if (_viewState.Mode == HudViewMode.Detail) _viewState.CollapseDetail();
                    break;
                case HudViewMode.Detail:
                    _viewState.OpenDetail();
                    break;
            }
        }

        SyncPanelsToViewMode();

        var preHoriz = DisplayFormatter.ComputeHudHorizontalGeometry(
            _viewState.Mode,
            _settings.DockEdge,
            waLeftDip,
            waWidthDip,
            _settings.EdgeOffset,
            _settings.CollapsedWidth,
            _settings.ExpandedWidth,
            _settings.FontScale,
            _detailTempMinWidthDip,
            _detailAnchorCursorXDip,
            isDragging: false);
        Width = preHoriz.WidthDip;

        _latestRawSnapshot = rawSnapshot;
        var stabilized = _orderStabilizer.Apply(rawSnapshot, _settings.BlockedAlwaysAboveNeedsAction);
        _latestSnapshot = stabilized;
        RenderSnapshot(stabilized);

        var (horiz, vert) = ApplyMeasuredGeometryForWorkingArea(
            waLeftDip,
            waTopDip,
            waWidthDip,
            waHeightDip,
            scaleX: 1.0,
            scaleY: 1.0,
            cursorXDip: _detailAnchorCursorXDip,
            applyWin32: false);

        // Execute real WPF Measure + Arrange on RootBorder constrained to exact [MinHeight, MaxHeight].
        // Run a second pass if template application changed DesiredSize during first layout.
        RootBorder.Measure(new Size(horiz.WidthDip, vert.WindowMaxHeightDip));
        var arrangedHeight = Math.Clamp(RootBorder.DesiredSize.Height, vert.WindowMinHeightDip, vert.WindowMaxHeightDip);
        RootBorder.Arrange(new Rect(0, 0, horiz.WidthDip, arrangedHeight));
        RootBorder.UpdateLayout();

        RootBorder.Measure(new Size(horiz.WidthDip, vert.WindowMaxHeightDip));
        var finalArrangedHeight = Math.Clamp(RootBorder.DesiredSize.Height, vert.WindowMinHeightDip, vert.WindowMaxHeightDip);
        if (Math.Abs(finalArrangedHeight - arrangedHeight) > 0.5)
        {
            arrangedHeight = finalArrangedHeight;
            RootBorder.Arrange(new Rect(0, 0, horiz.WidthDip, arrangedHeight));
            RootBorder.UpdateLayout();
        }

        var winTop = waTopDip + vert.TopOffsetDip;
        var winBottom = winTop + arrangedHeight;

        double btnTop = 0, btnBottom = 0, btnHeight = 0;
        var btnVisible = PeekFooterBar.Visibility == Visibility.Visible && BtnOpenDetail.Visibility == Visibility.Visible;
        if (btnVisible)
        {
            var pt = BtnOpenDetail.TransformToAncestor(RootBorder).Transform(new Point(0, 0));
            btnTop = winTop + pt.Y;
            btnHeight = BtnOpenDetail.ActualHeight;
            btnBottom = btnTop + btnHeight;
        }

        double expScrollBottom = 0;
        if (ExpandedScroll.Visibility == Visibility.Visible)
        {
            var pt = ExpandedScroll.TransformToAncestor(RootBorder).Transform(new Point(0, 0));
            expScrollBottom = winTop + pt.Y + ExpandedScroll.ActualHeight;
        }

        double minTitleWidth = double.MaxValue;
        bool anyTimerClipped = false;
        if (_viewState.Mode == HudViewMode.Detail)
        {
            InspectDetailVisualTree(RootBorder, RootBorder, horiz.WidthDip, ref minTitleWidth, ref anyTimerClipped);
        }
        if (minTitleWidth == double.MaxValue) minTitleWidth = 0;

        return new OffscreenHudLayoutMetrics(
            _viewState.Mode,
            horiz.LeftDip,
            winTop,
            horiz.WidthDip,
            arrangedHeight,
            winBottom,
            btnVisible,
            btnTop,
            btnBottom,
            btnHeight,
            expScrollBottom,
            minTitleWidth,
            anyTimerClipped);
    }

    private static void InspectDetailVisualTree(
        DependencyObject node,
        Visual ancestorRoot,
        double containerWidthDip,
        ref double minTitleWidth,
        ref bool anyTimerClipped)
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is TextBlock tb)
            {
                if (tb.Tag as string == "ThreadTitleText")
                {
                    if (tb.ActualWidth < minTitleWidth) minTitleWidth = tb.ActualWidth;
                }
                else if (tb.Tag as string == "ThreadTimerText")
                {
                    var rightEdgeX = tb.TransformToAncestor(ancestorRoot).Transform(new Point(tb.ActualWidth, 0)).X;
                    tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var contentDesiredW = tb.DesiredSize.Width - tb.Margin.Left - tb.Margin.Right;
                    if (tb.ActualWidth + 1.0 < contentDesiredW || rightEdgeX > containerWidthDip + 0.5)
                    {
                        anyTimerClipped = true;
                    }
                }
            }
            InspectDetailVisualTree(child, ancestorRoot, containerWidthDip, ref minTitleWidth, ref anyTimerClipped);
        }
    }

    private void UpdatePinButtonStyle()
    {
        BtnPin.Foreground = _viewState.IsPinned
            ? MakeBrush("#38BDF8")
            : MakeBrush("#94A3B8");
        BtnPin.Background = _viewState.IsPinned
            ? MakeBrush("#1E3A5F")
            : Brushes.Transparent;
    }

    private void RenderUnknownErrorState(MonitorSnapshot failedSnap)
    {
        _liveTimerTargets.Clear();
        _relativeAgoTargets.Clear();

        TxtBlockedCount.Text = "?";
        TxtActionCount.Text = "?";
        TxtWorkingCount.Text = "?";
        TxtWorkingLabel.Text = L("Running");
        TxtProjectCount.Text = L("UnknownProjects");
        TxtLastSync.Text = L("FailedAt", failedSnap.CapturedAt.ToLocalTime());

        PillBlocked.Opacity = 0.65;
        PillAction.Opacity = 0.65;
        PillWorking.Opacity = 0.65;
        GlobalPulseDot.Fill = MakeBrush("#D97706");

        CollapsedProjectsList.Children.Clear();
        CollapsedScroll.Visibility = Visibility.Collapsed;
        TxtOpenDetailLabel.Text = L("DbPending");

        ExpandedProjectsList.Children.Clear();
        ExpandedProjectsList.Children.Add(new TextBlock
        {
            Text = L("FirstFailure"),
            Foreground = MakeBrush("#FDE68A"),
            FontSize = Fs(13.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 20)
        });
    }

    private void RenderSnapshot(MonitorSnapshot snap)
    {
        _liveTimerTargets.Clear();
        _relativeAgoTargets.Clear();
        var now = DateTimeOffset.UtcNow;

        var s = snap.Summary;
        TxtBlockedCount.Text = s.BlockedCount.ToString();
        TxtActionCount.Text = s.NeedsActionCount.ToString();
        TxtWorkingCount.Text = s.WorkingCount.ToString();
        TxtWorkingLabel.Text = s.ActiveSubagentCount > 0 ? L("RunningSubs", s.ActiveSubagentCount) : L("Running");
        TxtProjectCount.Text = L("Projects", s.ActiveProjectCount);
        TxtLastSync.Text = _syncError != null ? L("Disconnected") : L("SyncAt", snap.CapturedAt.ToLocalTime());

        PillBlocked.Opacity = s.BlockedCount > 0 ? 1.0 : 0.42;
        PillAction.Opacity = s.NeedsActionCount > 0 ? 1.0 : 0.42;
        PillWorking.Opacity = s.WorkingCount > 0 ? 1.0 : 0.45;

        GlobalPulseDot.Fill = s.BlockedCount > 0 ? MakeBrush("#EF4444")
            : s.NeedsActionCount > 0 ? MakeBrush("#F59E0B")
            : s.WorkingCount > 0 ? MakeBrush("#38BDF8")
            : MakeBrush("#64748B");

        SyncEnvironmentFilter(snap);
        UpdateFilterButtonStyles();

        if (_viewState.Mode == HudViewMode.Peek)
        {
            RenderPeekList(snap, now);
        }
        else if (_viewState.Mode == HudViewMode.Detail)
        {
            RenderExpandedList(snap, now);
        }
    }

    private void RenderPeekList(MonitorSnapshot snap, DateTimeOffset now)
    {
        CollapsedProjectsList.Children.Clear();
        var maxN = _settings.CollapsedMaxProjects;
        var total = snap.Projects.Count;

        if (maxN <= 0 || total == 0)
        {
            CollapsedScroll.Visibility = Visibility.Collapsed;
            CollapsedProjectsList.Columns = 1;
            TxtOpenDetailLabel.Text = total == 0
                ? L("NoProjects")
                : L("AllProjects", total);
            return;
        }

        CollapsedScroll.Visibility = Visibility.Visible;
        var topProjects = snap.Projects.Take(maxN).ToList();
        var effectiveWidthDip = Width > 0 && double.IsFinite(Width) ? Width : _settings.CollapsedWidth;
        var cols = DisplayFormatter.ComputeCollapsedColumns(_settings.DockEdge, effectiveWidthDip, _settings.FontScale, topProjects.Count);
        CollapsedProjectsList.Columns = cols;

        foreach (var proj in topProjects)
        {
            CollapsedProjectsList.Children.Add(BuildPeekProjectCard(proj, now, isMultiColumn: cols > 1));
        }

        var remaining = total - topProjects.Count;
        if (remaining > 0)
        {
            var restOnline = snap.Projects.Skip(maxN).Where(p => p.Source?.Offline != true).ToList();
            var extraBlocked = restOnline.Sum(p => p.VisibleThreads.Count(t => t.HasBlockedAttention));
            var extraAction = restOnline.Sum(p => p.VisibleThreads.Count(t => t.HasAttention && !t.HasBlockedAttention));
            var extraWorking = restOnline.Sum(p => p.ActiveWorkingThreads.Count);
            var extraParts = new List<string>();
            if (extraBlocked > 0) extraParts.Add(L("MoreBlocked", extraBlocked));
            if (extraAction > 0) extraParts.Add(L("MoreAction", extraAction));
            if (extraWorking > 0) extraParts.Add(L("MoreRunning", extraWorking));
            var extraSuffix = extraParts.Count > 0 ? L("Includes", string.Join(" / ", extraParts)) : "";

            TxtOpenDetailLabel.Text = L("More", total, remaining, extraSuffix);
        }
        else
        {
            TxtOpenDetailLabel.Text = L("Detail");
        }
    }

    private static string PeekLabel(ThreadItem row, string project) =>
        DisplayFormatter.FormatPeekThreadLabel(row.Source?.Remote == true
            ? row with { Title = DisplayMetadata(row.Title) } : row, project);

    private UIElement BuildPeekProjectCard(ProjectItem proj, DateTimeOffset now, bool isMultiColumn)
    {
        if (proj.Source?.Remote == true) proj = proj with { Title = DisplayMetadata(proj.Title) };
        var accent = ProjectAccentBrush(proj);

        var rowBorder = new Border
        {
            Background = MakeBrush("#171D2B"),
            BorderBrush = MakeBrush("#232C3F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Margin = isMultiColumn ? new Thickness(3, 0, 3, 4) : new Thickness(0, 0, 0, 5),
            Padding = new Thickness(0, 6, 9, 6),
            Cursor = proj.Source?.Remote != true && proj.PrimaryThread is not null ? Cursors.Hand : Cursors.Arrow,
            ContextMenu = BuildProjectContextMenu(proj)
        };

        if (proj.Source?.Remote != true && proj.PrimaryThread is { } focusThread)
        {
            rowBorder.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                FocusDesktopAndToast(focusThread.Title);
            };
        }

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var bar = new Border
        {
            Background = accent,
            CornerRadius = new CornerRadius(3, 0, 0, 3),
            Margin = new Thickness(0, -6, 0, -6)
        };
        Grid.SetColumn(bar, 0);
        outerGrid.Children.Add(bar);

        var bodyStack = new StackPanel
        {
            Margin = new Thickness(9, 0, 0, 0)
        };

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleTextBlock = new TextBlock
        {
            Foreground = MakeBrush("#F1F5F9"),
            FontWeight = FontWeights.SemiBold,
            FontSize = Fs(14.5),
            TextWrapping = TextWrapping.Wrap,
            ToolTip = proj.Source?.Remote != true && proj.PrimaryThread is not null ? L("FocusTip", proj.Title, proj.PrimaryThread.Title) : proj.Title,
            VerticalAlignment = VerticalAlignment.Center
        };
        AddEnvironment(titleTextBlock, proj);
        titleTextBlock.Inlines.Add(new Run(proj.Title));
        if (_settings.WorkCharterModeEnabled) titleTextBlock.Inlines.Add(new InlineUIContainer(
            CreateChip(proj.CharterMode, "#1F293B", "#94A3B8", Fs(11), new Thickness(5, 0, 0, 0)))
        {
            BaselineAlignment = BaselineAlignment.Center
        });
        Grid.SetColumn(titleTextBlock, 0);
        topRow.Children.Add(titleTextBlock);

        var rightPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        var primary = proj.PrimaryThread;

        if (proj.Source is { Offline: true } stale)
        {
            rowBorder.Opacity = 0.62;
            rightPanel.Children.Add(new TextBlock { Text = OfflineText(stale), TextWrapping = TextWrapping.Wrap,
                Foreground = MakeBrush("#CBD5E1"), FontSize = Fs(12) });
        }
        else if (proj.Bucket == ProjectBucket.Attention)
        {
            var allAttThreads = proj.VisibleThreads.Where(t => t.PrimaryAttention is not null).ToList();
            var topLevelAtt = allAttThreads.Where(t => t.Role != ThreadRole.Subagent && string.IsNullOrEmpty(t.ParentThreadId)).ToList();
            var attThreads = topLevelAtt.Count > 0 ? topLevelAtt : allAttThreads;
            foreach (var attThread in attThreads)
            {
                var att = attThread.PrimaryAttention!;
                var threadLabel = PeekLabel(attThread, proj.Title);
                var isRed = att.Severity == AttentionSeverity.Blocked;
                var badgeBg = isRed ? "#33141B" : "#332410";
                var badgeFg = isRed ? "#FCA5A5" : "#FCD34D";
                var badgeBorder = isRed ? MakeBrush("#EF4444") : MakeBrush("#F59E0B");
                var extraAtt = attThread.AttentionItems.Count > 1 ? $" (+{attThread.AttentionItems.Count - 1})" : "";

                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = MakeBrush(badgeFg),
                    FontSize = Fs(13),
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI")
                };

                var prefix = $"{threadLabel} {AlertText(attThread, att)}{extraAtt} · ";
                if (IsLiveWaitingKind(att.Kind))
                {
                    tb.Text = prefix + DisplayFormatter.FormatElapsed(att.OccurredAt, now);
                    _liveTimerTargets.Add((tb, att.OccurredAt, prefix));
                }
                else
                {
                    tb.Text = prefix + DisplayFormatter.FormatRelativeAgo(att.OccurredAt, now);
                    _relativeAgoTargets.Add((tb, att.OccurredAt, prefix));
                }

                var badge = new Border
                {
                    Background = MakeBrush(badgeBg),
                    BorderBrush = badgeBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(0, 1, 4, 1),
                    Cursor = attThread.Source?.Remote != true ? Cursors.Hand : Cursors.Arrow,
                    ToolTip = string.IsNullOrWhiteSpace(att.Detail) ? $"{attThread.Title} · {att.Label}" : $"{attThread.Title}\n{att.Detail}",
                    Child = tb
                };
                if (attThread.Source?.Remote != true)
                {
                    var targetTitle = attThread.Title;
                    badge.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        FocusDesktopAndToast(targetTitle);
                    };
                }
                rightPanel.Children.Add(badge);
            }
        }
        else if (proj.ActiveWorkingThreads.Count == 0)
        {
            var tb = new TextBlock
            {
                Foreground = MakeBrush("#94A3B8"),
                FontSize = Fs(12.5)
            };
            var prefix = $"{proj.HeadlineLabel} · ";
            tb.Text = prefix + DisplayFormatter.FormatRelativeAgo(proj.PriorityTimestamp, now);
            _relativeAgoTargets.Add((tb, proj.PriorityTimestamp, prefix));
            rightPanel.Children.Add(tb);
        }

        if (isMultiColumn || Width < 580 * Scale || proj.Source?.Offline == true || rightPanel.Children.Count > 1)
        {
            StackHeader(topRow, rightPanel);
        }
        else Grid.SetColumn(rightPanel, 1);
        topRow.Children.Add(rightPanel);
        bodyStack.Children.Add(topRow);

        var topLevelWorking = proj.ActiveWorkingThreads.Where(t => t.Role != ThreadRole.Subagent && string.IsNullOrEmpty(t.ParentThreadId)).ToList();
        if (topLevelWorking.Count > 0)
        {
            var timersPanel = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 4, 0, 0)
            };

            foreach (var wt in topLevelWorking)
            {
                var threadLabel = _settings.WorkCharterModeEnabled && wt.Role == ThreadRole.Reviewer
                    ? L("Review")
                    : PeekLabel(wt, proj.Title);
                var prefix = wt.ActiveSubagents.Count > 0
                    ? L("Agents", threadLabel, wt.ActiveSubagents.Count)
                    : $"{threadLabel} ";

                var subTooltip = wt.ActiveSubagents.Count > 0
                    ? L("AgentList") + string.Join("\n", wt.ActiveSubagents.Select(s => $"  • [{s.OriginBadge}] {s.Title} ({DisplayFormatter.FormatElapsed(s.StartedAt, now)})"))
                    : "";

                var pill = new Border
                {
                    Background = MakeBrush("#10253E"),
                    BorderBrush = MakeBrush("#1D4ED8"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(0, 1, 5, 1),
                    ToolTip = $"{wt.Title}{subTooltip}"
                };
                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = MakeBrush("#7DD3FC"),
                    FontSize = Fs(13),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI")
                };
                if (wt.ExecutionStartedAt is not null)
                {
                    tb.Text = prefix + DisplayFormatter.FormatElapsed(wt.ExecutionStartedAt, now);
                    _liveTimerTargets.Add((tb, wt.ExecutionStartedAt.Value, prefix));
                }
                else
                {
                    tb.Text = prefix + wt.ExecutionLabel;
                }
                pill.Child = tb;
                timersPanel.Children.Add(pill);
            }

            bodyStack.Children.Add(timersPanel);
        }

        Grid.SetColumn(bodyStack, 1);
        outerGrid.Children.Add(bodyStack);

        rowBorder.Child = outerGrid;
        return rowBorder;
    }

    private void RenderExpandedList(MonitorSnapshot snap, DateTimeOffset now)
    {
        ExpandedProjectsList.Children.Clear();

        var projects = snap.Projects.AsEnumerable();
        if (_environmentFilter != null) projects = projects.Where(p => p.Source?.Id == _environmentFilter);
        if (_activeFilter == "attention")
        {
            projects = projects.Where(p => p.VisibleThreads.Any(t => t.HasAttention));
        }
        else if (_activeFilter == "working")
        {
            projects = projects.Where(p => p.VisibleThreads.Any(t => t.IsActivelyExecuting));
        }

        var list = projects.ToList();
        if (list.Count == 0)
        {
            ExpandedProjectsList.Children.Add(new TextBlock
            {
                Text = _activeFilter == "all" ? L("Empty") : L("NoMatches"),
                Foreground = MakeBrush("#94A3B8"),
                FontSize = Fs(13.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 20)
            });
            return;
        }

        var effectiveDetailWidth = Width > 0 && double.IsFinite(Width) ? Width : _settings.ExpandedWidth;
        var useStackedThreadHeader = DisplayFormatter.ShouldUseStackedThreadHeader(effectiveDetailWidth, _settings.FontScale);

        foreach (var proj in list)
        {
            ExpandedProjectsList.Children.Add(BuildExpandedProjectCard(proj, snap, now, useStackedThreadHeader));
        }
    }

    private UIElement BuildExpandedProjectCard(ProjectItem proj, MonitorSnapshot snap, DateTimeOffset now, bool useStackedHeader)
    {
        if (proj.Source?.Remote == true) proj = proj with { Title = DisplayMetadata(proj.Title) };
        var accent = ProjectAccentBrush(proj);

        var card = new Border
        {
            Background = MakeBrush("#161B27"),
            BorderBrush = MakeBrush("#252F44"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 0, 9),
            Padding = new Thickness(0)
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftStrip = new Border
        {
            Background = accent,
            CornerRadius = new CornerRadius(8, 0, 0, 8)
        };
        Grid.SetColumn(leftStrip, 0);
        outer.Children.Add(leftStrip);

        var content = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };

        var titleTb = new TextBlock
        {
            Foreground = MakeBrush("#F8FAFC"),
            FontWeight = FontWeights.Bold,
            FontSize = Fs(15.5),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        AddEnvironment(titleTb, proj);
        titleTb.Inlines.Add(new Run(proj.Title));
        if (_settings.WorkCharterModeEnabled) titleTb.Inlines.Add(new InlineUIContainer(
            CreateChip(proj.CharterMode, "#1F2A3E", "#94A3B8", Fs(11.5), new Thickness(8, 0, 0, 0)))
        {
            BaselineAlignment = BaselineAlignment.Center
        });
        if (_settings.WorkCharterModeEnabled && proj.IsReviewOnlyProgress)
        {
            titleTb.Inlines.Add(new InlineUIContainer(
                CreateChip(L("OnlyReview"), "#0F2B3D", "#38BDF8", Fs(11.5), new Thickness(6, 0, 0, 0)))
            {
                BaselineAlignment = BaselineAlignment.Center
            });
        }
        var header = new AdaptiveRowPanel(null, titleTb, useStackedHeader || proj.Source?.Offline == true, wrapTitle: true)
        {
            Margin = new Thickness(0, 0, 0, 6),
            Background = Brushes.Transparent,
            ContextMenu = BuildProjectContextMenu(proj)
        };
        if (_settings.WorkCharterModeEnabled && proj.HiddenReviewerThreads.Count + proj.RemoteHiddenCount > 0)
        {
            header.Children.Add(new TextBlock
            {
                Text = L("HiddenCount", proj.HiddenReviewerThreads.Count + proj.RemoteHiddenCount),
                Foreground = MakeBrush("#64748B"),
                FontSize = Fs(12),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = proj.Source?.Remote == true ? L("HiddenSource") : L("HiddenInfo")
            });
        }
        var headerTimeTb = new TextBlock
        {
            Text = DisplayFormatter.FormatRelativeAgo(proj.PriorityTimestamp, now),
            Foreground = MakeBrush("#94A3B8"),
            FontSize = Fs(12),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (proj.Source is { Offline: true } stale)
        {
            card.Opacity = 0.62;
            headerTimeTb.Text = OfflineText(stale);
            headerTimeTb.TextWrapping = TextWrapping.Wrap;
        }
        else _relativeAgoTargets.Add((headerTimeTb, proj.PriorityTimestamp, ""));
        header.Children.Add(headerTimeTb);
        content.Children.Add(header);

        var threadsToShow = proj.VisibleThreads.AsEnumerable();
        if (_activeFilter == "attention")
            threadsToShow = threadsToShow.Where(t => t.HasAttention);
        else if (_activeFilter == "working")
            threadsToShow = threadsToShow.Where(t => t.IsActivelyExecuting);

        foreach (var thread in threadsToShow)
        {
            content.Children.Add(BuildThreadRow(thread, snap, now, useStackedHeader));
        }

        Grid.SetColumn(content, 1);
        outer.Children.Add(content);
        card.Child = outer;
        return card;
    }

    private UIElement BuildThreadRow(ThreadItem t, MonitorSnapshot snap, DateTimeOffset now, bool useStackedHeader)
    {
        if (t.Source?.Remote == true)
            t = t with { Title = DisplayMetadata(t.Title), ModelShort = DisplayMetadata(t.ModelShort) };
        var isDim = t.Bucket == ProjectBucket.Standby;

        var container = new Border
        {
            Background = t.HasBlockedAttention ? MakeBrush("#23131A")
                       : t.HasAttention ? MakeBrush("#211C13")
                       : t.IsActivelyExecuting ? MakeBrush("#111F33")
                       : MakeBrush("#131823"),
            BorderBrush = t.HasBlockedAttention ? MakeBrush("#5C1D28")
                        : t.HasAttention ? MakeBrush("#523C16")
                        : t.IsActivelyExecuting ? MakeBrush("#1E3A63")
                        : MakeBrush("#1E2636"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 0, 0, 5),
            Opacity = isDim ? 0.88 : 1.0,
            ContextMenu = BuildThreadContextMenu(t, snap)
        };

        var stack = new StackPanel();

        var roleText = DisplayFormatter.RoleBadgeText(t.Role);
        var (roleBg, roleFg) = RoleColors(t.Role, t.IsAgyOrchestratorModel);
        var rolePill = CreateChip(roleText, roleBg, roleFg, Fs(11.5), new Thickness(0, 0, 7, 0));
        rolePill.ToolTip = t.Source?.Remote == true ? L("Remote") : t.IsRoleConfirmed ? L("RoleTip", roleText) : L("RoleNormal");

        var titleText = new TextBlock
        {
            Tag = "ThreadTitleText",
            Text = t.Title,
            Foreground = isDim ? MakeBrush("#CBD5E1") : MakeBrush("#F8FAFC"),
            FontSize = Fs(14),
            FontWeight = !isDim ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = useStackedHeader ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = useStackedHeader ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = t.Source?.Remote == true ? t.Title : L("ThreadInfo", t.Title, t.ModelRaw, t.Branch ?? L("MainFolder"))
        };

        // Build orthogonal Model + Execution Timer + Attention Badge controls once
        var modelChip = CreateModelChip(t.ModelShort, "#1C2434", "#94A3B8", Fs(11.5), new Thickness(0, 1, 6, 1));

        TextBlock? execTb = null;
        if (t.IsActivelyExecuting)
        {
            execTb = new TextBlock
            {
                Tag = "ThreadTimerText",
                Foreground = MakeBrush("#38BDF8"),
                FontSize = Fs(13),
                FontWeight = FontWeights.SemiBold,
                FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, t.HasAttention ? 8 : 0, 1)
            };
            if (t.ExecutionStartedAt is not null)
            {
                var prefix = t.ExecutionLabel + (useStackedHeader ? "\n" : " ");
                execTb.Text = prefix + DisplayFormatter.FormatElapsed(t.ExecutionStartedAt, now);
                _liveTimerTargets.Add((execTb, t.ExecutionStartedAt.Value, prefix));
            }
            else
            {
                execTb.Text = t.ExecutionLabel;
            }
        }

        TextBlock? attTb = null;
        TextBlock? idleTb = null;
        if (t.PrimaryAttention is { } primaryAtt)
        {
            var isRed = primaryAtt.Severity == AttentionSeverity.Blocked;
            var attBrush = isRed ? MakeBrush("#EF4444") : (DispositionPolicy.Smart(primaryAtt.Kind) && t.IsUnread ? MakeBrush("#FACC15") : MakeBrush("#F59E0B"));
            var extraCount = t.AttentionItems.Count > 1 ? $" (+{t.AttentionItems.Count - 1})" : "";
            attTb = new TextBlock
            {
                Tag = "ThreadTimerText",
                Foreground = attBrush,
                FontSize = Fs(13),
                FontWeight = FontWeights.SemiBold,
                FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1),
                ToolTip = string.Join("\n", t.AttentionItems.Select(a =>
                    $"• {a.Label} ({DisplayFormatter.FormatRelativeAgo(a.OccurredAt, now)}){(string.IsNullOrWhiteSpace(a.Detail) ? "" : ": " + a.Detail)}"))
            };

            // Keep each clock intact. The existing timer measurement also checks the label line.
            string separator = useStackedHeader ? "\n" : " ";
            if (IsLiveWaitingKind(primaryAtt.Kind))
            {
                var prefix = $"{AlertText(t,primaryAtt)}{extraCount}{separator}";
                attTb.Text = prefix + DisplayFormatter.FormatElapsed(primaryAtt.OccurredAt, now);
                _liveTimerTargets.Add((attTb, primaryAtt.OccurredAt, prefix));
            }
            else
            {
                var prefix = $"{AlertText(t,primaryAtt)}{extraCount}" + (useStackedHeader ? separator : " · ");
                attTb.Text = prefix + DisplayFormatter.FormatRelativeAgo(primaryAtt.OccurredAt, now);
                _relativeAgoTargets.Add((attTb, primaryAtt.OccurredAt, prefix));
            }
        }
        else if (!t.IsActivelyExecuting)
        {
            idleTb = new TextBlock
            {
                Foreground = MakeBrush("#94A3B8"),
                FontSize = Fs(12.5),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1)
            };
            var prefix = t.IsSuppressedByUser ? L("DonePrefix") : L("ReadPrefix");
            idleTb.Text = prefix + DisplayFormatter.FormatRelativeAgo(t.PriorityTimestamp, now);
            if (t.Source?.Offline == true)
                idleTb.Text = t.FrozenElapsed is { } elapsed ? L("LastRun") + DisplayFormatter.FormatElapsed(now - elapsed, now) : L("Offline");
            else _relativeAgoTargets.Add((idleTb, t.PriorityTimestamp, prefix));
        }

        var threadHeader = new AdaptiveRowPanel(rolePill, titleText, useStackedHeader);
        threadHeader.Children.Add(modelChip);
        if (execTb != null) threadHeader.Children.Add(execTb);
        if (attTb != null) threadHeader.Children.Add(attTb);
        if (idleTb != null) threadHeader.Children.Add(idleTb);
        stack.Children.Add(threadHeader);

        if (t.Source?.Offline == true)
        {
            foreach (var label in t.OfflineAttentionLabels)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = L("History", label),
                    Foreground = MakeBrush("#A6B4C8"),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = Fs(12.5),
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
        }

        // Active Subagents (with independent live work clocks!)
        foreach (var sub in t.ActiveSubagents)
        {
            var leftSub = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            leftSub.Children.Add(new TextBlock { Text = "↳ ", Foreground = MakeBrush("#38BDF8"), FontSize = Fs(13) });
            var originBg = sub.Origin == "provider_native" ? "#1E293B" : "#172554";
            var originFg = sub.Origin == "provider_native" ? "#C4B5FD" : "#93C5FD";
            leftSub.Children.Add(CreateChip(sub.OriginBadge, originBg, originFg, Fs(11.5), new Thickness(0, 0, 6, 0)));

            var subTitle = new TextBlock
            {
                Text = sub.Title,
                Foreground = MakeBrush("#E2E8F0"),
                FontSize = Fs(13),
                TextWrapping = useStackedHeader ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextTrimming = useStackedHeader ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var subRow = new AdaptiveRowPanel(leftSub, subTitle, useStackedHeader)
            {
                Margin = new Thickness(14, 5, 0, 0)
            };
            subRow.Children.Add(CreateModelChip(sub.ModelLabel, "#1E2636", "#94A3B8", Fs(11), new Thickness(0, 0, 6, 0)));

            var subTimerTb = new TextBlock
            {
                Foreground = MakeBrush("#38BDF8"),
                FontSize = Fs(13),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (sub.StartedAt is not null)
            {
                subTimerTb.Text = DisplayFormatter.FormatElapsed(sub.StartedAt, now);
                _liveTimerTargets.Add((subTimerTb, sub.StartedAt.Value, ""));
            }
            else
            {
                subTimerTb.Text = L("Active");
            }
            subRow.Children.Add(subTimerTb);
            stack.Children.Add(subRow);
        }

        // Non-subagent pending background tasks
        foreach (var bg in t.PendingBackgroundTasks.Take(2))
        {
            stack.Children.Add(new TextBlock
            {
                Text = L("Background", bg.Kind, bg.Description),
                Foreground = MakeBrush("#7DD3FC"),
                FontSize = Fs(12.5),
                Margin = new Thickness(14, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        // Blocked alert details
        var blockedDetails = t.AttentionItems
            .Where(a => a.Severity == AttentionSeverity.Blocked && !string.IsNullOrWhiteSpace(a.Detail))
            .Take(2)
            .ToList();
        foreach (var bd in blockedDetails)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"• {bd.Label}：{bd.Detail}",
                Foreground = MakeBrush("#FCA5A5"),
                FontSize = Fs(13.5),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 5, 0, 0)
            });
        }

        // Always show tail excerpt on completed/stopped threads (both Attention AND Standby!)
        if (!t.IsActivelyExecuting && !string.IsNullOrWhiteSpace(t.LastMessageExcerpt))
        {
            stack.Children.Add(new TextBlock
            {
                Text = t.LastMessageExcerpt,
                Foreground = t.HasAttention ? MakeBrush("#CBD5E1") : MakeBrush("#94A3B8"),
                FontSize = Fs(13.5),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 5, 0, 0),
                ToolTip = string.IsNullOrWhiteSpace(t.LastMessageTailTooltip) ? t.LastMessageExcerpt : t.LastMessageTailTooltip
            });
        }

        if (t.Source?.Remote == true)
        {
            if (t.RemoteBackgroundCount > 0)
                stack.Children.Add(new TextBlock { Text = L("TaskCount", t.RemoteBackgroundCount), Foreground = MakeBrush("#94A3B8") });
            var copy = new Button { Content = L("Copy"), Style = (Style)FindResource("TinyActionButton"),
                HorizontalAlignment = HorizontalAlignment.Right, FontSize = Fs(12) };
            copy.Click += (_, _) => T3WindowBridge.CopyTextSafe(t.Title);
            var remoteButtons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            remoteButtons.Children.Add(copy);
            AddActions(remoteButtons,t,snap);
            stack.Children.Add(remoteButtons);
            container.Child = stack;
            return container;
        }

        // Footer action bar
        var branch = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(t.Branch) ? "" : $"⎇ {t.Branch}",
            ToolTip = t.Branch,
            Visibility = string.IsNullOrWhiteSpace(t.Branch) ? Visibility.Collapsed : Visibility.Visible,
            Foreground = MakeBrush("#94A3B8"),
            FontSize = Fs(12),
            VerticalAlignment = VerticalAlignment.Center
        };
        var actionBar = new AdaptiveRowPanel(null, branch, useStackedHeader, rightAlign: true)
        {
            Margin = new Thickness(0, 6, 0, 0)
        };
        var actionBtnFontSize = Fs(12);

        var btnWeb = new Button { Content = L("Web"), FontSize = actionBtnFontSize, Style = (Style)FindResource("TinyActionButton"), Margin = new Thickness(0, 1, 5, 1) };
        btnWeb.Click += (_, _) => T3WindowBridge.OpenInT3Web(snap.T3Origin, snap.EnvironmentId, t.ThreadId);
        actionBar.Children.Add(btnWeb);

        var btnDesk = new Button { Content = L("Focus"), FontSize = actionBtnFontSize, ToolTip = L("CopyTip"), Style = (Style)FindResource("TinyActionButton"), Margin = new Thickness(0, 1, 5, 1) };
        btnDesk.Click += (_, _) => FocusDesktopAndToast(t.Title);
        actionBar.Children.Add(btnDesk);

        AddActions(actionBar,t,snap);
        stack.Children.Add(actionBar);

        container.Child = stack;
        return container;
    }

    private ContextMenu BuildHeaderContextMenu()
    {
        var ctx = new ContextMenu();
        ctx.Opened += (_, _) => _isContextMenuOpen = true;
        ctx.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            if (!IsMouseOver && !_viewState.IsPinned && _viewState.Mode != HudViewMode.Slim)
                _hoverCollapseTimer.Start();
        };

        var miResetOrder = new MenuItem { Header = L("ResetOrder") };
        miResetOrder.Click += (_, _) => ResetProjectOrder();
        ctx.Items.Add(miResetOrder);

        var miRefresh = new MenuItem { Header = L("RefreshMenu") };
        miRefresh.Click += (_, _) =>
        {
            RequestRefreshNow();
            ShowToast(L("Refreshed"));
        };
        ctx.Items.Add(miRefresh);

        ctx.Items.Add(new Separator());

        var miSettings = new MenuItem { Header = L("SettingsMenu") };
        miSettings.Click += (_, _) => OpenSettingsDialog();
        ctx.Items.Add(miSettings);

        return ctx;
    }

    private static void StackHeader(Grid grid, FrameworkElement metadata)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(metadata, 1);
        Grid.SetColumnSpan(metadata, 2);
        Grid.SetColumnSpan(grid.Children[0], 2);
    }

    private ContextMenu CopyMenu(string title)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => _isContextMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            if (!IsMouseOver && !_viewState.IsPinned) _hoverCollapseTimer.Start();
        };
        var copy = new MenuItem { Header = L("Copy") };
        copy.Click += (_, _) => T3WindowBridge.CopyTextSafe(title);
        menu.Items.Add(copy);
        return menu;
    }

    private ContextMenu BuildProjectContextMenu(ProjectItem proj)
    {
        if (proj.Source?.Remote == true) return CopyMenu(proj.PrimaryThread?.Title ?? proj.Title);
        var ctx = new ContextMenu();
        ctx.Opened += (_, _) => _isContextMenuOpen = true;
        ctx.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            if (!IsMouseOver && !_viewState.IsPinned && _viewState.Mode != HudViewMode.Slim)
                _hoverCollapseTimer.Start();
        };

        var hasExplicit = _settings.ProjectModes.TryGetValue(proj.ProjectId, out var curMode);
        void AddModeItem(string label, string? modeVal)
        {
            var mi = new MenuItem
            {
                Header = label,
                IsChecked = modeVal is null ? !hasExplicit : (hasExplicit && string.Equals(curMode, modeVal, StringComparison.Ordinal))
            };
            mi.Click += (_, _) => SetProjectMode(proj.ProjectId, proj.Title, modeVal);
            ctx.Items.Add(mi);
        }

        if (_settings.WorkCharterModeEnabled)
        {
            AddModeItem(L("TeamA"), "Team+A");
            AddModeItem(L("Team"), "Team");
            AddModeItem(L("Direct"), "Direct");
            AddModeItem(L("DefaultMode"), null);
            ctx.Items.Add(new Separator());
    
        }
        var miResetOrder = new MenuItem { Header = L("ResetOrder") };
        miResetOrder.Click += (_, _) => ResetProjectOrder();
        ctx.Items.Add(miResetOrder);

        var miManage = new MenuItem { Header = L("Mappings") };
        miManage.Click += (_, _) => OpenSettingsDialog(initialTabIndex: 1);
        ctx.Items.Add(miManage);

        return ctx;
    }

    private ContextMenu BuildThreadContextMenu(ThreadItem t, MonitorSnapshot snap)
    {
        if (t.Source?.Remote == true)
        {
            var remote = CopyMenu(t.Title);
            AddActions(remote,t,snap);
            return remote;
        }
        var ctx = new ContextMenu();
        ctx.Opened += (_, _) => _isContextMenuOpen = true;
        ctx.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            if (!IsMouseOver && !_viewState.IsPinned && _viewState.Mode != HudViewMode.Slim)
                _hoverCollapseTimer.Start();
        };

        var miWeb = new MenuItem { Header = L("OpenWeb") };
        miWeb.Click += (_, _) => T3WindowBridge.OpenInT3Web(snap.T3Origin, snap.EnvironmentId, t.ThreadId);
        ctx.Items.Add(miWeb);

        var miDesk = new MenuItem { Header = L("FocusMenu") };
        miDesk.Click += (_, _) => FocusDesktopAndToast(t.Title);
        ctx.Items.Add(miDesk);

        var miCopyUrl = new MenuItem { Header = L("CopyLink") };
        miCopyUrl.Click += (_, _) =>
        {
            T3WindowBridge.CopyTextSafe(T3WindowBridge.BuildThreadWebUrl(snap.T3Origin, snap.EnvironmentId, t.ThreadId));
            ShowToast(L("Copied"));
        };
        ctx.Items.Add(miCopyUrl);

        ctx.Items.Add(new Separator());

        AddActions(ctx,t,snap);

        if (t.Role is not (ThreadRole.Subagent or ThreadRole.Scheduled))
        {
            ctx.Items.Add(new Separator());
            var miRoleRoot = new MenuItem { Header = L("SetRole") };
            var hasExplicit = _settings.ThreadRoles.TryGetValue(t.ThreadId, out var curRole);

            void AddRoleOption(string label, ThreadRole? roleVal)
            {
                var item = new MenuItem
                {
                    Header = label,
                    IsChecked = roleVal is null ? !hasExplicit : (hasExplicit && curRole == roleVal.Value)
                };
                item.Click += (_, _) => SetThreadRole(t.ThreadId, t.Title, roleVal);
                miRoleRoot.Items.Add(item);
            }

            foreach (var opt in DisplayFormatter.ManualRoleOptions)
            {
                AddRoleOption(!_settings.WorkCharterModeEnabled && opt.Role == ThreadRole.Reviewer ? L("Reviewer") : opt.ContextMenuLabel, opt.Role);
            }
            AddRoleOption(!_settings.WorkCharterModeEnabled ? L("Automatic") : L("RestoreRole"), null);
            ctx.Items.Add(miRoleRoot);
        }

        return ctx;
    }

    private void SetProjectMode(string projectId, string projectTitle, string? mode)
    {
        if (_isSettingsOpen)
        {
            ShowToast(L("CloseSettings"));
            return;
        }

        var candidate = _settings.Clone();
        if (string.IsNullOrWhiteSpace(mode))
            candidate.ProjectModes.Remove(projectId);
        else
            candidate.ProjectModes[projectId] = mode;

        if (TrySaveAndApplySettings(candidate, out var err))
            ShowToast(L("ModeSet", projectTitle, mode ?? L("AutoMode")));
        else
            ShowToast(L("ModeError", err));
    }

    private void SetThreadRole(string threadId, string threadTitle, ThreadRole? role)
    {
        if (_isSettingsOpen)
        {
            ShowToast(L("CloseSettings"));
            return;
        }

        var candidate = _settings.Clone();
        if (role is null)
            candidate.ThreadRoles.Remove(threadId);
        else
            candidate.ThreadRoles[threadId] = role.Value;

        if (TrySaveAndApplySettings(candidate, out var err))
            ShowToast(!_settings.WorkCharterModeEnabled && role == null ? L("RoleReset", threadTitle) : DisplayFormatter.FormatRoleChangeToast(threadTitle, role));
        else
            ShowToast(L("RoleError", err));
    }

    private void FocusDesktopAndToast(string title)
    {
        var ok = T3WindowBridge.FocusT3DesktopAndCopyTitle(title);
        ShowToast(ok ? L("Focused", title) : L("NoDesktop", title));
    }

    private static string AlertText(ThreadItem t, AttentionItem item) =>
        DispositionPolicy.Smart(item.Kind) && t.IsUnread ? "● " + item.Label : item.Label;

    private bool _submitting;
    private void AddActions(object host, ThreadItem t, MonitorSnapshot snapshot)
    {
        if (t.Source?.Offline == true || t.MessageFingerprint == null || t.IsSnoozed) return;
        var session = _session;
        bool previewAction = _preview;
        void Add(string caption,string action)
        {
            void OnClick(object sender,RoutedEventArgs e)
            {
                if (!previewAction) SubmitAction(t,snapshot,action,session);
            }
            if (host is ContextMenu menu)
            {
                var item = new MenuItem { Header=caption };
                item.Click += OnClick;
                menu.Items.Add(item);
            }
            else if (host is System.Windows.Controls.Panel buttons)
            {
                var button = new Button { Content=caption, FontSize=Fs(12), Style=(Style)FindResource("TinyActionButton"),
                    Margin=new Thickness(3,1,0,1) };
                button.Click += OnClick;
                buttons.Children.Add(button);
            }
        }
        var needs = t.AttentionItems.Any(a=>DispositionPolicy.Smart(a.Kind));
        if (t.IsManualActionPinned) Add(L("Unpin"),"unpin");
        if (needs || t.IsManualActionPinned) Add(L("Done"),"done");
        else Add(L("Pin"),"pin");
    }

    private async void SubmitAction(ThreadItem t, MonitorSnapshot snap, string action, long session)
    {
        if (_submitting || _isSettingsOpen || _preview || _allowRealClose || session != _session ||
            t.Source?.Offline == true || t.MessageFingerprint == null) return;
        var env = t.Source?.Id ?? snap.EnvironmentId;
        var tid = t.Source?.Remote == true ? t.ThreadId : SnapshotProjection.WireId(t.ThreadId);
        var request = new DispositionRequest(2,tid,t.MessageFingerprint,action);
        if (_settings.SyncEnabled)
        {
            if (_sync == null || _syncError != null) { ShowToast(L("CheckSync")); return; }
            _submitting = true;
            var result = await _sync.SubmitAsync(env,request,t.DispositionRevision).ConfigureAwait(false);
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(() =>
                {
                    _submitting = false;
                    if (!_allowRealClose && session == _session) ShowToast(result);
                });
            return;
        }
        if (t.Source?.Remote == true || _latestSnapshot?.EnvironmentId != env ||
            !_latestSnapshot.Projects.SelectMany(p=>p.VisibleThreads).Any(row => row.ThreadId==t.ThreadId &&
                row.MessageFingerprint==t.MessageFingerprint && row.DispositionRevision==t.DispositionRevision)) return;
        var candidate = _settings.Clone();
        var key = DispositionPolicy.LocalKey(env,t.ThreadId);
        candidate.LocalDispositions[key] = DispositionPolicy.Change(candidate.LocalDispositions.GetValueOrDefault(key),
            request,DateTimeOffset.UtcNow);
        if (!TrySaveAndApplySettings(candidate,out _)) ShowToast(L("NotSaved"));
        else ShowToast(L("Saved"));
    }

    private void LiveClockTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_preview && _sync != null && !_stale.SequenceEqual(StaleStates())) MergeAndRender();
        foreach (var (tb, startedAt, prefix) in _liveTimerTargets)
        {
            tb.Text = prefix + DisplayFormatter.FormatElapsed(startedAt, now);
        }

        _clockTickCounter++;
        if (_clockTickCounter >= 10)
        {
            _clockTickCounter = 0;
            foreach (var (tb, at, prefix) in _relativeAgoTargets)
            {
                tb.Text = prefix + DisplayFormatter.FormatRelativeAgo(at, now);
            }
        }
    }

    private void ShowToast(string msg, bool autoHide = true)
    {
        TxtToast.Text = msg;
        ToastBar.Visibility = Visibility.Visible;
        ApplyDockPosition();
        _toastTimer.Stop();
        if (autoHide) _toastTimer.Start();
    }

    private void UpdateFilterButtonStyles()
    {
        SetFilterBtnActive(BtnFilterAll, _activeFilter == "all");
        SetFilterBtnActive(BtnFilterAttention, _activeFilter == "attention");
        SetFilterBtnActive(BtnFilterWorking, _activeFilter == "working");
    }

    private static void SetFilterBtnActive(Button btn, bool active)
    {
        btn.Background = active ? MakeBrush("#1E3A5F") : MakeBrush("#1A2130");
        btn.BorderBrush = active ? MakeBrush("#3B82F6") : MakeBrush("#2A3448");
        btn.Foreground = active ? MakeBrush("#F8FAFC") : MakeBrush("#94A3B8");
    }

    private void EnvironmentDropDownClosed(object? sender, EventArgs e)
    {
        if (!IsMouseOver && !_viewState.IsPinned) _hoverCollapseTimer.Start();
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _hoverCollapseTimer.Stop();
        if (_settings.HoverAutoExpand && _viewState.Mode == HudViewMode.Slim && !_isDragging)
        {
            _hoverExpandTimer.Start();
        }
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverExpandTimer.Stop();
        if (!_viewState.IsPinned && !_isSettingsOpen && !_isContextMenuOpen && !_isDragging && _viewState.Mode != HudViewMode.Slim)
        {
            _hoverCollapseTimer.Start();
        }
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParent<Button>(dep) is not null)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out _dragStartCursorPx) || !GetWindowRect(hwnd, out var rect))
            return;

        _isDragging = true;
        _dragMoved = false;
        _dragStartWinLeftPx = rect.Left;
        _dragStartWinTopPx = rect.Top;
        HeaderBar.CaptureMouse();
    }

    private void HeaderBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var curPx)) return;

        var dx = curPx.X - _dragStartCursorPx.X;
        var dy = curPx.Y - _dragStartCursorPx.Y;
        if (!_dragMoved && Math.Abs(dx) < 4 && Math.Abs(dy) < 4)
            return;

        _dragMoved = true;
        var nextLeftPx = _dragStartWinLeftPx + dx;
        var nextTopPx = _dragStartWinTopPx + dy;
        SetWindowPos(hwnd, IntPtr.Zero, nextLeftPx, nextTopPx, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void HeaderBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        var wasDrag = _dragMoved;
        _isDragging = false;
        _dragMoved = false;
        HeaderBar.ReleaseMouseCapture();

        if (wasDrag)
        {
            FinishDragAndSnap();
        }
        else if (!_settings.HoverAutoExpand && _viewState.ToggleSlimPeekByClick())
        {
            ClearDetailSessionGuards();
            ApplyViewModeVisuals();
        }
    }

    private void HeaderBar_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var wasDrag = _dragMoved;
        _isDragging = false;
        _dragMoved = false;
        if (wasDrag)
        {
            FinishDragAndSnap();
        }
    }

    private void FinishDragAndSnap()
    {
        if (_isSettingsOpen)
        {
            ApplyDockPosition();
            return;
        }

        var screens = GetOrderedScreens();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
            return;

        var winWidthPx = Math.Max(1, rect.Right - rect.Left);
        var centerPxX = rect.Left + winWidthPx / 2.0;
        var centerPxY = rect.Top + Math.Min(Math.Max(1, rect.Bottom - rect.Top), 120) / 2.0;

        int chosenIdx = _settings.ScreenIndex;
        double bestDistSq = double.MaxValue;

        for (int i = 0; i < screens.Length; i++)
        {
            var b = screens[i].Bounds;
            if (centerPxX >= b.Left && centerPxX < b.Right && centerPxY >= b.Top && centerPxY < b.Bottom)
            {
                chosenIdx = i;
                break;
            }

            var cx = Math.Clamp(centerPxX, b.Left, b.Right);
            var cy = Math.Clamp(centerPxY, b.Top, b.Bottom);
            var dSq = (centerPxX - cx) * (centerPxX - cx) + (centerPxY - cy) * (centerPxY - cy);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                chosenIdx = i;
            }
        }

        chosenIdx = Math.Clamp(chosenIdx, 0, screens.Length - 1);
        var targetScreen = screens[chosenIdx];
        var waPx = targetScreen.WorkingArea;
        var (scaleX, scaleY) = GetMonitorDpiScale(targetScreen);
        var snapThresholdPx = 48.0 * scaleX;

        var candidate = _settings.Clone();
        candidate.ScreenIndex = chosenIdx;

        var distTopPx = Math.Abs(rect.Top - waPx.Top);
        var distLeftPx = Math.Abs(rect.Left - waPx.Left);
        var distRightPx = Math.Abs(rect.Right - waPx.Right);

        var waWidthDip = waPx.Width / scaleX;
        var waHeightDip = waPx.Height / scaleY;
        var targetWidthDip = Math.Min(Width > 0 ? Width : _settings.CollapsedWidth, Math.Max(320, waWidthDip - 16));
        var currentHeightDip = ActualHeight > 0 ? ActualHeight : 80.0;
        var offsetXDip = Math.Round(Math.Clamp((rect.Left - waPx.Left) / scaleX, 0, Math.Max(0, waWidthDip - targetWidthDip)));
        var offsetYDip = Math.Round(Math.Clamp((rect.Top - waPx.Top) / scaleY, 0, Math.Max(0, waHeightDip - currentHeightDip)));

        if (distTopPx <= snapThresholdPx)
        {
            candidate.DockEdge = DockEdge.Top;
            candidate.EdgeOffset = offsetXDip;
        }
        else if (distLeftPx <= snapThresholdPx)
        {
            candidate.DockEdge = DockEdge.Left;
            candidate.EdgeOffset = offsetYDip;
        }
        else if (distRightPx <= snapThresholdPx)
        {
            candidate.DockEdge = DockEdge.Right;
            candidate.EdgeOffset = offsetYDip;
        }
        else
        {
            candidate.EdgeOffset = candidate.DockEdge == DockEdge.Top ? offsetXDip : offsetYDip;
        }

        TrySaveAndApplySettings(candidate, out _);
    }

    public HudViewMode CurrentViewModeForTest => _viewState.Mode;
    public bool IsPinnedForTest => _viewState.IsPinned;
    public bool HasLatestRawSnapshotForTest => _latestRawSnapshot is not null;
    public bool CurrentShowSnoozedForTest => _settings.ShowSnoozed;
    public IReadOnlyList<string> CurrentRenderedProjectIdsForTest =>
        _latestSnapshot?.Projects.Select(p => p.ProjectId).ToArray() ?? Array.Empty<string>();

    public void ConfigureOffscreenEnvironmentForTest(
        double waLeftDip,
        double waTopDip,
        double waWidthDip,
        double waHeightDip,
        Func<double?>? liveCursorXDipProvider = null)
    {
        _testWorkingAreaProvider = () => (waLeftDip, waTopDip, waWidthDip, waHeightDip, 1.0, 1.0);
        _testLiveCursorXDipProvider = liveCursorXDipProvider;
    }

    public void SetDraggingStateForTest(bool isDragging, double? leftDip = null, double? topDip = null)
    {
        _isDragging = isDragging;
        _dragMoved = isDragging;
        if (leftDip is { } l) Left = l;
        if (topDip is { } t) Top = t;
    }

    public void DeliverRemoteResultForTest(T3Monitor.Sync.RemoteView remote) =>
        HandleRemoteResult(remote, null);

    public void DeliverRefreshResultForTest(MonitorSnapshot snapshot) =>
        HandleRefreshResult(snapshot);

    public void ShowToastForTest(string message, bool autoHide = false) =>
        ShowToast(message, autoHide);

    public void HideToastForTest()
    {
        _toastTimer.Stop();
        ToastBar.Visibility = Visibility.Collapsed;
        ApplyDockPosition();
    }

    public void EnterPeekForTest()
    {
        if (_viewState.OnHoverEnter(hoverAutoExpandEnabled: true))
        {
            ClearDetailSessionGuards();
            ApplyViewModeVisuals();
        }
    }

    public void OpenDetailDirectlyWithoutClickForTest()
    {
        if (_viewState.OpenDetail())
        {
            ApplyViewModeVisuals();
        }
    }

    public SettingsDialogRollbackSnapshot BeginSettingsPreviewSessionForTest()
    {
        _isSettingsOpen = true;
        if (_sync != null) _sync.Preview = true;
        _preview = true;
        return _beforePreview = CaptureSettingsRollbackSnapshot();
    }

    public void PreviewSettingsForTest(MonitorSettings previewSettings) =>
        ApplyInMemorySettings(previewSettings, requestRefresh: false);

    public void CancelSettingsPreviewSessionForTest(SettingsDialogRollbackSnapshot rollback)
    {
        try
        {
            RestoreSettingsAfterCancel(rollback, requestRefresh: false);
        }
        finally
        {
            _isSettingsOpen = false;
            if (_sync != null) _sync.Preview = false;
        }
    }

    private void BtnOpenDetail_Click(object sender, RoutedEventArgs e) => OpenDetailAtCurrentCursor();

    public void OpenDetailAtCurrentCursor()
    {
        var (waLeftDip, _, waWidthDip, _, scaleX, _) = GetCurrentScreenMetrics();
        var cursorXDip = TryReadLiveCursorXDip(scaleX);
        CapturePeekGuardsBeforeOpeningDetail(waLeftDip, waWidthDip, cursorXDip);

        if (_viewState.OpenDetail())
        {
            ApplyViewModeVisuals();
        }
    }

    private void BtnCollapseDetail_Click(object sender, RoutedEventArgs e) => CollapseDetailToPeek();

    public void CollapseDetailToPeek()
    {
        ClearDetailSessionGuards();
        if (_viewState.CollapseDetail())
        {
            ApplyViewModeVisuals();
        }
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e) => TogglePinnedExpand();
    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RequestRefreshNow();
        ShowToast(L("Refreshed"));
    }
    private void BtnSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog();
    private void BtnHide_Click(object sender, RoutedEventArgs e) => Hide();

    private void BtnFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _activeFilter = tag;
            if (_latestSnapshot is not null)
            {
                RenderSnapshot(_latestSnapshot);
                ApplyDockPosition();
            }
        }
    }

    private (double ScaleX, double ScaleY) GetMonitorDpiScale(Forms.Screen screen)
    {
        try
        {
            var pt = new POINT
            {
                X = screen.Bounds.Left + screen.Bounds.Width / 2,
                Y = screen.Bounds.Top + screen.Bounds.Height / 2
            };
            var hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch { }

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            return (source.CompositionTarget.TransformToDevice.M11, source.CompositionTarget.TransformToDevice.M22);
        }

        return (1.0, 1.0);
    }

    public static Forms.Screen[] GetOrderedScreens()
    {
        return Forms.Screen.AllScreens
            .OrderByDescending(s => s.Primary)
            .ThenBy(s => s.Bounds.Left)
            .ThenBy(s => s.Bounds.Top)
            .ToArray();
    }

    private static bool IsLiveWaitingKind(AttentionKind kind) =>
        kind is AttentionKind.Approval or AttentionKind.UserInput or AttentionKind.NeedsYou;

    private static Brush ProjectAccentBrush(ProjectItem proj)
    {
        if (proj.Bucket == ProjectBucket.Attention)
        {
            if (proj.PrimaryThread?.PrimaryAttention?.Severity == AttentionSeverity.Blocked || proj.HasBlockedAttention)
                return MakeBrush("#EF4444");
            return MakeBrush("#F59E0B");
        }
        return proj.Bucket == ProjectBucket.Working ? MakeBrush("#38BDF8") : MakeBrush("#64748B");
    }

    private static Border CreateModelChip(string text, string bgHex, string fgHex, double fontSize, Thickness margin)
    {
        var chip = CreateChip(text, bgHex, fgHex, fontSize, margin);
        ((TextBlock)chip.Child).TextWrapping = TextWrapping.Wrap;
        chip.ToolTip = text;
        return chip;
    }

    private static Border CreateChip(string text, string bgHex, string fgHex, double fontSize, Thickness margin)
    {
        return new Border
        {
            Background = MakeBrush(bgHex),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = MakeBrush(fgHex),
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private static (string Bg, string Fg) RoleColors(ThreadRole role, bool isOrch) => role switch
    {
        ThreadRole.Architect => ("#31214F", "#D8B4FE"),
        ThreadRole.Orchestrator => ("#1A3152", "#93C5FD"),
        ThreadRole.Direct => ("#14332A", "#6EE7B7"),
        ThreadRole.Reviewer => ("#153B46", "#67E8F9"),
        ThreadRole.Scheduled => ("#2B2818", "#FDE047"),
        ThreadRole.Subagent => ("#172554", "#93C5FD"),
        ThreadRole.Normal when isOrch => ("#133936", "#5EEAD4"),
        _ => ("#242B3A", "#CBD5E1")
    };

    private static Brush MakeBrush(string hex)
    {
        var c = (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(child);
        while (current is not null)
        {
            if (current is T found) return found;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
}
