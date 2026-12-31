using System.Text;

namespace Agate.Cmd;

/// <summary>会话语法模式。切换时保留 cwd、历史与终端缓冲，只换执行后端。</summary>
public enum SyntaxMode
{
    Cmd,
    Bash
}

/// <summary>一条命令后端：把输入行执行完，输出通过 session.WriteOutput 流式推送。</summary>
public interface ICommandBackend : IDisposable
{
    SyntaxMode Syntax { get; }
    bool IsAlive { get; }
    /// <summary>绑定会话后调用，常驻 PTY 后端可在此启动输出泵。</summary>
    void Attach(ConsoleSession session) { }
    Task RunAsync(string line, ConsoleSession session, CancellationToken ct);
}

/// <summary>命令历史；持久化由宿主注入，类库本身不依赖 MAUI / Android。</summary>
public sealed class CommandHistory
{
    private readonly List<string> _items = new();
    private readonly Func<string?>? _load;
    private readonly Action<string>? _save;
    private readonly int _capacity;

    public CommandHistory(bool persist, Func<string?>? load = null, Action<string>? save = null, int capacity = 500)
    {
        PersistEnabled = persist;
        _load = load;
        _save = save;
        _capacity = capacity;

        if (persist && load is not null)
        {
            var raw = load();
            if (!string.IsNullOrEmpty(raw))
                _items.AddRange(raw.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    public bool PersistEnabled { get; set; }
    public IReadOnlyList<string> Items => _items;

    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (_items.Count == 0 || !string.Equals(_items[^1], line, StringComparison.Ordinal))
        {
            _items.Add(line);
            if (_items.Count > _capacity) _items.RemoveRange(0, _items.Count - _capacity);
        }
        Save();
    }

    public void Clear()
    {
        _items.Clear();
        Save();
    }

    public void SetPersist(bool enabled)
    {
        PersistEnabled = enabled;
        if (enabled) Save();
    }

    private void Save()
    {
        if (PersistEnabled && _save is not null)
            _save(string.Join('\n', _items));
    }
}

/// <summary>
/// 一个独立控制台会话：持有 cwd、语法模式、命令历史与输出缓冲。
/// 会话生命周期跟随进程——杀掉即丢失，只有命令历史可选择持久化。
/// </summary>
public sealed class ConsoleSession : IDisposable
{
    private const int MaxBufferChars = 200_000;

    private readonly Func<SyntaxMode, string, ICommandBackend> _backendFactory;
    private readonly StringBuilder _buffer = new();
    private readonly object _gate = new();
    private ICommandBackend _backend;

    public string Id { get; }
    public string Title { get; set; }
    public string Cwd { get; set; }
    public CommandHistory History { get; }
    public SyntaxMode Syntax => _backend.Syntax;
    public bool IsAlive => _backend.IsAlive;

    public event EventHandler<string>? Output;
    public event EventHandler? Cleared;
    public event EventHandler? Changed;

    public ConsoleSession(
        string id,
        string title,
        string cwd,
        SyntaxMode syntax,
        Func<SyntaxMode, string, ICommandBackend> backendFactory,
        CommandHistory? history = null)
    {
        Id = id;
        Title = title;
        Cwd = cwd;
        _backendFactory = backendFactory;
        _backend = backendFactory(syntax, cwd);
        History = history ?? new CommandHistory(false);
        _backend.Attach(this);
    }

    /// <summary>切换语法模式：重建后端，cwd / 历史 / 输出缓冲保持不变。</summary>
    public void SetSyntax(SyntaxMode mode)
    {
        if (mode == Syntax) return;
        _backend.Dispose();
        _backend = _backendFactory(mode, Cwd);
        _backend.Attach(this);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SendAsync(string line, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        History.Add(line);
        await _backend.RunAsync(line, this, ct);
    }

    public void WriteOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate)
        {
            if (_buffer.Length > MaxBufferChars)
                _buffer.Remove(0, _buffer.Length - MaxBufferChars + text.Length);
            _buffer.Append(text);
        }
        Output?.Invoke(this, text);
    }

    public void WriteLine(string text = "") => WriteOutput(text + "\n");

    public string GetBuffer()
    {
        lock (_gate) return _buffer.ToString();
    }

    public void Clear()
    {
        lock (_gate) _buffer.Clear();
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _backend.Dispose();
    }
}

/// <summary>管理多个独立控制台会话。</summary>
public sealed class ConsoleSessionManager : IDisposable
{
    private readonly Dictionary<string, ConsoleSession> _sessions = new(StringComparer.Ordinal);
    private readonly Func<SyntaxMode, string, ICommandBackend> _backendFactory;
    private readonly CommandHistory _sharedHistory;
    private int _counter;

    public ConsoleSessionManager(Func<SyntaxMode, string, ICommandBackend> backendFactory, CommandHistory? sharedHistory = null)
    {
        _backendFactory = backendFactory;
        _sharedHistory = sharedHistory ?? new CommandHistory(false);
    }

    public IReadOnlyCollection<ConsoleSession> Sessions => _sessions.Values;
    public CommandHistory SharedHistory => _sharedHistory;

    public ConsoleSession Create(string cwd, SyntaxMode syntax = SyntaxMode.Cmd, string? title = null)
    {
        var id = (++_counter).ToString();
        var session = new ConsoleSession(id, title ?? $"会话 {id}", cwd, syntax, _backendFactory, _sharedHistory);
        _sessions[id] = session;
        return session;
    }

    public ConsoleSession? Get(string id) => _sessions.GetValueOrDefault(id);

    public bool Close(string id)
    {
        if (!_sessions.Remove(id, out var session)) return false;
        session.Dispose();
        return true;
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values) session.Dispose();
        _sessions.Clear();
    }
}
