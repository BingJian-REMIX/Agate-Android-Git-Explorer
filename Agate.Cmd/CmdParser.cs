using System.Text;

namespace Agate.Cmd;

public enum ChainKind
{
    /// <summary>单条命令。</summary>
    None,
    /// <summary>&amp;&amp;：前一条成功（退出码 0）才执行下一条。</summary>
    And,
    /// <summary>&amp;：无论前一条结果如何都执行下一条。</summary>
    Then
}

public sealed record CmdStage(string Program, IReadOnlyList<string> Arguments);

public sealed record CmdPipeline(
    IReadOnlyList<CmdStage> Stages,
    string? RedirectTarget,
    bool AppendRedirect,
    ChainKind Chain);

/// <summary>
/// Windows cmd 词法解析：引号、%VAR%、^ 转义、| 管道、&amp;&amp; / &amp; 链、&gt; / &gt;&gt; 重定向。
/// 只做命令层解析，不碰文件系统。
/// </summary>
public static class CmdParser
{
    public static string ExpandVars(string line, IReadOnlyDictionary<string, string>? env)
    {
        if (env is null || env.Count == 0 || !line.Contains('%')) return line;

        var sb = new StringBuilder();
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == '%')
            {
                var end = line.IndexOf('%', i + 1);
                if (end > i + 1)
                {
                    var name = line[(i + 1)..end];
                    if (env.TryGetValue(name, out var value))
                    {
                        sb.Append(value);
                        i = end + 1;
                        continue;
                    }
                }
            }
            sb.Append(line[i++]);
        }
        return sb.ToString();
    }

    /// <summary>把一行拆成多条链式命令；每条命令带自己的 ChainKind（相对前一条）。</summary>
    public static List<CmdPipeline> ParseLine(string line, IReadOnlyDictionary<string, string>? env = null)
    {
        var expanded = ExpandVars(line, env);
        var result = new List<CmdPipeline>();
        var chain = ChainKind.None;

        var i = 0;
        while (i < expanded.Length)
        {
            var (segment, nextChain, nextIndex) = ReadChainSegment(expanded, i);
            if (!string.IsNullOrWhiteSpace(segment))
                result.Add(ParsePipeline(segment, chain));

            chain = nextChain;
            i = nextIndex;
        }

        return result;
    }

    /// <summary>解析单条管道（不含 &amp;&amp; / &amp;）。</summary>
    public static CmdPipeline ParsePipeline(string segment)
    {
        var stages = new List<CmdStage>();
        string? redirect = null;
        var append = false;

        foreach (var raw in SplitOutsideQuotes(segment, '|'))
        {
            var text = raw.Trim();
            if (text.Length == 0) continue;

            var (clean, target, isAppend) = ExtractRedirect(text);
            if (target is not null)
            {
                redirect = target;
                append = isAppend;
            }
            if (clean.Length == 0) continue;

            var tokens = Tokenize(clean);
            if (tokens.Count == 0) continue;
            stages.Add(new CmdStage(tokens[0], tokens.Skip(1).ToList()));
        }

        return new CmdPipeline(stages, redirect, append, ChainKind.None);
    }

    private static CmdPipeline ParsePipeline(string segment, ChainKind chain)
    {
        var p = ParsePipeline(segment);
        return p with { Chain = chain };
    }

    /// <summary>读到引号外、未转义的 &amp;&amp; 或 &amp; 为止。</summary>
    private static (string Segment, ChainKind Next, int NextIndex) ReadChainSegment(string line, int start)
    {
        var quoted = false;
        var sb = new StringBuilder();

        for (var i = start; i < line.Length;)
        {
            if (line[i] == '^' && i + 1 < line.Length)
            {
                sb.Append(line[i]).Append(line[i + 1]);
                i += 2;
                continue;
            }
            if (line[i] == '"')
            {
                quoted = !quoted;
                sb.Append(line[i++]);
                continue;
            }
            if (!quoted && line[i] == '&')
            {
                if (i + 1 < line.Length && line[i + 1] == '&')
                    return (sb.ToString(), ChainKind.And, i + 2);
                return (sb.ToString(), ChainKind.Then, i + 1);
            }
            sb.Append(line[i++]);
        }

        return (sb.ToString(), ChainKind.None, line.Length);
    }

    private static List<string> SplitOutsideQuotes(string text, char separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var sb = new StringBuilder();

        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '^' && i + 1 < text.Length)
            {
                sb.Append(text[i + 1]);
                i += 2;
                continue;
            }
            if (text[i] == '"')
            {
                quoted = !quoted;
                i++;
                continue;
            }
            if (!quoted && text[i] == separator)
            {
                parts.Add(sb.ToString());
                sb.Clear();
                i++;
                continue;
            }
            sb.Append(text[i++]);
        }
        parts.Add(sb.ToString());
        return parts;
    }

    private static (string Clean, string? Target, bool Append) ExtractRedirect(string text)
    {
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') { quoted = !quoted; continue; }
            if (quoted || text[i] != '>') continue;

            var append = i + 1 < text.Length && text[i + 1] == '>';
            var tail = text[(i + (append ? 2 : 1))..].Trim();
            var tokens = Tokenize(tail);
            var target = tokens.Count > 0 ? tokens[0] : null;
            return (text[..i].TrimEnd(), target, append);
        }
        return (text, null, false);
    }

    /// <summary>按 cmd 规则分词：双引号包裹空白，^ 转义下一个字符。</summary>
    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var hasToken = false;

        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '^' && i + 1 < text.Length)
            {
                sb.Append(text[i + 1]);
                hasToken = true;
                i += 2;
                continue;
            }
            if (text[i] == '"')
            {
                quoted = !quoted;
                hasToken = true;
                i++;
                continue;
            }
            if (!quoted && (text[i] == ' ' || text[i] == '\t'))
            {
                if (hasToken) { tokens.Add(sb.ToString()); sb.Clear(); hasToken = false; }
                i++;
                continue;
            }
            sb.Append(text[i++]);
            hasToken = true;
        }
        if (hasToken) tokens.Add(sb.ToString());
        return tokens;
    }
}
