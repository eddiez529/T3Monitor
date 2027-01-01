using System.IO;
using System.Text.Json;
using T3Monitor.Models;

namespace T3Monitor.Services;

public sealed class SettingsStore
{
    public bool InvalidConfig { get; private set; }
    private bool _legacy;

    public string ConfigPath { get; }

    public SettingsStore(string? configPath = null)
    {
        ConfigPath = !string.IsNullOrWhiteSpace(configPath)
            ? configPath
            : Path.Combine(AppContext.BaseDirectory, "t3-monitor.config.json");
    }

    public MonitorSettings Load() => TryLoad() ?? new MonitorSettings();

    public MonitorSettings? TryLoad()
    {
        InvalidConfig = false;
        try
        {
            if (File.Exists(ConfigPath))
            {
                var raw = File.ReadAllText(ConfigPath);
                using var doc = JsonDocument.Parse(raw);
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (!keys.Add(prop.Name)) throw new JsonException();
                var parsed = JsonSerializer.Deserialize<MonitorSettings>(raw, SettingsContract.Json);
                if (parsed is null) throw new JsonException();
                if (!keys.Contains(nameof(MonitorSettings.ConfigVersion))) parsed.ConfigVersion = 1;
                if (parsed.ConfigVersion < 3 && !keys.Contains(nameof(MonitorSettings.FontScale)))
                    parsed.FontScale = 1.40;
                _legacy = parsed.ConfigVersion < 4;
                Normalize(parsed);
                SettingsContract.Validate(parsed);
                return parsed;
            }
        }
        catch
        {
            InvalidConfig = true;
        }

        return null;
    }

    public void Save(MonitorSettings settings)
    {
        if (InvalidConfig) throw new InvalidDataException("Invalid existing configuration");
        Normalize(settings);
        SettingsContract.Validate(settings, saving: true);
        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var json = JsonSerializer.Serialize(settings, SettingsContract.Json);
        try
        {
            File.WriteAllText(tmpPath, json);
            if (_legacy && File.Exists(ConfigPath))
                File.Replace(tmpPath, ConfigPath, ConfigPath + ".pre-v4.bak");
            else File.Move(tmpPath, ConfigPath, overwrite: true);
            _legacy = false;
        }
        finally { File.Delete(tmpPath); }
    }

    public static void Normalize(MonitorSettings s)
    {
        if (s.ConfigVersion is < 1 or > 4) throw new InvalidDataException("Unknown configuration version");
        if (!double.IsFinite(s.EdgeOffset)) s.EdgeOffset = 180;
        if (!double.IsFinite(s.CollapsedWidth)) s.CollapsedWidth = 900;
        if (!double.IsFinite(s.ExpandedWidth)) s.ExpandedWidth = 900;
        if (!double.IsFinite(s.ExpandedMaxHeight)) s.ExpandedMaxHeight = 740;
        if (!double.IsFinite(s.FontScale) || s.FontScale <= 0) s.FontScale = s.ConfigVersion < 3 ? 1.40 : 1.0;

        // One-time v1 -> v2 migration: upgrade untouched legacy defaults (540, 580) to (900, 900)
        // while preserving any user-customized widths and all other settings/mappings.
        if (s.ConfigVersion < 2)
        {
            if (Math.Abs(s.CollapsedWidth - 540.0) < 0.01 && Math.Abs(s.ExpandedWidth - 580.0) < 0.01)
            {
                s.CollapsedWidth = 900;
                s.ExpandedWidth = 900;
            }
            s.ConfigVersion = 2;
        }

        s.EdgeOffset = s.EdgeOffset < 0 ? -1 : Math.Clamp(s.EdgeOffset, 0, 10000);
        s.CollapsedWidth = Math.Clamp(s.CollapsedWidth, 340, 1600);
        s.ExpandedWidth = Math.Clamp(s.ExpandedWidth, 380, 1600);
        if (s.ConfigVersion < 3)
        {
            s.FontScale /= 1.40;
            s.ConfigVersion = 3;
        }
        if (s.ConfigVersion < 4)
        {
            s.WorkCharterModeEnabled = true;
            s.UiLanguage = "zh-CN";
            s.AllowInsecureHttp = false;
            s.ConfigVersion = 4;
        }
        s.FontScale = Math.Round(Math.Clamp(s.FontScale, DisplayFormatter.MinFontScale, DisplayFormatter.MaxFontScale), 2);
        s.LocalDispositions ??= new(StringComparer.Ordinal);
        s.CollapsedMaxProjects = Math.Clamp(s.CollapsedMaxProjects, 0, 15);
        s.ExpandedMaxHeight = Math.Clamp(s.ExpandedMaxHeight, 260, 1000);
        s.ScreenIndex = Math.Max(0, s.ScreenIndex);
        s.HubUrl ??= "";
        s.EnvironmentDisplayName ??= "";
        s.ThreadRoles ??= new(StringComparer.Ordinal);
        s.ProjectModes ??= new(StringComparer.Ordinal);
        s.IgnoredByMessageId ??= new(StringComparer.Ordinal);
        s.ManualActionPins ??= new(StringComparer.Ordinal);

        foreach (var k in s.ManualActionPins.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            s.ManualActionPins.Remove(k);
        foreach (var k in s.ProjectModes.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList())
            s.ProjectModes.Remove(k);
        foreach (var k in s.IgnoredByMessageId.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList())
            s.IgnoredByMessageId.Remove(k);
    }
}
