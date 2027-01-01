namespace T3Monitor.Services;

public static class ModelAliases
{
    public static string FormatModelShort(string? modelRaw, string? provider, string? effortOrLevel = null, IReadOnlyDictionary<string,string>? aliases = null)
    {
        if (string.IsNullOrWhiteSpace(modelRaw))
            return string.IsNullOrWhiteSpace(provider) ? "?" : provider;

        var m = modelRaw.Trim();
        // Inspect the original before an abbreviation could hide a credential prefix.
        if (Sync.SnapshotProjection.Sensitive(m) || m.Any(char.IsControl)) return "[redacted]";
        var lower = m.ToLowerInvariant();
        string baseLabel;

        if (aliases != null && aliases.TryGetValue(m,out var custom)) baseLabel = custom;
        else if (lower.Contains("orchestrator-neon")) baseLabel = "Orch-Neon";
        else if (lower.Contains("orchestrator-carbon")) baseLabel = "Orch-Carbon";
        else if (lower.Contains("orchestrator")) baseLabel = "Orch";
        else if (lower.Contains("neon")) baseLabel = "Neon";
        else if (lower.Contains("carbon")) baseLabel = "Carbon";
        else if (lower.Contains("helium")) baseLabel = "Helium";
        else if (lower.Contains("hydrogen")) baseLabel = "Hydrogen";
        else if (lower.Contains("astra")) baseLabel = "Astra";
        else if (lower.Contains("opus-5-6")) baseLabel = "Opus 5.6";
        else if (lower.Contains("opus-5-5")) baseLabel = "Opus 5.5";
        else if (lower.Contains("opus")) baseLabel = "Opus";
        else if (lower.Contains("sonnet")) baseLabel = "Sonnet";
        else if (lower.Contains("deepseek")) baseLabel = "DeepSeek";
        else if (lower.Contains("claude")) baseLabel = "Claude";
        else if (lower.Contains("gemini")) baseLabel = "Gemini";
        else if (lower.Contains("gpt-4o")) baseLabel = "GPT-4o";
        else if (lower.Contains("gpt-5")) baseLabel = "GPT-5";
        else if (lower.Contains("qwen")) baseLabel = "Qwen";
        else if (lower.Contains("llama")) baseLabel = "Llama";
        else baseLabel = m.Length > 14 ? m[..(char.IsHighSurrogate(m[13]) ? 13 : 14)] : m;

        if (!string.IsNullOrWhiteSpace(effortOrLevel))
        {
            var shortLvl = effortOrLevel.Trim().ToLowerInvariant() switch
            {
                "xhigh" => "XH",
                "high" => "H",
                "max" => "Max",
                "medium" => "M",
                "low" => "L",
                "persistent" => "Persist",
                _ => ""
            };
            if (!string.IsNullOrEmpty(shortLvl) && !baseLabel.Contains(shortLvl, StringComparison.OrdinalIgnoreCase))
                return $"{baseLabel} {shortLvl}";
        }

        return baseLabel;
    }

}
