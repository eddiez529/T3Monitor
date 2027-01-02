using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

bool liveDb = args is ["--live-db"];
if (!liveDb && args.Length != 0) return 2;
if (!liveDb) IsolatedHudHost.RestrictTo();
int passed = 0;
int failed = 0;

void Assert(bool cond, string name, string detail = "")
{
    if (cond)
    {
        passed++;
        Console.WriteLine($"  [PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  [FAIL] {name} {(string.IsNullOrEmpty(detail) ? "" : "-> " + detail)}");
    }
}

static bool HasOrphanSurrogate(string s)
{
    for (int i = 0; i < s.Length; i++)
    {
        if (char.IsHighSurrogate(s[i]))
        {
            if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return true;
            i++;
        }
        else if (char.IsLowSurrogate(s[i]))
        {
            return true;
        }
    }
    return false;
}

SettingsTests.Run((ok,name) => Assert(ok,name));
IntentAndRoleTests.Run((ok,name) => Assert(ok,name));
var baseNow = DateTimeOffset.UtcNow;

Console.WriteLine("=== 1. EG-01: Closed Right-to-Left Role Grammar, Direct Role & Grapheme-Safe Tail Truncation ===");
var explicitRoles = new Dictionary<string, ThreadRole>(StringComparer.Ordinal)
{
    ["t_mapped_r"] = ThreadRole.Reviewer,
    ["t_mapped_a"] = ThreadRole.Architect,
    ["t_mapped_o"] = ThreadRole.Orchestrator,
    ["t_mapped_d"] = ThreadRole.Direct,
    ["t_force_normal"] = ThreadRole.Normal
};

// Layer 1: Explicit ThreadRoles & DB structural fields (highest priority)
var (r1, c1) = DisplayFormatter.ResolveRole("t_mapped_r", "任意普通标题", null, false, explicitRoles);
Assert(r1 == ThreadRole.Reviewer && c1, "Explicit ThreadRoles mapping confirms Reviewer");

var (rDirectMap, cDirectMap) = DisplayFormatter.ResolveRole("t_mapped_d", "任意普通标题", null, false, explicitRoles);
Assert(rDirectMap == ThreadRole.Direct && cDirectMap && DisplayFormatter.RoleBadgeText(rDirectMap) == "D",
    "Explicit ThreadRoles mapping confirms Direct with badge 'D'");

var (rOverride, cOverride) = DisplayFormatter.ResolveRole("t_force_normal", "演示Suite R 1226", null, false, explicitRoles);
Assert(rOverride == ThreadRole.Normal && cOverride, "Explicit ThreadRoles Normal overrides structured R title");

var (r2, c2) = DisplayFormatter.ResolveRole("t_sub", "任意子代理", "subagent", false, explicitRoles);
Assert(r2 == ThreadRole.Subagent && c2, "Lineage subagent confirms Subagent");

var (r3, c3) = DisplayFormatter.ResolveRole("t_sched", "演示项目｜晨检 1226", null, true, explicitRoles);
Assert(r3 == ThreadRole.Scheduled && c3, "Scheduled table confirms Scheduled");

Assert(DisplayFormatter.FormatRoleChangeToast("演示Suite R 1226", null) == "已恢复按标题规范识别：演示Suite R 1226",
    "R5 P2-3: Restoring default role formats exact toast '已恢复按标题规范识别：{title}'");

// Layer 2: Strict right-to-left space-delimited title positive cases (<project> <A|O|D|R|R-N> <MMDD>)
(string Title, ThreadRole Expected)[] positiveTitles =
[
    ("Infra  R 1226", ThreadRole.Reviewer),
    ("样例Atlas R 1226", ThreadRole.Reviewer),
    ("演示Suite A 1226", ThreadRole.Architect),
    ("样例中心 O 1226", ThreadRole.Orchestrator),
    ("演示 D 1226", ThreadRole.Direct),
    ("资料集 R-1 1226", ThreadRole.Reviewer),
    ("资料集 R-2 1226", ThreadRole.Reviewer),
    ("资料集 R-10 1226", ThreadRole.Reviewer),
    ("项目 R 0229", ThreadRole.Reviewer)
];
foreach (var (title, expected) in positiveTitles)
{
    var (rp, cp) = DisplayFormatter.ResolveRole("t_pos", title, null, false, explicitRoles);
    Assert(rp == expected && cp, $"EG-01 positive title '{title}' => {expected}", $"actual={rp}, confirmed={cp}");
}

// Layer 2: Strict right-to-left negative controls — ALL MUST stay (Normal, IsConfirmed: false)
string[] negativeNormalTitles =
[
    "项目 R 复盘 1226",
    "项目[R]数据分析 1226",
    "项目 R 1226 后续",
    "项目 R R 1226",
    "项目 O 与 R 1226",
    "项目 R-0 1226",
    "项目 R-00 1226",
    "项目 R-01 1226",
    "项目 R--1 1226",
    "项目 R-1.5 1226",
    "项目 R-１ 1226",
    "[R] 数据分析",
    "[R] 数据分析 1226",
    "【R】数据分析 1226",
    "R 语言数据处理",
    "R 语言数据处理 1226",
    "独立审查流程改造",
    "独立审查流程改造 1226",
    "工作方式讨论（Team+A）1226",
    "资料集 R-2 1226 (Astra High)", // Updated per strict right-to-left closed grammar: trailing non-MMDD suffix stays Normal
    "项目 O 与 R 讨论 1226",
    "1226 项目 R",
    "项目 R 0000",
    "项目 R 0230",
    "项目 R 0431",
    "项目 R 1301",
    "项目 R 2026",
    "项目 R １２２６",
    "项目 a bug 1226",
    "Review PR 1226",
    "T3 线程状态看板",
    "远程连接高丢包与延迟"
];
foreach (var neg in negativeNormalTitles)
{
    var (rn, cn) = DisplayFormatter.ResolveRole("t_neg", neg, null, false, explicitRoles);
    Assert(rn == ThreadRole.Normal && !cn, $"EG-01 negative control '{neg}' stays Normal (never auto-hidden)", $"actual={rn}, confirmed={cn}");
}
var (rOver10, cOver10) = DisplayFormatter.ResolveRole("t_neg", "项目 R-1000000000 1226", null, false, explicitRoles);
Assert(rOver10 == ThreadRole.Normal && !cOver10, "EG-01 negative control '项目 R-1000000000 1226' (10-digit overflow) stays Normal", $"actual={rOver10}, confirmed={cOver10}");
var (rMax9, cMax9) = DisplayFormatter.ResolveRole("t_pos", "项目 R-999999999 1226", null, false, explicitRoles);
Assert(rMax9 == ThreadRole.Reviewer && cMax9, "EG-01 positive title '项目 R-999999999 1226' (9-digit max) => Reviewer", $"actual={rMax9}, confirmed={cMax9}");

// EG-01: Tail Excerpt & Tail Tooltip boundaries
var longExplain160 = new string('进', 160);
var multiLineWithTrailingAsk = $"{longExplain160}\n请批准继续。";
var tailExcerpt1 = DisplayFormatter.ExtractTailExcerpt(multiLineWithTrailingAsk, 130);
Assert(tailExcerpt1.Length == 130 && tailExcerpt1.StartsWith("…", StringComparison.Ordinal) && tailExcerpt1.EndsWith("请批准继续。", StringComparison.Ordinal),
    "EG-01: 160-char explanation + newline '请批准继续。' preserves trailing ask from END backwards",
    $"len={tailExcerpt1.Length}, text={tailExcerpt1}");

var singleLongLine240 = new string('说', 230) + "是否同意直接发布？";
var tailExcerpt2 = DisplayFormatter.ExtractTailExcerpt(singleLongLine240, 130);
Assert(tailExcerpt2.Length == 130 && tailExcerpt2.StartsWith("…", StringComparison.Ordinal) && tailExcerpt2.EndsWith("是否同意直接发布？", StringComparison.Ordinal),
    "EG-01: 240-char single line preserves trailing '是否同意直接发布？'",
    $"len={tailExcerpt2.Length}");

var shortMsg = "## 结论\n---\n已交付[报告](file:///a.md)，**等待**确认。\n***\n===";
var shortExcerpt = DisplayFormatter.ExtractTailExcerpt(shortMsg, 130);
Assert(shortExcerpt == "结论 已交付报告，等待确认。",
    "EG-01: Short message (<=130 chars) filters pure separators & returns intact without ellipsis",
    shortExcerpt);

// Single-char trailing lines MUST be preserved (not dropped by Length > 1)
Assert(DisplayFormatter.ExtractTailExcerpt("结论如下\n否", 130) == "结论如下 否"
       && DisplayFormatter.ExtractTailTooltip("结论如下\n否", 600) == "结论如下\n否",
    "EG-01: Single-char trailing line '结论如下\\n否' preserved in Excerpt and Tooltip");
Assert(DisplayFormatter.ExtractTailExcerpt("选择\nA", 130) == "选择 A"
       && DisplayFormatter.ExtractTailTooltip("选择\nA", 600) == "选择\nA",
    "EG-01: Single-char trailing line '选择\\nA' preserved in Excerpt and Tooltip");
Assert(DisplayFormatter.ExtractTailExcerpt("结果\n1", 130) == "结果 1"
       && DisplayFormatter.ExtractTailExcerpt("完成\n😀", 130) == "完成 😀",
    "EG-01: Single-digit '1' and Emoji trailing lines preserved");

// 800-char paragraph + '\n请批准继续。' Tooltip keeps both tail of prior paragraph AND '\n请批准继续。' within 600 chars
var para800 = new string('甲', 790) + "关键前段结尾0123";
var tooltip800 = DisplayFormatter.ExtractTailTooltip($"{para800}\n请批准继续。", 600);
Assert(tooltip800.Length <= 600 && tooltip800.Length > 580
       && tooltip800.StartsWith("…", StringComparison.Ordinal)
       && tooltip800.Contains("关键前段结尾0123\n请批准继续。", StringComparison.Ordinal)
       && tooltip800.EndsWith("\n请批准继续。", StringComparison.Ordinal)
       && !HasOrphanSurrogate(tooltip800),
    "EG-01: 800-char paragraph + '\\n请批准继续。' Tooltip keeps prior tail + trailing ask within <=600 chars",
    $"len={tooltip800.Length}");

// Multi-line 1000+ char Tooltip (updated from old '…\n' prefix to unified grapheme-safe '…' prefix)
var longMultiline1000 = string.Join("\n", Enumerable.Range(1, 15).Select(i => $"第{i:D2}段进展说明：" + new string('文', 65))) + "\n最终结论：请批准继续。";
var tailTooltip = DisplayFormatter.ExtractTailTooltip(longMultiline1000, 600);
Assert(tailTooltip.Length <= 600 && tailTooltip.Length > 550
       && tailTooltip.StartsWith("…", StringComparison.Ordinal)
       && tailTooltip.EndsWith("最终结论：请批准继续。", StringComparison.Ordinal)
       && !HasOrphanSurrogate(tailTooltip),
    "EG-01: ExtractTailTooltip preserves up to 600 chars of multi-line trailing context",
    $"len={tailTooltip.Length}");

// Last line 599 / 600 chars with preceding line strictly <= 600
var tipLast599 = DisplayFormatter.ExtractTailTooltip("前置说明\n" + new string('末', 599), 600);
var tipLast600 = DisplayFormatter.ExtractTailTooltip("前置说明\n" + new string('末', 600), 600);
Assert(tipLast599.Length == 600 && tipLast600.Length == 600
       && tipLast599.StartsWith("…", StringComparison.Ordinal) && tipLast600.StartsWith("…", StringComparison.Ordinal),
    "EG-01: Preceding line + 599/600-char last line strictly obeys Length <= 600",
    $"len599={tipLast599.Length}, len600={tipLast600.Length}");

// Sweep boundary maxChars = -1, 0, 1, 2, 129, 130, 131, 598, 599, 600, 601
int[] boundaryMaxChars = [-1, 0, 1, 2, 129, 130, 131, 598, 599, 600, 601];
var sweepInput = new string('测', 620) + "\n尾行内容结束。";
bool sweepOk = true;
string sweepFailDetail = "";
foreach (var mc in boundaryMaxChars)
{
    var ex = DisplayFormatter.ExtractTailExcerpt(sweepInput, mc);
    var tp = DisplayFormatter.ExtractTailTooltip(sweepInput, mc);
    int expectedMax = Math.Max(0, mc);
    if (mc <= 0 && (ex.Length != 0 || tp.Length != 0))
    {
        sweepOk = false;
        sweepFailDetail = $"mc={mc} returned non-empty ex={ex.Length}, tp={tp.Length}";
        break;
    }
    if (ex.Length > expectedMax || tp.Length > expectedMax || HasOrphanSurrogate(ex) || HasOrphanSurrogate(tp))
    {
        sweepOk = false;
        sweepFailDetail = $"mc={mc} violated limit/surrogate: ex={ex.Length}, tp={tp.Length}";
        break;
    }
}
Assert(sweepOk, "EG-01: Boundary maxChars sweep (-1,0,1,2,129,130,131,598,599,600,601) strictly satisfies <=maxChars & surrogate safety", sweepFailDetail);

// Emoji UTF-16 surrogate pair boundary truncation (😀 is 2 UTF-16 code units)
var emojiText1 = "xx😀b"; // length 5: 'x'(0), 'x'(1), '\uD83D'(2), '\uDE00'(3), 'b'(4)
var emojiText2 = "ab😀";  // length 4: 'a'(0), 'b'(1), '\uD83D'(2), '\uDE00'(3)
bool emojiOk = true;
string emojiDetail = "";
for (int mc = 0; mc <= 6; mc++)
{
    var rA = DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText1, mc);
    var rB = DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText2, mc);
    if (rA.Length > mc || rB.Length > mc || HasOrphanSurrogate(rA) || HasOrphanSurrogate(rB))
    {
        emojiOk = false;
        emojiDetail = $"mc={mc}: rA='{rA}'(len {rA.Length}), rB='{rB}'(len {rB.Length})";
        break;
    }
}
Assert(emojiOk
       && DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText1, 3) == "…b"
       && DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText1, 4) == "…😀b"
       && DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText2, 1) == ""
       && DisplayFormatter.TruncateFromEndGraphemeSafe(emojiText2, 3) == "…😀",
    "EG-01: Truncation falling squarely on Emoji (😀) produces zero orphan UTF-16 surrogates",
    emojiDetail);

Assert(DisplayFormatter.FormatElapsed(baseNow.AddSeconds(10), baseNow) == "0s", "Future clock skew => 0s");
Assert(DisplayFormatter.FormatElapsed(baseNow.AddMinutes(-65), baseNow) == "1h 05m", "FormatElapsed 1h 05m");
Assert(DisplayFormatter.FormatElapsed(baseNow.AddSeconds(-125), baseNow) == "02m 05s", "FormatElapsed 02m 05s");

Console.WriteLine("\n=== 2. EG-03: Strict Confirmed-R Visibility, Multi-Seat R, Direct Role & Orthogonal Execution/Attention ===");
var dummyProj = new T3StateReader.RawProjectRow("p1", "TestProj", "C:\\x", null, baseNow);

ThreadItem MakeThread(
    string id,
    ThreadRole role,
    bool confirmed,
    ExecutionState exec,
    DateTimeOffset ts,
    AttentionItem[]? attentions = null)
{
    var list = attentions ?? Array.Empty<AttentionItem>();
    var bucket = list.Length > 0 ? ProjectBucket.Attention : (exec != ExecutionState.Stopped ? ProjectBucket.Working : ProjectBucket.Standby);
    var priTs = list.Length > 0 ? list[0].OccurredAt : ts;
    return new ThreadItem
    {
        ThreadId = id,
        ProjectId = "p1",
        ProjectTitle = "TestProj",
        Title = id,
        Role = role,
        IsRoleConfirmed = confirmed,
        Provider = "codex",
        ModelRaw = "gpt-6.3-astra",
        ModelShort = "Astra",
        ExecutionState = exec,
        ExecutionStartedAt = exec != ExecutionState.Stopped ? ts.AddMinutes(-30) : null,
        ExecutionLabel = exec == ExecutionState.Working ? "运行中" : (exec == ExecutionState.Waiting ? "等子代理(1)" : ""),
        AttentionItems = list,
        Bucket = bucket,
        PriorityTimestamp = priTs,
        UpdatedAt = ts
    };
}

var defaultSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" };

var p2a = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("A", ThreadRole.Architect, true, ExecutionState.Stopped, baseNow),
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Stopped, baseNow),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Stopped, baseNow)
}, defaultSettings);
Assert(p2a.VisibleThreads.All(t => t.Role != ThreadRole.Reviewer) && p2a.HiddenReviewerThreads.Count == 1 && p2a.CharterMode == "Team+A",
    "Case 2a: Idle confirmed R hidden, confirmed A+O derives Team+A");

var p2b = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("A", ThreadRole.Architect, true, ExecutionState.Stopped, baseNow.AddMinutes(-10)),
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Stopped, baseNow.AddMinutes(-8)),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow)
}, defaultSettings);
Assert(p2b.VisibleThreads.Any(t => t.Role == ThreadRole.Reviewer) && p2b.IsReviewOnlyProgress && p2b.Bucket == ProjectBucket.Working,
    "Case 2b: Working confirmed R shown when all other active threads are stopped");

var p2c = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Stopped, baseNow.AddMinutes(-8)),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Waiting, baseNow)
}, defaultSettings);
Assert(p2c.VisibleThreads.Any(t => t.Role == ThreadRole.Reviewer) && p2c.IsReviewOnlyProgress,
    "Case 2c: Waiting confirmed R shown when all other active threads are stopped");

var p2d = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Working, baseNow, new[]
    {
        new AttentionItem { Kind = AttentionKind.ChildFailed, Severity = AttentionSeverity.Blocked, Label = "子代理报错", OccurredAt = baseNow.AddMinutes(-1), SourceThreadId = "child1" }
    }),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow)
}, defaultSettings);
Assert(p2d.VisibleThreads.All(t => t.Role != ThreadRole.Reviewer) && !p2d.IsReviewOnlyProgress
       && p2d.VisibleThreads[0].IsActivelyExecuting && p2d.VisibleThreads[0].HasBlockedAttention,
    "Case 2d: Running O with child failure keeps R hidden & retains both Working + Blocked facts");

var p2e = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow, new[]
    {
        new AttentionItem { Kind = AttentionKind.ChildFailed, Severity = AttentionSeverity.Blocked, Label = "子代理报错", OccurredAt = baseNow.AddMinutes(-1), SourceThreadId = "r_child" }
    })
}, defaultSettings);
Assert(p2e.VisibleThreads.Count == 1 && p2e.VisibleThreads[0].Role == ThreadRole.Reviewer && p2e.IsReviewOnlyProgress,
    "Case 2e: Running confirmed R with child failure stays visible (project does not vanish)");

var p2f = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Stopped, baseNow.AddMinutes(-10)),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Stopped, baseNow, new[]
    {
        new AttentionItem { Kind = AttentionKind.Approval, Severity = AttentionSeverity.Blocked, Label = "卡在审批", OccurredAt = baseNow, SourceThreadId = "R" }
    })
}, defaultSettings);
Assert(p2f.VisibleThreads.All(t => t.Role != ThreadRole.Reviewer),
    "Case 2f: Stopped confirmed R does NOT bypass hiding via orphaned Approval");

