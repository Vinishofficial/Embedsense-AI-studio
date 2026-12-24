using System.Text;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Tools;

namespace ElectroFlow.App.Services.AI.Agent;

public sealed record AiVerificationOutcome(
    bool Passed,
    string Summary,
    IReadOnlyList<AiFinding> Findings,
    IReadOnlyList<string> ContextReferences);

public sealed class AiResultVerifier
{
    public async Task<AiVerificationOutcome> VerifyAsync(
        IWorkspaceAccessor workspace,
        AiContextBuilder contextBuilder,
        AiApprovalManager approvals,
        IReadOnlyList<AiToolTraceEntry> traces,
        AiContextSharingSettings sharing,
        CancellationToken ct = default)
    {
        var ctx = await contextBuilder.BuildAsync(workspace, ct);
        var findings = new List<AiFinding>();
        var refs = new List<string>();

        if (sharing.ShareCircuitStructure)
        {
            refs.Add($"Schematic: {ctx.Circuit.Title} ({ctx.Circuit.Components.Count} parts, {ctx.Circuit.Wires.Count} wires, {ctx.Circuit.Nets.Count} nets)");
            var topo = CircuitAnalysisEngine.AnalyzeTopology(ctx);
            findings.AddRange(topo.Findings);

            if (sharing.ShareActiveCode && ctx.Firmware.HasArduinoUno)
            {
                refs.Add($"Firmware: {ctx.Firmware.TargetDesignator} ({ctx.Firmware.EditorSketchCode.Split('\n').Length} lines)");
                var fw = FirmwareAnalysisEngine.AnalyzeSketch(ctx.Firmware.EditorSketchCode);
                findings.AddRange(CircuitAnalysisEngine.CheckGpioAssignments(ctx, fw));
            }
        }

        if (sharing.ShareSimulationOutput)
        {
            refs.Add($"Simulation: {ctx.Simulation.Freshness} @ {ctx.Simulation.SimTimeSeconds * 1000.0:0.1} ms");
            if (!string.IsNullOrEmpty(ctx.Simulation.FaultMessage))
                findings.Add(new AiFinding("Error", "Simulation", "Simulation Fault", ctx.Simulation.FaultMessage));
        }

        if (approvals.PendingFirmwareProposal is { IsApplied: false, IsRejected: false } fp)
            refs.Add($"Pending Firmware Patch: {fp.ProposalId} ({fp.Summary})");

        if (approvals.PendingCircuitProposal is { IsApplied: false, IsRejected: false } cp)
            refs.Add($"Pending Circuit Proposal: {cp.ProposalId} ({cp.Operations.Count} op(s), valid={cp.IsValid})");

        int errCount = findings.Count(f => f.Severity == "Error");
        int warnCount = findings.Count(f => f.Severity == "Warning");
        int failedTools = traces.Count(t => !t.Success && !t.WasBlocked);

        var sb = new StringBuilder();
        sb.Append($"Verified state: {errCount} deterministic error(s), {warnCount} warning(s), {traces.Count} tool call(s)");
        if (failedTools > 0) sb.Append($", {failedTools} tool error(s)");
        if (approvals.PendingFirmwareProposal is { IsApplied: false })
            sb.Append(", firmware diff awaiting Apply");
        if (approvals.PendingCircuitProposal is { IsApplied: false })
            sb.Append(", circuit edit awaiting Apply");
        sb.Append('.');

        return new AiVerificationOutcome(errCount == 0 && failedTools == 0, sb.ToString(), findings, refs);
    }
}
