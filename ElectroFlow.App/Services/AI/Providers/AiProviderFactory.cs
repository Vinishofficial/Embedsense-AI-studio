using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.Providers;

public sealed class AiProviderFactory
{
    private readonly Func<TimeSpan, HttpClient>? _httpClientFactory;

    public AiProviderFactory(Func<TimeSpan, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static IReadOnlyList<AiProviderKind> SupportedProviders { get; } =
    [
        AiProviderKind.OpenAi,
        AiProviderKind.Anthropic,
        AiProviderKind.Gemini,
        AiProviderKind.OpenAiCompatible
    ];

    public IAiProvider Create(AiProviderKind kind) => kind switch
    {
        AiProviderKind.OpenAi => new OpenAiProvider(_httpClientFactory),
        AiProviderKind.Anthropic => new AnthropicProvider(_httpClientFactory),
        AiProviderKind.Gemini => new GeminiProvider(_httpClientFactory),
        AiProviderKind.OpenAiCompatible => new OpenAiCompatibleProvider(_httpClientFactory),
        _ => throw new NotSupportedException($"AI provider '{kind}' is not supported.")
    };
}
