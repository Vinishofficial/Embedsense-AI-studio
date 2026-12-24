using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;

namespace ElectroFlow.App.Services.AI.Agent;

/// <summary>
/// Manages staged firmware diffs, staged multi-step schematic previews, undo/revert state,
/// and inline interactive user approval requests.
/// </summary>
public sealed class AiApprovalManager
{
    private readonly AiAuditLog _auditLog;
    private readonly object _sync = new();

    private FirmwarePatchProposal? _pendingFirmware;
    private CircuitChangeProposal? _pendingCircuit;
    private SchematicDocument? _stagedPreviewDoc;
    private readonly List<ProposedCircuitOperation> _stagedCircuitOps = [];

    private string? _lastAppliedOriginalFirmware;
    private string? _lastAppliedComponentId;

    private PendingApprovalRequest? _activeConfirmation;
    private TaskCompletionSource<bool>? _confirmationTcs;

    public AiApprovalManager(AiAuditLog auditLog)
    {
        _auditLog = auditLog;
    }

    public event Action? StateChanged;

    public FirmwarePatchProposal? PendingFirmwareProposal
    {
        get { lock (_sync) return _pendingFirmware; }
    }

    public CircuitChangeProposal? PendingCircuitProposal
    {
        get { lock (_sync) return _pendingCircuit; }
    }

    public PendingApprovalRequest? ActiveConfirmation
    {
        get { lock (_sync) return _activeConfirmation; }
    }

    public bool CanRevertLastFirmware
    {
        get { lock (_sync) return _lastAppliedOriginalFirmware is not null; }
    }

    public SchematicDocument GetWorkingDocumentForStagedValidation(SchematicDocument liveSnapshot)
    {
        lock (_sync)
            return (_stagedPreviewDoc ?? liveSnapshot).Clone();
    }

    public FirmwarePatchProposal StageFirmwarePatch(
        string targetComponentId,
        string targetDesignator,
        string originalCode,
        string proposedCode,
        string summary)
    {
        var diff = Tools.FirmwareAnalysisEngine.ComputeLineDiff(originalCode, proposedCode);
        var proposal = new FirmwarePatchProposal(
            Guid.NewGuid().ToString("N")[..8],
            summary,
            targetComponentId,
            targetDesignator,
            originalCode,
            proposedCode,
            diff,
            DateTimeOffset.UtcNow);

        lock (_sync)
            _pendingFirmware = proposal;

        _auditLog.Record("StageFirmwarePatch", "AI", $"{targetDesignator}: {summary}");
        StateChanged?.Invoke();
        return proposal;
    }

    public async Task<bool> ApplyPendingFirmwareAsync(IWorkspaceAccessor workspace, CancellationToken ct = default)
    {
        FirmwarePatchProposal? proposal;
        lock (_sync)
            proposal = _pendingFirmware;

        if (proposal is null || proposal.IsApplied || proposal.IsRejected) return false;

        await workspace.RunOnUiThreadAsync(() =>
        {
            workspace.CaptureUndoSnapshot();
            string prevCode = workspace.LiveSketchCode;
            var uno = (!string.IsNullOrEmpty(proposal.TargetComponentId)
                ? workspace.LiveDocument.FindComponent(proposal.TargetComponentId)
                : null)
                ?? workspace.LiveDocument.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");

            lock (_sync)
            {
                _lastAppliedOriginalFirmware = prevCode;
                _lastAppliedComponentId = uno?.Id;
            }

            workspace.LiveSketchCode = proposal.ProposedCode;
            uno?.SetString(ComponentPropertyKeys.SketchCode, proposal.ProposedCode);
            uno?.SetString(ComponentPropertyKeys.FirmwarePath, "");
            workspace.LiveStatusText = $"Applied AI firmware patch to {uno?.Designator ?? "sketch editor"}";
            workspace.RefreshUndoRedo();
        }, ct);

        lock (_sync)
            _pendingFirmware = proposal with { IsApplied = true };

        _auditLog.Record("ApplyFirmwarePatch", "User/AI", $"Applied patch {proposal.ProposalId}: {proposal.Summary}");
        StateChanged?.Invoke();
        return true;
    }

