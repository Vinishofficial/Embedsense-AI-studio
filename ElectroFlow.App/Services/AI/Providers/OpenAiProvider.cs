using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.Providers;

public class OpenAiProvider : IAiProvider
{
    private readonly Func<TimeSpan, HttpClient> _httpClientFactory;

    public OpenAiProvider(Func<TimeSpan, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory ?? DefaultClientFactory;
    }

    public virtual AiProviderKind ProviderKind => AiProviderKind.OpenAi;
    public virtual string DisplayName => "OpenAI";

    public virtual AiModelCapabilities GetCapabilities(string model)
    {
        bool supportsTools = AiProviderSettings.IsToolCallingLikelySupported(ProviderKind, model);
        return new AiModelCapabilities(
            SupportsToolCalling: supportsTools,
            SupportsStreaming: true,
            SupportsSystemPrompt: true);
    }

    protected virtual string ResolveBaseEndpoint(AiProviderSettings settings)
    {
        string raw = string.IsNullOrWhiteSpace(settings.CustomEndpoint)
            ? AiProviderSettings.GetDefaultEndpoint(AiProviderKind.OpenAi)
            : settings.CustomEndpoint.Trim();
        return raw.TrimEnd('/');
    }

    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiConnectionTestResult(false, AiErrorCategory.InvalidKey, "API key is required.");

        string endpoint = ResolveBaseEndpoint(settings);
        if (!AiExecutionPolicy.ValidateHttpsEndpoint(endpoint, out var baseUri, out string? urlErr) || baseUri is null)
            return new AiConnectionTestResult(false, AiErrorCategory.ConfigurationError, urlErr ?? "Invalid HTTPS endpoint.");