// Multi-seat confirmed R (R-1 & R-2) + Direct role visibility
var p2MultiRShow = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("D", ThreadRole.Direct, true, ExecutionState.Stopped, baseNow.AddMinutes(-10)),
    MakeThread("R-1", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow.AddMinutes(-2)),
    MakeThread("R-2", ThreadRole.Reviewer, true, ExecutionState.Waiting, baseNow.AddMinutes(-1))
}, defaultSettings);
Assert(p2MultiRShow.CharterMode == "Direct"
       && p2MultiRShow.VisibleThreads.Any(t => t.ThreadId == "D")
       && p2MultiRShow.VisibleThreads.Any(t => t.ThreadId == "R-1")
       && p2MultiRShow.VisibleThreads.Any(t => t.ThreadId == "R-2")
       && p2MultiRShow.HiddenReviewerThreads.Count == 0
       && p2MultiRShow.IsReviewOnlyProgress,
    "Case 2g (EG-03): Multi-seat R-1 & R-2 both visible when Direct D is stopped; D stays always visible");

var p2MultiRHide = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("D", ThreadRole.Direct, true, ExecutionState.Working, baseNow),
    MakeThread("R-1", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow.AddMinutes(-2)),
    MakeThread("R-2", ThreadRole.Reviewer, true, ExecutionState.Waiting, baseNow.AddMinutes(-1))
}, defaultSettings);
Assert(p2MultiRHide.VisibleThreads.Count == 1 && p2MultiRHide.VisibleThreads[0].ThreadId == "D"
       && p2MultiRHide.HiddenReviewerThreads.Count == 2 && !p2MultiRHide.IsReviewOnlyProgress,
    "Case 2h (EG-03): When Direct D is working, BOTH R-1 and R-2 are hidden while D remains visible");

Console.WriteLine("\n=== 3. EG-02: SettingsStore Sanitization & Direct/Normal/Reviewer Round-Trip ===");
var tmpCfg = Path.Combine(Path.GetTempPath(), $"t3mon_cfg_{Guid.NewGuid():N}.json");
try
{
    var store = new SettingsStore(tmpCfg);
    var s = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
        EdgeOffset = double.NaN,
        CollapsedWidth = double.PositiveInfinity,
        ExpandedWidth = double.NegativeInfinity,
        ExpandedMaxHeight = double.NaN,
        CollapsedMaxProjects = 99,
        BlockedAlwaysAboveNeedsAction = true
    };
    s.ThreadRoles["tid_r"] = ThreadRole.Reviewer;
    s.ThreadRoles["tid_d"] = ThreadRole.Direct;
    s.ThreadRoles["tid_n"] = ThreadRole.Normal;
    s.ProjectModes["pid_1"] = "Team+A";
    s.ProjectModes["pid_empty"] = "   ";
    s.IgnoredByMessageId["tid_blank"] = "";
    s.ManualActionPins["tid_p"] = new ManualPinEntry { MessageId = "m42", PinnedAt = baseNow.AddMinutes(-3) };
    s.ManualActionPins["tid_null"] = null!;
    store.Save(s);

    var reloaded = store.Load();
    Assert(double.IsFinite(reloaded.EdgeOffset) && double.IsFinite(reloaded.CollapsedWidth)
           && double.IsFinite(reloaded.ExpandedWidth) && double.IsFinite(reloaded.ExpandedMaxHeight)
           && reloaded.CollapsedMaxProjects == 15
           && !reloaded.ProjectModes.ContainsKey("pid_empty")
           && !reloaded.IgnoredByMessageId.ContainsKey("tid_blank")
           && !reloaded.ManualActionPins.ContainsKey("tid_null"),
        "EG-02: SettingsStore.Normalize sanitizes NaN/Infinity, clamps bounds & strips blank/null entries");
    Assert(reloaded.ThreadRoles.TryGetValue("tid_r", out var rr) && rr == ThreadRole.Reviewer
           && reloaded.ThreadRoles.TryGetValue("tid_d", out var rd) && rd == ThreadRole.Direct
           && reloaded.ThreadRoles.TryGetValue("tid_n", out var rn) && rn == ThreadRole.Normal
           && reloaded.ProjectModes.TryGetValue("pid_1", out var pm) && pm == "Team+A"
           && reloaded.ManualActionPins.TryGetValue("tid_p", out var mp) && mp.MessageId == "m42"
           && reloaded.BlockedAlwaysAboveNeedsAction,
        "EG-02: SettingsStore round-trips Direct/Normal/Reviewer, ProjectModes, ManualActionPins & sort flag");
}
finally { try { File.Delete(tmpCfg); } catch { } }

