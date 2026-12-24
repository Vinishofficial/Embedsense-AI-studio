using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ElectroFlow.Core.Import;
using SkiaSharp;

namespace ElectroFlow.App.Controls;

/// <summary>
/// Interactive zero-allocation 60 FPS SkiaSharp 3D CAD & PCB Package renderer
/// supporting orbit rotation, zoom, solid material shading, and wireframe modes.
/// </summary>
public sealed class Model3DPreviewControl : Control, IDisposable
{
    private struct ProjectedTri
    {
        public float X0, Y0, X1, Y1, X2, Y2;
        public float Depth;
        public SKColor FillColor;
    }

    private sealed class Preview3DDrawOp : ICustomDrawOperation
    {
        private readonly Model3DPreviewControl _owner;
        public Rect Bounds { get; }

        public Preview3DDrawOp(Model3DPreviewControl owner, Rect bounds)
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

    private static readonly Comparer<ProjectedTri> DepthComparer =
        Comparer<ProjectedTri>.Create((a, b) => a.Depth.CompareTo(b.Depth));

    // Pre-allocated Skia resources (zero per-frame allocations)
    private readonly SKPaint _bgPaint = new() { Color = new SKColor(0x05, 0x09, 0x11), Style = SKPaintStyle.Fill };
    private readonly SKPaint _floorPaint = new() { Color = new SKColor(0x16, 0x22, 0x35), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
    private readonly SKPaint _facePaint = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
    private readonly SKPaint _edgePaint = new() { Color = new SKColor(0x22, 0xD3, 0xEE, 185), Style = SKPaintStyle.Stroke, StrokeWidth = 1.1f, IsAntialias = true };
    private readonly SKPaint _hudPaint = new() { Color = new SKColor(0xCB, 0xD5, 0xE1), IsAntialias = true };
    private readonly SKTypeface _hudTypeface;
    private readonly SKFont _hudFont;
    private readonly SKPath _triPath = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private ProjectedTri[] _projPool = new ProjectedTri[4096];

    private Model3DMesh _mesh = new();
    private double _lastTimeSec;
    private float _yawRad = 0.65f;
    private float _pitchRad = 0.48f;
    private float _zoom = 1.1f;
    private bool _autoRotate = true;
    private bool _wireframeOnly;
    private bool _dragging;
    private Point _lastPointer;
    private bool _animScheduled;

    public Model3DPreviewControl()
    {
        ClipToBounds = true;
        _hudTypeface = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold) ?? SKTypeface.Default;
        _hudFont = new SKFont(_hudTypeface, 10.5f);
    }

    public Model3DMesh Mesh
    {
        get => _mesh;
        set
        {
            _mesh = value ?? new Model3DMesh();
            if (_mesh.Triangles.Count > _projPool.Length)
                _projPool = new ProjectedTri[_mesh.Triangles.Count];
            InvalidateVisual();
        }
    }

    public bool AutoRotate
    {
        get => _autoRotate;
        set
        {
            _autoRotate = value;
            if (value) ScheduleNextFrame();
            InvalidateVisual();
        }
    }

    public bool WireframeOnly
    {
        get => _wireframeOnly;
        set
        {
            _wireframeOnly = value;
            InvalidateVisual();
        }
    }

    public void ResetCamera()
    {
        _yawRad = 0.65f;
        _pitchRad = 0.48f;
        _zoom = 1.1f;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_autoRotate) ScheduleNextFrame();
    }

