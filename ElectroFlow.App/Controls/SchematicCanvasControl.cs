using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ElectroFlow.App.Rendering;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Models;
using SkiaSharp;

namespace ElectroFlow.App.Controls;

public enum CanvasInteractionTool
{
    Select,
    Wire,
    Probe
}

public sealed class SchematicCanvasControl : Control, IDisposable
{
    private struct SmokeParticle
    {
        public bool Active;
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float Age;
        public float MaxAge;
        public float Radius;
    }

    private sealed class SchematicDrawOperation : ICustomDrawOperation
    {
        private readonly SchematicCanvasControl _owner;
        public Rect Bounds { get; }

        public SchematicDrawOperation(SchematicCanvasControl owner, Rect bounds)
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

    private readonly SkiaRenderResources _res = new();
    private readonly SmokeParticle[] _smokePool = new SmokeParticle[48];
    private readonly Dictionary<string, float> _wireDashPhases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _animatedServoAngles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _animatedSwitchStates = new(StringComparer.Ordinal);
    private readonly List<Point2D> _junctionDotsCache = [];
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();

    private SchematicDocument _document = new();
    private SimSnapshot _snapshot = SimSnapshot.Empty;
    private double _lastFrameTimeSec;
    private double _pulseTimeSec;
    private int _smokeCursor;
    private uint _rngState = 0x9E3779B9u;
    private bool _needsNextAnimFrame;

    private bool _isPanning;
    private bool _spaceHeld;
    private Point _lastPointerScreen;

    private ElectronicComponent? _draggingComponent;
    private Point2D _dragOffsetWorld;
    private bool _dragUndoCaptured;

    private ElectronicComponent? _draggingPot;
    private double _potDragStartY;
    private double _potDragStartPos;

    private ElectronicComponent? _pressedButton;

    // Active wire drawing state
    private bool _isRoutingWire;
    private PinRef? _wireStartPin;
    private readonly List<Point2D> _wireWaypoints = [];
    private Point2D _wireCursorWorld;
    private bool _wireHorizontalFirst = true;

    // Hover state
    private Point2D _hoverWorld;
    private string? _hoverPinKey;
    private string? _hoverWireId;
    private string? _hoverLabel;
    private bool _hasHoverInfo;

    private bool _animLoopScheduled;

    public SchematicCanvasControl()
    {
        Focusable = true;
        ClipToBounds = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public CanvasInteractionTool ActiveTool { get; set; } = CanvasInteractionTool.Select;
    public string? PendingPlacementTypeId { get; set; }
    public string? SelectedComponentId { get; private set; }
    public string? SelectedWireId { get; private set; }
    public bool IsSimulationRunning { get; set; }

    public bool ShowGrid { get; set; } = true;
    public bool SnapToGrid { get; set; } = true;
    public bool ShowVoltageColors { get; set; } = true;
    public bool ShowCurrentFlow { get; set; } = true;
    public bool ShowGlowEffects { get; set; } = true;
    public bool ShowComponentTelemetry { get; set; } = true;
    public bool ShowPinNamesOnHover { get; set; } = true;

    public event Action<ElectronicComponent?>? SelectedComponentChanged;
    public event Action<string?>? PendingPlacementCompleted;
    public event Action? BeforeDocumentMutated;
    public event Action? DocumentMutated;
    public event Action<ElectronicComponent>? InteractiveComponentAdjusted;
    public event Action<ProbeTargetKind, string, Point2D>? ProbeRequested;
    public event Action<string>? StatusHintChanged;
    public event Action<double>? ZoomChanged;
    public event Action<Point2D>? CursorWorldMoved;

    public SchematicDocument Document
    {
        get => _document;
        set
        {
            _document = value ?? new SchematicDocument();
            foreach (var part in _document.Components) ComponentVisualRegistry.Shared.PrepareEmbedded(part);
            _isRoutingWire = false;
            _wireWaypoints.Clear();
            _wireStartPin = null;
            SelectedComponentId = null;
            SelectedWireId = null;
            RebuildJunctionCache();
            InvalidateVisual();
        }
    }

    public void UpdateSnapshot(SimSnapshot snapshot)
    {
        _snapshot = snapshot ?? SimSnapshot.Empty;
        InvalidateVisual();
    }

    public void SelectComponent(string? id)
    {
        SelectedComponentId = id;
        SelectedWireId = null;
        var comp = id is null ? null : _document.FindComponent(id);
        SelectedComponentChanged?.Invoke(comp);
        InvalidateVisual();
    }

    public void NotifyDocumentChanged()
    {
        foreach (var part in _document.Components) ComponentVisualRegistry.Shared.PrepareEmbedded(part);
        RebuildJunctionCache();
        InvalidateVisual();
    }

    public void StartAnimationLoop()
    {
        if (_animLoopScheduled) return;
        ScheduleNextFrame();
    }

    private void ScheduleNextFrame()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            _animLoopScheduled = false;
            return;
        }
        _animLoopScheduled = true;
        topLevel.RequestAnimationFrame(_ =>
        {
            _animLoopScheduled = false;
            InvalidateVisual();
            if (IsSimulationRunning || HasActiveSmoke() || _needsNextAnimFrame)
                ScheduleNextFrame();
        });
    }

    private bool HasActiveSmoke()
    {
        for (int i = 0; i < _smokePool.Length; i++)
        {
            if (_smokePool[i].Active) return true;
        }
        return false;
    }

