using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.Providers;

/// <summary>
/// Provider adapter for OpenAI-compatible HTTPS endpoints (Azure OpenAI gateways, OpenRouter, Groq, vLLM, etc.).
/// </summary>
public sealed class OpenAiCompatibleProvider : OpenAiProvider
{
    public OpenAiCompatibleProvider(Func<TimeSpan, HttpClient>? httpClientFactory = null)
        : base(httpClientFactory)
    {
    }

    public override AiProviderKind ProviderKind => AiProviderKind.OpenAiCompatible;
    public override string DisplayName => "OpenAI-Compatible (Custom HTTPS)";

    protected override string ResolveBaseEndpoint(AiProviderSettings settings)
        => (settings.CustomEndpoint ?? "").Trim().TrimEnd('/');
}
