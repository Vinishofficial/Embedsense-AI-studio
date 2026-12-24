using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.Providers;

public sealed class GeminiProvider : IAiProvider
{
    private readonly Func<TimeSpan, HttpClient> _httpClientFactory;

    public GeminiProvider(Func<TimeSpan, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory ?? (timeout => new HttpClient { Timeout = timeout });
    }

    public AiProviderKind ProviderKind => AiProviderKind.Gemini;
    public string DisplayName => "Google Gemini";

    public AiModelCapabilities GetCapabilities(string model)
        => new(SupportsToolCalling: true, SupportsStreaming: true, SupportsSystemPrompt: true, MaxContextTokensHint: 1_000_000);

    private static string ResolveEndpoint(AiProviderSettings settings)
    {
        string raw = string.IsNullOrWhiteSpace(settings.CustomEndpoint)
            ? AiProviderSettings.GetDefaultEndpoint(AiProviderKind.Gemini)
            : settings.CustomEndpoint.Trim();
        return raw.TrimEnd('/');
    }

    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiConnectionTestResult(false, AiErrorCategory.InvalidKey, "Gemini API key is required.");

        string endpoint = ResolveEndpoint(settings);
        if (!AiExecutionPolicy.ValidateHttpsEndpoint(endpoint, out _, out string? urlErr))
            return new AiConnectionTestResult(false, AiErrorCategory.ConfigurationError, urlErr ?? "Invalid HTTPS endpoint.");

        if (string.IsNullOrWhiteSpace(settings.Model))
            return new AiConnectionTestResult(false, AiErrorCategory.UnsupportedModel, "Model name cannot be empty.");

