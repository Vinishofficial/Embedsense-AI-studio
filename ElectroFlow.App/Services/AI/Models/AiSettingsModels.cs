namespace ElectroFlow.App.Services.AI.Models;

public sealed record AiContextSharingSettings
{
    public bool ShareActiveCode { get; init; } = true;
    public bool ShareCircuitStructure { get; init; } = true;
    public bool ShareComponentProperties { get; init; } = true;
    public bool ShareCompilerLogs { get; init; } = true;
    public bool ShareSimulationOutput { get; init; } = true;
    public bool ShareImportedDocuments { get; init; } = true;
}

public sealed record AiProviderSettings
{
    public AiProviderKind Provider { get; init; } = AiProviderKind.OpenAi;
    public string Model { get; init; } = "gpt-4o-mini";
    public string CustomEndpoint { get; init; } = "";
    public bool ModelSupportsToolCalling { get; init; } = true;
    public bool EnableStreaming { get; init; } = true;
    public double Temperature { get; init; } = 0.2;

    public AiOperatingMode OperatingMode { get; init; } = AiOperatingMode.Assisted;
    public bool AllowBuildsInChatMode { get; init; } = false;
    public bool RequireApprovalForBuilds { get; init; } = true;
    public bool RequireApprovalForSimulation { get; init; } = true;
    public bool AgentAutoApplyFirmware { get; init; } = false;
    public bool AgentAutoApplyCircuitEdits { get; init; } = false;
    public bool AgentAutoRunBuilds { get; init; } = true;
    public bool AgentAutoRunSimulation { get; init; } = true;

    public int MaxAgentSteps { get; init; } = 8;
    public int MaxToolCallsPerRun { get; init; } = 24;
    public int TimeoutSeconds { get; init; } = 60;
    public int MaxRetries { get; init; } = 2;
    public int MaxTotalTokensPerSession { get; init; } = 0; // 0 = unlimited

    public AiContextSharingSettings ContextSharing { get; init; } = new();

    public string ProviderKey => Provider switch
    {
        AiProviderKind.OpenAi => "openai",
        AiProviderKind.Anthropic => "anthropic",
        AiProviderKind.Gemini => "gemini",
        AiProviderKind.OpenAiCompatible => "openai_compatible",
        _ => "openai"
    };

    public static string GetDefaultModel(AiProviderKind kind) => kind switch
    {
        AiProviderKind.OpenAi => "gpt-4o-mini",
        AiProviderKind.Anthropic => "claude-sonnet-4-20250514",
        AiProviderKind.Gemini => "gemini-2.5-flash",
        AiProviderKind.OpenAiCompatible => "gpt-4o-mini",
        _ => "gpt-4o-mini"
    };

    public static string GetDefaultEndpoint(AiProviderKind kind) => kind switch
    {
        AiProviderKind.OpenAi => "https://api.openai.com/v1",
        AiProviderKind.Anthropic => "https://api.anthropic.com/v1",
        AiProviderKind.Gemini => "https://generativelanguage.googleapis.com/v1beta",
        AiProviderKind.OpenAiCompatible => "",
        _ => "https://api.openai.com/v1"
    };

    public static bool IsToolCallingLikelySupported(AiProviderKind kind, string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        string m = model.Trim().ToLowerInvariant();
        if (m.Contains("o1-mini") || m.Contains("o1-preview") || m.Contains("text-davinci") || m.Contains("embedding"))
            return false;
        return kind is AiProviderKind.OpenAi or AiProviderKind.Anthropic or AiProviderKind.Gemini or AiProviderKind.OpenAiCompatible;
    }
}
