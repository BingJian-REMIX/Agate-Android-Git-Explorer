namespace Agate.Cmd;

/// <summary>
/// 默认后端工厂。cmd 走内置解释器；bash 按优先级尝试已注册的常驻 PTY 宿主，
/// 全部不可用时给出明确原因，而不是静默无输出。
/// </summary>
public static class DefaultBackendFactory
{
    private static readonly List<IPtyHost> Hosts = new();

    public static IPtyHost? PreferredHost { get; set; }

    public static void RegisterPtyHost(IPtyHost host)
    {
        if (Hosts.Any(h => h.Name == host.Name)) return;
        Hosts.Add(host);
    }

    public static IReadOnlyList<IPtyHost> RegisteredHosts => Hosts;

    public static ICommandBackend Create(SyntaxMode mode, string cwd)
    {
        if (mode == SyntaxMode.Cmd) return new CmdBackend(cwd);

        var reasons = new List<string>();
        var candidates = PreferredHost is not null
            ? new[] { PreferredHost }.Concat(Hosts.Where(h => h != PreferredHost))
            : Hosts;

        foreach (var host in candidates)
        {
            var unavailable = host.UnavailableReason;
            if (unavailable is not null)
            {
                reasons.Add($"{host.Name}：{unavailable}");
                continue;
            }

            var backend = new PtyBashBackend(host, cwd, out var error);
            if (backend.IsAlive) return backend;
            backend.Dispose();
            reasons.Add($"{host.Name}：{error}");
        }

        return new UnavailableBackend(
            reasons.Count == 0
                ? "bash 模式尚未注册 PTY 后端。"
                : "无法启动 bash PTY：\n" + string.Join('\n', reasons) +
                  "\n\n可在设置页查看 Shizuku 授权或 Termux 桥接入说明。");
    }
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
