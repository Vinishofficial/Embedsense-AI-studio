using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.Security;

public enum ToolPermissionDecision
{
    AllowImmediate,
    StageProposalForApproval,
    PromptUserForConfirmation,
    Deny
}

public sealed record PolicyEvaluationResult(
    ToolPermissionDecision Decision,
    string Reason);

/// <summary>
/// Enforces strict operating-mode permissions, HTTPS endpoint rules, and workspace containment.
/// </summary>
public static class AiExecutionPolicy
{
    public static PolicyEvaluationResult EvaluateToolCall(
        AiToolDefinition tool,
        AiProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(settings);

        // Read-only tools are always allowed (subject to context sharing filtering inside the context/tool output).
        if (tool.IsReadOnly && !tool.RequiresBuildPermission && !tool.RequiresSimulationPermission && !tool.RequiresWritePermission && !tool.IsDestructive)
        {
            return new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Read-only inspection tool.");
        }

        switch (settings.OperatingMode)
        {
            case AiOperatingMode.Chat:
                if (tool.RequiresBuildPermission && settings.AllowBuildsInChatMode)
                    return new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Build explicitly permitted in Chat Mode with confirmation.");
                return new PolicyEvaluationResult(
                    ToolPermissionDecision.Deny,
                    $"Tool '{tool.Name}' is blocked in Chat Mode (read-only). Switch to Assisted or Agent Mode.");

            case AiOperatingMode.Assisted:
                if (tool.IsDestructive)
                    return new PolicyEvaluationResult(ToolPermissionDecision.StageProposalForApproval, "Destructive schematic edits are staged for explicit user approval.");
                if (tool.RequiresWritePermission)
                    return new PolicyEvaluationResult(ToolPermissionDecision.StageProposalForApproval, "Modifications in Assisted Mode are staged for user preview and approval.");
                if (tool.RequiresBuildPermission)
                {
                    return settings.RequireApprovalForBuilds
                        ? new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Build requires user confirmation in Assisted Mode.")
                        : new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Build allowed by user settings.");
                }
                if (tool.RequiresSimulationPermission)
                {
                    return settings.RequireApprovalForSimulation
                        ? new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Simulation control requires user confirmation in Assisted Mode.")
                        : new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Simulation control allowed by user settings.");
                }
                return new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Allowed in Assisted Mode.");

            case AiOperatingMode.Agent:
                if (tool.IsDestructive)
                    return new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Destructive operations always require explicit user confirmation.");
                if (tool.RequiresWritePermission)
                {
                    // Firmware vs Circuit edit permissions in Agent Mode
                    bool isFirmwareTool = tool.Name is "replace_firmware_code" or "apply_approved_firmware_patch";
                    bool autoAllowed = isFirmwareTool ? settings.AgentAutoApplyFirmware : settings.AgentAutoApplyCircuitEdits;
                    return autoAllowed
                        ? new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Authorized in Agent Mode.")
                        : new PolicyEvaluationResult(ToolPermissionDecision.StageProposalForApproval, "Staged for user approval per Agent Mode edit policy.");
                }
                if (tool.RequiresBuildPermission)
                {
                    return settings.AgentAutoRunBuilds
                        ? new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Build authorized in Agent Mode.")
                        : new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Build requires confirmation per Agent Mode settings.");
                }
                if (tool.RequiresSimulationPermission)
                {
                    return settings.AgentAutoRunSimulation
                        ? new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Simulation control authorized in Agent Mode.")
                        : new PolicyEvaluationResult(ToolPermissionDecision.PromptUserForConfirmation, "Simulation control requires confirmation per Agent Mode settings.");
                }
                return new PolicyEvaluationResult(ToolPermissionDecision.AllowImmediate, "Allowed in Agent Mode.");

            default:
                return new PolicyEvaluationResult(ToolPermissionDecision.Deny, "Unknown operating mode.");
        }
    }

    public static bool ValidateHttpsEndpoint(string? endpoint, out Uri? validatedUri, out string? error)
    {
        validatedUri = null;
        error = null;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            error = "API endpoint URL cannot be empty.";
            return false;
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            error = "Invalid endpoint URL syntax.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only HTTPS endpoints are permitted for AI provider requests.";
            return false;
        }

        validatedUri = uri;
        return true;
    }

    public static bool IsSafeUserDocumentPath(string? filePath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "File path is empty.";
            return false;
        }

        try
        {
            string full = Path.GetFullPath(filePath);
            if (!File.Exists(full))
            {
                error = $"File does not exist: {full}";
                return false;
            }
            string ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext is not (".pdf" or ".txt" or ".md" or ".csv" or ".json" or ".lib" or ".sub" or ".mod"))
            {
                error = $"Unsupported documentation file extension '{ext}'. Allowed: .pdf, .txt, .md, .csv, .json, .lib, .sub, .mod.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid file path: {ex.Message}";
            return false;
        }
    }
}
