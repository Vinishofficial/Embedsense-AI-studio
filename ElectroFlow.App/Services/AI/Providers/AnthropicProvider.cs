using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.Providers;

public sealed class AnthropicProvider : IAiProvider
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly Func<TimeSpan, HttpClient> _httpClientFactory;

    public AnthropicProvider(Func<TimeSpan, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory ?? (timeout => new HttpClient { Timeout = timeout });
    }

    public AiProviderKind ProviderKind => AiProviderKind.Anthropic;
    public string DisplayName => "Anthropic (Claude)";

    public AiModelCapabilities GetCapabilities(string model)
        => new(SupportsToolCalling: true, SupportsStreaming: true, SupportsSystemPrompt: true, MaxContextTokensHint: 200_000);

    private static string ResolveEndpoint(AiProviderSettings settings)
    {
        string raw = string.IsNullOrWhiteSpace(settings.CustomEndpoint)
            ? AiProviderSettings.GetDefaultEndpoint(AiProviderKind.Anthropic)
            : settings.CustomEndpoint.Trim();
        return raw.TrimEnd('/');
    }

    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiProviderSettings settings,
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiConnectionTestResult(false, AiErrorCategory.InvalidKey, "Anthropic API key is required.");

        string endpoint = ResolveEndpoint(settings);
        if (!AiExecutionPolicy.ValidateHttpsEndpoint(endpoint, out _, out string? urlErr))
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
            var pingBody = new JsonObject
            {
                ["model"] = settings.Model.Trim(),
                ["max_tokens"] = 4,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "user", ["content"] = "Reply OK" }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/messages");
            req.Headers.Add("x-api-key", apiKey.Trim());
            req.Headers.Add("anthropic-version", AnthropicVersion);
            req.Content = new StringContent(pingBody.ToJsonString(), Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                var classified = AiProviderErrorClassifier.ClassifyHttpFailure(resp.StatusCode, body, apiKey);
                return new AiConnectionTestResult(false, classified.Category, classified.FriendlyMessage, Latency: sw.Elapsed);
            }

            var parsed = ParseNonStreamingResponse(body);
            if (!parsed.Success)
                return new AiConnectionTestResult(false, parsed.ErrorCategory, parsed.ErrorMessage ?? "Invalid Anthropic response.", Latency: sw.Elapsed);

            return new AiConnectionTestResult(
                true,
                AiErrorCategory.None,
                $"Connected to Anthropic (model: {parsed.RawModel ?? settings.Model.Trim()}).",
                ModelVerified: parsed.RawModel ?? settings.Model.Trim(),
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
                var payload = BuildRequestPayload(request, useTools, useStream);
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/messages");
                httpReq.Headers.Add("x-api-key", apiKey.Trim());
                httpReq.Headers.Add("anthropic-version", AnthropicVersion);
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

    private static JsonObject BuildRequestPayload(AiRequest request, bool includeTools, bool stream)
    {
        var msgArr = new JsonArray();
        var pendingToolResults = new JsonArray();

        void FlushToolResults()
        {
            if (pendingToolResults.Count == 0) return;
            msgArr.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = pendingToolResults
            });
            pendingToolResults = new JsonArray();
        }

        foreach (var m in request.Messages)
        {
            if (m.Role == AiMessageRole.System) continue;

            if (m.Role == AiMessageRole.Tool)
            {
                pendingToolResults.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = m.ToolCallId ?? "",
                    ["content"] = m.Content
                });
                continue;
            }

            FlushToolResults();

            if (m.Role == AiMessageRole.User)
            {
                msgArr.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = m.Content
                });
            }
            else if (m.Role == AiMessageRole.Assistant)
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrEmpty(m.Content))
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });

                if (m.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in m.ToolCalls)
                    {
                        JsonNode inputObj;
                        try
                        {
                            inputObj = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson) ?? new JsonObject();
                        }
                        catch
                        {
                            inputObj = new JsonObject();
                        }
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = tc.CallId,
                            ["name"] = tc.ToolName,
                            ["input"] = inputObj
                        });
                    }
                }
                if (blocks.Count == 0)
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "" });

                msgArr.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
        }
        FlushToolResults();

        var root = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxOutputTokens,
            ["temperature"] = request.Temperature,
            ["messages"] = msgArr,
            ["stream"] = stream
        };

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            root["system"] = request.SystemPrompt;

        if (includeTools && request.Tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in request.Tools)
            {
                toolArr.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = tool.ParametersSchema.DeepClone()
                });
            }
            root["tools"] = toolArr;
        }

        return root;
    }

    internal static AiResponse ParseNonStreamingResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Empty Anthropic response.");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("content", out var contentArr) || contentArr.ValueKind != JsonValueKind.Array)
                return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, "Anthropic response missing 'content' blocks.");

            var sb = new StringBuilder();
            var toolCalls = new List<AiToolCall>();

            foreach (var block in contentArr.EnumerateArray())
            {
                string type = block.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                if (type == "text" && block.TryGetProperty("text", out var txtEl))
                    sb.Append(txtEl.GetString());
                else if (type == "tool_use")
                {
                    string id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8];
                    string name = block.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    string inputJson = block.TryGetProperty("input", out var inEl) ? inEl.GetRawText() : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                        toolCalls.Add(new AiToolCall(id, name, inputJson));
                }
            }

            string? rawModel = root.TryGetProperty("model", out var mEl) ? mEl.GetString() : null;
            string? stopReason = root.TryGetProperty("stop_reason", out var srEl) ? srEl.GetString() : null;
            AiUsageInfo? usage = null;
            if (root.TryGetProperty("usage", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
            {
                int inp = uEl.TryGetProperty("input_tokens", out var iEl) && iEl.TryGetInt32(out int iv) ? iv : 0;
                int outp = uEl.TryGetProperty("output_tokens", out var oEl) && oEl.TryGetInt32(out int ov) ? ov : 0;
                usage = new AiUsageInfo(inp, outp, inp + outp);
            }

            return new AiResponse(true, sb.ToString(), toolCalls, FinishReason: stopReason, Usage: usage, RawModel: rawModel);
        }
        catch (JsonException ex)
        {
            return new AiResponse(false, "", [], AiErrorCategory.InvalidResponse, $"Invalid Anthropic JSON: {ex.Message}");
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
        var toolBlocks = new SortedDictionary<int, (string Id, string Name, StringBuilder Json)>();
        string? rawModel = null;
        string? stopReason = null;
        int inputTokens = 0;
        int outputTokens = 0;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (!sawSseDataLine && !line.StartsWith("event:", StringComparison.Ordinal))
                    rawNonSseBuffer.AppendLine(line);
                continue;
            }
            sawSseDataLine = true;

            string data = line[5..].Trim();
            if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                string evtType = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";

                switch (evtType)
                {
                    case "message_start":
                        if (root.TryGetProperty("message", out var msgEl))
                        {
                            if (msgEl.TryGetProperty("model", out var mEl)) rawModel = mEl.GetString();
                            if (msgEl.TryGetProperty("usage", out var uEl) && uEl.TryGetProperty("input_tokens", out var itEl) && itEl.TryGetInt32(out int it))
                                inputTokens = it;
                        }
                        break;

                    case "content_block_start":
                        if (root.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out int idx) &&
                            root.TryGetProperty("content_block", out var cbEl) &&
                            cbEl.TryGetProperty("type", out var cbType) && cbType.GetString() == "tool_use")
                        {
                            string id = cbEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8];
                            string name = cbEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                            toolBlocks[idx] = (id, name, new StringBuilder());
                        }
                        break;

                    case "content_block_delta":
                        if (root.TryGetProperty("delta", out var dEl))
                        {
                            string dType = dEl.TryGetProperty("type", out var dtEl) ? dtEl.GetString() ?? "" : "";
                            if (dType == "text_delta" && dEl.TryGetProperty("text", out var txtEl))
                            {
                                string chunk = txtEl.GetString() ?? "";
                                if (chunk.Length > 0)
                                {
                                    textBuilder.Append(chunk);
                                    progress?.Report(new AiStreamDelta(TextDelta: chunk));
                                }
                            }
                            else if (dType == "input_json_delta" &&
                                     root.TryGetProperty("index", out var bIdxEl) && bIdxEl.TryGetInt32(out int bIdx) &&
                                     toolBlocks.TryGetValue(bIdx, out var tb) &&
                                     dEl.TryGetProperty("partial_json", out var pjEl))
                            {
                                tb.Json.Append(pjEl.GetString());
                            }
                        }
                        break;

                    case "message_delta":
                        if (root.TryGetProperty("delta", out var mdEl) && mdEl.TryGetProperty("stop_reason", out var srEl))
                            stopReason = srEl.GetString();
                        if (root.TryGetProperty("usage", out var muEl) && muEl.TryGetProperty("output_tokens", out var otEl) && otEl.TryGetInt32(out int ot))
                            outputTokens = ot;
                        break;

                    case "error":
                        string errMsg = root.TryGetProperty("error", out var eEl) && eEl.TryGetProperty("message", out var emEl)
                            ? emEl.GetString() ?? "Anthropic streaming error."
                            : "Anthropic streaming error.";
                        return new AiResponse(false, textBuilder.ToString(), [], AiErrorCategory.ProviderUnavailable, errMsg);
                }
            }
            catch (JsonException)
            {
                return new AiResponse(false, textBuilder.ToString(), [], AiErrorCategory.InvalidResponse, "Malformed SSE chunk from Anthropic.");
            }
        }

        if (!sawSseDataLine && rawNonSseBuffer.Length > 0)
        {
            var fallback = ParseNonStreamingResponse(rawNonSseBuffer.ToString());
            if (fallback.Success && !string.IsNullOrEmpty(fallback.Content))
                progress?.Report(new AiStreamDelta(TextDelta: fallback.Content));
            return fallback;
        }

        var toolCalls = toolBlocks.Values
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new AiToolCall(t.Id, t.Name, t.Json.Length == 0 ? "{}" : t.Json.ToString()))
            .ToList();

        return new AiResponse(
            true,
            textBuilder.ToString(),
            toolCalls,
            FinishReason: stopReason,
            Usage: new AiUsageInfo(inputTokens, outputTokens, inputTokens + outputTokens),
            RawModel: rawModel);
    }
}
