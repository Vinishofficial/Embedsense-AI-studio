using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ElectroFlow.App.Rendering;
using ElectroFlow.SimEngine.Models;
using SkiaSharp;

namespace ElectroFlow.App.Controls;

public sealed class OscilloscopeControl : Control, IDisposable
{
    public const int MaxChannels = 4;
    private const int BufferCapacity = 8192;

    private sealed class ScopeDrawOperation : ICustomDrawOperation
    {
        private readonly OscilloscopeControl _owner;
        public Rect Bounds { get; }

        public ScopeDrawOperation(OscilloscopeControl owner, Rect bounds)
        {
            _owner = owner;
            Bounds = bounds;
        }

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);
        public IntersectionResult HitTest(Geometry geometry) => IntersectionResult.Empty;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            if (canvas is null) return;
            _owner.RenderSkia(canvas, (float)Bounds.Width, (float)Bounds.Height);
        }
    }

    public static readonly SKColor[] ChannelColors =
    [
        new(0x38, 0xBD, 0xF8), // CH1 Cyan
        new(0xF5, 0x9E, 0x0B), // CH2 Amber
        new(0x34, 0xD3, 0x99), // CH3 Emerald
        new(0xF4, 0x72, 0xB6)  // CH4 Pink
    ];

    private readonly SkiaRenderResources _res = new();
    private readonly object _sampleLock = new();
    private readonly double[][] _ringBuffers = new double[MaxChannels][];
    private readonly int[] _writeHeads = new int[MaxChannels];
    private readonly int[] _sampleCounts = new int[MaxChannels];
    private readonly bool[] _activeChannels = new bool[MaxChannels];
    private readonly string[] _channelLabels = ["CH1", "CH2", "CH3", "CH4"];
    private readonly string[] _channelReadouts = ["", "", "", ""];

    private double _sampleIntervalSec = 100e-6;
    private Point? _hoverPoint;

    public OscilloscopeControl()
    {
        ClipToBounds = true;
        for (int i = 0; i < MaxChannels; i++)
            _ringBuffers[i] = new double[BufferCapacity];
    }

    public double VoltsPerDiv { get; set; } = 1.0;
    public double MsPerDiv { get; set; } = 5.0;
    public double TriggerVolts { get; set; } = 2.5;
    public bool RisingTriggerEnabled { get; set; } = true;
    public bool IsFrozen { get; set; }
    public bool PhosphorGlowEnabled { get; set; } = true;

    protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _hoverPoint = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerExited(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverPoint = null;
        InvalidateVisual();
    }

    public string TelemetrySummary { get; private set; } = "Attach a Probe to any wire or pin to inspect live waveforms.";

    public string GetChannelReadout(int channel)
    {
        if (channel is < 0 or >= MaxChannels) return "";
        lock (_sampleLock)
            return _channelReadouts[channel];
    }

    public void SetChannelMetadata(int channel, bool active, string label)
    {
        if (channel is < 0 or >= MaxChannels) return;
        lock (_sampleLock)
        {
            _activeChannels[channel] = active;
            _channelLabels[channel] = label;
            if (!active)
            {
                _sampleCounts[channel] = 0;
                _channelReadouts[channel] = "";
            }
        }
        InvalidateVisual();
    }

    public void ClearSamples()
    {
        lock (_sampleLock)
        {
            Array.Clear(_writeHeads);
            Array.Clear(_sampleCounts);
            for (int i = 0; i < MaxChannels; i++) _channelReadouts[i] = "";
        }
        InvalidateVisual();
    }

    public void AppendBatch(ScopeSampleBatch batch)
    {
        if (IsFrozen) return;
        lock (_sampleLock)
        {
            _sampleIntervalSec = batch.SampleIntervalSeconds > 0 ? batch.SampleIntervalSeconds : 100e-6;
            foreach (var kv in batch.ChannelSamples)
            {
                int ch = kv.Key;
                if (ch is < 0 or >= MaxChannels) continue;
                _activeChannels[ch] = true;
                double[] buf = _ringBuffers[ch];
                foreach (double v in kv.Value)
                {
                    buf[_writeHeads[ch]] = v;
                    _writeHeads[ch] = (_writeHeads[ch] + 1) % BufferCapacity;
                    if (_sampleCounts[ch] < BufferCapacity) _sampleCounts[ch]++;
                }
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new ScopeDrawOperation(this, new Rect(0, 0, Bounds.Width, Bounds.Height)));
    }

    private void RenderSkia(SKCanvas canvas, float width, float height)
    {
        canvas.DrawRect(0, 0, width, height, _res.BackgroundPaint);
        if (width < 20 || height < 20) return;

        const int cols = 10;
        const int rows = 6;
        float colW = width / cols;
        float rowH = height / rows;

        // Draw oscilloscope graticule
        for (int c = 1; c < cols; c++)
            canvas.DrawLine(c * colW, 0, c * colW, height, _res.ScopeGridPaint);

        for (int r = 1; r < rows; r++)
            canvas.DrawLine(0, r * rowH, width, r * rowH, r == rows - 1 ? _res.ScopeZeroAxisPaint : _res.ScopeGridPaint);

        // Baseline at row 5 (1 division from bottom so 0..5V sits cleanly across 5 divisions at 1V/div)
        float zeroY = (rows - 1) * rowH;
        float pxPerVolt = rowH / (float)Math.Max(0.1, VoltsPerDiv);

        // Draw Trigger level guide & edge indicator marker
        float trigY = zeroY - (float)TriggerVolts * pxPerVolt;
        if (trigY >= 4 && trigY <= height - 4)
        {
            _res.ScopeTriggerPaint.PathEffect = _res.PreviewDashEffect;
            canvas.DrawLine(0, trigY, width, trigY, _res.ScopeTriggerPaint);
            _res.ScopeTriggerPaint.PathEffect = null;

            canvas.Save();
            canvas.Translate(0f, trigY);
            _res.ProbeBadgePaint.Color = new SKColor(0xF5, 0x9E, 0x0B, 225);
            canvas.DrawPath(_res.TriggerArrowPath, _res.ProbeBadgePaint);
            canvas.Restore();

            string trigEdge = RisingTriggerEnabled ? "TRIG +" : "TRIG -";
            _res.ComponentLabelPaint.Color = new SKColor(0xF5, 0x9E, 0x0B, 220);
            canvas.DrawText($"{trigEdge} {TriggerVolts:0.0}V", width - 8f, trigY - 4f, SKTextAlign.Right, _res.ProbeFont, _res.ComponentLabelPaint);
        }

        double windowSec = (MsPerDiv / 1000.0) * cols;
        int samplesInWindow = Math.Clamp((int)Math.Round(windowSec / Math.Max(1e-6, _sampleIntervalSec)), 10, BufferCapacity);

        lock (_sampleLock)
        {
            int triggerOffset = FindTriggerOffsetLocked(samplesInWindow);

            for (int ch = 0; ch < MaxChannels; ch++)
            {
                if (!_activeChannels[ch] || _sampleCounts[ch] < 2) continue;

                int avail = _sampleCounts[ch];
                int count = Math.Min(samplesInWindow, avail);
                int endIdx = (_writeHeads[ch] - 1 - triggerOffset + BufferCapacity) % BufferCapacity;
                int startIdx = (endIdx - count + 1 + BufferCapacity) % BufferCapacity;

                BuildTracePathLocked(_res.ScopePath, _ringBuffers[ch], startIdx, count, width, zeroY, pxPerVolt, samplesInWindow, out double vMin, out double vMax, out double freqHz, out double dutyPct);

                if (PhosphorGlowEnabled)
                {
                    var c = ChannelColors[ch];
                    _res.ScopePhosphorGlowPaint.Color = new SKColor(c.Red, c.Green, c.Blue, 95);
                    canvas.DrawPath(_res.ScopePath, _res.ScopePhosphorGlowPaint);
                }

                _res.ScopeTracePaint.Color = ChannelColors[ch];
                canvas.DrawPath(_res.ScopePath, _res.ScopeTracePaint);

                _channelReadouts[ch] = freqHz > 0.5
                    ? $"{_channelLabels[ch]}: {vMin:0.0}..{vMax:0.0}V | {freqHz:0.#}Hz | {dutyPct:0}%"
                    : $"{_channelLabels[ch]}: {vMax:0.00}V DC";
            }
        }

        // Draw channel telemetry badges at top-left
        float labelY = 16f;
        for (int ch = 0; ch < MaxChannels; ch++)
        {
            if (string.IsNullOrEmpty(_channelReadouts[ch])) continue;
            _res.ComponentLabelPaint.Color = ChannelColors[ch];
            canvas.DrawText(_channelReadouts[ch], 10f, labelY, SKTextAlign.Left, _res.ProbeFont, _res.ComponentLabelPaint);
            labelY += 15f;
        }

        // Interactive cursor crosshair & instant time/voltage measurement
        if (_hoverPoint is { } hp && hp.X >= 0 && hp.X <= width && hp.Y >= 0 && hp.Y <= height)
        {
            float hx = (float)hp.X;
            float hy = (float)hp.Y;
            _res.ScopeCrosshairPaint.PathEffect = _res.PreviewDashEffect;
            canvas.DrawLine(hx, 0, hx, height, _res.ScopeCrosshairPaint);
            canvas.DrawLine(0, hy, width, hy, _res.ScopeCrosshairPaint);
            _res.ScopeCrosshairPaint.PathEffect = null;

            double cursorVolts = (zeroY - hy) / Math.Max(0.1f, pxPerVolt);
            double cursorMs = (hx / width) * cols * MsPerDiv;
            string cursorLabel = $"t={cursorMs:0.1} ms  V={cursorVolts:0.2} V";
            float boxW = _res.ProbeFont.MeasureText(cursorLabel) + 14f;
            float bx = hx + 10f + boxW > width ? hx - boxW - 10f : hx + 10f;
            float by = hy - 26f < 4f ? hy + 8f : hy - 26f;
            var rect = new SKRect(bx, by, bx + boxW, by + 20f);
            canvas.DrawRoundRect(rect, 4f, 4f, _res.TooltipBgPaint);
            canvas.DrawRoundRect(rect, 4f, 4f, _res.TooltipBorderPaint);
            canvas.DrawText(cursorLabel, bx + 7f, by + 13.5f, SKTextAlign.Left, _res.ProbeFont, _res.TooltipTextPaint);
        }
    }

    private int FindTriggerOffsetLocked(int samplesInWindow)
    {
        if (!RisingTriggerEnabled) return 0;
        for (int ch = 0; ch < MaxChannels; ch++)
        {
            if (!_activeChannels[ch] || _sampleCounts[ch] < samplesInWindow + 4) continue;
            double[] buf = _ringBuffers[ch];
            int head = _writeHeads[ch];
            int maxSearch = Math.Min(_sampleCounts[ch] - samplesInWindow, 800);
            for (int back = 0; back < maxSearch; back++)
            {
                int iCurr = (head - 1 - back + BufferCapacity) % BufferCapacity;
                int iPrev = (iCurr - 1 + BufferCapacity) % BufferCapacity;
                if (buf[iPrev] < TriggerVolts && buf[iCurr] >= TriggerVolts)
                    return back;
            }
        }
        return 0;
    }

#pragma warning disable CS0618 // Mutate pre-allocated SKPath in place for zero-allocation 60 FPS scope
    private void BuildTracePathLocked(
        SKPath path,
        double[] buf,
        int startIdx,
        int count,
        float width,
        float zeroY,
        float pxPerVolt,
        int windowSamples,
        out double vMin,
        out double vMax,
        out double freqHz,
        out double dutyPct)
    {
        path.Reset();
        vMin = double.MaxValue;
        vMax = double.MinValue;
        int highCount = 0;
        int risingEdges = 0;
        double prevV = buf[startIdx];
        int firstRiseIdx = -1;
        int lastRiseIdx = -1;

        float xStep = width / Math.Max(1, windowSamples - 1);
        int xOffset = windowSamples - count;
        int decimate = Math.Max(1, count / 900);

        for (int i = 0; i < count; i++)
        {
            double v = buf[(startIdx + i) % BufferCapacity];
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;

            if (i > 0 && prevV < 2.0 && v >= 2.0)
            {
                if (firstRiseIdx < 0) firstRiseIdx = i;
                lastRiseIdx = i;
                risingEdges++;
            }
            if (v >= 2.0) highCount++;
            prevV = v;

            if (i == 0)
            {
                float x0 = (xOffset + i) * xStep;
                float y0 = zeroY - (float)v * pxPerVolt;
                path.MoveTo(x0, y0);
            }
            else if (i % decimate == 0 || i == count - 1)
            {
                float x = (xOffset + i) * xStep;
                float y = zeroY - (float)v * pxPerVolt;
                path.LineTo(x, y);
            }
        }

        dutyPct = count > 0 ? (highCount * 100.0 / count) : 0.0;
        if (risingEdges >= 2 && lastRiseIdx > firstRiseIdx)
        {
            double totalPeriodSec = (lastRiseIdx - firstRiseIdx) * _sampleIntervalSec;
            freqHz = (risingEdges - 1) / totalPeriodSec;
        }
        else
        {
            freqHz = 0.0;
        }
    }
#pragma warning restore CS0618

    public void Dispose()
    {
        _res.Dispose();
    }
}