    public void ZoomToFit()
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 10 || h <= 10) return;

        if (_document.Components.Count == 0 && _document.Wires.Count == 0)
        {
            _document.ViewportZoom = 1.0;
            _document.ViewportPanX = w * 0.25;
            _document.ViewportPanY = h * 0.25;
            InvalidateVisual();
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var c in _document.Components)
        {
            minX = Math.Min(minX, c.X - 20);
            minY = Math.Min(minY, c.Y - 20);
            maxX = Math.Max(maxX, c.X + c.Width + 20);
            maxY = Math.Max(maxY, c.Y + c.Height + 20);
        }
        foreach (var wire in _document.Wires)
        {
            foreach (var pt in wire.Points)
            {
                minX = Math.Min(minX, pt.X - 10);
                minY = Math.Min(minY, pt.Y - 10);
                maxX = Math.Max(maxX, pt.X + 10);
                maxY = Math.Max(maxY, pt.Y + 10);
            }
        }

        double contentW = Math.Max(80, maxX - minX);
        double contentH = Math.Max(80, maxY - minY);
        double zoom = Math.Clamp(Math.Min((w - 60) / contentW, (h - 60) / contentH), 0.3, 2.2);

        _document.ViewportZoom = zoom;
        _document.ViewportPanX = (w - contentW * zoom) * 0.5 - minX * zoom;
        _document.ViewportPanY = (h - contentH * zoom) * 0.5 - minY * zoom;
        ZoomChanged?.Invoke(_document.ViewportZoom);
        InvalidateVisual();
    }

    public void StepZoom(double factor)
    {
        double cx = Bounds.Width > 10 ? Bounds.Width * 0.5 : 400.0;
        double cy = Bounds.Height > 10 ? Bounds.Height * 0.5 : 300.0;
        var centerPt = new Point(cx, cy);
        var worldBefore = ScreenToWorld(centerPt);

        double nextZoom = Math.Clamp(_document.ViewportZoom * factor, 0.25, 4.0);
        _document.ViewportZoom = nextZoom;
        _document.ViewportPanX = centerPt.X - worldBefore.X * nextZoom;
        _document.ViewportPanY = centerPt.Y - worldBefore.Y * nextZoom;
        ZoomChanged?.Invoke(nextZoom);
        InvalidateVisual();
    }

    public void RotateSelectedComponent()
    {
        if (SelectedComponentId is null) return;
        var comp = _document.FindComponent(SelectedComponentId);
        if (comp is null) return;
        BeforeDocumentMutated?.Invoke();
        comp.Rotation = LogicalGrid.NormalizeRotation(comp.Rotation + 90);
        UpdateConnectedWiresForComponent(comp);
        RebuildJunctionCache();
        DocumentMutated?.Invoke();
        InvalidateVisual();
    }

    public void DeleteSelected()
    {
        if (SelectedComponentId is not null)
        {
            BeforeDocumentMutated?.Invoke();
            string delId = SelectedComponentId;
            _document.RemoveComponent(delId);
            SelectComponent(null);
            RebuildJunctionCache();
            DocumentMutated?.Invoke();
            InvalidateVisual();
        }
        else if (SelectedWireId is not null)
        {
            BeforeDocumentMutated?.Invoke();
            string wireId = SelectedWireId;
            _document.Wires.RemoveAll(w => string.Equals(w.Id, wireId, StringComparison.Ordinal));
            _document.Probes.RemoveAll(p =>
                p.TargetKind == ProbeTargetKind.Wire && string.Equals(p.TargetId, wireId, StringComparison.Ordinal));
            SelectedWireId = null;
            RebuildJunctionCache();
            DocumentMutated?.Invoke();
            InvalidateVisual();
        }
    }

    public Point2D ScreenToWorld(Point screenPoint)
    {
        double zoom = Math.Max(0.1, _document.ViewportZoom);
        return new Point2D(
            (screenPoint.X - _document.ViewportPanX) / zoom,
            (screenPoint.Y - _document.ViewportPanY) / zoom);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new SchematicDrawOperation(this, new Rect(0, 0, Bounds.Width, Bounds.Height)));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsSimulationRunning)
            ScheduleNextFrame();
    }

    private void RenderSkia(SKCanvas canvas, float width, float height)
    {
        double now = _frameClock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastFrameTimeSec, 0.001, 0.05);
        _lastFrameTimeSec = now;
        _pulseTimeSec += dt;
        _needsNextAnimFrame = SelectedComponentId is not null || !string.IsNullOrEmpty(PendingPlacementTypeId);

        canvas.DrawRect(0, 0, width, height, _res.BackgroundPaint);

        float zoom = (float)Math.Clamp(_document.ViewportZoom, 0.2, 5.0);
        float panX = (float)_document.ViewportPanX;
        float panY = (float)_document.ViewportPanY;

        canvas.Save();
        canvas.Translate(panX, panY);
        canvas.Scale(zoom);

        if (ShowGrid)
            DrawGrid(canvas, width, height, zoom, panX, panY);
        DrawWires(canvas, dt);
        DrawActiveWirePreview(canvas);
        DrawJunctionDots(canvas);
        DrawComponents(canvas, dt);
        DrawPendingPlacementGhost(canvas);
        DrawProbes(canvas);
        DrawHoverPinRing(canvas);

        canvas.Restore();

        DrawHoverTooltip(canvas, width, height, zoom, panX, panY);

        if ((IsSimulationRunning || HasActiveSmoke() || _needsNextAnimFrame) && !_animLoopScheduled)
            ScheduleNextFrame();
    }

    private void DrawGrid(SKCanvas canvas, float viewW, float viewH, float zoom, float panX, float panY)
    {
        float step = zoom < 0.45f ? 20f : 10f;
        float left = -panX / zoom;
        float top = -panY / zoom;
        float right = left + viewW / zoom;
        float bottom = top + viewH / zoom;

        int startX = (int)Math.Floor(left / step) * (int)step;
        int endX = (int)Math.Ceiling(right / step) * (int)step;
        int startY = (int)Math.Floor(top / step) * (int)step;
        int endY = (int)Math.Ceiling(bottom / step) * (int)step;

        float minorR = Math.Clamp(1.05f / zoom, 0.7f, 1.8f);
        float majorR = Math.Clamp(1.75f / zoom, 1.1f, 2.6f);

        for (int gx = startX; gx <= endX; gx += (int)step)
        {
            bool majorX = gx % 50 == 0;
            for (int gy = startY; gy <= endY; gy += (int)step)
            {
                bool major = majorX && (gy % 50 == 0);
                canvas.DrawCircle(gx, gy, major ? majorR : minorR, major ? _res.MajorGridDotPaint : _res.MinorGridDotPaint);
            }
        }
    }

    private void DrawWires(SKCanvas canvas, float dt)
    {
        foreach (var wire in _document.Wires)
        {
            if (wire.Points.Count < 2) continue;

            BuildRoundedWirePath(_res.ReusablePath, wire.Points, 5.5f);

            bool isSelected = string.Equals(wire.Id, SelectedWireId, StringComparison.Ordinal);
            bool isHovered = string.Equals(wire.Id, _hoverWireId, StringComparison.Ordinal);
            if (isSelected || isHovered)
                canvas.DrawPath(_res.ReusablePath, _res.WireHighlightPaint);

            double voltage = 0.0;
            bool hasVoltage = false;
            if (_snapshot.WireToNetMap.TryGetValue(wire.Id, out var netName) &&
                _snapshot.NetVoltages.TryGetValue(netName, out voltage))
            {
                hasVoltage = true;
            }

            var wireColor = (hasVoltage && ShowVoltageColors)
                ? InterpolateVoltageColor(voltage)
                : new SKColor(0x52, 0x64, 0x7A);

            if (hasVoltage && ShowVoltageColors && ShowGlowEffects && Math.Abs(voltage) > 0.25)
            {
                _res.WireGlowPaint.Color = new SKColor(wireColor.Red, wireColor.Green, wireColor.Blue, 52);
                canvas.DrawPath(_res.ReusablePath, _res.WireGlowPaint);
            }

            _res.WirePaint.Color = wireColor;
            canvas.DrawPath(_res.ReusablePath, _res.WirePaint);

            if (IsSimulationRunning &&
                ShowCurrentFlow &&
                _snapshot.WireCurrents.TryGetValue(wire.Id, out double amps) &&
                Math.Abs(amps) > 0.00015) // >= 0.15 mA visible current animation
            {
                float speed = (float)Math.Clamp(Math.Abs(amps) * 260.0, 0.35, 7.5);
                _wireDashPhases.TryGetValue(wire.Id, out float phase);
                phase = (phase + dt * speed * 16f) % 16f;
                _wireDashPhases[wire.Id] = phase;

                int bucket = Math.Clamp((int)(phase / 16f * SkiaRenderResources.DashBucketCount), 0, SkiaRenderResources.DashBucketCount - 1);
                _res.CurrentFlowPaint.PathEffect = amps >= 0
                    ? _res.ForwardDashBuckets[bucket]
                    : _res.ReverseDashBuckets[bucket];

                byte alpha = (byte)Math.Clamp(115 + Math.Abs(amps) * 2800.0, 120, 245);
                _res.CurrentFlowPaint.Color = new SKColor(0xF8, 0xFA, 0xFC, alpha);
                canvas.DrawPath(_res.ReusablePath, _res.CurrentFlowPaint);
                _res.CurrentFlowPaint.PathEffect = null;

                if (ShowGlowEffects)
                    DrawElectronBeadsAlongWire(canvas, wire.Points, phase, amps >= 0, alpha);
            }
        }
    }

    private void DrawElectronBeadsAlongWire(SKCanvas canvas, IReadOnlyList<Point2D> pts, float phase, bool forward, byte alpha)
    {
        const float spacing = 32f;
        float offset = forward ? (phase * 2f) % spacing : (spacing - (phase * 2f) % spacing);
        float accum = 0f;
        _res.ElectronDotPaint.Color = new SKColor(0xE0, 0xF2, 0xFE, alpha);

        for (int i = 0; i < pts.Count - 1; i++)
        {
            float x1 = (float)pts[i].X;
            float y1 = (float)pts[i].Y;
            float dx = (float)pts[i + 1].X - x1;
            float dy = (float)pts[i + 1].Y - y1;
            float segLen = MathF.Sqrt(dx * dx + dy * dy);
            if (segLen < 1f) continue;

            float d = offset - (accum % spacing);
            if (d < 0f) d += spacing;

            while (d <= segLen)
            {
                float t = d / segLen;
                canvas.DrawCircle(x1 + dx * t, y1 + dy * t, 2.2f, _res.ElectronDotPaint);
                d += spacing;
            }
            accum += segLen;
        }
    }

    private void DrawActiveWirePreview(SKCanvas canvas)
    {
        if (!_isRoutingWire || _wireWaypoints.Count == 0) return;

        var previewPoints = new List<Point2D>(_wireWaypoints.Count + 2);
        previewPoints.AddRange(_wireWaypoints);
        var routedTail = OrthogonalRouter.Route(_wireWaypoints[^1], _wireCursorWorld, _wireHorizontalFirst);
        for (int i = 1; i < routedTail.Count; i++)
            previewPoints.Add(routedTail[i]);

        BuildRoundedWirePath(_res.ReusablePath, previewPoints, 5.5f);
        _res.WirePaint.Color = new SKColor(0x00, 0xE5, 0xFF);
        _res.WirePaint.PathEffect = _res.PreviewDashEffect;
        canvas.DrawPath(_res.ReusablePath, _res.WirePaint);
        _res.WirePaint.PathEffect = null;
    }

    private void DrawJunctionDots(SKCanvas canvas)
    {
        foreach (var pt in _junctionDotsCache)
            canvas.DrawCircle((float)pt.X, (float)pt.Y, 3.6f, _res.JunctionDotPaint);
    }

    private void DrawComponents(SKCanvas canvas, float dt)
    {
        foreach (var comp in _document.Components)
        {
            canvas.Save();

            float cx = (float)(comp.X + comp.OriginX);
            float cy = (float)(comp.Y + comp.OriginY);
            canvas.Translate(cx, cy);
            if (comp.Rotation != 0)
                canvas.RotateDegrees(comp.Rotation);
            canvas.Translate(-(float)comp.OriginX, -(float)comp.OriginY);

            var pic = ComponentVisualRegistry.Shared.GetPicture(comp);
            if (pic is not null)
            {
                canvas.DrawPicture(pic);
            }
            else
            {
                var bodyRect = new SKRect(16, 8, Math.Max(24, (float)comp.Width - 16), Math.Max(16, (float)comp.Height - 8));
                canvas.DrawRoundRect(bodyRect, 5, 5, _res.SelectionFillPaint);
                canvas.DrawRoundRect(bodyRect, 5, 5, _res.PinPadPaint);
            }

            _snapshot.States.TryGetValue(comp.Id, out var state);

            DrawComponentDynamicOverlay(canvas, comp, state, dt);
            if (comp.TypeId is "prot_dht11_sensor" or "prot_dht22_sensor" && state?.Dht11Display is { } reading)
            {
                canvas.Save();
                if (comp.TypeId == "prot_dht22_sensor") canvas.Translate(-4, 15.6f);
                _res.DrawDht11Window(canvas, reading);
                canvas.Restore();
            }

            if (string.Equals(comp.Id, SelectedComponentId, StringComparison.Ordinal))
            {
                var selRect = new SKRect(-4, -4, (float)comp.Width + 4, (float)comp.Height + 4);
                canvas.DrawRoundRect(selRect, 6, 6, _res.SelectionFillPaint);
                int selBucket = Math.Clamp((int)((_pulseTimeSec * 14.0) % SkiaRenderResources.DashBucketCount), 0, SkiaRenderResources.DashBucketCount - 1);
                _res.SelectionBoxPaint.PathEffect = _res.SelectionDashBuckets[selBucket];
                canvas.DrawRoundRect(selRect, 6, 6, _res.SelectionBoxPaint);
                _res.SelectionBoxPaint.PathEffect = null;
            }

            // Pin solder ring indicators
            foreach (var pin in comp.Pins)
            {
                bool hot = _hoverPinKey is not null &&
                           string.Equals(_hoverPinKey, $"{comp.Id}:{pin.Name}", StringComparison.OrdinalIgnoreCase);
                if (hot)
                    canvas.DrawCircle((float)pin.LocalX, (float)pin.LocalY, 4.8f, _res.PinHotPaint);
                else
                    canvas.DrawCircle((float)pin.LocalX, (float)pin.LocalY, 2.3f, _res.PinPadPaint);
            }

            canvas.Restore();

            // Crisp upright designator & live value label below/above component in world space
            if (ShowComponentTelemetry)
                DrawComponentUprightLabel(canvas, comp, state);
        }

        UpdateAndDrawSmokeParticles(canvas, dt);
    }

    private void DrawPendingPlacementGhost(SKCanvas canvas)
    {
        if (string.IsNullOrEmpty(PendingPlacementTypeId)) return;
        var template = ComponentCatalog.Get(PendingPlacementTypeId);
        if (template is null) return;

        double wx = SnapToGrid ? LogicalGrid.Snap(_wireCursorWorld.X - template.OriginX) : (_wireCursorWorld.X - template.OriginX);
        double wy = SnapToGrid ? LogicalGrid.Snap(_wireCursorWorld.Y - template.OriginY) : (_wireCursorWorld.Y - template.OriginY);

        canvas.Save();
        canvas.Translate((float)wx, (float)wy);
        var bounds = new SKRect(0, 0, (float)template.Width, (float)template.Height);
        canvas.DrawRoundRect(bounds, 6, 6, _res.GhostOverlayPaint);

        var pic = ComponentVisualRegistry.Shared.GetPicture(template.TypeId);
        if (pic is not null)
        {
            canvas.SaveLayer(_res.GhostPicturePaint);
            canvas.DrawPicture(pic);
            canvas.Restore();
        }
        canvas.DrawRoundRect(bounds, 6, 6, _res.GhostBoxPaint);

        foreach (var pin in template.Pins)
            canvas.DrawCircle((float)pin.LocalX, (float)pin.LocalY, 3.2f, _res.PinHotPaint);

        canvas.Restore();
    }

    private void DrawComponentDynamicOverlay(SKCanvas canvas, ElectronicComponent comp, ComponentRuntimeState? state, float dt)
    {
        switch (comp.TypeId)
        {
            case "dc_source":
                DrawDcSourceOverlay(canvas);
                break;

            case "capacitor":
                DrawCapacitorOverlay(canvas, comp);
                break;

            case "resistor":
                DrawResistorBands(canvas, comp.GetDouble(ComponentPropertyKeys.ResistanceOhms, 220));
                break;

            case "led_red":
            case "led_green":
            case "led_blue":
            case "led_yellow":
                DrawLedOverlay(canvas, comp, state, dt);
                break;

            case "toggle_switch":
                DrawToggleSwitchOverlay(canvas, comp.Id, comp.GetBool(ComponentPropertyKeys.IsClosed, true), dt);
                break;

            case "push_button":
                DrawPushButtonOverlay(canvas, comp.Id, comp.GetBool(ComponentPropertyKeys.IsClosed, false), dt);
                break;

            case "potentiometer":
                DrawPotentiometerOverlay(canvas, comp.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5));
                break;

            case "servo_sg90":
                DrawServoHornOverlay(canvas, comp.Id, state?.ServoAngleDeg ?? 90.0, dt);
                break;

            case "lcd_16x2":
                DrawLcdOverlay(canvas, comp, state);
                break;

            case "arduino_uno":
                DrawArduinoLedsOverlay(canvas, state);
                break;

            default:
                if (string.Equals(comp.GetString(ComponentPropertyKeys.SimBehavior), "led", StringComparison.OrdinalIgnoreCase))
                    DrawLedOverlay(canvas, comp, state, dt);
                break;
        }
    }

    private void DrawDcSourceOverlay(SKCanvas canvas)
    {
        if (!IsSimulationRunning || !ShowGlowEffects) return;
        float pulse = 0.5f + 0.5f * MathF.Sin((float)_pulseTimeSec * 4.5f);
        _res.DcHaloPaint.Color = new SKColor(0xF5, 0x9E, 0x0B, (byte)(85 + 95 * pulse));
        canvas.DrawCircle(40f, 40f, 25f + 2.5f * pulse, _res.DcHaloPaint);
    }

    private void DrawCapacitorOverlay(SKCanvas canvas, ElectronicComponent comp)
    {
        _snapshot.PinVoltages.TryGetValue($"{comp.Id}:POS", out double vp);
        _snapshot.PinVoltages.TryGetValue($"{comp.Id}:NEG", out double vn);
        float frac = (float)Math.Clamp(Math.Abs(vp - vn) / 5.0, 0.0, 1.0);
        if (frac <= 0.02f) return;

        const float barLeft = 26f;
        const float barBottom = 44f;
        float barH = 26f * frac;
        _res.CapChargePaint.Color = vp >= vn
            ? new SKColor(0x38, 0xBD, 0xF8, 215)
            : new SKColor(0xF5, 0x9E, 0x0B, 215);
        canvas.DrawRoundRect(new SKRect(barLeft, barBottom - barH, barLeft + 3.5f, barBottom), 1.5f, 1.5f, _res.CapChargePaint);
    }

    private void DrawResistorBands(SKCanvas canvas, double ohms)
    {
        Span<SKColor> bands = stackalloc SKColor[4];
        ResistorColorCodec.GetFourBands(ohms, bands);

        ReadOnlySpan<float> bandX = [31f, 40f, 49f, 62f];
        for (int i = 0; i < 4; i++)
        {
            _res.ResistorBandPaint.Color = bands[i];
            canvas.DrawRect(bandX[i], 12f, 4.5f, 16f, _res.ResistorBandPaint);
        }
        canvas.DrawRoundRect(new SKRect(28, 13, 72, 16), 1.5f, 1.5f, _res.ResistorSheenPaint);
    }

    private void DrawLedOverlay(SKCanvas canvas, ElectronicComponent comp, ComponentRuntimeState? state, float dt)
    {
        float lx = comp.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase) ? 39f : (float)(comp.Width * 0.5);
        float ly = comp.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase) ? 30f : (float)(comp.Height * 0.5);
        string colorName = comp.GetString(ComponentPropertyKeys.Color, "Red");
        if (state?.IsBurnedOut == true)
        {
            // Pulsing red fault ring + charred core + smoke emitter
            float pulse = 0.5f + 0.5f * MathF.Sin((float)_pulseTimeSec * 10f);
            _res.BurnoutRingPaint.Color = new SKColor(239, 68, 68, (byte)(120 + 135 * pulse));
            canvas.DrawCircle(lx, ly, 20f + 4f * pulse, _res.BurnoutRingPaint);

            _res.LedCorePaint.Color = new SKColor(24, 24, 27, 215);
            canvas.DrawCircle(lx, ly, 12f, _res.LedCorePaint);

            if (_res.LedBloomShaders.TryGetValue("Burnout", out var bShader))
            {
                _res.LedBloomPaint.Shader = bShader;
                _res.LedBloomPaint.Color = new SKColor(255, 255, 255, (byte)(100 + 120 * pulse));
                canvas.Save();
                canvas.Translate(lx, ly);
                canvas.DrawCircle(0, 0, 48f, _res.LedBloomPaint);
                canvas.Restore();
                _res.LedBloomPaint.Shader = null;
            }

            // Spawn smoke particle in world coordinates
            if (IsSimulationRunning && NextRandom01() < dt * 28f)
            {
                var worldCenter = LogicalGrid.RotateAround(new Point2D(lx, ly), new Point2D(comp.OriginX, comp.OriginY), comp.Rotation);
                SpawnSmokeParticle((float)(comp.X + worldCenter.X), (float)(comp.Y + worldCenter.Y));
            }
            return;
        }

        double brightness = state?.Brightness ?? 0.0;
        if (brightness <= 0.02) return;

        float intensity = (float)Math.Clamp(brightness, 0.05, 1.4);
        if (ShowGlowEffects && _res.LedBloomShaders.TryGetValue(colorName, out var shader))
        {
            _res.LedBloomPaint.Shader = shader;
            _res.LedBloomPaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp(intensity * 215f, 20f, 255f));
            canvas.Save();
            canvas.Translate(lx, ly);
            float scale = 0.7f + 0.45f * Math.Min(intensity, 1.2f);
            canvas.Scale(scale);
            canvas.DrawCircle(0, 0, 46f, _res.LedBloomPaint);
            canvas.Restore();
            _res.LedBloomPaint.Shader = null;
        }

        _res.LedCorePaint.Color = GetLedHotCoreColor(colorName, (byte)Math.Clamp(intensity * 210f, 30f, 235f));
        _res.LedCorePaint.MaskFilter = ShowGlowEffects ? _res.SmallGlowFilter : null;
        canvas.DrawCircle(lx, ly, 11f, _res.LedCorePaint);
        _res.LedCorePaint.MaskFilter = null;
    }

    private void DrawToggleSwitchOverlay(SKCanvas canvas, string compId, bool isClosed, float dt)
    {
        float target = isClosed ? 1f : 0f;
        if (!_animatedSwitchStates.TryGetValue(compId, out float t))
            t = target;

        if (MathF.Abs(t - target) > 0.005f)
        {
            t += (target - t) * Math.Min(1f, dt * 18f);
            _animatedSwitchStates[compId] = t;
            _needsNextAnimFrame = true;
        }
        else
        {
            t = target;
            _animatedSwitchStates[compId] = t;
        }

        float hx = 40f, hy = 30f;
        float tipX = 28f + 24f * t;
        float tipY = 25f - 3.5f * MathF.Sin(t * MathF.PI);

        _res.SwitchLeverPaint.Color = LerpColor(new SKColor(0x94, 0xA3, 0xB8), new SKColor(0x4A, 0xDE, 0x80), t);
        canvas.DrawLine(hx, hy, tipX, tipY, _res.SwitchLeverPaint);
        canvas.DrawCircle(hx, hy, 5f, _res.SwitchHubPaint);
        _res.ButtonPlungerPaint.Color = LerpColor(new SKColor(0x47, 0x55, 0x69), new SKColor(0x22, 0xC5, 0x5E), t);
        canvas.DrawCircle(tipX, tipY, 3.6f, _res.ButtonPlungerPaint);
    }

    private void DrawPushButtonOverlay(SKCanvas canvas, string compId, bool isPressed, float dt)
    {
        float target = isPressed ? 1f : 0f;
        if (!_animatedSwitchStates.TryGetValue(compId, out float t))
            t = target;

        if (MathF.Abs(t - target) > 0.005f)
        {
            t += (target - t) * Math.Min(1f, dt * 22f);
            _animatedSwitchStates[compId] = t;
            _needsNextAnimFrame = true;
        }
        else
        {
            t = target;
            _animatedSwitchStates[compId] = t;
        }

        float r = 7f + 2.2f * t;
        _res.ButtonPlungerPaint.Color = LerpColor(new SKColor(0x47, 0x55, 0x69), new SKColor(0x00, 0xE5, 0xFF), t);
        _res.ButtonPlungerPaint.MaskFilter = (t > 0.1f && ShowGlowEffects) ? _res.PinGlowFilter : null;
        canvas.DrawCircle(40f, 30f, r, _res.ButtonPlungerPaint);
        _res.ButtonPlungerPaint.MaskFilter = null;

        if (t > 0.25f)
        {
            _res.DcHaloPaint.Color = new SKColor(0x00, 0xE5, 0xFF, (byte)(150 * t));
            canvas.DrawCircle(40f, 30f, 12f + 3f * t, _res.DcHaloPaint);
        }
    }

    private void DrawPotentiometerOverlay(SKCanvas canvas, double position)
    {
        double clamped = Math.Clamp(position, 0.0, 1.0);
        float sweepDeg = (float)(clamped * 270.0);
        var arcRect = new SKRect(31f, 17f, 69f, 55f);
        canvas.DrawArc(arcRect, -225f, sweepDeg, false, _res.PotArcPaint);

        double angleDeg = -135.0 + clamped * 270.0 - 90.0;
        double rad = angleDeg * Math.PI / 180.0;
        float cx = 50f, cy = 36f;
        float nx = cx + (float)(Math.Cos(rad) * 11.5);
        float ny = cy + (float)(Math.Sin(rad) * 11.5);
        canvas.DrawLine(cx, cy, nx, ny, _res.PotNeedlePaint);
    }

    private void DrawServoHornOverlay(SKCanvas canvas, string compId, double angleDeg, float dt)
    {
        float target = (float)Math.Clamp(angleDeg, 0.0, 180.0);
        if (!_animatedServoAngles.TryGetValue(compId, out float current))
            current = target;

        if (MathF.Abs(current - target) > 0.25f)
        {
            current += (target - current) * Math.Min(1f, dt * 14f);
            _animatedServoAngles[compId] = current;
            _needsNextAnimFrame = true;
        }
        else
        {
            current = target;
            _animatedServoAngles[compId] = current;
        }

        float cx = 78f, cy = 39f;
        var gaugeRect = new SKRect(cx - 21f, cy - 21f, cx + 21f, cy + 21f);
        canvas.DrawArc(gaugeRect, -180f, current, false, _res.ServoGaugePaint);

        float angle = current - 90f;
        canvas.Save();
        canvas.Translate(cx, cy);
        canvas.RotateDegrees(angle);

        canvas.DrawPath(_res.HornPath, _res.ServoHornPaint);
        canvas.DrawPath(_res.HornPath, _res.ServoHubPaint);
        canvas.DrawCircle(0, 0, 4.5f, _res.SwitchHubPaint);
        canvas.DrawCircle(0, -25f, 1.6f, _res.SwitchHubPaint);
        canvas.DrawCircle(0, -18f, 1.6f, _res.SwitchHubPaint);
        canvas.Restore();
    }

    private void DrawLcdOverlay(SKCanvas canvas, ElectronicComponent comp, ComponentRuntimeState? state)
    {
        bool lit = state?.LcdBacklightOn ?? false;
        string color = comp.GetString(ComponentPropertyKeys.Color, "Green");
        if (lit)
        {
            _res.LcdBacklightPaint.Color = string.Equals(color, "Blue", StringComparison.OrdinalIgnoreCase)
                ? new SKColor(0x02, 0x84, 0xC7, 235)
                : new SKColor(0x84, 0xCC, 0x16, 225);
            canvas.DrawRoundRect(new SKRect(39, 41, 301, 111), 3, 3, _res.LcdBacklightPaint);
        }

        if (state?.LcdLines is not null && state.LcdLines.Count >= 2)
        {
            _res.LcdCharPaint.Color = string.Equals(color, "Blue", StringComparison.OrdinalIgnoreCase) && lit
                ? new SKColor(0xF8, 0xFA, 0xFC)
                : new SKColor(0x0A, 0x1A, 0x05);
            canvas.DrawText(state.LcdLines[0] ?? "", 48f, 69f, SKTextAlign.Left, _res.LcdFont, _res.LcdCharPaint);
            canvas.DrawText(state.LcdLines[1] ?? "", 48f, 96f, SKTextAlign.Left, _res.LcdFont, _res.LcdCharPaint);
        }
    }

    private void DrawArduinoLedsOverlay(SKCanvas canvas, ComponentRuntimeState? state)
    {
        bool pwr = (state?.PowerLedOn ?? false) || IsSimulationRunning;
        if (pwr)
            DrawSmallSmdGlow(canvas, 310f, 75.5f, new SKColor(0x22, 0xC5, 0x5E), "Green");
        if (state?.Pin13LedOn == true)
            DrawSmallSmdGlow(canvas, 124f, 62.5f, new SKColor(0xF5, 0x9E, 0x0B), "Amber");
        if (state?.TxLedOn == true)
            DrawSmallSmdGlow(canvas, 124f, 78.5f, new SKColor(0xFB, 0xBF, 0x24), "Amber");
        if (state?.RxLedOn == true)
            DrawSmallSmdGlow(canvas, 124f, 94.5f, new SKColor(0xFB, 0xBF, 0x24), "Amber");
    }

    private void DrawSmallSmdGlow(SKCanvas canvas, float cx, float cy, SKColor core, string shaderKey)
    {
        if (_res.LedBloomShaders.TryGetValue(shaderKey, out var shader))
        {
            _res.LedBloomPaint.Shader = shader;
            _res.LedBloomPaint.Color = new SKColor(255, 255, 255, 195);
            canvas.Save();
            canvas.Translate(cx, cy);
            canvas.Scale(0.45f);
            canvas.DrawCircle(0, 0, 28f, _res.LedBloomPaint);
            canvas.Restore();
            _res.LedBloomPaint.Shader = null;
        }
        _res.ArduinoLedPaint.Color = core;
        canvas.DrawRect(cx - 4.5f, cy - 2.5f, 9f, 5f, _res.ArduinoLedPaint);
    }

    private void DrawComponentUprightLabel(SKCanvas canvas, ElectronicComponent comp, ComponentRuntimeState? state)
    {
        float cx = (float)(comp.X + comp.Width * 0.5);
        float bottomY = (float)(comp.Y + comp.Height + 13);

        string label = comp.Designator;
        if (comp.TypeId == "resistor")
            label = $"{comp.Designator} ({ResistorColorCodec.FormatOhms(comp.GetDouble(ComponentPropertyKeys.ResistanceOhms, 220))})";
        else if (comp.TypeId == "dc_source")
            label = $"{comp.Designator} ({comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5):0.##}V)";
        else if (comp.TypeId == "potentiometer")
        {
            double pct = comp.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5) * 100.0;
            label = $"{comp.Designator} ({pct:0}%)";
        }
        else if (state?.IsBurnedOut == true)
            label = $"{comp.Designator} [BURNED!]";
        else if (comp.TypeId == "servo_sg90" && IsSimulationRunning)
            label = $"{comp.Designator} ({state?.ServoAngleDeg ?? 90:0}\u00B0)";

        _res.ComponentLabelPaint.Color = state?.IsBurnedOut == true
            ? new SKColor(0xF8, 0x71, 0x71)
            : new SKColor(0xCB, 0xD5, 0xE1);
        canvas.DrawText(label, cx, bottomY, SKTextAlign.Center, _res.DesignatorFont, _res.ComponentLabelPaint);
    }

    private void DrawProbes(SKCanvas canvas)
    {
        float beaconPulse = IsSimulationRunning ? (0.5f + 0.5f * MathF.Sin((float)_pulseTimeSec * 6f)) : 0f;
        foreach (var probe in _document.Probes)
        {
            float px = (float)probe.WorldX;
            float py = (float)probe.WorldY;

            var color = SKColor.TryParse(probe.ColorHex, out var parsed)
                ? parsed
                : new SKColor(0x38, 0xBD, 0xF8);

            if (IsSimulationRunning)
            {
                _res.DcHaloPaint.Color = new SKColor(color.Red, color.Green, color.Blue, (byte)(150 * (1f - beaconPulse)));
                canvas.DrawCircle(px, py, 4.5f + beaconPulse * 6.5f, _res.DcHaloPaint);
            }

            _res.ProbeBadgePaint.Color = color;
            canvas.DrawLine(px, py, px + 10f, py - 14f, _res.SelectionBoxPaint);
            canvas.DrawCircle(px, py, 3.8f, _res.ProbeBadgePaint);
            canvas.DrawRoundRect(new SKRect(px + 8f, py - 26f, px + 44f, py - 10f), 4f, 4f, _res.ProbeBadgePaint);
            canvas.DrawText(probe.Label, px + 26f, py - 14.5f, SKTextAlign.Center, _res.ProbeFont, _res.ProbeTextPaint);
        }
    }

    private void DrawHoverPinRing(SKCanvas canvas)
    {
        if (!_isRoutingWire && ActiveTool != CanvasInteractionTool.Wire) return;
        var pin = FindPinAtWorld(_wireCursorWorld, 12.0);
        if (pin is null) return;
        var comp = _document.FindComponent(pin.ComponentId);
        var pos = comp?.TryGetPinWorldPosition(pin.PinName);
        if (pos is null) return;

        float ringPulse = 6.2f + 1.4f * MathF.Sin((float)_pulseTimeSec * 8f);
        canvas.DrawCircle((float)pos.Value.X, (float)pos.Value.Y, ringPulse, _res.SelectionBoxPaint);
    }

    private void DrawHoverTooltip(SKCanvas canvas, float viewW, float viewH, float zoom, float panX, float panY)
    {
        if (!ShowPinNamesOnHover || !_hasHoverInfo || string.IsNullOrEmpty(_hoverLabel)) return;

        float sx = (float)(_hoverWorld.X * zoom + panX) + 14f;
        float sy = (float)(_hoverWorld.Y * zoom + panY) - 28f;

        float textW = _res.TooltipFont.MeasureText(_hoverLabel);
        float boxW = textW + 18f;
        float boxH = 26f;

        if (sx + boxW > viewW - 8f) sx = viewW - boxW - 8f;
        if (sy < 8f) sy = 16f;
        if (sy + boxH > viewH - 8f) sy = viewH - boxH - 8f;

        var rect = new SKRect(sx, sy, sx + boxW, sy + boxH);
        canvas.DrawRoundRect(rect, 6f, 6f, _res.TooltipBgPaint);
        canvas.DrawRoundRect(rect, 6f, 6f, _res.TooltipBorderPaint);
        canvas.DrawText(_hoverLabel, sx + 9f, sy + 17f, SKTextAlign.Left, _res.TooltipFont, _res.TooltipTextPaint);
    }

    private void SpawnSmokeParticle(float wx, float wy)
    {
        ref var p = ref _smokePool[_smokeCursor];
        _smokeCursor = (_smokeCursor + 1) % _smokePool.Length;
        p.Active = true;
        p.X = wx + (NextRandom01() - 0.5f) * 8f;
        p.Y = wy - 4f;
        p.Vx = (NextRandom01() - 0.5f) * 18f;
        p.Vy = -26f - NextRandom01() * 24f;
        p.Age = 0f;
        p.MaxAge = 0.9f + NextRandom01() * 0.7f;
        p.Radius = 3.5f + NextRandom01() * 4.5f;
    }

    private void UpdateAndDrawSmokeParticles(SKCanvas canvas, float dt)
    {
        for (int i = 0; i < _smokePool.Length; i++)
        {
            ref var p = ref _smokePool[i];
            if (!p.Active) continue;

            p.Age += dt;
            if (p.Age >= p.MaxAge)
            {
                p.Active = false;
                continue;
            }

            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            float t = p.Age / p.MaxAge;
            byte alpha = (byte)Math.Clamp((1f - t) * 165f, 0f, 165f);
            _res.SmokeParticlePaint.Color = t < 0.25f
                ? new SKColor(251, 146, 60, alpha)
                : new SKColor(148, 163, 184, alpha);
            canvas.DrawCircle(p.X, p.Y, p.Radius * (1f + t * 1.1f), _res.SmokeParticlePaint);
        }
    }

    private float NextRandom01()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFF) / 16777216f;
    }

