using System.IO;
using System.Text.Json;
using T3Monitor.Hub;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

internal static class CompatibilityTests
{
    internal static async Task Run(Action<bool,string> check,string root,string token)
    {
        string path=Path.Combine(root,"mixed");
        Fixture.Create(path,"mixed");
        Fixture.Complete(path);
        Phase4Tests.SetText(path,"Notes\n[PICK]");
        var store=new SettingsStore(Path.Combine(path,"settings.json"));
        var options=new HubOptions { Listen=["127.0.0.1:0"], LocalEnvironmentId="mixed",
            LocalClientConfigPath=store.ConfigPath };
        var config=new MonitorSettings { CustomT3UserDataDir=path, UiLanguage="en-US" };
        config.IntentTags["PendingChoice"]=["[PICK]"];
        config.ModelAliases["gpt-6.3-astra"]="Example";
        store.Save(config);
        if (store.TryLoad()?.CustomT3UserDataDir != path) throw new InvalidDataException("Invalid fixture directory");
        var before=File.ReadAllBytes(store.ConfigPath);
        var key=Path.Combine(path,"sync.token");
        SyncTokenStore.Save(key,token);
        var expected=SnapshotProjection.Project(new T3StateReader(path).ReadSnapshot(config),options.LocalDisplayName);
        await using var app=HubEndpoints.Create(options,path,TimeProvider.System,true);
        await app.StartAsync();
        using var api=new SyncClient(app.Urls.Single(),key);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        HubPage page;
        while ((page=await api.GetAsync(stop.Token)).Environments.Length==0) await Task.Delay(50,stop.Token);
        var sample=page.Environments.Single().Snapshot;
        var actual=sample.Projects.Single().Threads.Single();
        check(sample.DisplayName==SnapshotProjection.DisplayName(Environment.MachineName) &&
            actual.ModelShort=="Example" && actual.Attention.Single().Kind==AttentionKind.PendingChoice &&
            sample.Projects.Single().CharterMode=="Direct" && actual.MessageFingerprint==
            expected.Projects.Single().Threads.Single().MessageFingerprint && before.SequenceEqual(File.ReadAllBytes(store.ConfigPath)),
            "EG-09 shared v4 directory, model alias, custom tag and machine default via hosted collector");
        var template = System.Text.Json.JsonSerializer.Serialize(new MonitorSettings(),SettingsContract.Json);
        check(template.Contains("\"ConfigVersion\": 4") && !template.Contains(token),
            "EG-09 serialized config excludes credentials");
        var view=new RemoteView(page,TimeProvider.System.GetTimestamp());
        var wire=JsonSerializer.Serialize(page,Protocol.Json);
        foreach (bool chinese in new[]{false,true})
        {
            LocalText.Chinese=chinese;
            var remote=SnapshotAggregator.Merge(null,view,config,TimeProvider.System);
            check(remote.Projects.Single().PrimaryThread!.PrimaryAttention!.Label==(chinese?"待选方案":"Choice")
                && JsonSerializer.Serialize(page,Protocol.Json)==wire,"EG-09 language-neutral page, localized client");
        }
        await app.StopAsync();
    }
}
