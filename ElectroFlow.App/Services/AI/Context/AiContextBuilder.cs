using System.Text;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.Services.AI.Context;

public sealed class AiContextBuilder
{
    public async Task<AiProjectContext> BuildAsync(
        IWorkspaceAccessor workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var snap = await workspace.CaptureSnapshotAsync(ct);
        return BuildFromSnapshot(snap);
    }

    public AiProjectContext BuildFromSnapshot(WorkspaceStateSnapshot ws)
    {
        var doc = ws.DocumentClone;
        var netlist = NetlistCompiler.Compile(doc);

        var components = new List<AiComponentContext>(doc.Components.Count);
        foreach (var comp in doc.Components)
        {
            var pins = new List<AiPinContext>(comp.Pins.Count);
            foreach (var pin in comp.Pins)
            {
                string pinKey = $"{comp.Id}:{pin.Name}";
                netlist.PinToNet.TryGetValue(pinKey, out var netName);
                pins.Add(new AiPinContext(
                    comp.Id,
                    pin.Name,
                    pin.EffectiveLabel,
                    pin.Kind,
                    pin.ArduinoPinNumber,
                    comp.GetPinWorldPosition(pin),
                    netName));
            }

            components.Add(new AiComponentContext(
                comp.Id,
                comp.TypeId,
                comp.Designator,
                comp.DisplayName,
                comp.X,
                comp.Y,
                comp.Width,
                comp.Height,
                comp.Rotation,
                string.Equals(comp.Id, ws.SelectedComponentId, StringComparison.Ordinal),
                ComponentCatalog.IsCustom(comp.TypeId),
                new Dictionary<string, string>(comp.Properties, StringComparer.OrdinalIgnoreCase),
                pins));
        }

        var wires = doc.Wires.Select(w =>
        {
            netlist.WireToNet.TryGetValue(w.Id, out var netName);
            return new AiWireContext(w.Id, w.StartPin, w.EndPin, netName, w.Points.ToList());
        }).ToList();

        var nets = netlist.Nets.Select(n => new AiNetContext(
            n.Name,
            n.IsGround,
            n.ConnectedPins.Select(p => p.Key).ToList(),
            n.ConnectedWireIds.ToList(),
            n.JunctionPoints.ToList())).ToList();

        var circuit = new AiCircuitContext(
            doc.Title,
            doc.SchemaVersion,
            ws.SelectedComponentId,
            components,
            wires,
            doc.Probes.Select(p => p.Clone()).ToList(),
            nets,
            new Dictionary<string, string>(netlist.PinToNet, StringComparer.Ordinal),
            new Dictionary<string, string>(netlist.WireToNet, StringComparer.Ordinal),
            netlist.JunctionPoints.ToList());

        var uno = (!string.IsNullOrEmpty(ws.SelectedComponentId)
            ? doc.FindComponent(ws.SelectedComponentId)
            : null) is { TypeId: "arduino_uno" } selUno
            ? selUno
            : doc.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");

        string editorSketch = ws.EditorSketchCode ?? "";
        string compSketch = uno?.GetString(ComponentPropertyKeys.SketchCode, "") ?? "";
        string fwPath = uno?.GetString(ComponentPropertyKeys.FirmwarePath, "") ?? ws.FirmwarePath ?? "";

        bool hasMismatch = false;
        string? mismatchDetail = null;
        if (uno is not null)
        {
            string normEditor = NormalizeLineEndings(editorSketch);
            string normComp = NormalizeLineEndings(compSketch);
            if (!string.Equals(normEditor, normComp, StringComparison.Ordinal))
            {
                hasMismatch = true;
                mismatchDetail = "Sketch editor buffer differs from the Arduino Uno component's stored SketchCode property.";
            }
            if (!string.IsNullOrWhiteSpace(fwPath))
            {
                hasMismatch = true;
                mismatchDetail = string.IsNullOrEmpty(mismatchDetail)
                    ? $"Arduino Uno has external FirmwarePath='{fwPath}' configured, which takes precedence over inline SketchCode during simulation initialization."
                    : $"{mismatchDetail} External FirmwarePath='{fwPath}' is also set.";
            }
        }

        var firmware = new AiFirmwareContext(
            uno?.Id,
            uno?.Designator,
            editorSketch,
            compSketch,
            fwPath,
            hasMismatch,
            mismatchDetail,
            ws.CompilerLog ?? "",
            uno is not null);

        var (freshness, freshnessReason) = ClassifySnapshotFreshness(ws, doc, netlist);

        var sim = new AiSimulationContext(
            ws.IsSimulationRunning,
            freshness,
            freshnessReason,
            ws.LatestSnapshot.FrameSequence,
            ws.LatestSnapshot.SimTimeSeconds,
            ws.LatestSnapshot.FaultMessage,
            ws.LatestSnapshot.NetVoltages,
            ws.LatestSnapshot.ComponentCurrents,
            ws.LatestSnapshot.PinVoltages,
            ws.LatestSnapshot.PinCurrents,
            ws.LatestSnapshot.WireCurrents,
            ws.LatestSnapshot.States,
            ws.SerialTerminalText ?? "");

        var catalog = ComponentCatalog.GetAllIncludingCustom().Select(t => new AiCatalogSummaryItem(
            t.TypeId,
            t.DisplayName,
            t.Category,
            t.DesignatorPrefix,
            t.Width,
            t.Height,
            t.OriginX,
            t.OriginY,
            t.IsUserCustom,
            t.Pins,
            t.DefaultProperties)).ToList();

        return new AiProjectContext(
            DateTimeOffset.UtcNow,
            doc,
            netlist,
            circuit,
            firmware,
            sim,
            catalog);
    }

