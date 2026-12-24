using System.Net;
using System.Text.Json;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.Providers;

public static class AiProviderErrorClassifier
{
    public static (AiErrorCategory Category, string FriendlyMessage, bool IsTransient) ClassifyHttpFailure(
        HttpStatusCode statusCode,
        string? responseBody,
        string? apiKeyToRedact = null)
    {
        string rawMessage = ExtractErrorMessage(responseBody);
        string safeRaw = SecretRedactor.Redact(rawMessage, apiKeyToRedact);
        string lower = safeRaw.ToLowerInvariant();

        if (statusCode == HttpStatusCode.Unauthorized || lower.Contains("invalid_api_key") || lower.Contains("incorrect api key") || lower.Contains("authentication_error") || lower.Contains("api_key_invalid"))
            return (AiErrorCategory.InvalidKey, $"Invalid API key. {ShortDetail(safeRaw)}", false);

        if (statusCode == HttpStatusCode.Forbidden)
        {
            if (lower.Contains("quota") || lower.Contains("billing"))
                return (AiErrorCategory.QuotaExceeded, $"API quota or billing limit exceeded. {ShortDetail(safeRaw)}", false);
            return (AiErrorCategory.InvalidKey, $"Access forbidden (check API key permissions). {ShortDetail(safeRaw)}", false);
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            if (lower.Contains("insufficient_quota") || lower.Contains("exceeded your current quota") || lower.Contains("credit balance is too low"))
                return (AiErrorCategory.QuotaExceeded, $"API quota exceeded. {ShortDetail(safeRaw)}", false);
            return (AiErrorCategory.RateLimited, $"Rate limit reached. {ShortDetail(safeRaw)}", true);
        }

        if (statusCode == HttpStatusCode.NotFound || lower.Contains("model_not_found") || lower.Contains("does not exist") || lower.Contains("unsupported model") || lower.Contains("not found for api version"))
            return (AiErrorCategory.UnsupportedModel, $"Unsupported or unknown model/endpoint. {ShortDetail(safeRaw)}", false);

        if (statusCode == HttpStatusCode.BadRequest && (lower.Contains("model") && (lower.Contains("not supported") || lower.Contains("invalid") || lower.Contains("unknown"))))
            return (AiErrorCategory.UnsupportedModel, $"Unsupported model. {ShortDetail(safeRaw)}", false);

        if ((int)statusCode >= 500 || statusCode == HttpStatusCode.RequestTimeout)
            return (AiErrorCategory.ProviderUnavailable, $"Provider temporarily unavailable (HTTP {(int)statusCode}). {ShortDetail(safeRaw)}", true);

        return (AiErrorCategory.ProviderUnavailable, $"Provider returned HTTP {(int)statusCode}. {ShortDetail(safeRaw)}", false);
    }

    public static (AiErrorCategory Category, string FriendlyMessage, bool IsTransient) ClassifyException(
        Exception ex,
        CancellationToken callerToken,
        string? apiKeyToRedact = null)
    {
        if (ex is OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested)
                return (AiErrorCategory.Cancelled, "Request cancelled by user.", false);
            return (AiErrorCategory.Timeout, "Request timed out waiting for AI provider.", true);
        }

        string safeMsg = SecretRedactor.Redact(ex.Message, apiKeyToRedact);
        if (ex is HttpRequestException)
            return (AiErrorCategory.NetworkFailure, $"Network failure contacting AI provider: {safeMsg}", true);

        if (ex is JsonException)
            return (AiErrorCategory.InvalidResponse, $"Provider returned invalid JSON: {safeMsg}", false);

        return (AiErrorCategory.ProviderUnavailable, $"Provider error: {safeMsg}", false);
    }

    private static string ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object)
                {
                    string msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    string code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    string type = err.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    return string.Join(" ", new[] { type, code, msg }.Where(s => !string.IsNullOrWhiteSpace(s)));
                }
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString() ?? "";
            }
            if (root.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String)
                return topMsg.GetString() ?? "";
        }
        catch
        {
            // Fall back to trimmed plain body
        }
        return body.Length > 260 ? body[..260] + "..." : body;
    }

    private static string ShortDetail(string text)
        => string.IsNullOrWhiteSpace(text) ? "" : (text.Length > 240 ? text[..240] + "..." : text);
}
