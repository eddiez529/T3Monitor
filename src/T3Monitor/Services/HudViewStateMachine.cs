using T3Monitor.Models;

namespace T3Monitor.Services;

/// <summary>
/// Pure, deterministic 3-tier progressive HUD view state machine:
///   Slim (ultra-slim single-line banner)
///     --[HoverEnter]--> Peek (horizontal Top-N cards + prominent "查看详细" button)
///     --[OpenDetail]--> Detail (full vertical threads, subagents &amp; excerpts)
/// </summary>
public sealed class HudViewStateMachine
{
    public HudViewMode Mode { get; private set; } = HudViewMode.Slim;
    public bool IsPinned { get; private set; }

    /// <summary>
    /// Hovering over the Slim banner expands ONLY to Peek (never skips Peek directly to Detail).
    /// </summary>
    public bool OnHoverEnter(bool hoverAutoExpandEnabled)
    {
        if (!hoverAutoExpandEnabled) return false;
        if (Mode == HudViewMode.Slim)
        {
            Mode = HudViewMode.Peek;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Leaving the window collapses both Peek and Detail back to Slim unless pinned or blocked by popup/drag.
    /// </summary>
    public bool OnHoverLeave(bool isBlockedByPopupOrDrag)
    {
        if (IsPinned || isBlockedByPopupOrDrag) return false;
        if (Mode != HudViewMode.Slim)
        {
            Mode = HudViewMode.Slim;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Explicitly triggered by clicking the prominent "查看详细" button.
    /// </summary>
    public bool OpenDetail()
    {
        if (Mode == HudViewMode.Detail) return false;
        Mode = HudViewMode.Detail;
        return true;
    }

    /// <summary>
    /// Explicitly triggered by clicking "收起详细" in Detail mode to step back to Peek.
    /// </summary>
    public bool CollapseDetail()
    {
        if (Mode != HudViewMode.Detail) return false;
        Mode = HudViewMode.Peek;
        return true;
    }

    /// <summary>
    /// Pin button toggle:
    /// - Slim -> enables pin and expands to Peek.
    /// - Peek/Detail -> enables pin at the current tier (user can still click OpenDetail while pinned in Peek).
    /// - Unpinning while pointer is outside collapses back to Slim.
    /// </summary>
    public bool TogglePin(bool isMouseOver)
    {
        IsPinned = !IsPinned;
        if (IsPinned)
        {
            if (Mode == HudViewMode.Slim)
            {
                Mode = HudViewMode.Peek;
                return true;
            }
            return false;
        }

        if (!isMouseOver && Mode != HudViewMode.Slim)
        {
            Mode = HudViewMode.Slim;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Click fallback on header bar when HoverAutoExpand is disabled: toggles Slim &lt;-&gt; Peek.
    /// </summary>
    public bool ToggleSlimPeekByClick()
    {
        if (Mode == HudViewMode.Slim)
        {
            Mode = HudViewMode.Peek;
            return true;
        }
        if (Mode == HudViewMode.Peek)
        {
            Mode = HudViewMode.Slim;
            return true;
        }
        return false;
    }
}
