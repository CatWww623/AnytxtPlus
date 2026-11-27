using System.Text;
using System.Text.RegularExpressions;

namespace AnytxtPlus.Core;

// 仅构造匹配所必需的条件。未知语法放弃预筛选，完整正则仍由 .NET 执行。
internal sealed class RegexPrefilter(string pattern, Func<string, string?> literalFilter)
{
    private int position;
    private bool unsupported;
    private int depth;
    public static string? Build(string pattern, Func<string, string?> literalFilter)
    {
        var parser = new RegexPrefilter(pattern, literalFilter);
        var result = parser.Expression();
        return parser.unsupported || parser.position != pattern.Length || result?.Length > 16000 ? null : result;
    }
    private static string? And(string? a, string? b) => a == null ? b : b == null ? a : "(" + a + ") AND (" + b + ")";
    private static string? Or(string? a, string? b) => a == null || b == null ? null : "(" + a + ") OR (" + b + ")";
    private string? Literal(string text)
    {
        // 正则忽略大小写存在特殊 Unicode 等价字符；在这些字母处断开，防止过滤漏命中。
        var parts = Regex.Split(text, "[iIkKsS\\u0130\\u0131\\u017f\\u212a]");
        string? result = null;
        foreach (var part in parts)
        {
            if (part.Length > 0)
                result = And(result, literalFilter(part));
        }
        return result;
    }
    private string? Expression()
    {
        if (++depth > 64)
        {
            unsupported = true;
            position = pattern.Length;
            return null;
        }
        var result = Sequence();
        while (position < pattern.Length && pattern[position] == '|')
        {
            position++;
            result = Or(result, Sequence());
        }
        depth--;
        return result;
    }
    private string? Sequence()
    {
        string? result = null;
        var run = new StringBuilder();
        void Flush()
        {
            if (run.Length == 0)
                return;
            result = And(result, Literal(run.ToString()));
            run.Clear();
        }
        while (position < pattern.Length && pattern[position] is not ('|' or ')'))
        {
            var ch = pattern[position++];
            string? atom = null;
            string? literal = null;
            if (ch == '(')
            {
                Flush();
                if (position < pattern.Length && pattern[position] == '?')
                {
                    if (position + 1 < pattern.Length && pattern[position + 1] == ':')
                        position += 2;
                    else
                    {
                        unsupported = true;
                        position = pattern.Length;
                        return null;
                    }
                }
                atom = Expression();
                if (position >= pattern.Length || pattern[position++] != ')')
                    unsupported = true;
            }
            else if (ch == '[')
            {
                Flush();
                var nesting = 1;
                var first = true;
                while (position < pattern.Length && nesting > 0)
                {
                    var item = pattern[position++];
                    if (item == '\\')
                    {
                        position++;
                        first = false;
                        continue;
                    }
                    if (first && item == '^')
                        continue;
                    if (first && item == ']')
                    {
                        first = false;
                        continue;
                    }
                    if (item == '[')
                        nesting++;
                    if (item == ']')
                        nesting--;
                    first = false;
                }
                if (nesting != 0)
                    unsupported = true;
            }
            else if (ch == '\\')
            {
                if (position >= pattern.Length)
                {
                    unsupported = true;
                    break;
                }
                var escaped = pattern[position++];
                if (escaped is 'n' or 'r' or 't' or 'f' or 'v')
                    literal = escaped switch
                    {
                        'n' => "\n",
                        'r' => "\r",
                        't' => "\t",
                        'f' => "\f",
                        _ => "\v"
                    };
                else if (!char.IsLetterOrDigit(escaped))
                    literal = escaped.ToString();
                else if (escaped is 'p' or 'P' or 'k' or 'x' or 'u' or 'c' || char.IsDigit(escaped))
                {
                    // 转义长度和反向引用存在多种规则，整式退回精确扫描。
                    unsupported = true;
                    position = pattern.Length;
                    return null;
                }
            }
            else if (ch is not ('.' or '^' or '$'))
                literal = ch.ToString();
            var quantified = false;
            var required = true;
            if (position < pattern.Length)
            {
                if (pattern[position] is '*' or '?' or '+')
                {
                    quantified = true;
                    required = pattern[position++] == '+';
                }
                else if (pattern[position] == '{')
                {
                    var match = Regex.Match(pattern[position..], @"^\{(?<min>\d+)(?:,\d*)?\}", RegexOptions.CultureInvariant);
                    if (match.Success)
                    {
                        quantified = true;
                        required = match.Groups["min"].Value.Any(c => c != '0');
                        position += match.Length;
                    }
                }
                if (quantified && position < pattern.Length && pattern[position] == '?')
                    position++;
            }
            if (quantified)
            {
                Flush();
                if (required)
                    result = And(result, literal != null ? Literal(literal) : atom);
            }
            else if (literal != null)
                run.Append(literal);
            else
            {
                Flush();
                result = And(result, atom);
            }
        }
        Flush();
        return result;
    }
}
