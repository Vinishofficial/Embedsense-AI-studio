using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ElectroFlow.App.Services.AI.Agent;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.History;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Providers;
using ElectroFlow.App.Services.AI.Security;
using ElectroFlow.App.Services.AI.Tools;

namespace ElectroFlow.App.ViewModels;

public sealed class AiChatTurnItemVm : ObservableObject
{
    private string _messageText = "";
    private string _toolBadgesText = "";
    private string _contextRefsText = "";

    public AiChatTurnItemVm()
    {
        Findings.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFindings));
    }

    public required string RoleLabel { get; init; }
    public required bool IsUser { get; init; }
    public bool IsAssistant => !IsUser && !IsError;
    public required bool IsError { get; init; }
    public required string TimestampText { get; init; }

    public string MessageText
    {
        get => _messageText;
        set => SetProperty(ref _messageText, value);
    }

    public string ToolBadgesText
    {
        get => _toolBadgesText;
        set
        {
            if (SetProperty(ref _toolBadgesText, value))
                OnPropertyChanged(nameof(HasToolBadges));
        }
    }
    public bool HasToolBadges => !string.IsNullOrWhiteSpace(_toolBadgesText);

    public string ContextRefsText
    {
        get => _contextRefsText;
        set
        {
            if (SetProperty(ref _contextRefsText, value))
                OnPropertyChanged(nameof(HasContextRefs));
        }
    }
    public bool HasContextRefs => !string.IsNullOrWhiteSpace(_contextRefsText);

    public ObservableCollection<AiFindingItemVm> Findings { get; } = [];
    public bool HasFindings => Findings.Count > 0;
}

internal static class AiBrushes
{
    public static readonly IBrush Green = new ImmutableSolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
    public static readonly IBrush GreenBadge = new ImmutableSolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    public static readonly IBrush Cyan = new ImmutableSolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    public static readonly IBrush BlueAccent = new ImmutableSolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
    public static readonly IBrush Amber = new ImmutableSolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly IBrush Red = new ImmutableSolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
    public static readonly IBrush SoftRed = new ImmutableSolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
    public static readonly IBrush Purple = new ImmutableSolidColorBrush(Color.FromRgb(0xA8, 0x55, 0xF7));
    public static readonly IBrush Muted = new ImmutableSolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    public static readonly IBrush Slate = new ImmutableSolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
    public static readonly IBrush DiffAddBg = new ImmutableSolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x1D));
    public static readonly IBrush DiffDelBg = new ImmutableSolidColorBrush(Color.FromRgb(0x2D, 0x15, 0x1B));
    public static readonly IBrush Transparent = Brushes.Transparent;
}

public sealed record AiFindingItemVm(
    string Severity,
    string SourceBadge,
    string Title,
    string Detail,
    IBrush BorderBrush,
    IBrush BadgeBrush);

public sealed record AiPlanStepItemVm(
    int Index,
    string Title,
    string Status,
    string StatusSymbol,
    IBrush StatusBrush);

public sealed record AiToolTraceItemVm(
    string ToolName,
    string Summary,
    IBrush StatusBrush,
    string StatusLabel);

public sealed record AiDiffLineItemVm(
    string Prefix,
    string LineNumbers,
    string CodeText,
    IBrush RowBackgroundBrush,
    IBrush TextBrush);

public sealed record ImportedDocumentItemVm(
    string DocumentId,
    string FileName,
    string Subtitle);

public sealed record DocumentSearchHitItemVm(
    string DocumentId,
    string FileName,
    int PageNumber,
    double Score,
    string CitationHeader,
    string Passage);

public sealed partial class AiAssistantViewModel : ObservableObject, IDisposable
{
    private readonly IWorkspaceAccessor _workspace;
    private readonly AiCredentialStore _credentials;
    private readonly AiSettingsStore _settingsStore;
    private readonly AiProviderFactory _providerFactory;
    private readonly AiDocumentService _documents;
    private readonly AiAuditLog _auditLog;
    private readonly AiConversationManager _conversation;
    private readonly AiContextBuilder _contextBuilder;
    private readonly AiToolRegistry _toolRegistry;
    private readonly AiApprovalManager _approvals;
    private readonly AiToolExecutor _toolExecutor;
    private readonly AiResultVerifier _verifier;
    private readonly AiAgentOrchestrator _orchestrator;

    private CancellationTokenSource? _activeRunCts;
    private bool _suppressProviderModelReset;

    public IReadOnlyList<AiProviderKind> ProviderOptions => AiProviderFactory.SupportedProviders;
    public IReadOnlyList<AiOperatingMode> OperatingModeOptions { get; } =
        [AiOperatingMode.Chat, AiOperatingMode.Assisted, AiOperatingMode.Agent];

