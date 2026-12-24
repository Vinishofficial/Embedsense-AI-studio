namespace ElectroFlow.App.Services.AI.Models;

public enum AgentExecutionPhase
{
    Idle,
    ClassifyingIntent,
    CollectingContext,
    Planning,
    ExecutingTool,
    WaitingForApproval,
    AnalyzingResult,
    Correcting,
    Verifying,
    Completed,
    Failed,
    Cancelled
}

public sealed record AiPlanStep(
    int Index,
    string Title,
    string Status); // pending, in_progress, done, failed, skipped

public sealed record AiToolTraceEntry(
    DateTimeOffset Timestamp,
    string ToolName,
    string ArgumentsSummary,
    bool Success,
    bool WasBlocked,
    bool IsStagedProposal,
    string ResultSummary);

public sealed record AiAgentProgressUpdate(
    AgentExecutionPhase Phase,
    string StatusMessage,
    int CurrentStep,
    int MaxSteps,
    int ToolCallsUsed,
    int MaxToolCalls,
    string? ActiveToolName = null,
    IReadOnlyList<AiPlanStep>? PlanSteps = null,
    string? VerificationSummary = null);

public sealed record AiFinding(
    string Severity, // Info, Warning, Error
    string Source,   // DeterministicCheck | Simulation | Compiler | Datasheet | AIHypothesis
    string Title,
    string Detail,
    string? ComponentOrPin = null);

public sealed record AiAgentRunResult(
    bool Success,
    AgentExecutionPhase FinalPhase,
    string FinalMessage,
    IReadOnlyList<AiPlanStep> PlanSteps,
    IReadOnlyList<AiToolTraceEntry> ToolTraces,
    IReadOnlyList<AiFinding> Findings,
    IReadOnlyList<string> ContextReferences,
    string VerificationSummary,
    AiUsageInfo? TotalUsage = null,
    AiErrorCategory ErrorCategory = AiErrorCategory.None);

public sealed record ImportedDocumentChunk(
    string DocumentId,
    string FileName,
    int PageNumber,
    int ChunkIndex,
    string Text);

public sealed record ImportedDocumentInfo(
    string DocumentId,
    string FileName,
    string FilePath,
    string FileType,
    int PageCount,
    int ChunkCount,
    DateTimeOffset ImportedAt);

public sealed record DocumentSearchHit(
    string DocumentId,
    string FileName,
    int PageNumber,
    int ChunkIndex,
    double Score,
    string Passage);
