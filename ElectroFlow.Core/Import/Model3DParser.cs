using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace ElectroFlow.Core.Import;

/// <summary>
/// Pure C# parser for 3D PCB/component CAD formats (.obj, .stl, .step/.stp, .wrl).
/// </summary>
public static partial class Model3DParser
{
    public static bool IsSupportedExtension(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".obj" or ".stl" or ".step" or ".stp" or ".wrl" or ".vrml";
    }

    public static Model3DMesh LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("3D model file not found.", path);

        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".obj" => ParseObj(name, File.ReadAllText(path)),
            ".stl" => ParseStl(name, File.ReadAllBytes(path)),
            ".step" or ".stp" => ParseStep(name, File.ReadAllText(path)),
            ".wrl" or ".vrml" => ParseWrl(name, File.ReadAllText(path)),
            _ => throw new NotSupportedException($"Unsupported 3D model format '{ext}'. Supported: .step, .stp, .obj, .stl, .wrl")
        };
    }

    public static Model3DMesh ParseObj(string name, string text)
    {
        var verts = new List<Vector3>();
        var tris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>();
        var faceIdx = new List<int>(16);

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;

            if (line.StartsWith("v ", StringComparison.Ordinal))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    TryParseFloat(parts[1], out float x) &&
                    TryParseFloat(parts[2], out float y) &&
                    TryParseFloat(parts[3], out float z))
                {
                    verts.Add(new Vector3(x, y, z));
                }
            }
            else if (line.StartsWith("f ", StringComparison.Ordinal))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;

                faceIdx.Clear();
                for (int i = 1; i < parts.Length; i++)
                {
                    string tok = parts[i].Split('/')[0];
                    if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawIdx))
                    {
                        int resolved = rawIdx > 0 ? rawIdx - 1 : verts.Count + rawIdx;
                        if (resolved >= 0 && resolved < verts.Count)
                            faceIdx.Add(resolved);
                    }
                }

                for (int i = 1; i + 1 < faceIdx.Count; i++)
                    tris.Add((verts[faceIdx[0]], verts[faceIdx[i]], verts[faceIdx[i + 1]], MeshMaterialRole.UserCadModel));
            }
        }

        return Model3DMesh.NormalizeTriangles(name, "Wavefront OBJ (.obj)", tris, verts.Count);
    }

    public static Model3DMesh ParseStl(string name, byte[] bytes)
    {
        if (bytes.Length >= 84)
        {
            uint triCount = BitConverter.ToUInt32(bytes, 80);
            long expectedBytes = 84L + (long)triCount * 50L;
            bool looksAscii = bytes.Length >= 5 && Encoding.ASCII.GetString(bytes, 0, 5).Equals("solid", StringComparison.OrdinalIgnoreCase);

            if (!looksAscii && expectedBytes == bytes.Length && triCount > 0 && triCount <= 500_000)
            {
                var binTris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>((int)Math.Min(triCount, 80_000));
                int step = triCount > 40_000 ? (int)(triCount / 25_000) : 1;
                for (int i = 0; i < (int)triCount; i += step)
                {
                    int off = 84 + i * 50;
                    var a = new Vector3(
                        BitConverter.ToSingle(bytes, off + 12),
                        BitConverter.ToSingle(bytes, off + 20), // CAD Z -> Y-up
                        BitConverter.ToSingle(bytes, off + 16));
                    var b = new Vector3(
                        BitConverter.ToSingle(bytes, off + 24),
                        BitConverter.ToSingle(bytes, off + 32),
                        BitConverter.ToSingle(bytes, off + 28));
                    var c = new Vector3(
                        BitConverter.ToSingle(bytes, off + 36),
                        BitConverter.ToSingle(bytes, off + 44),
                        BitConverter.ToSingle(bytes, off + 40));
                    binTris.Add((a, b, c, MeshMaterialRole.UserCadModel));
                }
                return Model3DMesh.NormalizeTriangles(name, "Binary STL (.stl)", binTris);
            }
        }

        // ASCII STL fallback
        string ascii = Encoding.UTF8.GetString(bytes);
        var tris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>();
        var triVerts = new List<Vector3>(3);
        foreach (string rawLine in ascii.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 &&
                TryParseFloat(parts[1], out float x) &&
                TryParseFloat(parts[2], out float y) &&
                TryParseFloat(parts[3], out float z))
            {
                triVerts.Add(new Vector3(x, z, y));
                if (triVerts.Count == 3)
                {
                    tris.Add((triVerts[0], triVerts[1], triVerts[2], MeshMaterialRole.UserCadModel));
                    triVerts.Clear();
                }
            }
        }
        return Model3DMesh.NormalizeTriangles(name, "ASCII STL (.stl)", tris);
    }

    public static Model3DMesh ParseStep(string name, string text)
    {
        // Parse ISO-10303-21 STEP entities: CARTESIAN_POINT, VERTEX_POINT, EDGE_CURVE, POLY_LOOP
        var points = new Dictionary<int, Vector3>();
        foreach (Match m in StepPointRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out int id) &&
                TryParseFloat(m.Groups[2].Value, out float x) &&
                TryParseFloat(m.Groups[3].Value, out float y) &&
                TryParseFloat(m.Groups[4].Value, out float z))
            {
                // STEP CAD typically uses Z-up; map (X, Z, Y) to Y-up viewer space
                points[id] = new Vector3(x, z, y);
            }
        }

        var vertexToPoint = new Dictionary<int, int>();
        foreach (Match m in StepVertexPointRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out int vid) &&
                int.TryParse(m.Groups[2].Value, out int pid))
            {
                vertexToPoint[vid] = pid;
            }
        }

        var rawEdges = new List<(Vector3 Start, Vector3 End, MeshMaterialRole Material)>();
        foreach (Match m in StepEdgeCurveRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out int v1) &&
                int.TryParse(m.Groups[2].Value, out int v2) &&
                vertexToPoint.TryGetValue(v1, out int p1) &&
                vertexToPoint.TryGetValue(v2, out int p2) &&
                points.TryGetValue(p1, out var a) &&
                points.TryGetValue(p2, out var b))
            {
                if (rawEdges.Count < 4000)
                    rawEdges.Add((a, b, MeshMaterialRole.MetalPin));
            }
        }

        var tris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>();
        foreach (Match m in StepPolyLoopRegex().Matches(text))
        {
            var ids = new List<int>();
            foreach (Match num in StepRefRegex().Matches(m.Groups[1].Value))
            {
                if (int.TryParse(num.Groups[1].Value, out int pid) && points.ContainsKey(pid))
                    ids.Add(pid);
            }
            for (int i = 1; i + 1 < ids.Count; i++)
                tris.Add((points[ids[0]], points[ids[i]], points[ids[i + 1]], MeshMaterialRole.UserCadModel));
        }

        // If BREP STEP only has topological curves + cartesian points, synthesize bounding body + edge lattice
        if (tris.Count == 0 && points.Count > 0)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var p in points.Values)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }

            if ((max - min).LengthSquared() < 1e-6f)
            {
                min = new Vector3(-2f, -1f, -2f);
                max = new Vector3(2f, 1f, 2f);
            }

            // Build solid box silhouette + connect sequential edges if no explicit EDGE_CURVE parsed
            AddBoundsBox(tris, min, max, MeshMaterialRole.UserCadModel);
            if (rawEdges.Count == 0 && points.Count >= 2)
            {
                var list = points.Values.Take(1200).ToList();
                for (int i = 0; i + 1 < list.Count; i++)
                {
                    if (Vector3.DistanceSquared(list[i], list[i + 1]) > 0.001f)
                        rawEdges.Add((list[i], list[i + 1], MeshMaterialRole.MetalPin));
                }
            }
        }

        return Model3DMesh.NormalizeTriangles(name, "STEP 3D CAD (.step/.stp)", tris, points.Count, rawEdges.Count > 0 ? rawEdges : null);
    }

    public static Model3DMesh ParseWrl(string name, string text)
    {
        var coords = new List<Vector3>();
        var tris = new List<(Vector3, Vector3, Vector3, MeshMaterialRole)>();

        Match coordMatch = WrlCoordRegex().Match(text);
        if (coordMatch.Success)
        {
            var nums = new List<float>();
            foreach (Match n in FloatRegex().Matches(coordMatch.Groups[1].Value))
            {
                if (TryParseFloat(n.Value, out float v))
                    nums.Add(v);
            }
            for (int i = 0; i + 2 < nums.Count; i += 3)
                coords.Add(new Vector3(nums[i], nums[i + 1], nums[i + 2]));
        }

        foreach (Match faceMatch in WrlIndexRegex().Matches(text))
        {
            var face = new List<int>(4);
            foreach (Match tok in IntRegex().Matches(faceMatch.Groups[1].Value))
            {
                if (!int.TryParse(tok.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    continue;
                if (idx < 0)
                {
                    for (int i = 1; i + 1 < face.Count; i++)
                    {
                        if (face[0] < coords.Count && face[i] < coords.Count && face[i + 1] < coords.Count)
                            tris.Add((coords[face[0]], coords[face[i]], coords[face[i + 1]], MeshMaterialRole.UserCadModel));
                    }
                    face.Clear();
                }
                else
                {
                    face.Add(idx);
                }
            }
        }

        return Model3DMesh.NormalizeTriangles(name, "VRML 3D (.wrl)", tris, coords.Count);
    }

    private static void AddBoundsBox(List<(Vector3, Vector3, Vector3, MeshMaterialRole)> tris, Vector3 min, Vector3 max, MeshMaterialRole mat)
    {
        var p000 = new Vector3(min.X, min.Y, min.Z);
        var p100 = new Vector3(max.X, min.Y, min.Z);
        var p110 = new Vector3(max.X, max.Y, min.Z);
        var p010 = new Vector3(min.X, max.Y, min.Z);
        var p001 = new Vector3(min.X, min.Y, max.Z);
        var p101 = new Vector3(max.X, min.Y, max.Z);
        var p111 = new Vector3(max.X, max.Y, max.Z);
        var p011 = new Vector3(min.X, max.Y, max.Z);

        tris.Add((p001, p101, p111, mat)); tris.Add((p001, p111, p011, mat));
        tris.Add((p100, p000, p010, mat)); tris.Add((p100, p010, p110, mat));
        tris.Add((p011, p111, p110, mat)); tris.Add((p011, p110, p010, mat));
        tris.Add((p000, p100, p101, mat)); tris.Add((p000, p101, p001, mat));
        tris.Add((p000, p001, p011, mat)); tris.Add((p000, p011, p010, mat));
        tris.Add((p101, p100, p110, mat)); tris.Add((p101, p110, p111, mat));
    }

    private static bool TryParseFloat(string s, out float value)
        => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    [GeneratedRegex(@"#(\d+)\s*=\s*CARTESIAN_POINT\s*\([^,]*,\s*\(\s*([^,]+)\s*,\s*([^,]+)\s*,\s*([^)]+)\s*\)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex StepPointRegex();

    [GeneratedRegex(@"#(\d+)\s*=\s*VERTEX_POINT\s*\([^,]*,\s*#(\d+)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex StepVertexPointRegex();

    [GeneratedRegex(@"#\d+\s*=\s*EDGE_CURVE\s*\([^,]*,\s*#(\d+)\s*,\s*#(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StepEdgeCurveRegex();

    [GeneratedRegex(@"#\d+\s*=\s*POLY_LOOP\s*\([^,]*,\s*\(([^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex StepPolyLoopRegex();

    [GeneratedRegex(@"#(\d+)")]
    private static partial Regex StepRefRegex();

    [GeneratedRegex(@"point\s*\[([^\]]+)\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex WrlCoordRegex();

    [GeneratedRegex(@"coordIndex\s*\[([^\]]+)\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex WrlIndexRegex();

    [GeneratedRegex(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")]
    private static partial Regex FloatRegex();

    [GeneratedRegex(@"-?\d+")]
    private static partial Regex IntRegex();
}
