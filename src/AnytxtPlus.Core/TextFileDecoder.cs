using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace AnytxtPlus.Core;

internal static class TextFileDecoder
{
    private static readonly Regex ResourcePage = new(@"^[ \t]*#[ \t]*pragma[ \t]+code_page[ \t]*\([ \t]*(\d{1,5})[ \t]*\)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static Encoding Strict(int page) => Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static (string Text, string State, string Error) Read(byte[] bytes, string extension)
    {
        var data = bytes.AsSpan();
        if (data.StartsWith(new byte[] { 0, 5, 22, 7 }) || data.StartsWith("\u007fELF"u8) || IsExecutable(data))
        {
            return ("", "跳过", "文件签名表明内容是二进制元数据或可执行文件。");
        }
        foreach (var page in UnicodePages)
        {
            if (data.StartsWith(page.Mark))
            {
                var payload = data[page.Mark.Length..];
                try
                {
                    return (Strict(page.Page).GetString(payload), "已索引", "");
                }
                catch (DecoderFallbackException) when (page.Page == 65001)
                {
                    return Recover(payload, true);
                }
            }
        }
        if (LegacyTextRecovery.Utf32(bytes) is { } wide)
        {
            return (wide, "已索引", "");
        }
        var utf16 = UnmarkedUtf16(data);
        if (utf16 != 0)
        {
            var text = Strict(utf16).GetString(data);
            if (!text.Any(c => char.IsControl(c) && c is not ('\t' or '\f' or '\r' or '\n')))
            {
                return (text, "已索引", "");
            }
        }
        if (extension == "rc")
        {
            var raw = Encoding.Latin1.GetString(data);
            var directives = ResourcePage.Matches(raw);
            if (directives.Count > 0)
            {
                var text = new StringBuilder(raw.Length);
                var offset = 0;
                Encoding? encoding = null;
                foreach (Match directive in directives)
                {
                    var section = data[offset..directive.Index];
                    text.Append(encoding == null ? Extractor.Decode(section.ToArray()) : encoding.GetString(section));
                    offset = directive.Index;
                    encoding = DeclaredEncoding(directive.Groups[1].Value, false);
                }
                text.Append(encoding!.GetString(data[offset..]));
                return (text.ToString(), "已索引", "");
            }
        }
        Encoding? declared;
        try
        {
            declared = Declaration(data, extension);
        }
        catch (DecoderFallbackException)
        {
            // 未知声明仍可用已有的严格解码路径验证，不能凭未知标签猜测西文。
            return (Extractor.Decode(bytes), "已索引", "");
        }
        if (declared != null)
        {
            try
            {
                return (declared.GetString(data), "已索引", "");
            }
            catch (DecoderFallbackException) when (declared.CodePage == 65001)
            {
                return Recover(data, true);
            }
        }
        try
        {
            return (Extractor.Decode(bytes), "已索引", "");
        }
        catch (DecoderFallbackException)
        {
            return Recover(data, false);
        }
    }

    private static readonly (byte[] Mark, int Page)[] UnicodePages =
    [
        ([0xff, 0xfe, 0, 0], 12000), ([0, 0, 0xfe, 0xff], 12001), ([0xff, 0xfe], 1200), ([0xfe, 0xff], 1201), ([0xef, 0xbb, 0xbf], 65001)
    ];

    private static bool IsExecutable(ReadOnlySpan<byte> data)
    {
        if (data.Length < 64 || !data.StartsWith("MZ"u8))
        {
            return false;
        }
        var offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data[60..]);
        return offset >= 64 && offset <= data.Length - 4 && data.Slice(offset, 4).SequenceEqual("PE\0\0"u8);
    }

