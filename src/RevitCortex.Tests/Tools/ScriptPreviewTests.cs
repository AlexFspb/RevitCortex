using RevitCortex.Core.Results;
using RevitCortex.Tools.CodeExecution;
using Xunit;

namespace RevitCortex.Tests.Tools;

public class ScriptPreviewTests
{
    private static readonly string[] Framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
    private const string Api = """
        using S = Autodesk.Revit.DB.SubTransaction;
        namespace Autodesk.Revit.DB {
            public class SubTransaction : System.IDisposable {
                public void Start() {} public void RollBack() {} public void Dispose() {}
            }
            public class Transaction {}
            public class TransactionGroup {}
        }
        """;

    [Theory]
    [InlineData("auto", "var st=new S(); st.Start(); st.RollBack();", false)]
    [InlineData("auto", "var st=new S(); st.Start(); throw new System.Exception();", false)]
    [InlineData("preview", "using S st = new();", false)]
    [InlineData("preview", "new Autodesk.Revit.DB.Transaction();", false)]
    [InlineData("preview", "new Autodesk.Revit.DB.TransactionGroup();", false)]
    [InlineData("preview", "var x = \"new SubTransaction()\";", true)]
    [InlineData("none", "S st = new();", false)]
    [InlineData("group", "var st = new S();", false)]
    [InlineData("none", "using S st = new();", true)]
    [InlineData("group", "using (var st = new S()) { st.Start(); st.RollBack(); }", true)]
    public void GuardChecksSymbolsBeforeEmission(string mode, string body, bool valid)
    {
        var source = Api + " public class Probe { public static void Run() { " + body + " } }";
        var bytes = RoslynCompilerWorker.Compile(source, Framework, 0, mode, out var errors);
        if (valid) { Assert.Empty(errors); Assert.NotNull(bytes); }
        else { Assert.Null(bytes); Assert.Contains(errors, e => e.StartsWith("CORTEX_TRANSACTION:")); }
    }

    [Fact]
    public void PreviewCannotPromiseCommitChecks()
    {
        Assert.Null(ScriptTransactionMode.Validate("preview"));
        Assert.NotNull(ScriptTransactionMode.Validate("preview", true));
    }

    [Fact]
    public void BlockSurvivesRepeatedFailuresAndIsLocalToHost()
    {
        var host = new ScriptRecovery();
        Assert.False(host.Blocked);
        Assert.Equal(CortexErrorCode.TransactionFailed, host.Block().Error!.Code);
        host.Block();
        Assert.True(host.Blocked);
        Assert.False(new ScriptRecovery().Blocked);
    }

    public enum State { Started, RolledBack, Pending, Committed }

    [Theory]
    [InlineData(State.Started, State.RolledBack, State.RolledBack, true, 1)]
    [InlineData(State.Started, State.RolledBack, State.Pending, false, 1)]
    [InlineData(State.Started, State.Pending, State.Pending, false, 1)]
    [InlineData(State.Pending, State.RolledBack, State.RolledBack, false, 0)]
    [InlineData(State.Committed, State.RolledBack, State.RolledBack, false, 0)]
    [InlineData(State.RolledBack, State.Pending, State.Pending, true, 0)]
    public void RollbackRequiresFinalConfirmation(State initial, State result, State final, bool ok, int count)
    {
        var host = new ScriptRecovery();
        var calls = 0;
        var state = host.ConfirmRollback(() => calls == 0 ? initial : final,
            () => { calls++; return result; }, State.Started, State.RolledBack);
        Assert.Equal(ok ? "rolled_back" : "unknown", state);
        Assert.Equal(count, calls);
        Assert.Equal(!ok, host.Blocked);
    }

    [Fact]
    public void RollbackExceptionNeverRetries()
    {
        var host = new ScriptRecovery();
        int calls = 0;
        Assert.Equal("unknown", host.ConfirmRollback(() => State.Started,
            () => { calls++; throw new InvalidOperationException(); }, State.Started, State.RolledBack));
        Assert.True(host.Blocked);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void FailureAfterCommitDoesNotRollbackOrBlock()
    {
        var host = new ScriptRecovery();
        var outcome = host.ConfirmRollback(() => State.Committed, () => throw new InvalidOperationException(),
            State.Started, State.RolledBack, State.Committed);
        Assert.Equal("committed", outcome);
        Assert.False(host.Blocked);
    }

    [Fact]
    public void PreviewReturnsObservedWarningsOnlyAfterRollbackBeforeCommitPath()
    {
        var source = File.ReadAllText(Path.GetFullPath(Path.Combine("..", "..", "..", "..",
            "RevitCortex.Tools", "CodeExecution", "RoslynExecutor.cs")));
        var start = source.IndexOf("if (transactionMode == \"preview\")", StringComparison.Ordinal);
        var end = source.IndexOf("var status = tx.GetStatus()", start, StringComparison.Ordinal);
        var preview = source[start..end];
        Assert.Contains("TryRollback(tx.GetStatus, tx.RollBack)", preview);
        Assert.Contains("txFailures.AppendWarnings(prepared)", preview);
        Assert.Contains("commitValidated", preview);
        Assert.Contains("return CortexResult<object>.Ok(prepared)", preview);
        Assert.DoesNotContain("tx.Commit()", preview);
    }
}
