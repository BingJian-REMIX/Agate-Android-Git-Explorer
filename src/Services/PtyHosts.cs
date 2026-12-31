using System.Net;
using System.Net.Sockets;
using System.Text;
using Agate.Cmd;

namespace Agate.Services;

/// <summary>基于 Shizuku newProcess 的常驻 shell 后端：零额外安装，11+ 可读写 Android/data。</summary>
public sealed class ShizukuPtyHost : IPtyHost
{
    public string Name => "Shizuku shell";

    public string? UnavailableReason => ShellAccess.State() switch
    {
        ShellState.Ready => null,
        ShellState.NoPermission => "Shizuku 已安装但未授权 Agate，请在 Shizuku 中允许。",
        _ => "未检测到运行中的 Shizuku 服务。"
    };

    public string? Spawn(string cwd, out string error)
    {
        var id = ShellAccess.SpawnSession(cwd);
        if (id.StartsWith("ERR", StringComparison.OrdinalIgnoreCase))
        {
            error = id.Length > 4 ? id[4..].Trim() : "启动 shell 失败";
            return null;
        }
        error = string.Empty;
        return id;
    }

    public (bool Ok, string Error) Write(string id, string text) => ShellAccess.WriteSession(id, text);

    public (bool Alive, string Output) Read(string id) => ShellAccess.ReadSession(id);

    public void Close(string id) => ShellAccess.CloseSession(id);
}

/// <summary>
/// 基于 Termux 常驻桥（agate-pty-bridge.py）的 PTY 后端。
/// 端口 8099，每行一条请求，字段用 Base64 编码，避免空格与换行破坏协议。
/// </summary>
public sealed class TermuxPtyHost : IPtyHost
{
    public const int DefaultPort = 8099;
    public int Port { get; set; } = DefaultPort;

    public string Name => "Termux PTY";

    public string? UnavailableReason => IsReachable()
        ? null
        : "Termux 常驻桥未启动。在 Termux 中运行 agate-pty-bridge.py 后重试。";

    public string? Spawn(string cwd, out string error)
    {
        var reply = RoundTrip($"SPAWN {B64(cwd)}");
        if (reply.StartsWith("OK ", StringComparison.Ordinal))
        {
            error = string.Empty;
            return reply[3..];
        }
        error = reply.StartsWith("ERR ", StringComparison.Ordinal) ? UnB64(reply[4..]) : "启动 Termux 会话失败";
        return null;
    }

    public (bool Ok, string Error) Write(string id, string text)
    {
        var reply = RoundTrip($"WRITE {id} {B64(text)}");
        return reply == "OK" ? (true, string.Empty) : (false, reply.StartsWith("ERR ", StringComparison.Ordinal) ? UnB64(reply[4..]) : reply);
    }

    public (bool Alive, string Output) Read(string id)
    {
        var reply = RoundTrip($"READ {id}");
        if (reply.StartsWith("OK ", StringComparison.Ordinal))
        {
            var parts = reply[3..].Split(' ', 2);
            if (parts.Length == 2)
                return (parts[0] == "1", UnB64(parts[1]));
        }
        return (false, reply.StartsWith("ERR ", StringComparison.Ordinal) ? UnB64(reply[4..]) : string.Empty);
    }

    public void Close(string id) => RoundTrip($"CLOSE {id}");

    private bool IsReachable()
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.BeginConnect(IPAddress.Loopback, Port, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(250))) return false;
            client.EndConnect(connect);
            return true;
        }
        catch { return false; }
    }

    private string RoundTrip(string request)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.BeginConnect(IPAddress.Loopback, Port, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(1500))) return "ERR TIMEOUT";
            client.EndConnect(connect);

            using var stream = client.GetStream();
            stream.ReadTimeout = 3000;
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\n" };
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            writer.Write(request);
            writer.Write('\n');
            writer.Flush();
            return reader.ReadLine() ?? "ERR EMPTY";
        }
        catch (Exception ex)
        {
            return "ERR " + B64(ex.Message);
        }
    }

    private static string B64(string text)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string UnB64(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return text; }
    }
}
