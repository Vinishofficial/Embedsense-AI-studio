using System.Numerics;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Import;

public enum MeshMaterialRole
{
    UserCadModel,
    PcbBoard,
    CopperPad,
    MetalPin,
    EpoxyBody,
    CeramicBody,
    AccentBody,
    LedLens
}

public readonly record struct MeshTriangle(
    Vector3 A,
    Vector3 B,
    Vector3 C,
    Vector3 Normal,
    MeshMaterialRole Material = MeshMaterialRole.UserCadModel);

public readonly record struct MeshEdge(Vector3 Start, Vector3 End, MeshMaterialRole Material);

/// <summary>
/// Pure .NET 3D triangle/wireframe mesh representing an electronic component or PCB 3D package.
/// </summary>
public sealed class Model3DMesh
{
    public string SourceName { get; init; } = "Package 3D";
    public string FormatLabel { get; init; } = "Procedural PCB 3D";
    public IReadOnlyList<MeshTriangle> Triangles { get; init; } = [];
    public IReadOnlyList<MeshEdge> WireEdges { get; init; } = [];
    public Vector3 RawSizeMm { get; init; }
    public int RawVertexCount { get; init; }

    public static Model3DMesh NormalizeTriangles(
        string sourceName,
        string formatLabel,
        List<(Vector3 A, Vector3 B, Vector3 C, MeshMaterialRole Material)> rawTris,
        int vertexCount = 0,
        List<(Vector3 Start, Vector3 End, MeshMaterialRole Material)>? extraEdges = null,
        bool scaleUnitsToMm = true)
    {
        if (rawTris.Count == 0)
            return new Model3DMesh { SourceName = sourceName, FormatLabel = formatLabel };

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var (a, b, c, _) in rawTris)
        {
            min = Vector3.Min(min, Vector3.Min(a, Vector3.Min(b, c)));
            max = Vector3.Max(max, Vector3.Max(a, Vector3.Max(b, c)));
        }

        Vector3 span = max - min;
        float maxDim = Math.Max(0.0001f, Math.Max(span.X, Math.Max(span.Y, span.Z)));
        Vector3 center = (min + max) * 0.5f;
        float scale = 1.65f / maxDim;

        var tris = new List<MeshTriangle>(rawTris.Count);
        foreach (var (a, b, c, mat) in rawTris)
        {
            var na = (a - center) * scale;
            var nb = (b - center) * scale;
            var nc = (c - center) * scale;
            var e1 = nb - na;
            var e2 = nc - na;
            var cross = Vector3.Cross(e1, e2);
            var n = cross.LengthSquared() > 1e-12f ? Vector3.Normalize(cross) : Vector3.UnitY;
            tris.Add(new MeshTriangle(na, nb, nc, n, mat));
        }

        var edges = new List<MeshEdge>();
        if (extraEdges is not null)
        {
            foreach (var (s, e, m) in extraEdges)
                edges.Add(new MeshEdge((s - center) * scale, (e - center) * scale, m));
        }
        else if (tris.Count <= 2500)
        {
            foreach (var t in tris)
            {
                edges.Add(new MeshEdge(t.A, t.B, t.Material));
                edges.Add(new MeshEdge(t.B, t.C, t.Material));
                edges.Add(new MeshEdge(t.C, t.A, t.Material));
            }
        }

