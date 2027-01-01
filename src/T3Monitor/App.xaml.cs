using static T3Monitor.Services.UiText;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using Forms = System.Windows.Forms;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Views;

namespace T3Monitor;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private SettingsStore? _settingsStore;
    private readonly Dictionary<string, Icon> _cachedIcons = new();
    private string _currentIconKey = "";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args is ["--write-template"])
        {
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "t3-monitor.config.template.json");
            try
            {
                var template = new MonitorSettings();
                SettingsStore.Normalize(template);
                SettingsContract.Validate(template,true);
                using var stream = new System.IO.FileStream(file,System.IO.FileMode.CreateNew,System.IO.FileAccess.Write);
                System.Text.Json.JsonSerializer.Serialize(stream,template,SettingsContract.Json);
                Shutdown(0);
            }
            catch (Exception) { Shutdown(2); }
            return;
        }
        _singleInstanceMutex = new Mutex(true, "Local\\T3Monitor_DesktopHUD_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settingsStore = new SettingsStore();
        var settings = _settingsStore.Load();

        _mainWindow = new MainWindow(_settingsStore, settings);
        _mainWindow.SnapshotUpdated += UpdateTrayTooltip;
        _mainWindow.ReadErrorOccurred += UpdateTrayError;
        SetupTrayIcon();
        UiText.Changed += RefreshTray;
        if (_settingsStore.InvalidConfig) System.Windows.MessageBox.Show(L("ConfigError"), "T3 Monitor");
        _mainWindow.Show();
    }

    private Action? _refreshTip;
    private void RefreshTray()
    {
        if (_trayIcon == null) return;
        var old = _trayIcon.ContextMenuStrip;
        _trayIcon.ContextMenuStrip = TrayCommands.Create(_mainWindow, ShutdownApp);
        old?.Dispose();
        _refreshTip?.Invoke();
    }

    private void SetupTrayIcon()
    {
        _cachedIcons["blocked"] = CreateStatusIcon(Color.FromArgb(239, 68, 68));
        _cachedIcons["action"] = CreateStatusIcon(Color.FromArgb(245, 158, 11));
        _cachedIcons["working"] = CreateStatusIcon(Color.FromArgb(59, 130, 246));
        _cachedIcons["idle"] = CreateStatusIcon(Color.FromArgb(100, 116, 139));
        _cachedIcons["error"] = CreateStatusIcon(Color.FromArgb(217, 119, 6));
        _currentIconKey = "working";

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _cachedIcons[_currentIconKey],
            Visible = true,
            Text = L("Tray")
        };

        _trayIcon.ContextMenuStrip = TrayCommands.Create(_mainWindow, ShutdownApp);
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => _mainWindow?.ToggleVisibility());
    }

    private void UpdateTrayTooltip(MonitorSnapshot snap)
    {
        if (_trayIcon is null) return;
        _refreshTip = () => UpdateTrayTooltip(snap);
        var s = snap.Summary;
        var text = L("Counts", s.BlockedCount, s.NeedsActionCount, s.WorkingCount);
        if (text.Length > 63) text = text[..63];
        _trayIcon.Text = text;

        var key = s.BlockedCount > 0 ? "blocked"
            : s.NeedsActionCount > 0 ? "action"
            : s.WorkingCount > 0 ? "working"
            : "idle";

        SetTrayIconKey(key);
    }

    private void UpdateTrayError(string errorMsg, DateTimeOffset? lastGoodAt)
    {
        if (_trayIcon is null) return;
        _refreshTip = () => UpdateTrayError(errorMsg,lastGoodAt);
        var suffix = lastGoodAt is not null ? L("Old", lastGoodAt.Value.ToLocalTime()) : L("NoData");
        var text = L("TrayError", suffix);
        if (text.Length > 63) text = text[..63];
        _trayIcon.Text = text;
        SetTrayIconKey("error");
    }

    private void SetTrayIconKey(string key)
    {
        if (_trayIcon is null) return;
        if (key != _currentIconKey && _cachedIcons.TryGetValue(key, out var icon))
        {
            _currentIconKey = key;
            _trayIcon.Icon = icon;
        }
    }

    private static Icon CreateStatusIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(240, 18, 22, 32));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var pen = new Pen(accent, 2.5f);
        g.DrawEllipse(pen, 3, 3, 26, 26);

        using var dotBrush = new SolidBrush(accent);
        g.FillEllipse(dotBrush, 10, 10, 12, 12);

        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void ShutdownApp()
    {
        UiText.Changed -= RefreshTray;
        _mainWindow?.PrepareForExit();
        _mainWindow?.Close();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        foreach (var ic in _cachedIcons.Values) ic.Dispose();
        _cachedIcons.Clear();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}

public static class TrayCommands
{
    public static Forms.ContextMenuStrip Create(MainWindow? window, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(L("Show"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.ToggleVisibility()));
        menu.Items.Add(L("Lock"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.TogglePinnedExpand()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("TopPrimary"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.SetQuickDock(0, DockEdge.Top)));
        menu.Items.Add(L("LeftPrimary"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.SetQuickDock(0, DockEdge.Left)));
        menu.Items.Add(L("TopSecondary"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.SetQuickDock(1, DockEdge.Top)));
        menu.Items.Add(L("RightSecondary"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.SetQuickDock(1, DockEdge.Right)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("Settings"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.OpenSettingsDialog()));
        menu.Items.Add(L("Reorder"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.ResetProjectOrder()));
        menu.Items.Add(L("Refresh"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(() => window?.RequestRefreshNow()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("Exit"), null, (_, _) => System.Windows.Application.Current.Dispatcher.Invoke(exit));

        return menu;
    }
}
