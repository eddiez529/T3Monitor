using static T3Monitor.Services.UiText;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace T3Monitor.Views;

public partial class MainWindow
{
    private SyncCoordinator? _sync;
    private MonitorSnapshot? _local;
    private RemoteView? _remote;
    private MonitorSnapshot? _failedRead;
    private string? _syncErrorKey;
    private string? _syncError => _syncErrorKey == null ? null : L(_syncErrorKey);
    private string? _environmentFilter;
    private bool _changingFilter;
    private bool _preview;
    private long _session;
    private bool[] _stale = [];
    private string TokenPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_settingsStore.ConfigPath))!, "sync.token");

    private void RestartSources()
    {
        var session = ++_session;
        _sync?.Dispose();
        _sync = null;
        _watcher?.Dispose();
        _watcher = null;
        _errorRetryTimer.Stop();
        _remote = null;
        _local = null;
        _syncErrorKey = null;
        if (!_settings.SyncEnabled)
        {
            StartWatcher();
            return;
        }
        void Post(Action action) => Dispatcher.BeginInvoke(() =>
        {
            if (!_allowRealClose && session == _session) action();
        });
        _sync = new SyncCoordinator(_settings, TokenPath,
            local => Post(() =>
            {
                _local = local;
                if (!_preview) MergeAndRender();
            }),
            (remote, error) => Post(() => HandleRemoteResult(remote, error)));
    }

    private void HandleRemoteResult(RemoteView? remote, string? error)
    {
        if (remote != null) _remote = remote;
        _syncErrorKey = error;
        if (!_preview) MergeAndRender();
    }

    private void MergeAndRender() => RenderSources(_local);

    private void RenderSources(MonitorSnapshot? local)
    {
        _stale = StaleStates();
        // Count source samples before visibility filtering. A valid empty project list is known zero.
        if (local == null && (_remote == null || _remote.Page.Environments.Length == 0))
        {
            _environmentFilter = null;
            _latestRawSnapshot = _latestSnapshot = null;
            RenderPending();
            return;
        }
        HandleRefreshResult(SnapshotAggregator.Merge(local, _remote, _settings, TimeProvider.System));
        if (_syncError != null)
        {
            TxtErrorBanner.Text = _syncError;
            ErrorBanner.Visibility = Visibility.Visible;
            ApplyDockPosition();
        }
    }

    private bool[] StaleStates() => _remote?.Page.Environments
        .Select(e => _remote.Stale(e, TimeProvider.System)).ToArray() ?? [];

    private void RenderPending()
    {
        if (_failedRead != null && !_settings.SyncEnabled)
        {
            HandleRefreshResult(_failedRead);
            return;
        }
        RenderUnknownErrorState(new MonitorSnapshot
        {
            CapturedAt = DateTimeOffset.UtcNow, EnvironmentId = "", T3Origin = "",
            Projects = [], AllActiveTopLevelThreads = [], Summary = new()
        });
        TxtLastSync.Text = L("Pending");
        TxtOpenDetailLabel.Text = L("PendingDetail");
        ExpandedProjectsList.Children.Clear();
        ExpandedProjectsList.Children.Add(new TextBlock { Text = _syncError ?? L("Waiting"), Foreground = MakeBrush("#94A3B8") });
        TxtErrorBanner.Text = _syncError ?? "";
        ErrorBanner.Visibility = _syncError == null ? Visibility.Collapsed : Visibility.Visible;
        EnvironmentFilter.Visibility = Visibility.Collapsed;
        EnvironmentFilter.Items.Clear();
        ReadErrorOccurred?.Invoke(_syncError ?? L("Wait"), null);
        ApplyDockPosition();
    }

    private string Badge(EnvironmentSource source)
    {
        var sources = _latestSnapshot!.Sources;
        var label = source.Remote ? DisplayMetadata(source.Label) : source.Label;
        if (label.Length > 8) label = label[..(char.IsHighSurrogate(label[7]) ? 7 : 8)] + "…";
        if (source.Label.Length > 8 || sources.Count(x => x.Label == label) > 1)
            label += $" {sources.ToList().IndexOf(source) + 1}";
        return $"[{label}]";
    }

    private void SyncEnvironmentFilter(MonitorSnapshot snap)
    {
        _changingFilter = true;
        try
        {
            var visible = snap.Sources.Count > 1;
            EnvironmentFilter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible || !snap.Sources.Any(s => s.Id == _environmentFilter)) _environmentFilter = null;
            if (EnvironmentFilter.IsDropDownOpen && visible) return;
            EnvironmentFilter.Items.Clear();
            if (!visible) return;
            EnvironmentFilter.Items.Add(new ComboBoxItem { Content = L("AllSources") });
            var index = 0;
            foreach (var source in snap.Sources)
            {
                EnvironmentFilter.Items.Add(new ComboBoxItem { Content = Badge(source), Tag = source.Id, ToolTip = source.Id });
                if (_environmentFilter == source.Id) index = EnvironmentFilter.Items.Count - 1;
            }
            EnvironmentFilter.SelectedIndex = index;
        }
        finally { _changingFilter = false; }
    }

    private void EnvironmentFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingFilter || _latestSnapshot == null) return;
        _environmentFilter = (EnvironmentFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        RenderSnapshot(_latestSnapshot);
        ApplyDockPosition();
    }

    private static string OfflineText(EnvironmentSource source) =>
        L("LastSync", source.ReceivedAt?.ToLocalTime());

    private void AddEnvironment(TextBlock title, ProjectItem project)
    {
        if (project.Source is { } source && _latestSnapshot?.Sources.Count > 1)
        {
            title.Inlines.Add(new System.Windows.Documents.Run(Badge(source) + " ")
                { Foreground = MakeBrush("#94C6F8"), FontSize = Fs(12) });
        }
    }

    private bool SaveDialog(MonitorSettings candidate, string token, out string? error)
    {
        byte[]? prior = null;
        var changed = false;
        try
        {
            SettingsContract.Validate(candidate, saving:true);
            if (candidate.SyncEnabled)
            {
                if (token.Length == 0) SyncTokenStore.Read(TokenPath);
            }
            if (token.Length > 0)
            {
                if (File.Exists(TokenPath)) prior = File.ReadAllBytes(TokenPath);
                SyncTokenStore.Save(TokenPath, token);
                changed = true;
            }
            if (TrySaveAndApplySettings(candidate, out error)) return true;
            if (changed)
            {
                if (prior == null) File.Delete(TokenPath);
                else
                {
                    var tmp = TokenPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, prior);
                        File.Move(tmp, TokenPath, true);
                    }
                    finally { File.Delete(tmp); }
                }
            }
            return false;
        }
        catch (Exception)
        {
            error = L("CheckHub");
            return false;
        }
    }
}