#pragma warning disable CS0618 // Mutate pre-allocated SKPath in-place to guarantee zero per-frame native allocations
    private static void BuildRoundedWirePath(SKPath path, IReadOnlyList<Point2D> pts, float cornerRadius)
    {
        path.Reset();
        if (pts.Count < 2) return;

        path.MoveTo((float)pts[0].X, (float)pts[0].Y);
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var prev = pts[i - 1];
            var curr = pts[i];
            var next = pts[i + 1];

            double d1 = curr.DistanceTo(prev);
            double d2 = curr.DistanceTo(next);
            float r = (float)Math.Min(cornerRadius, Math.Min(d1, d2) * 0.45);
            if (r < 0.5f)
            {
                path.LineTo((float)curr.X, (float)curr.Y);
                continue;
            }

            float ux1 = (float)((prev.X - curr.X) / d1);
            float uy1 = (float)((prev.Y - curr.Y) / d1);
            float ux2 = (float)((next.X - curr.X) / d2);
            float uy2 = (float)((next.Y - curr.Y) / d2);

            path.LineTo((float)curr.X + ux1 * r, (float)curr.Y + uy1 * r);
            path.QuadTo((float)curr.X, (float)curr.Y, (float)curr.X + ux2 * r, (float)curr.Y + uy2 * r);
        }
        path.LineTo((float)pts[^1].X, (float)pts[^1].Y);
    }
