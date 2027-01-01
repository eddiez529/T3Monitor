using System.Globalization;
using System.Windows;

namespace T3Monitor.Services;

public static class UiText
{
    private static IReadOnlyDictionary<string,string> _strings = new Dictionary<string,string>();
    private static ResourceDictionary? _active;
    public static event Action? Changed;

    public static string Resolve(string language) => language == "auto"
        ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en-US"
        : language;

    public static void Apply(string language)
    {
        var resolved = Resolve(language);
        if (_active != null && LocalText.Chinese == (resolved == "zh-CN")) return;
        var resource = new ResourceDictionary
        {
            Source = new Uri($"/T3Monitor;component/Localization/Strings.{resolved}.xaml", UriKind.Relative)
        };
        var dictionary = resource.Keys.Cast<string>().ToDictionary(k => k, k => (string)resource[k]);
        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (_active != null) merged.Remove(_active);
        _active = resource;
        merged.Add(resource);
        LocalText.Chinese = resolved == "zh-CN";
        _strings = dictionary;
        Changed?.Invoke();
    }

    public static string DisplayMetadata(string text) =>
        text is "[redacted]" or "已隐藏" ? L("Redacted") : text;

    public static string L(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, _strings[key], args);
}
