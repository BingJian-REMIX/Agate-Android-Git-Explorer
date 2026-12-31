namespace Agate.Cmd;

/// <summary>默认后端工厂。P2 会把 Bash 分支替换为 Termux / Shizuku 常驻 PTY 后端。</summary>
public static class DefaultBackendFactory
{
    public static ICommandBackend Create(SyntaxMode mode, string cwd) => mode switch
    {
        SyntaxMode.Cmd => new CmdBackend(cwd),
        SyntaxMode.Bash => new UnavailableBackend(
            "bash 模式需要 Termux 或 Shizuku 常驻 PTY 后端，当前版本尚未接入。"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

/// <summary>后端尚未就绪时的占位实现，给出明确原因而不是静默无输出。</summary>
public sealed class UnavailableBackend : ICommandBackend
{
    private readonly string _reason;
    public UnavailableBackend(string reason) => _reason = reason;

    public SyntaxMode Syntax => SyntaxMode.Bash;
    public bool IsAlive => false;

    public Task RunAsync(string line, ConsoleSession session, CancellationToken ct)
    {
        session.WriteLine(_reason);
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
