using System.Text.RegularExpressions;

namespace ElectroFlow.Core.Models;

public sealed partial class SchematicDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Title { get; set; } = "Untitled Circuit";
    public List<ElectronicComponent> Components { get; set; } = [];
    public List<Wire> Wires { get; set; } = [];
    public List<Probe> Probes { get; set; } = [];
    public double ViewportPanX { get; set; } = 80;
    public double ViewportPanY { get; set; } = 80;
    public double ViewportZoom { get; set; } = 1.0;

    public void RemoveComponent(string id)
    {
        Components.RemoveAll(c => c.Id == id);
        var attached = Wires.Where(w => w.StartPin?.ComponentId == id || w.EndPin?.ComponentId == id)
            .Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        Wires.RemoveAll(w => attached.Contains(w.Id));
        Probes.RemoveAll(p =>
            (p.TargetKind == ProbeTargetKind.Pin && p.TargetId.StartsWith(id + ":", StringComparison.Ordinal)) ||
            (p.TargetKind == ProbeTargetKind.Wire && attached.Contains(p.TargetId)));
    }

    public string NextDesignator(string prefix)
    {
        int maxNum = 0;
        var pattern = new Regex($"^{Regex.Escape(prefix)}(\\d+)$", RegexOptions.IgnoreCase);
        foreach (var comp in Components)
        {
            var match = pattern.Match(comp.Designator);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int n) && n > maxNum)
                maxNum = n;
        }
        return $"{prefix}{maxNum + 1}";
    }

    public ElectronicComponent? FindComponent(string id)
        => Components.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));

    public SchematicDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Title = Title,
        Components = Components.Select(c => c.Clone()).ToList(),
        Wires = Wires.Select(w => w.Clone()).ToList(),
        Probes = Probes.Select(p => p.Clone()).ToList(),
        ViewportPanX = ViewportPanX,
        ViewportPanY = ViewportPanY,
        ViewportZoom = ViewportZoom
    };
}
