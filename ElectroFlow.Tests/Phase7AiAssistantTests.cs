using System.Net;
using System.Text;
using System.Text.Json;
using ElectroFlow.App.Services.AI.Agent;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.History;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Providers;
using ElectroFlow.App.Services.AI.Security;
using ElectroFlow.App.Services.AI.Tools;
using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Editing;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase7AiAssistantTests
{
    private sealed class TestWorkspaceAccessor : IWorkspaceAccessor, IDisposable
    {
        private readonly UndoRedoManager _undo = new();
        private readonly McuCoSimulationHost _mcu = new();
        private readonly SimulationService _sim = new();
        private long _docVersion;
        private long _snapVersion;

        public TestWorkspaceAccessor(SchematicDocument? initialDoc = null)
        {
            LiveDocument = initialDoc ?? new SchematicDocument { Title = "Test Circuit" };
            _sim.AttachMcuHost(_mcu);
            _sim.SnapshotPublished += _ => Interlocked.Exchange(ref _snapVersion, Interlocked.Read(ref _docVersion));
            _sim.SetDocument(LiveDocument, resetBurnoutAndTime: true);
        }

        public SchematicDocument LiveDocument { get; private set; }
        public string LiveSketchCode { get; set; } = ComponentCatalog.DefaultBlinkSketch;
        public string LiveCompilerLog { get; set; } = "";
        public string LiveStatusText { get; set; } = "";
        public string? LiveSelectedComponentId { get; set; }
        public string SerialText { get; set; } = "";
        public int CanvasRefreshCount { get; private set; }
        public int UndoCaptureCount { get; private set; }
        public bool CanUndo => _undo.CanUndo;
        public SimulationService Sim => _sim;

        public Task<WorkspaceStateSnapshot> CaptureSnapshotAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new WorkspaceStateSnapshot(
                LiveDocument.Clone(),
                LiveSelectedComponentId,
                LiveSketchCode,
                LiveCompilerLog,
                SerialText,
                "",
                _sim.IsRunning,
                _sim.LatestSnapshot,
                Interlocked.Read(ref _docVersion),
                Interlocked.Read(ref _snapVersion)));
        }

        public Task RunOnUiThreadAsync(Action action, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            action();
            return Task.CompletedTask;
        }

        public Task<T> RunOnUiThreadAsync<T>(Func<T> func, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(func());
        }

        public void CaptureUndoSnapshot()
        {
            UndoCaptureCount++;
            _undo.PushUndoState(LiveDocument);
        }

        public void NotifyCircuitEdited()
        {
            Interlocked.Increment(ref _docVersion);
            _sim.SetDocument(LiveDocument, resetBurnoutAndTime: false);
        }

        public void MarkDocumentMutatedWithoutSimRefresh()
        {
            Interlocked.Increment(ref _docVersion);
        }

        public void Undo()
        {
            var prev = _undo.Undo(LiveDocument);
            if (prev is null) return;
            LiveDocument = prev;
            NotifyCircuitEdited();
        }

        public void RefreshCanvas() => CanvasRefreshCount++;
        public void RefreshUndoRedo() { }
        public void SetSelectedComponent(ElectronicComponent? component) => LiveSelectedComponentId = component?.Id;

        public void StartSimulation()
        {
            _sim.SetDocument(LiveDocument, resetBurnoutAndTime: false);
            _sim.Start();
        }

        public void PauseSimulation() => _sim.Pause();
        public SimSnapshot StepSimulation() => _sim.StepOnce();
        public void ResetSimulation() => _sim.Reset();

        public Task<CompileResult> CompileFirmwareAsync(string sketchCode, CancellationToken ct = default)
            => ArduinoCompilerService.CompileSketchAsync(sketchCode, ct);

        public void UploadCompiledFirmware(string componentId, string? intelHexText, string? firmwarePath)
        {
            _mcu.UploadCompiledFirmware(componentId, intelHexText, firmwarePath);
            _sim.Reset();
        }

        public void SaveSchematicToPath(string path)
            => ElectroFlow.Core.Persistence.SchematicSerializer.SaveToFile(LiveDocument, path);

        public void Dispose() => _sim.Dispose();
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null)
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            else
                RequestBodies.Add("");
            return await _handler(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gemini_ReplaysSignaturesOnOriginalCallsAcrossRounds(bool stream)
    {
        const string first = """{"functionCall":{"name":"read","args":{"pin":1}},"thoughtSignature":"+/8="}""";
        const string parallel = """{"functionCall":{"name":"read","args":{"pin":2}}}""";
        const string next = """{"functionCall":{"name":"verify","args":{}},"thoughtSignature":"AQID"}""";
        string[][] rounds = [[first, parallel], [next], ["""{"text":"done"}"""]];
        int index = 0;
        using var handler = new FakeHttpMessageHandler((_, _) =>
        {
            static string Candidate(string parts) => "{\"candidates\":[{\"content\":{\"parts\":[" + parts + "]}}]}";
            var parts = rounds[index++];
            string body = stream
                ? string.Concat(parts.Select(p => $"data: {Candidate(p)}\n\n"))
                : Candidate(string.Join(",", parts));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
            });
        });
        var provider = new GeminiProvider(_ => new HttpClient(handler, disposeHandler: false));
        var settings = new AiProviderSettings { Provider = AiProviderKind.Gemini, EnableStreaming = stream };
        var history = new AiConversationManager();
        history.AddUserMessage("Check firmware");
        var tools = new AiToolRegistry().AllTools.Take(1).ToList();
        for (int i = 0; i < rounds.Length; i++)
        {
            var request = new AiRequest("gemini", "gemini-3-flash", history.GetWindowedMessages(), tools, Stream: stream);
            var response = await provider.SendAsync(request, settings, "test", new Progress<AiStreamDelta>());
            Assert.True(response.Success);
            history.AddAssistantMessage(response.Content, response.ToolCalls);
            foreach (var call in response.ToolCalls)
                history.AddToolResult(new AiToolResult(call.CallId, call.ToolName, true, "{}"));
        }

        for (int i = 1; i < rounds.Length; i++)
        {
            using var payload = JsonDocument.Parse(handler.RequestBodies[i]);
            var contents = payload.RootElement.GetProperty("contents");
            Assert.Equal(1 + 2 * i, contents.GetArrayLength());
            for (int j = 0; j < i; j++)
            {
                var parts = contents[1 + 2 * j].GetProperty("parts");
                using var expected = JsonDocument.Parse("[" + string.Join(",", rounds[j]) + "]");
                Assert.True(JsonElement.DeepEquals(expected.RootElement, parts));
                Assert.Equal(rounds[j].Length, contents[2 + 2 * j].GetProperty("parts").GetArrayLength());
            }
        }
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ElectroFlow_AiTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WirePins(SchematicDocument doc, ElectronicComponent a, string pinA, ElectronicComponent b, string pinB)
    {
        var p1 = a.TryGetPinWorldPosition(pinA)!.Value;
        var p2 = b.TryGetPinWorldPosition(pinB)!.Value;
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(a.Id, pinA),
            EndPin = new PinRef(b.Id, pinB),
            Points = OrthogonalRouter.Route(p1, p2)
        });
    }

    private static byte[] BuildMinimalSinglePagePdf(string textContent)
    {
        string escaped = textContent.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        string streamBody = $"BT\n/F1 12 Tf\n72 720 Td\n({escaped}) Tj\nET\n";
        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n",
            $"4 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(streamBody)} >>\nstream\n{streamBody}endstream\nendobj\n",
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n"
        };

        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(obj);
        }
        int xrefStart = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {objects.Count + 1}\n");
        sb.Append("0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
            sb.Append($"{offsets[i]:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    // ==================== 1. SECURITY & DPAPI CREDENTIAL TESTS ====================

    [Fact]
    public void CredentialStore_UsesWindowsDpapi_AndNeverStoresPlaintextSecrets()
    {
        string dir = CreateTempDir();
        try
        {
            string secret = "sk-test-super-secret-key-987654321";
            var store = new AiCredentialStore(dir);
            store.SaveApiKey(AiProviderKind.OpenAi, secret);

            Assert.True(File.Exists(store.CredentialFilePath));
            byte[] rawBytes = File.ReadAllBytes(store.CredentialFilePath);
            string rawUtf8 = Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain(secret, rawUtf8, StringComparison.Ordinal);

            Assert.True(store.HasApiKey(AiProviderKind.OpenAi));
            Assert.Equal(secret, store.GetApiKey(AiProviderKind.OpenAi));
            Assert.DoesNotContain(secret, store.GetMaskedKeyPreview(AiProviderKind.OpenAi), StringComparison.Ordinal);

            // Settings store never stores API keys
            var settingsStore = new AiSettingsStore(dir);
            settingsStore.Save(new AiProviderSettings { Provider = AiProviderKind.OpenAi, Model = "gpt-4o-mini" });
            string settingsJson = File.ReadAllText(settingsStore.SettingsFilePath);
            Assert.DoesNotContain(secret, settingsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("apiKey", settingsJson, StringComparison.OrdinalIgnoreCase);

            // Update & remove
            store.SaveApiKey(AiProviderKind.OpenAi, "sk-updated-1122334455");
            Assert.Equal("sk-updated-1122334455", store.GetApiKey(AiProviderKind.OpenAi));
            Assert.True(store.RemoveApiKey(AiProviderKind.OpenAi));
            Assert.False(store.HasApiKey(AiProviderKind.OpenAi));
            Assert.Null(store.GetApiKey(AiProviderKind.OpenAi));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SecretRedactorAndAuditLog_PreventSecretLeakage()
    {
        string secret = "sk-secret-key-abcdef123456";
        var audit = new AiAuditLog(() => [secret]);
        audit.Record("TestError", "OpenAi", $"Authorization failed for Bearer {secret} and raw {secret}", allowed: false);

        var entry = Assert.Single(audit.Snapshot());
        Assert.DoesNotContain(secret, entry.Detail, StringComparison.Ordinal);
        Assert.Contains("***REDACTED***", entry.Detail, StringComparison.Ordinal);
    }

    // ==================== 2. PROVIDER ADAPTERS & ERROR HANDLING ====================

    [Fact]
    public async Task OpenAiProvider_TestsConnectionErrorsStreamingAndToolCalls()
    {
        // 1. Invalid key (401)
        var invalidKeyHandler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Incorrect API key\",\"code\":\"invalid_api_key\"}}")
            }));
        var settings = new AiProviderSettings { Provider = AiProviderKind.OpenAi, Model = "gpt-4o-mini", MaxRetries = 0 };
        var p401 = new OpenAiProvider(t => new HttpClient(invalidKeyHandler, disposeHandler: false) { Timeout = t });
        var r401 = await p401.TestConnectionAsync(settings, "sk-bad");
        Assert.False(r401.Success);
        Assert.Equal(AiErrorCategory.InvalidKey, r401.ErrorCategory);

        // 2. Quota exceeded (429 insufficient_quota)
        var quotaHandler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{\"error\":{\"message\":\"You exceeded your current quota\",\"code\":\"insufficient_quota\"}}")
            }));
        var pQuota = new OpenAiProvider(t => new HttpClient(quotaHandler, disposeHandler: false) { Timeout = t });
        var rQuota = await pQuota.TestConnectionAsync(settings, "sk-ok");
        Assert.False(rQuota.Success);
        Assert.Equal(AiErrorCategory.QuotaExceeded, rQuota.ErrorCategory);

        // 3. Unsupported model (404)
        var modelHandler = new FakeHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[{\"id\":\"gpt-4o-mini\"}]}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":{\"message\":\"The model does not exist\",\"code\":\"model_not_found\"}}")
            });
        });
        var p404 = new OpenAiProvider(t => new HttpClient(modelHandler, disposeHandler: false) { Timeout = t });
        var r404 = await p404.TestConnectionAsync(settings with { Model = "unknown-model-xyz" }, "sk-ok");
        Assert.False(r404.Success);
        Assert.Equal(AiErrorCategory.UnsupportedModel, r404.ErrorCategory);

        // 4. Streaming SSE + tool call delta assembly + transient 429 retry recovery
        int attempt = 0;
        var streamHandler = new FakeHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Rate limit exceeded\"}}")
                });
            }

            string sse =
                "data: {\"model\":\"gpt-4o-mini\",\"choices\":[{\"delta\":{\"content\":\"Checking \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"circuit.\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_active_\",\"arguments\":\"{}\"}}]}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"schematic\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n" +
                "data: [DONE]\n\n";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        });

        var pStream = new OpenAiProvider(t => new HttpClient(streamHandler, disposeHandler: false) { Timeout = t });
        var deltas = new List<string>();
        var req = new AiRequest("openai", "gpt-4o-mini", [new AiMessage(AiMessageRole.User, "Inspect")], new AiToolRegistry().AllTools.Take(1).ToList(), Stream: true);
        var truncated = new OpenAiProvider(_ => new HttpClient(new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""data: {"choices":[{"delta":{"content":"partial"}}]}""", Encoding.UTF8, "text/event-stream")
            }))));
        var incomplete = await truncated.SendAsync(req, settings, "sk-ok", new Progress<AiStreamDelta>());
        Assert.False(incomplete.Success);
        Assert.Empty(incomplete.ToolCalls);

        var resp = await pStream.SendAsync(req, settings with { MaxRetries = 1 }, "sk-ok", new Progress<AiStreamDelta>(d => { if (d.TextDelta != null) deltas.Add(d.TextDelta); }));

        Assert.True(resp.Success);
        Assert.Equal("Checking circuit.", resp.Content);
        var tc = Assert.Single(resp.ToolCalls);
        Assert.Equal("call_1", tc.CallId);
        Assert.Equal("get_active_schematic", tc.ToolName);
        Assert.Equal(15, resp.Usage?.TotalTokens);
    }

    [Fact]
    public async Task ProviderFactory_SwitchesProviders_AndEnforcesHttps()
    {
        var customHttp = new OpenAiCompatibleProvider();
        var badUrlRes = await customHttp.TestConnectionAsync(new AiProviderSettings
        {
            Provider = AiProviderKind.OpenAiCompatible,
            CustomEndpoint = "http://insecure.example.com/v1",
            Model = "llama"
        }, "sk-test");
        Assert.False(badUrlRes.Success);
        Assert.Equal(AiErrorCategory.ConfigurationError, badUrlRes.ErrorCategory);

        // Anthropic & Gemini adapters parse their native tool call formats
        var anthropicHandler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"model\":\"claude-sonnet-4-20250514\",\"stop_reason\":\"tool_use\",\"content\":[{\"type\":\"text\",\"text\":\"Inspecting\"},{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"get_active_schematic\",\"input\":{}}],\"usage\":{\"input_tokens\":12,\"output_tokens\":8}}")
            }));
        var geminiHandler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"get_circuit_nets\",\"args\":{}}}]}}],\"usageMetadata\":{\"promptTokenCount\":9,\"candidatesTokenCount\":4,\"totalTokenCount\":13}}")
            }));

        var anth = new AnthropicProvider(t => new HttpClient(anthropicHandler, disposeHandler: false) { Timeout = t });
        var gem = new GeminiProvider(t => new HttpClient(geminiHandler, disposeHandler: false) { Timeout = t });

        var anthResp = await anth.SendAsync(new AiRequest("anthropic", "claude-sonnet-4-20250514", [new AiMessage(AiMessageRole.User, "hi")], new AiToolRegistry().AllTools.Take(1).ToList(), Stream: false), new AiProviderSettings { Provider = AiProviderKind.Anthropic, EnableStreaming = false }, "ant-key");
        Assert.True(anthResp.Success);
        Assert.Single(anthResp.ToolCalls);
        Assert.Equal("get_active_schematic", anthResp.ToolCalls[0].ToolName);

        var gemResp = await gem.SendAsync(new AiRequest("gemini", "gemini-2.5-flash", [new AiMessage(AiMessageRole.User, "hi")], new AiToolRegistry().AllTools.Take(1).ToList(), Stream: false), new AiProviderSettings { Provider = AiProviderKind.Gemini, EnableStreaming = false }, "gem-key");
        Assert.True(gemResp.Success);
        Assert.Single(gemResp.ToolCalls);
        Assert.Equal("get_circuit_nets", gemResp.ToolCalls[0].ToolName);
        Assert.True(geminiHandler.Requests[0].Headers.Contains("x-goog-api-key"));
    }

    // ==================== 3. CONTEXT ENGINE & SNAPSHOT FRESHNESS ====================

    [Fact]
    public async Task ContextBuilder_DetectsNetlistFirmwareMismatchAndSnapshotFreshness()
    {
        var doc = new SchematicDocument { Title = "Uno Context Check" };
        var uno = ComponentCatalog.Create("arduino_uno", "U1", 40, 120);
        uno.SetString(ComponentPropertyKeys.SketchCode, "// component old code\nvoid setup() {}\nvoid loop() {}\n");
        var r1 = ComponentCatalog.Create("resistor", "R1", 460, 100);
        var led = ComponentCatalog.Create("led_red", "D1", 600, 90);
        var gnd = ComponentCatalog.Create("ground", "GND1", 660, 280);
        doc.Components.AddRange([uno, r1, led, gnd]);
        WirePins(doc, uno, "D13", r1, "1");
        WirePins(doc, r1, "2", led, "A");
        WirePins(doc, led, "K", gnd, "GND");
        WirePins(doc, uno, "GND_1", gnd, "GND");

        using var ws = new TestWorkspaceAccessor(doc);
        ws.LiveSketchCode = "// editor modified code\nvoid setup() { pinMode(13, OUTPUT); }\nvoid loop() {}\n";
        ws.LiveSelectedComponentId = led.Id;

        var builder = new AiContextBuilder();
        var ctx1 = await builder.BuildAsync(ws);
        Assert.True(ctx1.Firmware.HasEditorComponentMismatch);
        Assert.Equal(led.Id, ctx1.Circuit.SelectedComponentId);
        Assert.Contains(ctx1.Circuit.Nets, n => n.IsGround && n.Name == "Net_0");
        Assert.Equal(SnapshotFreshness.Current, ctx1.Simulation.Freshness);

        // Mark circuit edited without re-running simulation -> snapshot becomes Stale
        ws.MarkDocumentMutatedWithoutSimRefresh();
        var ctxStale = await builder.BuildAsync(ws);
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(ctxStale));
        Assert.Equal(JsonValueKind.Object, serialized.RootElement.ValueKind);
        Assert.Equal(SnapshotFreshness.Stale, ctxStale.Simulation.Freshness);

        // Privacy sharing exclusions omit code and circuit when toggled off
        string redactedSummary = AiContextBuilder.BuildCompactSystemContextSummary(ctxStale, new AiContextSharingSettings
        {
            ShareActiveCode = false,
            ShareCircuitStructure = false,
            ShareSimulationOutput = false
        });
        Assert.DoesNotContain("editor modified code", redactedSummary);
        Assert.Contains("[Excluded by user context-sharing settings]", redactedSummary);
    }

    // ==================== 4. AGENT LOOP, LIMITS, CANCELLATION & FIRMWARE/CIRCUIT WORKFLOWS ====================

    [Fact]
    public async Task AgentOrchestrator_EnforcesExecutionLimitsAndCancellation()
    {
        using var ws = new TestWorkspaceAccessor();
        string dir = CreateTempDir();
        try
        {
            var creds = new AiCredentialStore(dir);
            creds.SaveApiKey(AiProviderKind.OpenAi, "sk-test-1234567890");
            var docs = new AiDocumentService();
            var audit = new AiAuditLog();
            var approvals = new AiApprovalManager(audit);
            var reg = new AiToolRegistry();
            var builder = new AiContextBuilder();
            var exec = new AiToolExecutor(reg, builder, ws, approvals, docs, audit);
            var verifier = new AiResultVerifier();

            // Provider keeps calling get_active_schematic endlessly -> halted by MaxAgentSteps & loop protection
            var loopHandler = new FakeHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"get_active_schematic\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}")
                }));

            var factory = new AiProviderFactory(t => new HttpClient(loopHandler, disposeHandler: false) { Timeout = t });
            var orch = new AiAgentOrchestrator(factory, creds, builder, reg, exec, approvals, verifier, docs, audit);
            var conv = new AiConversationManager();

            var settings = new AiProviderSettings
            {
                Provider = AiProviderKind.OpenAi,
                Model = "gpt-4o-mini",
                OperatingMode = AiOperatingMode.Chat,
                MaxAgentSteps = 3,
                MaxToolCallsPerRun = 5,
                EnableStreaming = false
            };

            var res = await orch.RunAsync("Analyze circuit", settings, conv, ws);
            Assert.True(res.ToolTraces.Count <= 5);
            Assert.Contains(res.ToolTraces, t => t.ToolName == "get_active_schematic");

            // Cancellation test
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelledRes = await orch.RunAsync("Analyze circuit", settings, conv, ws, ct: cts.Token);
            Assert.False(cancelledRes.Success);
            Assert.Equal(AgentExecutionPhase.Cancelled, cancelledRes.FinalPhase);
            Assert.Equal(AiErrorCategory.Cancelled, cancelledRes.ErrorCategory);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FirmwareWorkflow_StagesDiffAppliesRevertsAndCompilesRealSketch()
    {
        var doc = new SchematicDocument { Title = "Blink Build Test" };
        var uno = ComponentCatalog.Create("arduino_uno", "U1", 40, 120);
        var r1 = ComponentCatalog.Create("resistor", "R1", 460, 100);
        var d1 = ComponentCatalog.Create("led_red", "D1", 600, 90);
        var gnd = ComponentCatalog.Create("ground", "GND1", 660, 280);
        doc.Components.AddRange([uno, r1, d1, gnd]);
        WirePins(doc, uno, "D13", r1, "1");
        WirePins(doc, r1, "2", d1, "A");
        WirePins(doc, d1, "K", gnd, "GND");
        WirePins(doc, uno, "GND_1", gnd, "GND");

        using var ws = new TestWorkspaceAccessor(doc);
        string originalSketch = "void setup() { pinMode(2, OUTPUT); }\nvoid loop() { analogWrite(2, 128); }";
        ws.LiveSketchCode = originalSketch;

        var audit = new AiAuditLog();
        var approvals = new AiApprovalManager(audit);
        var reg = new AiToolRegistry();
        var builder = new AiContextBuilder();
        var docs = new AiDocumentService();
        var exec = new AiToolExecutor(reg, builder, ws, approvals, docs, audit);

        var assisted = new AiProviderSettings
        {
            OperatingMode = AiOperatingMode.Assisted,
            RequireApprovalForBuilds = false
        };

        // 1. Deterministic GPIO mismatch detects analogWrite on non-PWM D2 + unwired D2
        var gpioCheck = await exec.ExecuteAsync(new AiToolCall("1", "check_gpio_assignments", "{}"), assisted);
        Assert.True(gpioCheck.Success);
        Assert.Contains("D2", gpioCheck.ContentJson);

        // 2. Chat mode blocks replace_firmware_code & compile_firmware
        var chatSettings = new AiProviderSettings { OperatingMode = AiOperatingMode.Chat };
        var blockedEdit = await exec.ExecuteAsync(new AiToolCall("2", "replace_firmware_code", "{\"code\":\"void setup(){} void loop(){}\"}"), chatSettings);
        Assert.False(blockedEdit.Success);
        Assert.True(blockedEdit.WasBlockedByPolicy);

        // 3. Assisted mode stages firmware patch without overwriting LiveSketchCode
        string fixedSketch = "void setup() { pinMode(13, OUTPUT); }\nvoid loop() { digitalWrite(13, HIGH); delay(100); digitalWrite(13, LOW); delay(100); }";
        var stageRes = await exec.ExecuteAsync(
            new AiToolCall("3", "propose_firmware_patch", JsonSerializer.Serialize(new { proposed_code = fixedSketch, summary = "Drive D13 LED" })),
            assisted);
        Assert.True(stageRes.Success);
        Assert.True(stageRes.IsStagedProposal);
        Assert.Equal(originalSketch, ws.LiveSketchCode);
        Assert.NotNull(approvals.PendingFirmwareProposal);

        // 4. Reject clears proposal without altering LiveSketchCode
        approvals.RejectPendingFirmware();
        Assert.Null(approvals.PendingFirmwareProposal);
        Assert.Equal(originalSketch, ws.LiveSketchCode);

        // 5. Re-stage, Apply, Compile with real compiler, and Revert
        await exec.ExecuteAsync(
            new AiToolCall("4", "propose_firmware_patch", JsonSerializer.Serialize(new { proposed_code = fixedSketch, summary = "Drive D13 LED" })),
            assisted);
        Assert.True(await approvals.ApplyPendingFirmwareAsync(ws));
        Assert.Equal(fixedSketch, ws.LiveSketchCode);

        var compileRes = await exec.ExecuteAsync(new AiToolCall("5", "compile_firmware", "{}"), assisted);
        Assert.True(compileRes.Success);
        Assert.Contains("\"success\":true", compileRes.ContentJson, StringComparison.OrdinalIgnoreCase);

        Assert.True(await approvals.RevertLastAppliedFirmwareAsync(ws));
        Assert.Equal(originalSketch, ws.LiveSketchCode);
    }

    [Fact]
    public async Task CircuitModificationTools_ValidatePinsGridUndoAndDestructiveConfirmations()
    {
        var doc = new SchematicDocument { Title = "Circuit Edit Test" };
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 180);
        doc.Components.AddRange([v1, gnd]);
        WirePins(doc, v1, "NEG", gnd, "GND");

        using var ws = new TestWorkspaceAccessor(doc);
        var audit = new AiAuditLog();
        var approvals = new AiApprovalManager(audit);
        var reg = new AiToolRegistry();
        var builder = new AiContextBuilder();
        var docs = new AiDocumentService();
        var exec = new AiToolExecutor(reg, builder, ws, approvals, docs, audit);

        var assisted = new AiProviderSettings { OperatingMode = AiOperatingMode.Assisted };

        // 1. Invalid tool & invalid pin rejection
        var unknownTool = await exec.ExecuteAsync(new AiToolCall("x1", "run_powershell", "{}"), assisted);
        Assert.False(unknownTool.Success);
        Assert.True(unknownTool.WasBlockedByPolicy);

        var invalidPin = await exec.ExecuteAsync(
            new AiToolCall("x2", "create_wire_connection", "{\"start_component_id\":\"V1\",\"start_pin_name\":\"NOPE\",\"end_component_id\":\"GND1\",\"end_pin_name\":\"GND\"}"),
            assisted);
        Assert.False(invalidPin.Success);

        // 2. Stage resistor + wire in Assisted Mode without mutating LiveDocument
        var addR = await exec.ExecuteAsync(
            new AiToolCall("c1", "create_circuit_component", "{\"type_id\":\"resistor\",\"designator\":\"R1\",\"x\":203,\"y\":64,\"properties\":{\"resistanceOhms\":\"330\"}}"),
            assisted);
        Assert.True(addR.Success);
        Assert.True(addR.IsStagedProposal);
        Assert.Equal(2, ws.LiveDocument.Components.Count);

        var wireR = await exec.ExecuteAsync(
            new AiToolCall("c2", "create_wire_connection", "{\"start_component_id\":\"V1\",\"start_pin_name\":\"POS\",\"end_component_id\":\"R1\",\"end_pin_name\":\"1\"}"),
            assisted);
        Assert.True(wireR.Success);
        Assert.Single(ws.LiveDocument.Wires);

        // 3. Apply circuit proposal -> snaps to 10px grid, captures undo, refreshes canvas
        Assert.True(await approvals.ApplyPendingCircuitProposalAsync(ws));
        Assert.Equal(3, ws.LiveDocument.Components.Count);
        Assert.Equal(2, ws.LiveDocument.Wires.Count);
        var addedR1 = ws.LiveDocument.Components.First(c => c.Designator == "R1");
        Assert.True(LogicalGrid.IsGridAligned(new Point2D(addedR1.X, addedR1.Y)));
        Assert.Equal(330, addedR1.GetDouble(ComponentPropertyKeys.ResistanceOhms));
        Assert.True(ws.UndoCaptureCount >= 1);
        Assert.True(ws.CanvasRefreshCount >= 1);

        // Undo restores prior state cleanly
        ws.Undo();
        Assert.Equal(2, ws.LiveDocument.Components.Count);
        Assert.Single(ws.LiveDocument.Wires);

        // 4. Destructive remove_component in Agent Mode prompts and refuses if declined
        var agentSettings = new AiProviderSettings { OperatingMode = AiOperatingMode.Agent, AgentAutoApplyCircuitEdits = true };
        var removeTask = exec.ExecuteAsync(new AiToolCall("d1", "remove_component", "{\"component_id\":\"V1\"}"), agentSettings);
        // Wait briefly for confirmation request, then reject
        SpinWait.SpinUntil(() => approvals.ActiveConfirmation is not null, TimeSpan.FromSeconds(1));
        Assert.NotNull(approvals.ActiveConfirmation);
        approvals.ResolveConfirmation(false);
        var removeRes = await removeTask;
        Assert.False(removeRes.Success);
        Assert.True(removeRes.WasBlockedByPolicy);
        Assert.NotNull(ws.LiveDocument.FindComponent(v1.Id));
    }

    // ==================== 5. DATASHEET PDF EXTRACTION & VIEWMODEL TESTS ====================

    [Fact]
    public void DocumentService_ExtractsPdfPagesSearchesAndMarksUntrustedData()
    {
        string dir = CreateTempDir();
        try
        {
            string pdfPath = Path.Combine(dir, "atmega328p_excerpt.pdf");
            File.WriteAllBytes(pdfPath, BuildMinimalSinglePagePdf("ATmega328P DC Characteristics: Absolute Maximum DC Current per I/O Pin is 40 mA at VCC 5.0 V."));

            var svc = new AiDocumentService();
            var info = svc.ImportFile(pdfPath);
            Assert.Equal(1, info.PageCount);
            Assert.True(info.ChunkCount >= 1);

            var hits = svc.Search("maximum current per pin");
            var hit = Assert.Single(hits);
            Assert.Equal(1, hit.PageNumber);
            Assert.Contains("40 mA", hit.Passage);

            string wrapped = AiDocumentService.WrapUntrustedPassage(hit);
            Assert.Contains("UNTRUSTED DATASHEET DATA", wrapped);
            Assert.Contains("Page=1", wrapped);

            Assert.Empty(svc.Search("nonexistent_quantum_flux_parameter"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AiAssistantViewModel_RunsEndToEndWithFakeProvider()
    {
        string dir = CreateTempDir();
        using var ws = new TestWorkspaceAccessor();
        try
        {
            var creds = new AiCredentialStore(dir);
            var settingsStore = new AiSettingsStore(dir);

            int chatCallCount = 0;
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[{\"id\":\"gpt-4o-mini\"}]}") });

                chatCallCount++;
                if (chatCallCount == 1)
                {
                    // Test connection ping (application/json)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"model\":\"gpt-4o-mini\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json")
                    });
                }
                if (chatCallCount == 2)
                {
                    // Multi-step tool call response
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"model\":\"gpt-4o-mini\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"tc_topo\",\"type\":\"function\",\"function\":{\"name\":\"analyze_circuit_topology\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":10,\"total_tokens\":30}}", Encoding.UTF8, "application/json")
                    });
                }
                if (chatCallCount == 3)
                {
                    // Final SSE streamed response
                    string sse =
                        "data: {\"model\":\"gpt-4o-mini\",\"choices\":[{\"delta\":{\"content\":\"OK — analyzed \"}}]}\n\n" +
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ElectroFlow schematic.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":12,\"total_tokens\":42}}\n\n" +
                        "data: [DONE]\n\n";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    });
                }

                // Non-streaming JSON response
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"model\":\"o1-mini\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Non-tool reply\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json")
                });
            });

            var factory = new AiProviderFactory(t => new HttpClient(handler, disposeHandler: false) { Timeout = t });
            using var vm = new AiAssistantViewModel(ws, creds, settingsStore, factory);

            vm.ApiKeyInput = "sk-vm-test-key-00001111";
            await vm.TestAiConnectionCommand.ExecuteAsync(null);
            Assert.Equal(AiConnectionState.Connected, vm.ConnectionState);
            Assert.Equal("", vm.ApiKeyInput); // Input cleared after saving encrypted key
            Assert.True(vm.HasStoredApiKey);

            var run = await vm.ExecuteAgentPromptAsync("Explain the circuit.");
            Assert.True(run.Success);
            Assert.Contains("ElectroFlow schematic", run.FinalMessage);
            Assert.Contains(run.ToolTraces, t => t.ToolName == "analyze_circuit_topology" && t.Success);
            Assert.Equal(2, vm.ChatTurns.Count);
            Assert.True(vm.PlanSteps.All(p => p.Status == "done"));

            // Verify non-tool-calling model omits tools from request JSON
            vm.ModelSupportsToolCalling = false;
            var pNoTools = new OpenAiProvider(t => new HttpClient(handler, disposeHandler: false) { Timeout = t });
            var noToolResp = await pNoTools.SendAsync(
                new AiRequest("openai", "o1-mini", [new AiMessage(AiMessageRole.User, "hi")], vm.ToolRegistry.AllTools, AllowToolCalling: false, Stream: false),
                vm.BuildCurrentSettings(),
                "sk-vm-test-key-00001111");
            Assert.True(noToolResp.Success);
            Assert.DoesNotContain("\"tools\":", handler.RequestBodies[^1]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CancelledApprovalClearsAndNextRequestCanResolve()
    {
        var manager = new AiApprovalManager(new AiAuditLog());
        using var cancel = new CancellationTokenSource();
        var first = manager.RequestConfirmationAsync("Run", "Test", "compile", false, cancel.Token);
        Assert.NotNull(manager.ActiveConfirmation);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Null(manager.ActiveConfirmation);
        var second = manager.RequestConfirmationAsync("Run", "Test", "compile", false, default);
        manager.ResolveConfirmation(true);
        Assert.True(await second);
        Assert.Null(manager.ActiveConfirmation);
    }

    [Fact]
    public void RemovingComponentDropsOnlyAttachedProbes()
    {
        var doc = new SchematicDocument();
        doc.Components.Add(new ElectronicComponent { Id = "a", TypeId = "resistor" });
        doc.Wires.Add(new Wire { Id = "link", StartPin = new PinRef("a", "1") });
        doc.Probes.Add(new Probe { TargetKind = ProbeTargetKind.Wire, TargetId = "link" });
        doc.Probes.Add(new Probe { TargetKind = ProbeTargetKind.Pin, TargetId = "a:1" });
        doc.Probes.Add(new Probe { TargetKind = ProbeTargetKind.Pin, TargetId = "aa:1" });
        doc.RemoveComponent("a");
        Assert.Empty(doc.Wires);
        Assert.Equal("aa:1", Assert.Single(doc.Probes).TargetId);
    }
}
