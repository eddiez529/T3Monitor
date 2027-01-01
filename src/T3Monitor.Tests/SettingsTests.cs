using System.IO;
using System.Text.Json;
using T3Monitor.Models;
using T3Monitor.Services;

internal static class SettingsTests
{
    public static void Run(Action<bool,string> check)
    {
        var dir = Directory.CreateTempSubdirectory("v4-").FullName;
        var file = Path.Combine(dir,"settings.json");
        var store = new SettingsStore(file);
        var fresh = store.Load();
        check(fresh is {ConfigVersion:4, UiLanguage:"auto", WorkCharterModeEnabled:false,
            SyncEnabled:false, AllowInsecureHttp:false, HubUrl:""} && !File.Exists(file),"v4 clean defaults");
        foreach (var version in new[]{1,2,3})
        {
            var original = JsonSerializer.Serialize(new { ConfigVersion=version, FontScale=1.4,
                SyncEnabled=true, HubUrl="https://example.org", CustomT3UserDataDir=dir,
                ThreadRoles=new { t="Reviewer" }, EnvironmentDisplayName="Sample" });
            File.WriteAllText(file,original);
            var old = store.Load();
            store.Save(old);
            var restored = store.Load();
            check(File.ReadAllText(file+".pre-v4.bak")==original && restored is
                { ConfigVersion:4, WorkCharterModeEnabled:true, UiLanguage:"zh-CN", SyncEnabled:true,
                  HubUrl:"https://example.org", EnvironmentDisplayName:"Sample" }
                && restored.CustomT3UserDataDir==dir && restored.ThreadRoles["t"]==ThreadRole.Reviewer
                && restored.FontScale==(version<3?1.0:1.4), $"v{version} -> v4 backup and reload");
            File.Copy(file+".pre-v4.bak",file,true);
            check(store.Load().ThreadRoles["t"]==ThreadRole.Reviewer,"restored original slot readable");
        }
        const string good = """{"PendingChoice":["[PICK]"]}""";
        SettingsContract.ParseAdvanced(fresh,good,"""{"custom":"Nice"}""");
        store.Save(fresh);
        var copy = store.Load().Clone();
        copy.IntentTags["PendingChoice"][0]="[OTHER]";
        check(store.Load().IntentTags["PendingChoice"][0]=="[PICK]" &&
            store.Load().ModelAliases["CUSTOM"]=="Nice","advanced settings round trip and deep clone");
        var before = File.ReadAllBytes(file);
        foreach (var tags in new[]{"{","null","""{"PendingConfirm":null}""",
            """{"PendingChoice":["[A]"],"PendingAction":["[A]"]}""",
            """{"PendingChoice":["[NEEDS-CONFIRM]"]}""","""{"PendingAction":["[x.*]"]}""",
            """{"PendingChoice":["[]"]}""","""{"Other":[]}""","""{"PendingConfirm":["[A\nB]"]}"""})
        {
            try { SettingsContract.ParseAdvanced(copy,tags,"{}"); check(false,"invalid tag accepted"); }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            { check(before.SequenceEqual(File.ReadAllBytes(file)),"invalid tag rejected with unchanged bytes"); }
        }
        foreach (var aliases in new[]{"{","null","""{"x":null}""","""{"x":""}""",
            """{"x":"token=sample"}""","""{"x":"a\nb"}""","""{"a":"1","A":"2"}""",
            JsonSerializer.Serialize(new {x=new string('x',33)})})
        {
            try { SettingsContract.ParseAdvanced(copy,good,aliases); check(false,"invalid alias accepted"); }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            { check(before.SequenceEqual(File.ReadAllBytes(file)),"invalid alias rejected with unchanged bytes"); }
        }
        foreach (string bad in new[]{"{","""{"ConfigVersion":99}""","""{"ConfigVersion":4,"UiLanguage":"other"}"""})
        {
            File.WriteAllText(file,bad);
            store.Load();
            try { store.Save(fresh); check(false,"bad version overwritten"); }
            catch (InvalidDataException) { check(store.InvalidConfig && File.ReadAllText(file)==bad,"invalid config preserved"); }
        }
        Directory.Delete(dir,true);
    }
}
