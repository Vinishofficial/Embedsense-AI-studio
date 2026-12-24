using SkiaSharp;

namespace ElectroFlow.App.Rendering;

/// <summary>
/// Holds all pre-allocated SkiaSharp native graphics objects so per-frame 60 FPS rendering
/// performs ZERO allocations of SKPaint, SKPath, SKMaskFilter, SKShader, SKFont, or SKPathEffect.
/// </summary>
public sealed class SkiaRenderResources : IDisposable
{
    public const int DashBucketCount = 16;
    private const float DashPeriod = 16f;

    public SKPaint BackgroundPaint { get; }
    public SKPaint MinorGridDotPaint { get; }
    public SKPaint MajorGridDotPaint { get; }
    public SKPaint WirePaint { get; }
    public SKPaint WireGlowPaint { get; }
    public SKPaint WireHighlightPaint { get; }
    public SKPaint CurrentFlowPaint { get; }
    public SKPaint ElectronDotPaint { get; }
    public SKPaint JunctionDotPaint { get; }
    public SKPaint SelectionBoxPaint { get; }
    public SKPaint SelectionFillPaint { get; }
    public SKPaint PinPadPaint { get; }
    public SKPaint PinHotPaint { get; }
    public SKPaint ComponentLabelPaint { get; }
    public SKPaint ComponentValuePaint { get; }
    public SKPaint ResistorBandPaint { get; }
    public SKPaint ResistorSheenPaint { get; }
    public SKPaint CapChargePaint { get; }
    public SKPaint DcHaloPaint { get; }
    public SKPaint LedBloomPaint { get; }
    public SKPaint LedCorePaint { get; }
    public SKPaint BurnoutRingPaint { get; }
    public SKPaint SmokeParticlePaint { get; }
    public SKPaint SwitchLeverPaint { get; }
    public SKPaint SwitchHubPaint { get; }
    public SKPaint ButtonPlungerPaint { get; }
    public SKPaint PotNeedlePaint { get; }
    public SKPaint PotArcPaint { get; }
    public SKPaint ServoHornPaint { get; }
    public SKPaint ServoHubPaint { get; }
    public SKPaint ServoGaugePaint { get; }
    public SKPaint LcdBacklightPaint { get; }
    public SKPaint LcdCharPaint { get; }
    public SKPaint ArduinoLedPaint { get; }
    public SKPaint ProbeBadgePaint { get; }
    public SKPaint ProbeTextPaint { get; }
    public SKPaint TooltipBgPaint { get; }
    public SKPaint TooltipBorderPaint { get; }
    public SKPaint TooltipTextPaint { get; }
    public SKPaint ScopeGridPaint { get; }
    public SKPaint ScopeZeroAxisPaint { get; }
    public SKPaint ScopeTracePaint { get; }
    public SKPaint ScopePhosphorGlowPaint { get; }
    public SKPaint ScopeTriggerPaint { get; }
    public SKPaint ScopeCrosshairPaint { get; }
    public SKPaint GhostBoxPaint { get; }
    public SKPaint GhostOverlayPaint { get; }
    public SKPaint GhostPicturePaint { get; }

    public SKPath ReusablePath { get; } = new();
    public SKPath FlowPath { get; } = new();
    public SKPath HornPath { get; }
    public SKPath ScopePath { get; } = new();
    public SKPath TriggerArrowPath { get; }

    public SKMaskFilter SmallGlowFilter { get; }
    public SKMaskFilter LargeGlowFilter { get; }
    public SKMaskFilter PinGlowFilter { get; }

    public SKPathEffect[] ForwardDashBuckets { get; }
    public SKPathEffect[] ReverseDashBuckets { get; }
    public SKPathEffect[] SelectionDashBuckets { get; }
    public SKPathEffect PreviewDashEffect { get; }

    public Dictionary<string, SKShader> LedBloomShaders { get; }

    public SKTypeface SansTypeface { get; }
    public SKTypeface MonoTypeface { get; }
    public SKFont DesignatorFont { get; }
    public SKFont ValueFont { get; }
    public SKFont TooltipFont { get; }
    public SKFont LcdFont { get; }
    public SKFont ProbeFont { get; }

