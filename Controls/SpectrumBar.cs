using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using WpfControl = System.Windows.Controls.Control;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace SoundDock.Controls;

/// <summary>
/// Segmented spectrum display. Heights follow measured audio bands; colour and
/// peak markers animate independently, with a bass-driven gradient behind them.
/// </summary>
public class SpectrumBar : WpfControl
{
    public const int Columns = 32;

    private const int Segments = 12;
    private const int PaletteSteps = 32;
    private const double DefaultHeight = 72;
    private const double BassGate = 0.48;
    private const double BassFull = 0.80;
    private const double PeakHoldSeconds = 0.10;
    private const double AttackSeconds = 0.035;
    private const double ReleaseSeconds = 0.20;
    private const double TopKnee = 0.78;

    private static readonly SolidColorBrush[,] ActiveBrushes = new SolidColorBrush[Columns, PaletteSteps + 1];
    private static readonly LinearGradientBrush[,] GlowBrushes = new LinearGradientBrush[Columns, 5];

    // Style switch for A/B comparison: false = variant A (clean background, no glow).
    private const bool GlowEnabled = true;
    private static readonly LinearGradientBrush[] TintBrushes = new LinearGradientBrush[5];

    // Static background is deliberately dark. Only the measured bass can light it.
    private static readonly LinearGradientBrush PanelBackground = FrozenGradient(
        new GradientStop(WpfColor.FromRgb(0x18, 0x17, 0x20), 0),
        new GradientStop(WpfColor.FromRgb(0x1E, 0x1A, 0x27), 1));

    private readonly double[] _levels = new double[Columns];
    private readonly double[] _peaks = new double[Columns];
    private readonly double[] _peakHold = new double[Columns];
    private long _lastFrameTimestamp;
    private double _rawBass;
    private double _bassEnvelope;
    private double _bassBaseline;
    private double _bassPulse;
    private double _wavePhase;

    static SpectrumBar()
    {
        for (int column = 0; column < Columns; column++)
        {
            // Centre: yellow-green; outward: orange, red, magenta and violet.
            double fromCentre = Math.Abs(2 * (column + 0.5) / Columns - 1);
            double hue = (70 - 145 * fromCentre + 360) % 360;
            WpfColor led = Hsv(hue, 0.85, 1);

            for (int step = 0; step <= PaletteSteps; step++)
            {
                double energy = step / (double)PaletteSteps;
                // Narrow value range keeps filled cells at a uniform LED brightness.
                ActiveBrushes[column, step] = FrozenSolid(Hsv(hue, 0.85, 0.58 + 0.34 * energy));
            }

            // Single soft glow layer per column: it starts fully transparent exactly at
            // the lit top edge, peaks mid-column, halves in the bottom quarter and fades
            // to zero at the panel floor, so the wave crest is made of segments only and
            // columns never merge into a solid bar.
            WpfColor glow = Hsv(hue, 0.80, 1);
            for (int level = 0; level < GlowBrushes.GetLength(1); level++)
            {
                double alpha = 0.10 + 0.08 * (level / 4.0); // 10..18 % peak glow
                GlowBrushes[column, level] = FrozenGradient(
                    new GradientStop(WpfColor.FromArgb(0, glow.R, glow.G, glow.B), 0),
                    new GradientStop(WpfColor.FromArgb(ByteFrom(255 * alpha * 0.85), glow.R, glow.G, glow.B), 0.22),
                    new GradientStop(WpfColor.FromArgb(ByteFrom(255 * alpha), glow.R, glow.G, glow.B), 0.52),
                    new GradientStop(WpfColor.FromArgb(ByteFrom(255 * alpha * 0.6), glow.R, glow.G, glow.B), 0.75),
                    new GradientStop(WpfColor.FromArgb(0, glow.R, glow.G, glow.B), 1));
            }
        }

        // Soft colour tint behind the columns: one gradient, fading towards the top.
        for (int level = 0; level < TintBrushes.Length; level++)
        {
            double alpha = 0.05 + 0.11 * (level / 4.0);
            TintBrushes[level] = FrozenGradient(
                new GradientStop(WpfColor.FromArgb(0, 0x8A, 0x5C, 0xE8), 0),
                new GradientStop(WpfColor.FromArgb(ByteFrom(255 * alpha), 0x8A, 0x5C, 0xE8), 1));
        }
    }

