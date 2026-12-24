namespace ElectroFlow.App.Services.AI.Models;

public sealed record DiffLine(
    char Prefix, // ' ', '+', '-'
    int? OldLineNumber,
    int? NewLineNumber,
    string Text);

public sealed record FirmwarePatchProposal(
    string ProposalId,
    string Summary,
    string TargetComponentId,
    string TargetDesignator,
    string OriginalCode,
    string ProposedCode,
    IReadOnlyList<DiffLine> DiffLines,
    DateTimeOffset CreatedAt,
    bool IsApplied = false,
    bool IsRejected = false);

public enum CircuitOperationKind
{
    AddComponent,
    RemoveComponent,
    UpdateProperties,
    CreateWire,
    RemoveWire
}

public sealed record ProposedCircuitOperation(
    string OperationId,
    CircuitOperationKind Kind,
    string Description,
    string? ComponentId = null,
    string? TypeId = null,
    string? Designator = null,
    double X = 0,
    double Y = 0,
    int Rotation = 0,
    IReadOnlyDictionary<string, string>? PropertiesToSet = null,
    string? WireId = null,
    string? StartComponentId = null,
    string? StartPinName = null,
    string? EndComponentId = null,
    string? EndPinName = null,
    bool HorizontalFirst = true);

public sealed record CircuitChangeProposal(
    string ProposalId,
    string Summary,
    IReadOnlyList<ProposedCircuitOperation> Operations,
    IReadOnlyList<string> ValidationMessages,
    bool IsValid,
    DateTimeOffset CreatedAt,
    bool IsApplied = false,
    bool IsRejected = false);

public sealed record PendingApprovalRequest(
    string RequestId,
    string Title,
    string Description,
    string ToolName,
    bool IsDestructive,
    DateTimeOffset RequestedAt);
