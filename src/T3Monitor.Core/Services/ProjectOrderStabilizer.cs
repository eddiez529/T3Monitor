using T3Monitor.Models;

namespace T3Monitor.Services;

public readonly record struct ProjectKey(string EnvironmentId, string ProjectId);
public sealed record ProjectOrderState(bool Initialized, IReadOnlyList<ProjectKey> StableOrder);

/// <summary>
/// Pure, deterministic in-memory project order stabilizer.
/// Keeps non-Attention (Working &amp; Standby) projects in a completely stable order during runtime
/// so frequent UpdatedAt ticks or Working&lt;-&gt;Standby transitions never cause cards to jump.
/// Only projects entering/updating ProjectBucket.Attention (Blocked / NeedsAction) are promoted to the top.
/// </summary>
public sealed class ProjectOrderStabilizer
{
    private bool _initialized;
    private readonly List<ProjectKey> _stableOrder = new();

    public ProjectOrderState CaptureState() =>
        new(_initialized, _stableOrder.ToArray());

    public void RestoreState(ProjectOrderState state)
    {
        _initialized = state.Initialized;
        _stableOrder.Clear();
        _stableOrder.AddRange(state.StableOrder);
    }

    public MonitorSnapshot Apply(MonitorSnapshot raw, bool blockedAlwaysAboveNeedsAction)
    {
        ProjectKey Key(ProjectItem p) => new(p.Source?.Id ?? raw.EnvironmentId, p.ProjectId);
        if (raw.Projects.Count == 0)
            return raw;

        if (!_initialized)
        {
            _initialized = true;
            foreach (var p in raw.Projects)
            {
                if (!_stableOrder.Contains(Key(p)))
                {
                    _stableOrder.Add(Key(p));
                }
            }
        }
        else
        {
            var known = new HashSet<ProjectKey>(_stableOrder);
            foreach (var p in raw.Projects)
            {
                if (known.Add(Key(p)))
                {
                    _stableOrder.Add(Key(p));
                }
            }
        }

        var indexById = new Dictionary<ProjectKey, int>(_stableOrder.Count);
        for (int i = 0; i < _stableOrder.Count; i++)
        {
            indexById[_stableOrder[i]] = i;
        }

        var attentionProjects = raw.Projects
            .Where(p => p.Bucket == ProjectBucket.Attention)
            .OrderBy(p => blockedAlwaysAboveNeedsAction && !p.HasBlockedAttention ? 1 : 0)
            .ThenByDescending(p => p.PriorityTimestamp)
            .ThenBy(p => indexById.TryGetValue(Key(p), out var idx) ? idx : int.MaxValue)
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var activeAttentionIds = new HashSet<ProjectKey>(
            attentionProjects.Select(p => Key(p)));

        // Promote active Attention projects to the front of _stableOrder while preserving the exact
        // relative order of ALL non-Attention projects (both Working and Standby).
        if (attentionProjects.Count > 0)
        {
            var nextStable = new List<ProjectKey>(_stableOrder.Count);
            foreach (var p in attentionProjects)
            {
                nextStable.Add(Key(p));
            }
            foreach (var pid in _stableOrder)
            {
                if (!activeAttentionIds.Contains(pid))
                {
                    nextStable.Add(pid);
                }
            }

            _stableOrder.Clear();
            _stableOrder.AddRange(nextStable);

            indexById.Clear();
            for (int i = 0; i < _stableOrder.Count; i++)
            {
                indexById[_stableOrder[i]] = i;
            }
        }

        var nonAttentionProjects = raw.Projects
            .Where(p => p.Bucket != ProjectBucket.Attention)
            .OrderBy(p => p.Source?.Offline == true)
            .ThenBy(p => indexById.TryGetValue(Key(p), out var idx) ? idx : int.MaxValue)
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ordered = new List<ProjectItem>(raw.Projects.Count);
        ordered.AddRange(attentionProjects);
        ordered.AddRange(nonAttentionProjects);

        return raw with { Projects = ordered };
    }

    public void Reset()
    {
        _initialized = false;
        _stableOrder.Clear();
    }
}