    private static int UnmarkedUtf16(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data.Length % 2 != 0)
        {
            return 0;
        }
        var pairs = Math.Min(4096, data.Length / 2);
        var sample = data[..(pairs * 2)];
        if (!sample.Contains((byte)0))
        {
            return 0;
        }
        int even = 0, odd = 0;
        for (var i = 0; i < sample.Length; i += 2)
        {
            even += sample[i] == 0 ? 1 : 0;
            odd += sample[i + 1] == 0 ? 1 : 0;
        }
        var page = odd > pairs / 2 && even * 10 < pairs ? 1200 : even > pairs / 2 && odd * 10 < pairs ? 1201 : 0;
        return page;
    }

    private static Encoding? Declaration(ReadOnlySpan<byte> data, string extension)
    {
        if (extension is not ("html" or "htm" or "xhtml" or "py" or "pyw" or "xml" or "config" or "resx" or "svg" or "csproj" or "props" or "targets"))
        {
            return null;
        }
        var head = Encoding.Latin1.GetString(data[..Math.Min(8192, data.Length)]);
        var xml = Regex.Match(head, """^\s*<\?xml\b[^?>]*?\bencoding\s*=\s*["']([\w.-]+)["']""", RegexOptions.IgnoreCase);
        if (xml.Success)
        {
            return DeclaredEncoding(xml.Groups[1].Value, false);
        }
        if (extension is "py" or "pyw")
        {
            var cookie = Regex.Match(head, """\A(?:[ \t\f]*(?:\#[^\r\n]*)?\r?\n)?[ \t\f]*\#[^\r\n]*?coding[:=][ \t]*([-\w.]+)""");
            return cookie.Success ? DeclaredEncoding(cookie.Groups[1].Value, false) : null;
        }
        if (extension is "html" or "htm" or "xhtml")
        {
            foreach (Match tag in Regex.Matches(head, @"<!--[\s\S]*?(?:-->|$)|<meta\b[^>]*>", RegexOptions.IgnoreCase))
            {
                if (tag.Value.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }
                // 旧版驱动文档生成器有时会在代码页数字前折行。
                var unfolded = Regex.Replace(tag.Value, @"(?<=-)[ \t]*\r?\n[ \t]*(?=\d)", "");
                var charset = Regex.Match(unfolded, """\bcharset\s*=\s*["']?\s*([a-z0-9._-]+)""", RegexOptions.IgnoreCase);
                if (charset.Success)
                {
                    return DeclaredEncoding(charset.Groups[1].Value, true);
                }
            }
        }
        return null;
    }

    private static Encoding DeclaredEncoding(string label, bool html)
    {
        var name = label.ToLowerInvariant().Replace('_', '-');
        if (name is "latin1" or "latin-1" or "iso8859-1")
        {
            name = "iso-8859-1";
        }
        if (html && name is ("iso-8859-1" or "us-ascii"))
        {
            return Strict(1252);
        }
        try
        {
            var page = int.TryParse(name, out var number) ? number : Encoding.GetEncoding(name).CodePage;
            if (page is > 0 and not 65000)
            {
                return Strict(page);
            }
        }
        catch (ArgumentException)
        {
        }
        catch (NotSupportedException)
        {
        }
        throw new DecoderFallbackException("不支持文件声明的编码 " + label);
    }

    private static (string Text, string State, string Error) Recover(ReadOnlySpan<byte> data, bool markedUtf8)
    {
        var unusual = 0;
        var sparse = true;
        var westernAllowed = true;
        int invalid = 0, multibyte = 0;
        for (var i = 0; i < data.Length;)
        {
            var value = data[i];
            if (value < 128)
            {
                if (value == 0 || (value < 32 && value is not (9 or 10 or 12 or 13) && ++unusual > Math.Max(3, data.Length / 200)))
                {
                    throw new DecoderFallbackException("含二进制控制字节，无法可靠识别文本编码。");
                }
                i++;
                continue;
            }
            if (Rune.DecodeFromUtf8(data[i..], out _, out var length) == OperationStatus.Done)
            {
                multibyte++;
                i += length;
                continue;
            }
            invalid++;
            i++;
        }
        if (invalid != 0 && (markedUtf8 ? invalid <= Math.Max(1, data.Length / 100) : multibyte >= 10 && (long)multibyte >= 4L * invalid))
        {
            return (Encoding.UTF8.GetString(data), "部分索引", $"局部 UTF-8 字节无效，已在预览中以 � 标记，涉及 {invalid} 个字节。");
        }
        if (!markedUtf8)
        {
            foreach (var value in data)
            {
                if (value < 128)
                {
                    continue;
                }
                sparse &= value is 0xa9 or 0xae or 0xa0 or 0x91 or 0x92 or 0x93 or 0x94 or 0x96 or 0x97 or 0x85 or 0x99 or 0xb0 or 0xb1 or 0xb5 or 0xb7 or 0x95;
                westernAllowed &= value is not (0x81 or 0x8d or 0x8f or 0x90 or 0x9d);
            }
            if (westernAllowed && (sparse || HasWesternContext(data)))
            {
                return (Strict(1252).GetString(data), "已索引", "");
            }
        }
        throw new DecoderFallbackException("无法可靠识别文本编码，未将猜测的正文写入索引。");
    }

    private static bool HasWesternContext(ReadOnlySpan<byte> data)
    {
        var text = Encoding.Latin1.GetString(data);
        return Regex.IsMatch(text, @"copyright[^\r\n]{0,22}©|©\s*(?:19|20)\d{2}|\b(?:microsoft|windows|intel)[ \t]*[®™\u0099]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
