using System.Text;
using Agate.Cmd;

if (args.Contains("--selftest"))
{
    await SelfTest.RunAsync();
    return;
}

var historyFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agate_cmd_history");
var history = new CommandHistory(true, () => File.Exists(historyFile) ? File.ReadAllText(historyFile) : null,
    text => File.WriteAllText(historyFile, text));

using var manager = new ConsoleSessionManager(DefaultBackendFactory.Create, history);
var current = manager.Create(Directory.GetCurrentDirectory(), SyntaxMode.Cmd);

Console.WriteLine("Agate 控制台多实例宿主。输入 :help 查看会话控制命令。");
PrintPrompt(current);

while (true)
{
    var line = Console.ReadLine();
    if (line is null) break;

    if (line.StartsWith(':'))
    {
        var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var op = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        switch (op)
        {
            case ":quit":
            case ":exit":
                return;

            case ":help":
                Console.WriteLine("""
                    :new [cmd|bash]      新建会话
                    :switch <id>         切换会话
                    :close [id]          关闭会话（默认当前）
                    :list                列出所有会话
                    :syntax cmd|bash     切换当前会话语法
                    :history             显示命令历史
                    :persist on|off      命令历史是否持久化
                    :clear               清屏
                    :quit                退出宿主
                    """);
                break;

            case ":new":
                var mode = arg.Equals("bash", StringComparison.OrdinalIgnoreCase) ? SyntaxMode.Bash : SyntaxMode.Cmd;
                current = manager.Create(current.Cwd, mode);
                Console.WriteLine($"已新建 {current.Title}（{mode}），cwd={current.Cwd}");
                break;

            case ":switch":
                var target = manager.Get(arg);
                if (target is null) Console.WriteLine($"没有会话 {arg}");
                else current = target;
                break;

            case ":close":
                var id = arg.Length == 0 ? current.Id : arg;
                if (manager.Close(id))
                {
                    Console.WriteLine($"已关闭会话 {id}");
                    if (current.Id == id) current = manager.Sessions.FirstOrDefault() ?? manager.Create(Directory.GetCurrentDirectory());
                }
                else Console.WriteLine($"没有会话 {id}");
                break;

            case ":list":
                foreach (var s in manager.Sessions)
                    Console.WriteLine($"  [{s.Id}] {s.Title} · {s.Syntax} · {s.Cwd} · alive={s.IsAlive}");
                break;

            case ":syntax":
                var newMode = arg.Equals("bash", StringComparison.OrdinalIgnoreCase) ? SyntaxMode.Bash : SyntaxMode.Cmd;
                current.SetSyntax(newMode);
                Console.WriteLine($"已切换到 {newMode}，cwd 保持不变：{current.Cwd}");
                break;

            case ":history":
                for (var i = 0; i < history.Items.Count; i++)
                    Console.WriteLine($"  {i + 1,3}  {history.Items[i]}");
                break;

            case ":persist":
                history.SetPersist(arg.Equals("on", StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"命令历史持久化：{(history.PersistEnabled ? "开" : "关")}");
                break;

            case ":clear":
                current.Clear();
                break;

            default:
                Console.WriteLine($"未知控制命令：{op}。输入 :help 查看。");
                break;
        }
    }
    else
    {
        current.Output += OnSessionOutput;
        try { await current.SendAsync(line); }
        catch (Exception ex) { Console.WriteLine($"执行出错：{ex.Message}"); }
        finally { current.Output -= OnSessionOutput; }
    }

    PrintPrompt(current);
}

void OnSessionOutput(object? sender, string text) => Console.Write(text);

static void PrintPrompt(ConsoleSession session)
    => Console.Write($"[{session.Id}:{session.Syntax.ToString().ToLowerInvariant()}] {session.Cwd}> ");

// ---------------------------------------------------------------- 自检

internal static class SelfTest
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "agate_cmd_selftest_" + DateTime.Now.Ticks);
        Directory.CreateDirectory(root);
        var history = new CommandHistory(false);

        try
        {
            using var manager = new ConsoleSessionManager(DefaultBackendFactory.Create, history);
            var s1 = manager.Create(root);
            var s2 = manager.Create(root);
            var outputs = new Dictionary<string, StringBuilder>();
            s1.Output += (_, t) => Append(outputs, s1.Id, t);
            s2.Output += (_, t) => Append(outputs, s2.Id, t);

            await s1.SendAsync("md sub");
            await s1.SendAsync("cd sub");
            await s1.SendAsync("echo hello-from-cmd > note.txt");
            await s1.SendAsync("type note.txt");
            Check("echo/type", outputs[s1.Id].ToString().Contains("hello-from-cmd"));
            Check("s1 cwd changed", s1.Cwd == Path.Combine(root, "sub"));

            await s2.SendAsync("echo other-session");
            Check("s2 cwd isolated", s2.Cwd == root);
            Check("s2 output isolated", !outputs[s2.Id].ToString().Contains("hello-from-cmd"));

            await s1.SendAsync("cd .. && dir /b");
            Check("&& chain + dir /b", outputs[s1.Id].ToString().Contains("sub"));

            await s1.SendAsync("dir /b | findstr sub");
            Check("pipe + findstr", outputs[s1.Id].ToString().Contains("sub"));

            await s1.SendAsync("set AGATE_TEST=42");
            await s1.SendAsync("echo %AGATE_TEST%");
            Check("env var expansion", outputs[s1.Id].ToString().Contains("42"));

            await s1.SendAsync("copy sub\\note.txt copy.txt");
            Check("copy", File.Exists(Path.Combine(root, "copy.txt")));

            await s1.SendAsync("ren copy.txt renamed.txt");
            Check("ren", File.Exists(Path.Combine(root, "renamed.txt")));

            await s1.SendAsync("tree");
            Check("tree", outputs[s1.Id].ToString().Contains("└───"));

            await s1.SendAsync("del renamed.txt");
            Check("del", !File.Exists(Path.Combine(root, "renamed.txt")));

            var cwdBefore = s1.Cwd;
            var bufferBefore = s1.GetBuffer().Length;
            s1.SetSyntax(SyntaxMode.Bash);
            Check("syntax switched to bash", s1.Syntax == SyntaxMode.Bash);
            Check("cwd preserved across syntax switch", s1.Cwd == cwdBefore);
            Check("buffer preserved across syntax switch", s1.GetBuffer().Length == bufferBefore);
            s1.SetSyntax(SyntaxMode.Cmd);
            Check("syntax switched back", s1.Syntax == SyntaxMode.Cmd);

            await s1.SendAsync("rd /s sub");
            Check("rd /s", !Directory.Exists(Path.Combine(root, "sub")));

            Check("history recorded", history.Items.Count >= 12);
            Check("close session", manager.Close(s2.Id) && manager.Sessions.Count == 1);

            Console.WriteLine("SELFTEST ALL PASS");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void Append(Dictionary<string, StringBuilder> map, string id, string text)
    {
        if (!map.TryGetValue(id, out var sb)) map[id] = sb = new StringBuilder();
        sb.Append(text);
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}");
        if (!ok) throw new InvalidOperationException("selftest failed: " + name);
    }
}