    public SpectrumBar()
    {
        Height = DefaultHeight;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    /// <summary>Absolute bass energy before any visual scaling, in the range [0, 1].</summary>
    public void SetRawBass(float rawBass) => _rawBass = ClampLevel(rawBass);

    /// <summary>Discard visual history when the monitor is hidden or explicitly stopped.</summary>
    public void Reset()
    {
        Array.Clear(_levels);
        Array.Clear(_peaks);
        Array.Clear(_peakHold);
        _lastFrameTimestamp = 0;
        _rawBass = _bassEnvelope = _bassBaseline = _bassPulse = _wavePhase = 0;
        InvalidateVisual();
    }

    /// <summary>Measured band levels, [0, 1], ordered from bass to treble. Call on the UI thread.</summary>
    public void SetLevels(ReadOnlySpan<float> levels)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = _lastFrameTimestamp == 0
            ? 1.0 / 30
            : Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds;
        _lastFrameTimestamp = now;
        dt = Math.Clamp(dt, 0, 0.25);

        double maxLevel = 0;
        for (int i = 0; i < Columns; i++)
        {
            double target = i < levels.Length ? ClampLevel(levels[i]) : 0;
            // Time-based damping: quick rise, slow fall, independent of frame rate.
            _levels[i] = Approach(_levels[i], target, dt, AttackSeconds, ReleaseSeconds);
            // Soft knee above 78 % keeps saturated columns from slamming into the top.
            if (_levels[i] > TopKnee)
                _levels[i] = TopKnee + (1 - TopKnee) * (1 - Math.Exp(-(_levels[i] - TopKnee) / (1 - TopKnee)));
            if (target == 0 && _levels[i] < 0.003)
                _levels[i] = 0;

            if (_levels[i] >= _peaks[i])
            {
                _peaks[i] = _levels[i];
                _peakHold[i] = PeakHoldSeconds;
            }
            else
            {
                _peakHold[i] = Math.Max(0, _peakHold[i] - dt);
                if (_peakHold[i] == 0)
                    _peaks[i] = Math.Max(_levels[i], _peaks[i] - dt * 2.7);
            }

            maxLevel = Math.Max(maxLevel, _levels[i]);
        }

        // Real bass drives both the sustained envelope and the faster attack pulse.
        // Full visual brightness is reached before digital full scale; quiet notes
        // below the gate remain dark and never trigger the glow.
        double bassTarget = Math.Clamp((_rawBass - BassGate) / (BassFull - BassGate), 0, 1);
        bassTarget = bassTarget * bassTarget * (3 - 2 * bassTarget);
        double transient = Math.Clamp((bassTarget - _bassBaseline) * 1.8, 0, 1);
        _bassBaseline = Approach(_bassBaseline, bassTarget, dt, 0.28, 0.45);
        _bassPulse = Math.Max(transient, _bassPulse * Math.Exp(-dt / 0.16));
        _bassEnvelope = Approach(_bassEnvelope, bassTarget, dt, 0.045, 0.18);

        if (bassTarget == 0 && _bassEnvelope < 0.004)
            _bassEnvelope = 0;
        if (_bassPulse < 0.004)
            _bassPulse = 0;

        // A travelling brightness wave remains visible on saturated columns.
        // Its speed and depth depend on actual audio energy; it changes no heights.
        if (maxLevel > 0.005)
            _wavePhase = (_wavePhase + dt * (3.0 + 2.8 * maxLevel + 4.0 * _bassPulse)) % Math.Tau;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return;

        double corner = Math.Min(6, Math.Min(width, height) / 2);
        var bounds = new Rect(0, 0, width, height);
        var clip = new RectangleGeometry(bounds, corner, corner);
        dc.PushClip(clip);

        dc.DrawRectangle(PanelBackground, null, bounds);

        // Breathing room: a few pixels of air on the left, right and bottom edges.
        double padX = 6;
        double padTop = Math.Min(4.5, Math.Max(3.5, height * 0.06));
        double padBottom = 6;
        double pitchX = (width - 2 * padX) / Columns;
        double pitchY = (height - padTop - padBottom) / Segments;
        double gapX = Math.Min(2.4, pitchX * 0.26);
        double gapY = Math.Min(1.7, pitchY * 0.31);
        double cellWidth = pitchX - gapX;
        double cellHeight = pitchY - gapY;
        double rounding = Math.Min(1.4, Math.Min(cellWidth, cellHeight) / 2);
        double bottom = height - padBottom;

        // Layer 1: soft colour tint behind the columns, one gradient fading upward.
        double tintLevel = _bassEnvelope * 0.6 + _bassPulse * 0.4;
        if (tintLevel > 0.01)
        {
            int tintIndex = (int)Math.Round(tintLevel * (TintBrushes.Length - 1));
            dc.DrawRectangle(TintBrushes[tintIndex], null, bounds);
        }

        // Layer 2: single soft glow per column, drawn under the segments. The glow
        // starts fully transparent exactly at the lit top edge and never rises above
        // it, so the wave crest is made of segments only and no rectangle edge is
        // distinguishable inside the glow.
        for (int column = 0; GlowEnabled && column < Columns; column++)
        {
            double level = _levels[column];
            if (level < 0.02)
                continue;
            double x = padX + column * pitchX + gapX / 2;
            double glowHeight = level * Segments * pitchY;
            int glowIndex = (int)Math.Round(Math.Clamp(level * 1.25, 0, 1) * (GlowBrushes.GetLength(1) - 1));
            // Quiet columns fade their glow with the signal, like the bottom cells.
            double glowFade = Math.Min(1.0, level / 0.10);
            glowFade = glowFade * glowFade * (3 - 2 * glowFade);
            var glowRect = new Rect(x - gapX * 0.5, bottom - glowHeight, cellWidth + gapX, glowHeight);
            if (glowFade < 1)
            {
                dc.PushOpacity(glowFade);
                dc.DrawRectangle(GlowBrushes[column, glowIndex], null, glowRect);
                dc.Pop();
            }
            else
                dc.DrawRectangle(GlowBrushes[column, glowIndex], null, glowRect);
        }

        // Layer 3: the active LED segments. Empty cells are not drawn at all.
        for (int column = 0; column < Columns; column++)
        {
            double x = padX + column * pitchX + gapX / 2;
            double level = _levels[column];
            double litCount = level * Segments;
            double waveDepth = 0.10 + 0.24 * level + 0.08 * _bassPulse;
            // Hold the peak as a dim LED in the same grid and colour as the column.
            // Suppress it when it would overlap an illuminated segment.
            double peak = _peaks[column];
            int peakCell = Math.Clamp((int)Math.Ceiling(peak * Segments) - 1, 0, Segments - 1);
            bool showPeak = peak > 0.035 && peakCell >= Math.Ceiling(litCount) && peak - level > 0.025;
            // On quiet columns the bottom cell fades with the signal and disappears
            // completely instead of leaving a dotted row along the panel floor.
            double bottomFade = Math.Min(1.0, level / 0.10);
            bottomFade = bottomFade * bottomFade * (3 - 2 * bottomFade);

            for (int segment = 0; segment < Segments; segment++)
            {
                double y = bottom - (segment + 1) * pitchY + gapY / 2;
                var cell = new Rect(x, y, cellWidth, cellHeight);
                double portion = Math.Clamp(litCount - segment, 0, 1);
                if (portion < 0.035)
                {
                    if (showPeak && segment == peakCell)
                        dc.DrawRoundedRectangle(ActiveBrushes[column, PaletteIndex(0.45)], null, cell, rounding, rounding);
                    continue;
                }

                double wave = 0.5 + 0.5 * Math.Sin(_wavePhase - column * 0.44 + segment * 0.16);
                double shine = 1 - waveDepth * (1 - wave);
                double brightness = portion * (0.86 + 0.14 * (segment + 1) / Segments) * shine;
                if (segment == 0 && bottomFade < 1)
                {
                    dc.PushOpacity(bottomFade);
                    dc.DrawRoundedRectangle(ActiveBrushes[column, PaletteIndex(brightness)], null, cell, rounding, rounding);
                    dc.Pop();
                }
                else
                    dc.DrawRoundedRectangle(ActiveBrushes[column, PaletteIndex(brightness)], null, cell, rounding, rounding);
            }
        }

        dc.Pop();
    }

