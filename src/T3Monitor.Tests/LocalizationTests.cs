using System.Globalization;
using System.Windows;
using T3Monitor.Services;

internal static class LocalizationTests
{
    public static void Run(Action<bool,string> check)
    {
        var initial=CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture=new CultureInfo("en-US");
            UiText.Apply("auto");
            var en=System.Windows.Application.Current.Resources.MergedDictionaries.Last();
            check(UiText.L("Copy")=="Copy title" && DisplayFormatter.RoleBadgeText(T3Monitor.Models.ThreadRole.Scheduled)=="Scheduled",
                "auto English UI and core labels");
            CultureInfo.CurrentUICulture=new CultureInfo("zh-CN");
            UiText.Apply("auto");
            var zh=System.Windows.Application.Current.Resources.MergedDictionaries.Last();
            check(UiText.L("Copy")=="复制标题" && DisplayFormatter.RoleBadgeText(T3Monitor.Models.ThreadRole.Scheduled)=="定时" &&
                zh.Keys.Cast<string>().ToHashSet().SetEquals(en.Keys.Cast<string>()) && zh.Count>100,
                "auto Chinese UI and matching resource keys");
            foreach(var key in zh.Keys.Cast<string>())
            {
                var left=System.Text.CompositeFormat.Parse((string)zh[key]);
                var right=System.Text.CompositeFormat.Parse((string)en[key]);
                if(left.MinimumArgumentCount!=right.MinimumArgumentCount) throw new InvalidOperationException(key);
            }
            check(true,"all localized format argument counts match");
            foreach (var lang in new[]{"en-US","zh-CN"})
            {
                UiText.Apply(lang);
                using var menu=T3Monitor.TrayCommands.Create(null, () => {});
                check(menu.Items[0].Text==(lang=="en-US"?"Show / hide HUD":"显示 / 隐藏面板") &&
                    menu.Items[menu.Items.Count-1].Text==(lang=="en-US"?"Exit T3 Monitor":"退出 T3 Monitor"),
                    "localized tray commands "+lang);
            }
        }
        finally { CultureInfo.CurrentUICulture=initial; UiText.Apply("zh-CN"); }
    }
}
