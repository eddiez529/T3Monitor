using static T3Monitor.Services.UiText;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using T3Monitor.Models;
using T3Monitor.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;

namespace T3Monitor.Views;

public partial class SettingsWindow : Window
{
    private readonly MonitorSettings _source;
    private readonly IReadOnlyList<ThreadItem> _activeThreads;
    private readonly Action<MonitorSettings> _onPreview;
    private readonly Func<MonitorSettings, string, bool> _onSave;
    private readonly Dictionary<string, ComboBox> _projectModeCombos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ComboBox> _threadRoleCombos = new(StringComparer.Ordinal);
    private bool _loaded;

    public SettingsWindow(
        MonitorSettings current,
        IReadOnlyList<ThreadItem> activeThreads,
        Action<MonitorSettings> onPreview,
        Func<MonitorSettings, string, bool> onSave,
        int initialTabIndex = 0)
    {
        UiText.Apply(current.UiLanguage);
        InitializeComponent();
        _source = current.Clone();
        _activeThreads = activeThreads;
        _onPreview = onPreview;
        _onSave = onSave;
        LoadFromSettings(_source);
        BuildRoleMappingUi(_source);
        MainTabs.SelectedIndex = Math.Clamp(initialTabIndex, 0, MainTabs.Items.Count - 1);
        _loaded = true;
    }

    private void LoadFromSettings(MonitorSettings s)
    {
        LanguagePicker.SelectedIndex = s.UiLanguage switch { "zh-CN" => 1, "en-US" => 2, _ => 0 };
        Charter.IsChecked = s.WorkCharterModeEnabled;
        AllowHttp.IsChecked = s.AllowInsecureHttp;
        DataDir.Text = s.CustomT3UserDataDir ?? "";
        TagJson.Text = System.Text.Json.JsonSerializer.Serialize(s.IntentTags, SettingsContract.Json);
        AliasJson.Text = System.Text.Json.JsonSerializer.Serialize(s.ModelAliases, SettingsContract.Json);
        LoadScreens(s.ScreenIndex);
        CmbEdge.SelectedIndex = s.DockEdge switch
        {
            DockEdge.Top => 0,
            DockEdge.Left => 1,
            DockEdge.Right => 2,
            _ => 0
        };

        TxtOffset.Text = s.EdgeOffset < 0 ? "-1" : ((int)Math.Round(s.EdgeOffset)).ToString(CultureInfo.InvariantCulture);
        SldCollapsedMax.Value = s.CollapsedMaxProjects;
        SldCollapsedWidth.Value = s.CollapsedWidth;
        SldExpandedWidth.Value = s.ExpandedWidth;
        SldExpandedHeight.Value = s.ExpandedMaxHeight;
        SldFontScale.Value = s.FontScale;
        SyncSliderLabels();

        ChkSync.IsChecked = s.SyncEnabled;
        ChkLocal.IsChecked = s.LocalReadEnabled;
        ChkPublish.IsChecked = s.PublishLocalSnapshot;
        ChkOffline.IsChecked = s.ShowOfflineEnvironments;
        TxtEnvironment.Text = s.EnvironmentDisplayName;
        TxtHub.Text = s.HubUrl;
        ChkTopmost.IsChecked = s.Topmost;
        ChkHoverExpand.IsChecked = s.HoverAutoExpand;
        ChkBlockedAlwaysTop.IsChecked = s.BlockedAlwaysAboveNeedsAction;
        ChkShowSnoozed.IsChecked = s.ShowSnoozed;
        ChkShowEmpty.IsChecked = s.ShowEmptyProjects;
    }

    private void LoadScreens(int index)
    {
        var screens = MainWindow.GetOrderedScreens();
        CmbScreen.Items.Clear();
        for (int i = 0; i < screens.Length; i++)
        {
            var sc = screens[i];
            var tag = sc.Primary ? L("Primary") : L("Secondary");
            CmbScreen.Items.Add(new ComboBoxItem
            {
                Content = L("Screen", i + 1, tag, sc.Bounds.Width, sc.Bounds.Height, sc.Bounds.X, sc.Bounds.Y),
                Tag = i
            });
        }
        CmbScreen.SelectedIndex = Math.Clamp(index, 0, Math.Max(0, CmbScreen.Items.Count - 1));

    }

