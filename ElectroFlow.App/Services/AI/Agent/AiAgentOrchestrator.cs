using System.Text;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.History;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Providers;
using ElectroFlow.App.Services.AI.Security;
using ElectroFlow.App.Services.AI.Tools;

namespace ElectroFlow.App.Services.AI.Agent;

public sealed class AiAgentOrchestrator
{
    private readonly AiProviderFactory _providerFactory;
    private readonly AiCredentialStore _credentials;
    private readonly AiContextBuilder _contextBuilder;
    private readonly AiToolRegistry _toolRegistry;
    private readonly AiToolExecutor _toolExecutor;
    private readonly AiApprovalManager _approvals;
    private readonly AiResultVerifier _verifier;
    private readonly AiDocumentService _documents;
    private readonly AiAuditLog _auditLog;

    public AiAgentOrchestrator(
        AiProviderFactory providerFactory,
        AiCredentialStore credentials,
        AiContextBuilder contextBuilder,
        AiToolRegistry toolRegistry,
        AiToolExecutor toolExecutor,
        AiApprovalManager approvals,
        AiResultVerifier verifier,
        AiDocumentService documents,
        AiAuditLog auditLog)
    {
        _providerFactory = providerFactory;
        _credentials = credentials;
        _contextBuilder = contextBuilder;
        _toolRegistry = toolRegistry;
        _toolExecutor = toolExecutor;
        _approvals = approvals;
        _verifier = verifier;
        _documents = documents;
        _auditLog = auditLog;
    }

    public async Task<AiAgentRunResult> RunAsync(
        string userPrompt,
        AiProviderSettings settings,
        AiConversationManager conversation,
        IWorkspaceAccessor workspace,
        IProgress<AiAgentProgressUpdate>? progress = null,
        IProgress<AiStreamDelta>? streamProgress = null,
        CancellationToken ct = default)
    {
        var traces = new List<AiToolTraceEntry>();
        var plan = new List<AiPlanStep>();
        int maxSteps = Math.Clamp(settings.MaxAgentSteps, 1, 25);
        int maxToolCalls = Math.Clamp(settings.MaxToolCallsPerRun, 1, 60);
        int toolCallsUsed = 0;

        void Report(AgentExecutionPhase phase, string msg, int step, string? tool = null, string? verification = null)
        {
            progress?.Report(new AiAgentProgressUpdate(
                phase,
                msg,
                step,
                maxSteps,
                toolCallsUsed,
                maxToolCalls,
                tool,
                plan.ToList(),
                verification));
        }

        void MarkPlanStep(int idx, string status)
        {
            for (int i = 0; i < plan.Count; i++)
            {
                if (plan[i].Index == idx)
                    plan[i] = plan[i] with { Status = status };
            }
        }

        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return new AiAgentRunResult(false, AgentExecutionPhase.Failed, "Prompt cannot be empty.", plan, traces, [], [], "No input", ErrorCategory: AiErrorCategory.ConfigurationError);
        }

        if (settings.MaxTotalTokensPerSession > 0 && conversation.TotalTokens >= settings.MaxTotalTokensPerSession)
        {
            string msg = $"Session token limit ({settings.MaxTotalTokensPerSession}) reached. Clear conversation or raise the usage limit in AI Settings.";
            return new AiAgentRunResult(false, AgentExecutionPhase.Failed, msg, plan, traces, [], [], msg, ErrorCategory: AiErrorCategory.QuotaExceeded);
        }

