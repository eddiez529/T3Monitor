using System.Text.Json;
using T3Monitor.Models;
using T3Monitor.Sync;

namespace T3Monitor.Services;

public static class SettingsContract
{
    public static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = true, WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void Validate(MonitorSettings s, bool saving = false)
    {
        if (s.ConfigVersion != 4 || s.UiLanguage is not ("auto" or "zh-CN" or "en-US") ||
            s.CustomT3UserDataDir is {Length: >0} dir && (!Path.IsPathFullyQualified(dir) || dir.Any(char.IsControl)) ||
            s.ProjectModes.Values.Any(m => m is not ("Direct" or "Team" or "Team+A")) ||
            s.ThreadRoles.Values.Any(r => !Enum.IsDefined(r) || r is ThreadRole.Scheduled or ThreadRole.Subagent))
            throw new InvalidDataException("Invalid settings");
        ValidateAdvanced(s);
        if (saving && (s.SyncEnabled || s.HubUrl.Length > 0))
            EndpointPolicy.Client(s.HubUrl, s.AllowInsecureHttp);
    }

    private static bool Safe(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value == value.Trim()
        && !value.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
        && !SnapshotProjection.Sensitive(value);

    public static void ValidateAdvanced(MonitorSettings s)
    {
        if (s.IntentTags == null || s.ModelAliases == null || s.ModelAliases.Count > 256)
            throw new InvalidDataException("Invalid mappings");
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, tags) in s.IntentTags)
        {
            if (name is not ("PendingChoice" or "PendingConfirm" or "PendingAction") ||
                tags == null || tags.Length > 64) throw new InvalidDataException("Invalid category");
            foreach (var tag in tags)
            {
                if (!Safe(tag, 64) || tag.Length < 3 ||
                    !((tag[0] == '[' && tag[^1] == ']') || (tag[0] == '【' && tag[^1] == '】')) ||
                    tag[1..^1].Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_')) ||
                    !used.Add(tag) || IntentClassifier.Evaluate(tag,ThreadRole.Normal).Kind != null)
                    throw new InvalidDataException("Invalid tag");
            }
        }
        var aliases = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key,value) in s.ModelAliases)
            if (!Safe(key,128) || !Safe(value,32) || !aliases.TryAdd(key,value))
                throw new InvalidDataException("Invalid alias");
        s.ModelAliases = aliases;
    }

    public static void ParseAdvanced(MonitorSettings s,string tags,string aliases)
    {
        var copy = s.Clone();
        copy.IntentTags = JsonSerializer.Deserialize<Dictionary<string,string[]>>(tags,Json) ?? throw new JsonException();
        copy.ModelAliases = JsonSerializer.Deserialize<Dictionary<string,string>>(aliases,Json) ?? throw new JsonException();
        ValidateAdvanced(copy);
        s.IntentTags = copy.IntentTags;
        s.ModelAliases = copy.ModelAliases;
    }
}