    public async Task<bool> RevertLastAppliedFirmwareAsync(IWorkspaceAccessor workspace, CancellationToken ct = default)
    {
        string? orig;
        string? compId;
        lock (_sync)
        {
            orig = _lastAppliedOriginalFirmware;
            compId = _lastAppliedComponentId;
        }
        if (orig is null) return false;

        await workspace.RunOnUiThreadAsync(() =>
        {
            workspace.CaptureUndoSnapshot();
            var uno = (!string.IsNullOrEmpty(compId) ? workspace.LiveDocument.FindComponent(compId) : null)
                      ?? workspace.LiveDocument.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
            workspace.LiveSketchCode = orig;
            uno?.SetString(ComponentPropertyKeys.SketchCode, orig);
            workspace.LiveStatusText = "Reverted last AI firmware change";
            workspace.RefreshUndoRedo();
        }, ct);

        lock (_sync)
            _lastAppliedOriginalFirmware = null;

        _auditLog.Record("RevertFirmwarePatch", "User", "Reverted last applied AI firmware change.");
        StateChanged?.Invoke();
        return true;
    }

    public void RejectPendingFirmware()
    {
        lock (_sync)
        {
            if (_pendingFirmware is null) return;
            _pendingFirmware = null;
        }
        _auditLog.Record("RejectFirmwarePatch", "User", "User rejected proposed firmware patch.");
        StateChanged?.Invoke();
    }

    public (CircuitChangeProposal Proposal, SchematicDocument PreviewDoc) StageCircuitOperation(
        SchematicDocument liveSnapshot,
        ProposedCircuitOperation op,
        string summary)
    {
        lock (_sync)
        {
            var baseDoc = (_stagedPreviewDoc ?? liveSnapshot).Clone();
            var validationMsgs = new List<string>();
            bool ok = TryApplySingleOperation(baseDoc, op, validationMsgs);

            if (ok)
            {
                _stagedCircuitOps.Add(op);
                _stagedPreviewDoc = baseDoc;
                var compiled = NetlistCompiler.Compile(baseDoc);
                validationMsgs.Add($"Validated netlist preview: {baseDoc.Components.Count} component(s), {baseDoc.Wires.Count} wire(s), {compiled.Nets.Count} net(s).");
            }

            var proposal = new CircuitChangeProposal(
                _pendingCircuit?.ProposalId ?? Guid.NewGuid().ToString("N")[..8],
                summary,
                _stagedCircuitOps.ToList(),
                validationMsgs,
                ok && _stagedCircuitOps.Count > 0,
                DateTimeOffset.UtcNow);

            _pendingCircuit = proposal;
            _auditLog.Record("StageCircuitOperation", "AI", $"{op.Kind}: {op.Description}", ok);
            StateChanged?.Invoke();
            return (proposal, baseDoc);
        }
    }

    public async Task<bool> ApplyPendingCircuitProposalAsync(IWorkspaceAccessor workspace, CancellationToken ct = default)
    {
        List<ProposedCircuitOperation> ops;
        CircuitChangeProposal? proposal;
        lock (_sync)
        {
            proposal = _pendingCircuit;
            if (proposal is null || !proposal.IsValid || _stagedCircuitOps.Count == 0) return false;
            ops = _stagedCircuitOps.ToList();
        }

        bool success = await workspace.RunOnUiThreadAsync(() =>
        {
            // Validate on a clone first so we never leave LiveDocument half-mutated!
            var checkDoc = workspace.LiveDocument.Clone();
            var msgs = new List<string>();
            foreach (var op in ops)
            {
                if (!TryApplySingleOperation(checkDoc, op, msgs))
                    return false;
            }

            workspace.CaptureUndoSnapshot();
            foreach (var op in ops)
                TryApplySingleOperation(workspace.LiveDocument, op, msgs);

            workspace.NotifyCircuitEdited();
            workspace.RefreshCanvas();
            workspace.RefreshUndoRedo();
            workspace.LiveStatusText = $"Applied {ops.Count} AI circuit change(s)";
            return true;
        }, ct);

        if (success)
        {
            lock (_sync)
            {
                _stagedCircuitOps.Clear();
                _stagedPreviewDoc = null;
                _pendingCircuit = proposal with { IsApplied = true };
            }
            _auditLog.Record("ApplyCircuitProposal", "User/AI", $"Applied {ops.Count} circuit operation(s).");
            StateChanged?.Invoke();
        }

        return success;
    }

    public void RejectPendingCircuitProposal()
    {
        lock (_sync)
        {
            _stagedCircuitOps.Clear();
            _stagedPreviewDoc = null;
            _pendingCircuit = null;
        }
        _auditLog.Record("RejectCircuitProposal", "User", "User rejected proposed circuit modifications.");
        StateChanged?.Invoke();
    }

