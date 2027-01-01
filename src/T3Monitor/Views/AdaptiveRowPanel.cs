using System.Windows;
using System.Windows.Controls;
using Panel = System.Windows.Controls.Panel;
using Size = System.Windows.Size;
using TextBlock = System.Windows.Controls.TextBlock;

namespace T3Monitor.Views;

/// <summary>
/// A badge and title followed by metadata. The parent supplies the usable width,
/// after scrollbar, indentation and padding. Re-evaluate when any child's size changes.
/// </summary>
internal sealed class AdaptiveRowPanel : Panel
{
    private const double TitleReserve = 120;
    private const double ColumnGap = 8;
    private const double RowGap = 4;
    private readonly UIElement? _badge;
    private readonly TextBlock _title;
    private readonly bool _forceStacked;
    private readonly bool _wrapTitle;
    private readonly bool _rightAlign;
    private readonly int _firstItem;
    private double _measuredWidth;
    private double _badgeWidth;
    private double _titleWidth;
    private double _firstHeight;
    private bool _stacked;

    public AdaptiveRowPanel(UIElement? badge, TextBlock title, bool forceStacked,
        bool wrapTitle = false, bool rightAlign = false)
    {
        _badge = badge;
        _title = title;
        _forceStacked = forceStacked;
        _wrapTitle = wrapTitle;
        _rightAlign = rightAlign;
        if (badge != null) Children.Add(badge);
        Children.Add(title);
        _firstItem = Children.Count;
    }

    // DesiredSize includes margins. Round outward so fractional glyph widths
    // cannot consume the title reservation or crowd the next clock.
    private static double ItemWidth(UIElement item) => Math.Ceiling(item.DesiredSize.Width);

    protected override Size MeasureOverride(Size availableSize) => MeasureRow(availableSize.Width);

    private Size MeasureRow(double availableWidth)
    {
        var natural = new Size(double.PositiveInfinity, double.PositiveInfinity);
        _badge?.Measure(natural);
        _badgeWidth = _badge == null ? 0 : ItemWidth(_badge);
        double metadataWidth = 0, metadataHeight = 0;
        for (int i = _firstItem; i < InternalChildren.Count; i++)
        {
            var item = InternalChildren[i];
            item.Measure(natural);
            // A clock keeps its time on a separate, unbroken line. If the label
            // itself overflows, move its last word (usually the count) down.
            // Recheck on each measure because a tick can replace the text.
            if (item is TextBlock text && text.TextWrapping == TextWrapping.NoWrap)
            {
                while (ItemWidth(text) > availableWidth)
                {
                    int lineEnd = text.Text.IndexOf('\n');
                    if (lineEnd <= 0) break;
                    int split = text.Text.LastIndexOf(' ', lineEnd - 1);
                    if (split <= 0) break;
                    text.Text = text.Text[..split] + "\n" + text.Text[(split + 1)..];
                    text.Measure(natural);
                }
            }
            metadataWidth += ItemWidth(item);
            metadataHeight = Math.Max(metadataHeight, item.DesiredSize.Height);
        }

        if (double.IsPositiveInfinity(availableWidth))
        {
            _title.Measure(natural);
            availableWidth = _badgeWidth + Math.Max(TitleReserve, ItemWidth(_title)) + ColumnGap + metadataWidth;
        }
        _measuredWidth = Math.Floor(availableWidth);
        _stacked = _forceStacked || _badgeWidth + TitleReserve + ColumnGap + metadataWidth > _measuredWidth;
        _titleWidth = Math.Max(0, _measuredWidth - _badgeWidth - (_stacked ? 0 : ColumnGap + metadataWidth));
        bool wrap = _stacked || _wrapTitle;
        _title.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _title.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        _title.Measure(new Size(_titleWidth, double.PositiveInfinity));
        _firstHeight = Math.Max(_badge?.DesiredSize.Height ?? 0, _title.DesiredSize.Height);
        if (!_stacked)
        {
            _firstHeight = Math.Max(_firstHeight, metadataHeight);
            return new Size(_measuredWidth, _firstHeight);
        }

        // Bound each item, not just the row. A long model alias may itself
        // occupy multiple lines. Timer labels retain their explicit breaks.
        var bounded = new Size(_measuredWidth, double.PositiveInfinity);
        for (int i = _firstItem; i < InternalChildren.Count; i++)
            InternalChildren[i].Measure(bounded);
        return new Size(_measuredWidth, FlowItems(arrange: false));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Math.Floor(finalSize.Width) != _measuredWidth) MeasureRow(finalSize.Width);
        _badge?.Arrange(new Rect(0, 0, _badgeWidth, _firstHeight));
        _title.Arrange(new Rect(_badgeWidth, 0, _titleWidth, _firstHeight));
        FlowItems(arrange: true);
        return finalSize;
    }

    private double FlowItems(bool arrange)
    {
        double start = _stacked ? 0 : _badgeWidth + _titleWidth + ColumnGap;
        double y = _stacked && _firstHeight > 0 ? _firstHeight + RowGap : 0;
        int first = _firstItem;
        while (first < InternalChildren.Count)
        {
            double width = 0, height = _stacked ? 0 : _firstHeight;
            int end = first;
            while (end < InternalChildren.Count)
            {
                var item = InternalChildren[end];
                double next = width + ItemWidth(item);
                if (end > first && start + next > _measuredWidth) break;
                width = next;
                height = Math.Max(height, item.DesiredSize.Height);
                end++;
            }
            if (arrange)
            {
                double x = _rightAlign ? Math.Max(start, _measuredWidth - width) : start;
                for (int i = first; i < end; i++)
                {
                    var item = InternalChildren[i];
                    double slot = ItemWidth(item);
                    item.Arrange(new Rect(x, y, slot, height));
                    x += slot;
                }
            }
            y += height;
            first = end;
        }
        return Math.Max(y, _firstHeight);
    }
}
