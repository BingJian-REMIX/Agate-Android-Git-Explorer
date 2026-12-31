using System.Text;

namespace Agate.Cmd;

/// <summary>会话主动退出信号。</summary>
public sealed class SessionExitException : Exception
{
    public SessionExitException(int code = 0) => ExitCode = code;
    public int ExitCode { get; }
}

/// <summary>
/// Windows cmd 语法后端：内建命令直接用 .NET 执行，复用与 MAUI 解耦的纯文件 API。
/// 输出通过 ConsoleSession.WriteOutput 流式推送，切换语法时后端可整体替换。
/// </summary>
public sealed class CmdBackend : ICommandBackend
{
    /// <summary>用于 Tab 补全的内建命令名。</summary>
    public static readonly string[] BuiltinCommands =
    [
        "dir", "cd", "md", "mkdir", "rd", "rmdir", "copy", "xcopy", "move",
        "ren", "rename", "del", "erase", "type", "cat", "tree", "findstr",
        "grep", "set", "echo", "cls", "clear", "title", "ver", "whoami",
        "pwd", "help", "exit"
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _env = new(StringComparer.OrdinalIgnoreCase);
    private bool _alive = true;

    public CmdBackend(string initialCwd)
    {
        _env["CD"] = initialCwd;
        _env["CWD"] = initialCwd;
        _env["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _env["TEMP"] = Path.GetTempPath();
        _env["TMP"] = Path.GetTempPath();
        _env["USERNAME"] = Environment.UserName;
        _env["OS"] = "Windows_NT";
        _env["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    }

    public SyntaxMode Syntax => SyntaxMode.Cmd;
    public bool IsAlive => _alive;
    public IReadOnlyDictionary<string, string> Variables => _env;

    public async Task RunAsync(string line, ConsoleSession session, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            sync_env(session);
            foreach (var pipeline in CmdParser.ParseLine(line, _env))
            {
                ct.ThrowIfCancellationRequested();
                if (pipeline.Chain == ChainKind.And && _lastExitCode != 0) continue;

                var output = await RunPipelineAsync(pipeline, session, ct);
                if (pipeline.RedirectTarget is not null)
                {
                    var target = Resolve(session.Cwd, pipeline.RedirectTarget);
                    var dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (pipeline.AppendRedirect) await File.AppendAllTextAsync(target, output, ct);
                    else await File.WriteAllTextAsync(target, output, ct);
                }
                else if (output.Length > 0)
                {
                    session.WriteOutput(output);
                }
            }
        }
        catch (SessionExitException)
        {
            _alive = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int _lastExitCode;

    private void sync_env(ConsoleSession session)
    {
        _env["CD"] = session.Cwd;
        _env["CWD"] = session.Cwd;
    }

    private async Task<string> RunPipelineAsync(CmdPipeline pipeline, ConsoleSession session, CancellationToken ct)
    {
        string stdin = string.Empty;
        var output = string.Empty;

        for (var i = 0; i < pipeline.Stages.Count; i++)
        {
            var stage = pipeline.Stages[i];
            var isLast = i == pipeline.Stages.Count - 1;
            ( _lastExitCode, output ) = await ExecuteStageAsync(stage, stdin, session, ct);
            stdin = output;
            if (!isLast && _lastExitCode != 0) break;
        }

        return output;
    }

    private Task<(int, string)> ExecuteStageAsync(
        CmdStage stage, string stdin, ConsoleSession session, CancellationToken ct)
    {
        var cmd = stage.Program.ToLowerInvariant();
        var args = stage.Arguments;
        var cwd = session.Cwd;

        return Task.FromResult(cmd switch
        {
            "echo" => CmdEcho(args),
            "cd" or "chdir" => CmdCd(args, session),
            "dir" or "ls" => CmdDir(args, cwd),
            "md" or "mkdir" => CmdMd(args, cwd),
            "rd" or "rmdir" => CmdRd(args, cwd),
            "copy" or "xcopy" => CmdCopy(args, cwd),
            "move" => CmdMove(args, cwd),
            "ren" or "rename" => CmdRen(args, cwd),
            "del" or "erase" => CmdDel(args, cwd),
            "type" or "cat" => CmdType(args, cwd),
            "tree" => CmdTree(args, cwd),
            "findstr" or "grep" => CmdFindStr(args, stdin, cwd),
            "set" => CmdSet(args),
            "cls" or "clear" => Clr(session),
            "title" => CmdTitle(args, session),
            "ver" => (0, "Agate Console [版本 0.8.0]\n"),
            "whoami" => (0, Environment.UserName + "\n"),
            "pwd" => (0, cwd + "\n"),
            "help" or "?" => (0, HelpText),
            "exit" => throw new SessionExitException(),
            _ => (1, $"'{stage.Program}' 不是内部或外部命令，也不是可运行的程序或批处理文件。\n" +
                      "输入 help 查看可用命令；切换到 bash 模式可使用 Termux / Shizuku 命令。\n")
        });
    }

    private static (int, string) Clr(ConsoleSession session)
    {
        session.Clear();
        return (0, string.Empty);
    }

    private static (int, string) CmdEcho(IReadOnlyList<string> args)
        => (0, string.Join(' ', args) + "\n");

    private static (int, string) CmdCd(IReadOnlyList<string> args, ConsoleSession session)
    {
        var target = args.Count == 0
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Resolve(session.Cwd, args[0]);

        if (!Directory.Exists(target)) return (1, $"系统找不到指定的路径：{args[0]}\n");
        session.Cwd = Path.GetFullPath(target);
        return (0, string.Empty);
    }

    private static (int, string) CmdDir(IReadOnlyList<string> args, string cwd)
    {
        var bare = false;
        var recursive = false;
        var showAll = false;
        string? pathArg = null;

        foreach (var arg in args)
        {
            var a = arg.ToLowerInvariant();
            if (a.StartsWith('/') || a.StartsWith('-'))
            {
                bare |= a.Contains('b');
                recursive |= a.Contains('s');
                showAll |= a.Contains('a');
            }
            else pathArg ??= arg;
        }

        var target = pathArg is null ? cwd : Resolve(cwd, pathArg);
        if (File.Exists(target))
        {
            var f = new FileInfo(target);
            return (0, bare ? f.FullName + "\n" : $"{f.LastWriteTime:yyyy/MM/dd  HH:mm}  {f.Length,14:N0}  {f.Name}\n");
        }
        if (!Directory.Exists(target)) return (1, $"找不到路径：{pathArg}\n");

        var sb = new StringBuilder();
        var files = 0;
        long bytes = 0;
        var headerWritten = false;

        if (bare)
        {
            foreach (var dir in Enumerate(target, recursive, showAll))
            {
                foreach (var d in SafeDirs(dir, showAll))
                    sb.AppendLine(recursive ? d : Path.GetFileName(d));
                foreach (var f in SafeFiles(dir, showAll))
                    sb.AppendLine(recursive ? f : Path.GetFileName(f));
            }
            return (0, sb.ToString());
        }

        foreach (var dir in Enumerate(target, recursive, showAll))
        {
            if (!headerWritten)
            {
                sb.AppendLine($" {dir} 的目录\n");
                headerWritten = true;
            }

            foreach (var d in SafeDirs(dir, showAll))
            {
                if (recursive && d.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && d.Length > dir.Length)
                    continue;   // 子目录内容由枚举自身输出
                var info = new DirectoryInfo(d);
                sb.AppendLine($"{info.LastWriteTime:yyyy/MM/dd  HH:mm}    <DIR>          {info.Name}");
            }
            foreach (var f in SafeFiles(dir, showAll))
            {
                var info = new FileInfo(f);
                sb.AppendLine($"{info.LastWriteTime:yyyy/MM/dd  HH:mm}  {info.Length,14:N0}  {info.Name}");
                files++;
                bytes += info.Length;
            }
            if (recursive) sb.AppendLine();
        }

        sb.AppendLine($"               {files} 个文件  {bytes:N0} 字节");
        return (0, "\n" + sb.ToString());
    }

    private static (int, string) CmdMd(IReadOnlyList<string> args, string cwd)
    {
        if (args.Count == 0) return (1, "命令语法不正确。\n");
        foreach (var arg in args)
        {
            try { Directory.CreateDirectory(Resolve(cwd, arg)); }
            catch (Exception ex) { return (1, ex.Message + "\n"); }
        }
        return (0, string.Empty);
    }

    private static (int, string) CmdRd(IReadOnlyList<string> args, string cwd)
    {
        var recursive = false;
        var targets = new List<string>();
        foreach (var arg in args)
        {
            if (arg.StartsWith('/') && arg[1..].Contains('s', StringComparison.OrdinalIgnoreCase)) recursive = true;
            else targets.Add(arg);
        }
        if (targets.Count == 0) return (1, "命令语法不正确。\n");

        foreach (var arg in targets)
        {
            var path = Resolve(cwd, arg);
            if (!Directory.Exists(path)) return (1, $"系统找不到指定的路径：{arg}\n");
            try
            {
                if (!recursive && Directory.EnumerateFileSystemEntries(path).Any())
                    return (1, $"目录不是空的：{arg}\n");
                Directory.Delete(path, recursive);
            }
            catch (Exception ex) { return (1, ex.Message + "\n"); }
        }
        return (0, string.Empty);
    }

    private static (int, string) CmdCopy(IReadOnlyList<string> args, string cwd)
    {
        var positional = args.Where(a => !a.StartsWith('/') && !a.StartsWith('-')).ToList();
        if (positional.Count < 2) return (1, "命令语法不正确。用法：copy [/y] 源文件 目标\n");

        var src = Resolve(cwd, positional[0]);
        var dst = Resolve(cwd, positional[1]);
        try
        {
            if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
            if (File.Exists(src))
            {
                var dir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(src, dst, overwrite: true);
            }
            else if (Directory.Exists(src)) CopyTree(src, dst);
            else return (1, $"找不到文件：{positional[0]}\n");
            return (0, "已复制 1 个文件。\n");
        }
        catch (Exception ex) { return (1, ex.Message + "\n"); }
    }

    private static (int, string) CmdMove(IReadOnlyList<string> args, string cwd)
    {
        var positional = args.Where(a => !a.StartsWith('/') && !a.StartsWith('-')).ToList();
        if (positional.Count < 2) return (1, "命令语法不正确。用法：move 源 目标\n");

        var src = Resolve(cwd, positional[0]);
        var dst = Resolve(cwd, positional[1]);
        try
        {
            if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
            var dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            else if (Directory.Exists(src)) Directory.Move(src, dst);
            else return (1, $"找不到文件：{positional[0]}\n");
            return (0, "已移动 1 个文件。\n");
        }
        catch (Exception ex) { return (1, ex.Message + "\n"); }
    }

    private static (int, string) CmdRen(IReadOnlyList<string> args, string cwd)
    {
        if (args.Count < 2) return (1, "命令语法不正确。用法：ren 原文件名 新文件名\n");
        var src = Resolve(cwd, args[0]);
        var dst = Resolve(Path.GetDirectoryName(src) ?? cwd, args[1]);
        try
        {
            if (Directory.Exists(src)) Directory.Move(src, dst);
            else if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            else return (1, $"找不到文件：{args[0]}\n");
            return (0, string.Empty);
        }
        catch (Exception ex) { return (1, ex.Message + "\n"); }
    }

    private static (int, string) CmdDel(IReadOnlyList<string> args, string cwd)
    {
        var recursive = false;
        var targets = new List<string>();
        foreach (var arg in args)
        {
            var a = arg.ToLowerInvariant();
            if (a.StartsWith('/') || a.StartsWith('-')) recursive |= a.Contains('s');
            else targets.Add(arg);
        }
        if (targets.Count == 0) return (1, "命令语法不正确。\n");

        var count = 0;
        foreach (var arg in targets)
        {
            var path = Resolve(cwd, arg);
            try
            {
                if (File.Exists(path)) { File.Delete(path); count++; }
                else if (Directory.Exists(path)) { Directory.Delete(path, recursive); count++; }
                else return (1, $"找不到文件：{arg}\n");
            }
            catch (Exception ex) { return (1, ex.Message + "\n"); }
        }
        return (0, $"已删除 {count} 个项目。\n");
    }

    private static (int, string) CmdType(IReadOnlyList<string> args, string cwd)
    {
        if (args.Count == 0) return (1, "命令语法不正确。\n");
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            var path = Resolve(cwd, arg);
            if (!File.Exists(path)) return (1, $"找不到文件：{arg}\n");
            sb.Append(File.ReadAllText(path));
        }
        return (0, sb.ToString());
    }

    private static (int, string) CmdTree(IReadOnlyList<string> args, string cwd)
    {
        var target = args.Count > 0 && !args[0].StartsWith('/') ? Resolve(cwd, args[0]) : cwd;
        if (!Directory.Exists(target)) return (1, $"找不到路径：{target}\n");

        var sb = new StringBuilder();
        sb.AppendLine(Path.GetFileName(target.TrimEnd('/')));
        Walk(target, string.Empty, sb, 0);
        return (0, sb.ToString());
    }

    private static void Walk(string dir, string prefix, StringBuilder sb, int depth)
    {
        if (depth > 12) return;
        var entries = SafeDirs(dir, false).Select(d => (Dir: true, Path: d))
            .Concat(SafeFiles(dir, false).Select(f => (Dir: false, Path: f)))
            .OrderBy(e => e.Dir ? 0 : 1)
            .ThenBy(e => Path.GetFileName(e.Path), StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < entries.Count; i++)
        {
            var last = i == entries.Count - 1;
            sb.AppendLine(prefix + (last ? "└───" : "├───") + Path.GetFileName(entries[i].Path));
            if (entries[i].Dir)
                Walk(entries[i].Path, prefix + (last ? "    " : "│   "), sb, depth + 1);
        }
    }

    private static (int, string) CmdFindStr(IReadOnlyList<string> args, string stdin, string cwd)
    {
        var pattern = args.FirstOrDefault(a => !a.StartsWith('/') && !a.StartsWith('-'));
        if (string.IsNullOrEmpty(pattern)) return (1, "用法：findstr 关键字 [文件...]\n");

        var files = args.Where(a => !a.StartsWith('/') && !a.StartsWith('-')).Skip(1).ToList();
        IEnumerable<string> lines;
        if (files.Count == 0)
            lines = stdin.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        else
            lines = files.SelectMany(f => File.Exists(Resolve(cwd, f))
                ? File.ReadLines(Resolve(cwd, f))
                : Array.Empty<string>());

        var sb = new StringBuilder();
        foreach (var line in lines)
            if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase)) sb.AppendLine(line);
        return (0, sb.ToString());
    }

    private (int, string) CmdSet(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return (0, string.Join('\n', _env.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")) + "\n");
        var text = string.Join(' ', args);
        var eq = text.IndexOf('=');
        if (eq <= 0) return (1, "语法不正确。\n");
        _env[text[..eq].Trim()] = eq + 1 < text.Length ? text[(eq + 1)..].Trim() : string.Empty;
        return (0, string.Empty);
    }

    private static (int, string) CmdTitle(IReadOnlyList<string> args, ConsoleSession session)
    {
        if (args.Count > 0) session.Title = string.Join(' ', args);
        return (0, string.Empty);
    }

    // ---------------------------------------------------------------- 路径与枚举

    /// <summary>cmd 路径解析：\ → /，盘符前缀忽略，支持 . 和 ..，不接受越过根的 ..。</summary>
    public static string Resolve(string cwd, string input)
    {
        var clean = input.Trim();
        if (OperatingSystem.IsWindows())
            return Path.GetFullPath(Path.Combine(cwd, clean.Replace('/', '\\')));

        var posix = clean.Replace('\\', '/');
        if (posix.Length >= 2 && char.IsLetter(posix[0]) && posix[1] == ':')
            posix = posix[2..];
        if (posix.Length == 0) return Path.GetFullPath(cwd);

        var combined = posix.StartsWith('/') ? posix : cwd.TrimEnd('/') + "/" + posix;
        var stack = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        return "/" + string.Join('/', stack);
    }

    private static IEnumerable<string> Enumerate(string root, bool recursive, bool showAll)
    {
        yield return root;
        if (!recursive) yield break;

        foreach (var dir in SafeDirs(root, showAll))
        {
            foreach (var sub in Enumerate(dir, true, showAll)) yield return sub;
        }
    }

    private static List<string> SafeDirs(string dir, bool showAll)
    {
        try
        {
            return Directory.EnumerateDirectories(dir)
                .Where(d => showAll || !Path.GetFileName(d).StartsWith('.'))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static List<string> SafeFiles(string dir, bool showAll)
    {
        try
        {
            return Directory.EnumerateFiles(dir)
                .Where(f => showAll || !Path.GetFileName(f).StartsWith('.'))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.EnumerateDirectories(src))
            CopyTree(dir, Path.Combine(dst, Path.GetFileName(dir)));
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
    }

    private const string HelpText = """
        Agate 控制台内建命令（Windows cmd 语法）：

          dir [/b] [/s] [/a] [路径]   列出目录
          cd [路径]                   切换当前目录
          md <目录>                   创建目录
          rd [/s] <目录>              删除目录
          copy [/y] <源> <目标>       复制文件或目录
          move <源> <目标>            移动文件或目录
          ren <原名> <新名>           重命名
          del [/s] <文件>             删除文件
          type <文件>                 显示文件内容
          tree [路径]                 树形列出目录
          findstr <关键字> [文件...]  查找文本
          echo <文本>                 输出文本
          set [名称=值]               查看/设置环境变量
          cls                         清屏
          title <标题>                设置会话标签名
          help                        显示本帮助
          exit                        退出当前会话

        支持：%VAR%、引号、"|" 管道、">" / ">>" 重定向、"&&" / "&" 命令链。
        输入 :syntax bash 切换到 bash 模式（需 Termux / Shizuku PTY 后端）。
        """;

    public void Dispose() => _gate.Dispose();
}