    // Header & status
    [ObservableProperty] private AiProviderKind _selectedProvider = AiProviderKind.OpenAi;
    [ObservableProperty] private string _modelName = "gpt-4o-mini";
    [ObservableProperty] private string _customEndpoint = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatMode))]
    [NotifyPropertyChangedFor(nameof(IsAssistedMode))]
    [NotifyPropertyChangedFor(nameof(IsAgentMode))]
    private AiOperatingMode _selectedOperatingMode = AiOperatingMode.Assisted;

    public bool IsChatMode
    {
        get => SelectedOperatingMode == AiOperatingMode.Chat;
        set { if (value) SelectedOperatingMode = AiOperatingMode.Chat; }
    }

    public bool IsAssistedMode
    {
        get => SelectedOperatingMode == AiOperatingMode.Assisted;
        set { if (value) SelectedOperatingMode = AiOperatingMode.Assisted; }
    }

    public bool IsAgentMode
    {
        get => SelectedOperatingMode == AiOperatingMode.Agent;
        set { if (value) SelectedOperatingMode = AiOperatingMode.Agent; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeBrush))]
    private AiConnectionState _connectionState = AiConnectionState.NotConfigured;

    [ObservableProperty] private string _connectionStatusDetail = "Enter your API key in AI Settings and click Test Connection.";
    [ObservableProperty] private bool _isTestingConnection;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private bool _isDocsOpen;
    [ObservableProperty] private bool _isAgentProgressVisible;

    // API key & configuration fields (never stores plaintext stored key back into UI)
    [ObservableProperty] private string _apiKeyInput = "";
    [ObservableProperty] private bool _hasStoredApiKey;
    [ObservableProperty] private string _maskedKeyDisplay = "(not set)";
    [ObservableProperty] private bool _modelSupportsToolCalling = true;
    [ObservableProperty] private bool _enableStreaming = true;
    [ObservableProperty] private bool _allowBuildsInChatMode;
    [ObservableProperty] private bool _requireApprovalForBuilds = true;
    [ObservableProperty] private bool _requireApprovalForSimulation = true;
    [ObservableProperty] private bool _agentAutoApplyFirmware;
    [ObservableProperty] private bool _agentAutoApplyCircuitEdits;
    [ObservableProperty] private bool _agentAutoRunBuilds = true;
    [ObservableProperty] private bool _agentAutoRunSimulation = true;
    [ObservableProperty] private string _maxAgentStepsText = "8";
    [ObservableProperty] private string _maxToolCallsText = "24";
    [ObservableProperty] private string _timeoutSecondsText = "60";
    [ObservableProperty] private string _maxRetriesText = "2";
    [ObservableProperty] private string _tokenLimitText = "0";

    // Context sharing controls
    [ObservableProperty] private bool _shareActiveCode = true;
    [ObservableProperty] private bool _shareCircuitStructure = true;
    [ObservableProperty] private bool _shareComponentProperties = true;
    [ObservableProperty] private bool _shareCompilerLogs = true;
    [ObservableProperty] private bool _shareSimulationOutput = true;
    [ObservableProperty] private bool _shareImportedDocuments = true;
    [ObservableProperty] private string _contextSharingSummaryText = "Sharing: Code • Circuit • Props • Compiler • Sim • Docs";
    [ObservableProperty] private string _sessionTokenSummaryText = "Session tokens: 0";

    // Agent progress
    [ObservableProperty] private string _agentPhaseText = "Idle";
    [ObservableProperty] private string _agentOperationText = "Ready";
    [ObservableProperty] private string _agentActiveToolText = "";
    [ObservableProperty] private string _agentStepProgressText = "0 / 8";
    [ObservableProperty] private string _agentVerificationText = "";
    public ObservableCollection<AiPlanStepItemVm> PlanSteps { get; } = [];
    public ObservableCollection<AiToolTraceItemVm> ToolTraces { get; } = [];

    // Inline approval confirmation
    [ObservableProperty] private bool _hasPendingConfirmation;
    [ObservableProperty] private string _pendingConfirmationTitle = "";
    [ObservableProperty] private string _pendingConfirmationDescription = "";
    [ObservableProperty] private bool _pendingConfirmationIsDestructive;

    // Code Change Preview
    [ObservableProperty] private bool _hasPendingFirmwareProposal;
    [ObservableProperty] private string _firmwareProposalSummary = "";
    [ObservableProperty] private string _firmwareProposalTarget = "";
    [ObservableProperty] private bool _canRevertLastFirmware;
    public ObservableCollection<AiDiffLineItemVm> FirmwareDiffLines { get; } = [];

    // Circuit Change Preview
    [ObservableProperty] private bool _hasPendingCircuitProposal;
    [ObservableProperty] private string _circuitProposalSummary = "";
    [ObservableProperty] private bool _circuitProposalValid;
    public ObservableCollection<string> CircuitOperations { get; } = [];
    public ObservableCollection<string> CircuitValidationMessages { get; } = [];

    // Datasheets & Docs
    [ObservableProperty] private string _docSearchQuery = "";
    [ObservableProperty] private string _docStatusMessage = "Import PDF datasheets or text manuals for grounded citation search.";
    public ObservableCollection<ImportedDocumentItemVm> ImportedDocuments { get; } = [];
    public ObservableCollection<DocumentSearchHitItemVm> DocSearchResults { get; } = [];

    // Chat
    [ObservableProperty] private string _promptInput = "";
    public ObservableCollection<AiChatTurnItemVm> ChatTurns { get; } = [];

    public string ConnectionBadgeText => ConnectionState switch
    {
        AiConnectionState.Connected => "Connected",
        AiConnectionState.Testing => "Testing...",
        AiConnectionState.Untested => "Key Saved (Untested)",
        AiConnectionState.Error => "Connection Error",
        _ => "Not Configured"
    };

    public IBrush ConnectionBadgeBrush => ConnectionState switch
    {
        AiConnectionState.Connected => AiBrushes.GreenBadge,
        AiConnectionState.Testing => AiBrushes.Cyan,
        AiConnectionState.Untested => AiBrushes.Amber,
        AiConnectionState.Error => AiBrushes.Red,
        _ => AiBrushes.Muted
    };

    public AiAssistantViewModel(IWorkspaceAccessor workspace)
        : this(
            workspace,
            new AiCredentialStore(),
            new AiSettingsStore(),
            new AiProviderFactory(),
            new AiDocumentService())
    {
    }

    public AiAssistantViewModel(
        IWorkspaceAccessor workspace,
        AiCredentialStore credentials,
        AiSettingsStore settingsStore,
        AiProviderFactory providerFactory,
        AiDocumentService? docService = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        _documents = docService ?? new AiDocumentService();

        _auditLog = new AiAuditLog(() => _credentials.GetAllStoredSecretsForRedaction());
        _conversation = new AiConversationManager(80, () => _credentials.GetAllStoredSecretsForRedaction());
        _contextBuilder = new AiContextBuilder();
        _toolRegistry = new AiToolRegistry();
        _approvals = new AiApprovalManager(_auditLog);
        _toolExecutor = new AiToolExecutor(_toolRegistry, _contextBuilder, _workspace, _approvals, _documents, _auditLog);
        _verifier = new AiResultVerifier();
        _orchestrator = new AiAgentOrchestrator(
            _providerFactory,
            _credentials,
            _contextBuilder,
            _toolRegistry,
            _toolExecutor,
            _approvals,
            _verifier,
            _documents,
            _auditLog);

        _approvals.StateChanged += () => RunUiSafe(SyncApprovalViews);
        LoadSettingsIntoView();
    }

    public AiAuditLog AuditLog => _auditLog;
    public AiApprovalManager Approvals => _approvals;
    public AiDocumentService DocumentService => _documents;
    public AiToolRegistry ToolRegistry => _toolRegistry;

    partial void OnSelectedProviderChanged(AiProviderKind value)
    {
        if (!_suppressProviderModelReset)
        {
            ModelName = AiProviderSettings.GetDefaultModel(value);
            CustomEndpoint = value == AiProviderKind.OpenAiCompatible ? CustomEndpoint : "";
            ModelSupportsToolCalling = AiProviderSettings.IsToolCallingLikelySupported(value, ModelName);
        }
        RefreshKeyStatusForCurrentProvider();
    }

    partial void OnSelectedOperatingModeChanged(AiOperatingMode value)
    {
        SaveSettingsSilently();
    }

    partial void OnShareActiveCodeChanged(bool value) => UpdateSharingSummaryAndSave();
    partial void OnShareCircuitStructureChanged(bool value) => UpdateSharingSummaryAndSave();
    partial void OnShareComponentPropertiesChanged(bool value) => UpdateSharingSummaryAndSave();
    partial void OnShareCompilerLogsChanged(bool value) => UpdateSharingSummaryAndSave();
    partial void OnShareSimulationOutputChanged(bool value) => UpdateSharingSummaryAndSave();
    partial void OnShareImportedDocumentsChanged(bool value) => UpdateSharingSummaryAndSave();

    public AiProviderSettings BuildCurrentSettings()
    {
        int ParseClamped(string text, int def, int min, int max)
            => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
                ? Math.Clamp(v, min, max)
                : def;

        return new AiProviderSettings
        {
            Provider = SelectedProvider,
            Model = string.IsNullOrWhiteSpace(ModelName) ? AiProviderSettings.GetDefaultModel(SelectedProvider) : ModelName.Trim(),
            CustomEndpoint = CustomEndpoint?.Trim() ?? "",
            ModelSupportsToolCalling = ModelSupportsToolCalling,
            EnableStreaming = EnableStreaming,
            OperatingMode = SelectedOperatingMode,
            AllowBuildsInChatMode = AllowBuildsInChatMode,
            RequireApprovalForBuilds = RequireApprovalForBuilds,
            RequireApprovalForSimulation = RequireApprovalForSimulation,
            AgentAutoApplyFirmware = AgentAutoApplyFirmware,
            AgentAutoApplyCircuitEdits = AgentAutoApplyCircuitEdits,
            AgentAutoRunBuilds = AgentAutoRunBuilds,
            AgentAutoRunSimulation = AgentAutoRunSimulation,
            MaxAgentSteps = ParseClamped(MaxAgentStepsText, 8, 1, 25),
            MaxToolCallsPerRun = ParseClamped(MaxToolCallsText, 24, 1, 60),
            TimeoutSeconds = ParseClamped(TimeoutSecondsText, 60, 5, 300),
            MaxRetries = ParseClamped(MaxRetriesText, 2, 0, 5),
            MaxTotalTokensPerSession = ParseClamped(TokenLimitText, 0, 0, 10_000_000),
            ContextSharing = new AiContextSharingSettings
            {
                ShareActiveCode = ShareActiveCode,
                ShareCircuitStructure = ShareCircuitStructure,
                ShareComponentProperties = ShareComponentProperties,
                ShareCompilerLogs = ShareCompilerLogs,
                ShareSimulationOutput = ShareSimulationOutput,
                ShareImportedDocuments = ShareImportedDocuments
            }
        };
    }

    private void LoadSettingsIntoView()
    {
        var s = _settingsStore.Load();
        _suppressProviderModelReset = true;
        try
        {
            SelectedProvider = s.Provider;
            ModelName = string.IsNullOrWhiteSpace(s.Model) ? AiProviderSettings.GetDefaultModel(s.Provider) : s.Model;
            CustomEndpoint = s.CustomEndpoint;
            SelectedOperatingMode = s.OperatingMode;
            ModelSupportsToolCalling = s.ModelSupportsToolCalling;
            EnableStreaming = s.EnableStreaming;
            AllowBuildsInChatMode = s.AllowBuildsInChatMode;
            RequireApprovalForBuilds = s.RequireApprovalForBuilds;
            RequireApprovalForSimulation = s.RequireApprovalForSimulation;
            AgentAutoApplyFirmware = s.AgentAutoApplyFirmware;
            AgentAutoApplyCircuitEdits = s.AgentAutoApplyCircuitEdits;
            AgentAutoRunBuilds = s.AgentAutoRunBuilds;
            AgentAutoRunSimulation = s.AgentAutoRunSimulation;
            MaxAgentStepsText = s.MaxAgentSteps.ToString(CultureInfo.InvariantCulture);
            MaxToolCallsText = s.MaxToolCallsPerRun.ToString(CultureInfo.InvariantCulture);
            TimeoutSecondsText = s.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            MaxRetriesText = s.MaxRetries.ToString(CultureInfo.InvariantCulture);
            TokenLimitText = s.MaxTotalTokensPerSession.ToString(CultureInfo.InvariantCulture);
            ShareActiveCode = s.ContextSharing.ShareActiveCode;
            ShareCircuitStructure = s.ContextSharing.ShareCircuitStructure;
            ShareComponentProperties = s.ContextSharing.ShareComponentProperties;
            ShareCompilerLogs = s.ContextSharing.ShareCompilerLogs;
            ShareSimulationOutput = s.ContextSharing.ShareSimulationOutput;
            ShareImportedDocuments = s.ContextSharing.ShareImportedDocuments;
        }
        finally
        {
            _suppressProviderModelReset = false;
        }
        UpdateContextSummaryLabel();
        RefreshKeyStatusForCurrentProvider();
    }

    private void RefreshKeyStatusForCurrentProvider()
    {
        HasStoredApiKey = _credentials.HasApiKey(SelectedProvider);
        MaskedKeyDisplay = _credentials.GetMaskedKeyPreview(SelectedProvider);
        ConnectionState = HasStoredApiKey ? AiConnectionState.Untested : AiConnectionState.NotConfigured;
        ConnectionStatusDetail = HasStoredApiKey
            ? $"API key stored securely for {SelectedProvider} ({MaskedKeyDisplay}). Click Test Connection to verify."
            : $"No API key stored for {SelectedProvider}.";
    }

    private void UpdateSharingSummaryAndSave()
    {
        UpdateContextSummaryLabel();
        SaveSettingsSilently();
    }

    private void UpdateContextSummaryLabel()
    {
        var active = new List<string>();
        if (ShareActiveCode) active.Add("Code");
        if (ShareCircuitStructure) active.Add("Circuit");
        if (ShareComponentProperties) active.Add("Props");
        if (ShareCompilerLogs) active.Add("Compiler");
        if (ShareSimulationOutput) active.Add("Sim");
        if (ShareImportedDocuments) active.Add("Docs");
        ContextSharingSummaryText = active.Count == 0
            ? "Sharing: Minimal (No project context)"
            : $"Sharing: {string.Join(" • ", active)}";
    }

    private void SaveSettingsSilently()
    {
        if (_suppressProviderModelReset) return;
        try
        {
            _settingsStore.Save(BuildCurrentSettings());
        }
        catch
        {
            // Non-fatal UI autosave
        }
    }

    [RelayCommand]
    private void ToggleSettings()
    {
        IsSettingsOpen = !IsSettingsOpen;
        if (IsSettingsOpen) IsDocsOpen = false;
    }

    [RelayCommand]
    private void ToggleDocs()
    {
        IsDocsOpen = !IsDocsOpen;
        if (IsDocsOpen) IsSettingsOpen = false;
    }

    [RelayCommand]
    private void SaveAiConfiguration()
    {
        var settings = BuildCurrentSettings();
        if (settings.Provider == AiProviderKind.OpenAiCompatible &&
            !AiExecutionPolicy.ValidateHttpsEndpoint(settings.CustomEndpoint, out _, out string? urlErr))
        {
            ConnectionState = AiConnectionState.Error;
            ConnectionStatusDetail = urlErr ?? "Custom HTTPS endpoint is required for OpenAI-Compatible provider.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(ApiKeyInput))
        {
            _credentials.SaveApiKey(SelectedProvider, ApiKeyInput.Trim());
            ApiKeyInput = "";
        }

        _settingsStore.Save(settings);
        RefreshKeyStatusForCurrentProvider();
        ConnectionStatusDetail = HasStoredApiKey
            ? $"Saved {SelectedProvider} configuration and DPAPI-encrypted key ({MaskedKeyDisplay})."
            : $"Saved {SelectedProvider} settings (no API key entered).";
    }

    [RelayCommand]
    private void RemoveAiApiKey()
    {
        _credentials.RemoveApiKey(SelectedProvider);
        ApiKeyInput = "";
        RefreshKeyStatusForCurrentProvider();
        ConnectionStatusDetail = $"Removed stored API key for {SelectedProvider}.";
    }

    [RelayCommand]
    private async Task TestAiConnectionAsync()
    {
        if (IsTestingConnection) return;

        // If user typed a key in the password box, save it securely first or use it for test
        if (!string.IsNullOrWhiteSpace(ApiKeyInput))
        {
            _credentials.SaveApiKey(SelectedProvider, ApiKeyInput.Trim());
            ApiKeyInput = "";
        }

        var settings = BuildCurrentSettings();
        _settingsStore.Save(settings);

        string? key = _credentials.GetApiKey(SelectedProvider);
        if (string.IsNullOrWhiteSpace(key))
        {
            ConnectionState = AiConnectionState.Error;
            ConnectionStatusDetail = "Enter and save an API key before testing connection.";
            HasStoredApiKey = false;
            MaskedKeyDisplay = "(not set)";
            return;
        }

        HasStoredApiKey = true;
        MaskedKeyDisplay = _credentials.GetMaskedKeyPreview(SelectedProvider);
        IsTestingConnection = true;
        ConnectionState = AiConnectionState.Testing;
        ConnectionStatusDetail = $"Testing real HTTPS connection to {SelectedProvider} ({settings.Model})...";

        try
        {
            var provider = _providerFactory.Create(SelectedProvider);
            var res = await provider.TestConnectionAsync(settings, key);
            ConnectionState = res.Success ? AiConnectionState.Connected : AiConnectionState.Error;
            string latencyText = res.Latency.HasValue ? $" ({res.Latency.Value.TotalMilliseconds:0} ms)" : "";
            string availText = res.AvailableModels is { Count: > 0 } ? $" • {res.AvailableModels.Count} models visible" : "";
            ConnectionStatusDetail = $"{res.Message}{latencyText}{availText}";
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    [RelayCommand]
    private async Task SendPromptAsync()
    {
        string text = PromptInput?.Trim() ?? "";
        if (string.IsNullOrEmpty(text)) return;
        PromptInput = "";
        await ExecuteAgentPromptAsync(text);
    }

    [RelayCommand]
    private void StopGeneration()
    {
        _activeRunCts?.Cancel();
        _approvals.ResolveConfirmation(false);
    }

    [RelayCommand]
    private void ClearConversation()
    {
        _conversation.Clear();
        ChatTurns.Clear();
        ToolTraces.Clear();
        PlanSteps.Clear();
        AgentVerificationText = "";
        IsAgentProgressVisible = false;
        SessionTokenSummaryText = "Session tokens: 0";
    }

    [RelayCommand]
    private void NewConversation()
    {
        ClearConversation();
        _approvals.RejectPendingFirmware();
        _approvals.RejectPendingCircuitProposal();
    }

    // ==================== Quick Engineering Actions ====================
    [RelayCommand]
    private Task QuickExplainCircuitAsync()
        => ExecuteAgentPromptAsync("Explain the active circuit schematic, power/ground connections, netlist, and how each component works together.");

    [RelayCommand]
    private Task QuickAnalyzeCircuitAsync()
        => ExecuteAgentPromptAsync("Analyze the active circuit for electrical, topological, grounding, LED current, and pin connection errors or warnings.");

    [RelayCommand]
    private Task QuickGenerateFirmwareAsync()
        => ExecuteAgentPromptAsync("Generate Arduino firmware for my current circuit.");

    [RelayCommand]
    private Task QuickCheckCodeVsCircuitAsync()
        => ExecuteAgentPromptAsync("Check whether my firmware matches the circuit.");

    [RelayCommand]
    private Task QuickDebugFirmwareAsync()
        => ExecuteAgentPromptAsync("Fix the errors in my Arduino firmware.");

    [RelayCommand]
    private Task QuickExplainSimulationAsync()
        => ExecuteAgentPromptAsync("Explain the latest simulation measurements, net voltages, component currents, faults, and simulated UART output.");

    [RelayCommand]
    private Task QuickExplainSelectedAsync()
        => ExecuteAgentPromptAsync("Explain the currently selected component, its pin connections, properties, and live simulation behavior.");

    [RelayCommand]
    private Task QuickOptimizeCircuitAsync()
        => ExecuteAgentPromptAsync("Review the active circuit and firmware for reliability, resistor sizing, GPIO usage, and suggest concrete optimizations.");

    [RelayCommand]
    private Task QuickDiagnosticReportAsync()
        => ExecuteAgentPromptAsync("Generate a complete diagnostic report covering the schematic netlist, GPIO check, firmware compiler status, and simulation telemetry.");

    // ==================== Approval & Preview Commands ====================
    [RelayCommand]
    private void ApproveConfirmation() => _approvals.ResolveConfirmation(true);

    [RelayCommand]
    private void RejectConfirmation() => _approvals.ResolveConfirmation(false);

    [RelayCommand]
    private async Task ApplyFirmwareProposalAsync()
    {
        await _approvals.ApplyPendingFirmwareAsync(_workspace);
        SyncApprovalViews();
    }

    [RelayCommand]
    private void RejectFirmwareProposal()
    {
        _approvals.RejectPendingFirmware();
        SyncApprovalViews();
    }

    [RelayCommand]
    private async Task RevertLastFirmwareAsync()
    {
        await _approvals.RevertLastAppliedFirmwareAsync(_workspace);
        SyncApprovalViews();
    }

    [RelayCommand]
    private async Task ApplyCircuitProposalAsync()
    {
        await _approvals.ApplyPendingCircuitProposalAsync(_workspace);
        SyncApprovalViews();
    }

    [RelayCommand]
    private void RejectCircuitProposal()
    {
        _approvals.RejectPendingCircuitProposal();
        SyncApprovalViews();
    }

    // ==================== Datasheet & Docs ====================
    public Task ImportDocumentAsync(string filePath)
    {
        try
        {
            var info = _documents.ImportFile(filePath);
            RefreshDocumentsList();
            DocStatusMessage = $"Indexed '{info.FileName}' ({info.PageCount} page(s), {info.ChunkCount} searchable chunk(s)).";
        }
        catch (Exception ex)
        {
            DocStatusMessage = $"Import failed: {ex.Message}";
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void SearchDocuments()
    {
        DocSearchResults.Clear();
        if (string.IsNullOrWhiteSpace(DocSearchQuery))
        {
            DocStatusMessage = "Enter keywords (e.g., 'max current', 'PWM', 'VCC') to search imported datasheets.";
            return;
        }
        var hits = _documents.Search(DocSearchQuery, 8);
        foreach (var h in hits)
        {
            DocSearchResults.Add(new DocumentSearchHitItemVm(
                h.DocumentId,
                h.FileName,
                h.PageNumber,
                h.Score,
                $"{h.FileName} • Page {h.PageNumber} (score {h.Score:0.0})",
                h.Passage));
        }
        DocStatusMessage = hits.Count == 0
            ? "No relevant passage found in imported documents."
            : $"Found {hits.Count} relevant passage(s).";
    }

    [RelayCommand]
    private void RemoveDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId)) return;
        _documents.RemoveDocument(documentId);
        RefreshDocumentsList();
        SearchDocuments();
    }

    [RelayCommand]
    private async Task AskAiAboutDocSearchAsync()
    {
        string q = string.IsNullOrWhiteSpace(DocSearchQuery)
            ? "Summarize specifications in the imported datasheets relevant to my active circuit."
            : $"Using only evidence from imported datasheets, answer and cite page numbers for: {DocSearchQuery}";
        IsDocsOpen = false;
        await ExecuteAgentPromptAsync(q);
    }

    private void RefreshDocumentsList()
    {
        ImportedDocuments.Clear();
        foreach (var d in _documents.ListDocuments())
        {
            ImportedDocuments.Add(new ImportedDocumentItemVm(
                d.DocumentId,
                d.FileName,
                $"{d.FileType} • {d.PageCount} page(s) • {d.ChunkCount} chunks"));
        }
    }

    public async Task<AiAgentRunResult> ExecuteAgentPromptAsync(string prompt)
    {
        if (IsBusy)
            return new AiAgentRunResult(false, AgentExecutionPhase.Failed, "Another AI task is already running.", [], [], [], [], "Busy");

        var settings = BuildCurrentSettings();
        _settingsStore.Save(settings);

        _activeRunCts?.Dispose();
        _activeRunCts = new CancellationTokenSource();
        var ct = _activeRunCts.Token;

        IsBusy = true;
        IsAgentProgressVisible = true;
        PlanSteps.Clear();
        ToolTraces.Clear();
        AgentVerificationText = "";

        var userTurn = new AiChatTurnItemVm
        {
            RoleLabel = "You",
            IsUser = true,
            IsError = false,
            MessageText = prompt,
            TimestampText = DateTimeOffset.Now.ToString("HH:mm:ss")
        };
        ChatTurns.Add(userTurn);

        var assistantTurn = new AiChatTurnItemVm
        {
            RoleLabel = $"ElectroFlow AI ({settings.OperatingMode})",
            IsUser = false,
            IsError = false,
            MessageText = "Thinking...",
            TimestampText = DateTimeOffset.Now.ToString("HH:mm:ss")
        };
        ChatTurns.Add(assistantTurn);

        var streamBuffer = new System.Text.StringBuilder();
        var streamProgress = new Progress<AiStreamDelta>(delta =>
        {
            if (!string.IsNullOrEmpty(delta.TextDelta))
            {
                lock (streamBuffer)
                {
                    streamBuffer.Append(delta.TextDelta);
                }
                RunUiSafe(() =>
                {
                    lock (streamBuffer)
                        assistantTurn.MessageText = streamBuffer.ToString();
                });
            }
        });

        var agentProgress = new Progress<AiAgentProgressUpdate>(upd =>
        {
            RunUiSafe(() =>
            {
                AgentPhaseText = upd.Phase.ToString();
                AgentOperationText = upd.StatusMessage;
                AgentActiveToolText = string.IsNullOrWhiteSpace(upd.ActiveToolName) ? "" : $"Tool: {upd.ActiveToolName}";
                AgentStepProgressText = $"Step {upd.CurrentStep}/{upd.MaxSteps} • Tools {upd.ToolCallsUsed}/{upd.MaxToolCalls}";
                if (!string.IsNullOrEmpty(upd.VerificationSummary))
                    AgentVerificationText = upd.VerificationSummary;

                if (upd.PlanSteps is not null)
                {
                    PlanSteps.Clear();
                    foreach (var s in upd.PlanSteps)
                    {
                        PlanSteps.Add(new AiPlanStepItemVm(
                            s.Index,
                            s.Title,
                            s.Status,
                            s.Status switch
                            {
                                "done" => "✓",
                                "in_progress" => "▶",
                                "failed" => "✕",
                                _ => "○"
                            },
                            s.Status switch
                            {
                                "done" => AiBrushes.Green,
                                "in_progress" => AiBrushes.Cyan,
                                "failed" => AiBrushes.Red,
                                _ => AiBrushes.Muted
                            }));
                    }
                }
            });
        });

        try
        {
            AiAgentRunResult result;
            try
            {
                result = await Task.Run(() => _orchestrator.RunAsync(prompt, settings, _conversation, _workspace, agentProgress, streamProgress, ct));
            }
            catch (Exception ex)
            {
                string message = ct.IsCancellationRequested ? "AI operation cancelled." :
                    $"AI request failed ({ex.GetType().Name}). Check provider settings and retry.";
                result = new AiAgentRunResult(false, ct.IsCancellationRequested ? AgentExecutionPhase.Cancelled :
                    AgentExecutionPhase.Failed, message, [], [], [], [], message);
            }

            if (!result.Success)
            {
                int idx = ChatTurns.IndexOf(assistantTurn);
                var errTurn = new AiChatTurnItemVm
                {
                    RoleLabel = "AI Error",
                    IsUser = false,
                    IsError = true,
                    MessageText = result.FinalMessage,
                    TimestampText = DateTimeOffset.Now.ToString("HH:mm:ss")
                };
                if (idx >= 0) ChatTurns[idx] = errTurn;
                else ChatTurns.Add(errTurn);

                if (result.ErrorCategory is AiErrorCategory.InvalidKey or AiErrorCategory.UnsupportedModel or AiErrorCategory.QuotaExceeded or AiErrorCategory.ProviderUnavailable)
                {
                    ConnectionState = AiConnectionState.Error;
                    ConnectionStatusDetail = result.FinalMessage;
                }
            }
            else
            {
                assistantTurn.MessageText = string.IsNullOrWhiteSpace(result.FinalMessage) ? "(Completed)" : result.FinalMessage;
                if (result.ToolTraces.Count > 0)
                    assistantTurn.ToolBadgesText = "Tools: " + string.Join(" → ", result.ToolTraces.Select(t => t.ToolName));
                if (result.ContextReferences.Count > 0)
                    assistantTurn.ContextRefsText = string.Join("  |  ", result.ContextReferences);

                foreach (var f in result.Findings.Take(10))
                {
                    assistantTurn.Findings.Add(new AiFindingItemVm(
                        f.Severity,
                        f.Source,
                        f.Title,
                        f.Detail,
                        f.Severity switch { "Error" => AiBrushes.Red, "Warning" => AiBrushes.Amber, _ => AiBrushes.Cyan },
                        f.Source == "AIHypothesis" ? AiBrushes.Purple : AiBrushes.BlueAccent));
                }

                ConnectionState = AiConnectionState.Connected;
            }

            AgentPhaseText = result.FinalPhase.ToString();
            AgentOperationText = result.Success ? "Completed" : result.FinalMessage;
            AgentActiveToolText = "";

            PlanSteps.Clear();
            foreach (var s in result.PlanSteps)
            {
                PlanSteps.Add(new AiPlanStepItemVm(
                    s.Index,
                    s.Title,
                    s.Status,
                    s.Status switch
                    {
                        "done" => "✓",
                        "in_progress" => "▶",
                        "failed" => "✕",
                        _ => "○"
                    },
                    s.Status switch
                    {
                        "done" => AiBrushes.Green,
                        "in_progress" => AiBrushes.Cyan,
                        "failed" => AiBrushes.Red,
                        _ => AiBrushes.Muted
                    }));
            }

            ToolTraces.Clear();
            foreach (var tr in result.ToolTraces)
            {
                ToolTraces.Add(new AiToolTraceItemVm(
                    tr.ToolName,
                    tr.ResultSummary,
                    tr.Success ? (tr.IsStagedProposal ? AiBrushes.Amber : AiBrushes.Green) : (tr.WasBlocked ? AiBrushes.Slate : AiBrushes.Red),
                    tr.Success ? (tr.IsStagedProposal ? "STAGED" : "OK") : (tr.WasBlocked ? "BLOCKED" : "ERR")));
            }

            AgentVerificationText = result.VerificationSummary;
            SessionTokenSummaryText = $"Session tokens: {_conversation.TotalTokens:N0} (prompt {_conversation.TotalPromptTokens:N0}, completion {_conversation.TotalCompletionTokens:N0})";
            SyncApprovalViews();
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SyncApprovalViews()
    {
        var req = _approvals.ActiveConfirmation;
        HasPendingConfirmation = req is not null;
        PendingConfirmationTitle = req?.Title ?? "";
        PendingConfirmationDescription = req?.Description ?? "";
        PendingConfirmationIsDestructive = req?.IsDestructive ?? false;

        var fp = _approvals.PendingFirmwareProposal;
        HasPendingFirmwareProposal = fp is not null && !fp.IsApplied && !fp.IsRejected;
        FirmwareProposalSummary = fp?.Summary ?? "";
        FirmwareProposalTarget = fp is null ? "" : $"Target: {fp.TargetDesignator}";
        CanRevertLastFirmware = _approvals.CanRevertLastFirmware;

        FirmwareDiffLines.Clear();
        if (HasPendingFirmwareProposal && fp is not null)
        {
            foreach (var dl in fp.DiffLines.Take(160))
            {
                string lineNums = $"{(dl.OldLineNumber?.ToString(CultureInfo.InvariantCulture) ?? " "),3} {(dl.NewLineNumber?.ToString(CultureInfo.InvariantCulture) ?? " "),3}";
                var bg = dl.Prefix switch { '+' => AiBrushes.DiffAddBg, '-' => AiBrushes.DiffDelBg, _ => AiBrushes.Transparent };
                var fg = dl.Prefix switch { '+' => AiBrushes.Green, '-' => AiBrushes.SoftRed, _ => AiBrushes.Slate };
                FirmwareDiffLines.Add(new AiDiffLineItemVm(dl.Prefix.ToString(), lineNums, dl.Text, bg, fg));
            }
        }

        var cp = _approvals.PendingCircuitProposal;
        HasPendingCircuitProposal = cp is not null && !cp.IsApplied && !cp.IsRejected;
        CircuitProposalSummary = cp?.Summary ?? "";
        CircuitProposalValid = cp?.IsValid ?? false;
        CircuitOperations.Clear();
        CircuitValidationMessages.Clear();
        if (HasPendingCircuitProposal && cp is not null)
        {
            foreach (var op in cp.Operations) CircuitOperations.Add($"• {op.Description}");
            foreach (var msg in cp.ValidationMessages) CircuitValidationMessages.Add(msg);
        }
    }

    private static void RunUiSafe(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        _activeRunCts?.Cancel();
        _activeRunCts?.Dispose();
    }
}
