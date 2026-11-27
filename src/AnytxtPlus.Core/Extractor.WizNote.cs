using System.IO.Compression;
using System.Text;
using MimeKit.Text;

namespace AnytxtPlus.Core;

public sealed partial class Extractor
{
    private static readonly HashSet<string> WizParagraphs = new("p div br hr li tr h1 h2 h3 h4 h5 h6 section article pre blockquote".Split(' '), StringComparer.OrdinalIgnoreCase);
    private void ReadWizNote(string name, string member, byte[] data)
    {
        if (data.Length >= 140 && data.AsSpan().StartsWith("ZIWR"u8) && BitConverter.ToInt32(data, 4) == 1 && BitConverter.ToInt32(data, 8) == 128)
        {
            Add(member, "ziw", [], "需密码", "为知笔记加密文档，需要在原客户端使用对应证书解密后再索引。");
            return;
        }
        using var input = new MemoryStream(data, writable: false);
        using var package = new ZipArchive(input, ZipArchiveMode.Read);
        var pages = package.Entries.Where(e => string.Equals(e.FullName.StartsWith("./", StringComparison.Ordinal) ? e.FullName[2..] : e.FullName, "index.html", StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (pages.Count != 1)
        {
            throw new InvalidDataException("为知笔记应包含唯一的根目录 index.html。");
        }
        using var stream = pages[0].Open();
        var (html, state, error) = TextFileDecoder.Read(Bounded(stream, settings.MaxFileBytes), "html");
        if (state == "跳过")
        {
            Add(member, "ziw", [], state, error);
            return;
        }
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader) { DecodeCharacterReferences = true };
        var title = new StringBuilder();
        var body = new StringBuilder();
        var images = new List<string>();
        var head = false;
        var inTitle = false;
        var hidden = "";
        while (tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                var tagName = tag.Name.ToLowerInvariant();
                if (hidden.Length > 0)
                {
                    if (tag.IsEndTag && tagName == hidden)
                    {
                        hidden = "";
                    }
                    continue;
                }
                if (tagName is "script" or "style" or "template")
                {
                    if (!tag.IsEndTag && !tag.IsEmptyElement)
                    {
                        hidden = tagName;
                    }
                }
                else if (tagName == "head")
                {
                    head = !tag.IsEndTag;
                }
                else if (tagName == "title")
                {
                    inTitle = !tag.IsEndTag;
                }
                else if (tagName == "body")
                {
                    head = false;
                    inTitle = false;
                }
                else if (!head && !tag.IsEndTag && tagName == "img" && tag.Attributes.TryGetValue("src", out var src) && !string.IsNullOrWhiteSpace(src.Value))
                {
                    images.Add(src.Value);
                }
                else if (!head && WizParagraphs.Contains(tagName) && body.Length > 0 && body[^1] != '\n')
                {
                    body.Append('\n');
                }
                else if (!head && tagName is "td" or "th" && tag.IsEndTag)
                {
                    body.Append('\t');
                }
            }
            else if (token is HtmlDataToken text && hidden.Length == 0)
            {
                if (inTitle)
                {
                    title.Append(text.Data);
                }
                else if (!head)
                {
                    body.Append(text.Data);
                }
            }
        }
        var label = title.ToString().Trim();
        var segments = new List<Segment> { new("标题", label.Length == 0 || label is "无标题" or "無標題" || label.Equals("Untitled", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : label) };
        var content = body.ToString().Trim();
        if (content.Length > 0)
        {
            segments.Add(new("正文", content));
        }
        else if (images.Count > 0)
        {
            if (settings.Ocr)
            {
                error = ReadWizImages(package, images, segments);
            }
            else
            {
                error = "图片文字识别已关闭，仅收录笔记标题。";
            }
            if (error.Length != 0)
            {
                state = "部分索引";
            }
        }
        Add(member, "ziw", segments, state, error);
    }
}
