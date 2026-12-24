using System.Collections.Concurrent;

namespace ElectroFlow.App.Services.AI.Security;

public sealed record AiAuditEntry(
    DateTimeOffset Timestamp,
    string Action,
    string Actor,
    string Detail,
    bool Allowed);

/// <summary>
/// Thread-safe bounded audit trail of AI operations, tool approvals, and errors (with secret redaction).
/// </summary>
public sealed class AiAuditLog
{
    private readonly ConcurrentQueue<AiAuditEntry> _entries = new();
    private readonly Func<IReadOnlyCollection<string>> _secretSupplier;
    private readonly int _maxEntries;

    public AiAuditLog(Func<IReadOnlyCollection<string>>? secretSupplier = null, int maxEntries = 500)
    {
        _secretSupplier = secretSupplier ?? (() => []);
        _maxEntries = Math.Max(50, maxEntries);
    }

    public event Action<AiAuditEntry>? EntryAdded;

    public void Record(string action, string actor, string detail, bool allowed = true)
    {
        var secrets = _secretSupplier().ToArray();
        string redactedDetail = SecretRedactor.Redact(detail, secrets);
        var entry = new AiAuditEntry(DateTimeOffset.UtcNow, action, actor, redactedDetail, allowed);
        _entries.Enqueue(entry);

        while (_entries.Count > _maxEntries && _entries.TryDequeue(out _)) { }
        EntryAdded?.Invoke(entry);
    }

    public IReadOnlyList<AiAuditEntry> Snapshot() => _entries.ToArray();

    public void Clear()
    {
        while (_entries.TryDequeue(out _)) { }
    }
}