        return new Model3DMesh
        {
            SourceName = sourceName,
            FormatLabel = formatLabel,
            Triangles = tris,
            WireEdges = edges,
            RawSizeMm = scaleUnitsToMm ? span : span,
            RawVertexCount = vertexCount > 0 ? vertexCount : rawTris.Count * 3
        };
    }

    /// <summary>
    /// Synthesizes a realistic 3D electronic package mounted on an FR-4 PCB footprint with gold pads.
    /// </summary>
    public static Model3DMesh CreatePackageMesh(
        string name,
        string packageFootprint,
        IReadOnlyList<PinDefinition> pins,
        string typeId = "",
        int maxPinsCap = 32)
    {
        var tris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>();
        var edges = new List<(Vector3, Vector3, MeshMaterialRole)>();
        string fp = (packageFootprint ?? "").ToUpperInvariant();
        string tid = (typeId ?? "").ToLowerInvariant();

        if (tid.StartsWith("led_", StringComparison.Ordinal)) fp = "LED-5MM";
        else if (tid == "resistor") fp = "AXIAL-0.4";
        else if (tid == "capacitor") fp = "RADIAL-5MM";
        else if (tid == "npn_2n2222") fp = "TO-92";
        else if (tid == "arduino_uno") fp = "UNO-R3";
        else if (tid == "lcd_16x2") fp = "LCD-16X2";
        else if (tid == "servo_sg90") fp = "SG90";
        else if (string.IsNullOrWhiteSpace(fp))
            fp = pins.Count <= 2 ? "AXIAL-0.4" : pins.Count == 3 ? "TO-92" : "DIP";

        int pinCount = Math.Clamp(pins.Count == 0 ? 8 : pins.Count, 1, maxPinsCap);

        // PCB footprint carrier dimensions
        float boardW = 14f, boardD = 10f;
        if (fp.Contains("AXIAL")) { boardW = 14f; boardD = 6f; }
        else if (fp.Contains("RADIAL") || fp.Contains("LED")) { boardW = 9f; boardD = 9f; }
        else if (fp.Contains("TO-92")) { boardW = 9f; boardD = 7f; }
        else if (fp.Contains("TO-220")) { boardW = 12f; boardD = 12f; }
        else if (fp.Contains("UNO")) { boardW = 68f; boardD = 53f; }
        else if (fp.Contains("LCD")) { boardW = 80f; boardD = 36f; }
        else if (fp.Contains("SG90")) { boardW = 24f; boardD = 14f; }
        else
        {
            int perSide = Math.Max(2, (pinCount + 1) / 2);
            boardW = Math.Max(10f, perSide * 2.54f + 4f);
            boardD = 11f;
        }

        const float pcbTop = 0.0f;
        const float pcbBot = -1.6f;
        AddBox(tris, -boardW * 0.5f, pcbBot, -boardD * 0.5f, boardW, 1.6f, boardD, MeshMaterialRole.PcbBoard);

        if (fp.Contains("LED"))
        {
            AddBox(tris, -2.5f, pcbTop, -0.5f, 1.4f, 0.2f, 1.0f, MeshMaterialRole.CopperPad);
            AddBox(tris, 1.1f, pcbTop, -0.5f, 1.4f, 0.2f, 1.0f, MeshMaterialRole.CopperPad);
            AddBox(tris, -2.0f, pcbTop, -0.25f, 0.5f, 3.0f, 0.5f, MeshMaterialRole.MetalPin);
            AddBox(tris, 1.5f, pcbTop, -0.25f, 0.5f, 3.0f, 0.5f, MeshMaterialRole.MetalPin);
            AddCylinder(tris, 0f, 2.8f, 0f, 2.8f, 1.2f, 16, MeshMaterialRole.LedLens);
            AddCylinder(tris, 0f, 4.0f, 0f, 2.4f, 4.2f, 16, MeshMaterialRole.LedLens);
            AddCylinder(tris, 0f, 8.2f, 0f, 1.6f, 0.8f, 12, MeshMaterialRole.LedLens);
        }
        else if (fp.Contains("AXIAL"))
        {
            AddBox(tris, -5.8f, pcbTop, -0.8f, 1.6f, 0.25f, 1.6f, MeshMaterialRole.CopperPad);
            AddBox(tris, 4.2f, pcbTop, -0.8f, 1.6f, 0.25f, 1.6f, MeshMaterialRole.CopperPad);
            AddBox(tris, -5.2f, pcbTop, -0.25f, 0.5f, 2.2f, 0.5f, MeshMaterialRole.MetalPin);
            AddBox(tris, 4.7f, pcbTop, -0.25f, 0.5f, 2.2f, 0.5f, MeshMaterialRole.MetalPin);
            AddBox(tris, -5.0f, 1.9f, -0.25f, 10.0f, 0.5f, 0.5f, MeshMaterialRole.MetalPin);
            AddBox(tris, -3.2f, 0.9f, -1.2f, 6.4f, 2.4f, 2.4f, MeshMaterialRole.CeramicBody);
        }
        else if (fp.Contains("RADIAL"))
        {
            AddCylinder(tris, 0f, pcbTop + 0.3f, 0f, 2.8f, 6.5f, 16, MeshMaterialRole.AccentBody);
            AddCylinder(tris, 0f, pcbTop + 6.8f, 0f, 2.65f, 0.3f, 16, MeshMaterialRole.MetalPin);
            AddBox(tris, -1.6f, pcbTop, -0.4f, 0.8f, 0.25f, 0.8f, MeshMaterialRole.CopperPad);
            AddBox(tris, 0.8f, pcbTop, -0.4f, 0.8f, 0.25f, 0.8f, MeshMaterialRole.CopperPad);
        }
        else if (fp.Contains("TO-92"))
        {
            for (int i = -1; i <= 1; i++)
            {
                float px = i * 2.1f;
                AddBox(tris, px - 0.55f, pcbTop, -0.55f, 1.1f, 0.25f, 1.1f, MeshMaterialRole.CopperPad);
                AddBox(tris, px - 0.22f, pcbTop, -0.22f, 0.44f, 2.6f, 0.44f, MeshMaterialRole.MetalPin);
            }
            AddCylinder(tris, 0f, 2.5f, 0f, 2.4f, 4.4f, 14, MeshMaterialRole.EpoxyBody);
        }
        else if (fp.Contains("TO-220"))
        {
            for (int i = -1; i <= 1; i++)
            {
                float px = i * 2.54f;
                AddBox(tris, px - 0.7f, pcbTop, 2.0f, 1.4f, 0.25f, 1.4f, MeshMaterialRole.CopperPad);
                AddBox(tris, px - 0.35f, pcbTop, 2.3f, 0.7f, 4.0f, 0.5f, MeshMaterialRole.MetalPin);
            }
            AddBox(tris, -5.0f, 4.0f, 0.0f, 10.0f, 8.8f, 4.4f, MeshMaterialRole.EpoxyBody);
            AddBox(tris, -5.0f, 4.0f, -1.2f, 10.0f, 14.2f, 1.2f, MeshMaterialRole.MetalPin);
        }
        else if (fp.Contains("UNO"))
        {
            AddBox(tris, -32f, 0f, -25f, 64f, 1.6f, 50f, MeshMaterialRole.AccentBody);
            AddBox(tris, -34f, 1.6f, -17f, 15f, 10f, 12f, MeshMaterialRole.MetalPin); // USB-B
            AddBox(tris, -34f, 1.6f, 10f, 14f, 9f, 9f, MeshMaterialRole.EpoxyBody);    // Barrel
            AddBox(tris, -4f, 1.6f, -4f, 34f, 4f, 8f, MeshMaterialRole.EpoxyBody);     // ATmega328P
            AddBox(tris, -18f, 1.6f, -24f, 46f, 8.5f, 2.6f, MeshMaterialRole.EpoxyBody);
            AddBox(tris, -12f, 1.6f, 21f, 40f, 8.5f, 2.6f, MeshMaterialRole.EpoxyBody);
        }
        else if (fp.Contains("LCD"))
        {
            AddBox(tris, -38f, 0f, -17f, 76f, 1.6f, 34f, MeshMaterialRole.PcbBoard);
            AddBox(tris, -33f, 1.6f, -12f, 66f, 7.5f, 24f, MeshMaterialRole.EpoxyBody);
            AddBox(tris, -29f, 9.1f, -9f, 58f, 0.6f, 18f, MeshMaterialRole.AccentBody);
        }
        else if (fp.Contains("SG90"))
        {
            AddBox(tris, -11f, 0f, -6f, 22f, 22f, 12f, MeshMaterialRole.AccentBody);
            AddBox(tris, -16f, 15f, -6f, 32f, 2.2f, 12f, MeshMaterialRole.AccentBody);
            AddCylinder(tris, 5f, 22f, 0f, 5f, 4f, 14, MeshMaterialRole.MetalPin);
            AddBox(tris, 3.5f, 26f, -2f, 14f, 2.0f, 4f, MeshMaterialRole.CeramicBody);
        }
        else
        {
            // Standard DIP / SOIC dual-in-line IC package with copper pads and metal gull/DIP legs
            int perSide = Math.Max(2, (pinCount + 1) / 2);
            float pitch = 2.54f;
            float bodyLen = (perSide - 1) * pitch + 2.8f;
            float bodyW = fp.Contains("SOIC") ? 4.4f : 6.6f;
            float bodyH = fp.Contains("SOIC") ? 1.8f : 3.6f;
            float legSpread = bodyW * 0.5f + 1.1f;

            AddBox(tris, -bodyLen * 0.5f, pcbTop + 1.0f, -bodyW * 0.5f, bodyLen, bodyH, bodyW, MeshMaterialRole.EpoxyBody);
            // Pin-1 notch/dot indicator
            AddCylinder(tris, -bodyLen * 0.5f + 1.3f, pcbTop + 1.0f + bodyH, -bodyW * 0.5f + 1.2f, 0.55f, 0.25f, 10, MeshMaterialRole.CeramicBody);

            for (int i = 0; i < perSide; i++)
            {
                float x = -bodyLen * 0.5f + 1.4f + i * pitch;
                foreach (float sideSign in new[] { -1f, 1f })
                {
                    float zPad = sideSign * legSpread;
                    AddBox(tris, x - 0.6f, pcbTop, zPad - 0.7f, 1.2f, 0.25f, 1.4f, MeshMaterialRole.CopperPad);
                    AddBox(tris, x - 0.3f, pcbTop, zPad - 0.25f, 0.6f, 2.2f, 0.5f, MeshMaterialRole.MetalPin);
                    AddBox(tris, x - 0.3f, pcbTop + 1.8f, Math.Min(zPad, sideSign * (bodyW * 0.5f)), 0.6f, 0.45f, Math.Abs(zPad - sideSign * (bodyW * 0.5f)) + 0.2f, MeshMaterialRole.MetalPin);
                }
            }
        }

        return NormalizeTriangles(name, $"3D PCB Package ({fp})", tris, extraEdges: edges);
    }

    private static void AddBox(
        List<(Vector3, Vector3, Vector3, MeshMaterialRole)> tris,
        float x, float y, float z,
        float w, float h, float d,
        MeshMaterialRole mat)
    {
        var p000 = new Vector3(x, y, z);
        var p100 = new Vector3(x + w, y, z);
        var p110 = new Vector3(x + w, y + h, z);
        var p010 = new Vector3(x, y + h, z);
        var p001 = new Vector3(x, y, z + d);
        var p101 = new Vector3(x + w, y, z + d);
        var p111 = new Vector3(x + w, y + h, z + d);
        var p011 = new Vector3(x, y + h, z + d);

        // Front & Back
        tris.Add((p001, p101, p111, mat)); tris.Add((p001, p111, p011, mat));
        tris.Add((p100, p000, p010, mat)); tris.Add((p100, p010, p110, mat));
        // Top & Bottom
        tris.Add((p011, p111, p110, mat)); tris.Add((p011, p110, p010, mat));
        tris.Add((p000, p100, p101, mat)); tris.Add((p000, p101, p001, mat));
        // Left & Right
        tris.Add((p000, p001, p011, mat)); tris.Add((p000, p011, p010, mat));
        tris.Add((p101, p100, p110, mat)); tris.Add((p101, p110, p111, mat));
    }

    private static void AddCylinder(
        List<(Vector3, Vector3, Vector3, MeshMaterialRole)> tris,
        float cx, float y, float cz,
        float radius, float height,
        int segs,
        MeshMaterialRole mat)
    {
        var topCenter = new Vector3(cx, y + height, cz);
        var botCenter = new Vector3(cx, y, cz);
        for (int i = 0; i < segs; i++)
        {
            double a0 = 2.0 * Math.PI * i / segs;
            double a1 = 2.0 * Math.PI * (i + 1) / segs;
            float x0 = cx + (float)(Math.Cos(a0) * radius);
            float z0 = cz + (float)(Math.Sin(a0) * radius);
            float x1 = cx + (float)(Math.Cos(a1) * radius);
            float z1 = cz + (float)(Math.Sin(a1) * radius);

            var b0 = new Vector3(x0, y, z0);
            var b1 = new Vector3(x1, y, z1);
            var t0 = new Vector3(x0, y + height, z0);
            var t1 = new Vector3(x1, y + height, z1);

            tris.Add((b0, b1, t1, mat));
            tris.Add((b0, t1, t0, mat));
            tris.Add((topCenter, t1, t0, mat));
            tris.Add((botCenter, b0, b1, mat));
        }
    }
}
