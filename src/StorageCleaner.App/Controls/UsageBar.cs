using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace StorageCleaner.App.Controls;

/// <summary>A rounded horizontal bar showing a 0–1 fraction. Used for drive usage and size shares.</summary>
public sealed partial class UsageBar : Grid
{
    private readonly Border _fill;

    public UsageBar()
    {
        _fill = new Border { HorizontalAlignment = HorizontalAlignment.Left };
        Children.Add(_fill);
        Height = 8;
        SizeChanged += (_, _) => UpdateFill();
        Loaded += (_, _) => ApplyBrushes();
    }

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(UsageBar), new PropertyMetadata(0.0, (d, _) => ((UsageBar)d).UpdateFill()));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(UsageBar), new PropertyMetadata(null, (d, _) => ((UsageBar)d).ApplyBrushes()));

    public static readonly DependencyProperty IsWarningProperty = DependencyProperty.Register(
        nameof(IsWarning), typeof(bool), typeof(UsageBar), new PropertyMetadata(false, (d, _) => ((UsageBar)d).ApplyBrushes()));

    /// <summary>Fraction between 0 and 1.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Brush? FillBrush
    {
        get => (Brush?)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    /// <summary>Uses the critical (red) colour, e.g. for a nearly full drive.</summary>
    public bool IsWarning
    {
        get => (bool)GetValue(IsWarningProperty);
        set => SetValue(IsWarningProperty, value);
    }

    private void ApplyBrushes()
    {
        var radius = new CornerRadius(Height / 2);
        CornerRadius = radius;
        _fill.CornerRadius = radius;
        Background ??= (Brush)Application.Current.Resources["ControlStrongFillColorDisabledBrush"];
        _fill.Background = IsWarning
            ? (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
            : FillBrush ?? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
    }

    private void UpdateFill()
    {
        double v = double.IsNaN(Value) ? 0 : Math.Clamp(Value, 0, 1);
        double w = ActualWidth * v;
        _fill.Width = v > 0 ? Math.Max(w, Math.Min(Height, ActualWidth)) : 0;
    }
}