        string? apiKey = _credentials.GetApiKey(settings.Provider);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            string msg = $"No API key configured for {settings.Provider}. Open AI Settings to save your API key.";
            return new AiAgentRunResult(false, AgentExecutionPhase.Failed, msg, plan, traces, [], [], msg, ErrorCategory: AiErrorCategory.InvalidKey);
        }

        var intent = AiTaskPlanner.ClassifyIntent(userPrompt);
        plan.AddRange(AiTaskPlanner.CreatePlan(intent, settings.OperatingMode));

        try
        {
            Report(AgentExecutionPhase.ClassifyingIntent, $"Intent: {intent} ({settings.OperatingMode} Mode)", 0);
            ct.ThrowIfCancellationRequested();

            // Step 1: Collect active context
            if (plan.Count > 0) MarkPlanStep(1, "in_progress");
            Report(AgentExecutionPhase.CollectingContext, "Collecting schematic, netlist, firmware, and simulation snapshot...", 1);
            var initialCtx = await _contextBuilder.BuildAsync(workspace, ct);
            if (plan.Count > 0) MarkPlanStep(1, "done");

            // Step 2: Build plan & system prompt
            if (plan.Count > 1) MarkPlanStep(2, "in_progress");
            Report(AgentExecutionPhase.Planning, "Preparing engineering plan and tool definitions...", 1);

            string systemPrompt = AiTaskPlanner.BuildSystemPrompt(intent, settings, initialCtx, _documents);
            var provider = _providerFactory.Create(settings.Provider);
            var caps = provider.GetCapabilities(settings.Model);
            bool allowTools = settings.ModelSupportsToolCalling && caps.SupportsToolCalling;
            var toolsForMode = allowTools ? FilterToolsForMode(settings) : [];

            conversation.AddUserMessage(userPrompt);
            _auditLog.Record("AgentRunStarted", settings.OperatingMode.ToString(), $"Intent={intent}, Provider={settings.Provider}, Model={settings.Model}");

            var repeatedSignatureCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            AiUsageInfo? runUsage = null;
            string finalText = "";
            bool finishedCleanly = false;

            for (int step = 1; step <= maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested();
                Report(AgentExecutionPhase.Planning, $"Model reasoning step {step}/{maxSteps}...", step);

                var request = new AiRequest(
                    settings.ProviderKey,
                    settings.Model,
                    conversation.GetWindowedMessages(36),
                    toolsForMode,
                    SystemPrompt: systemPrompt,
                    Temperature: settings.Temperature,
                    MaxOutputTokens: 4096,
                    AllowToolCalling: allowTools && step < maxSteps,
                    Stream: settings.EnableStreaming);

                var resp = await provider.SendAsync(request, settings, apiKey, streamProgress, ct);

                if (resp.Usage is not null)
                {
                    conversation.RecordUsage(resp.Usage);
                    runUsage = runUsage is null
                        ? resp.Usage
                        : new AiUsageInfo(
                            runUsage.PromptTokens + resp.Usage.PromptTokens,
                            runUsage.CompletionTokens + resp.Usage.CompletionTokens,
                            runUsage.TotalTokens + resp.Usage.TotalTokens);
                }

                if (!resp.Success)
                {
                    if (plan.Count > 1) MarkPlanStep(2, "failed");
                    string safeErr = SecretRedactor.Redact(resp.ErrorMessage, apiKey);
                    _auditLog.Record("ProviderError", settings.Provider.ToString(), safeErr, allowed: false);
                    var failedVer = await _verifier.VerifyAsync(workspace, _contextBuilder, _approvals, traces, settings.ContextSharing, CancellationToken.None);
                    Report(AgentExecutionPhase.Failed, safeErr, step, verification: failedVer.Summary);
                    return new AiAgentRunResult(
                        false,
                        AgentExecutionPhase.Failed,
                        safeErr,
                        plan,
                        traces,
                        failedVer.Findings,
                        failedVer.ContextReferences,
                        failedVer.Summary,
                        runUsage,
                        resp.ErrorCategory);
                }

                if (resp.ToolCalls.Count == 0)
                {
                    finalText = resp.Content;
                    conversation.AddAssistantMessage(finalText);
                    finishedCleanly = true;
                    break;
                }

                conversation.AddAssistantMessage(resp.Content, resp.ToolCalls);

                bool loopDetected = false;
                foreach (var call in resp.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();

                    if (toolCallsUsed >= maxToolCalls)
                    {
                        var limitErr = new AiToolResult(
                            call.CallId,
                            call.ToolName,
                            false,
                            $"{{\"success\":false,\"error\":\"Maximum tool call limit ({maxToolCalls}) reached. Summarize results now.\"}}",
                            WasBlockedByPolicy: true,
                            Summary: "Max tool call budget reached");
                        conversation.AddToolResult(limitErr);
                        traces.Add(new AiToolTraceEntry(DateTimeOffset.UtcNow, call.ToolName, TrimArgs(call.ArgumentsJson), false, true, false, limitErr.Summary!));
                        loopDetected = true;
                        continue;
                    }

                    string sig = $"{call.ToolName}:{call.ArgumentsJson}";
                    repeatedSignatureCounts[sig] = repeatedSignatureCounts.TryGetValue(sig, out int cnt) ? cnt + 1 : 1;
                    if (repeatedSignatureCounts[sig] >= 3)
                    {
                        var repeatErr = new AiToolResult(
                            call.CallId,
                            call.ToolName,
                            false,
                            "{\"success\":false,\"error\":\"Duplicate tool call loop prevented. Proceed with gathered facts.\"}",
                            WasBlockedByPolicy: true,
                            Summary: "Loop protection triggered");
                        conversation.AddToolResult(repeatErr);
                        traces.Add(new AiToolTraceEntry(DateTimeOffset.UtcNow, call.ToolName, TrimArgs(call.ArgumentsJson), false, true, false, repeatErr.Summary!));
                        loopDetected = true;
                        continue;
                    }

                    toolCallsUsed++;
                    Report(AgentExecutionPhase.ExecutingTool, $"Executing {call.ToolName}...", step, tool: call.ToolName);

                    var result = await _toolExecutor.ExecuteAsync(call, settings, ct);
                    conversation.AddToolResult(result);

                    traces.Add(new AiToolTraceEntry(
                        DateTimeOffset.UtcNow,
                        call.ToolName,
                        TrimArgs(call.ArgumentsJson),
                        result.Success,
                        result.WasBlockedByPolicy,
                        result.IsStagedProposal,
                        result.Summary ?? (result.Success ? "OK" : "Failed")));

                    Report(
                        result.IsStagedProposal ? AgentExecutionPhase.WaitingForApproval : AgentExecutionPhase.AnalyzingResult,
                        $"{call.ToolName}: {result.Summary}",
                        step,
                        tool: call.ToolName);
                }

                if (loopDetected)
                    allowTools = false;
            }

            if (!finishedCleanly && string.IsNullOrWhiteSpace(finalText))
            {
                // Request one concise wrap-up summary without tools if maxSteps exhausted mid-tool-loop
                var wrapReq = new AiRequest(
                    settings.ProviderKey,
                    settings.Model,
                    conversation.GetWindowedMessages(36),
                    [],
                    SystemPrompt: systemPrompt + "\nSummarize the completed steps, staged proposals, and verification results now without calling further tools.",
                    Temperature: settings.Temperature,
                    MaxOutputTokens: 2048,
                    AllowToolCalling: false,
                    Stream: settings.EnableStreaming);
                var wrapResp = await provider.SendAsync(wrapReq, settings, apiKey, streamProgress, ct);
                if (wrapResp.Success && !string.IsNullOrWhiteSpace(wrapResp.Content))
                {
                    finalText = wrapResp.Content;
                    conversation.AddAssistantMessage(finalText);
                }
                else
                {
                    finalText = $"Agent stopped after reaching the configured limit ({maxSteps} steps / {toolCallsUsed} tool calls). Review tool execution traces below.";
                }
            }

            for (int i = 0; i < plan.Count; i++)
            {
                if (plan[i].Status != "failed")
                    plan[i] = plan[i] with { Status = i == plan.Count - 1 ? "in_progress" : "done" };
            }

            Report(AgentExecutionPhase.Verifying, "Verifying circuit/firmware consistency and findings...", maxSteps);
            var verification = await _verifier.VerifyAsync(workspace, _contextBuilder, _approvals, traces, settings.ContextSharing, ct);

            for (int i = 0; i < plan.Count; i++)
                if (plan[i].Status != "failed") plan[i] = plan[i] with { Status = "done" };

            Report(AgentExecutionPhase.Completed, "Completed", maxSteps, verification: verification.Summary);
            _auditLog.Record("AgentRunCompleted", settings.OperatingMode.ToString(), verification.Summary);

            return new AiAgentRunResult(
                true,
                AgentExecutionPhase.Completed,
                finalText,
                plan,
                traces,
                verification.Findings,
                verification.ContextReferences,
                verification.Summary,
                runUsage);
        }
        catch (OperationCanceledException)
        {
            for (int i = 0; i < plan.Count; i++)
                if (plan[i].Status == "in_progress") plan[i] = plan[i] with { Status = "failed" };

            Report(AgentExecutionPhase.Cancelled, "Cancelled by user", 0);
            _auditLog.Record("AgentRunCancelled", "User", "Operation cancelled.", allowed: false);
            return new AiAgentRunResult(
                false,
                AgentExecutionPhase.Cancelled,
                "AI operation cancelled.",
                plan,
                traces,
                [],
                [],
                "Cancelled by user",
                ErrorCategory: AiErrorCategory.Cancelled);
        }
    }

    private IReadOnlyList<AiToolDefinition> FilterToolsForMode(AiProviderSettings settings)
    {
        return _toolRegistry.AllTools
            .Where(t => AiExecutionPolicy.EvaluateToolCall(t, settings).Decision != ToolPermissionDecision.Deny)
            .ToList();
    }

    private static string TrimArgs(string args)
    {
        if (string.IsNullOrWhiteSpace(args) || args == "{}") return "";
        string single = args.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 90 ? single[..90] + "..." : single;
    }
}
