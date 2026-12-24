using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectroFlow.App.Services.AI.Models;

public enum AiProviderKind
{
    OpenAi,
    Anthropic,
    Gemini,
    OpenAiCompatible
}

public enum AiOperatingMode
{
    Chat,
    Assisted,
    Agent
}

public enum AiMessageRole
{
    System,
    User,
    Assistant,
    Tool
}

public enum AiConnectionState
{
    NotConfigured,
    Untested,
    Testing,
    Connected,
    Error
}

public enum AiErrorCategory
{
    None,
    ConfigurationError,
    InvalidKey,
    UnsupportedModel,
    QuotaExceeded,
    RateLimited,
    NetworkFailure,
    Timeout,
    ProviderUnavailable,
    InvalidResponse,
    ToolValidationFailure,
    PermissionDenied,
    Cancelled
}

public sealed record AiModelCapabilities(
    bool SupportsToolCalling = true,
    bool SupportsStreaming = true,
    bool SupportsSystemPrompt = true,
    int MaxContextTokensHint = 128_000);

public sealed record AiToolDefinition(
    string Name,
    string Description,
    JsonObject ParametersSchema,
    bool IsReadOnly,
    bool IsDestructive = false,
    bool RequiresBuildPermission = false,
    bool RequiresSimulationPermission = false,
    bool RequiresWritePermission = false);

public sealed record AiToolCall(
    string CallId,
    string ToolName,
    string ArgumentsJson)
{
    // Opaque Gemini metadata belongs to one part, even in a parallel batch.
    internal string? GeminiThoughtSignature { get; init; }

    public JsonObject? TryParseArguments(out string? parseError)
    {
        parseError = null;
        if (string.IsNullOrWhiteSpace(ArgumentsJson))
            return new JsonObject();

        try
        {
            var node = JsonNode.Parse(ArgumentsJson);
            if (node is JsonObject obj)
                return obj;

            parseError = "Tool arguments must be a JSON object.";
            return null;
        }
        catch (JsonException ex)
        {
            parseError = $"Invalid tool argument JSON: {ex.Message}";
            return null;
        }
    }
}

public sealed record AiToolResult(
    string CallId,
    string ToolName,
    bool Success,
    string ContentJson,
    bool IsStagedProposal = false,
    bool WasBlockedByPolicy = false,
    string? Summary = null);

public sealed record AiMessage(
    AiMessageRole Role,
    string Content,
    IReadOnlyList<AiToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    DateTimeOffset? Timestamp = null);

public sealed record AiUsageInfo(
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens);

public sealed record AiRequest(
    string ProviderId,
    string Model,
    IReadOnlyList<AiMessage> Messages,
    IReadOnlyList<AiToolDefinition> Tools,
    string? SystemPrompt = null,
    double Temperature = 0.2,
    int MaxOutputTokens = 4096,
    bool AllowToolCalling = true,
    bool Stream = true);

public sealed record AiResponse(
    bool Success,
    string Content,
    IReadOnlyList<AiToolCall> ToolCalls,
    AiErrorCategory ErrorCategory = AiErrorCategory.None,
    string? ErrorMessage = null,
    string? FinishReason = null,
    AiUsageInfo? Usage = null,
    string? RawModel = null);

public sealed record AiStreamDelta(
    string? TextDelta = null,
    string? StatusNotice = null);

public sealed record AiConnectionTestResult(
    bool Success,
    AiErrorCategory ErrorCategory,
    string Message,
    string? ModelVerified = null,
    TimeSpan? Latency = null,
    IReadOnlyList<string>? AvailableModels = null);