    private static double ClampLevel(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static double Approach(double current, double target, double dt, double attack, double release)
    {
        double tau = target > current ? attack : release;
        return target + (current - target) * Math.Exp(-dt / tau);
    }

    private static int PaletteIndex(double value) =>
        Math.Clamp((int)Math.Round(value * PaletteSteps), 0, PaletteSteps);

    private static byte ByteFrom(double value) => (byte)Math.Round(Math.Clamp(value, 0, 255));

    private static SolidColorBrush FrozenSolid(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush FrozenGradient(params GradientStop[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new WpfPoint(0, 0),
            EndPoint = new WpfPoint(0, 1)
        };
        foreach (var stop in stops)
            brush.GradientStops.Add(stop);
        brush.Freeze();
        return brush;
    }

    private static WpfColor Hsv(double h, double s, double v)
    {
        double chroma = v * s;
        double x = chroma * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - chroma;
        (double r, double g, double b) = h switch
        {
            < 60 => (chroma, x, 0d),
            < 120 => (x, chroma, 0d),
            < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma),
            < 300 => (x, 0d, chroma),
            _ => (chroma, 0d, x)
        };
        return WpfColor.FromRgb(ByteFrom((r + m) * 255), ByteFrom((g + m) * 255), ByteFrom((b + m) * 255));
    }
}