Console.WriteLine("\n=== 4. EG-03: Dedicated 3-Level Broken-Chain Single Display Root Invariant ===");
var tmpBrokenDir = Path.Combine(Path.GetTempPath(), $"t3mon_broken_{Guid.NewGuid():N}");
Directory.CreateDirectory(tmpBrokenDir);
if (!liveDb) IsolatedHudHost.RestrictTo(tmpBrokenDir);
try
{
    var brokenDb = Path.Combine(tmpBrokenDir, "statev2.sqlite");
    File.WriteAllText(Path.Combine(tmpBrokenDir, "environment-id"), "env-broken");
    File.WriteAllText(Path.Combine(tmpBrokenDir, "server-runtime.json"), "{\"origin\":\"http://127.0.0.1:3773\"}");

    using (var con = new SqliteConnection($"Data Source={brokenDb};Pooling=false"))
    {
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE projection_projects (project_id TEXT PRIMARY KEY, title TEXT NOT NULL, workspace_root TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, updated_at TEXT NOT NULL);
            CREATE TABLE scheduled_tasks (task_id TEXT PRIMARY KEY, enabled INTEGER NOT NULL, thread_id TEXT);
            CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, title TEXT NOT NULL, default_provider TEXT NOT NULL, provider_instance_id TEXT, active_provider_thread_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, ordinal INTEGER NOT NULL, status TEXT NOT NULL, requested_at TEXT NOT NULL, completed_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_subagents (subagent_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, origin TEXT NOT NULL, provider TEXT NOT NULL, provider_instance_id TEXT, child_thread_id TEXT, status TEXT NOT NULL, completion_delivery_state TEXT, started_at TEXT, completed_at TEXT, updated_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runtime_requests (runtime_request_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_turn_items (turn_item_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, run_id TEXT, ordinal INTEGER DEFAULT 0, type TEXT NOT NULL, status TEXT NOT NULL, updated_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_messages (message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, role TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
        """;
        cmd.ExecuteNonQuery();

        var bT30 = baseNow.AddMinutes(-30).ToString("O");
        var bT10 = baseNow.AddMinutes(-10).ToString("O");
        var bT5 = baseNow.AddMinutes(-5).ToString("O");
        var bT2 = baseNow.AddMinutes(-2).ToString("O");
        var bFuture = baseNow.AddHours(3).ToString("O");

        // O(snoozed) -> D(completed, subagent of O) -> G(running + pending approval, subagent of D)
        cmd.CommandText = """
            INSERT INTO projection_projects VALUES ('pChain', 'BrokenChainProj', 'C:\bc', NULL, NULL, '__T2__');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_bc_o', 'pChain', 'Chain O 1226', 'codex', 'codex', 'pt_o', '__T30__', '__T10__', NULL, NULL, '{"snoozedUntil":"__TFUTURE__","lastVisitedAt":"__T5__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_bc_o', 't_bc_o', 1, 'completed', '__T30__', '__T10__', '{}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_bc_d', 'pChain', 'Child D', 'antigravity', 'antigravity', 'pt_d', '__T10__', '__T5__', NULL, NULL, '{"lastVisitedAt":"__T5__","lineage":{"parentThreadId":"t_bc_o","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_bc_d', 't_bc_d', 1, 'completed', '__T10__', '__T5__', '{}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_bc_g', 'pChain', 'Grandchild G', 'antigravity', 'antigravity', 'pt_g', '__T5__', '__T2__', NULL, NULL, '{"lineage":{"parentThreadId":"t_bc_d","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_bc_g', 't_bc_g', 1, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__"}');
            INSERT INTO orchestration_v2_projection_subagents VALUES ('sub_bc_g', 't_bc_d', 'app_owned', 'antigravity', 'antigravity', 't_bc_g', 'running', NULL, '__T5__', NULL, '__T2__', '{"title":"Grandchild G","modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_bc_g', 't_bc_g', 'command', 'pending', '__T2__', '{}');
        """
        .Replace("__T30__", bT30)
        .Replace("__T10__", bT10)
        .Replace("__T5__", bT5)
        .Replace("__T2__", bT2)
        .Replace("__TFUTURE__", bFuture);
        cmd.ExecuteNonQuery();
    }

    var brokenReader = new T3StateReader(tmpBrokenDir);
    var snapHideSnoozed = brokenReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", ShowSnoozed = false });
    Assert(string.IsNullOrEmpty(snapHideSnoozed.ReadError)
           && snapHideSnoozed.Summary.BlockedCount == 1
           && snapHideSnoozed.Summary.WorkingCount == 1
           && snapHideSnoozed.Summary.ActiveSubagentCount == 1
           && snapHideSnoozed.Summary.ActiveThreadCount == 1
           && snapHideSnoozed.Projects[0].VisibleThreads.Count == 1
           && snapHideSnoozed.Projects[0].VisibleThreads[0].ThreadId == "t_bc_d"
           && snapHideSnoozed.Projects[0].VisibleThreads[0].ActiveSubagents.Count == 1
           && snapHideSnoozed.Projects[0].VisibleThreads[0].ActiveSubagents[0].ChildThreadId == "t_bc_g",
        "EG-03: Broken 3-level chain (ShowSnoozed=false): D is sole display root, G mounts once -> Blocked=1, Working=1, Subagents=1",
        $"Blocked={snapHideSnoozed.Summary.BlockedCount}, Working={snapHideSnoozed.Summary.WorkingCount}, Sub={snapHideSnoozed.Summary.ActiveSubagentCount}, Threads={snapHideSnoozed.Summary.ActiveThreadCount}");

    var snapShowSnoozed = brokenReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", ShowSnoozed = true });
    Assert(string.IsNullOrEmpty(snapShowSnoozed.ReadError)
           && snapShowSnoozed.Summary.BlockedCount == 1
           && snapShowSnoozed.Summary.WorkingCount == 1
           && snapShowSnoozed.Summary.ActiveSubagentCount == 1
           && snapShowSnoozed.Summary.ActiveThreadCount == 1
           && snapShowSnoozed.Projects[0].VisibleThreads.Count == 1
           && snapShowSnoozed.Projects[0].VisibleThreads[0].ThreadId == "t_bc_o"
           && snapShowSnoozed.Projects[0].VisibleThreads[0].ActiveSubagents.Count == 1
           && snapShowSnoozed.Projects[0].VisibleThreads[0].ActiveSubagents[0].ChildThreadId == "t_bc_g",
        "EG-03: Full 3-level chain (ShowSnoozed=true): O is sole display root, G mounts once -> Blocked=1, Working=1, Subagents=1",
        $"Blocked={snapShowSnoozed.Summary.BlockedCount}, Working={snapShowSnoozed.Summary.WorkingCount}, Sub={snapShowSnoozed.Summary.ActiveSubagentCount}, Threads={snapShowSnoozed.Summary.ActiveThreadCount}");
}
finally
{
    try { Directory.Delete(tmpBrokenDir, true); } catch { }
}

Console.WriteLine("\n=== 5. Isolated WAL SQLite E2E Tests (EG-01/EG-03/EG-04/EG-06/EG-07) ===");
var tmpDir = Path.Combine(Path.GetTempPath(), $"t3mon_test_{Guid.NewGuid():N}");
Directory.CreateDirectory(tmpDir);
if (!liveDb) IsolatedHudHost.RestrictTo(tmpDir);
try
{
    var tmpDb = Path.Combine(tmpDir, "statev2.sqlite");
    File.WriteAllText(Path.Combine(tmpDir, "environment-id"), "env-test-1");
    File.WriteAllText(Path.Combine(tmpDir, "server-runtime.json"), "{\"origin\":\"http://127.0.0.1:3773\"}");

    using (var con = new SqliteConnection($"Data Source={tmpDb};Pooling=false"))
    {
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        var mode = (string?)cmd.ExecuteScalar();
        Assert(string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase), "WAL mode enabled on synthetic DB", mode ?? "");

        cmd.CommandText = """
            CREATE TABLE projection_projects (project_id TEXT PRIMARY KEY, title TEXT NOT NULL, workspace_root TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, updated_at TEXT NOT NULL);
            CREATE TABLE scheduled_tasks (task_id TEXT PRIMARY KEY, enabled INTEGER NOT NULL, thread_id TEXT);
            CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, title TEXT NOT NULL, default_provider TEXT NOT NULL, provider_instance_id TEXT, active_provider_thread_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, ordinal INTEGER NOT NULL, status TEXT NOT NULL, requested_at TEXT NOT NULL, completed_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_subagents (subagent_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, origin TEXT NOT NULL, provider TEXT NOT NULL, provider_instance_id TEXT, child_thread_id TEXT, status TEXT NOT NULL, completion_delivery_state TEXT, started_at TEXT, completed_at TEXT, updated_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_runtime_requests (runtime_request_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_turn_items (turn_item_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, run_id TEXT, ordinal INTEGER DEFAULT 0, type TEXT NOT NULL, status TEXT NOT NULL, updated_at TEXT, payload_json TEXT NOT NULL);
            CREATE TABLE orchestration_v2_projection_messages (message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, role TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
        """;
        cmd.ExecuteNonQuery();

        var t30 = baseNow.AddMinutes(-30).ToString("O");
        var t15 = baseNow.AddMinutes(-15).ToString("O");
        var t10 = baseNow.AddMinutes(-10).ToString("O");
        var t5 = baseNow.AddMinutes(-5).ToString("O");
        var t2 = baseNow.AddMinutes(-2).ToString("O");
        var t1 = baseNow.AddMinutes(-1).ToString("O");
        var t30s = baseNow.AddSeconds(-30).ToString("O");
        var t15s = baseNow.AddSeconds(-15).ToString("O");
        var tFuture = baseNow.AddHours(2).ToString("O");

        cmd.CommandText = """
            INSERT INTO projection_projects VALUES ('pAlpha', 'AlphaStandby', 'C:\a', NULL, NULL, '__T10__');
            INSERT INTO projection_projects VALUES ('pBeta', 'BetaDualTimer', 'C:\b', NULL, NULL, '__T1__');
            INSERT INTO projection_projects VALUES ('pGamma', 'GammaPrefixSafe', 'C:\c', NULL, NULL, '__T5__');
            INSERT INTO projection_projects VALUES ('pUnread', 'UnreadNewest', 'C:\u', NULL, NULL, '__T30S__');
            INSERT INTO projection_projects VALUES ('pOnlyR', 'OnlyIdleR', 'C:\r', NULL, NULL, '__T10__');
            INSERT INTO projection_projects VALUES ('pOrphanR', 'CompletedROrphanChild', 'C:\or', NULL, NULL, '__T2__');
            INSERT INTO projection_projects VALUES ('pNullPtR', 'NullActivePtR', 'C:\np', NULL, NULL, '__T5__');
            INSERT INTO projection_projects VALUES ('pRunFail', 'RunPlusChildFail', 'C:\f', NULL, NULL, '__T2__');
            INSERT INTO projection_projects VALUES ('pGrandSnooze', 'GrandchildSnooze3Lvl', 'C:\g', NULL, NULL, '__T2__');
            INSERT INTO projection_projects VALUES ('pErrors', 'TurnItemErrors', 'C:\e', NULL, NULL, '__T5__');
            INSERT INTO projection_projects VALUES ('pStatusWl', 'StatusWhitelistAndWake', 'C:\sw', NULL, NULL, '__T15S__');

            -- Settled thread (excluded)
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_settled', 'pAlpha', 'Alpha Settled', 'codex', 'codex', 'pt_s', '__T30__', '__T10__', NULL, NULL, '{"settledAt":"__T10__","settledOverride":"settled","modelSelection":{"model":"gpt-6.3-astra"}}');

            -- Alpha: stale todo_list + finished Agy idle subagent + historical non-active provider_thread bg task
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_alpha', 'pAlpha', 'Alpha O 1226', 'antigravity', 'antigravity', 'pt_alpha_active', '__T30__', '__T10__', NULL, NULL, '{"lastVisitedAt":"__T5__","modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_alpha', 't_alpha', 1, 'completed', '__T30__', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_todo', 't_alpha', 'r_alpha', 1, 'todo_list', 'running', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_subagents VALUES ('sub_agy_done', 't_alpha', 'provider_native', 'antigravity', 'antigravity', 'thread:subagent:done', 'idle', NULL, '__T30__', '__T10__', '__T10__', '{"title":"Finished Agy Sub"}');
            INSERT INTO orchestration_v2_projection_provider_threads VALUES ('pt_alpha_old', 't_alpha', '{"pendingBackgroundTasks":[{"kind":"command","description":"stale-bg-task"}]}');
            INSERT INTO orchestration_v2_projection_provider_threads VALUES ('pt_alpha_active', 't_alpha', '{"pendingBackgroundTasks":[]}');
            INSERT INTO orchestration_v2_projection_messages VALUES ('m_alpha_1', 't_alpha', 'assistant', '__T10__', '{"text":"__LONG_EXPLAIN__\n请批准继续。"}');

            -- Beta: O running since T-30m + Child D1 (workStartedAt=T-5m) + Child D2 (missing subagents row, UserInput at T-1m)
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_beta_o', 'pBeta', 'Beta O 1226', 'codex', 'codex', 'pt_bo', '__T30__', '__T1__', NULL, NULL, '{"lastVisitedAt":"__T2__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_beta_o', 't_beta_o', 1, 'running', '__T30__', NULL, '{"workStartedAt":"__T30__","startedAt":"__T15__"}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_beta_d1', 'pBeta', 'Beta D1', 'antigravity', 'antigravity', 'pt_bd1', '__T15__', '__T5__', NULL, NULL, '{"lineage":{"parentThreadId":"t_beta_o","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_beta_d1', 't_beta_d1', 2, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__","startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_subagents VALUES ('sub_bd1', 't_beta_o', 'app_owned', 'antigravity', 'antigravity', 't_beta_d1', 'running', NULL, '__T15__', NULL, '__T5__', '{"title":"Beta D1","modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_bd1', 't_beta_d1', 'command', 'pending', '__T15__', '{}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_beta_d2', 'pBeta', 'Beta D2 MissingSubRow', 'antigravity', 'antigravity', 'pt_bd2', '__T10__', '__T1__', NULL, NULL, '{"lineage":{"parentThreadId":"t_beta_o","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_beta_d2', 't_beta_d2', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_bd2', 't_beta_d2', 'user_input', 'pending', '__T1__', '{}');

            -- EG-01 E2E: Gamma has running O + negative-title threads with pending approvals -> MUST stay Normal & VISIBLE (never swallowed!)
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_gamma_o', 'pGamma', 'Gamma O 1226', 'codex', 'codex', 'pt_go', '__T30__', '__T5__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_gamma_o', 't_gamma_o', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_gamma_prefix_r', 'pGamma', '[R] 数据分析', 'codex', 'codex', 'pt_gpr', '__T30__', '__T5__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_gamma_pr', 't_gamma_prefix_r', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_gamma_pr', 't_gamma_prefix_r', 'command', 'pending', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_gamma_fupan_r', 'pGamma', '项目 R 复盘 1226', 'codex', 'codex', 'pt_gfr', '__T30__', '__T5__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_gamma_fr', 't_gamma_fupan_r', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_gamma_fr', 't_gamma_fupan_r', 'command', 'pending', '__T5__', '{}');

            -- UnreadNewest: completed at T-30s, visited at T-10m
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_unread', 'pUnread', 'Unread A 1226', 'codex', 'codex', 'pt_u', '__T30__', '__T30S__', NULL, NULL, '{"lastVisitedAt":"__T10__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_unread', 't_unread', 1, 'completed', '__T5__', '__T30S__', '{}');
            INSERT INTO orchestration_v2_projection_messages VALUES ('m_unread_1', 't_unread', 'assistant', '__T30S__', '{"text":"架构方案已就绪，请确认是否采用。\n[待确认]"}');

            -- OnlyIdleR: structured 'OnlyIdle R 1226'
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_only_r', 'pOnlyR', 'OnlyIdle R 1226', 'codex', 'codex', 'pt_or', '__T30__', '__T10__', NULL, NULL, '{"lastVisitedAt":"__T5__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_only_r', 't_only_r', 1, 'completed', '__T30__', '__T10__', '{}');

            -- Completed R whose completed child has an ORPHANED pending approval -> R stays Stopped & HIDDEN
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_orph_o', 'pOrphanR', 'OrphanR O 1226', 'codex', 'codex', 'pt_oo', '__T30__', '__T10__', NULL, NULL, '{"lastVisitedAt":"__T5__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_orph_o', 't_orph_o', 1, 'completed', '__T30__', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_orph_r', 'pOrphanR', 'OrphanR R 1226', 'codex', 'codex', 'pt_or2', '__T30__', '__T5__', NULL, NULL, '{"lastVisitedAt":"__T2__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_orph_r', 't_orph_r', 1, 'completed', '__T30__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_orph_rc', 'pOrphanR', 'Completed Child OrphanReq', 'antigravity', 'antigravity', 'pt_orc', '__T15__', '__T5__', NULL, NULL, '{"lineage":{"parentThreadId":"t_orph_r","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_orph_rc', 't_orph_rc', 1, 'completed', '__T15__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_orph_rc', 't_orph_rc', 'command', 'pending', '__T5__', '{}');

            -- Completed R with active_provider_thread_id = NULL and stale historical provider_thread bg task -> stays Stopped & HIDDEN
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_np_o', 'pNullPtR', 'NullPt O 1226', 'codex', 'codex', 'pt_npo', '__T30__', '__T10__', NULL, NULL, '{"lastVisitedAt":"__T5__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_np_o', 't_np_o', 1, 'completed', '__T30__', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_np_r', 'pNullPtR', 'NullPt R 1226', 'codex', 'codex', NULL, '__T30__', '__T5__', NULL, NULL, '{"lastVisitedAt":"__T2__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_np_r', 't_np_r', 1, 'completed', '__T30__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_provider_threads VALUES ('pt_np_stale', 't_np_r', '{"pendingBackgroundTasks":[{"kind":"command","description":"stale-bg-when-null-active-pt"}]}');

            -- RunPlusChildFail
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_rf_o', 'pRunFail', 'RunFail O 1226', 'codex', 'codex', 'pt_rfo', '__T30__', '__T2__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_rf_o', 't_rf_o', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_rf_c', 'pRunFail', 'Failed Child D', 'antigravity', 'antigravity', 'pt_rfc', '__T5__', '__T2__', NULL, NULL, '{"lineage":{"parentThreadId":"t_rf_o","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_rf_c', 't_rf_c', 1, 'failed', '__T5__', '__T2__', '{}');
            INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_rfc_err', 't_rf_c', 'r_rf_c', 5, 'error', 'failed', '__T2__', '{"failure":{"class":"provider_error","message":"child upstream timeout"}}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_rf_r', 'pRunFail', 'RunFail R 1226', 'codex', 'codex', 'pt_rfr', '__T30__', '__T2__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_rf_r', 't_rf_r', 1, 'running', '__T5__', NULL, '{"startedAt":"__T5__"}');

            -- 3-level snoozed grandchild
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_3l_o', 'pGrandSnooze', 'ThreeLevel O 1226', 'codex', 'codex', 'pt_3o', '__T30__', '__T10__', NULL, NULL, '{"lastVisitedAt":"__T5__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_3l_o', 't_3l_o', 1, 'completed', '__T30__', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_3l_d', 'pGrandSnooze', 'Child D', 'antigravity', 'antigravity', 'pt_3d', '__T15__', '__T10__', NULL, NULL, '{"lineage":{"parentThreadId":"t_3l_o","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_3l_d', 't_3l_d', 1, 'completed', '__T15__', '__T10__', '{}');
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_3l_g', 'pGrandSnooze', 'Snoozed Grandchild G', 'antigravity', 'antigravity', 'pt_3g', '__T10__', '__T2__', NULL, NULL, '{"snoozedUntil":"__TFUTURE__","lineage":{"parentThreadId":"t_3l_d","relationshipToParent":"subagent"},"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_3l_g', 't_3l_g', 1, 'running', '__T10__', NULL, '{"startedAt":"__T10__"}');
            INSERT INTO orchestration_v2_projection_subagents VALUES ('sub_3l_g', 't_3l_d', 'app_owned', 'antigravity', 'antigravity', 't_3l_g', 'running', NULL, '__T10__', NULL, '__T2__', '{"title":"Snoozed Grandchild G","modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req_3l_g', 't_3l_g', 'command', 'pending', '__T2__', '{}');

            -- Real turn_items error & usage_limit
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_err_fail', 'pErrors', 'Provider Fail', 'codex', 'codex', 'pt_ef', '__T30__', '__T5__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_err_fail', 't_err_fail', 1, 'failed', '__T10__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_ef', 't_err_fail', 'r_err_fail', 3, 'error', 'failed', '__T5__', '{"failure":{"class":"provider_error","message":"upstream 502 bad gateway"}}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_err_lim', 'pErrors', 'Quota Limit', 'antigravity', 'antigravity', 'pt_el', '__T30__', '__T5__', NULL, NULL, '{"modelSelection":{"model":"gemini-4-neon"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_err_lim', 't_err_lim', 1, 'failed', '__T10__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_el', 't_err_lim', 'r_err_lim', 3, 'error', 'failed', '__T5__', '{"failure":{"class":"usage_limit","message":"quota exhausted for pool"}}');

            -- EG-04 / EG-06: rolled_back & cancelled do NOT trigger UnreadDone; IgnoredByMessageId does NOT swallow Woke
            INSERT INTO orchestration_v2_projection_threads VALUES ('t_rb', 'pStatusWl', 'Status RolledBack', 'codex', 'codex', 'pt_rb', '__T30__', '__T5__', NULL, NULL, '{"lastVisitedAt":"__T10__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_rb', 't_rb', 1, 'rolled_back', '__T10__', '__T5__', '{}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_can', 'pStatusWl', 'Status Cancelled', 'codex', 'codex', 'pt_can', '__T30__', '__T5__', NULL, NULL, '{"lastVisitedAt":"__T10__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_can', 't_can', 1, 'cancelled', '__T10__', '__T5__', '{}');

            INSERT INTO orchestration_v2_projection_threads VALUES ('t_woke', 'pStatusWl', 'Woke D 1226', 'codex', 'codex', 'pt_wk', '__T30__', '__T15S__', NULL, NULL, '{"lastVisitedAt":"__T10__","lastSnoozeWakeAt":"__T15S__","modelSelection":{"model":"gpt-6.3-astra"}}');
            INSERT INTO orchestration_v2_projection_runs VALUES ('r_woke', 't_woke', 1, 'completed', '__T10__', '__T5__', '{}');
            INSERT INTO orchestration_v2_projection_messages VALUES ('m_woke_old', 't_woke', 'assistant', '__T5__', '{"text":"请确认是否继续。\n[待确认]"}');
        """
        .Replace("__T30__", t30)
        .Replace("__T15__", t15)
        .Replace("__T10__", t10)
        .Replace("__T5__", t5)
        .Replace("__T2__", t2)
        .Replace("__T1__", t1)
        .Replace("__T30S__", t30s)
        .Replace("__T15S__", t15s)
        .Replace("__TFUTURE__", tFuture)
        .Replace("__LONG_EXPLAIN__", longExplain160);
        cmd.ExecuteNonQuery();

        var synReader = new T3StateReader(tmpDir);
        var snapDefault = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });

        Assert(string.IsNullOrEmpty(snapDefault.ReadError), "Synthetic WAL DB read succeeded", snapDefault.ReadError ?? "");
        Assert(snapDefault.Projects.All(p => p.ProjectId != "pOnlyR"), "Only-idle-confirmed-R project excluded from visible list");
        Assert(snapDefault.AllActiveTopLevelThreads.Any(t => t.ThreadId == "t_only_r" && t.IsHiddenByReviewerRule),
            "Hidden confirmed R remains accessible in AllActiveTopLevelThreads with IsHiddenByReviewerRule=true");
        Assert(snapDefault.Projects.SelectMany(p => p.VisibleThreads).All(t => t.ThreadId != "t_settled"),
            "Settled thread excluded");

        // EG-01 E2E: Unmapped '[R] 数据分析' AND '项目 R 复盘 1226' stay Normal, VISIBLE, and counted in BlockedCount!
        var gammaProj = snapDefault.Projects.First(p => p.ProjectId == "pGamma");
        var prefixR = gammaProj.VisibleThreads.FirstOrDefault(t => t.ThreadId == "t_gamma_prefix_r");
        var fupanR = gammaProj.VisibleThreads.FirstOrDefault(t => t.ThreadId == "t_gamma_fupan_r");
        Assert(prefixR is not null && prefixR.Role == ThreadRole.Normal && !prefixR.IsRoleConfirmed && prefixR.PrimaryAttention?.Kind == AttentionKind.Approval
               && fupanR is not null && fupanR.Role == ThreadRole.Normal && !fupanR.IsRoleConfirmed && fupanR.PrimaryAttention?.Kind == AttentionKind.Approval,
            "EG-01 E2E: Negative titles '[R] 数据分析' & '项目 R 复盘 1226' stay Normal, VISIBLE, and surface pending Approvals");
        // BlockedCount: Beta O + Gamma [R] + Gamma 复盘 + RunFail O + Errors Fail + Errors Lim = 6
        Assert(snapDefault.Summary.BlockedCount == 6,
            "EG-01 E2E: Global BlockedCount includes both negative-title approvals (count=6)",
            $"actual={snapDefault.Summary.BlockedCount}");

        // EG-01 E2E full sweep: all 32 negativeNormalTitles + 10-digit overflow MUST stay Normal/visible with BlockedCount=6;
        // 9-digit max valid R-999999999 positive control MUST be hidden as confirmed Reviewer with BlockedCount=5.
        using (var updTitleCmd = con.CreateCommand())
        {
            updTitleCmd.CommandText = "UPDATE orchestration_v2_projection_threads SET title = $title WHERE thread_id = 't_gamma_prefix_r'";
            var pTitle = updTitleCmd.Parameters.Add("$title", SqliteType.Text);
            try
            {
                foreach (var negTitle in negativeNormalTitles.Append("项目 R-1000000000 1226"))
                {
                    pTitle.Value = negTitle;
                    updTitleCmd.ExecuteNonQuery();

                    var snapCase = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
                    var gProjCase = snapCase.Projects.First(p => p.ProjectId == "pGamma");
                    var tCase = gProjCase.VisibleThreads.FirstOrDefault(t => t.ThreadId == "t_gamma_prefix_r");
                    Assert(string.IsNullOrEmpty(snapCase.ReadError)
                           && tCase is not null
                           && tCase.Role == ThreadRole.Normal
                           && !tCase.IsRoleConfirmed
                           && tCase.PrimaryAttention?.Kind == AttentionKind.Approval
                           && snapCase.Summary.BlockedCount == 6,
                        $"EG-01 E2E negative '{negTitle}' stays Normal, visible & surfaces Approval (BlockedCount=6)",
                        $"err={snapCase.ReadError}, visible={tCase is not null}, role={tCase?.Role}, conf={tCase?.IsRoleConfirmed}, att={tCase?.PrimaryAttention?.Kind}, blocked={snapCase.Summary.BlockedCount}");
                }

                pTitle.Value = "项目 R-999999999 1226";
                updTitleCmd.ExecuteNonQuery();
                var snapPos9 = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
                var gProjPos9 = snapPos9.Projects.First(p => p.ProjectId == "pGamma");
                var hiddenPos9 = gProjPos9.HiddenReviewerThreads.FirstOrDefault(t => t.ThreadId == "t_gamma_prefix_r");
                Assert(string.IsNullOrEmpty(snapPos9.ReadError)
                       && gProjPos9.VisibleThreads.All(t => t.ThreadId != "t_gamma_prefix_r")
                       && hiddenPos9 is not null
                       && hiddenPos9.Role == ThreadRole.Reviewer
                       && hiddenPos9.IsRoleConfirmed
                       && snapPos9.Summary.BlockedCount == 5,
                    "EG-01 E2E positive '项目 R-999999999 1226' hidden as confirmed Reviewer while O runs (BlockedCount=5)",
                    $"err={snapPos9.ReadError}, hidden={hiddenPos9 is not null}, role={hiddenPos9?.Role}, conf={hiddenPos9?.IsRoleConfirmed}, blocked={snapPos9.Summary.BlockedCount}");
            }
            finally
            {
                pTitle.Value = "[R] 数据分析";
                updTitleCmd.ExecuteNonQuery();
            }
        }

        // EG-04 / EG-06: rolled_back & cancelled do NOT trigger UnreadDone; Woke ignores old IgnoredByMessageId
        var swProj = snapDefault.Projects.First(p => p.ProjectId == "pStatusWl");
        var rbThread = swProj.VisibleThreads.First(t => t.ThreadId == "t_rb");
        var canThread = swProj.VisibleThreads.First(t => t.ThreadId == "t_can");
        Assert(!rbThread.HasAttention && rbThread.Bucket == ProjectBucket.Standby
               && !canThread.HasAttention && canThread.Bucket == ProjectBucket.Standby,
            "EG-04/EG-06: rolled_back and cancelled runs NEVER produce UnreadDone");

        var wokeIgnSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" };
        wokeIgnSettings.IgnoredByMessageId["t_woke"] = "m_woke_old";
        var wokeSnap = synReader.ReadSnapshot(wokeIgnSettings);
        var wokeThread = wokeSnap.Projects.First(p => p.ProjectId == "pStatusWl").VisibleThreads.First(t => t.ThreadId == "t_woke");
        Assert(wokeThread.Role == ThreadRole.Direct && wokeThread.IsRoleConfirmed
               && wokeThread.IsSuppressedByUser
               && wokeThread.AttentionItems.Any(a => a.Kind == AttentionKind.Woke)
               && wokeThread.AttentionItems.Count == 1,
            "EG-04/EG-06: IgnoredByMessageId suppresses PendingConfirm on old message but NEVER swallows newer LastSnoozeWakeAt Woke",
            $"items={string.Join(",", wokeThread.AttentionItems.Select(a => a.Kind))}");

        // Standby Alpha O preserves trailing '请批准继续。' in Excerpt & longer TailTooltip
        var alphaO = snapDefault.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
        Assert(alphaO.ExecutionState == ExecutionState.Stopped && alphaO.ActiveSubagents.Count == 0 && alphaO.PendingBackgroundTasks.Count == 0,
            "Stale todo_list, finished Agy idle subagent, and non-active provider_thread bg task do NOT falsely mark Working/Waiting");
        Assert((alphaO.LastMessageExcerpt ?? "").Contains("请批准继续。")
               && (alphaO.LastMessageTailTooltip ?? "").Contains("请批准继续。")
               && (alphaO.LastMessageTailTooltip ?? "").Length > (alphaO.LastMessageExcerpt ?? "").Length,
            "EG-01 E2E: Standby Alpha O preserves trailing '请批准继续。' in Excerpt & longer TailTooltip",
            $"excerpt={alphaO.LastMessageExcerpt}, tipLen={alphaO.LastMessageTailTooltip?.Length}");

        // Completed R with active_provider_thread_id=NULL ignores stale bg tasks & stays HIDDEN
        var npProj = snapDefault.Projects.First(p => p.ProjectId == "pNullPtR");
        Assert(npProj.VisibleThreads.All(t => t.ThreadId != "t_np_r") && npProj.HiddenReviewerThreads.Any(t => t.ThreadId == "t_np_r"),
            "EG-03 E2E: Completed R with NULL active_provider_thread_id ignores stale bg tasks and stays HIDDEN");

        using (var up = con.CreateCommand())
        {
            up.CommandText = "UPDATE orchestration_v2_projection_threads SET active_provider_thread_id = 'pt_np_stale' WHERE thread_id = 't_np_r'";
            up.ExecuteNonQuery();
        }
        var npProjMatched = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" }).Projects.First(p => p.ProjectId == "pNullPtR");
        Assert(npProjMatched.VisibleThreads.Any(t => t.ThreadId == "t_np_r" && t.ExecutionState == ExecutionState.Waiting)
               && npProjMatched.IsReviewOnlyProgress,
            "EG-03 positive control: R with matching active_provider_thread_id bg task becomes Waiting & VISIBLE");
        using (var rev = con.CreateCommand())
        {
            rev.CommandText = "UPDATE orchestration_v2_projection_threads SET active_provider_thread_id = NULL WHERE thread_id = 't_np_r'";
            rev.ExecuteNonQuery();
        }

        // Dual orthogonal timers + mounted subagent active run workStartedAt clock
        var betaO = snapDefault.Projects.First(p => p.ProjectId == "pBeta").VisibleThreads.First(t => t.ThreadId == "t_beta_o");
        Assert(betaO.ExecutionState == ExecutionState.Working
               && betaO.ExecutionStartedAt is not null
               && Math.Abs((betaO.ExecutionStartedAt.Value - baseNow.AddMinutes(-30)).TotalSeconds) < 2,
            "Beta O preserves ExecutionStartedAt (-30m) despite -1m UserInput & -15m Approval");
        Assert(betaO.PrimaryAttention?.Kind == AttentionKind.UserInput
               && Math.Abs((betaO.PrimaryAttention.OccurredAt - baseNow.AddMinutes(-1)).TotalSeconds) < 2,
            "Beta O PrimaryAttention is newest -1m UserInput with independent OccurredAt");
        var betaD1Sub = betaO.ActiveSubagents.First(s => s.ChildThreadId == "t_beta_d1");
        Assert(betaD1Sub.StartedAt is not null && Math.Abs((betaD1Sub.StartedAt.Value - baseNow.AddMinutes(-5)).TotalSeconds) < 2,
            "EG-03: Mounted subagent D1 prefers active child run workStartedAt (-5m) over stale subagents.started_at (-15m)",
            $"startedAt={betaD1Sub.StartedAt}");
        Assert(betaO.ActiveSubagents.Count == 2, "Both D1 (table) and D2 (synthesized) mounted under Beta O");

        // Sorting checks (-15s Woke #1, -30s UnreadNewest #2, -1m Beta #3 under default newest-first)
        Assert(snapDefault.Projects[0].ProjectId == "pStatusWl"
               && snapDefault.Projects[1].ProjectId == "pUnread"
               && snapDefault.Projects[2].ProjectId == "pBeta",
            "Default sort: -15s Woke #1, -30s UnreadNewest #2, -1m Beta #3");
        var blockedTopList = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", BlockedAlwaysAboveNeedsAction = true }).Projects.ToList();
        Assert(blockedTopList[0].ProjectId == "pBeta"
               && blockedTopList.FindIndex(p => p.ProjectId == "pUnread") > blockedTopList.FindIndex(p => p.ProjectId == "pGamma"),
            "BlockedAlwaysAboveNeedsAction=true: red Blocked projects rank above newer yellow items");

        // Orphan R, RunPlusChildFail, 3-level snoozed grandchild, turn_items errors, Ignore & ManualActionPins
        var orphanProj = snapDefault.Projects.First(p => p.ProjectId == "pOrphanR");
        Assert(orphanProj.VisibleThreads.All(t => t.ThreadId != "t_orph_r") && orphanProj.HiddenReviewerThreads.Any(t => t.ThreadId == "t_orph_r"),
            "Completed R with completed child's orphaned pending approval stays Stopped & HIDDEN");

        var rfProj = snapDefault.Projects.First(p => p.ProjectId == "pRunFail");
        var rfO = rfProj.VisibleThreads.First(t => t.ThreadId == "t_rf_o");
        Assert(rfProj.VisibleThreads.All(t => t.ThreadId != "t_rf_r") && rfProj.HiddenReviewerThreads.Count == 1
               && rfO.IsActivelyExecuting && rfO.PrimaryAttention?.Kind == AttentionKind.ChildFailed
               && (rfO.PrimaryAttention.Detail ?? "").Contains("child upstream timeout"),
            "RunPlusChildFail: O keeps Working + surfaces real turn_items child error; running R stays hidden");

        var gsDefault = snapDefault.Projects.First(p => p.ProjectId == "pGrandSnooze").VisibleThreads.First(t => t.ThreadId == "t_3l_o");
        Assert(gsDefault.ActiveSubagents.Count == 0 && !gsDefault.HasBlockedAttention,
            "3-level snoozed grandchild (ShowSnoozed=false): neither mounted nor propagates approval");
        var gsShow = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", ShowSnoozed = true })
            .Projects.First(p => p.ProjectId == "pGrandSnooze").VisibleThreads.First(t => t.ThreadId == "t_3l_o");
        Assert(gsShow.ActiveSubagents.Count == 1 && gsShow.PrimaryAttention?.Kind == AttentionKind.Approval,
            "3-level snoozed grandchild (ShowSnoozed=true): mounts and propagates approval");

        var errProj = snapDefault.Projects.First(p => p.ProjectId == "pErrors");
        Assert(errProj.VisibleThreads.First(t => t.ThreadId == "t_err_fail").PrimaryAttention?.Detail?.Contains("upstream 502") == true,
            "Real turn_items failure message extracted");
        Assert(errProj.VisibleThreads.First(t => t.ThreadId == "t_err_lim").PrimaryAttention?.Kind == AttentionKind.Limited,
            "Real turn_items usage_limit classified as Limited");

        var ignSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" };
        ignSettings.IgnoredByMessageId["t_unread"] = "m_unread_1";
        Assert(synReader.ReadSnapshot(ignSettings).Projects.First(p => p.ProjectId == "pUnread").VisibleThreads[0].IsSuppressedByUser,
            "IgnoredByMessageId suppresses m_unread_1");
        ignSettings.IgnoredByMessageId["t_unread"] = "m_older";
        Assert(!synReader.ReadSnapshot(ignSettings).Projects.First(p => p.ProjectId == "pUnread").VisibleThreads[0].IsSuppressedByUser,
            "Newer message m_unread_1 supersedes stale ignore m_older");

        var pinSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" };
        var pinnedAt = baseNow.AddSeconds(-5);
        pinSettings.ManualActionPins["t_alpha"] = new ManualPinEntry { MessageId = "m_alpha_1", PinnedAt = pinnedAt };
        var alphaPinned = synReader.ReadSnapshot(pinSettings).Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
        Assert(alphaPinned.IsManualActionPinned && alphaPinned.PrimaryAttention?.Kind == AttentionKind.ManualPinned && alphaPinned.PrimaryAttention.OccurredAt == pinnedAt,
            "ManualActionPins activates on matching MessageId with exact PinnedAt");
        pinSettings.ManualActionPins["t_alpha"] = new ManualPinEntry { MessageId = "m_alpha_old", PinnedAt = pinnedAt };
        Assert(!synReader.ReadSnapshot(pinSettings).Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha").IsManualActionPinned,
            "ManualActionPins auto-expires when newer message arrives");

        // =========================================================================
        // EG-07: Deterministic Barrier-Controlled WAL Overlap, Concurrent Commit Loop & Checkpoints
        // =========================================================================
        // (A) Forced mid-transaction read overlap with all Wait(...) asserted true
        using var writerInTxGate = new ManualResetEventSlim(false);
        using var readerDoneInTxGate = new ManualResetEventSlim(false);
        bool writerObservedReaderDone = false;
        string? writerTxErr = null;

        var barrierWriter = Task.Run(() =>
        {
            try
            {
                using var wcon = new SqliteConnection($"Data Source={tmpDb};Pooling=false");
                wcon.Open();
                using (var p = wcon.CreateCommand()) { p.CommandText = "PRAGMA busy_timeout = 3000;"; p.ExecuteNonQuery(); }
                using var tx = wcon.BeginTransaction();
                using (var u1 = wcon.CreateCommand())
                {
                    u1.Transaction = tx;
                    u1.CommandText = "UPDATE orchestration_v2_projection_threads SET title = 'Alpha O 1226 VER-1' WHERE thread_id = 't_alpha'";
                    u1.ExecuteNonQuery();
                }
                writerInTxGate.Set();
                writerObservedReaderDone = readerDoneInTxGate.Wait(TimeSpan.FromSeconds(5));
                using (var u2 = wcon.CreateCommand())
                {
                    u2.Transaction = tx;
                    u2.CommandText = "UPDATE orchestration_v2_projection_messages SET payload_json = '{\"text\":\"MSG-1\"}' WHERE message_id = 'm_alpha_1'";
                    u2.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (Exception ex) { writerTxErr = ex.Message; writerInTxGate.Set(); }
        });

        Assert(writerInTxGate.Wait(TimeSpan.FromSeconds(5)), "EG-07(A): Writer entered open multi-table transaction");
        var midTxSnap = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
        readerDoneInTxGate.Set();
        Assert(barrierWriter.Wait(TimeSpan.FromSeconds(10)) && writerObservedReaderDone,
            "EG-07(A): Barrier writer completed cleanly after observing reader completion");

        var midAlpha = midTxSnap.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
        Assert(writerTxErr is null && string.IsNullOrEmpty(midTxSnap.ReadError)
               && midAlpha.Title == "Alpha O 1226" && (midAlpha.LastMessageExcerpt ?? "").Contains("请批准继续。"),
            "EG-07(A): Forced mid-tx ReadSnapshot succeeded with consistent pre-commit snapshot (zero torn state)",
            $"err={midTxSnap.ReadError}, title={midAlpha.Title}");

        var postTxSnap = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
        var postAlpha = postTxSnap.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
        Assert(postAlpha.Title == "Alpha O 1226 VER-1" && postAlpha.LastMessageExcerpt == "MSG-1",
            "EG-07(A): Post-commit ReadSnapshot sees both updated title VER-1 and message MSG-1 atomically");

        // (B) Held snapshot PASSIVE checkpoint (busy==0) + isolation check
        var roCsb = new SqliteConnectionStringBuilder { DataSource = tmpDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using (var heldReadCon = new SqliteConnection(roCsb.ToString()))
        {
            heldReadCon.Open();
            using (var p = heldReadCon.CreateCommand()) { p.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 2000;"; p.ExecuteNonQuery(); }
            using var heldTx = heldReadCon.BeginTransaction(deferred: true);
            using (var q1 = heldReadCon.CreateCommand())
            {
                q1.Transaction = heldTx;
                q1.CommandText = "SELECT title FROM orchestration_v2_projection_threads WHERE thread_id = 't_alpha'";
                var tBefore = (string?)q1.ExecuteScalar();
                Assert(tBefore == "Alpha O 1226 VER-1", "EG-07(B): Held read-only snapshot pins VER-1");
            }

            using (var w2 = new SqliteConnection($"Data Source={tmpDb};Pooling=false"))
            {
                w2.Open();
                using var wtx = w2.BeginTransaction();
                using (var u1 = w2.CreateCommand()) { u1.Transaction = wtx; u1.CommandText = "UPDATE orchestration_v2_projection_threads SET title = 'Alpha O 1226 VER-2' WHERE thread_id = 't_alpha'"; u1.ExecuteNonQuery(); }
                using (var u2 = w2.CreateCommand()) { u2.Transaction = wtx; u2.CommandText = "UPDATE orchestration_v2_projection_messages SET payload_json = '{\"text\":\"MSG-2\"}' WHERE message_id = 'm_alpha_1'"; u2.ExecuteNonQuery(); }
                wtx.Commit();

                using var cpPassive = w2.CreateCommand();
                cpPassive.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                using var rPass = cpPassive.ExecuteReader();
                Assert(rPass.Read() && rPass.GetInt32(0) == 0,
                    "EG-07(B): PRAGMA wal_checkpoint(PASSIVE) during active held read snapshot reports busy=0",
                    rPass.HasRows ? $"busy={rPass.GetInt32(0)}, log={rPass.GetInt32(1)}, cp={rPass.GetInt32(2)}" : "no rows");
            }

            using (var q2 = heldReadCon.CreateCommand())
            {
                q2.Transaction = heldTx;
                q2.CommandText = "SELECT json_extract(payload_json, '$.text') FROM orchestration_v2_projection_messages WHERE message_id = 'm_alpha_1'";
                var mDuring = (string?)q2.ExecuteScalar();
                Assert(mDuring == "MSG-1", "EG-07(B): Held read-only snapshot stays isolated at MSG-1 after concurrent commit & PASSIVE checkpoint", mDuring ?? "");
            }
            heldTx.Commit();
        }

        // Restored R5 protected assertion: fresh ReadSnapshot immediately sees VER-2 & MSG-2 atomically after releasing held snapshot
        var afterReleaseSnap = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
        var afterReleaseAlpha = afterReleaseSnap.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
        Assert(string.IsNullOrEmpty(afterReleaseSnap.ReadError)
               && afterReleaseAlpha.Title == "Alpha O 1226 VER-2"
               && afterReleaseAlpha.LastMessageExcerpt == "MSG-2",
            "EG-07(B): Fresh T3StateReader.ReadSnapshot immediately sees VER-2 and MSG-2 atomically after releasing held snapshot",
            $"err={afterReleaseSnap.ReadError}, title={afterReleaseAlpha.Title}, excerpt={afterReleaseAlpha.LastMessageExcerpt}");

        // (C) Production ReadSnapshot under concurrent multi-table transaction commit loop (VER-k <-> MSG-k, 0 tears, 0 errors)
        const int totalConcurrentCommits = 60;
        using var loopStartGate = new ManualResetEventSlim(false);
        var writerFinished = false;
        string? loopWriterErr = null;

        var loopWriter = Task.Run(() =>
        {
            try
            {
                using var wcon = new SqliteConnection($"Data Source={tmpDb};Pooling=false");
                wcon.Open();
                using (var p = wcon.CreateCommand()) { p.CommandText = "PRAGMA busy_timeout = 3000;"; p.ExecuteNonQuery(); }
                loopStartGate.Set();
                for (int k = 3; k <= totalConcurrentCommits + 2; k++)
                {
                    using var tx = wcon.BeginTransaction();
                    using (var u1 = wcon.CreateCommand())
                    {
                        u1.Transaction = tx;
                        u1.CommandText = $"UPDATE orchestration_v2_projection_threads SET title = 'Alpha O 1226 VER-{k}' WHERE thread_id = 't_alpha'";
                        u1.ExecuteNonQuery();
                    }
                    // Tiny yield between table writes to maximize cross-table tear exposure if reader wasn't transactional
                    Thread.SpinWait(200);
                    using (var u2 = wcon.CreateCommand())
                    {
                        u2.Transaction = tx;
                        u2.CommandText = $"UPDATE orchestration_v2_projection_messages SET payload_json = '{{\"text\":\"MSG-{k}\"}}' WHERE message_id = 'm_alpha_1'";
                        u2.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
            catch (Exception ex) { loopWriterErr = ex.Message; }
            finally { Volatile.Write(ref writerFinished, true); loopStartGate.Set(); }
        });

        Assert(loopStartGate.Wait(TimeSpan.FromSeconds(5)), "EG-07(C): Concurrent commit loop writer started");
        int loopReads = 0;
        int loopTears = 0;
        int loopErrors = 0;
        int lastVerSeen = 2;
        string loopDiag = "";
        var verRegex = new Regex(@"VER-(\d+)$");
        var msgRegex = new Regex(@"MSG-(\d+)$");

        while (!Volatile.Read(ref writerFinished) || loopReads < 20)
        {
            var sLoop = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
            loopReads++;
            if (!string.IsNullOrEmpty(sLoop.ReadError))
            {
                loopErrors++;
                loopDiag = sLoop.ReadError;
                break;
            }
            var aLoop = sLoop.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
            var vm = verRegex.Match(aLoop.Title);
            var mm = msgRegex.Match(aLoop.LastMessageExcerpt ?? "");
            if (!vm.Success || !mm.Success || vm.Groups[1].Value != mm.Groups[1].Value)
            {
                loopTears++;
                loopDiag = $"title='{aLoop.Title}' vs excerpt='{aLoop.LastMessageExcerpt}'";
                break;
            }
            var verNum = int.Parse(vm.Groups[1].Value);
            if (verNum < lastVerSeen)
            {
                loopTears++;
                loopDiag = $"non-monotonic ver {verNum} < {lastVerSeen}";
                break;
            }
            lastVerSeen = verNum;
            if (Volatile.Read(ref writerFinished) && verNum == totalConcurrentCommits + 2)
                break;
        }

        Assert(loopWriter.Wait(TimeSpan.FromSeconds(15)) && loopWriterErr is null,
            "EG-07(C): Concurrent multi-table commit loop finished without writer errors", loopWriterErr ?? "");

        // Final post-loop read confirms writer's last committed version atomically
        if (loopTears == 0 && loopErrors == 0)
        {
            var sFinal = synReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
            loopReads++;
            if (!string.IsNullOrEmpty(sFinal.ReadError))
            {
                loopErrors++;
                loopDiag = sFinal.ReadError;
            }
            else
            {
                var aFinal = sFinal.Projects.First(p => p.ProjectId == "pAlpha").VisibleThreads.First(t => t.ThreadId == "t_alpha");
                var vm = verRegex.Match(aFinal.Title);
                var mm = msgRegex.Match(aFinal.LastMessageExcerpt ?? "");
                if (!vm.Success || !mm.Success || vm.Groups[1].Value != mm.Groups[1].Value)
                {
                    loopTears++;
                    loopDiag = $"final title='{aFinal.Title}' vs excerpt='{aFinal.LastMessageExcerpt}'";
                }
                else
                {
                    lastVerSeen = int.Parse(vm.Groups[1].Value);
                }
            }
        }

        Assert(loopReads >= 5 && loopTears == 0 && loopErrors == 0 && lastVerSeen == totalConcurrentCommits + 2,
            $"EG-07(C): Production ReadSnapshot concurrent consistency ({loopReads} reads, 0 tears, 0 errors, final VER-{lastVerSeen})",
            loopDiag);

        // Final TRUNCATE checkpoint asserts busy==0 AND log==checkpointed (0 lingering frames / locks)
        using var cpTrunc = con.CreateCommand();
        cpTrunc.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var rTrunc = cpTrunc.ExecuteReader();
        Assert(rTrunc.Read() && rTrunc.GetInt32(0) == 0 && rTrunc.GetInt32(1) == rTrunc.GetInt32(2),
            "EG-07: Post-read PRAGMA wal_checkpoint(TRUNCATE) succeeded with busy=0 and log==checkpointed (0 lingering frames)",
            rTrunc.HasRows ? $"busy={rTrunc.GetInt32(0)}, log={rTrunc.GetInt32(1)}, cp={rTrunc.GetInt32(2)}" : "no rows");
    }

Console.WriteLine("\n=== 6. Read-only SQLite smoke test ===");
var reader = new T3StateReader(liveDb ? null : tmpDir);
var sw1 = Stopwatch.StartNew();
var snap = reader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
sw1.Stop();
var sw2 = Stopwatch.StartNew();
var snap2 = reader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
sw2.Stop();

Console.WriteLine($"  Live={liveDb}, cold={sw1.ElapsedMilliseconds} ms, warm={sw2.ElapsedMilliseconds} ms");
Assert(string.IsNullOrEmpty(snap.ReadError), "SQLite cold read succeeded without error", "cold read failed");
Assert(string.IsNullOrEmpty(snap2.ReadError), "SQLite warm read succeeded without error", "warm read failed");
Assert(sw2.ElapsedMilliseconds < 250, $"Warm SQLite read fast (<250ms, actual={sw2.ElapsedMilliseconds}ms)");
Assert(snap.Projects.Count > 0 && snap.AllActiveTopLevelThreads.Count > 0, "SQLite snapshot contains active projects & top-level threads");

}
finally
{
    try { Directory.Delete(tmpDir, true); } catch { }
}

Console.WriteLine("\n=== 7. UX Round Tests: FontScale, v1->v2 Migration, Horizontal Columns, Order Stabilizer & 3-Tier HUD ===");

// 7.1 DisplayFormatter.ComputeCollapsedColumns (EG-08)
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, 1.0, 3) == 2, "EG-08: Top 900 DIP @ 1.0x with 3 projects => 2 cols");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, 1.0, 5) == 2, "EG-08: Top 900 DIP @ 1.0x with 5 projects => 2 cols");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 1200, 1.0, 5) == 3, "EG-08: Top 1200 DIP @ 1.0x with 5 projects => 3 cols");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, 1.4, 3) == 1, "EG-08: Top 900 DIP @ 1.4x with 3 projects => 1 cols (anti-squeeze)");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 540, 1.0, 3) == 1, "EG-08: Top 540 DIP (<560) => 1 col");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 340, 1.0, 3) == 1, "EG-08: Top 340 DIP => 1 col");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, 1.0, 1) == 1
       && DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, 1.0, 0) == 1,
    "EG-08: Top with 0 or 1 project => 1 col");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Left, 900, 1.0, 3) == 1
       && DisplayFormatter.ComputeCollapsedColumns(DockEdge.Right, 900, 1.0, 3) == 1,
    "EG-08: Left/Right side dock always forces 1 col");
Assert(DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, double.NaN, 1.0, 3) == 1
       && DisplayFormatter.ComputeCollapsedColumns(DockEdge.Top, 900, double.NaN, 3) == 2,
    "EG-08: ComputeCollapsedColumns sanitizes non-finite width/fontScale cleanly");

// 7.2 SettingsStore FontScale sanitization & v1->v2 migration (EG-02 / EG-05)
var tmpCfgV2 = Path.Combine(Path.GetTempPath(), $"t3mon_cfg_v2_{Guid.NewGuid():N}.json");
try
{
    var store2 = new SettingsStore(tmpCfgV2);

    // FontScale sanitization (NaN / Inf / <=0 -> 1.0, clamp [0.50, 1.80])
    var fsNan = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = double.NaN };
    SettingsStore.Normalize(fsNan);
    var fsInf = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = double.PositiveInfinity };
    SettingsStore.Normalize(fsInf);
    var fsNeg = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = -1.0 };
    SettingsStore.Normalize(fsNeg);
    var fsLow = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = 0.30 };
    SettingsStore.Normalize(fsLow);
    var fsHigh = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = 2.50 };
    SettingsStore.Normalize(fsHigh);
    Assert(fsNan.FontScale == 1.0 && fsInf.FontScale == 1.0 && fsNeg.FontScale == 1.0
           && fsLow.FontScale == 0.50 && fsHigh.FontScale == 1.80,
        "EG-02: FontScale normalizes NaN/Infinity/-1 to 1.0 and clamps to [0.50, 1.80]");
    foreach (var scale in new[] { 0.50, 0.51, 1.00, 1.79, 1.80 })
    {
        store2.Save(new MonitorSettings { FontScale = scale });
        Assert(store2.Load().FontScale == scale && DisplayFormatter.EffectiveScale(scale) == 1.40 * scale,
            $"EG-09 FontScale {scale} saved and rendered at the original 1.40 baseline");
    }
    Assert(DisplayFormatter.EffectiveScale(0.30) == 1.40 * 0.50 &&
           DisplayFormatter.EffectiveScale(2.50) == 1.40 * 1.80,
        "EG-09 FontScale direct rendering clamps at both endpoints");

    var roundTrip = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", FontScale = 1.15, CollapsedWidth = 1100, ExpandedWidth = 1040 };
    store2.Save(roundTrip);
    var loadedRt = store2.Load();
    Assert(loadedRt.ConfigVersion == 4 && loadedRt.FontScale == 1.15 && loadedRt.CollapsedWidth == 1100 && loadedRt.ExpandedWidth == 1040,
        "EG-02: FontScale & wider bounds round-trip cleanly");

    // Legacy v1 JSON with untouched defaults (540, 580) migrates once to (900, 900) and preserves all user mappings
    var v1DefaultJson = """
        {
          "ScreenIndex": 1,
          "DockEdge": "Top",
          "EdgeOffset": 240,
          "CollapsedWidth": 540,
          "ExpandedWidth": 580,
          "ThreadRoles": { "t_keep": "Reviewer" },
          "ProjectModes": { "p_keep": "Team+A" },
          "IgnoredByMessageId": { "t_ign": "m1" },
          "ManualActionPins": { "t_pin": { "MessageId": "m2", "PinnedAt": "2026-12-28T00:00:00Z" } }
        }
        """;
    File.WriteAllText(tmpCfgV2, v1DefaultJson);
    var migrated = store2.Load();
    Assert(migrated.ConfigVersion == 4
           && migrated.CollapsedWidth == 900 && migrated.ExpandedWidth == 900
           && migrated.FontScale == 1.0
           && migrated.ScreenIndex == 1 && migrated.EdgeOffset == 240
           && migrated.ThreadRoles.TryGetValue("t_keep", out var kr) && kr == ThreadRole.Reviewer
           && migrated.ProjectModes.TryGetValue("p_keep", out var km) && km == "Team+A"
           && migrated.IgnoredByMessageId.TryGetValue("t_ign", out var ki) && ki == "m1"
           && migrated.ManualActionPins.TryGetValue("t_pin", out var kp) && kp.MessageId == "m2",
        "EG-05: Legacy v1 config with default (540, 580) migrates to (900, 900) & preserves EdgeOffset/mappings");

    // Legacy v1 JSON with custom user widths (620, 700) MUST NOT be overwritten
    var v1CustomJson = """
        {
          "ScreenIndex": 0,
          "DockEdge": "Top",
          "EdgeOffset": 100,
          "CollapsedWidth": 620,
          "ExpandedWidth": 700
        }
        """;
    File.WriteAllText(tmpCfgV2, v1CustomJson);
    var preservedCustom = store2.Load();
    Assert(preservedCustom.ConfigVersion == 4
           && preservedCustom.CollapsedWidth == 620 && preservedCustom.ExpandedWidth == 700,
        "EG-05: Legacy v1 config with custom widths (620, 700) is NEVER overwritten during migration");

    // Explicit v2 config intentionally set back to (540, 580) stays (540, 580)
    var v2Intentional = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", ConfigVersion = 2, CollapsedWidth = 540, ExpandedWidth = 580 };
    store2.Save(v2Intentional);
    var loadedV2 = store2.Load();
    Assert(loadedV2.ConfigVersion == 4 && loadedV2.CollapsedWidth == 540 && loadedV2.ExpandedWidth == 580,
        "EG-05: v2 config explicitly choosing (540, 580) is preserved without re-migration");
}
finally { try { File.Delete(tmpCfgV2); } catch { } }

// 7.3 ProjectOrderStabilizer full state machine (EG-06)
ProjectItem MakeStabilizerProj(string pid, ProjectBucket bucket, DateTimeOffset ts, bool blocked = false) => new()
{
    ProjectId = pid,
    Title = pid,
    WorkspaceRoot = "C:\\" + pid,
    CharterMode = "Team",
    Bucket = bucket,
    HasBlockedAttention = blocked,
    HeadlineLabel = bucket.ToString(),
    PriorityTimestamp = ts
};

MonitorSnapshot MakeStabilizerSnap(params ProjectItem[] projs) => new()
{
    CapturedAt = baseNow,
    EnvironmentId = "env-stab",
    T3Origin = "http://127.0.0.1:3773",
    Summary = new SummaryCounts(),
    Projects = projs,
    AllActiveTopLevelThreads = Array.Empty<ThreadItem>()
};

var stabilizer = new ProjectOrderStabilizer();
var sInit = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow.AddMinutes(-4)),
    MakeStabilizerProj("P_Work2", ProjectBucket.Working, baseNow.AddMinutes(-3)),
    MakeStabilizerProj("P_Idle", ProjectBucket.Standby, baseNow.AddMinutes(-10))),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sInit.Projects.Select(p => p.ProjectId)) == "P_Att,P_Work1,P_Work2,P_Idle",
    "EG-06: Stabilizer cold start preserves natural order (Attention > Working > Standby)");

// Working projects swap UpdatedAt & toggle Working<->Standby -> ZERO order changes
var sTick1 = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work2", ProjectBucket.Working, baseNow),
    MakeStabilizerProj("P_Work1", ProjectBucket.Standby, baseNow.AddMinutes(-1)),
    MakeStabilizerProj("P_Idle", ProjectBucket.Working, baseNow.AddSeconds(-5))),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sTick1.Projects.Select(p => p.ProjectId)) == "P_Att,P_Work1,P_Work2,P_Idle",
    "EG-06: Working UpdatedAt ticks & Working<->Standby transitions cause 0 position jumps");

// Trailing project P_Idle turns red Blocked -> immediately promoted to #1
var sRedPromo = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Idle", ProjectBucket.Attention, baseNow.AddSeconds(-10), blocked: true),
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work2", ProjectBucket.Working, baseNow),
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow.AddSeconds(-2))),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sRedPromo.Projects.Select(p => p.ProjectId)) == "P_Idle,P_Att,P_Work1,P_Work2",
    "EG-06: Trailing project turning red Blocked promotes immediately to #1 while non-Attention stays stable");

// P_Work2 turns yellow NeedsAction (newer than red P_Idle):
// BlockedAlwaysAboveNeedsAction=false => P_Work2 #1; BlockedAlwaysAboveNeedsAction=true => red P_Idle #1, yellow P_Work2 #2
var yellowNewerInput = MakeStabilizerSnap(
    MakeStabilizerProj("P_Work2", ProjectBucket.Attention, baseNow.AddSeconds(-1), blocked: false),
    MakeStabilizerProj("P_Idle", ProjectBucket.Attention, baseNow.AddSeconds(-10), blocked: true),
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow));
var sYellowFirst = stabilizer.Apply(yellowNewerInput, blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sYellowFirst.Projects.Select(p => p.ProjectId)) == "P_Work2,P_Idle,P_Att,P_Work1",
    "EG-06: Newer yellow NeedsAction ranks #1 when BlockedAlwaysAboveNeedsAction=false");

var sRedFirst = stabilizer.Apply(yellowNewerInput, blockedAlwaysAboveNeedsAction: true);
Assert(string.Join(",", sRedFirst.Projects.Select(p => p.ProjectId)) == "P_Idle,P_Work2,P_Att,P_Work1",
    "EG-06: Red Blocked ranks #1 above newer yellow when BlockedAlwaysAboveNeedsAction=true");

// User resolves #1 (P_Idle -> Standby): remaining Attention stays ahead, P_Idle lands smoothly at front of non-Attention
var sResolved = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Work2", ProjectBucket.Attention, baseNow.AddSeconds(-1), blocked: false),
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow),
    MakeStabilizerProj("P_Idle", ProjectBucket.Standby, baseNow)),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sResolved.Projects.Select(p => p.ProjectId)) == "P_Work2,P_Att,P_Idle,P_Work1",
    "EG-06: Resolved #1 lands smoothly at front of non-Attention without jumping to tail");

// Further UpdatedAt tick keeps [P_Idle, P_Work1] rock solid
var sAfterResolveTick = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Work2", ProjectBucket.Attention, baseNow.AddSeconds(-1), blocked: false),
    MakeStabilizerProj("P_Att", ProjectBucket.Attention, baseNow.AddMinutes(-5), blocked: false),
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow.AddSeconds(30)),
    MakeStabilizerProj("P_Idle", ProjectBucket.Standby, baseNow.AddMinutes(-2))),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sAfterResolveTick.Projects.Select(p => p.ProjectId)) == "P_Work2,P_Att,P_Idle,P_Work1",
    "EG-06: After resolution, non-Attention projects stay completely stable across ticks");

// Reset() restores natural order from next snapshot
stabilizer.Reset();
var sReset = stabilizer.Apply(MakeStabilizerSnap(
    MakeStabilizerProj("P_Work1", ProjectBucket.Working, baseNow),
    MakeStabilizerProj("P_Work2", ProjectBucket.Working, baseNow.AddMinutes(-1)),
    MakeStabilizerProj("P_Idle", ProjectBucket.Standby, baseNow.AddMinutes(-5))),
    blockedAlwaysAboveNeedsAction: false);
Assert(string.Join(",", sReset.Projects.Select(p => p.ProjectId)) == "P_Work1,P_Work2,P_Idle",
    "EG-06: Stabilizer.Reset() re-initializes cleanly from natural active order");

// 7.4 BuildProjectItem intra-project stable thread sorting (EG-06)
var pStable1 = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Working, baseNow),
    MakeThread("A", ThreadRole.Architect, true, ExecutionState.Working, baseNow.AddMinutes(-5))
}, defaultSettings);
var pStable2 = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Working, baseNow.AddMinutes(-5)),
    MakeThread("A", ThreadRole.Architect, true, ExecutionState.Working, baseNow)
}, defaultSettings);
Assert(pStable1.VisibleThreads[0].ThreadId == "A" && pStable1.VisibleThreads[1].ThreadId == "O"
       && pStable2.VisibleThreads[0].ThreadId == "A" && pStable2.VisibleThreads[1].ThreadId == "O",
    "EG-06: Intra-project non-Attention threads (A & O Working) keep stable Role order across UpdatedAt swaps");

var pReviewOnlyStable = T3StateReader.BuildProjectItem(dummyProj, new[]
{
    MakeThread("A", ThreadRole.Architect, true, ExecutionState.Stopped, baseNow.AddMinutes(-10)),
    MakeThread("O", ThreadRole.Orchestrator, true, ExecutionState.Stopped, baseNow.AddMinutes(-8)),
    MakeThread("R", ThreadRole.Reviewer, true, ExecutionState.Working, baseNow)
}, defaultSettings);
Assert(string.Join(",", pReviewOnlyStable.VisibleThreads.Select(t => t.ThreadId)) == "A,O,R"
       && pReviewOnlyStable.Bucket == ProjectBucket.Working
       && pReviewOnlyStable.PrimaryThread?.ThreadId == "R"
       && pReviewOnlyStable.HeadlineLabel == "R 复审中"
       && pReviewOnlyStable.IsReviewOnlyProgress,
    "EG-06: Stable intra-project thread order [A,O,R] preserves Bucket=Working, PrimaryThread=R & HeadlineLabel='R 复审中'");

// 7.5 HudViewStateMachine 3-tier progressive expansion (Slim -> Peek -> Detail)
var hudSm = new HudViewStateMachine();
Assert(hudSm.Mode == HudViewMode.Slim && !hudSm.IsPinned, "3-Tier HUD: Starts in Slim, unpinned");
Assert(!hudSm.OnHoverEnter(hoverAutoExpandEnabled: false) && hudSm.Mode == HudViewMode.Slim,
    "3-Tier HUD: HoverEnter disabled keeps Slim");
Assert(hudSm.OnHoverEnter(hoverAutoExpandEnabled: true) && hudSm.Mode == HudViewMode.Peek,
    "3-Tier HUD: Slim --(HoverEnter)--> Peek");
Assert(!hudSm.OnHoverEnter(hoverAutoExpandEnabled: true) && hudSm.Mode == HudViewMode.Peek,
    "3-Tier HUD: HoverEnter NEVER skips Peek directly to Detail");
Assert(hudSm.OpenDetail() && hudSm.Mode == HudViewMode.Detail,
    "3-Tier HUD: Peek --(OpenDetail)--> Detail");
Assert(hudSm.CollapseDetail() && hudSm.Mode == HudViewMode.Peek,
    "3-Tier HUD: Detail --(CollapseDetail)--> Peek");
Assert(hudSm.OnHoverLeave(isBlockedByPopupOrDrag: false) && hudSm.Mode == HudViewMode.Slim,
    "3-Tier HUD: Peek --(HoverLeave unpinned)--> Slim");
hudSm.OnHoverEnter(true);
hudSm.OpenDetail();
Assert(hudSm.OnHoverLeave(isBlockedByPopupOrDrag: false) && hudSm.Mode == HudViewMode.Slim,
    "3-Tier HUD: Detail --(HoverLeave unpinned)--> Slim");
Assert(hudSm.TogglePin(isMouseOver: true) && hudSm.IsPinned && hudSm.Mode == HudViewMode.Peek,
    "3-Tier HUD: Slim --(TogglePin)--> Peek (pinned)");
Assert(!hudSm.OnHoverLeave(isBlockedByPopupOrDrag: false) && hudSm.Mode == HudViewMode.Peek,
    "3-Tier HUD: Pinned Peek blocks auto-collapse on HoverLeave");
Assert(hudSm.OpenDetail() && hudSm.Mode == HudViewMode.Detail && hudSm.IsPinned
       && !hudSm.OnHoverLeave(isBlockedByPopupOrDrag: false) && hudSm.Mode == HudViewMode.Detail,
    "3-Tier HUD: Pinned Peek can OpenDetail and stays pinned in Detail on HoverLeave");
Assert(hudSm.TogglePin(isMouseOver: false) && !hudSm.IsPinned && hudSm.Mode == HudViewMode.Slim,
    "3-Tier HUD: Unpinning while pointer outside collapses back to Slim");
Assert(hudSm.ToggleSlimPeekByClick() && hudSm.Mode == HudViewMode.Peek
       && hudSm.ToggleSlimPeekByClick() && hudSm.Mode == HudViewMode.Slim,
    "3-Tier HUD: Header click fallback toggles Slim <-> Peek");

Console.WriteLine("\n=== 8. R4 Review Regression: Offscreen Real WPF Layout Geometry, P1/P2 Fixes & Preview Cancel Rollback ===");

// 8.1 Observation: ProjectOrderStabilizer CaptureState / RestoreState lossless rollback on Settings preview cancel
{
    var stRollback = new ProjectOrderStabilizer();
    var nineWorking = Enumerable.Range(1, 9)
        .Select(i => MakeStabilizerProj($"P{i}", ProjectBucket.Working, baseNow.AddMinutes(-i)))
        .ToArray();
    var init9 = stRollback.Apply(MakeStabilizerSnap(nineWorking), blockedAlwaysAboveNeedsAction: false);
    Assert(string.Join(",", init9.Projects.Select(p => p.ProjectId)) == "P1,P2,P3,P4,P5,P6,P7,P8,P9",
        "EG-02: Stabilizer initialized with 9 Working projects P1..P9");

    var backup = stRollback.CaptureState();

    // Simulate Settings preview turning ShowSnoozed=true so P5 surfaces a snoozed Attention item and promotes to #1
    var previewWithP5Att = Enumerable.Range(1, 9)
        .Select(i => MakeStabilizerProj(
            $"P{i}",
            i == 5 ? ProjectBucket.Attention : ProjectBucket.Working,
            i == 5 ? baseNow : baseNow.AddMinutes(-i),
            blocked: i == 5))
        .ToArray();
    var previewApplied = stRollback.Apply(MakeStabilizerSnap(previewWithP5Att), blockedAlwaysAboveNeedsAction: false);
    Assert(previewApplied.Projects[0].ProjectId == "P5",
        "EG-02: Settings preview promoting P5 moves P5 to #1 during preview");

    // User clicks Cancel -> RestoreState + original Working snapshot restores exact P1..P9 order!
    stRollback.RestoreState(backup);
    var afterCancel = stRollback.Apply(MakeStabilizerSnap(nineWorking), blockedAlwaysAboveNeedsAction: false);
    Assert(string.Join(",", afterCancel.Projects.Select(p => p.ProjectId)) == "P1,P2,P3,P4,P5,P6,P7,P8,P9",
        "EG-02: Canceling Settings preview restores exact P1..P9 project order cleanly",
        string.Join(",", afterCancel.Projects.Select(p => p.ProjectId)));
}

// 8.2 Pure stacked thread header predicate
Assert(DisplayFormatter.ShouldUseStackedThreadHeader(380, 1.0)
       && DisplayFormatter.ShouldUseStackedThreadHeader(380, 1.4)
       && !DisplayFormatter.ShouldUseStackedThreadHeader(900, 1.0)
       && DisplayFormatter.ShouldUseStackedThreadHeader(900, 1.4),
    "EG-08: ShouldUseStackedThreadHeader stacks narrow 380 DIP (@1.0x/1.4x) and stacks 900 DIP only at 140%");

// 8.3 Real WPF Offscreen Measure/Arrange regression tests on an STA thread (ZERO Show(), zero visible window!)
{
    var staFailures = new List<(string Name, bool Ok, string Detail)>();
    Exception? staException = null;

    var staThread = new Thread(() =>
    {
        try
        {
            IsolatedHudHost.Start((ok,name) => staFailures.Add((name,ok,"")));
            LocalizationTests.Run((ok,name) => staFailures.Add((name,ok,"")));
            // Build synthetic 9-project running snapshot matching R's real 1920x1032 audit setup
            var nineProjects = Enumerable.Range(1, 9).Select(i =>
            {
                var hasBlocked = i == 1;
                var att = hasBlocked
                    ? new[]
                    {
                        new AttentionItem
                        {
                            Kind = AttentionKind.Approval,
                            Severity = AttentionSeverity.Blocked,
                            Label = "卡在审批",
                            Detail = "需要审批执行命令行脚本",
                            OccurredAt = baseNow.AddMinutes(-11),
                            SourceThreadId = $"t_p{i}_o"
                        }
                    }
                    : Array.Empty<AttentionItem>();

                var threadO = new ThreadItem
                {
                    ThreadId = $"t_p{i}_o",
                    ProjectId = $"p{i}",
                    ProjectTitle = $"项目名称很长测试项目{i:D2}",
                    Title = $"项目{i:D2} O 1228 端到端交付统筹主线程标题",
                    Role = ThreadRole.Orchestrator,
                    IsRoleConfirmed = true,
                    Provider = "codex",
                    ModelRaw = "gpt-6.3-astra",
                    ModelShort = "Astra H",
                    ExecutionState = ExecutionState.Working,
                    ExecutionStartedAt = baseNow.AddMinutes(-31),
                    ExecutionLabel = "运行中",
                    AttentionItems = att,
                    Bucket = hasBlocked ? ProjectBucket.Attention : ProjectBucket.Working,
                    PriorityTimestamp = hasBlocked ? baseNow.AddMinutes(-11) : baseNow.AddMinutes(-i),
                    UpdatedAt = baseNow.AddMinutes(-i)
                };

                return new ProjectItem
                {
                    ProjectId = $"p{i}",
                    Title = $"项目名称很长测试项目{i:D2}",
                    WorkspaceRoot = $"C:\\p{i}",
                    CharterMode = "Team+A",
                    Bucket = threadO.Bucket,
                    HasBlockedAttention = hasBlocked,
                    HeadlineLabel = hasBlocked ? "卡在审批" : "运行中",
                    PriorityTimestamp = threadO.PriorityTimestamp,
                    VisibleThreads = new[] { threadO },
                    ActiveWorkingThreads = new[] { threadO },
                    PrimaryThread = threadO
                };
            }).ToList();

            var nineSnap = new MonitorSnapshot
            {
                CapturedAt = baseNow,
                EnvironmentId = "env-wpf-test",
                T3Origin = "http://127.0.0.1:3773",
                Summary = new SummaryCounts
                {
                    BlockedCount = 1,
                    WorkingCount = 9,
                    ActiveProjectCount = 9,
                    ActiveThreadCount = 9
                },
                Projects = nineProjects,
                AllActiveTopLevelThreads = nineProjects.SelectMany(p => p.VisibleThreads).ToList()
            };

            var dummyStore = new SettingsStore(Path.Combine(Path.GetTempPath(), $"t3mon_wpf_{Guid.NewGuid():N}.json"));
            var win = new T3Monitor.Views.MainWindow(dummyStore, new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
            try
            {
                // P1 Counterexample 1: Left dock, wa=1920x1032, Offset=780, CollapsedWidth=340, FontScale=1.40, Top-N=3
                var p1Case1Settings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Left,
                    EdgeOffset = 780,
                    CollapsedWidth = 340,
                    ExpandedWidth = 380,
                    CollapsedMaxProjects = 3,
                    FontScale = 1.40
                };
                var mP1a = win.SimulateOffscreenLayoutForTest(nineSnap, p1Case1Settings, HudViewMode.Peek, 0, 0, 1920, 1032);
                staFailures.Add((
                    "EG-08 (P1-1 WPF Offscreen): Left Offset=780, W=340, 140%, Top-N=3 keeps Peek & BtnOpenDetail strictly <= 1032",
                    mP1a.WindowBottomDip <= 1032.5
                    && mP1a.IsOpenDetailButtonVisible
                    && mP1a.OpenDetailButtonBottomDip <= 1032.5
                    && mP1a.OpenDetailButtonHeightDip >= 38.0,
                    $"win=[{mP1a.WindowTopDip:F1}..{mP1a.WindowBottomDip:F1}], btn=[{mP1a.OpenDetailButtonTopDip:F1}..{mP1a.OpenDetailButtonBottomDip:F1}] h={mP1a.OpenDetailButtonHeightDip:F1}"));

                // P1 Counterexample 2: Top dock, wa=1920x1032, ExpandedWidth=380, FontScale=1.40, ExpandedMaxHeight=1000, 9 projects
                var p1Case2Settings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Top,
                    EdgeOffset = 180,
                    CollapsedWidth = 900,
                    ExpandedWidth = 380,
                    ExpandedMaxHeight = 1000,
                    FontScale = 1.40
                };
                var mP1b = win.SimulateOffscreenLayoutForTest(nineSnap, p1Case2Settings, HudViewMode.Detail, 0, 0, 1920, 1032);
                staFailures.Add((
                    "EG-08 (P1-2 WPF Offscreen): Top ExpandedWidth=380, 140%, MaxH=1000 keeps Detail & ExpandedScroll strictly <= 1032",
                    mP1b.WindowBottomDip <= 1032.5 && mP1b.ExpandedScrollBottomDip <= 1032.5,
                    $"winBottom={mP1b.WindowBottomDip:F1}, scrollBottom={mP1b.ExpandedScrollBottomDip:F1}"));

                // P2-2 Narrow Detail (380 DIP @ 140% & @ 100%): Title width > 100 DIP & dual timers zero right-clipping!
                staFailures.Add((
                    "EG-08 (P2-2 WPF Offscreen): 380 DIP @ 140% stacked thread header keeps Title > 100 DIP & dual timers unclipped",
                    mP1b.MinTitleActualWidthDip > 100.0 && !mP1b.AnyThreadTimerClipped,
                    $"minTitleW={mP1b.MinTitleActualWidthDip:F1}, timerClipped={mP1b.AnyThreadTimerClipped}"));

                var p2Narrow100 = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Top,
                    EdgeOffset = 180,
                    CollapsedWidth = 900,
                    ExpandedWidth = 380,
                    ExpandedMaxHeight = 740,
                    FontScale = 1.00
                };
                var mP2Narrow100 = win.SimulateOffscreenLayoutForTest(nineSnap, p2Narrow100, HudViewMode.Detail, 0, 0, 1920, 1032);
                staFailures.Add((
                    "EG-08 (P2-2 WPF Offscreen): 380 DIP @ 100% stacked thread header keeps Title > 100 DIP & dual timers unclipped",
                    mP2Narrow100.MinTitleActualWidthDip > 100.0 && !mP2Narrow100.AnyThreadTimerClipped,
                    $"minTitleW={mP2Narrow100.MinTitleActualWidthDip:F1}, timerClipped={mP2Narrow100.AnyThreadTimerClipped}"));

                // P2-1 Scenario 1: Left dock, Top-N=0, Offset=930, 100% -> Slim Y-range strictly subset of Peek Y-range!
                var p2Side0Settings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Left,
                    EdgeOffset = 930,
                    CollapsedWidth = 900,
                    ExpandedWidth = 900,
                    CollapsedMaxProjects = 0,
                    FontScale = 1.00
                };
                var mSlimSide = win.SimulateOffscreenLayoutForTest(nineSnap, p2Side0Settings, HudViewMode.Slim, 0, 0, 1920, 1032);
                var mPeekSide = win.SimulateOffscreenLayoutForTest(nineSnap, p2Side0Settings, HudViewMode.Peek, 0, 0, 1920, 1032);
                staFailures.Add((
                    "EG-08 (P2-1a WPF Offscreen): Left Top-N=0 Offset=930 Slim Y-interval is strictly contained in Peek Y-interval",
                    mPeekSide.WindowTopDip <= mSlimSide.WindowTopDip + 0.5
                    && mPeekSide.WindowBottomDip >= mSlimSide.WindowBottomDip - 0.5
                    && mPeekSide.WindowBottomDip <= 1032.5,
                    $"slim=[{mSlimSide.WindowTopDip:F1}..{mSlimSide.WindowBottomDip:F1}], peek=[{mPeekSide.WindowTopDip:F1}..{mPeekSide.WindowBottomDip:F1}]"));

                // P2-1 Scenario 2: Top 900/900 @ 140%, Top-N=3 -> click BtnOpenDetail into Detail with empty filter ("attention" on no-attention snap)
                var workingOnlySnap = nineSnap with
                {
                    Summary = new SummaryCounts { WorkingCount = 9, ActiveProjectCount = 9, ActiveThreadCount = 9 },
                    Projects = nineProjects.Skip(1).ToList()
                };
                var p2TopFloorSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Top,
                    EdgeOffset = 180,
                    CollapsedWidth = 900,
                    ExpandedWidth = 900,
                    CollapsedMaxProjects = 3,
                    FontScale = 1.40
                };
                var mPeekBeforeEmpty = win.SimulateOffscreenLayoutForTest(workingOnlySnap, p2TopFloorSettings, HudViewMode.Peek, 0, 0, 1920, 1032, activeFilter: "attention");
                var mDetailEmptyFloor = win.SimulateOffscreenLayoutForTest(workingOnlySnap, p2TopFloorSettings, HudViewMode.Detail, 0, 0, 1920, 1032, activeFilter: "attention", transitionFromCurrentPeek: true);
                staFailures.Add((
                    "EG-08 (P2-1b WPF Offscreen): Top Peek->Empty Detail preserves floor height covering BtnOpenDetail click Y",
                    mDetailEmptyFloor.WindowBottomDip >= mPeekBeforeEmpty.OpenDetailButtonBottomDip - 0.5
                    && mDetailEmptyFloor.WindowBottomDip <= 1032.5,
                    $"peekBtnBottom={mPeekBeforeEmpty.OpenDetailButtonBottomDip:F1}, detailBottom={mDetailEmptyFloor.WindowBottomDip:F1}"));

                // P2-1 Scenario 3: Right dock 900 -> 380 clicking midpoint X=1470 -> Detail keeps X=1470 inside & right edge flush at 1920!
                var p2RightNarrow = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                    DockEdge = DockEdge.Right,
                    EdgeOffset = 120,
                    CollapsedWidth = 900,
                    ExpandedWidth = 380,
                    CollapsedMaxProjects = 3,
                    FontScale = 1.00
                };
                _ = win.SimulateOffscreenLayoutForTest(nineSnap, p2RightNarrow, HudViewMode.Peek, 0, 0, 1920, 1032);
                var mRightDetail = win.SimulateOffscreenLayoutForTest(nineSnap, p2RightNarrow, HudViewMode.Detail, 0, 0, 1920, 1032, clickCursorXDip: 1470.0, transitionFromCurrentPeek: true);
                staFailures.Add((
                    "EG-08 (P2-1c WPF Offscreen): Right dock 900->380 click X=1470 keeps Left<=1470 & Right flush at 1920",
                    mRightDetail.WindowLeftDip <= 1470.0
                    && Math.Abs((mRightDetail.WindowLeftDip + mRightDetail.WindowWidthDip) - 1920.0) < 1.0,
                    $"left={mRightDetail.WindowLeftDip:F1}, width={mRightDetail.WindowWidthDip:F1}, right={mRightDetail.WindowLeftDip + mRightDetail.WindowWidthDip:F1}"));

                // =========================================================================
                // R5 Regression 1 (EG-07 / EG-08): Dragging MUST NOT be overridden by async refresh / ShowToast / error banner
                // =========================================================================
                {
                    var dragSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                        DockEdge = DockEdge.Top,
                        EdgeOffset = 180,
                        CollapsedWidth = 900,
                        ExpandedWidth = 900,
                        CollapsedMaxProjects = 3,
                        FontScale = 1.00
                    };
                    var winDrag = new T3Monitor.Views.MainWindow(dummyStore, dragSettings);
                    try
                    {
                        winDrag.ConfigureOffscreenEnvironmentForTest(0, 0, 1920, 1032);
                        winDrag.DeliverRefreshResultForTest(nineSnap);
                        var dockedBeforeDrag = Math.Abs(winDrag.Left - 180.0) < 0.5 && Math.Abs(winDrag.Top - 0.0) < 0.5;

                        winDrag.SetDraggingStateForTest(true, leftDip: 1000.0, topDip: 450.0);
                        winDrag.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(5) });
                        var afterRefreshLeft = winDrag.Left;
                        var afterRefreshTop = winDrag.Top;

                        winDrag.ShowToastForTest("拖拽中触发 Toast");
                        var afterToastLeft = winDrag.Left;
                        var afterToastTop = winDrag.Top;

                        winDrag.HideToastForTest();
                        var afterToastHideLeft = winDrag.Left;
                        var afterToastHideTop = winDrag.Top;

                        winDrag.DeliverRefreshResultForTest(nineSnap with { ReadError = "模拟瞬时 SQLite 忙碌" });
                        var afterErrLeft = winDrag.Left;
                        var afterErrTop = winDrag.Top;

                        winDrag.SetDraggingStateForTest(false);
                        winDrag.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(10) });
                        var snappedAfterRelease = Math.Abs(winDrag.Left - 180.0) < 0.5 && Math.Abs(winDrag.Top - 0.0) < 0.5;

                        staFailures.Add((
                            "EG-07/EG-08 (R5 Drag Guard): Async refresh, ShowToast/HideToast & error banner never overwrite dragging (1000,450)",
                            dockedBeforeDrag
                            && Math.Abs(afterRefreshLeft - 1000.0) < 0.5 && Math.Abs(afterRefreshTop - 450.0) < 0.5
                            && Math.Abs(afterToastLeft - 1000.0) < 0.5 && Math.Abs(afterToastTop - 450.0) < 0.5
                            && Math.Abs(afterToastHideLeft - 1000.0) < 0.5 && Math.Abs(afterToastHideTop - 450.0) < 0.5
                            && Math.Abs(afterErrLeft - 1000.0) < 0.5 && Math.Abs(afterErrTop - 450.0) < 0.5
                            && snappedAfterRelease,
                            $"dockedBefore={dockedBeforeDrag}, refresh=({afterRefreshLeft:F1},{afterRefreshTop:F1}), toast=({afterToastLeft:F1},{afterToastTop:F1}), hideToast=({afterToastHideLeft:F1},{afterToastHideTop:F1}), err=({afterErrLeft:F1},{afterErrTop:F1}), afterRelease={snappedAfterRelease}"));
                    }
                    finally
                    {
                        winDrag.PrepareForExit();
                    }
                }

                // =========================================================================
                // R5 Regression 2 (EG-07 / EG-08): Top 900->380 narrow Detail captures anchor ONCE & never drifts with live cursor
                // =========================================================================
                {
                    double simulatedLiveCursorX = 1050.0;
                    var anchorSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                        DockEdge = DockEdge.Top,
                        EdgeOffset = 180,
                        CollapsedWidth = 900,
                        ExpandedWidth = 380,
                        CollapsedMaxProjects = 3,
                        FontScale = 1.00
                    };
                    var winAnchor = new T3Monitor.Views.MainWindow(dummyStore, anchorSettings);
                    try
                    {
                        winAnchor.ConfigureOffscreenEnvironmentForTest(0, 0, 1920, 1032, () => simulatedLiveCursorX);
                        winAnchor.DeliverRefreshResultForTest(nineSnap);
                        winAnchor.EnterPeekForTest();
                        var peekOk = winAnchor.CurrentViewModeForTest == HudViewMode.Peek
                                     && Math.Abs(winAnchor.Width - 900.0) < 0.5
                                     && Math.Abs(winAnchor.Left - 180.0) < 0.5;

                        // Click "查看详细" at X=1050 -> Left must anchor at 1050 - 380 + 14 = 684
                        winAnchor.OpenDetailAtCurrentCursor();
                        var enteredDetailLeft = winAnchor.Left;
                        var enteredDetailWidth = winAnchor.Width;

                        // Refresh while live cursor moves to 900 (unpinned Detail) -> MUST stay 684 (never 534)
                        simulatedLiveCursorX = 900.0;
                        winAnchor.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(2) });
                        var unpinnedCursor900Left = winAnchor.Left;

                        // Pin Detail (📌) and repeatedly refresh + toast while live cursor moves to 900 and 650 -> MUST stay 684 (never 534 / 284)
                        winAnchor.TogglePinnedExpand();
                        var pinnedInDetail = winAnchor.IsPinnedForTest && winAnchor.CurrentViewModeForTest == HudViewMode.Detail;

                        simulatedLiveCursorX = 900.0;
                        winAnchor.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(4) });
                        winAnchor.ShowToastForTest("Detail 刷新测试");
                        var pinnedCursor900Left = winAnchor.Left;

                        simulatedLiveCursorX = 650.0;
                        winAnchor.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(6) });
                        winAnchor.HideToastForTest();
                        var pinnedCursor650Left = winAnchor.Left;

                        // Exit Detail -> Peek -> unpin to Slim -> directly enter Detail & refresh -> anchor cleared, returns to EdgeOffset=180
                        winAnchor.CollapseDetailToPeek();
                        var backToPeekOk = winAnchor.CurrentViewModeForTest == HudViewMode.Peek
                                           && Math.Abs(winAnchor.Width - 900.0) < 0.5
                                           && Math.Abs(winAnchor.Left - 180.0) < 0.5;

                        winAnchor.TogglePinnedExpand(); // IsMouseOver is false offscreen -> unpins & collapses to Slim
                        var backToSlimOk = !winAnchor.IsPinnedForTest
                                           && winAnchor.CurrentViewModeForTest == HudViewMode.Slim
                                           && Math.Abs(winAnchor.Left - 180.0) < 0.5;

                        simulatedLiveCursorX = 900.0;
                        winAnchor.OpenDetailDirectlyWithoutClickForTest();
                        winAnchor.DeliverRefreshResultForTest(nineSnap with { CapturedAt = baseNow.AddSeconds(8) });
                        var directDetailLeft = winAnchor.Left;
                        var directDetailWidth = winAnchor.Width;

                        staFailures.Add((
                            "EG-07/EG-08 (R5 Anchor Lock): Top 900->380 Detail locks at X=684 across pinned refreshes (cursor 900/650) & resets to EdgeOffset=180 after exit",
                            peekOk
                            && Math.Abs(enteredDetailWidth - 380.0) < 0.5 && Math.Abs(enteredDetailLeft - 684.0) < 0.5
                            && Math.Abs(unpinnedCursor900Left - 684.0) < 0.5
                            && pinnedInDetail
                            && Math.Abs(pinnedCursor900Left - 684.0) < 0.5
                            && Math.Abs(pinnedCursor650Left - 684.0) < 0.5
                            && backToPeekOk
                            && backToSlimOk
                            && Math.Abs(directDetailWidth - 380.0) < 0.5 && Math.Abs(directDetailLeft - 180.0) < 0.5,
                            $"peekOk={peekOk}, entry=({enteredDetailLeft:F1},w={enteredDetailWidth:F1}), unpinned900={unpinnedCursor900Left:F1}, pinned={pinnedInDetail}, pinned900={pinnedCursor900Left:F1}, pinned650={pinnedCursor650Left:F1}, peekBack={backToPeekOk}, slimBack={backToSlimOk}, direct=({directDetailLeft:F1},w={directDetailWidth:F1})"));
                    }
                    finally
                    {
                        winAnchor.PrepareForExit();
                    }
                }

                // =========================================================================
                // R5 Regression 3 (EG-02 / EG-08): Real MainWindow Settings Preview -> Cancel MUST NOT re-ingest dirty preview snapshot
                // =========================================================================
                {
                    MonitorSnapshot BuildNineProjectsSnap(bool p5HasSnoozedAttention)
                    {
                        var projs = Enumerable.Range(1, 9).Select(i =>
                        {
                            var isP5Att = p5HasSnoozedAttention && i == 5;
                            var att = isP5Att
                                ? new[]
                                {
                                    new AttentionItem
                                    {
                                        Kind = AttentionKind.Approval,
                                        Severity = AttentionSeverity.Blocked,
                                        Label = "卡在审批",
                                        Detail = "暂缓线程的待审批命令",
                                        OccurredAt = baseNow,
                                        SourceThreadId = $"t_cancel_p{i}"
                                    }
                                }
                                : Array.Empty<AttentionItem>();

                            var th = new ThreadItem
                            {
                                ThreadId = $"t_cancel_p{i}",
                                ProjectId = $"P{i}",
                                ProjectTitle = $"P{i}",
                                Title = $"P{i} O 1228",
                                Role = ThreadRole.Orchestrator,
                                IsRoleConfirmed = true,
                                Provider = "codex",
                                ModelRaw = "gpt-6.3-astra",
                                ModelShort = "Astra H",
                                ExecutionState = ExecutionState.Working,
                                ExecutionStartedAt = baseNow.AddMinutes(-i),
                                ExecutionLabel = "运行中",
                                AttentionItems = att,
                                Bucket = isP5Att ? ProjectBucket.Attention : ProjectBucket.Working,
                                PriorityTimestamp = isP5Att ? baseNow : baseNow.AddMinutes(-i),
                                UpdatedAt = baseNow.AddMinutes(-i)
                            };

                            return new ProjectItem
                            {
                                ProjectId = $"P{i}",
                                Title = $"P{i}",
                                WorkspaceRoot = $"C:\\P{i}",
                                CharterMode = "Team",
                                Bucket = th.Bucket,
                                HasBlockedAttention = isP5Att,
                                HeadlineLabel = isP5Att ? "卡在审批" : "运行中",
                                PriorityTimestamp = th.PriorityTimestamp,
                                VisibleThreads = new[] { th },
                                ActiveWorkingThreads = new[] { th },
                                PrimaryThread = th
                            };
                        }).ToList();

                        return new MonitorSnapshot
                        {
                            CapturedAt = baseNow,
                            EnvironmentId = "env-cancel-test",
                            T3Origin = "http://127.0.0.1:3773",
                            Summary = new SummaryCounts
                            {
                                BlockedCount = p5HasSnoozedAttention ? 1 : 0,
                                WorkingCount = 9,
                                ActiveProjectCount = 9,
                                ActiveThreadCount = 9
                            },
                            Projects = projs,
                            AllActiveTopLevelThreads = projs.SelectMany(p => p.VisibleThreads).ToList()
                        };
                    }

                    var snapNineWorking = BuildNineProjectsSnap(p5HasSnoozedAttention: false);
                    var snapPreviewP5Top = BuildNineProjectsSnap(p5HasSnoozedAttention: true);
                    var cancelCfgPath = Path.Combine(Path.GetTempPath(), $"t3mon_cancel_{Guid.NewGuid():N}.json");
                    var cancelStore = new SettingsStore(cancelCfgPath);
                    var origSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",
                        ShowSnoozed = false,
                        DockEdge = DockEdge.Top,
                        EdgeOffset = 180,
                        CollapsedWidth = 900,
                        ExpandedWidth = 900,
                        CollapsedMaxProjects = 9
                    };
                    var winCancel = new T3Monitor.Views.MainWindow(cancelStore, origSettings);
                    try
                    {
                        winCancel.ConfigureOffscreenEnvironmentForTest(0, 0, 1920, 1032);
                        winCancel.EnterPeekForTest();

                        // Step 1: Feed 9 Working projects P1..P9
                        winCancel.DeliverRefreshResultForTest(snapNineWorking);
                        var initialOrder = string.Join(",", winCancel.CurrentRenderedProjectIdsForTest);

                        // Step 2: Open Settings preview -> enable ShowSnoozed -> receive preview snapshot with P5 promoted to #1
                        var rollback = winCancel.BeginSettingsPreviewSessionForTest();
                        var previewSettings = origSettings.Clone();
                        previewSettings.ShowSnoozed = true;
                        winCancel.PreviewSettingsForTest(previewSettings);
                        winCancel.DeliverRefreshResultForTest(snapPreviewP5Top);
                        var previewTopId = winCancel.CurrentRenderedProjectIdsForTest.FirstOrDefault() ?? "";
                        var previewShowSnoozed = winCancel.CurrentShowSnoozedForTest;

                        // Step 3: Cancel Settings -> MUST immediately restore P1..P9 without re-ingesting dirty preview snapshot
                        winCancel.CancelSettingsPreviewSessionForTest(rollback);
                        var immediateCancelOrder = string.Join(",", winCancel.CurrentRenderedProjectIdsForTest);
                        var cancelShowSnoozed = winCancel.CurrentShowSnoozedForTest;

                        // Step 4: Original 9 Working snapshot arrives -> order stays strictly P1..P9 & nothing persisted to disk
                        winCancel.DeliverRefreshResultForTest(snapNineWorking with { CapturedAt = baseNow.AddSeconds(3) });
                        var finalOrder = string.Join(",", winCancel.CurrentRenderedProjectIdsForTest);
                        var configUnwritten = !File.Exists(cancelCfgPath);

                        staFailures.Add((
                            "EG-02/EG-08 (R5 Preview Cancel): Real MainWindow cancel immediately restores P1..P9 without re-ingesting dirty preview snapshot & leaves disk untouched",
                            initialOrder == "P1,P2,P3,P4,P5,P6,P7,P8,P9"
                            && previewShowSnoozed
                            && previewTopId == "P5"
                            && !cancelShowSnoozed
                            && immediateCancelOrder == "P1,P2,P3,P4,P5,P6,P7,P8,P9"
                            && finalOrder == "P1,P2,P3,P4,P5,P6,P7,P8,P9"
                            && configUnwritten,
                            $"init={initialOrder}, previewTop={previewTopId}(snoozed={previewShowSnoozed}), immediateCancel={immediateCancelOrder}(snoozed={cancelShowSnoozed}), final={finalOrder}, diskUntouched={configUnwritten}"));
                    }
                    finally
                    {
                        winCancel.PrepareForExit();
                        try { File.Delete(cancelCfgPath); } catch { }
                    }

                    // Sub-check: Null initial _latestRawSnapshot (first-read error state) restores to null cleanly on cancel
                    var winCancelNull = new T3Monitor.Views.MainWindow(dummyStore, origSettings.Clone());
                    try
                    {
                        winCancelNull.ConfigureOffscreenEnvironmentForTest(0, 0, 1920, 1032);
                        winCancelNull.DeliverRefreshResultForTest(new MonitorSnapshot
                        {
                            CapturedAt = baseNow,
                            EnvironmentId = "",
                            T3Origin = "http://127.0.0.1:3773",
                            Summary = new SummaryCounts(),
                            Projects = Array.Empty<ProjectItem>(),
                            AllActiveTopLevelThreads = Array.Empty<ThreadItem>(),
                            ReadError = "模拟首读失败"
                        });
                        var beforeOpenNull = !winCancelNull.HasLatestRawSnapshotForTest;

                        var nullRollback = winCancelNull.BeginSettingsPreviewSessionForTest();
                        var previewSettings = origSettings.Clone();
                        previewSettings.ShowSnoozed = true;
                        winCancelNull.PreviewSettingsForTest(previewSettings);
                        winCancelNull.DeliverRefreshResultForTest(snapPreviewP5Top);
                        var duringPreviewHasSnap = winCancelNull.HasLatestRawSnapshotForTest;

                        winCancelNull.CancelSettingsPreviewSessionForTest(nullRollback);
                        var restoredToNull = !winCancelNull.HasLatestRawSnapshotForTest
                                             && winCancelNull.CurrentRenderedProjectIdsForTest.Count == 0
                                             && !winCancelNull.CurrentShowSnoozedForTest;

                        staFailures.Add((
                            "EG-02/EG-08 (R5 Preview Cancel Null RawSnapshot): First-read-error null snapshot restores cleanly to null on cancel",
                            beforeOpenNull && duringPreviewHasSnap && restoredToNull,
                            $"beforeNull={beforeOpenNull}, duringPreview={duringPreviewHasSnap}, restoredToNull={restoredToNull}"));
                    }
                    finally
                    {
                        winCancelNull.PrepareForExit();
                    }
                }
            }
            finally
            {
                win.PrepareForExit();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        }
        catch (Exception ex)
        {
            staException = ex;
        }
    });
    staThread.SetApartmentState(ApartmentState.STA);
    staThread.IsBackground = true;
    staThread.Start();
    Assert(staThread.Join(TimeSpan.FromSeconds(20)) && staException is null,
        "EG-08: Real WPF STA offscreen layout test runner exited cleanly",
        staException?.ToString() ?? "STA thread timed out");

    foreach (var (name, ok, detail) in staFailures)
    {
        Assert(ok, name, detail);
    }
}

Console.WriteLine("\n=== 10. v1.0.2 Stale limitRecovery Regression Suite (SQLite WAL E2E + Sync v2 Projection) ===");
{
    var tmpLimitDir = Path.Combine(Path.GetTempPath(), $"t3mon_limit_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpLimitDir);
    if (!liveDb) IsolatedHudHost.RestrictTo(tmpLimitDir);
    try
    {
        var limitDb = Path.Combine(tmpLimitDir, "statev2.sqlite");
        File.WriteAllText(Path.Combine(tmpLimitDir, "environment-id"), "env-limit-recovery");
        File.WriteAllText(Path.Combine(tmpLimitDir, "server-runtime.json"), "{\"origin\":\"http://127.0.0.1:3773\"}");

        using (var con = new SqliteConnection($"Data Source={limitDb};Pooling=false"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE projection_projects (project_id TEXT PRIMARY KEY, title TEXT NOT NULL, workspace_root TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, updated_at TEXT NOT NULL);
                CREATE TABLE scheduled_tasks (task_id TEXT PRIMARY KEY, enabled INTEGER NOT NULL, thread_id TEXT);
                CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, title TEXT NOT NULL, default_provider TEXT NOT NULL, provider_instance_id TEXT, active_provider_thread_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, archived_at TEXT, deleted_at TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, ordinal INTEGER NOT NULL, status TEXT NOT NULL, requested_at TEXT NOT NULL, completed_at TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_subagents (subagent_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, origin TEXT NOT NULL, provider TEXT NOT NULL, provider_instance_id TEXT, child_thread_id TEXT, status TEXT NOT NULL, completion_delivery_state TEXT, started_at TEXT, completed_at TEXT, updated_at TEXT NOT NULL, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_runtime_requests (runtime_request_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_turn_items (turn_item_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, run_id TEXT, ordinal INTEGER DEFAULT 0, type TEXT NOT NULL, status TEXT NOT NULL, updated_at TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_messages (message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, role TEXT NOT NULL, created_at TEXT NOT NULL, payload_json TEXT NOT NULL, run_id TEXT, streaming INTEGER DEFAULT 0);
            """;
            cmd.ExecuteNonQuery();

            var lT30 = baseNow.AddMinutes(-30).ToString("O");
            var lT20 = baseNow.AddMinutes(-20).ToString("O");
            var lT10 = baseNow.AddMinutes(-10).ToString("O");
            var lT5 = baseNow.AddMinutes(-5).ToString("O");
            var lT2 = baseNow.AddMinutes(-2).ToString("O");
            var lT1 = baseNow.AddMinutes(-1).ToString("O");

            cmd.CommandText = """
                INSERT INTO projection_projects VALUES ('pPos1', 'Pos1MatchingRunId', 'C:\lim\pos1', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pPos2', 'Pos2LegacyEmpty', 'C:\lim\pos2', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pPos3', 'Pos3ChildMatch', 'C:\lim\pos3', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg1', 'Neg1RecoveredRunning', 'C:\lim\neg1', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg2Plain', 'Neg2RecoveredStandby', 'C:\lim\neg2p', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg2Confirm', 'Neg2RecoveredConfirm', 'C:\lim\neg2c', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg3', 'Neg3ChildInherited', 'C:\lim\neg3', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg4RootFail', 'Neg4RootProviderFail', 'C:\lim\neg4f', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg4RootInt', 'Neg4RootInterrupted', 'C:\lim\neg4i', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg4ChildFail', 'Neg4ChildProviderFail', 'C:\lim\neg4c', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pNeg5', 'Neg5IdleNoRuns', 'C:\lim\neg5', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pR1LegacyRootEmpty', 'R1LegacyRootEmpty', 'C:\lim\r1re', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pR1LegacyRootWs', 'R1LegacyRootWs', 'C:\lim\r1rw', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pR1LegacyChildEmpty', 'R1LegacyChildEmpty', 'C:\lim\r1ce', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pR1LegacyChildWs', 'R1LegacyChildWs', 'C:\lim\r1cw', NULL, NULL, '__T1__');
                INSERT INTO projection_projects VALUES ('pR1LegacyInt', 'R1LegacyInt', 'C:\lim\r1ri', NULL, NULL, '__T1__');

                -- Positive 1: current failed run + matching limitRecovery.runId (no turn_items error row)
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_pos1', 'pPos1', 'Pos1 Thread', 'codex', 'codex', 'pt_pos1', '__T30__', '__T2__', NULL, NULL, '{"limitRecovery":{"requestId":"req-p1","runId":"run_pos1_ord1","autoResume":true},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_pos1_ord1', 't_pos1', 1, 'failed', '__T10__', '__T2__', '{}');

                -- Positive 2: current failed run + legacy limitRecovery: {} and whitespace-only runId (no error row)
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_pos2', 'pPos2', 'Pos2 Legacy Empty', 'codex', 'codex', 'pt_pos2', '__T30__', '__T2__', NULL, NULL, '{"limitRecovery":{},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_pos2_ord1', 't_pos2', 1, 'failed', '__T10__', '__T2__', '{}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_pos2_ws', 'pPos2', 'Pos2 Whitespace RunId', 'codex', 'codex', 'pt_pos2_ws', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"runId":"   "},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_pos2_ws_ord1', 't_pos2_ws', 1, 'failed', '__T10__', '__T1__', '{}');

                -- Positive 3: current failed child subagent + matching limitRecovery.runId (no error row)
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_pos3_parent', 'pPos3', 'Pos3 Parent', 'codex', 'codex', 'pt_pos3_p', '__T30__', '__T1__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_pos3_p_ord1', 't_pos3_parent', 1, 'running', '__T10__', NULL, '{"workStartedAt":"__T10__"}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_pos3_child', 'pPos3', 'Pos3 Child', 'codex', 'codex', 'pt_pos3_c', '__T10__', '__T2__', NULL, NULL, '{"lineage":{"parentThreadId":"t_pos3_parent","relationshipToParent":"subagent"},"limitRecovery":{"requestId":"req-p3","runId":"run_pos3_c_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_pos3_c_ord1', 't_pos3_child', 1, 'failed', '__T5__', '__T2__', '{}');

                -- Negative 1: old failed run ord=1 + limitRecovery.runId=ord=1, latest run ord=2 is running
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg1', 'pNeg1', 'Neg1 Running', 'codex', 'codex', 'pt_neg1', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"requestId":"req-n1","runId":"run_neg1_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg1_ord1', 't_neg1', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg1_ord2', 't_neg1', 2, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__"}');

                -- Negative 2a: recovered & completed plain Standby thread
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg2_plain', 'pNeg2Plain', 'Neg2 Plain', 'codex', 'codex', 'pt_neg2p', '__T30__', '__T1__', NULL, NULL, '{"lastVisitedAt":"__T1__","limitRecovery":{"requestId":"req-n2p","runId":"run_neg2p_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg2p_ord1', 't_neg2_plain', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg2p_ord2', 't_neg2_plain', 2, 'completed', '__T5__', '__T2__', '{}');

                -- Negative 2b: recovered & completed thread with [待确认] assistant reply
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg2_confirm', 'pNeg2Confirm', 'Neg2 Confirm', 'codex', 'codex', 'pt_neg2c', '__T30__', '__T1__', NULL, NULL, '{"lastVisitedAt":"__T5__","limitRecovery":{"requestId":"req-n2c","runId":"run_neg2c_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg2c_ord1', 't_neg2_confirm', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg2c_ord2', 't_neg2_confirm', 2, 'completed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_messages VALUES ('m_neg2c_1', 't_neg2_confirm', 'assistant', '__T1__', '{"text":"Recovered and ready.\n[待确认]"}', 'run_neg2c_ord2', 0);

                -- Negative 3: recovered running parent (ord=2) + running child (ord=1) inheriting parent's stale limitRecovery.runId
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg3_parent', 'pNeg3', 'Neg3 Parent', 'codex', 'codex', 'pt_neg3p', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"requestId":"req-n3","runId":"run_neg3p_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg3p_ord1', 't_neg3_parent', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg3p_ord2', 't_neg3_parent', 2, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__"}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg3_child', 'pNeg3', 'Neg3 Child', 'codex', 'codex', 'pt_neg3c', '__T5__', '__T1__', NULL, NULL, '{"lineage":{"parentThreadId":"t_neg3_parent","relationshipToParent":"subagent"},"limitRecovery":{"requestId":"req-n3","runId":"run_neg3p_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg3c_ord1', 't_neg3_child', 1, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__"}');
                INSERT INTO orchestration_v2_projection_subagents VALUES ('sub_neg3c', 't_neg3_parent', 'app_owned', 'codex', 'codex', 't_neg3_child', 'running', NULL, '__T5__', NULL, '__T1__', '{"title":"Neg3 Child","modelSelection":{"model":"gpt-6.3-astra"}}');

                -- Negative 4a: root with stale limitRecovery.runId=ord=1, latest ord=2 failed with provider_error
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg4_fail', 'pNeg4RootFail', 'Neg4 Fail', 'codex', 'codex', 'pt_neg4f', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"requestId":"req-n4f","runId":"run_neg4f_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4f_ord1', 't_neg4_fail', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4f_ord2', 't_neg4_fail', 2, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_neg4f_err', 't_neg4_fail', 'run_neg4f_ord2', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"upstream 500"}}');

                -- Negative 4b: root with stale limitRecovery.runId=ord=1, latest ord=2 interrupted
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg4_int', 'pNeg4RootInt', 'Neg4 Interrupted', 'codex', 'codex', 'pt_neg4i', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"requestId":"req-n4i","runId":"run_neg4i_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4i_ord1', 't_neg4_int', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4i_ord2', 't_neg4_int', 2, 'interrupted', '__T5__', '__T1__', '{}');

                -- Negative 4c: child subagent with inherited parent limitRecovery.runId, latest ord=1 failed with provider_error
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg4_parent', 'pNeg4ChildFail', 'Neg4 Parent', 'codex', 'codex', 'pt_neg4p', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"requestId":"req-n4p","runId":"run_neg4p_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4p_ord1', 't_neg4_parent', 1, 'failed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4p_ord2', 't_neg4_parent', 2, 'running', '__T5__', NULL, '{"workStartedAt":"__T5__"}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg4_child', 'pNeg4ChildFail', 'Neg4 Child', 'codex', 'codex', 'pt_neg4c', '__T5__', '__T1__', NULL, NULL, '{"lineage":{"parentThreadId":"t_neg4_parent","relationshipToParent":"subagent"},"limitRecovery":{"requestId":"req-n4p","runId":"run_neg4p_ord1"},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_neg4c_ord1', 't_neg4_child', 1, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_neg4c_err', 't_neg4_child', 'run_neg4c_ord1', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"child crash"}}');

                -- Negative 5: idle thread with no runs + legacy limitRecovery: {}
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_neg5', 'pNeg5', 'Neg5 Idle', 'codex', 'codex', 'pt_neg5', '__T30__', '__T10__', NULL, NULL, '{"limitRecovery":{},"modelSelection":{"model":"gpt-6.3-astra"}}');

                -- R1 Counterexample A: root legacy {} & whitespace runId + ord=1 usage_limit -> ord=2 completed -> ord=3 failed provider_error
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_root_empty', 'pR1LegacyRootEmpty', 'R1 Root Empty', 'codex', 'codex', 'pt_r1re', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1re_1', 't_r1_root_empty', 1, 'failed', '__T30__', '__T20__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1re_1', 't_r1_root_empty', 'run_r1re_1', 1, 'error', 'failed', '__T20__', '{"failure":{"class":"usage_limit","message":"quota hit"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1re_2', 't_r1_root_empty', 2, 'completed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1re_3', 't_r1_root_empty', 3, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1re_3', 't_r1_root_empty', 'run_r1re_3', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"upstream 500"}}');

                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_root_ws', 'pR1LegacyRootWs', 'R1 Root Whitespace', 'codex', 'codex', 'pt_r1rw', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{"runId":"   "},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1rw_1', 't_r1_root_ws', 1, 'failed', '__T30__', '__T20__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1rw_1', 't_r1_root_ws', 'run_r1rw_1', 1, 'error', 'failed', '__T20__', '{"failure":{"class":"usage_limit","message":"quota hit"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1rw_2', 't_r1_root_ws', 2, 'completed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1rw_3', 't_r1_root_ws', 3, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1rw_3', 't_r1_root_ws', 'run_r1rw_3', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"upstream 500"}}');

                -- R1 Counterexample B: mounted child legacy {} & whitespace runId + current failed provider_error
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_cp_empty', 'pR1LegacyChildEmpty', 'R1 Parent Empty', 'codex', 'codex', 'pt_r1cpe', '__T30__', '__T1__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1cpe_1', 't_r1_cp_empty', 1, 'running', '__T10__', NULL, '{"workStartedAt":"__T10__"}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_cc_empty', 'pR1LegacyChildEmpty', 'R1 Child Empty', 'codex', 'codex', 'pt_r1cce', '__T10__', '__T1__', NULL, NULL, '{"lineage":{"parentThreadId":"t_r1_cp_empty","relationshipToParent":"subagent"},"limitRecovery":{},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1cce_1', 't_r1_cc_empty', 1, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1cce_1', 't_r1_cc_empty', 'run_r1cce_1', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"child upstream 500"}}');

                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_cp_ws', 'pR1LegacyChildWs', 'R1 Parent Ws', 'codex', 'codex', 'pt_r1cpw', '__T30__', '__T1__', NULL, NULL, '{"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1cpw_1', 't_r1_cp_ws', 1, 'running', '__T10__', NULL, '{"workStartedAt":"__T10__"}');
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_cc_ws', 'pR1LegacyChildWs', 'R1 Child Ws', 'codex', 'codex', 'pt_r1ccw', '__T10__', '__T1__', NULL, NULL, '{"lineage":{"parentThreadId":"t_r1_cp_ws","relationshipToParent":"subagent"},"limitRecovery":{"runId":"   "},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1ccw_1', 't_r1_cc_ws', 1, 'failed', '__T5__', '__T1__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1ccw_1', 't_r1_cc_ws', 'run_r1ccw_1', 1, 'error', 'failed', '__T1__', '{"failure":{"class":"provider_error","message":"child upstream 500"}}');

                -- R1 Counterexample C: root legacy {} + ord=1 usage_limit -> ord=2 completed -> ord=3 interrupted (no error row)
                INSERT INTO orchestration_v2_projection_threads VALUES ('t_r1_root_int', 'pR1LegacyInt', 'R1 Root Interrupted', 'codex', 'codex', 'pt_r1ri', '__T30__', '__T1__', NULL, NULL, '{"limitRecovery":{},"modelSelection":{"model":"gpt-6.3-astra"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1ri_1', 't_r1_root_int', 1, 'failed', '__T30__', '__T20__', '{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('ti_r1ri_1', 't_r1_root_int', 'run_r1ri_1', 1, 'error', 'failed', '__T20__', '{"failure":{"class":"usage_limit","message":"quota hit"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1ri_2', 't_r1_root_int', 2, 'completed', '__T20__', '__T10__', '{}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('run_r1ri_3', 't_r1_root_int', 3, 'interrupted', '__T5__', '__T1__', '{}');
            """
            .Replace("__T30__", lT30)
            .Replace("__T20__", lT20)
            .Replace("__T10__", lT10)
            .Replace("__T5__", lT5)
            .Replace("__T2__", lT2)
            .Replace("__T1__", lT1);
            cmd.ExecuteNonQuery();
        }

        var limitReader = new T3StateReader(tmpLimitDir);
        var limitSnap = limitReader.ReadSnapshot(new MonitorSettings { WorkCharterModeEnabled = false, UiLanguage = "zh-CN" });
        Assert(string.IsNullOrEmpty(limitSnap.ReadError), "limitRecovery E2E snapshot read cleanly", limitSnap.ReadError ?? "");

        ProjectItem LimitProj(string id) => limitSnap.Projects.Single(p => p.ProjectId == id);
        ThreadItem LimitThread(string pid, string tid) => LimitProj(pid).VisibleThreads.Single(t => t.ThreadId == tid);

        // Positive 1
        var p1Thread = LimitThread("pPos1", "t_pos1");
        Assert(p1Thread.HasBlockedAttention && p1Thread.PrimaryAttention?.Kind == AttentionKind.Limited,
            "limitRecovery Positive 1: failed run + matching runId (no error row) => Limited & Blocked",
            $"blocked={p1Thread.HasBlockedAttention}, kind={p1Thread.PrimaryAttention?.Kind}");

        // Positive 2
        var p2Empty = LimitThread("pPos2", "t_pos2");
        var p2Ws = LimitThread("pPos2", "t_pos2_ws");
        Assert(p2Empty.HasBlockedAttention && p2Empty.PrimaryAttention?.Kind == AttentionKind.Limited
               && p2Ws.HasBlockedAttention && p2Ws.PrimaryAttention?.Kind == AttentionKind.Limited,
            "limitRecovery Positive 2: failed run + legacy empty/whitespace runId => Limited & Blocked",
            $"empty={p2Empty.PrimaryAttention?.Kind}/{p2Empty.HasBlockedAttention}, ws={p2Ws.PrimaryAttention?.Kind}/{p2Ws.HasBlockedAttention}");

        // Positive 3
        var p3Parent = LimitThread("pPos3", "t_pos3_parent");
        Assert(p3Parent.HasBlockedAttention
               && p3Parent.AttentionItems.Any(a => a.Kind == AttentionKind.Limited && a.LabelKey == "ChildLimit"),
            "limitRecovery Positive 3: failed child + matching runId (no error row) => parent ChildLimit",
            $"blocked={p3Parent.HasBlockedAttention}, items={string.Join(",", p3Parent.AttentionItems.Select(a => $"{a.Kind}:{a.LabelKey}"))}");

        // Negative 1
        var n1Thread = LimitThread("pNeg1", "t_neg1");
        Assert(!n1Thread.HasBlockedAttention
               && n1Thread.AttentionItems.All(a => a.Kind != AttentionKind.Limited)
               && n1Thread.ExecutionState == ExecutionState.Working
               && n1Thread.Bucket == ProjectBucket.Working,
            "limitRecovery Negative 1: recovered running ord=2 ignores stale ord=1 limitRecovery",
            $"blocked={n1Thread.HasBlockedAttention}, exec={n1Thread.ExecutionState}, bucket={n1Thread.Bucket}");

        // Negative 2 (plain Standby + [待确认])
        var n2Plain = LimitThread("pNeg2Plain", "t_neg2_plain");
        var n2Confirm = LimitThread("pNeg2Confirm", "t_neg2_confirm");
        Assert(!n2Plain.HasAttention && !n2Plain.HasBlockedAttention && n2Plain.Bucket == ProjectBucket.Standby
               && !n2Confirm.HasBlockedAttention && n2Confirm.PrimaryAttention?.Kind == AttentionKind.PendingConfirm
               && n2Confirm.Bucket == ProjectBucket.Attention,
            "limitRecovery Negative 2: recovered completed Standby & [待确认] threads are never Limited/Blocked",
            $"plain={n2Plain.HasAttention}/{n2Plain.Bucket}, confirm={n2Confirm.PrimaryAttention?.Kind}/{n2Confirm.HasBlockedAttention}");

        // Negative 3 (subagent inherited parent stale limitRecovery)
        var n3Proj = LimitProj("pNeg3");
        var n3Parent = LimitThread("pNeg3", "t_neg3_parent");
        Assert(!n3Parent.HasBlockedAttention
               && n3Parent.AttentionItems.All(a => a.Kind != AttentionKind.Limited && a.LabelKey != "ChildLimit")
               && n3Parent.ExecutionState == ExecutionState.Working
               && n3Parent.Bucket == ProjectBucket.Working
               && n3Proj.VisibleThreads.Count == 1
               && n3Parent.ActiveSubagents.Count == 1
               && n3Parent.ActiveSubagents[0].ChildThreadId == "t_neg3_child",
            "limitRecovery Negative 3: running child with inherited parent stale limitRecovery triggers no Limited/ChildLimit/Blocked",
            $"blocked={n3Parent.HasBlockedAttention}, exec={n3Parent.ExecutionState}, subs={n3Parent.ActiveSubagents.Count}");

        // Negative 4 (root provider_error, root interrupted, child provider_error with stale limitRecovery)
        var n4Fail = LimitThread("pNeg4RootFail", "t_neg4_fail");
        var n4Int = LimitThread("pNeg4RootInt", "t_neg4_int");
        var n4Parent = LimitThread("pNeg4ChildFail", "t_neg4_parent");
        Assert(n4Fail.HasBlockedAttention && n4Fail.PrimaryAttention?.Kind == AttentionKind.Failed
               && n4Fail.AttentionItems.All(a => a.Kind != AttentionKind.Limited),
            "limitRecovery Negative 4a: later provider_error with stale limitRecovery => Failed (not Limited)",
            $"kind={n4Fail.PrimaryAttention?.Kind}");
        Assert(n4Int.HasBlockedAttention && n4Int.PrimaryAttention?.Kind == AttentionKind.Failed
               && n4Int.PrimaryAttention?.LabelKey == "Interrupted"
               && n4Int.AttentionItems.All(a => a.Kind != AttentionKind.Limited),
            "limitRecovery Negative 4b: later interrupted run with stale limitRecovery => Failed/Interrupted (not Limited)",
            $"kind={n4Int.PrimaryAttention?.Kind}, label={n4Int.PrimaryAttention?.LabelKey}");
        Assert(n4Parent.HasBlockedAttention
               && n4Parent.AttentionItems.Any(a => a.Kind == AttentionKind.ChildFailed)
               && n4Parent.AttentionItems.All(a => a.Kind != AttentionKind.Limited && a.LabelKey != "ChildLimit"),
            "limitRecovery Negative 4c: child provider_error with inherited stale limitRecovery => ChildFailed (not Limited/ChildLimit)",
            $"items={string.Join(",", n4Parent.AttentionItems.Select(a => $"{a.Kind}:{a.LabelKey}"))}");

        // Negative 5 (idle thread with no runs + legacy limitRecovery: {})
        var n5Thread = LimitThread("pNeg5", "t_neg5");
        Assert(!n5Thread.HasBlockedAttention && !n5Thread.HasAttention
               && n5Thread.ExecutionState == ExecutionState.Stopped
               && n5Thread.Bucket == ProjectBucket.Standby,
            "limitRecovery Negative 5: idle thread with no runs + legacy limitRecovery:{} => Standby (not Limited)",
            $"blocked={n5Thread.HasBlockedAttention}, att={n5Thread.HasAttention}, bucket={n5Thread.Bucket}");

        // R1 Counterexample A: root legacy {} & whitespace runId + current failed provider_error
        var r1RootEmpty = LimitThread("pR1LegacyRootEmpty", "t_r1_root_empty");
        var r1RootWs = LimitThread("pR1LegacyRootWs", "t_r1_root_ws");
        Assert(r1RootEmpty.HasBlockedAttention && r1RootEmpty.PrimaryAttention?.Kind == AttentionKind.Failed
               && r1RootEmpty.AttentionItems.All(a => a.Kind != AttentionKind.Limited)
               && r1RootWs.HasBlockedAttention && r1RootWs.PrimaryAttention?.Kind == AttentionKind.Failed
               && r1RootWs.AttentionItems.All(a => a.Kind != AttentionKind.Limited),
            "limitRecovery R1-A: legacy {}/whitespace runId + current provider_error => Failed (not Limited)",
            $"empty={r1RootEmpty.PrimaryAttention?.Kind}, ws={r1RootWs.PrimaryAttention?.Kind}");

        // R1 Counterexample B: mounted child legacy {} & whitespace runId + current failed provider_error
        var r1ParentEmpty = LimitThread("pR1LegacyChildEmpty", "t_r1_cp_empty");
        var r1ParentWs = LimitThread("pR1LegacyChildWs", "t_r1_cp_ws");
        Assert(r1ParentEmpty.HasBlockedAttention
               && r1ParentEmpty.AttentionItems.Any(a => a.Kind == AttentionKind.ChildFailed)
               && r1ParentEmpty.AttentionItems.All(a => a.Kind != AttentionKind.Limited && a.LabelKey != "ChildLimit")
               && r1ParentWs.HasBlockedAttention
               && r1ParentWs.AttentionItems.Any(a => a.Kind == AttentionKind.ChildFailed)
               && r1ParentWs.AttentionItems.All(a => a.Kind != AttentionKind.Limited && a.LabelKey != "ChildLimit"),
            "limitRecovery R1-B: child legacy {}/whitespace runId + current provider_error => ChildFailed (not Limited/ChildLimit)",
            $"empty={string.Join(",", r1ParentEmpty.AttentionItems.Select(a => $"{a.Kind}:{a.LabelKey}"))}, ws={string.Join(",", r1ParentWs.AttentionItems.Select(a => $"{a.Kind}:{a.LabelKey}"))}");

        // R1 Counterexample C: root legacy {} + current interrupted run (no error row)
        var r1RootInt = LimitThread("pR1LegacyInt", "t_r1_root_int");
        Assert(r1RootInt.HasBlockedAttention && r1RootInt.PrimaryAttention?.Kind == AttentionKind.Failed
               && r1RootInt.PrimaryAttention?.LabelKey == "Interrupted"
               && r1RootInt.AttentionItems.All(a => a.Kind != AttentionKind.Limited),
            "limitRecovery R1-C: root legacy {} + current interrupted (no error row) => Failed/Interrupted (not Limited)",
            $"kind={r1RootInt.PrimaryAttention?.Kind}, label={r1RootInt.PrimaryAttention?.LabelKey}");

        // Hardened Sync v2 projection + JSON roundtrip + SnapshotAggregator.Merge verification
        MonitorSnapshot RoundtripAndMerge(MonitorSnapshot slice, string name)
        {
            var projected = Protocol.Validate(SnapshotProjection.Project(slice, name));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(projected, Protocol.Json);
            var decoded = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes));
            var page = Protocol.Validate(new HubPage(2, baseNow, 30, [new ReceivedSnapshot(baseNow, 1, decoded)]));
            return SnapshotAggregator.Merge(
                null,
                new RemoteView(page, TimeProvider.System.GetTimestamp()),
                new MonitorSettings { WorkCharterModeEnabled = false, UiLanguage = "zh-CN" },
                TimeProvider.System);
        }

        bool HasExactIds(MonitorSnapshot snap, string[] expectedProjects, string[] expectedThreads)
        {
            var actualProjects = snap.Projects.Select(p => p.ProjectId).ToHashSet(StringComparer.Ordinal);
            var actualThreads = snap.Projects.SelectMany(p => p.VisibleThreads).Select(t => t.ThreadId).ToHashSet(StringComparer.Ordinal);
            return actualProjects.SetEquals(expectedProjects) && actualThreads.SetEquals(expectedThreads);
        }

        var activeExpectedProjects = new[] { "pPos1", "pPos2", "pPos3" };
        var activeExpectedThreads = new[] { "t_pos1", "t_pos2", "t_pos2_ws", "t_pos3_parent" };
        var activeOnlySnap = limitSnap with
        {
            Projects = limitSnap.Projects.Where(p => activeExpectedProjects.Contains(p.ProjectId)).ToList()
        };
        var mergedActive = RoundtripAndMerge(activeOnlySnap, "LimitActive");
        Assert(HasExactIds(mergedActive, activeExpectedProjects, activeExpectedThreads)
               && mergedActive.Summary.BlockedCount == 4
               && mergedActive.Projects.SelectMany(p => p.VisibleThreads).All(t =>
                   t.HasBlockedAttention && t.AttentionItems.Any(a => a.Kind == AttentionKind.Limited && a.Severity == AttentionSeverity.Blocked)),
            "limitRecovery Sync v2 roundtrip+merge: active-limited snapshot has exact IDs, BlockedCount=4, and Limited/Blocked on every thread",
            $"projects={mergedActive.Projects.Count}, blocked={mergedActive.Summary.BlockedCount}");

        var recoveredExpectedProjects = new[] { "pNeg1", "pNeg2Plain", "pNeg2Confirm", "pNeg3", "pNeg5" };
        var recoveredExpectedThreads = new[] { "t_neg1", "t_neg2_plain", "t_neg2_confirm", "t_neg3_parent", "t_neg5" };
        var recoveredOnlySnap = limitSnap with
        {
            Projects = limitSnap.Projects.Where(p => recoveredExpectedProjects.Contains(p.ProjectId)).ToList()
        };
        var mergedRecovered = RoundtripAndMerge(recoveredOnlySnap, "LimitRecovered");
        Assert(HasExactIds(mergedRecovered, recoveredExpectedProjects, recoveredExpectedThreads)
               && mergedRecovered.Summary.BlockedCount == 0
               && mergedRecovered.Projects.SelectMany(p => p.VisibleThreads).All(t =>
                   t.AttentionItems.All(a => a.Kind != AttentionKind.Limited && a.Severity != AttentionSeverity.Blocked))
               && mergedRecovered.Projects.Single(p => p.ProjectId == "pNeg2Confirm").VisibleThreads.Single()
                   .AttentionItems.Any(a => a.Kind == AttentionKind.PendingConfirm && a.Severity == AttentionSeverity.NeedsAction),
            "limitRecovery Sync v2 roundtrip+merge: recovered snapshot has exact IDs, BlockedCount=0, zero Limited, and preserves PendingConfirm",
            $"projects={mergedRecovered.Projects.Count}, blocked={mergedRecovered.Summary.BlockedCount}");

        var legacyExpectedProjects = new[] { "pR1LegacyRootEmpty", "pR1LegacyRootWs", "pR1LegacyChildEmpty", "pR1LegacyChildWs", "pR1LegacyInt" };
        var legacyExpectedThreads = new[] { "t_r1_root_empty", "t_r1_root_ws", "t_r1_cp_empty", "t_r1_cp_ws", "t_r1_root_int" };
        var legacyOverrideSnap = limitSnap with
        {
            Projects = limitSnap.Projects.Where(p => legacyExpectedProjects.Contains(p.ProjectId)).ToList()
        };
        var mergedLegacy = RoundtripAndMerge(legacyOverrideSnap, "LimitLegacy");
        var legacyRootIds = new[] { "t_r1_root_empty", "t_r1_root_ws", "t_r1_root_int" };
        var legacyChildParentIds = new[] { "t_r1_cp_empty", "t_r1_cp_ws" };
        var mergedLegacyThreads = mergedLegacy.Projects.SelectMany(p => p.VisibleThreads).ToList();
        Assert(HasExactIds(mergedLegacy, legacyExpectedProjects, legacyExpectedThreads)
               && mergedLegacy.Summary.BlockedCount == 5
               && mergedLegacyThreads.All(t => t.AttentionItems.All(a => a.Kind != AttentionKind.Limited))
               && mergedLegacyThreads.Where(t => legacyRootIds.Contains(t.ThreadId))
                   .All(t => t.HasBlockedAttention && t.AttentionItems.Any(a => a.Kind == AttentionKind.Failed))
               && mergedLegacyThreads.Where(t => legacyChildParentIds.Contains(t.ThreadId))
                   .All(t => t.HasBlockedAttention && t.AttentionItems.Any(a => a.Kind == AttentionKind.ChildFailed)),
            "limitRecovery Sync v2 roundtrip+merge: legacy-override snapshot has exact IDs, BlockedCount=5, Failed/ChildFailed, and zero Limited",
            $"projects={mergedLegacy.Projects.Count}, blocked={mergedLegacy.Summary.BlockedCount}");
    }
    finally
    {
        try { Directory.Delete(tmpLimitDir, true); } catch { }
    }
}

if (!liveDb) IsolatedHudHost.VerifyAccess((ok,name) => Assert(ok,name));
Console.WriteLine($"\n=== RESULT: {passed} passed, {failed} failed ===");
return failed > 0 ? 1 : 0;
