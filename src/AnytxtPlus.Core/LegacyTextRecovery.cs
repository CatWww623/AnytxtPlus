using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace AnytxtPlus.Core;

internal static class LegacyTextRecovery
{
    // JIS X 0213 的两个平面各有 94 行、每行 94 列。空格位表示未定义，保留组合字符映射。
    private static readonly Lazy<string[][]> JisRows = new(() =>
    {
        using var reader = new StreamReader(typeof(LegacyTextRecovery).Assembly.GetManifestResourceStream("AnytxtPlus.Core.JisX0213.txt")!);
        return reader.ReadToEnd().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToArray();
    });
    internal static string? Utf32(byte[] data)
    {
        if (data.Length < 16 || data.Length % 4 != 0)
        {
            return null;
        }
        var sample = Math.Min(256, data.Length);
        int little = 0, big = 0;
        for (var i = 0; i < sample; i += 4)
        {
            little += data[i] != 0 && (data[i+1] | data[i+2] | data[i+3]) == 0 ? 1 : 0;
            big += data[i+3] != 0 && (data[i] | data[i+1] | data[i+2]) == 0 ? 1 : 0;
        }
        if (Math.Max(little, big) * 8 <= sample)
        {
            return null;
        }
        var text = new UTF32Encoding(big > little, false, true).GetString(data);
        return Printable(text) ? text : null;
    }
    private static bool Printable(string text) => !text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f'));
    private static string? StrictText(byte[] data, int page)
    {
        try
        {
            var encoding = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = encoding.GetString(data);
            return Printable(text) && data.AsSpan().SequenceEqual(encoding.GetBytes(text)) ? text : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
    private static string? JapanesePlaneText(byte[] data)
    {
        var text = new StringBuilder();
        for (var i = 0; i < data.Length; i++)
        {
            int first = data[i];
            if (first < 128)
            {
                text.Append((char)first);
                continue;
            }
            if (++i >= data.Length)
            {
                return null;
            }
            var second = data[i];
            if (first == 0x8e && second is >= 0xa1 and <= 0xdf)
            {
                text.Append((char)(0xff61 + second - 0xa1));
                continue;
            }
            var plane = 0;
            if (first == 0x8f)
            {
                plane = 94;
                first = second;
                if (++i >= data.Length)
                {
                    return null;
                }
                second = data[i];
            }
            if (first is < 0xa1 or > 0xfe || second is < 0xa1 or > 0xfe)
            {
                return null;
            }
            var value = JisRows.Value[plane + first - 0xa1][second - 0xa1];
            if (value.Length == 0)
            {
                return null;
            }
            text.Append(value);
        }
        return text.ToString();
    }

    private static readonly Lazy<Dictionary<char,char>> CompatibilityJamo = new(() =>
    {
        var letters = new Dictionary<char,char>();
        for (char c = '\u3131'; c <= '\u318e'; c++)
        {
            var normalized = c.ToString().Normalize(NormalizationForm.FormKD);
            if (normalized.Length == 1)
            {
                letters.TryAdd(normalized[0], c);
            }
        }
        return letters;
    });

    internal static string? Identify(byte[] data, string name)
    {
        if (data.Contains((byte)0))
        {
            return null;
        }
        var extension = Extractor.Extension(name);
        var label = Path.GetFileNameWithoutExtension(name).Replace('-', '_').ToLowerInvariant();
        if (label == "euc_jisx0213" && JapanesePlaneText(data) is { } jis && Printable(jis) && Regex.IsMatch(jis, "[ぁ-んァ-ン]{2}"))
        {
            return jis;
        }
        if (label == "johab" && StrictText(data, 1361) is { } korean && Regex.IsMatch(korean, "[가-힣]{2}"))
        {
            // 旧韩文代码页对独立字母使用兼容字母，保留与传统文本输入一致的可搜索字符。
            return string.Concat(korean.Select(c => CompatibilityJamo.Value.GetValueOrDefault(c, c)));
        }
        if (extension == "rc" && StrictText(data, 932) is { } japanese && Regex.IsMatch(japanese, "(?:[ァ-ヶー]{3,}|[ｦ-ﾟ]{4,})"))
        {
            return japanese;
        }
        if (extension == "r" && StrictText(data, 10000) is { } mac && mac.Contains("…\"") && Regex.IsMatch(mac, @"(?i)\b(resource|menu)\b"))
        {
            return mac;
        }
        if (StrictText(data, 437) is { } dos && Regex.IsMatch(dos, @"[─═]{5,}|(?:│[ \t]+[A-Z][a-z]+[ \t]+){2}│"))
        {
            return dos;
        }
        if (StrictText(data, 1251) is { } russian && Regex.IsMatch(russian, @"(?i)[а-яё]*(?:ова|при|ени|ица|ние|тип|съе|палит|функц|дела|ющ|лев|портир|если|теря|загру|может|провер|базов|реализ)[а-яё]*") && Regex.IsMatch(russian, @"[а-яА-ЯёЁ]{5}"))
        {
            return russian;
        }
        if (StrictText(data, 1250) is { } polish && Regex.IsMatch(polish, @"(?i)(?:ść|źń|[a-ząćęłńóśźż]*(?:obsług|język|pamię|wielow[ąa]tk|wyjątk|przyrz[ąa]d|moduł)[a-ząćęłńóśźż]*|@author\s+[A-Z][a-z]{2,}ł\b)"))
        {
            return polish;
        }
        if (StrictText(data, 1252) is { } western && !Regex.IsMatch(western, @"[ÃÂ][\u0080-\u00bf‘’“”]") && Regex.IsMatch(western, @"(?i)\b[a-z]{2,}[äöüëéíóñçàèáï][a-zäöüëéíóñçàèáï]+\b|\b[a-z]{3,}[àéíó]\b"))
        {
            return western;
        }
        return null;
    }

    internal static List<Segment> Fragments(byte[] data)
    {
        var segments = new List<Segment>();
        var kept = 0;
        int start = 0, position = 0;
        while (position < data.Length)
        {
            if (Rune.DecodeFromUtf8(data.AsSpan(position), out var rune, out var used) == OperationStatus.Done && (!Rune.IsControl(rune) || rune.Value is 9 or 10 or 12 or 13))
            {
                position += used;
                continue;
            }
            Keep(position);
            position += Math.Max(1, used);
            start = position;
        }
        Keep(position);
        return kept >= data.Length * 0.70 && segments.Any(s => s.Text.Length >= 48) ? segments : [];

        void Keep(int end)
        {
            if (end - start < 4)
            {
                return;
            }
            var text = Encoding.UTF8.GetString(data, start, end - start);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }
            segments.Add(new($"原文第 {start + 1:N0}–{end:N0} 字节", text, ByteStart: start));
            kept += end - start;
        }
    }
}
