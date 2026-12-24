using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Netlist;

public sealed class CompiledNetlist
{
    public required IReadOnlyList<Net> Nets { get; init; }
    public required IReadOnlyDictionary<string, string> PinToNet { get; init; }
    public required IReadOnlyDictionary<string, string> WireToNet { get; init; }
    public required IReadOnlyList<Point2D> JunctionPoints { get; init; }
}

public static class NetlistCompiler
{
    private static string CoordKey(Point2D pt)
    {
        var s = LogicalGrid.Snap(pt);
        return $"xy:{(int)Math.Round(s.X)},{(int)Math.Round(s.Y)}";
    }

    public static CompiledNetlist Compile(SchematicDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var dsu = new DisjointSet<string>(StringComparer.Ordinal);
        var pinRecords = new List<(PinRef Pin, Point2D Pos, bool IsGround)>();
        var groundRoots = new HashSet<string>(StringComparer.Ordinal);

        // 1. Register all component pins and unite pins sharing exact coordinates
        foreach (var comp in document.Components)
        {
            bool compIsGroundSymbol = string.Equals(comp.TypeId, "ground", StringComparison.OrdinalIgnoreCase);
            foreach (var pin in comp.Pins)
            {
                var pinRef = new PinRef(comp.Id, pin.Name);
                string pinNode = $"pin:{pinRef.Key}";
                var worldPos = comp.GetPinWorldPosition(pin);
                dsu.MakeSet(pinNode);
                dsu.Union(pinNode, CoordKey(worldPos));
                pinRecords.Add((pinRef, worldPos, compIsGroundSymbol));
            }
        }

        // 2. Register all wire endpoints/vertices and unite points along each wire
        var wireNodes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wire in document.Wires)
        {
            string wNode = $"wire:{wire.Id}";
            dsu.MakeSet(wNode);
            wireNodes[wire.Id] = wNode;

            if (wire.StartPin is not null)
                dsu.Union(wNode, $"pin:{wire.StartPin.Key}");
            if (wire.EndPin is not null)
                dsu.Union(wNode, $"pin:{wire.EndPin.Key}");

            if (wire.Points.Count > 0)
            {
                dsu.Union(wNode, CoordKey(wire.Points[0]));
                dsu.Union(wNode, CoordKey(wire.Points[^1]));
            }
        }

        // 3. T-junction detection: unite pins and wire endpoints landing onto existing wire segments
        // Crossing interior segments without an endpoint/pin do NOT short together.
        var junctionSet = new HashSet<(int x, int y)>();
        var endpointCounts = new Dictionary<(int x, int y), int>();

        foreach (var wire in document.Wires)
        {
            if (wire.Points.Count < 2) continue;
            CountPt(wire.Points[0]);
            CountPt(wire.Points[^1]);
        }

        foreach (var kv in endpointCounts)
        {
            if (kv.Value >= 3)
                junctionSet.Add(kv.Key);
        }

        foreach (var (pin, pos, _) in pinRecords)
        {
            string pinNode = $"pin:{pin.Key}";
            foreach (var wire in document.Wires)
            {
                if (wire.Points.Count < 2) continue;
                for (int i = 0; i < wire.Points.Count - 1; i++)
                {
                    if (OrthogonalRouter.IsPointOnSegment(pos, wire.Points[i], wire.Points[i + 1], 1.5))
                    {
                        dsu.Union(pinNode, wireNodes[wire.Id]);
                        break;
                    }
                }
            }
        }

        for (int i = 0; i < document.Wires.Count; i++)
        {
            var w = document.Wires[i];
            if (w.Points.Count < 2) continue;
            string wNode = wireNodes[w.Id];

            foreach (var endpoint in new[] { w.Points[0], w.Points[^1] })
            {
                for (int j = 0; j < document.Wires.Count; j++)
                {
                    if (i == j) continue;
                    var other = document.Wires[j];
                    if (other.Points.Count < 2) continue;

                    for (int k = 0; k < other.Points.Count - 1; k++)
                    {
                        var a = other.Points[k];
                        var b = other.Points[k + 1];
                        if (OrthogonalRouter.IsPointOnSegment(endpoint, a, b, 1.5))
                        {
                            dsu.Union(wNode, wireNodes[other.Id]);
                            bool strictlyInterior = endpoint.DistanceTo(a) > 1.0 && endpoint.DistanceTo(b) > 1.0;
                            if (strictlyInterior)
                                junctionSet.Add(((int)Math.Round(endpoint.X), (int)Math.Round(endpoint.Y)));
                            break;
                        }
                    }
                }
            }
        }

        // 4. Identify every set containing a Ground symbol -> strictly reserved as Net_0
        foreach (var (pin, _, isGround) in pinRecords)
        {
            if (isGround)
                groundRoots.Add(dsu.Find($"pin:{pin.Key}"));
        }

        // Unify all distinct Ground symbols into one Net_0 equivalence class
        string? masterGroundRoot = null;
        foreach (var gr in groundRoots)
        {
            if (masterGroundRoot is null)
                masterGroundRoot = gr;
            else
                dsu.Union(masterGroundRoot, gr);
        }

        // 5. Assign deterministic net names: Net_0 for Ground, Net_1..Net_N for others
        string? finalGroundRoot = masterGroundRoot is null ? null : dsu.Find(masterGroundRoot);
        var rootToNet = new Dictionary<string, Net>(StringComparer.Ordinal);
        var nets = new List<Net>();

        Net GetOrCreateNet(string root)
        {
            if (rootToNet.TryGetValue(root, out var existing))
                return existing;

            string name = finalGroundRoot is not null && string.Equals(root, finalGroundRoot, StringComparison.Ordinal)
                ? "Net_0"
                : $"Net_{GetNextNonGroundIndex()}";

            var net = new Net { Name = name };
            rootToNet[root] = net;
            nets.Add(net);
            return net;
        }

        int nextNetIdx = 1;
        int GetNextNonGroundIndex() => nextNetIdx++;

        var pinToNet = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (pin, _, _) in pinRecords)
        {
            string root = dsu.Find($"pin:{pin.Key}");
            var net = GetOrCreateNet(root);
            net.ConnectedPins.Add(pin);
            pinToNet[pin.Key] = net.Name;
        }

        var wireToNet = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wire in document.Wires)
        {
            string root = dsu.Find(wireNodes[wire.Id]);
            var net = GetOrCreateNet(root);
            net.ConnectedWireIds.Add(wire.Id);
            wireToNet[wire.Id] = net.Name;
        }

        var junctions = junctionSet
            .Select(k => new Point2D(k.x, k.y))
            .ToList();

        return new CompiledNetlist
        {
            Nets = nets,
            PinToNet = pinToNet,
            WireToNet = wireToNet,
            JunctionPoints = junctions
        };

        void CountPt(Point2D pt)
        {
            var s = LogicalGrid.Snap(pt);
            var key = ((int)Math.Round(s.X), (int)Math.Round(s.Y));
            endpointCounts[key] = endpointCounts.TryGetValue(key, out int c) ? c + 1 : 1;
        }
    }
}