    public async Task<bool> RequestConfirmationAsync(
        string title,
        string description,
        string toolName,
        bool isDestructive,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req = new PendingApprovalRequest(
            Guid.NewGuid().ToString("N")[..8],
            title,
            description,
            toolName,
            isDestructive,
            DateTimeOffset.UtcNow);

        lock (_sync)
        {
            _confirmationTcs?.TrySetResult(false);
            _activeConfirmation = req;
            _confirmationTcs = tcs;
        }

        _auditLog.Record("RequestConfirmation", "AI", $"{toolName}: {title}");
        StateChanged?.Invoke();

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            return await tcs.Task;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_confirmationTcs, tcs))
                {
                    _activeConfirmation = null;
                    _confirmationTcs = null;
                }
            }
            StateChanged?.Invoke();
        }
    }

    public void ResolveConfirmation(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        PendingApprovalRequest? req;
        lock (_sync)
        {
            tcs = _confirmationTcs;
            req = _activeConfirmation;
            _confirmationTcs = null;
            _activeConfirmation = null;
        }

        if (req is not null)
            _auditLog.Record("ResolveConfirmation", "User", $"{req.ToolName} approved={approved}", approved);

        tcs?.TrySetResult(approved);
        StateChanged?.Invoke();
    }

    public static bool TryApplySingleOperation(SchematicDocument doc, ProposedCircuitOperation op, List<string> messages)
    {
        switch (op.Kind)
        {
            case CircuitOperationKind.AddComponent:
            {
                if (string.IsNullOrWhiteSpace(op.TypeId))
                {
                    messages.Add("Missing component TypeId.");
                    return false;
                }
                var tmpl = ComponentCatalog.Get(op.TypeId);
                if (tmpl is null)
                {
                    messages.Add($"Unknown component TypeId '{op.TypeId}' in ComponentCatalog.");
                    return false;
                }
                string designator = string.IsNullOrWhiteSpace(op.Designator)
                    ? doc.NextDesignator(tmpl.DesignatorPrefix)
                    : op.Designator.Trim();

                double sx = LogicalGrid.Snap(op.X);
                double sy = LogicalGrid.Snap(op.Y);
                int rot = LogicalGrid.NormalizeRotation(op.Rotation);

                var comp = ComponentCatalog.Create(tmpl.TypeId, designator, sx, sy, rot);
                if (!string.IsNullOrWhiteSpace(op.ComponentId))
                    comp.Id = op.ComponentId;

                if (op.PropertiesToSet is not null)
                {
                    foreach (var kv in op.PropertiesToSet)
                        comp.SetString(kv.Key, kv.Value);
                }

                // Verify every pin aligns to 10px logical grid
                foreach (var pin in comp.Pins)
                {
                    var pos = comp.GetPinWorldPosition(pin);
                    if (!LogicalGrid.IsGridAligned(pos))
                    {
                        messages.Add($"Component {designator} pin '{pin.Name}' failed 10px grid alignment.");
                        return false;
                    }
                }

                doc.Components.Add(comp);
                messages.Add($"Added {comp.Designator} ({comp.DisplayName}, Id={comp.Id}) at ({comp.X},{comp.Y}) rot={comp.Rotation}°.");
                return true;
            }

            case CircuitOperationKind.UpdateProperties:
            {
                var comp = FindComponentByIdOrDesignator(doc, op.ComponentId);
                if (comp is null)
                {
                    messages.Add($"Component '{op.ComponentId}' not found.");
                    return false;
                }
                if (op.PropertiesToSet is null || op.PropertiesToSet.Count == 0)
                {
                    messages.Add("No properties provided to update.");
                    return false;
                }

                foreach (var kv in op.PropertiesToSet)
                {
                    if (string.Equals(kv.Key, "designator", StringComparison.OrdinalIgnoreCase))
                        comp.Designator = kv.Value.Trim();
                    else if (string.Equals(kv.Key, ComponentPropertyKeys.ResistanceOhms, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!double.TryParse(kv.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) || !double.IsFinite(r) || r <= 0)
                        {
                            messages.Add($"Invalid resistanceOhms '{kv.Value}' (must be > 0).");
                            return false;
                        }
                        comp.SetDouble(ComponentPropertyKeys.ResistanceOhms, r);
                    }
                    else if (string.Equals(kv.Key, ComponentPropertyKeys.CapacitanceFarads, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!double.TryParse(kv.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double c) || !double.IsFinite(c) || c <= 0)
                        {
                            messages.Add($"Invalid capacitanceFarads '{kv.Value}' (must be > 0).");
                            return false;
                        }
                        comp.SetDouble(ComponentPropertyKeys.CapacitanceFarads, c);
                    }
                    else if (string.Equals(kv.Key, ComponentPropertyKeys.PotentiometerPosition, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!double.TryParse(kv.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p) || !double.IsFinite(p) || p < 0 || p > 1)
                        {
                            messages.Add($"Invalid potPosition '{kv.Value}' (must be 0..1).");
                            return false;
                        }
                        comp.SetDouble(ComponentPropertyKeys.PotentiometerPosition, p);
                    }
                    else if (string.Equals(kv.Key, ComponentPropertyKeys.VoltageVolts, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!double.TryParse(kv.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                        {
                            messages.Add($"Invalid voltageVolts '{kv.Value}'.");
                            return false;
                        }
                        comp.SetDouble(ComponentPropertyKeys.VoltageVolts, v);
                    }
                    else
                    {
                        comp.SetString(kv.Key, kv.Value);
                    }
                }
                messages.Add($"Updated properties on {comp.Designator} ({comp.Id}).");
                return true;
            }

            case CircuitOperationKind.RemoveComponent:
            {
                var comp = FindComponentByIdOrDesignator(doc, op.ComponentId);
                if (comp is null)
                {
                    messages.Add($"Component '{op.ComponentId}' not found.");
                    return false;
                }
                doc.RemoveComponent(comp.Id);
                messages.Add($"Removed {comp.Designator} ({comp.Id}) and attached wires.");
                return true;
            }

            case CircuitOperationKind.CreateWire:
            {
                var compA = FindComponentByIdOrDesignator(doc, op.StartComponentId);
                var compB = FindComponentByIdOrDesignator(doc, op.EndComponentId);
                if (compA is null || compB is null)
                {
                    messages.Add($"Wire endpoint component not found: start='{op.StartComponentId}', end='{op.EndComponentId}'.");
                    return false;
                }
                var pinA = compA.Pins.FirstOrDefault(p => string.Equals(p.Name, op.StartPinName, StringComparison.OrdinalIgnoreCase));
                var pinB = compB.Pins.FirstOrDefault(p => string.Equals(p.Name, op.EndPinName, StringComparison.OrdinalIgnoreCase));
                if (pinA is null || pinB is null)
                {
                    messages.Add($"Invalid pin name on wire: {compA.Designator}.{op.StartPinName} -> {compB.Designator}.{op.EndPinName}.");
                    return false;
                }

                var ptA = compA.GetPinWorldPosition(pinA);
                var ptB = compB.GetPinWorldPosition(pinB);
                var wire = new Wire
                {
                    Id = string.IsNullOrWhiteSpace(op.WireId) ? Guid.NewGuid().ToString("N")[..8] : op.WireId,
                    StartPin = new PinRef(compA.Id, pinA.Name),
                    EndPin = new PinRef(compB.Id, pinB.Name),
                    Points = OrthogonalRouter.Route(ptA, ptB, op.HorizontalFirst)
                };
                doc.Wires.Add(wire);
                messages.Add($"Created wire {wire.Id}: {compA.Designator}.{pinA.Name} -> {compB.Designator}.{pinB.Name}.");
                return true;
            }

            case CircuitOperationKind.RemoveWire:
            {
                int count = doc.Wires.RemoveAll(w => string.Equals(w.Id, op.WireId, StringComparison.Ordinal));
                if (count == 0)
                {
                    messages.Add($"Wire '{op.WireId}' not found.");
                    return false;
                }
                doc.Probes.RemoveAll(p => p.TargetKind == ProbeTargetKind.Wire && string.Equals(p.TargetId, op.WireId, StringComparison.Ordinal));
                messages.Add($"Removed wire '{op.WireId}'.");
                return true;
            }

            default:
                messages.Add($"Unsupported circuit operation kind '{op.Kind}'.");
                return false;
        }
    }

    public static ElectronicComponent? FindComponentByIdOrDesignator(SchematicDocument doc, string? idOrDesignator)
    {
        if (string.IsNullOrWhiteSpace(idOrDesignator)) return null;
        return doc.Components.FirstOrDefault(c => string.Equals(c.Id, idOrDesignator, StringComparison.Ordinal))
            ?? doc.Components.FirstOrDefault(c => string.Equals(c.Designator, idOrDesignator, StringComparison.OrdinalIgnoreCase));
    }
}
