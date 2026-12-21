namespace RevitCortex.Core.Results;

/// <summary>One latch per Revit host. Never reset it on document change or reconnect.</summary>
public sealed class ScriptRecovery
{
    public static ScriptRecovery Process { get; } = new();
    private volatile bool _blocked;
    public bool Blocked => _blocked;

    public string ConfirmRollback<T>(System.Func<T> status, System.Func<T> rollback, T started, T rolledBack, T? committed = null)
        where T : struct, System.Enum
    {
        try
        {
            var current = status();
            if (committed.HasValue && current.Equals(committed.Value)) return "committed";
            if (current.Equals(rolledBack)) return "rolled_back";
            if (current.Equals(started) && rollback().Equals(rolledBack) && status().Equals(rolledBack))
                return "rolled_back";
        }
        catch { /* Leave the latch closed. Never issue a second rollback. */ }
        Block();
        return "unknown";
    }

    public CortexResult<object> Block()
    {
        _blocked = true;
        return Failure();
    }

    public static CortexResult<object> Failure() => CortexResult<object>.Fail(
        CortexErrorCode.TransactionFailed,
        "Transaction outcome unconfirmed. Cortex model access is blocked in this Revit process.",
        suggestion: "Do not retry. Inspect model state and restart this Revit instance before continuing.",
        context: new() { ["transactionState"] = "unknown", ["restartRequired"] = true });
}
