namespace Agate.Cmd;

/// <summary>
/// 常驻 PTY 宿主抽象，由平台层实现（Shizuku newProcess / Termux 常驻桥）。
/// 同步方法：调用都发生在 UI 线程或可安全切回主线程的上下文。
/// </summary>
public interface IPtyHost
{
    /// <summary>宿主名称，用于界面显示与切换。</summary>
    string Name { get; }

    /// <summary>当前不可用原因；可用时返回 null。</summary>
    string? UnavailableReason { get; }

    /// <summary>启动一个常驻 shell 会话，返回会话 id；失败返回 null。</summary>
    string? Spawn(string cwd, out string error);

    (bool Ok, string Error) Write(string id, string text);

    (bool Alive, string Output) Read(string id);

    void Close(string id);
}

/// <summary>
/// bash 语法后端：把输入行写给常驻 PTY 进程，输出由后台泵流式推回 ConsoleSession。
/// 进程保持 cwd、环境变量与交互状态；会话销毁即关闭进程。
/// </summary>
public sealed class PtyBashBackend : ICommandBackend
{
    private readonly IPtyHost _host;
    private readonly string _id;
    private readonly CancellationTokenSource _cts = new();
    private Task? _pump;
    private volatile bool _alive = true;
    private bool _disposed;

    public PtyBashBackend(IPtyHost host, string cwd, out string? error)
    {
        _host = host;
        _id = host.Spawn(cwd, out error) ?? string.Empty;
        if (string.IsNullOrEmpty(_id)) _alive = false;
    }

    public SyntaxMode Syntax => SyntaxMode.Bash;
    public bool IsAlive => _alive && !_disposed;

    public void Attach(ConsoleSession session)
    {
        if (!_alive || _pump is not null) return;
        _pump = Task.Run(() => PumpAsync(session, _cts.Token));
    }

    public Task RunAsync(string line, ConsoleSession session, CancellationToken ct)
    {
        if (!_alive)
        {
            session.WriteLine("PTY 会话已结束，请关闭标签并新建。");
            return Task.CompletedTask;
        }

        var (ok, error) = _host.Write(_id, line + "\n");
        if (!ok)
        {
            _alive = false;
            session.WriteLine("写入 PTY 失败：" + error);
        }
        return Task.CompletedTask;
    }

    private async Task PumpAsync(ConsoleSession session, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (alive, output) = _host.Read(_id);
                if (output.Length > 0) session.WriteOutput(output);
                if (!alive)
                {
                    _alive = false;
                    session.WriteLine("\n[进程已退出]");
                    break;
                }
                await Task.Delay(70, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _alive = false;
            session.WriteLine("\n[PTY 读取异常] " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _alive = false;
        try { _cts.Cancel(); } catch (Exception) { }
        try { _pump?.Wait(500); } catch (Exception) { }
        try { if (!string.IsNullOrEmpty(_id)) _host.Close(_id); } catch (Exception) { }
        _cts.Dispose();
    }
}