    public static (SnapshotFreshness Freshness, string Reason) ClassifySnapshotFreshness(
        WorkspaceStateSnapshot ws,
        SchematicDocument doc,
        CompiledNetlist compiled)
    {
        var snap = ws.LatestSnapshot;
        bool isEmpty = snap.FrameSequence == 0 &&
                       snap.NetVoltages.Count == 0 &&
                       snap.ComponentCurrents.Count == 0 &&
                       snap.PinVoltages.Count == 0 &&
                       string.IsNullOrEmpty(snap.FaultMessage);

        if (isEmpty)
            return (SnapshotFreshness.Empty, "No simulation snapshot has been produced yet.");

        if (!string.IsNullOrEmpty(snap.FaultMessage))
            return (SnapshotFreshness.Fault, $"Snapshot contains a fault: {snap.FaultMessage}");

        if (ws.DocumentVersion != ws.SnapshotDocumentVersion)
            return (SnapshotFreshness.Stale, "Schematic was modified after this simulation snapshot was captured.");

        if (compiled.PinToNet.Count != snap.PinToNetMap.Count ||
            compiled.WireToNet.Count != snap.WireToNetMap.Count)
            return (SnapshotFreshness.Stale, "Current schematic pin/wire netlist count differs from snapshot.");

        foreach (var kv in compiled.PinToNet)
        {
            if (!snap.PinToNetMap.TryGetValue(kv.Key, out var snapNet) || !string.Equals(snapNet, kv.Value, StringComparison.Ordinal))
                return (SnapshotFreshness.Stale, $"Pin net mapping changed for {kv.Key} since snapshot.");
        }

        foreach (var kv in compiled.WireToNet)
        {
            if (!snap.WireToNetMap.TryGetValue(kv.Key, out var snapNet) || !string.Equals(snapNet, kv.Value, StringComparison.Ordinal))
                return (SnapshotFreshness.Stale, $"Wire net mapping changed for {kv.Key} since snapshot.");
        }

        if (ws.IsSimulationRunning)
            return (SnapshotFreshness.Current, $"Live running transient co-simulation snapshot at t={snap.SimTimeSeconds * 1000.0:0.1} ms.");

        return (SnapshotFreshness.Current, $"Current operating-point/paused snapshot at t={snap.SimTimeSeconds * 1000.0:0.1} ms.");
    }

