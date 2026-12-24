using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.History;

public sealed class AiConversationManager
{
    private readonly List<AiMessage> _messages = [];
    private readonly int _maxRetainedMessages;
    private readonly Func<IReadOnlyCollection<string>> _secretSupplier;

    public AiConversationManager(int maxRetainedMessages = 80, Func<IReadOnlyCollection<string>>? secretSupplier = null)
    {
        _maxRetainedMessages = Math.Max(10, maxRetainedMessages);
        _secretSupplier = secretSupplier ?? (() => []);
    }

    public IReadOnlyList<AiMessage> Messages
    {
        get
        {
            lock (_messages)
                return _messages.ToList();
        }
    }

    public int TotalPromptTokens { get; private set; }
    public int TotalCompletionTokens { get; private set; }
    public int TotalTokens => TotalPromptTokens + TotalCompletionTokens;

    public void AddUserMessage(string text)
    {
        AddMessage(new AiMessage(AiMessageRole.User, Redact(text), Timestamp: DateTimeOffset.UtcNow));
    }

    public void AddAssistantMessage(string text, IReadOnlyList<AiToolCall>? toolCalls = null)
    {
        AddMessage(new AiMessage(AiMessageRole.Assistant, Redact(text), toolCalls, Timestamp: DateTimeOffset.UtcNow));
    }

    public void AddToolResult(AiToolResult result)
    {
        AddMessage(new AiMessage(
            AiMessageRole.Tool,
            Redact(result.ContentJson),
            ToolCallId: result.CallId,
            ToolName: result.ToolName,
            Timestamp: DateTimeOffset.UtcNow));
    }

    public void RecordUsage(AiUsageInfo? usage)
    {
        if (usage is null) return;
        TotalPromptTokens += Math.Max(0, usage.PromptTokens);
        TotalCompletionTokens += Math.Max(0, usage.CompletionTokens);
    }

    public void Clear()
    {
        lock (_messages)
            _messages.Clear();
        TotalPromptTokens = 0;
        TotalCompletionTokens = 0;
    }

    public IReadOnlyList<AiMessage> GetWindowedMessages(int maxMessages = 32)
    {
        lock (_messages)
        {
            if (_messages.Count <= maxMessages)
                return _messages.ToList();

            int start = _messages.Count - maxMessages;
            // Avoid starting a window in the middle of an orphan tool result without its assistant tool_call
            while (start < _messages.Count && _messages[start].Role == AiMessageRole.Tool)
                start++;

            return _messages.Skip(start).ToList();
        }
    }

    private void AddMessage(AiMessage msg)
    {
        lock (_messages)
        {
            _messages.Add(msg);
            while (_messages.Count > _maxRetainedMessages)
            {
                _messages.RemoveAt(0);
                while (_messages.Count > 0 && _messages[0].Role == AiMessageRole.Tool)
                    _messages.RemoveAt(0);
            }
        }
    }

    private string Redact(string? text)
        => SecretRedactor.Redact(text, _secretSupplier().ToArray());
}
