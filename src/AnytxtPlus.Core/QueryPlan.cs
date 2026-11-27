using System.Text;
using System.Text.RegularExpressions;

namespace AnytxtPlus.Core;

public sealed class QueryPlan
{
    private readonly SearchRequest request;
    private readonly Regex? pattern;
    private readonly List<(string Text, bool Exclude)> terms = [];
    public string? Candidate { get; }
    public QueryPlan(SearchRequest request, int regexTimeoutMilliseconds = Settings.DefaultRegexTimeoutMilliseconds)
    {
        this.request = request;
        if (request.Query.Length > 8192)
        {
            throw new ArgumentException("查询不能超过 8192 个字符。");
        }
        if (request.Regex)
        {
            var options = RegexOptions.CultureInvariant | (request.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | (request.Multiline ? RegexOptions.Multiline | RegexOptions.Singleline : RegexOptions.None);
            pattern = new Regex(request.Query, options, TimeSpan.FromMilliseconds(regexTimeoutMilliseconds));
            Candidate = RegexPrefilter.Build(request.Query, CandidateFor);
            return;
        }
        if (request.Query.Count(c => c == '"') % 2 != 0)
        {
            throw new ArgumentException("短语的双引号需要成对出现。");
        }
        foreach (Match match in Regex.Matches(request.Query, "(?<minus>-?)(?:\"(?<phrase>[^\"]*)\"|(?<word>[^\\s\"]+))"))
        {
            var term = match.Groups["phrase"].Success ? match.Groups["phrase"].Value : match.Groups["word"].Value;
            if (term.Length > 0)
            {
                terms.Add((term, match.Groups["minus"].Value == "-"));
            }
        }
        if (terms.Count > 64)
        {
            throw new ArgumentException("查询最多包含 64 个条件。");
        }
        var positive = terms.Where(t => !t.Exclude).ToList();
        var candidates = positive.Select(t => CandidateFor(t.Text)).ToList();
        if (positive.Count > 0 && candidates.All(c => c != null))
        {
            Candidate = string.Join(request.Operator == "任一词" ? " OR " : " AND ", candidates.Select(c => "(" + c + ")"));
        }
    }
    private static string? CandidateFor(string text)
    {
        // 只预筛选能够证明与 OrdinalIgnoreCase 一致的字符，其他字符回退精确扫描。
        if (text.Any(c => !(c <= 127 || c >= '\u3400' && c <= '\u9fff')))
        {
            return null;
        }
        var all = Tokens(text).Where(t => text.Length == 1 ? t.StartsWith('u') : t.StartsWith('b')).ToArray();
        var tokens = all.Length <= 12 ? all : Enumerable.Range(0, 12).Select(i => all[i * (all.Length - 1) / 11]).ToArray();
        return tokens.Length == 0 ? null : string.Join(" AND ", tokens.Select(t => '"' + t + '"'));
    }
    public static IEnumerable<string> Tokens(string text)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var previous = -1;
        foreach (var rune in text.EnumerateRunes())
        {
            var current = Rune.ToUpperInvariant(rune).Value;
            unique.Add("u" + current.ToString("x"));
            if (previous >= 0)
            {
                unique.Add("b" + previous.ToString("x") + "z" + current.ToString("x"));
            }
            previous = current;
            if (unique.Count > 100000)
            {
                // 病态输入不允许无限扩大后台主机词表，空词表文档走精确扫描。
                return [];
            }
        }
        return unique;
    }
    public (bool Matched, int Start, int Length) Match(string text)
    {
        if (pattern != null)
        {
            var match = pattern.Match(text);
            return (match.Success, match.Index, match.Length);
        }
        var comparison = request.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var any = false;
        var first = int.MaxValue;
        var length = 0;
        foreach (var term in terms)
        {
            var index = text.IndexOf(term.Text, comparison);
            if (term.Exclude)
            {
                if (index >= 0)
                {
                    return (false, 0, 0);
                }
                continue;
            }
            if (index < 0 && request.Operator != "任一词")
            {
                return (false, 0, 0);
            }
            if (index >= 0)
            {
                any = true;
                if (index < first)
                {
                    first = index;
                    length = term.Text.Length;
                }
            }
        }
        var matched = any || terms.All(t => t.Exclude);
        return (matched, first == int.MaxValue ? 0 : first, length);
    }
    internal (bool Matched, int Start, int Length) MatchFragments(IReadOnlyList<Segment> segments)
    {
        var offset = 0;
        var first = int.MaxValue;
        var length = 0;
        var found = new HashSet<string>(StringComparer.Ordinal);
        var comparison = request.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var segment in segments)
        {
            if (pattern != null)
            {
                var match = pattern.Match(segment.Text);
                if (match.Success)
                {
                    return (true, offset + match.Index, match.Length);
                }
            }
            else
            {
                foreach (var term in terms)
                {
                    var at = segment.Text.IndexOf(term.Text, comparison);
                    if (at < 0)
                    {
                        continue;
                    }
                    if (term.Exclude)
                    {
                        return (false, 0, 0);
                    }
                    found.Add(term.Text);
                    if (offset + at < first)
                    {
                        first = offset + at;
                        length = term.Text.Length;
                    }
                }
            }
            offset += segment.Text.Length + 1;
        }
        var matched = pattern == null && (terms.All(t => t.Exclude || found.Contains(t.Text)) || request.Operator == "任一词" && found.Count > 0);
        return (matched, first == int.MaxValue ? 0 : first, length);
    }
    public List<(int Start, int Length)> Highlights(string text, CancellationToken token = default)
    {
        var ranges = new List<(int Start, int Length)>();
        if (pattern != null)
        {
            foreach (Match match in pattern.Matches(text))
            {
                token.ThrowIfCancellationRequested();
                if (match.Length > 0)
                {
                    ranges.Add((match.Index, match.Length));
                }
                if (ranges.Count >= 1000)
                {
                    break;
                }
            }
        }
        else
        {
            foreach (var term in terms.Where(t => !t.Exclude))
            {
                var start = 0;
                while (start < text.Length && ranges.Count < 1000)
                {
                    var index = text.IndexOf(term.Text, start, request.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                    if (index < 0)
                    {
                        break;
                    }
                    ranges.Add((index, term.Text.Length));
                    start = index + term.Text.Length;
                }
            }
        }
        return ranges.OrderBy(r => r.Start).ThenByDescending(r => r.Length).ToList();
    }
}
