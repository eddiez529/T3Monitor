using T3Monitor.Models;
namespace T3Monitor.Services;

public static class RolePolicy
{
    private static readonly int[] DaysInMonth = [0, 31, 29, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];

    /// <summary>
    /// Deterministic role resolution priority:
    /// 1. Explicit user override by stable thread_id (settings.ThreadRoles — highest priority, supports A/O/D/R/Normal)
    /// 2. Database structural relationships (lineage subagent / enabled scheduled_task)
    /// 3. Strict space-delimited right-to-left closed title grammar (zero regex, no punctuation splitting):
    ///      &lt;non-empty project prefix without role tokens&gt; &lt;exact A|O|D|R|R-N&gt; &lt;valid 4-digit ASCII MMDD&gt;
    /// 4. Default: (ThreadRole.Normal, false) — always visible, never auto-hidden!
    /// </summary>
    public static (ThreadRole Role, bool IsConfirmed) ResolveRole(
        string threadId,
        string title,
        string? relationshipToParent,
        bool isScheduledTask,
        IReadOnlyDictionary<string, ThreadRole> confirmedThreadRoles, bool charter)
    {
        if (confirmedThreadRoles.TryGetValue(threadId, out var mapped))
            return (mapped, true);

        if (string.Equals(relationshipToParent, "subagent", StringComparison.OrdinalIgnoreCase))
            return (ThreadRole.Subagent, true);

        if (isScheduledTask)
            return (ThreadRole.Scheduled, true);

        var parsed = charter ? TryParseStructuredTitleRole(title) : null;
        if (parsed is not null)
            return (parsed.Value, true);

        return (ThreadRole.Normal, false);
    }

    /// <summary>
    /// Strict right-to-left space-only closed title grammar:
    /// - Trim(), split solely on ASCII space ' ' (RemoveEmptyEntries)
    /// - Require tokens.Length >= 3
    /// - tokens[^1] must be valid 4-digit ASCII calendar MMDD (0101..1231, allows 0229)
    /// - tokens[^2] must be exact uppercase A, O, D, R, or R-N (N = 1..9 ASCII digits without leading zero)
    /// - Prefix tokens[0..^2] must be non-empty and contain NO exact role token (A/O/D/R/R-N)
    /// </summary>
    public static ThreadRole? TryParseStructuredTitleRole(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var tokens = title.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3) return null;

        if (!IsValidMmddDate(tokens[^1])) return null;

        var role = TryParseExactRoleToken(tokens[^2]);
        if (role is null) return null;

        // Prefix project name tokens[0..^2] must NOT contain any standalone exact role token
        for (int i = 0; i < tokens.Length - 2; i++)
        {
            if (TryParseExactRoleToken(tokens[i]) is not null)
                return null;
        }

        return role.Value;
    }

    private static ThreadRole? TryParseExactRoleToken(string tok)
    {
        if (tok == "A") return ThreadRole.Architect;
        if (tok == "O") return ThreadRole.Orchestrator;
        if (tok == "D") return ThreadRole.Direct;
        if (tok == "R") return ThreadRole.Reviewer;

        // R-N where N is a positive ASCII integer with no leading zero (1..9 digits)
        if (tok.Length >= 3 && tok.Length <= 11 && tok[0] == 'R' && tok[1] == '-')
        {
            if (tok[2] is < '1' or > '9') return null;
            for (int i = 3; i < tok.Length; i++)
            {
                if (!char.IsAsciiDigit(tok[i])) return null;
            }
            return ThreadRole.Reviewer;
        }

        return null;
    }

    private static bool IsValidMmddDate(string tok)
    {
        if (tok.Length != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            if (!char.IsAsciiDigit(tok[i])) return false;
        }

        int month = (tok[0] - '0') * 10 + (tok[1] - '0');
        int day = (tok[2] - '0') * 10 + (tok[3] - '0');
        return month >= 1 && month <= 12 && day >= 1 && day <= DaysInMonth[month];
    }

}