    public static string BuildCompactSystemContextSummary(
        AiProjectContext ctx,
        AiContextSharingSettings sharing,
        AiDocumentService? docService = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Active ElectroFlow Project Snapshot ({ctx.CapturedAt:HH:mm:ss})");

        if (sharing.ShareCircuitStructure)
        {
            sb.AppendLine($"- Schematic: \"{ctx.Circuit.Title}\" (Components: {ctx.Circuit.Components.Count}, Wires: {ctx.Circuit.Wires.Count}, Nets: {ctx.Circuit.Nets.Count}, Probes: {ctx.Circuit.Probes.Count})");
            if (!string.IsNullOrEmpty(ctx.Circuit.SelectedComponentId))
            {
                var sel = ctx.Circuit.Components.FirstOrDefault(c => c.Id == ctx.Circuit.SelectedComponentId);
                if (sel is not null)
                    sb.AppendLine($"- Selected Component: {sel.Designator} ({sel.DisplayName}, TypeId={sel.TypeId}, Id={sel.Id}, Pos=({sel.X},{sel.Y}), Rot={sel.Rotation}°)");
            }
            foreach (var comp in ctx.Circuit.Components.Take(30))
            {
                string props = sharing.ShareComponentProperties
                    ? string.Join(", ", comp.Properties.Where(kv => kv.Key != ComponentPropertyKeys.SketchCode && kv.Key != ComponentPropertyKeys.CustomSvgMarkup).Select(kv => $"{kv.Key}={kv.Value}"))
                    : "[Properties excluded by sharing settings]";
                if (sharing.ShareComponentProperties)
                {
                    var model = comp.Properties.GetValueOrDefault(ComponentPropertyKeys.SimBehavior);
                    if (comp.TypeId == "prot_dht11_sensor" || model == "dht11")
                        props += " | Simulated DHT11 requires VCC, DATA, GND. Built-in micros() wraps every 65536 us.";
                    else if (comp.TypeId == "prot_dht22_sensor" || model == "dht22")
                        props += " | Simulated DHT22 with signed temperature and humidity in tenths.";
                    else if (comp.TypeId == "prot_hdc1080" || model == "hdc1080")
                        props += " | Simulated HDC1080 at 0x40, SDA=A4, SCL=A5, built-in Wire transactions only.";
                    else if (comp.TypeId == "prot_lm7805_to220" || model == "lm7805")
                        props += " | Approximate 5V regulator with 2V dropout, no thermal or current limiting.";
                    else if (model == "ic_passthrough")
                        props += " | Pin loads only. No functional device model or protocol responses.";
                }
                sb.AppendLine($"  * {comp.Designator} [{comp.TypeId}] Id={comp.Id} @({comp.X},{comp.Y}) rot={comp.Rotation}°{(string.IsNullOrEmpty(props) ? "" : $" | {props}")}");
            }
            if (ctx.Circuit.Components.Count > 30)
                sb.AppendLine($"  * ... ({ctx.Circuit.Components.Count - 30} more components; use get_all_components tool)");

            foreach (var net in ctx.Circuit.Nets.Take(25))
            {
                string pinList = string.Join(", ", net.ConnectedPins.Select(k => ResolvePinLabel(ctx, k)));
                sb.AppendLine($"  * Net {net.Name}{(net.IsGround ? " (GROUND)" : "")}: [{pinList}]");
            }
        }
        else
        {
            sb.AppendLine("- Circuit Structure: [Excluded by user context-sharing settings]");
        }

        if (sharing.ShareActiveCode)
        {
            sb.AppendLine($"- MCU Presence: {(ctx.Firmware.HasArduinoUno ? $"Arduino Uno R3 ({ctx.Firmware.TargetDesignator}, Id={ctx.Firmware.TargetComponentId})" : "None in schematic")}");
            if (ctx.Firmware.HasEditorComponentMismatch)
                sb.AppendLine($"- WARNING (Firmware Consistency): {ctx.Firmware.MismatchDescription}");
            if (!string.IsNullOrWhiteSpace(ctx.Firmware.FirmwareFilePath))
                sb.AppendLine($"- External Firmware Path: {ctx.Firmware.FirmwareFilePath}");
            if (!string.IsNullOrWhiteSpace(ctx.Firmware.EditorSketchCode))
            {
                sb.AppendLine("- Active Sketch Editor Code:");
                sb.AppendLine("```cpp");
                sb.AppendLine(ctx.Firmware.EditorSketchCode.Length > 3500
                    ? ctx.Firmware.EditorSketchCode[..3500] + "\n// ... (truncated; use get_active_sketch)"
                    : ctx.Firmware.EditorSketchCode);
                sb.AppendLine("```");
            }
        }
        else
        {
            sb.AppendLine("- Firmware Code: [Excluded by user context-sharing settings]");
        }

        if (sharing.ShareCompilerLogs)
            sb.AppendLine($"- Compiler Log: {ctx.Firmware.CompilerLog}");
        else
            sb.AppendLine("- Compiler Log: [Excluded by user context-sharing settings]");

        if (sharing.ShareSimulationOutput)
        {
            sb.AppendLine($"- Simulation Status: Running={ctx.Simulation.IsRunning}, Freshness={ctx.Simulation.Freshness} ({ctx.Simulation.FreshnessReason}), t={ctx.Simulation.SimTimeSeconds * 1000.0:0.2} ms");
            if (!string.IsNullOrEmpty(ctx.Simulation.FaultMessage))
                sb.AppendLine($"- Simulation Fault: {ctx.Simulation.FaultMessage}");
            if (!string.IsNullOrWhiteSpace(ctx.Simulation.SerialTerminalOutput))
            {
                string uart = ctx.Simulation.SerialTerminalOutput.Trim();
                if (uart.Length > 800) uart = "..." + uart[^800..];
                sb.AppendLine($"- Simulated UART Output:\n{uart}");
            }
        }
        else
        {
            sb.AppendLine("- Simulation & UART Output: [Excluded by user context-sharing settings]");
        }

        if (sharing.ShareImportedDocuments && docService is not null)
        {
            var docs = docService.ListDocuments();
            if (docs.Count > 0)
            {
                sb.AppendLine($"- Imported Technical Documents ({docs.Count}): " +
                              string.Join(", ", docs.Select(d => $"{d.FileName} ({d.PageCount}p, id={d.DocumentId})")));
            }
        }

        return sb.ToString();
    }

    internal static string ResolvePinLabel(AiProjectContext ctx, string pinKey)
    {
        int idx = pinKey.IndexOf(':');
        if (idx <= 0) return pinKey;
        string compId = pinKey[..idx];
        string pinName = pinKey[(idx + 1)..];
        var comp = ctx.Circuit.Components.FirstOrDefault(c => c.Id == compId);
        return comp is not null ? $"{comp.Designator}.{pinName}" : pinKey;
    }

    private static string NormalizeLineEndings(string s)
        => (s ?? "").Replace("\r\n", "\n").TrimEnd();
}