        if (string.IsNullOrWhiteSpace(settings.Model))
            return new AiConnectionTestResult(false, AiErrorCategory.UnsupportedModel, "Model name cannot be empty.");

        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300));
        using var client = _httpClientFactory(timeout);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var sw = Stopwatch.StartNew();
        try
        {
            // Check /models first to retrieve real model list & validate API key
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (resp.IsSuccessStatusCode)
            {
                var models = ParseModelList(body);
                if (models.Count > 0 && !models.Any(m => string.Equals(m, settings.Model.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    // Some OpenAI-compatible gateways only advertise partial /models; confirm via minimal chat completion before failing.
                    var ping = await PingMinimalCompletionAsync(client, endpoint, settings.Model.Trim(), apiKey.Trim(), timeoutCts.Token);
                    if (!ping.Success)
                        return ping with { AvailableModels = models, Latency = sw.Elapsed };
                    return ping with { AvailableModels = models, Latency = sw.Elapsed };
                }

                // Perform a real 1-token chat check if OpenAI key works so model execution availability is genuinely verified.
                if (models.Count == 0)
                    return new AiConnectionTestResult(false, AiErrorCategory.InvalidResponse, "Provider returned an empty or unexpected /models payload.");

                var chatCheck = await PingMinimalCompletionAsync(client, endpoint, settings.Model.Trim(), apiKey.Trim(), timeoutCts.Token);
                return chatCheck with { AvailableModels = models, Latency = sw.Elapsed };
            }

            if ((int)resp.StatusCode == 404 || (int)resp.StatusCode == 405)
            {
                // Some OpenAI-compatible servers disable GET /models; verify via real minimal completion call
                var ping = await PingMinimalCompletionAsync(client, endpoint, settings.Model.Trim(), apiKey.Trim(), timeoutCts.Token);
                return ping with { Latency = sw.Elapsed };
            }

            var classified = AiProviderErrorClassifier.ClassifyHttpFailure(resp.StatusCode, body, apiKey);
            return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage, Latency: sw.Elapsed);
        }
        catch (Exception ex)
        {
            var classified = AiProviderErrorClassifier.ClassifyException(ex, ct, apiKey);
            return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage, Latency: sw.Elapsed);
        }
    }

    private async Task<AiConnectionTestResult> PingMinimalCompletionAsync(
        HttpClient client,
        string endpoint,
        string model,
        string apiKey,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "Reply with OK" }
            },
            ["max_tokens"] = 4,
            ["stream"] = false
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var classified = AiProviderErrorClassifier.ClassifyHttpFailure(resp.StatusCode, body, apiKey);
            return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage);
        }

        var parsed = ParseNonStreamingResponse(body);
        if (!parsed.Success)
            return new AiConnectionTestResult(false, parsed.ErrorCategory, parsed.ErrorMessage ?? "Invalid response format.");

        return new AiConnectionTestResult(
            true,
            AiErrorCategory.None,
            $"Connected to {DisplayName} (model: {parsed.RawModel ?? model}).",
            ModelVerified: parsed.RawModel ?? model);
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

        string endpoint = ResolveBaseEndpoint(settings);
        if (!AiExecutionPolicy.ValidateHttpsEndpoint(endpoint, out _, out string? urlErr))
            return new AiResponse(false, "", [], AiErrorCategory.ConfigurationError, urlErr);

        var caps = GetCapabilities(request.Model);
        bool useTools = request.AllowToolCalling && settings.ModelSupportsToolCalling && caps.SupportsToolCalling && request.Tools.Count > 0;
        bool useStream = request.Stream && settings.EnableStreaming && caps.SupportsStreaming && streamProgress is not null;

        int maxAttempts = Math.Clamp(settings.MaxRetries, 0, 5) + 1;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300));

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var client = _httpClientFactory(timeout);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                var bodyJson = BuildRequestPayload(request, useTools, useStream);
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/chat/completions");
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                httpReq.Content = new StringContent(bodyJson.ToJsonString(), Encoding.UTF8, "application/json");

                var completionOpt = useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                using var httpResp = await client.SendAsync(httpReq, completionOpt, timeoutCts.Token);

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
                else
                {
                    string json = await httpResp.Content.ReadAsStringAsync(timeoutCts.Token);
                    var parsed = ParseNonStreamingResponse(json);
                    if (useStream && parsed.Success && !string.IsNullOrEmpty(parsed.Content))
                        streamProgress?.Report(new AiStreamDelta(TextDelta: parsed.Content));
                    return parsed;
                }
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

    private static JsonObject BuildRequestPayload(AiRequest request, bool includeTools, bool stream)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt
            });
        }

        foreach (var msg in request.Messages)
        {
            switch (msg.Role)
            {
                case AiMessageRole.System:
                    messages.Add(new JsonObject { ["role"] = "system", ["content"] = msg.Content });
                    break;
                case AiMessageRole.User:
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = msg.Content });
                    break;
                case AiMessageRole.Assistant:
                {
                    var obj = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = string.IsNullOrEmpty(msg.Content) ? null : msg.Content
                    };
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        var tcArr = new JsonArray();
                        foreach (var tc in msg.ToolCalls)
                        {
                            tcArr.Add(new JsonObject
                            {
                                ["id"] = tc.CallId,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = tc.ToolName,
                                    ["arguments"] = tc.ArgumentsJson
                                }
                            });
                        }
                        obj["tool_calls"] = tcArr;
                    }
                    messages.Add(obj);
                    break;
                }
                case AiMessageRole.Tool:
                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = msg.ToolCallId ?? "",
                        ["content"] = msg.Content
                    });
                    break;
            }
        }

        var root = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["temperature"] = request.Temperature,
            ["max_tokens"] = request.MaxOutputTokens,
            ["stream"] = stream
        };

        if (stream)
        {
            root["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (includeTools && request.Tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in request.Tools)
            {
                toolArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.ParametersSchema.DeepClone()
                    }
                });
            }
            root["tools"] = toolArr;
            root["tool_choice"] = "auto";
        }

        return root;
    }

    internal static AiResponse ParseNonStreamingResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Provider returned an empty response.");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Provider response did not include any choices.");

            var first = choices[0];
            string? finishReason = first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString() : null;
            string? rawModel = root.TryGetProperty("model", out var rm) && rm.ValueKind == JsonValueKind.String ? rm.GetString() : null;

            if (!first.TryGetProperty("message", out var msg))
                return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Provider choice missing 'message' field.");

            string content = msg.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String
                ? cProp.GetString() ?? ""
                : "";

            var toolCalls = new List<AiToolCall>();
            if (msg.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tcProp.EnumerateArray())
                {
                    string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8];
                    if (item.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                    {
                        string name = fnEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                        string args = fnEl.TryGetProperty("arguments", out var argsEl) ? argsEl.GetString() ?? "{}" : "{}";
                        if (!string.IsNullOrWhiteSpace(name))
                            toolCalls.Add(new AiToolCall(id, name, args));
                    }
                }
            }

            AiUsageInfo? usage = ParseUsage(root);
            return new AiResponse(true, content, toolCalls, FinishReason: finishReason, Usage: usage, RawModel: rawModel);
        }
        catch (JsonException ex)
        {
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, $"Invalid provider JSON: {ex.Message}");
        }
    }

    internal static async Task<AiResponse> ParseStreamingResponseAsync(
        Stream stream,
        IProgress<AiStreamDelta>? progress,
        CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var textBuilder = new StringBuilder();
        var rawNonSseBuffer = new StringBuilder();
        bool sawSseDataLine = false;
        var toolBuilders = new SortedDictionary<int, (string Id, StringBuilder Name, StringBuilder Args)>();
        string? finishReason = null;
        string? rawModel = null;
        AiUsageInfo? usage = null;

        bool done = false;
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
            if (data == "[DONE]") { done = true; break; }

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
                    return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Provider returned a stream error. Check the model and retry.");
                if (rawModel is null && root.TryGetProperty("model", out var rm) && rm.ValueKind == JsonValueKind.String)
                    rawModel = rm.GetString();

                if (root.TryGetProperty("usage", out var _) && ParseUsage(root) is { } u)
                    usage = u;

                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    continue;

                var first = choices[0];
                if (first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finishReason = fr.GetString();

                if (!first.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    continue;

                if (delta.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                {
                    string chunk = cEl.GetString() ?? "";
                    if (chunk.Length > 0)
                    {
                        textBuilder.Append(chunk);
                        progress?.Report(new AiStreamDelta(TextDelta: chunk));
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcArr.EnumerateArray())
                    {
                        int idx = tc.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out int i) ? i : 0;
                        if (!toolBuilders.TryGetValue(idx, out var entry))
                        {
                            entry = (Guid.NewGuid().ToString("N")[..8], new StringBuilder(), new StringBuilder());
                            toolBuilders[idx] = entry;
                        }
                        if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idEl.GetString()))
                        {
                            entry = (idEl.GetString()!, entry.Name, entry.Args);
                            toolBuilders[idx] = entry;
                        }
                        if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                        {
                            if (fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                                entry.Name.Append(nEl.GetString());
                            if (fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                                entry.Args.Append(aEl.GetString());
                        }
                    }
                }
            }
            catch (JsonException)
            {
                return new AiResponse(false, textBuilder.ToString(), [], AiErrorCategory.InvalidResponse, "Malformed JSON chunk received during streaming.");
            }
        }

        if (!sawSseDataLine && rawNonSseBuffer.Length > 0)
        {
            var fallback = ParseNonStreamingResponse(rawNonSseBuffer.ToString());
            if (fallback.Success && !string.IsNullOrEmpty(fallback.Content))
                progress?.Report(new AiStreamDelta(TextDelta: fallback.Content));
            return fallback;
        }

        if ((!done && finishReason is null) || (textBuilder.Length == 0 && toolBuilders.Count == 0) ||
            toolBuilders.Values.Any(t => t.Name.Length == 0))
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Incomplete AI stream. Retry the request.");

        var toolCalls = toolBuilders.Values
            .Where(t => t.Name.Length > 0)
            .Select(t => new AiToolCall(t.Id, t.Name.ToString(), t.Args.Length == 0 ? "{}" : t.Args.ToString()))
            .ToList();

        return new AiResponse(true, textBuilder.ToString(), toolCalls, FinishReason: finishReason, Usage: usage, RawModel: rawModel);
    }

    private static List<string> ParseModelList(string json)
    {
        var list = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        string? id = idEl.GetString();
                        if (!string.IsNullOrWhiteSpace(id)) list.Add(id);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed model list
        }
        return list;
    }

    private static AiUsageInfo? ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;
        int pt = u.TryGetProperty("prompt_tokens", out var pEl) && pEl.TryGetInt32(out int p) ? p : 0;
        int ct = u.TryGetProperty("completion_tokens", out var cEl) && cEl.TryGetInt32(out int c) ? c : 0;
        int tt = u.TryGetProperty("total_tokens", out var tEl) && tEl.TryGetInt32(out int t) ? t : pt + ct;
        return new AiUsageInfo(pt, ct, tt);
    }

    private static HttpClient DefaultClientFactory(TimeSpan timeout)
        => new() { Timeout = timeout };
}
