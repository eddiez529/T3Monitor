using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

internal static class IntentAndRoleTests
{
    public static void Run(Action<bool,string> check)
    {
        var settings = new MonitorSettings();
        settings.IntentTags["PendingAction"]=["[FOLLOW-UP]"];
        foreach (var (tag,kind) in new[]{("[NEEDS-CHOICE]",AttentionKind.PendingChoice),
            ("[NEEDS-CONFIRM]",AttentionKind.PendingConfirm),("[NEEDS-ACTION]",AttentionKind.PendingAction),
            ("[FOLLOW-UP]",AttentionKind.PendingAction)})
        {
            AttentionKind? Parse(string text) => IntentClassifier.Evaluate(text,ThreadRole.Normal,settings.IntentTags).Kind;
            check(Parse("text\r\n**"+tag+"**")==kind && Parse("~~~\n"+tag)==null &&
                Parse(tag+" extra")==null && Parse("please "+tag)==null && Parse(tag.ToLowerInvariant())==null,
                "literal terminal tag "+kind);
        }
        settings.ModelAliases["astra"]="Custom";
        check(ModelAliases.FormatModelShort("astra","test",null,settings.ModelAliases)=="Custom" &&
            ModelAliases.FormatModelShort("astra","test")=="Astra","alias precedence");
        var now = DateTimeOffset.UtcNow;
        var raw = new T3StateReader.RawThreadRow("t","p","Demo R 0229","p","astra",null,null,null,null,
            null,null,null,null,null,null,false,now,now);
        var db = new T3StateReader.RawDbSnapshot(new(){["p"]=new("p","Project","",null,now)},[],[raw],
            new(),new(),new(),new(),new(),new(),new());
        MonitorSnapshot Read() => T3StateReader.BuildMonitorSnapshot(db,settings,"sample","",now);
        check(Read().Projects.Single().VisibleThreads.Single() is {Role:ThreadRole.Normal,ModelShort:"Custom"},
            "generic ignores exact title grammar");
        db.ScheduledThreadIds.Add("t");
        check(Read().Projects.Single().VisibleThreads.Single().Role==ThreadRole.Scheduled,"DB role overrides title");
        db.ScheduledThreadIds.Clear();
        settings.ThreadRoles["t"]=ThreadRole.Reviewer;
        var project=SnapshotProjection.Project(Read(),"Sample").Projects.Single();
        check(project is {CharterMode:"Direct",HiddenReviewerCount:0,IsReviewOnlyProgress:false,
            Threads:[{Role:ThreadRole.Reviewer}]},"generic manual reviewer visible");
        db.LatestRuns["t"]=new("t","r",1,"running",now,now,now,null);
        check(SnapshotProjection.Project(Read(),"Sample").Projects.Single().IsReviewOnlyProgress,
            "v2 active reviewer invariant");
        db.LatestRuns.Clear();
        settings.WorkCharterModeEnabled=true;
        check(Read().Projects.Count==0,"Charter restores hidden idle reviewer");
    }
}