    public void DrawDht11Window(SKCanvas canvas, string reading)
    {
        // The imported 160 x 240 symbol has an 80 x 40 window at (40,151.6).
        var previous = LcdCharPaint.Color;
        LcdCharPaint.Color = new SKColor(0xAB, 0xFF, 0x9C);
        canvas.DrawText("SIM", 80, 166, SKTextAlign.Center, ValueFont, LcdCharPaint);
        canvas.DrawText(reading, 80, 182, SKTextAlign.Center, ValueFont, LcdCharPaint);
        LcdCharPaint.Color = previous;
    }

    public SkiaRenderResources()
    {
        SansTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        MonoTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold) ?? SKTypeface.Default;

        DesignatorFont = new SKFont(SansTypeface, 11f);
        ValueFont = new SKFont(MonoTypeface, 10f);
        TooltipFont = new SKFont(MonoTypeface, 11.5f);
        LcdFont = new SKFont(MonoTypeface, 17f);
        ProbeFont = new SKFont(MonoTypeface, 10f);

        HornPath = BuildServoHornPath();
        TriggerArrowPath = BuildTriggerArrowPath();

        SmallGlowFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5f);
        LargeGlowFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 14f);
        PinGlowFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4f);

        float[] intervals = [5f, 11f];
        float[] selIntervals = [7f, 5f];
        ForwardDashBuckets = new SKPathEffect[DashBucketCount];
        ReverseDashBuckets = new SKPathEffect[DashBucketCount];
        SelectionDashBuckets = new SKPathEffect[DashBucketCount];
        for (int i = 0; i < DashBucketCount; i++)
        {
            float phase = (i / (float)DashBucketCount) * DashPeriod;
            ForwardDashBuckets[i] = SKPathEffect.CreateDash(intervals, -phase);
            ReverseDashBuckets[i] = SKPathEffect.CreateDash(intervals, phase);
            float selPhase = (i / (float)DashBucketCount) * 12f;
            SelectionDashBuckets[i] = SKPathEffect.CreateDash(selIntervals, -selPhase);
        }
        PreviewDashEffect = SKPathEffect.CreateDash([6f, 4f], 0f);

        LedBloomShaders = new Dictionary<string, SKShader>(StringComparer.OrdinalIgnoreCase)
        {
            ["Red"] = CreateRadialShader(new SKColor(255, 70, 70, 235), new SKColor(239, 68, 68, 90), new SKColor(239, 68, 68, 0), 46f),
            ["Green"] = CreateRadialShader(new SKColor(110, 255, 150, 235), new SKColor(34, 197, 94, 90), new SKColor(34, 197, 94, 0), 46f),
            ["Blue"] = CreateRadialShader(new SKColor(120, 200, 255, 235), new SKColor(59, 130, 246, 95), new SKColor(59, 130, 246, 0), 46f),
            ["Yellow"] = CreateRadialShader(new SKColor(255, 245, 120, 235), new SKColor(234, 179, 8, 95), new SKColor(234, 179, 8, 0), 46f),
            ["Amber"] = CreateRadialShader(new SKColor(255, 195, 75, 235), new SKColor(245, 158, 11, 90), new SKColor(245, 158, 11, 0), 28f),
            ["Burnout"] = CreateRadialShader(new SKColor(255, 45, 45, 230), new SKColor(220, 38, 38, 110), new SKColor(127, 29, 29, 0), 50f)
        };

        BackgroundPaint = new SKPaint { Color = new SKColor(0x05, 0x09, 0x11), Style = SKPaintStyle.Fill };
        MinorGridDotPaint = new SKPaint { Color = new SKColor(0x14, 0x1F, 0x32), Style = SKPaintStyle.Fill, IsAntialias = true };
        MajorGridDotPaint = new SKPaint { Color = new SKColor(0x25, 0x38, 0x56), Style = SKPaintStyle.Fill, IsAntialias = true };

        WirePaint = new SKPaint
        {
            Color = new SKColor(0x64, 0x74, 0x8B),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.8f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        WireGlowPaint = new SKPaint
        {
            Color = new SKColor(0x38, 0xBD, 0xF8, 60),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 7.5f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
            MaskFilter = PinGlowFilter
        };
        WireHighlightPaint = new SKPaint
        {
            Color = new SKColor(0x38, 0xBD, 0xF8, 130),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 6.5f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        CurrentFlowPaint = new SKPaint
        {
            Color = new SKColor(0xF8, 0xFA, 0xFC, 210),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        ElectronDotPaint = new SKPaint
        {
            Color = new SKColor(0xE0, 0xF2, 0xFE, 240),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        JunctionDotPaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), Style = SKPaintStyle.Fill, IsAntialias = true };

        SelectionBoxPaint = new SKPaint
        {
            Color = new SKColor(0x00, 0xE5, 0xFF),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f,
            IsAntialias = true
        };
        SelectionFillPaint = new SKPaint
        {
            Color = new SKColor(0x00, 0xE5, 0xFF, 18),
            Style = SKPaintStyle.Fill
        };
        PinPadPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        PinHotPaint = new SKPaint { Color = new SKColor(0x00, 0xE5, 0xFF), Style = SKPaintStyle.Fill, IsAntialias = true };
        ComponentLabelPaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), IsAntialias = true };
        ComponentValuePaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), IsAntialias = true };

        ResistorBandPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        ResistorSheenPaint = new SKPaint { Color = new SKColor(255, 255, 255, 64), Style = SKPaintStyle.Fill, IsAntialias = true };
        CapChargePaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 220), Style = SKPaintStyle.Fill, IsAntialias = true };
        DcHaloPaint = new SKPaint { Color = new SKColor(0xF5, 0x9E, 0x0B, 140), Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, IsAntialias = true };

        LedBloomPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true, BlendMode = SKBlendMode.Plus };
        LedCorePaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        BurnoutRingPaint = new SKPaint { Color = new SKColor(239, 68, 68, 220), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
        SmokeParticlePaint = new SKPaint { Color = new SKColor(148, 163, 184, 140), Style = SKPaintStyle.Fill, IsAntialias = true };

        SwitchLeverPaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), Style = SKPaintStyle.Stroke, StrokeWidth = 4.2f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
        SwitchHubPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), Style = SKPaintStyle.Fill, IsAntialias = true };
        ButtonPlungerPaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8), Style = SKPaintStyle.Fill, IsAntialias = true };
        PotNeedlePaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8), Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
        PotArcPaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 180), Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };

        ServoHornPaint = new SKPaint { Color = new SKColor(0xF8, 0xFA, 0xFC), Style = SKPaintStyle.Fill, IsAntialias = true };
        ServoHubPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
        ServoGaugePaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 175), Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };

        LcdBacklightPaint = new SKPaint { Color = new SKColor(0x84, 0xCC, 0x16, 225), Style = SKPaintStyle.Fill, IsAntialias = true };
        LcdCharPaint = new SKPaint { Color = new SKColor(0x0B, 0x1A, 0x05), IsAntialias = true };
        ArduinoLedPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };

        ProbeBadgePaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8), Style = SKPaintStyle.Fill, IsAntialias = true };
        ProbeTextPaint = new SKPaint { Color = new SKColor(0x09, 0x0D, 0x16), IsAntialias = true };

        TooltipBgPaint = new SKPaint { Color = new SKColor(0x0D, 0x14, 0x22, 244), Style = SKPaintStyle.Fill, IsAntialias = true };
        TooltipBorderPaint = new SKPaint { Color = new SKColor(0x22, 0xD3, 0xEE, 210), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
        TooltipTextPaint = new SKPaint { Color = new SKColor(0xED, 0xF4, 0xFC), IsAntialias = true };

        ScopeGridPaint = new SKPaint { Color = new SKColor(0x15, 0x20, 0x33), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        ScopeZeroAxisPaint = new SKPaint { Color = new SKColor(0x29, 0x3D, 0x5C), Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f };
        ScopeTracePaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
        ScopePhosphorGlowPaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 5.5f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true, MaskFilter = SmallGlowFilter };
        ScopeTriggerPaint = new SKPaint { Color = new SKColor(0xF5, 0x9E, 0x0B, 175), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f };
        ScopeCrosshairPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8, 120), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        GhostBoxPaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 140), Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, IsAntialias = true, PathEffect = PreviewDashEffect };
        GhostOverlayPaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 22), Style = SKPaintStyle.Fill };
        GhostPicturePaint = new SKPaint { Color = new SKColor(255, 255, 255, 145) };
    }

    private static SKPath BuildTriggerArrowPath()
    {
        var path = new SKPath();
        path.MoveTo(0f, -5f);
        path.LineTo(9f, 0f);
        path.LineTo(0f, 5f);
        path.Close();
        return path;
    }

    private static SKPath BuildServoHornPath()
    {
        var path = new SKPath();
        path.MoveTo(-6f, 0f);
        path.LineTo(-3.5f, -31f);
        path.QuadTo(0f, -35f, 3.5f, -31f);
        path.LineTo(6f, 0f);
        path.QuadTo(0f, 8f, -6f, 0f);
        path.Close();
        return path;
    }

    private static SKShader CreateRadialShader(SKColor inner, SKColor mid, SKColor outer, float radius)
        => SKShader.CreateRadialGradient(
            SKPoint.Empty,
            radius,
            [inner, mid, outer],
            [0.0f, 0.42f, 1.0f],
            SKShaderTileMode.Clamp);

    public void Dispose()
    {
        BackgroundPaint.Dispose();
        MinorGridDotPaint.Dispose();
        MajorGridDotPaint.Dispose();
        WirePaint.Dispose();
        WireGlowPaint.Dispose();
        WireHighlightPaint.Dispose();
        CurrentFlowPaint.Dispose();
        ElectronDotPaint.Dispose();
        JunctionDotPaint.Dispose();
        SelectionBoxPaint.Dispose();
        SelectionFillPaint.Dispose();
        PinPadPaint.Dispose();
        PinHotPaint.Dispose();
        ComponentLabelPaint.Dispose();
        ComponentValuePaint.Dispose();
        ResistorBandPaint.Dispose();
        ResistorSheenPaint.Dispose();
        CapChargePaint.Dispose();
        DcHaloPaint.Dispose();
        LedBloomPaint.Dispose();
        LedCorePaint.Dispose();
        BurnoutRingPaint.Dispose();
        SmokeParticlePaint.Dispose();
        SwitchLeverPaint.Dispose();
        SwitchHubPaint.Dispose();
        ButtonPlungerPaint.Dispose();
        PotNeedlePaint.Dispose();
        PotArcPaint.Dispose();
        ServoHornPaint.Dispose();
        ServoHubPaint.Dispose();
        ServoGaugePaint.Dispose();
        LcdBacklightPaint.Dispose();
        LcdCharPaint.Dispose();
        ArduinoLedPaint.Dispose();
        ProbeBadgePaint.Dispose();
        ProbeTextPaint.Dispose();
        TooltipBgPaint.Dispose();
        TooltipBorderPaint.Dispose();
        TooltipTextPaint.Dispose();
        ScopeGridPaint.Dispose();
        ScopeZeroAxisPaint.Dispose();
        ScopeTracePaint.Dispose();
        ScopePhosphorGlowPaint.Dispose();
        ScopeTriggerPaint.Dispose();
        ScopeCrosshairPaint.Dispose();
        GhostBoxPaint.Dispose();
        GhostOverlayPaint.Dispose();
        GhostPicturePaint.Dispose();

        ReusablePath.Dispose();
        FlowPath.Dispose();
        HornPath.Dispose();
        ScopePath.Dispose();
        TriggerArrowPath.Dispose();

        SmallGlowFilter.Dispose();
        LargeGlowFilter.Dispose();
        PinGlowFilter.Dispose();

        foreach (var fx in ForwardDashBuckets) fx.Dispose();
        foreach (var fx in ReverseDashBuckets) fx.Dispose();
        foreach (var fx in SelectionDashBuckets) fx.Dispose();
        PreviewDashEffect.Dispose();
        foreach (var shader in LedBloomShaders.Values) shader.Dispose();

        DesignatorFont.Dispose();
        ValueFont.Dispose();
        TooltipFont.Dispose();
        LcdFont.Dispose();
        ProbeFont.Dispose();
        SansTypeface.Dispose();
        MonoTypeface.Dispose();
    }
}