    private void ScheduleNextFrame()
    {
        if (_animScheduled) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        _animScheduled = true;
        topLevel.RequestAnimationFrame(_ =>
        {
            _animScheduled = false;
            InvalidateVisual();
            if (_autoRotate && VisualRoot is not null)
                ScheduleNextFrame();
        });
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new Preview3DDrawOp(this, new Rect(0, 0, Bounds.Width, Bounds.Height)));
    }

    private void RenderSkia(SKCanvas canvas, float width, float height)
    {
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastTimeSec, 0.001, 0.05);
        _lastTimeSec = now;

        if (_autoRotate && !_dragging)
            _yawRad += dt * 0.62f;

        canvas.DrawRect(0, 0, width, height, _bgPaint);
        if (width < 20 || height < 20) return;

        float scale = Math.Min(width, height) * 0.42f * _zoom;
        float cx = width * 0.5f;
        float cy = height * 0.53f;

        var rot = Matrix4x4.CreateRotationY(_yawRad) * Matrix4x4.CreateRotationX(_pitchRad);
        var lightDir = Vector3.Normalize(new Vector3(0.45f, 0.85f, 0.65f));

        // Reference ground grid
        for (int g = -3; g <= 3; g++)
        {
            float p = g * 0.35f;
            DrawProjectedLine(canvas, new Vector3(-1.05f, -0.35f, p), new Vector3(1.05f, -0.35f, p), rot, scale, cx, cy, _floorPaint);
            DrawProjectedLine(canvas, new Vector3(p, -0.35f, -1.05f), new Vector3(p, -0.35f, 1.05f), rot, scale, cx, cy, _floorPaint);
        }

        if (!_wireframeOnly && _mesh.Triangles.Count > 0)
        {
            int count = _mesh.Triangles.Count;
            if (count > _projPool.Length)
                _projPool = new ProjectedTri[count];

            int valid = 0;
            for (int i = 0; i < count; i++)
            {
                var tri = _mesh.Triangles[i];
                var a = Vector3.Transform(tri.A, rot);
                var b = Vector3.Transform(tri.B, rot);
                var c = Vector3.Transform(tri.C, rot);
                var n = Vector3.TransformNormal(tri.Normal, rot);

                float p0x = ProjectX(a, scale, cx);
                float p0y = ProjectY(a, scale, cy);
                float p1x = ProjectX(b, scale, cx);
                float p1y = ProjectY(b, scale, cy);
                float p2x = ProjectX(c, scale, cx);
                float p2y = ProjectY(c, scale, cy);

                float ndotl = MathF.Abs(Vector3.Dot(Vector3.Normalize(n.LengthSquared() > 1e-6f ? n : Vector3.UnitY), lightDir));
                float shade = 0.32f + 0.68f * ndotl;

                _projPool[valid++] = new ProjectedTri
                {
                    X0 = p0x, Y0 = p0y,
                    X1 = p1x, Y1 = p1y,
                    X2 = p2x, Y2 = p2y,
                    Depth = (a.Z + b.Z + c.Z) / 3f,
                    FillColor = ShadeMaterial(tri.Material, shade)
                };
            }

            Array.Sort(_projPool, 0, valid, DepthComparer);

            for (int i = 0; i < valid; i++)
            {
                ref readonly var t = ref _projPool[i];
                _triPath.Reset();
                _triPath.MoveTo(t.X0, t.Y0);
                _triPath.LineTo(t.X1, t.Y1);
                _triPath.LineTo(t.X2, t.Y2);
                _triPath.Close();

                _facePaint.Color = t.FillColor;
                canvas.DrawPath(_triPath, _facePaint);
            }
        }

        // Draw wireframe edges (either wireframe mode or CAD STEP structural edges)
        if (_wireframeOnly || _mesh.Triangles.Count <= 12)
        {
            _edgePaint.Color = _wireframeOnly
                ? new SKColor(0x38, 0xBD, 0xF8, 210)
                : new SKColor(0x94, 0xA3, 0xB8, 170);

            int edgeLimit = Math.Min(_mesh.WireEdges.Count, 3500);
            for (int i = 0; i < edgeLimit; i++)
            {
                var edge = _mesh.WireEdges[i];
                DrawProjectedLine(canvas, edge.Start, edge.End, rot, scale, cx, cy, _edgePaint);
            }
        }

        // Compact 3D telemetry HUD
        string hudTop = $"{_mesh.SourceName}  •  {_mesh.FormatLabel}";
        string hudBot = _mesh.RawSizeMm.LengthSquared() > 0.001f
            ? $"Size: {_mesh.RawSizeMm.X:0.##} x {_mesh.RawSizeMm.Y:0.##} x {_mesh.RawSizeMm.Z:0.##} mm  |  Tris: {_mesh.Triangles.Count}  |  Drag: Orbit  Wheel: Zoom"
            : $"Tris: {_mesh.Triangles.Count}  |  Drag: Orbit  Wheel: Zoom";

        _hudPaint.Color = new SKColor(0x38, 0xBD, 0xF8);
        canvas.DrawText(hudTop, 10f, 17f, SKTextAlign.Left, _hudFont, _hudPaint);
        _hudPaint.Color = new SKColor(0x94, 0xA3, 0xB8);
        canvas.DrawText(hudBot, 10f, height - 9f, SKTextAlign.Left, _hudFont, _hudPaint);

        if (_autoRotate && !_animScheduled)
            ScheduleNextFrame();
    }

    private static void DrawProjectedLine(SKCanvas canvas, Vector3 p0, Vector3 p1, Matrix4x4 rot, float scale, float cx, float cy, SKPaint paint)
    {
        var a = Vector3.Transform(p0, rot);
        var b = Vector3.Transform(p1, rot);
        canvas.DrawLine(ProjectX(a, scale, cx), ProjectY(a, scale, cy), ProjectX(b, scale, cx), ProjectY(b, scale, cy), paint);
    }

    private static float ProjectX(Vector3 v, float scale, float cx)
    {
        float persp = 3.8f / Math.Max(0.8f, 3.8f - v.Z);
        return cx + v.X * scale * persp;
    }

    private static float ProjectY(Vector3 v, float scale, float cy)
    {
        float persp = 3.8f / Math.Max(0.8f, 3.8f - v.Z);
        return cy - v.Y * scale * persp;
    }

    private static SKColor ShadeMaterial(MeshMaterialRole mat, float shade)
    {
        (byte r, byte g, byte b) = mat switch
        {
            MeshMaterialRole.PcbBoard => ((byte)0x0F, (byte)0x51, (byte)0x32),
            MeshMaterialRole.CopperPad => ((byte)0xF5, (byte)0x9E, (byte)0x0B),
            MeshMaterialRole.MetalPin => ((byte)0xCB, (byte)0xD5, (byte)0xE1),
            MeshMaterialRole.EpoxyBody => ((byte)0x2A, (byte)0x31, (byte)0x3D),
            MeshMaterialRole.CeramicBody => ((byte)0xD6, (byte)0xB4, (byte)0x7C),
            MeshMaterialRole.AccentBody => ((byte)0x02, (byte)0x84, (byte)0xC7),
            MeshMaterialRole.LedLens => ((byte)0xEF, (byte)0x44, (byte)0x44),
            _ => ((byte)0x60, (byte)0xA5, (byte)0xFA)
        };
        return new SKColor(
            (byte)Math.Clamp(r * shade, 0, 255),
            (byte)Math.Clamp(g * shade, 0, 255),
            (byte)Math.Clamp(b * shade, 0, 255),
            245);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragging = true;
            _lastPointer = e.GetPosition(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var pt = e.GetPosition(this);
        float dx = (float)(pt.X - _lastPointer.X);
        float dy = (float)(pt.Y - _lastPointer.Y);
        _yawRad += dx * 0.012f;
        _pitchRad = Math.Clamp(_pitchRad + dy * 0.012f, -1.4f, 1.4f);
        _lastPointer = pt;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        float factor = e.Delta.Y > 0 ? 1.12f : 1f / 1.12f;
        _zoom = Math.Clamp(_zoom * factor, 0.35f, 3.8f);
        InvalidateVisual();
        e.Handled = true;
    }

    public void Dispose()
    {
        _bgPaint.Dispose();
        _floorPaint.Dispose();
        _facePaint.Dispose();
        _edgePaint.Dispose();
        _hudPaint.Dispose();
        _hudFont.Dispose();
        _hudTypeface.Dispose();
        _triPath.Dispose();
    }
}
