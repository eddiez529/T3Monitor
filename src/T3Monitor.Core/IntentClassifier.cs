using T3Monitor.Models;

namespace T3Monitor.Services;

public readonly record struct IntentResult(AttentionKind? Kind, string Reason);

public static class IntentClassifier
{
    public static IntentResult Evaluate(string? text, ThreadRole role, IReadOnlyDictionary<string,string[]>? tags = null)
    {
        if (role == ThreadRole.Reviewer) return new(null, "reviewer");

        // Scan the whole message. An opener arbitrarily far from the tag still applies.
        var remaining = text.AsSpan();
        ReadOnlySpan<char> last = default;
        char fence = default;
        int width = 0;
        while (!remaining.IsEmpty)
        {
            int end = remaining.IndexOfAny('\r', '\n');
            var line = end < 0 ? remaining : remaining[..end];
            remaining = end < 0 ? default : remaining[(end + 1)..];
            // CRLF contributes an extra empty line, which cannot change either state.
            var content = TrimTagLine(line);
            if (content.IsEmpty) continue;
            last = content;
            UpdateFence(line, ref fence, ref width);
        }

        if (last.IsEmpty) return new(null, "empty");
        if (width != 0) return new(null, "code_fence");
        if (last.Length >= 4 && last.StartsWith("**", StringComparison.Ordinal)
            && last.EndsWith("**", StringComparison.Ordinal))
            last = last[2..^2];

        if (tags != null)
            foreach (var (name, entries) in tags)
                foreach (var tag in entries)
                    if (last.SequenceEqual(tag) && Enum.TryParse<AttentionKind>(name, out var kind)
                        && Sync.DispositionPolicy.Smart(kind)) return new(kind, "custom");
        return last switch
        {
            "[待选方案]" or "【待选方案】" or "[NEEDS-CHOICE]" => new(AttentionKind.PendingChoice, "choice"),
            "[待确认]" or "【待确认】" or "[NEEDS-CONFIRM]" => new(AttentionKind.PendingConfirm, "confirm"),
            "[待你处理]" or "【待你处理】" or "[NEEDS-ACTION]" => new(AttentionKind.PendingAction, "action"),
            _ => new(null, "neutral")
        };
    }

    private static bool IsPadding(char ch) =>
        char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF';

    private static ReadOnlySpan<char> TrimTagLine(ReadOnlySpan<char> line)
    {
        while (!line.IsEmpty && IsPadding(line[0])) line = line[1..];
        while (!line.IsEmpty && IsPadding(line[^1])) line = line[..^1];
        return line;
    }

    private static void UpdateFence(ReadOnlySpan<char> line, ref char fence, ref int width)
    {
        // Use the original indentation. Quoted and list-prefixed fences are not top-level.
        int start = 0;
        while (start < line.Length && start < 3 && line[start] == ' ') start++;
        if (start == line.Length || line[start] is not ('~' or '`')) return;
        char marker = line[start];
        int end = start + 1;
        while (end < line.Length && line[end] == marker) end++;
        int count = end - start;
        if (count < 3) return;
        var suffix = line[end..];
        if (width != 0)
        {
            if (marker == fence && count >= width && suffix.Trim().IsEmpty) width = 0;
            return;
        }
        if (marker == '`' && suffix.Contains('`')) return;
        fence = marker;
        width = count;
    }
}