        string modelId = NormalizeModelName(settings.Model);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300));
        using var client = _httpClientFactory(timeout);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var sw = Stopwatch.StartNew();
        try
        {
            var pingPayload = new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = "Reply OK" } }
                    }
                },
                ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = 4 }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/models/{Uri.EscapeDataString(modelId)}:generateContent");
            req.Headers.Add("x-goog-api-key", apiKey.Trim());
            req.Content = new StringContent(pingPayload.ToJsonString(), Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                var classified = AiProviderErrorClassifier.ClassifyHttpFailure(resp.StatusCode, body, apiKey);
                return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage, Latency: sw.Elapsed);
            }

            var parsed = ParseNonStreamingResponse(body);
            if (!parsed.Success)
                return new AiConnectionTestResult(false, parsed.ErrorCategory, parsed.ErrorMessage ?? "Invalid Gemini response.", Latency: sw.Elapsed);

            return new AiConnectionTestResult(
                true,
                AiErrorCategory.None,
                $"Connected to Google Gemini (model: {modelId}).",
                ModelVerified: modelId,
                Latency: sw.Elapsed);
        }
        catch (Exception ex)
        {
            var classified = AiProviderErrorClassifier.ClassifyException(ex, ct, apiKey);
            return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage, Latency: sw.Elapsed);
        }
    }

    public async Task<AiResponse> SendAsync(
        AiRequest request,
        AiProviderSettings settings,
        string apiKey,
        IProgress<AiStreamDelta>? streamProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiResponse(false, "", [], AiErrorCategory.InvalidKey, "API key is missing.");

        string endpoint = ResolveEndpoint(settings);
        if (!AiExecutionPolicy.ValidateHttpsEndpoint(endpoint, out _, out string? urlErr))
            return new AiResponse(false, "", [], AiErrorCategory.ConfigurationError, urlErr);

        string modelId = NormalizeModelName(request.Model);
        bool useTools = request.AllowToolCalling && settings.ModelSupportsToolCalling && request.Tools.Count > 0;
        bool useStream = request.Stream && settings.EnableStreaming && streamProgress is not null;

        int maxAttempts = Math.Clamp(settings.MaxRetries, 0, 5) + 1;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300));

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var client = _httpClientFactory(timeout);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                var payload = BuildRequestPayload(request, useTools);
                string action = useStream ? "streamGenerateContent?alt=sse" : "generateContent";
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/models/{Uri.EscapeDataString(modelId)}:{action}");
                httpReq.Headers.Add("x-goog-api-key", apiKey.Trim());
                httpReq.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

                var compOpt = useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                using var httpResp = await client.SendAsync(httpReq, compOpt, timeoutCts.Token);

                if (!httpResp.IsSuccessStatusCode)
                {
                    string errBody = await httpResp.Content.ReadAsStringAsync(timeoutCts.Token);
                    var classified = AiProviderErrorClassifier.ClassifyHttpFailure(httpResp.StatusCode, errBody, apiKey);
                    if (classified.IsTransient && attempt < maxAttempts && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), ct);
                        continue;
                    }
                    return new AiResponse(false, "", [], classified.Category, classified.FriendlyMessage);
                }

                string? mediaType = httpResp.Content.Headers.ContentType?.MediaType;
                bool isSse = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

                if (useStream && (isSse || !string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)))
                {
                    await using var stream = await httpResp.Content.ReadAsStreamAsync(timeoutCts.Token);
                    return await ParseStreamingResponseAsync(stream, streamProgress, timeoutCts.Token);
                }

                string json = await httpResp.Content.ReadAsStringAsync(timeoutCts.Token);
                var parsed = ParseNonStreamingResponse(json);
                if (useStream && parsed.Success && !string.IsNullOrEmpty(parsed.Content))
                    streamProgress?.Report(new AiStreamDelta(TextDelta: parsed.Content));
                return parsed;
            }
            catch (Exception ex)
            {
                var classified = AiProviderErrorClassifier.ClassifyException(ex, ct, apiKey);
                if (classified.IsTransient && attempt < maxAttempts && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), ct);
                    continue;
                }
                return new AiResponse(false, "", [], classified.Category, classified.FriendlyMessage);
            }
        }

        return new AiResponse(false, "", [], AiErrorCategory.ProviderUnavailable, "Request failed after retries.");
    }

    private static string NormalizeModelName(string model)
    {
        string m = model.Trim();
        return m.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? m["models/".Length..] : m;
    }

    private static JsonObject BuildRequestPayload(AiRequest request, bool includeTools)
    {
        var contents = new JsonArray();
        var pendingFunctionResponses = new JsonArray();

        void FlushToolResponses()
        {
            if (pendingFunctionResponses.Count == 0) return;
            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = pendingFunctionResponses
            });
            pendingFunctionResponses = new JsonArray();
        }

        foreach (var m in request.Messages)
        {
            if (m.Role == AiMessageRole.System) continue;

            if (m.Role == AiMessageRole.Tool)
            {
                JsonNode parsedResp;
                try
                {
                    parsedResp = JsonNode.Parse(m.Content) ?? new JsonObject { ["result"] = m.Content };
                }
                catch
                {
                    parsedResp = new JsonObject { ["result"] = m.Content };
                }

                pendingFunctionResponses.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = m.ToolName ?? "tool",
                        ["response"] = parsedResp
                    }
                });
                continue;
            }

            FlushToolResponses();

            if (m.Role == AiMessageRole.User)
            {
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = m.Content } }
                });
            }
            else if (m.Role == AiMessageRole.Assistant)
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(m.Content))
                    parts.Add(new JsonObject { ["text"] = m.Content });

                if (m.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in m.ToolCalls)
                    {
                        JsonNode argsNode;
                        try
                        {
                            argsNode = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson) ?? new JsonObject();
                        }
                        catch
                        {
                            argsNode = new JsonObject();
                        }
                        var callPart = new JsonObject
                        {
                            ["functionCall"] = new JsonObject
                            {
                                ["name"] = tc.ToolName,
                                ["args"] = argsNode
                            }
                        };
                        if (tc.GeminiThoughtSignature is { } signature)
                            callPart["thoughtSignature"] = signature;
                        parts.Add(callPart);
                    }
                }
                if (parts.Count == 0)
                    parts.Add(new JsonObject { ["text"] = "" });

                contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
            }
        }
        FlushToolResponses();

        var root = new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = request.Temperature,
                ["maxOutputTokens"] = request.MaxOutputTokens
            }
        };

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            root["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = request.SystemPrompt } }
            };
        }

        if (includeTools && request.Tools.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var tool in request.Tools)
            {
                decls.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.ParametersSchema.DeepClone()
                });
            }
            root["tools"] = new JsonArray
            {
                new JsonObject { ["functionDeclarations"] = decls }
            };
        }

        return root;
    }

    internal static AiResponse ParseNonStreamingResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Empty Gemini response.");

        try
        {
            using var doc = JsonDocument.Parse(json);
            return ExtractFromCandidateDocument(doc.RootElement, null, out _);
        }
        catch (JsonException ex)
        {
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, $"Invalid Gemini JSON: {ex.Message}");
        }
    }

    internal static async Task<AiResponse> ParseStreamingResponseAsync(
        Stream stream,
        IProgress<AiStreamDelta>? progress,
        CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        var rawNonSseBuffer = new StringBuilder();
        bool sawSseDataLine = false;
        var toolCalls = new List<AiToolCall>();
        string? finishReason = null;
        AiUsageInfo? usage = null;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (!sawSseDataLine) rawNonSseBuffer.AppendLine(line);
                continue;
            }
            sawSseDataLine = true;

            string data = line[5..].Trim();
            if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var partial = ExtractFromCandidateDocument(doc.RootElement, progress, out var chunkText);
                if (!partial.Success) return partial;
                sb.Append(chunkText);
                toolCalls.AddRange(partial.ToolCalls);
                if (!string.IsNullOrEmpty(partial.FinishReason)) finishReason = partial.FinishReason;
                if (partial.Usage is not null) usage = partial.Usage;
            }
            catch (JsonException)
            {
                return new AiResponse(false, sb.ToString(), [], AiErrorCategory.InvalidResponse, "Malformed SSE chunk from Gemini.");
            }
        }

        if (!sawSseDataLine && rawNonSseBuffer.Length > 0)
        {
            var fallback = ParseNonStreamingResponse(rawNonSseBuffer.ToString());
            if (fallback.Success && !string.IsNullOrEmpty(fallback.Content))
                progress?.Report(new AiStreamDelta(TextDelta: fallback.Content));
            return fallback;
        }

        return new AiResponse(true, sb.ToString(), toolCalls, FinishReason: finishReason, Usage: usage);
    }

    private static AiResponse ExtractFromCandidateDocument(JsonElement root, IProgress<AiStreamDelta>? progress, out string chunkText)
    {
        chunkText = "";
        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0)
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Gemini response contained no candidates.");

        var first = cands[0];
        string? finishReason = first.TryGetProperty("finishReason", out var frEl) ? frEl.GetString() : null;
        var sb = new StringBuilder();
        var toolCalls = new List<AiToolCall>();

        if (first.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                {
                    string txt = tEl.GetString() ?? "";
                    if (txt.Length > 0)
                    {
                        sb.Append(txt);
                        progress?.Report(new AiStreamDelta(TextDelta: txt));
                    }
                }
                if (part.TryGetProperty("functionCall", out var fcEl) && fcEl.ValueKind == JsonValueKind.Object)
                {
                    string name = fcEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    string args = fcEl.TryGetProperty("args", out var aEl) ? aEl.GetRawText() : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                        toolCalls.Add(new AiToolCall(Guid.NewGuid().ToString("N")[..8], name, args)
                        {
                            GeminiThoughtSignature = part.TryGetProperty("thoughtSignature", out var signature)
                                && signature.ValueKind == JsonValueKind.String ? signature.GetString() : null
                        });
                }
            }
        }

        AiUsageInfo? usage = null;
        if (root.TryGetProperty("usageMetadata", out var um) && um.ValueKind == JsonValueKind.Object)
        {
            int pt = um.TryGetProperty("promptTokenCount", out var pEl) && pEl.TryGetInt32(out int p) ? p : 0;
            int ct = um.TryGetProperty("candidatesTokenCount", out var cEl) && cEl.TryGetInt32(out int c) ? c : 0;
            int tt = um.TryGetProperty("totalTokenCount", out var tEl) && tEl.TryGetInt32(out int t) ? t : pt + ct;
            usage = new AiUsageInfo(pt, ct, tt);
        }

        chunkText = sb.ToString();
        return new AiResponse(true, chunkText, toolCalls, FinishReason: finishReason, Usage: usage);
    }
}
