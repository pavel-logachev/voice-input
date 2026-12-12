using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace VoiceInput.App;

/// <summary>
/// Subpixel, VSync-clocked recording indicator driven by <see cref="CompositionTarget.Rendering"/>.
/// Avoids WPF Storyboard's 60 Hz cap and integer pixel snapping so expanding ripples stay silky smooth
/// on high-refresh displays (120/144/165 Hz).
/// </summary>
public sealed class RecordingPulseIndicator : FrameworkElement
{
    private const double CycleSeconds = 1.9;
    private const double CoreRadius = 4.2;
    private const double MaxRippleRadius = 11.2;

    private Color accent = Color.FromRgb(0xFF, 0x6F, 0x61);
    private bool highContrast;
    private bool active;
    private bool subscribed;
    private TimeSpan? startedAt;
    private double phase;

    public RecordingPulseIndicator()
    {
        IsHitTestVisible = false;
        // True subpixel anti-aliasing: pixel snapping turns a 7-DIP ripple into visible 1 px jumps.
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        ClipToBounds = false;
        IsVisibleChanged += (_, _) => UpdateSubscription();
        Loaded += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => StopRendering();
    }

    public void SetAppearance(Color color, bool isHighContrast)
    {
        accent = color;
        highContrast = isHighContrast;
        InvalidateVisual();
    }

    public void SetActive(bool recording)
    {
        active = recording;
        if (!recording)
        {
            phase = 0;
            startedAt = null;
        }

        UpdateSubscription();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(20, 20);

    private void UpdateSubscription()
    {
        if (!active || !IsVisible || !UiEnvironment.Animations)
        {
            StopRendering();
            return;
        }

        if (subscribed)
        {
            return;
        }

        startedAt = null;
        CompositionTarget.Rendering += OnRendering;
        subscribed = true;
    }

    private void StopRendering()
    {
        if (subscribed)
        {
            CompositionTarget.Rendering -= OnRendering;
        }

        subscribed = false;
        startedAt = null;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        startedAt ??= now;
        var elapsed = (now - startedAt.Value).TotalSeconds;
        if (elapsed < 0)
        {
            startedAt = now;
            elapsed = 0;
        }

        phase = (elapsed % CycleSeconds) / CycleSeconds;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);

        if (highContrast)
        {
            var solid = Theme.Brush(accent);
            var ringPen = new Pen(solid, 1.5);
            ringPen.Freeze();
            drawingContext.DrawEllipse(null, ringPen, center, 8.2, 8.2);
            drawingContext.DrawEllipse(solid, null, center, CoreRadius, CoreRadius);
            return;
        }

        if (active && UiEnvironment.Animations)
        {
            // Two staggered ripples give a continuous, calm outward pulse without sudden restarts.
            DrawRipple(drawingContext, center, phase);
            DrawRipple(drawingContext, center, (phase + 0.5) % 1.0);
        }
        else
        {
            // Static preview or reduced-motion mode: a clean soft ring around the tally dot.
            var staticRing = new Pen(Theme.Brush(Theme.WithAlpha(accent, 115)), 1.35);
            staticRing.Freeze();
            drawingContext.DrawEllipse(null, staticRing, center, 7.8, 7.8);
        }

        // Subtle soft halo behind the core dot.
        var breathe = active && UiEnvironment.Animations ? Math.Sin(phase * Math.PI * 2) : 0;
        var haloRadius = 6.6 + (0.5 * breathe);
        var haloAlpha = (byte)Math.Clamp(Math.Round(34 + (10 * breathe)), 0, 255);
        drawingContext.DrawEllipse(Theme.Brush(Theme.WithAlpha(accent, haloAlpha)), null, center, haloRadius, haloRadius);

        // Crisp core tally dot with gentle breathing scale.
        var dotRadius = CoreRadius + (0.28 * breathe);
        drawingContext.DrawEllipse(Theme.Brush(accent), null, center, dotRadius, dotRadius);
    }

    private void DrawRipple(DrawingContext drawingContext, Point center, double p)
    {
        // Smooth cubic-out travel from the core edge outward.
        var eased = 1.0 - Math.Pow(1.0 - p, 2.2);
        var radius = CoreRadius + ((MaxRippleRadius - CoreRadius) * eased);

        // Soft fade-in at birth (first 14 %) and smooth decay to zero at the outer edge.
        var fadeIn = Math.Clamp(p / 0.14, 0, 1);
        var fadeOut = Math.Pow(1.0 - p, 1.75);
        var alpha = (byte)Math.Clamp(Math.Round(165 * fadeIn * fadeOut), 0, 255);
        if (alpha == 0)
        {
            return;
        }

        var thickness = 1.45 - (0.75 * eased);
        var pen = new Pen(Theme.Brush(Theme.WithAlpha(accent, alpha)), thickness);
        pen.Freeze();
        drawingContext.DrawEllipse(null, pen, center, radius, radius);
    }
}