    private string LanguageCode => (LanguagePicker.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";

    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        UiText.Apply(LanguageCode);
        LoadScreens(CmbScreen.SelectedIndex);
        RefreshMappings();
        var draft = _source.Clone();
        draft.UiLanguage = LanguageCode;
        _onPreview(draft);
    }

    private void CharterChanged(object sender, RoutedEventArgs e) => RefreshMappings();

    private void RefreshMappings()
    {
        var state = _source.Clone();
        state.WorkCharterModeEnabled = Charter.IsChecked == true;
        ReadMappings(state.ThreadRoles, state.ProjectModes);
        _source.ThreadRoles = state.ThreadRoles;
        _source.ProjectModes = state.ProjectModes;
        BuildRoleMappingUi(state);
    }

    private void BuildRoleMappingUi(MonitorSettings s)
    {
        RoleHint.Text = s.WorkCharterModeEnabled ? L("RoleHelp") : L("GenericHelp");
        RoleMappingContainer.Children.Clear();
        _projectModeCombos.Clear();
        _threadRoleCombos.Clear();

        if (_activeThreads.Count == 0)
        {
            RoleMappingContainer.Children.Add(new TextBlock
            {
                Text = L("NoThreads"),
                Foreground = MakeBrush("#64748B"),
                Margin = new Thickness(4, 12, 4, 12)
            });
            return;
        }

        var grouped = _activeThreads
            .GroupBy(t => (t.ProjectId, t.ProjectTitle))
            .OrderBy(g => g.Key.ProjectTitle, StringComparer.OrdinalIgnoreCase);

        foreach (var grp in grouped)
        {
            var projId = grp.Key.ProjectId;
            var projHeader = new Border
            {
                Background = MakeBrush("#1D2536"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 6, 0, 4)
            };

            var hGrid = new Grid();
            hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            hGrid.Children.Add(new TextBlock
            {
                Text = grp.Key.ProjectTitle,
                Foreground = MakeBrush("#F8FAFC"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center
            });

            var modePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            modePanel.Children.Add(new TextBlock
            {
                Text = L("Mode"),
                Foreground = MakeBrush("#94A3B8"),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            var cmbMode = new ComboBox { Width = 108, Height = 28, FontSize = 12.5 };
            cmbMode.Items.Add(new ComboBoxItem { Content = L("AutoMode"), Tag = "" });
            cmbMode.Items.Add(new ComboBoxItem { Content = "Team+A", Tag = "Team+A" });
            cmbMode.Items.Add(new ComboBoxItem { Content = "Team", Tag = "Team" });
            cmbMode.Items.Add(new ComboBoxItem { Content = "Direct", Tag = "Direct" });

            var savedMode = s.ProjectModes.TryGetValue(projId, out var pm) ? pm : "";
            cmbMode.SelectedIndex = savedMode switch
            {
                "Team+A" => 1,
                "Team" => 2,
                "Direct" => 3,
                _ => 0
            };
            _projectModeCombos[projId] = cmbMode;
            modePanel.Children.Add(cmbMode);
            Grid.SetColumn(modePanel, 1);
            if (s.WorkCharterModeEnabled) hGrid.Children.Add(modePanel);

            projHeader.Child = hGrid;
            RoleMappingContainer.Children.Add(projHeader);

            foreach (var t in grp.OrderByDescending(x => x.UpdatedAt))
            {
                if (t.Role is ThreadRole.Scheduled or ThreadRole.Subagent)
                    continue;

                var row = new Grid { Margin = new Thickness(6, 2, 4, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titlePanel = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                var titleTb = new TextBlock
                {
                    Text = t.Title,
                    Foreground = MakeBrush("#E2E8F0"),
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = $"{t.Title}\nID: {t.ThreadId}"
                };
                titlePanel.Children.Add(titleTb);

                if (s.WorkCharterModeEnabled && !s.ThreadRoles.ContainsKey(t.ThreadId)
                    && t.IsRoleConfirmed
                    && t.Role is ThreadRole.Architect or ThreadRole.Orchestrator or ThreadRole.Direct or ThreadRole.Reviewer)
                {
                    titlePanel.Children.Add(new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = L("Detected", DisplayFormatter.RoleBadgeText(t.Role), (t.IsHiddenByReviewerRule ? L("Hidden") : "")),
                        Foreground = MakeBrush("#67E8F9"),
                        FontSize = 11.5
                    });
                }
                else if (s.WorkCharterModeEnabled && t.IsHiddenByReviewerRule)
                {
                    titlePanel.Children.Add(new TextBlock
                    {
                        Text = L("ReviewHidden"),
                        Foreground = MakeBrush("#64748B"),
                        FontSize = 11.5
                    });
                }

                Grid.SetColumn(titlePanel, 0);
                row.Children.Add(titlePanel);

                var cmbRole = new ComboBox { Width = 190, Height = 28, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
                cmbRole.Items.Add(new ComboBoxItem { Content = s.WorkCharterModeEnabled ? L("DefaultRole") : L("Automatic"), Tag = "unset" });
                int selectedIdx = 0;
                bool hasExplicit = s.ThreadRoles.TryGetValue(t.ThreadId, out var explicitRole);
                for (int i = 0; i < DisplayFormatter.ManualRoleOptions.Count; i++)
                {
                    var opt = DisplayFormatter.ManualRoleOptions[i];
                    cmbRole.Items.Add(new ComboBoxItem { Content = !s.WorkCharterModeEnabled && opt.Role == ThreadRole.Reviewer ? L("Reviewer") : opt.DropdownLabel, Tag = opt.Role });
                    if (hasExplicit && explicitRole == opt.Role)
                    {
                        selectedIdx = i + 1;
                    }
                }
                cmbRole.SelectedIndex = selectedIdx;

                _threadRoleCombos[t.ThreadId] = cmbRole;
                Grid.SetColumn(cmbRole, 2);
                row.Children.Add(cmbRole);

                RoleMappingContainer.Children.Add(row);
            }
        }
    }

    private void SyncSliderLabels()
    {
        LblCollapsedMax.Text = ((int)SldCollapsedMax.Value).ToString(CultureInfo.InvariantCulture);
        LblCollapsedWidth.Text = ((int)SldCollapsedWidth.Value).ToString(CultureInfo.InvariantCulture);
        LblExpandedWidth.Text = ((int)SldExpandedWidth.Value).ToString(CultureInfo.InvariantCulture);
        LblExpandedHeight.Text = ((int)SldExpandedHeight.Value).ToString(CultureInfo.InvariantCulture);
        LblFontScale.Text = $"{(int)Math.Round(SldFontScale.Value * 100)}%";
    }

    private void Sliders_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loaded) SyncSliderLabels();
    }

    private void BtnCenter_Click(object sender, RoutedEventArgs e)
    {
        TxtOffset.Text = "-1";
    }

    private void ReadMappings(Dictionary<string,ThreadRole> nextThreadRoles, Dictionary<string,string> nextProjectModes)
    {
        // Preserve any mappings for threads/projects not currently shown, and apply edits for visible ones
        foreach (var (pid, cmb) in _projectModeCombos)
        {
            var tag = (cmb.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (string.IsNullOrWhiteSpace(tag))
                nextProjectModes.Remove(pid);
            else
                nextProjectModes[pid] = tag;
        }

        foreach (var (tid, cmb) in _threadRoleCombos)
        {
            var tag = (cmb.SelectedItem as ComboBoxItem)?.Tag;
            if (tag is ThreadRole role)
                nextThreadRoles[tid] = role;
            else
                nextThreadRoles.Remove(tid);
        }

    }

    private bool TryBuildUpdatedSettings(out MonitorSettings? result)
    {
        var rawOffset = TxtOffset.Text.Trim();
        if (!double.TryParse(rawOffset, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset)
            || !double.IsFinite(offset))
        {
            MessageBox.Show(this, L("OffsetError"), L("Invalid"), MessageBoxButton.OK, MessageBoxImage.Warning);
            result = null;
            return false;
        }

        var edge = CmbEdge.SelectedIndex switch
        {
            1 => DockEdge.Left,
            2 => DockEdge.Right,
            _ => DockEdge.Top
        };

        var nextProjectModes = new Dictionary<string,string>(_source.ProjectModes, StringComparer.Ordinal);
        var nextThreadRoles = new Dictionary<string,ThreadRole>(_source.ThreadRoles, StringComparer.Ordinal);
        ReadMappings(nextThreadRoles, nextProjectModes);
        result = new MonitorSettings
        {
            ConfigVersion = _source.ConfigVersion,
            LocalDispositions = new(_source.LocalDispositions, StringComparer.Ordinal),
            SyncEnabled = ChkSync.IsChecked == true,
            LocalReadEnabled = ChkLocal.IsChecked == true,
            PublishLocalSnapshot = ChkPublish.IsChecked == true,
            ShowOfflineEnvironments = ChkOffline.IsChecked == true,
            EnvironmentDisplayName = TxtEnvironment.Text.Trim(),
            HubUrl = TxtHub.Text.Trim(),
            ScreenIndex = Math.Max(0, CmbScreen.SelectedIndex),
            DockEdge = edge,
            EdgeOffset = offset < 0 ? -1 : Math.Clamp(offset, 0, 10000),
            CollapsedMaxProjects = (int)SldCollapsedMax.Value,
            CollapsedWidth = SldCollapsedWidth.Value,
            ExpandedWidth = SldExpandedWidth.Value,
            ExpandedMaxHeight = SldExpandedHeight.Value,
            FontScale = Math.Round(SldFontScale.Value, 2),
            Topmost = ChkTopmost.IsChecked == true,
            HoverAutoExpand = ChkHoverExpand.IsChecked == true,
            BlockedAlwaysAboveNeedsAction = ChkBlockedAlwaysTop.IsChecked == true,
            ShowSnoozed = ChkShowSnoozed.IsChecked == true,
            ShowEmptyProjects = ChkShowEmpty.IsChecked == true,
            CustomT3UserDataDir = string.IsNullOrWhiteSpace(DataDir.Text) ? null : DataDir.Text.Trim(),
            WorkCharterModeEnabled = Charter.IsChecked == true,
            UiLanguage = LanguageCode,
            AllowInsecureHttp = AllowHttp.IsChecked == true,
            ThreadRoles = nextThreadRoles,
            ProjectModes = nextProjectModes,
            IgnoredByMessageId = new Dictionary<string, string>(_source.IgnoredByMessageId, StringComparer.Ordinal),
            ManualActionPins = _source.ManualActionPins.ToDictionary(
                kv => kv.Key,
                kv => new ManualPinEntry { MessageId = kv.Value.MessageId, PinnedAt = kv.Value.PinnedAt },
                StringComparer.Ordinal)
        };
        try
        {
            SettingsContract.ParseAdvanced(result, TagJson.Text, AliasJson.Text);
            SettingsContract.Validate(result, saving:true);
            return true;
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or System.Text.Json.JsonException or ArgumentException or UriFormatException)
        {
            MessageBox.Show(this, L("BadSettings"), L("Invalid"), MessageBoxButton.OK, MessageBoxImage.Warning);
            result = null;
            return false;
        }
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        if (TryBuildUpdatedSettings(out var updated) && updated is not null)
        {
            _onPreview(updated);
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (TryBuildUpdatedSettings(out var updated) && updated is not null)
        {
            if (_onSave(updated, SyncPassword.Password.Trim()))
            {
                Close();
            }
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    private static Brush MakeBrush(string hex)
    {
        var c = (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
