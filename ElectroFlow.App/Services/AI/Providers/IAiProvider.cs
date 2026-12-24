using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.Providers;

public interface IAiProvider
{
    AiProviderKind ProviderKind { get; }
    string DisplayName { get; }

    AiModelCapabilities GetCapabilities(string model);

    Task<AiConnectionTestResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken ct = default);

    Task<AiResponse> SendAsync(
        AiRequest request,
        AiProviderSettings settings,
        string apiKey,
        IProgress<AiStreamDelta>? streamProgress = null,
        CancellationToken ct = default);
}