#pragma warning restore CS0618

    private static SKColor InterpolateVoltageColor(double volts)
    {
        if (volts <= 0.1)
            return new SKColor(0x52, 0x73, 0x99); // Cool slate-blue

        if (volts <= 2.5)
        {
            float t = (float)(volts / 2.5);
            return LerpColor(new SKColor(0x52, 0x73, 0x99), new SKColor(0x22, 0xD3, 0xEE), t); // Slate-blue -> Cyan
        }

        float t2 = (float)Math.Clamp((volts - 2.5) / 2.5, 0.0, 1.0);
        return LerpColor(new SKColor(0x22, 0xD3, 0xEE), new SKColor(0xF5, 0x9E, 0x0B), t2); // Cyan -> Bright Amber
    }

    private static SKColor LerpColor(SKColor a, SKColor b, float t)
    {
        return new SKColor(
            (byte)(a.Red + (b.Red - a.Red) * t),
            (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t),
            255);
    }

    private static SKColor GetLedHotCoreColor(string color, byte alpha) => color.ToLowerInvariant() switch
    {
        "green" => new SKColor(160, 255, 190, alpha),
        "blue" => new SKColor(170, 220, 255, alpha),
        "yellow" => new SKColor(255, 252, 175, alpha),
        _ => new SKColor(255, 150, 150, alpha)
    };

    // ==================== INPUT HANDLERS ====================

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var props = e.GetCurrentPoint(this).Properties;
        var screenPt = e.GetPosition(this);
        var worldPt = ScreenToWorld(screenPt);
        CursorWorldMoved?.Invoke(worldPt);
        var snappedWorld = LogicalGrid.Snap(worldPt);
        _lastPointerScreen = screenPt;

        if (props.IsMiddleButtonPressed || (_spaceHeld && props.IsLeftButtonPressed))
        {
            e.Pointer.Capture(this);
            _isPanning = true;
            e.Handled = true;
            return;
        }

        if (props.IsRightButtonPressed)
        {
            if (_isRoutingWire)
            {
                CancelWireRouting();
                e.Handled = true;
                return;
            }
            e.Pointer.Capture(this);
            _isPanning = true;
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        // Pending palette click-placement mode
        if (!string.IsNullOrEmpty(PendingPlacementTypeId))
        {
            PlaceNewComponent(PendingPlacementTypeId, snappedWorld);
            PendingPlacementTypeId = null;
            PendingPlacementCompleted?.Invoke(null);
            e.Handled = true;
            return;
        }

        // Probe tool
        if (ActiveTool == CanvasInteractionTool.Probe)
        {
            var pin = FindPinAtWorld(worldPt, 11.0);
            if (pin is not null)
            {
                var comp = _document.FindComponent(pin.ComponentId);
                var pPos = comp?.TryGetPinWorldPosition(pin.PinName) ?? snappedWorld;
                ProbeRequested?.Invoke(ProbeTargetKind.Pin, pin.Key, pPos);
                e.Handled = true;
                return;
            }

            var wire = FindWireAtWorld(worldPt, 8.0, out var closestPt);
            if (wire is not null)
            {
                ProbeRequested?.Invoke(ProbeTargetKind.Wire, wire.Id, LogicalGrid.Snap(closestPt));
                e.Handled = true;
                return;
            }
            return;
        }

        // Active wire routing step
        if (_isRoutingWire)
        {
            var targetPin = FindPinAtWorld(worldPt, 12.0);
            if (targetPin is not null)
            {
                var targetComp = _document.FindComponent(targetPin.ComponentId);
                var endPos = targetComp?.TryGetPinWorldPosition(targetPin.PinName) ?? snappedWorld;
                CommitWire(endPos, targetPin);
                e.Handled = true;
                return;
            }

            var targetWire = FindWireAtWorld(worldPt, 8.0, out var hitPoint);
            if (targetWire is not null && _wireWaypoints.Count >= 1)
            {
                CommitWire(LogicalGrid.Snap(hitPoint), null);
                e.Handled = true;
                return;
            }

            // Add elbow/waypoint
            var elbow = OrthogonalRouter.Route(_wireWaypoints[^1], snappedWorld, _wireHorizontalFirst);
            for (int i = 1; i < elbow.Count; i++)
                _wireWaypoints.Add(elbow[i]);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Pin click starts wire in Wire OR Select mode
        var startPin = FindPinAtWorld(worldPt, 11.0);
        if (startPin is not null)
        {
            var comp = _document.FindComponent(startPin.ComponentId);
            var startPos = comp?.TryGetPinWorldPosition(startPin.PinName) ?? snappedWorld;
            StartWireRouting(startPos, startPin);
            e.Handled = true;
            return;
        }

        if (ActiveTool == CanvasInteractionTool.Wire)
        {
            var startWire = FindWireAtWorld(worldPt, 8.0, out var hitPt);
            if (startWire is not null)
            {
                StartWireRouting(LogicalGrid.Snap(hitPt), null);
                e.Handled = true;
                return;
            }
            StartWireRouting(snappedWorld, null);
            e.Handled = true;
            return;
        }

        // Check component hit
        var hitComp = FindComponentAtWorld(worldPt);
        if (hitComp is not null)
        {
            SelectComponent(hitComp.Id);

            bool isCustomSwitch = string.Equals(hitComp.GetString(ComponentPropertyKeys.SimBehavior), "switch", StringComparison.OrdinalIgnoreCase);
            if (IsSimulationRunning && (hitComp.IsInteractive || isCustomSwitch))
            {
                if (hitComp.TypeId == "toggle_switch" || isCustomSwitch)
                {
                    bool next = !hitComp.GetBool(ComponentPropertyKeys.IsClosed, true);
                    hitComp.SetBool(ComponentPropertyKeys.IsClosed, next);
                    InteractiveComponentAdjusted?.Invoke(hitComp);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                if (hitComp.TypeId == "push_button")
                {
                    e.Pointer.Capture(this);
                    _pressedButton = hitComp;
                    hitComp.SetBool(ComponentPropertyKeys.IsClosed, true);
                    InteractiveComponentAdjusted?.Invoke(hitComp);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                if (hitComp.TypeId == "potentiometer")
                {
                    e.Pointer.Capture(this);
                    _draggingPot = hitComp;
                    _potDragStartY = screenPt.Y;
                    _potDragStartPos = hitComp.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5);
                    e.Handled = true;
                    return;
                }
            }

            e.Pointer.Capture(this);
            _draggingComponent = hitComp;
            _dragOffsetWorld = new Point2D(worldPt.X - hitComp.X, worldPt.Y - hitComp.Y);
            _dragUndoCaptured = false;
            e.Handled = true;
            return;
        }

        // Check wire hit
        var hitWire = FindWireAtWorld(worldPt, 8.0, out _);
        if (hitWire is not null)
        {
            SelectedComponentId = null;
            SelectedWireId = hitWire.Id;
            SelectedComponentChanged?.Invoke(null);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        SelectComponent(null);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var screenPt = e.GetPosition(this);
        var worldPt = ScreenToWorld(screenPt);
        CursorWorldMoved?.Invoke(worldPt);

        if (_isPanning)
        {
            double dx = screenPt.X - _lastPointerScreen.X;
            double dy = screenPt.Y - _lastPointerScreen.Y;
            _document.ViewportPanX += dx;
            _document.ViewportPanY += dy;
            _lastPointerScreen = screenPt;
            InvalidateVisual();
            return;
        }

        if (_draggingPot is not null)
        {
            double delta = (_potDragStartY - screenPt.Y) / 140.0;
            double nextPos = Math.Clamp(_potDragStartPos + delta, 0.0, 1.0);
            _draggingPot.SetDouble(ComponentPropertyKeys.PotentiometerPosition, nextPos);
            InteractiveComponentAdjusted?.Invoke(_draggingPot);
            InvalidateVisual();
            return;
        }

        if (_draggingComponent is not null)
        {
            double rawX = worldPt.X - _dragOffsetWorld.X;
            double rawY = worldPt.Y - _dragOffsetWorld.Y;
            double newX = SnapToGrid ? LogicalGrid.Snap(rawX) : Math.Round(rawX);
            double newY = SnapToGrid ? LogicalGrid.Snap(rawY) : Math.Round(rawY);
            if (Math.Abs(newX - _draggingComponent.X) > 0.5 || Math.Abs(newY - _draggingComponent.Y) > 0.5)
            {
                if (!_dragUndoCaptured)
                {
                    BeforeDocumentMutated?.Invoke();
                    _dragUndoCaptured = true;
                }
                _draggingComponent.X = newX;
                _draggingComponent.Y = newY;
                UpdateConnectedWiresForComponent(_draggingComponent);
                RebuildJunctionCache();
                InvalidateVisual();
            }
            return;
        }

        _wireCursorWorld = SnapToGrid ? LogicalGrid.Snap(worldPt) : worldPt;
        UpdateHoverTooltip(worldPt);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishGesture();
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        FinishGesture();
    }

    private void FinishGesture()
    {

        if (_isPanning)
        {
            _isPanning = false;
            return;
        }

        if (_pressedButton is not null)
        {
            _pressedButton.SetBool(ComponentPropertyKeys.IsClosed, false);
            InteractiveComponentAdjusted?.Invoke(_pressedButton);
            _pressedButton = null;
            InvalidateVisual();
            return;
        }

        if (_draggingPot is not null)
        {
            _draggingPot = null;
            return;
        }

        if (_draggingComponent is not null)
        {
            if (_dragUndoCaptured)
                DocumentMutated?.Invoke();
            _draggingComponent = null;
            _dragUndoCaptured = false;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        var mousePos = e.GetPosition(this);
        var worldBefore = ScreenToWorld(mousePos);

        double factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        double nextZoom = Math.Clamp(_document.ViewportZoom * factor, 0.25, 4.0);
        _document.ViewportZoom = nextZoom;

        _document.ViewportPanX = mousePos.X - worldBefore.X * nextZoom;
        _document.ViewportPanY = mousePos.Y - worldBefore.Y * nextZoom;
        ZoomChanged?.Invoke(nextZoom);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.Space)
        {
            _spaceHeld = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_isRoutingWire)
            {
                CancelWireRouting();
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(PendingPlacementTypeId))
            {
                PendingPlacementTypeId = null;
                PendingPlacementCompleted?.Invoke(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Tab && _isRoutingWire)
        {
            _wireHorizontalFirst = !_wireHorizontalFirst;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.R && SelectedComponentId is not null)
        {
            RotateSelectedComponent();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Delete or Key.Back && (SelectedComponentId is not null || SelectedWireId is not null))
        {
            DeleteSelected();
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key == Key.Space)
            _spaceHeld = false;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetText() is { Length: > 0 })
            e.DragEffects = DragDropEffects.Copy;
        else
            e.DragEffects = DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        string? typeId = e.DataTransfer.TryGetText();
        if (string.IsNullOrWhiteSpace(typeId)) return;

        var world = LogicalGrid.Snap(ScreenToWorld(e.GetPosition(this)));
        PlaceNewComponent(typeId, world);
    }

    private void PlaceNewComponent(string typeId, Point2D worldCenter)
    {
        var template = ComponentCatalog.Get(typeId);
        if (template is null) return;

        BeforeDocumentMutated?.Invoke();
        string designator = _document.NextDesignator(template.DesignatorPrefix);
        double x = LogicalGrid.Snap(worldCenter.X - template.OriginX);
        double y = LogicalGrid.Snap(worldCenter.Y - template.OriginY);
        var comp = ComponentCatalog.Create(typeId, designator, x, y);
        _document.Components.Add(comp);
        SelectComponent(comp.Id);
        DocumentMutated?.Invoke();
        InvalidateVisual();
    }

    private void StartWireRouting(Point2D startWorld, PinRef? startPin)
    {
        _isRoutingWire = true;
        _wireStartPin = startPin;
        _wireWaypoints.Clear();
        _wireWaypoints.Add(LogicalGrid.Snap(startWorld));
        _wireCursorWorld = LogicalGrid.Snap(startWorld);
        StatusHintChanged?.Invoke("Routing wire: click target pin/wire (Tab flips corner, Esc cancels)");
        InvalidateVisual();
    }

    private void CancelWireRouting()
    {
        _isRoutingWire = false;
        _wireStartPin = null;
        _wireWaypoints.Clear();
        StatusHintChanged?.Invoke("Ready");
        InvalidateVisual();
    }

    private void CommitWire(Point2D endWorld, PinRef? endPin)
    {
        if (_wireWaypoints.Count == 0)
        {
            CancelWireRouting();
            return;
        }

        if (_wireStartPin is not null && endPin is not null &&
            string.Equals(_wireStartPin.Key, endPin.Key, StringComparison.Ordinal))
        {
            CancelWireRouting();
            return;
        }

        var full = new List<Point2D>(_wireWaypoints);
        var tail = OrthogonalRouter.Route(_wireWaypoints[^1], endWorld, _wireHorizontalFirst);
        for (int i = 1; i < tail.Count; i++)
            full.Add(tail[i]);

        var simplified = OrthogonalRouter.SimplifyCollinear(full);
        if (simplified.Count >= 2 && simplified[0].DistanceTo(simplified[^1]) > 1.0)
        {
            BeforeDocumentMutated?.Invoke();
            _document.Wires.Add(new Wire
            {
                StartPin = _wireStartPin,
                EndPin = endPin,
                Points = simplified
            });
            RebuildJunctionCache();
            DocumentMutated?.Invoke();
        }

        CancelWireRouting();
    }

    private void UpdateConnectedWiresForComponent(ElectronicComponent comp)
    {
        foreach (var wire in _document.Wires)
        {
            if (wire.Points.Count < 2) continue;

            if (wire.StartPin is not null && string.Equals(wire.StartPin.ComponentId, comp.Id, StringComparison.Ordinal))
            {
                var p = comp.TryGetPinWorldPosition(wire.StartPin.PinName);
                if (p is not null)
                {
                    if (wire.Points.Count == 2 || wire.Points.Count == 3)
                        wire.Points = OrthogonalRouter.Route(p.Value, wire.Points[^1], true);
                    else
                        wire.Points[0] = p.Value;
                }
            }

            if (wire.EndPin is not null && string.Equals(wire.EndPin.ComponentId, comp.Id, StringComparison.Ordinal))
            {
                var p = comp.TryGetPinWorldPosition(wire.EndPin.PinName);
                if (p is not null)
                {
                    if (wire.Points.Count == 2 || wire.Points.Count == 3)
                        wire.Points = OrthogonalRouter.Route(wire.Points[0], p.Value, true);
                    else
                        wire.Points[^1] = p.Value;
                }
            }
        }
    }

    private void RebuildJunctionCache()
    {
        _junctionDotsCache.Clear();
        var endpointCounts = new Dictionary<(int x, int y), int>();

        foreach (var wire in _document.Wires)
        {
            if (wire.Points.Count < 2) continue;
            AddEndpointCount(wire.Points[0]);
            AddEndpointCount(wire.Points[^1]);
        }

        foreach (var kv in endpointCounts)
        {
            if (kv.Value >= 3)
                _junctionDotsCache.Add(new Point2D(kv.Key.x, kv.Key.y));
        }

        // Also add T-junction dots where a wire endpoint touches an interior segment of another wire
        for (int i = 0; i < _document.Wires.Count; i++)
        {
            var w = _document.Wires[i];
            if (w.Points.Count < 2) continue;
            CheckEndpointOnOtherWires(w.Points[0], i);
            CheckEndpointOnOtherWires(w.Points[^1], i);
        }

        void AddEndpointCount(Point2D pt)
        {
            var key = ((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
            endpointCounts[key] = endpointCounts.TryGetValue(key, out int c) ? c + 1 : 1;
        }

        void CheckEndpointOnOtherWires(Point2D pt, int selfIndex)
        {
            for (int j = 0; j < _document.Wires.Count; j++)
            {
                if (j == selfIndex) continue;
                var other = _document.Wires[j];
                for (int k = 0; k < other.Points.Count - 1; k++)
                {
                    var a = other.Points[k];
                    var b = other.Points[k + 1];
                    if (pt.DistanceTo(a) < 1.0 || pt.DistanceTo(b) < 1.0) continue;
                    if (OrthogonalRouter.IsPointOnSegment(pt, a, b, 1.5))
                    {
                        _junctionDotsCache.Add(pt);
                        return;
                    }
                }
            }
        }
    }

    private void UpdateHoverTooltip(Point2D worldPt)
    {
        _hoverPinKey = null;
        _hoverWireId = null;
        _hasHoverInfo = false;

        var pin = FindPinAtWorld(worldPt, 11.0);
        if (pin is not null)
        {
            _hoverPinKey = pin.Key;
            var comp = _document.FindComponent(pin.ComponentId);
            _hoverWorld = comp?.TryGetPinWorldPosition(pin.PinName) ?? worldPt;

            _snapshot.PinVoltages.TryGetValue(pin.Key, out double v);
            _snapshot.PinCurrents.TryGetValue(pin.Key, out double a);
            _snapshot.PinToNetMap.TryGetValue(pin.Key, out var net);

            _hoverLabel = IsSimulationRunning || _snapshot.SimTimeSeconds > 0
                ? $"{comp?.Designator}.{pin.PinName} [{net ?? "NC"}]  {v:0.00} V | {a * 1000.0:+0.00;-0.00;0.00} mA"
                : $"{comp?.Designator}.{pin.PinName}";
            _hasHoverInfo = true;
            return;
        }

        var wire = FindWireAtWorld(worldPt, 8.0, out var closest);
        if (wire is not null)
        {
            _hoverWireId = wire.Id;
            _hoverWorld = closest;
            _snapshot.WireToNetMap.TryGetValue(wire.Id, out var net);
            double v = 0;
            if (net is not null) _snapshot.NetVoltages.TryGetValue(net, out v);
            _snapshot.WireCurrents.TryGetValue(wire.Id, out double a);

            _hoverLabel = IsSimulationRunning || _snapshot.SimTimeSeconds > 0
                ? $"{net ?? "Wire"}  {v:0.00} V | {Math.Abs(a) * 1000.0:0.00} mA"
                : $"Wire ({net ?? "Unassigned"})";
            _hasHoverInfo = true;
        }
    }

    private PinRef? FindPinAtWorld(Point2D worldPt, double radius)
    {
        double bestDist = radius;
        PinRef? best = null;
        foreach (var comp in _document.Components)
        {
            foreach (var pin in comp.Pins)
            {
                var pos = comp.GetPinWorldPosition(pin);
                double d = pos.DistanceTo(worldPt);
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = new PinRef(comp.Id, pin.Name);
                }
            }
        }
        return best;
    }

    private Wire? FindWireAtWorld(Point2D worldPt, double tolerance, out Point2D closestPoint)
    {
        double bestDist = tolerance;
        Wire? best = null;
        closestPoint = worldPt;

        foreach (var wire in _document.Wires)
        {
            for (int i = 0; i < wire.Points.Count - 1; i++)
            {
                double d = OrthogonalRouter.DistanceToSegment(worldPt, wire.Points[i], wire.Points[i + 1], out var closest);
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = wire;
                    closestPoint = closest;
                }
            }
        }
        return best;
    }

    private ElectronicComponent? FindComponentAtWorld(Point2D worldPt)
    {
        for (int i = _document.Components.Count - 1; i >= 0; i--)
        {
            var c = _document.Components[i];
            double dx = (worldPt.X - c.X) - c.OriginX;
            double dy = (worldPt.Y - c.Y) - c.OriginY;
            int inv = (360 - LogicalGrid.NormalizeRotation(c.Rotation)) % 360;
            (double rx, double ry) = inv switch
            {
                90 => (-dy, dx),
                180 => (-dx, -dy),
                270 => (dy, -dx),
                _ => (dx, dy)
            };
            double lx = c.OriginX + rx;
            double ly = c.OriginY + ry;

            if (lx >= 0 && lx <= c.Width && ly >= 0 && ly <= c.Height)
                return c;
        }
        return null;
    }

    public void Dispose()
    {
        _res.Dispose();
    }
}
