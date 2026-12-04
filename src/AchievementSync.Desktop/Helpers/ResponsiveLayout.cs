using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WpfPanel = System.Windows.Controls.Panel;
using WpfSize = System.Windows.Size;

namespace AchievementSync.Desktop.Helpers;

/// <summary>
/// Presentation-only layout helpers used by the responsive MainWindow.
/// Nothing in this file touches view-models, services, settings or business logic.
/// </summary>
/// <remarks>
/// <see cref="FluidWrapPanel"/> lays children out in equal-width columns. The number of columns is derived from the
/// space that is actually available: as many columns as fit at <see cref="MinItemWidth"/>, and the items are then
/// stretched so every row fills the full width. That removes the ragged right edge a plain WrapPanel leaves behind and
/// scales cleanly from a small laptop window up to an ultrawide monitor, without ever needing a horizontal scrollbar.
/// </remarks>
public sealed class FluidWrapPanel : WpfPanel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(
        nameof(MinItemWidth), typeof(double), typeof(FluidWrapPanel),
        new FrameworkPropertyMetadata(240d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty MaxItemWidthProperty = DependencyProperty.Register(
        nameof(MaxItemWidth), typeof(double), typeof(FluidWrapPanel),
        new FrameworkPropertyMetadata(double.PositiveInfinity, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing), typeof(double), typeof(FluidWrapPanel),
        new FrameworkPropertyMetadata(16d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing), typeof(double), typeof(FluidWrapPanel),
        new FrameworkPropertyMetadata(16d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty LimitColumnsToItemCountProperty = DependencyProperty.Register(
        nameof(LimitColumnsToItemCount), typeof(bool), typeof(FluidWrapPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>Smallest width an item may have before the panel drops to fewer columns.</summary>
    public double MinItemWidth
    {
        get => (double)GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    /// <summary>Largest width an item may stretch to (default: unlimited).</summary>
    public double MaxItemWidth
    {
        get => (double)GetValue(MaxItemWidthProperty);
        set => SetValue(MaxItemWidthProperty, value);
    }

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    /// <summary>
    /// When true the panel never creates more columns than it has items, so a short row of summary cards
    /// grows to fill the whole width instead of leaving empty columns on a wide monitor.
    /// </summary>
    public bool LimitColumnsToItemCount
    {
        get => (bool)GetValue(LimitColumnsToItemCountProperty);
        set => SetValue(LimitColumnsToItemCountProperty, value);
    }

    private List<UIElement> GetVisibleChildren()
    {
        var visible = new List<UIElement>(InternalChildren.Count);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Collapsed)
                visible.Add(child);
        }

        return visible;
    }

    private (int Columns, double ItemWidth) Resolve(double availableWidth, int itemCount)
    {
        var min = Math.Max(1d, MinItemWidth);
        var max = Math.Max(min, MaxItemWidth);
        var gap = Math.Max(0d, HorizontalSpacing);

        if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth))
            return (Math.Max(1, itemCount), min);

        var columns = Math.Max(1, (int)Math.Floor((availableWidth + gap) / (min + gap)));
        if (LimitColumnsToItemCount && itemCount > 0)
            columns = Math.Min(columns, itemCount);

        var width = (availableWidth - gap * (columns - 1)) / columns;
        width = Math.Min(Math.Max(width, 1d), max);
        return (columns, width);
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        var children = GetVisibleChildren();
        var (columns, itemWidth) = Resolve(availableSize.Width, children.Count);
        var hGap = Math.Max(0d, HorizontalSpacing);
        var vGap = Math.Max(0d, VerticalSpacing);

        double totalHeight = 0;
        var rows = 0;
        for (var start = 0; start < children.Count; start += columns)
        {
            var end = Math.Min(start + columns, children.Count);
            double rowHeight = 0;
            for (var i = start; i < end; i++)
            {
                children[i].Measure(new WpfSize(itemWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, children[i].DesiredSize.Height);
            }

            totalHeight += rowHeight;
            rows++;
        }

        if (rows > 1)
            totalHeight += vGap * (rows - 1);

        double width;
        if (double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width))
        {
            var used = Math.Max(1, Math.Min(columns, children.Count));
            width = used * itemWidth + hGap * (used - 1);
        }
        else
        {
            width = availableSize.Width;
        }

        return new WpfSize(width, totalHeight);
    }

    protected override WpfSize ArrangeOverride(WpfSize finalSize)
    {
        var children = GetVisibleChildren();
        var (columns, itemWidth) = Resolve(finalSize.Width, children.Count);
        var hGap = Math.Max(0d, HorizontalSpacing);
        var vGap = Math.Max(0d, VerticalSpacing);

        double y = 0;
        for (var start = 0; start < children.Count; start += columns)
        {
            var end = Math.Min(start + columns, children.Count);
            double rowHeight = 0;
            for (var i = start; i < end; i++)
                rowHeight = Math.Max(rowHeight, children[i].DesiredSize.Height);

            for (var i = start; i < end; i++)
                children[i].Arrange(new Rect((i - start) * (itemWidth + hGap), y, itemWidth, rowHeight));

            y += rowHeight + vGap;
        }

        return finalSize;
    }
}

/// <summary>
/// XAML "breakpoint" helper: returns <c>true</c> when the bound number (for example the window's ActualWidth) is below
/// the threshold passed as <c>ConverterParameter</c> (default 1100). Used by styles to switch between the full sidebar
/// and the compact icon rail, and to tighten page margins on small laptop windows.
/// </summary>
public sealed class ValueBelowConverter : IValueConverter
{
    private const double DefaultThreshold = 1100d;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double current || double.IsNaN(current) || current <= 0)
            return false;

        var threshold = DefaultThreshold;
        if (parameter is not null &&
            double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            threshold = parsed;
        }

        return current < threshold;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
