using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MimeKit;
using ExcelDataReader;
using SharpCompress.Archives;
using SharpCompress.Readers;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AnytxtPlus.Core;

public sealed partial class Extractor
{
    private readonly Settings settings;
    private readonly string? password;
    private readonly string excludes;
    private readonly List<Extracted> documents = [];
    public TextWriter? PdfProgressOutput { private get; init; }
    public TextSelection? Selection { private get; init; }
    private long expanded;
    private int totalText;
    private string physicalPath = "";
    private ILocalTextRecognizer? recognizer;
    private RecognitionDetails? lastRecognition;
    internal const string PartialTextLimitError = "部分索引：已收录前段，后续内容超过单个外层文件的文字总量限制。";
    internal const string FragmentError = "字节编码不完整，仅收录可验证的独立文字片段。";
    internal const string TextLimitError = "超过单个外层文件的文字总量限制，未收录该文档。";
    internal const string SheetTextLimitError = "InvalidDataException：工作表超过文字大小限制。";
    internal static bool IsTextLimit(string error) => error.StartsWith(PartialTextLimitError, StringComparison.Ordinal) || error.StartsWith(TextLimitError, StringComparison.Ordinal) || error is SheetTextLimitError or LegacyFilter.TextLimitError;
    private static readonly HashSet<string> TextTypes = new("txt md markdown log csv tsv json jsonl xml html htm xhtml css scss js jsx ts tsx vue svelte cs csproj sln slnx props targets config ini conf yaml yml toml sql c cpp h hpp cc cxx py pyw java kt kts go rs rb php sh ps1 bat cmd tex bib r f90 asm srt vtt gitignore editorconfig properties gradle cmake makefile dockerfile dockerignore env resx rc svg ipynb".Split(' '));
    private static readonly HashSet<string> ArchiveTypes = new("zip zipx rar 7z tar gz tgz bz2 tbz2 xz txz".Split(' '));
    private static readonly HashSet<string> DocumentTypes = new("pdf xlsx xls xlsm xlsb docx docm pptx pptm odt ods odp epub xmind ofd eml mht mhtml png jpg jpeg bmp tif tiff webp rtf doc ppt wps et dps one chm mobi azw azw3 djvu msg mm fb2 ziw".Split(' '));
    public static bool Supported(string path)
    {
        var extension = Extension(path);
        return TextTypes.Contains(extension) || ArchiveTypes.Contains(extension) || DocumentTypes.Contains(extension);
    }
    public static bool SmallText(string path, long size)
    {
        var extension = Extension(path);
        return size <= 1024 * 1024 && TextTypes.Contains(extension) && extension is not ("html" or "htm" or "xhtml" or "config");
    }
    public Extractor(Settings settings, string? password = null, string excludes = "")
    {
        this.settings = settings;
        this.password = password;
        this.excludes = excludes;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }
    public Extraction Extract(string path)
    {
        documents.Clear();
        expanded = 0;
        totalText = 0;
        lastRecognition = null;
        try
        {
            physicalPath = path;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > settings.MaxFileBytes)
            {
                return new([new("", Extension(path), [], "受限", "超过单文件大小限制。")]);
            }
            Read(path, "", stream, 0);
            return new(documents.ToList());
        }
        catch (IOException ex) when (IsFileBusy(ex))
        {
            return new([new("", Extension(path), [], "失败", "文件正被其他程序占用。", true)]);
        }
        finally
        {
            recognizer?.Dispose();
            recognizer = null;
        }
    }
    internal static bool IsFileBusy(IOException error) => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
    public static string Extension(string path)
    {
        if (Regex.IsMatch(path, @"\.(7z|zip)\.\d{3}$", RegexOptions.IgnoreCase))
        {
            return Regex.Match(path, @"\.(7z|zip)\.\d{3}$", RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
        }
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return extension.Length > 0 ? extension : Path.GetFileName(path).TrimStart('.').ToLowerInvariant();
    }
    public static bool SecondaryVolume(string path)
    {
        var match = Regex.Match(path, @"(?:\.part(?<rar>\d+)\.rar|\.(?:7z|zip)\.(?<split>\d{3}))$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["rar"].Success ? match.Groups["rar"].Value : match.Groups["split"].Value, out var number) && number > 1;
    }
    public static string PrimaryVolume(string path)
    {
        if (!SecondaryVolume(path)) return path;
        var match = Regex.Match(path, @"(?:\.part(?<n>\d+)\.rar|\.(?:7z|zip)\.(?<n>\d{3}))$", RegexOptions.IgnoreCase);
        var number = match.Groups["n"];
        return path[..number.Index] + "1".PadLeft(number.Length, '0') + path[(number.Index + number.Length)..];
    }
    public static (long Modified, long Signature, long Bytes) Version(string path)
    {
        var info = new FileInfo(path);
        if (!ArchiveTypes.Contains(Extension(path)))
        {
            return (info.LastWriteTimeUtc.Ticks, info.Length, info.Length);
        }
        var parts = ArchiveFactory.GetFileParts(path).Select(p => new FileInfo(p)).ToList();
        if (parts.Count <= 1)
        {
            return (info.LastWriteTimeUtc.Ticks, info.Length, info.Length);
        }
        var bytes = parts.Sum(p => p.Length);
        var signature = string.Join('|', parts.Select(p => p.Name + ":" + p.Length + ":" + p.LastWriteTimeUtc.Ticks));
        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(signature));
        return (info.LastWriteTimeUtc.Ticks, BitConverter.ToInt64(digest) & long.MaxValue, bytes);
    }
    private byte[] Bounded(Stream stream, long maximum, bool accountExpanded = true)
    {
        using var memory = new MemoryStream();
        ReadBoundedInto(stream, memory, maximum, accountExpanded);
        return memory.ToArray();
    }
    private void ReadBoundedInto(Stream stream, MemoryStream output, long maximum, bool accountExpanded = true)
    {
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = stream.Read(buffer)) > 0)
        {
            if (accountExpanded)
            {
                expanded += count;
            }
            if (output.Length + count > maximum || expanded > settings.MaxExpandedBytes)
            {
                throw new InvalidDataException("超过解压或单项内容大小限制。");
            }
            output.Write(buffer, 0, count);
        }
    }
    private void Add(string member, string format, List<Segment> segments, string state = "已索引", string error = "")
    {
        documents.Add(FitText(new(member, format, segments, state, error), settings.MaxTextChars, ref totalText));
    }
    internal static Extracted FitText(Extracted document, int limit, ref int totalText)
    {
        var remaining = limit - totalText;
        var accepted = new List<Segment>();
        foreach (var segment in document.Segments)
        {
            if (segment.Text.Length > remaining)
            {
                if (remaining > 0 && char.IsHighSurrogate(segment.Text[remaining - 1]) && char.IsLowSurrogate(segment.Text[remaining]))
                {
                    remaining--;
                    totalText++;
                }
                if (remaining > 0)
                {
                    accepted.Add(segment with { Text = segment.Text[..remaining] });
                    totalText += remaining;
                }
                var hasText = accepted.Any(s => s.Text.Length > 0);
                var reason = hasText ? PartialTextLimitError : TextLimitError;
                return document with { Segments = hasText ? accepted : [], State = hasText ? "部分索引" : "受限", Error = reason + document.Error };
            }
            remaining -= segment.Text.Length;
            totalText += segment.Text.Length;
            accepted.Add(segment);
        }
        return document with { Segments = accepted };
    }
    private static bool CollectSegment(List<Segment> segments, Segment segment, ref int remaining)
    {
        if (segment.Text.Length <= remaining)
        {
            remaining -= segment.Text.Length;
            segments.Add(segment);
            return true;
        }
        // 多留一个代码单元，用于判断截断和识别代理对边界。
        segments.Add(segment with { Text = segment.Text[..(remaining + 1)] });
        remaining = 0;
        return false;
    }
    private void Read(string name, string member, Stream stream, int depth, bool accountExpanded = true)
    {
        var extension = Extension(name);
        try
        {
            if (!IndexFormats.Allows(name, settings) || (member.Length > 0 && IndexFormats.ExcludedRelative(member.Replace(" ! ", "/"), excludes))) return;
            if (!Supported(name))
            {
                documents.Add(new(member, extension, [], "不支持", "没有适用于该格式的内容解析器。"));
                return;
            }
            if (ArchiveTypes.Contains(extension))
            {
                if (depth > settings.MaxArchiveDepth)
                {
                    documents.Add(new(member, extension, [], "受限", "超过归档嵌套深度限制。"));
                    return;
                }
                var archiveBytes = Bounded(stream, settings.MaxFileBytes, accountExpanded);
                using var copy = new MemoryStream(archiveBytes, 0, archiveBytes.Length, false, true);
                var options = new SharpCompress.Readers.ReaderOptions { LeaveStreamOpen = true, Password = password };
                if (extension == "tgz" || (extension == "gz" && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
                {
                    ReadGzipTar(name, member, copy, depth, options);
                    return;
                }
                if (extension == "tar")
                {
                    using var tarInput = new TarInputStream(copy);
                    var priorCount = documents.Count;
                    var priorText = totalText;
                    var priorExpanded = expanded;
                    try
                    {
                        ReadTar(name, member, tarInput, depth);
                    }
                    catch (InvalidDataException ex) when (ex.Message.Contains("Directory", StringComparison.OrdinalIgnoreCase) && ex.Message.Contains("size", StringComparison.OrdinalIgnoreCase))
                    {
                        documents.RemoveRange(priorCount, documents.Count - priorCount);
                        totalText = priorText;
                        expanded = priorExpanded;
                        ReadNativeArchive(name, member, copy, depth, rawXz: false);
                    }
                    return;
                }
                if (extension is "xz" or "txz")
                {
                    var priorExpanded = expanded;
                    try
                    {
                        ReadXz(name, member, copy, depth);
                    }
                    catch (NotImplementedException ex) when (ex.Message.Contains("Filter 3 ", StringComparison.Ordinal))
                    {
                        expanded = priorExpanded;
                        ReadNativeArchive(name, member, copy, depth, rawXz: true);
                    }
                    return;
                }
                if (extension is "bz2" or "tbz2" or "gz")
                {
                    if (extension == "gz" && !archiveBytes.AsSpan().StartsWith(new byte[] { 0x1f, 0x8b }))
                    {
                        throw new InvalidDataException("缺少 GZip 文件头。");
                    }
                    using var decoded = new MemoryStream();
                    string? embeddedName;
                    using (Stream decoder = extension == "gz" ? new SharpCompress.Compressors.Deflate.GZipStream(copy, SharpCompress.Compressors.CompressionMode.Decompress, options) : SharpCompress.Compressors.BZip2.BZip2Stream.Create(copy, SharpCompress.Compressors.CompressionMode.Decompress, true, true))
                    {
                        ReadBoundedInto(decoder, decoded, settings.MaxExpandedBytes);
                        embeddedName = decoder is SharpCompress.Compressors.Deflate.GZipStream gzip ? Path.GetFileName(gzip.FileName) : null;
                    }
                    ReadDecodedStream(name, member, decoded, depth, embeddedName);
                    return;
                }
                using var archive = depth == 0 ? ArchiveFactory.OpenArchive(ArchiveFactory.GetFileParts(physicalPath).Select(p => new FileInfo(p)).ToList(), options) : ArchiveFactory.OpenArchive(copy, options);
                if (archive.Type == SharpCompress.Common.ArchiveType.Rar && archive.IsSolid)
                {
                    // 固实压缩由前到后复用字典，按归档顺序读取以保留完整性校验。
                    if (archive.TotalUncompressedSize > settings.MaxExpandedBytes - expanded)
                    {
                        throw new InvalidDataException("超过固实归档累计解压大小限制。");
                    }
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        if (reader.Entry.IsDirectory)
                        {
                            continue;
                        }
                        var before = expanded;
                        var size = reader.Entry.Size;
                        ProcessEntry(reader.Entry.Key ?? "", reader.Entry.IsEncrypted, size, () => reader.OpenEntryStream(), name, member, depth);
                        if (expanded - before < size)
                        {
                            expanded = before + size;
                        }
                    }
                }
                else
                {
                    foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
                    {
                        ProcessEntry(entry.Key ?? "", entry.IsEncrypted, entry.Size, () => entry.OpenEntryStream(), name, member, depth);
                    }
                }
                if (documents.Count == 0)
                {
                    Add(member, extension, []);
                }
                return;
            }
            var data = Bounded(stream, settings.MaxFileBytes, accountExpanded);
            if (TextTypes.Contains(extension))
            {
                if (extension == "config" && data.AsSpan().StartsWith(ConfigSignature))
                {
                    ReadCompressedConfig(member, data);
                    return;
                }
                string text, state, error;
                try
                {
                    (text, state, error) = TextFileDecoder.Read(data, extension);
                }
                catch (DecoderFallbackException)
                {
                    // 定向的片段修复只提交能独立验证的片段，避免整份猜测代码页。
                    var legacy = Selection?.AllowPartial == true ? null : LegacyTextRecovery.Identify(data, name);
                    if (legacy == null)
                    {
                        var fragments = Selection?.AllowPartial != false ? LegacyTextRecovery.Fragments(data) : [];
                        if (fragments.Count == 0)
                        {
                            throw;
                        }
                        Add(member, extension, fragments, "部分索引", FragmentError);
                        return;
                    }
                    (text, state, error) = (legacy, "已索引", "");
                }
                if (extension is "html" or "htm" or "xhtml")
                {
                    text = Html(text);
                }
                Add(member, extension, state == "跳过" ? [] : [new("全文", text)], state, error);
            }
            else if (extension == "ziw")
            {
                ReadWizNote(name, member, data);
            }
            else if (extension is "pdf")
            {
                ReadPdf(member, data);
            }
            else if (extension is "xlsx" or "xls" or "xlsm" or "xlsb")
            {
                using var workbook = ExcelReaderFactory.CreateReader(new MemoryStream(data));
                var segments = new List<Segment>();
                var remaining = settings.MaxTextChars - totalText;
                do
                {
                    var text = new StringBuilder();
                    while (workbook.Read())
                    {
                        var row = string.Join('\t', Enumerable.Range(0, workbook.FieldCount).Select(c => Convert.ToString(workbook.GetValue(c), System.Globalization.CultureInfo.InvariantCulture) ?? "")) + Environment.NewLine;
                        var take = Math.Min(row.Length, remaining - text.Length + 1);
                        text.Append(row.AsSpan(0, take));
                        if (text.Length > remaining)
                        {
                            break;
                        }
                    }
                    if (!CollectSegment(segments, new("工作表：" + workbook.Name, text.ToString()), ref remaining))
                    {
                        break;
                    }
                }
                while (workbook.NextResult());
                Add(member, extension, segments);
            }
            else if (extension is "docx" or "docm" or "pptx" or "pptm" or "odt" or "ods" or "odp" or "epub" or "xmind" or "ofd")
            {
                ReadPackage(member, extension, data);
            }
            else if (extension is "eml" or "mht" or "mhtml")
            {
                using var message = MimeMessage.Load(new MemoryStream(data));
                Add(member, extension, [new("邮件", $"主题：{message.Subject}\n发件人：{message.From}\n收件人：{message.To}\n日期：{message.Date}\n\n" + (message.TextBody ?? Html(message.HtmlBody ?? "")))]);
            }
            else if (extension is "png" or "jpg" or "jpeg" or "bmp" or "tif" or "tiff" or "webp")
            {
                if (!settings.Ocr)
                {
                    documents.Add(new(member, extension, [], "跳过", "图片文字识别已关闭。"));
                    return;
                }
                var text = Ocr(data);
                Add(member, extension, [new("图片文字", text, lastRecognition)]);
            }
            else if (extension == "doc" && !data.AsSpan().StartsWith("{\\rtf"u8) && IsXzText(data))
            {
                var (text, state, error) = TextFileDecoder.Read(data, "txt");
                Add(member, extension, [new("全文", text)], state, error);
            }
            else if (extension == "rtf" || extension == "doc" && data.AsSpan().StartsWith("{\\rtf"u8))
            {
                Add(member, extension, [new("全文", LegacyFilter.ExtractBytes(data, ".rtf", settings.MaxTextChars - totalText, keepPrefix: true))]);
            }
            else if (extension is "doc" or "ppt" or "wps" or "et" or "dps" or "one" or "chm" or "mobi" or "azw" or "azw3" or "djvu" or "msg")
            {
                Add(member, extension, [new("全文", LegacyFilter.ExtractBytes(data, "." + extension, settings.MaxTextChars - totalText, keepPrefix: true))]);
            }
            else if (extension is "mm" or "fb2")
            {
                Add(member, extension, [new("全文", XmlText(data))]);
            }
            else
            {
                documents.Add(new(member, extension, [], "不支持", "没有适用于该格式的内容解析器。"));
            }
        }
        catch (Exception ex)
        {
            var busy = ex is IOException io && IsFileBusy(io);
            documents.Add(new(member, extension, [], "失败", busy ? "文件正被其他程序占用。" : ex.GetType().Name + "：" + ex.Message, busy));
        }
    }
    private static ReadOnlySpan<byte> ConfigSignature => [0x7f, 0xd0, 0, 0, 1, 0, 0x10, 0];
    private void ReadCompressedConfig(string member, byte[] data)
    {
        var sections = new List<Segment>();
        var remaining = settings.MaxTextChars - totalText;
        for (var offset = 0; offset < data.Length;)
        {
            var header = data.AsSpan(offset);
            if (header.Length < 29 || !header.StartsWith(ConfigSignature))
            {
                throw new InvalidDataException("压缩配置块头不完整。");
            }
            var compressed = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            var dictionary = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[17..]);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(header[21..]);
            if (compressed < 13 || compressed > header.Length - 16 || length < 0 || length > settings.MaxFileBytes || length > settings.MaxExpandedBytes - expanded || dictionary > Math.Min(settings.WorkerMemoryBytes / 4, settings.MaxExpandedBytes))
            {
                throw new InvalidDataException("压缩配置块长度或字典超出提取限制。");
            }
            using var input = new MemoryStream(data, offset + 29, compressed - 13, false);
            using var decoder = SharpCompress.Compressors.LZMA.LzmaStream.Create(header.Slice(16, 5).ToArray(), input, compressed - 13, length, true);
            var bytes = Bounded(decoder, length);
            if (bytes.LongLength != length)
            {
                throw new InvalidDataException("压缩配置块正文不完整。");
            }
            using var json = System.Text.Json.JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw new InvalidDataException("解压后的配置不是 JSON 对象。");
            }
            if (!CollectSegment(sections, new($"配置块 {sections.Count + 1}", new UTF8Encoding(false, true).GetString(bytes)), ref remaining))
            {
                break;
            }
            offset += 16 + compressed;
        }
        Add(member, "config", sections);
    }
    private void ReadGzipTar(string name, string member, Stream compressed, int depth, SharpCompress.Readers.ReaderOptions options)
    {
        var previousDocuments = documents.Count;
        var previousText = totalText;
        try
        {
            var gzip = new SharpCompress.Compressors.Deflate.GZipStream(compressed, SharpCompress.Compressors.CompressionMode.Decompress, options);
            var complete = false;
            try
            {
                // 归档头、填充和被跳过的成员也消耗解压额度，读取成员正文时不重复计费。
                using var bounded = new TarInputStream(gzip, count =>
                {
                    expanded += count;
                    if (expanded > settings.MaxExpandedBytes)
                    {
                        throw new InvalidDataException("超过解压或单项内容大小限制。");
                    }
                });
                ReadTar(name, member, bounded, depth);
                bounded.CopyTo(Stream.Null);
                complete = true;
            }
            finally
            {
                try
                {
                    // 完整读取后，释放解压流会验证压缩尾部；中途失败时保留最初的错误。
                    gzip.Dispose();
                }
                catch (Exception) when (!complete)
                {
                }
            }
        }
        catch
        {
            documents.RemoveRange(previousDocuments, documents.Count - previousDocuments);
            totalText = previousText;
            throw;
        }
    }
    private void ReadTar(string name, string member, Stream stream, int depth)
    {
        var previousDocuments = documents.Count;
        using var tar = new TarReader(stream, leaveOpen: true);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if ((entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile) && entry.DataStream is { } data)
            {
                ProcessEntry(entry.Name, false, entry.Length, () => new TarInputStream(data), name, member, depth, accountExpanded: false);
            }
        }
        if (documents.Count == previousDocuments)
        {
            Add(member, Extension(name), []);
        }
    }
    private void ReadXz(string name, string member, MemoryStream compressed, int depth)
    {
        using var decoded = new MemoryStream();
        while (true)
        {
            using var xz = new SharpCompress.Compressors.Xz.XZStream(compressed);
            ReadBoundedInto(xz, decoded, settings.MaxExpandedBytes);
            var padding = 0L;
            int next;
            while ((next = compressed.ReadByte()) == 0)
            {
                padding++;
            }
            if (padding % 4 != 0)
            {
                throw new InvalidDataException("XZ 流填充不完整。");
            }
            if (next < 0)
            {
                break;
            }
            compressed.Position--;
        }

        ReadDecodedStream(name, member, decoded, depth);
    }
    private void ReadDecodedStream(string name, string member, MemoryStream decoded, int depth, string? embeddedName = null)
    {
        var bytes = decoded.GetBuffer().AsSpan(0, checked((int)decoded.Length));
        var extension = Extension(name);
        var childName = string.IsNullOrWhiteSpace(embeddedName) ? Path.GetFileNameWithoutExtension(name) : embeddedName;
        var isTar = extension is "txz" or "tbz2" || childName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) || (bytes.Length >= 512 && bytes.Slice(257, 5).SequenceEqual("ustar"u8));
        var previousDocuments = documents.Count;
        decoded.Position = 0;
        if (isTar && extension is "bz2" or "tbz2")
        {
            using var tarInput = new TarInputStream(decoded);
            ReadTar(name, member, tarInput, depth);
            return;
        }
        if (isTar)
        {
            if (!childName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                childName += ".tar";
            }
            var child = member.Length > 0 ? member + " ! " + childName : childName;
            if (IndexFormats.Allows(childName, settings) && !IndexFormats.ExcludedRelative(child.Replace(" ! ", "/"), excludes))
            {
                if (depth + 1 > settings.MaxArchiveDepth)
                {
                    documents.Add(new(child, "tar", [], "受限", "超过归档嵌套深度限制。"));
                }
                else
                {
                    using var tarInput = new TarInputStream(decoded);
                    ReadTar(childName, child, tarInput, depth + 1);
                }
            }
        }
        else
        {
            if (Path.GetExtension(childName).Length == 0 && !Supported(childName) && IsXzText(bytes))
            {
                childName += ".txt";
            }
            ProcessEntry(childName, false, decoded.Length, () => new TarInputStream(decoded), name, member, depth, accountExpanded: false);
        }
        if (documents.Count == previousDocuments)
        {
            Add(member, extension, []);
        }
    }
    private static bool IsXzText(ReadOnlySpan<byte> bytes)
    {
        try
        {
            string text;
            if (bytes.StartsWith(new byte[] { 0xff, 0xfe }) || bytes.StartsWith(new byte[] { 0xfe, 0xff }))
            {
                text = new UnicodeEncoding(bytes[0] == 0xfe, false, true).GetString(bytes[2..]);
            }
            else
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            return text.Length > 0 && text.All(c => !char.IsControl(c) || c is '\t' or '\r' or '\n');
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
    private sealed class TarInputStream(Stream input, Action<int>? onRead = null) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = input.Read(buffer, offset, count);
            onRead?.Invoke(read);
            return read;
        }
        public override int Read(Span<byte> buffer)
        {
            var read = input.Read(buffer);
            onRead?.Invoke(read);
            return read;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private void ProcessEntry(string key, bool encrypted, long size, Func<Stream> open, string archiveName, string member, int depth, bool accountExpanded = true)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            key = Path.GetFileNameWithoutExtension(archiveName);
            if (Extension(archiveName) is "tgz" or "tbz2" or "txz")
            {
                key += ".tar";
            }
        }
        var child = member.Length > 0 ? member + " ! " + key : key;
        if (Selection != null && !Selection.Members.Any(m => m == child || m.StartsWith(child + " ! ", StringComparison.Ordinal) || Selection.CompressedMember && child.StartsWith(m + " ! ", StringComparison.Ordinal)))
        {
            return;
        }
        if (!IndexFormats.Allows(key, settings) || IndexFormats.ExcludedRelative(child.Replace(" ! ", "/"), excludes)) return;
        if (documents.Count >= settings.MaxArchiveDocuments)
            throw new InvalidDataException($"归档成员超过 {settings.MaxArchiveDocuments} 项限制。");
        if (encrypted && password == null)
        {
            documents.Add(new(child, Extension(key), [], "需密码", "加密成员尚未提供密码。"));
            return;
        }
        if (size > settings.MaxFileBytes || expanded > settings.MaxExpandedBytes)
        {
            documents.Add(new(child, Extension(key), [], "受限", "超过归档成员或累计解压大小限制。"));
            return;
        }
        using var content = open();
        Read(key, child, content, depth + 1, accountExpanded);
    }
    private XDocument Xml(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = settings.MaxStructuredXmlChars });
        return XDocument.Load(reader);
    }
    private string XmlText(byte[] data)
    {
        var doc = Xml(data);
        return string.Join('\n', doc.Descendants().Where(e => !e.HasElements).Select(e => e.Value).Concat(doc.Descendants().Attributes().Where(a => a.Name.LocalName is "TEXT" or "text" or "title").Select(a => a.Value)));
    }
    private void ReadPackage(string member, string extension, byte[] data)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        var segments = new List<Segment>();
        var entries = zip.Entries.Where(e => extension switch
        {
            "docx" or "docm" => Regex.IsMatch(e.FullName, @"^word/(document|header\d+|footer\d+|footnotes|endnotes|comments)\.xml$"),
            "pptx" or "pptm" => Regex.IsMatch(e.FullName, @"^ppt/(slides/slide\d+|notesSlides/notesSlide\d+)\.xml$"),
            "epub" => e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase),
            "xmind" => e.FullName is "content.xml" or "content.json",
            "ofd" => e.FullName.EndsWith("Content.xml", StringComparison.OrdinalIgnoreCase),
            _ => e.FullName == "content.xml"
        }).OrderBy(e => Regex.Replace(e.FullName, @"\d+", m => m.Value.PadLeft(12, '0'))).ToList();
        var remaining = settings.MaxTextChars - totalText;
        foreach (var entry in entries)
        {
            using var stream = entry.Open();
            var bytes = Bounded(stream, settings.MaxFileBytes);
            string text;
            if (extension == "epub")
            {
                text = Html(Decode(bytes));
            }
            else if (entry.FullName.EndsWith(".json"))
            {
                using var json = System.Text.Json.JsonDocument.Parse(bytes);
                text = string.Join('\n', JsonTitles(json.RootElement));
            }
            else
            {
                var doc = Xml(bytes);
                var nodes = doc.Descendants().Where(e => e.Name.LocalName is "p" or "TextCode" or "title" or "table-row").Where(e => !e.Ancestors().Any(a => a.Name.LocalName is "p" or "table-row"));
                text = string.Join('\n', nodes.Select(e => string.Concat(e.DescendantNodesAndSelf().OfType<XText>().Select(t => t.Value))));
                if (text.Length == 0)
                {
                    text = XmlText(bytes);
                }
            }
            if (!CollectSegment(segments, new(entry.FullName, text), ref remaining))
            {
                break;
            }
        }
        if (entries.Count == 0)
        {
            throw new InvalidDataException("容器中没有识别到正文结构。");
        }
        Add(member, extension, segments);
    }
    private static IEnumerable<string> JsonTitles(System.Text.Json.JsonElement element)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "title" && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    yield return property.Value.GetString() ?? "";
                }
                foreach (var text in JsonTitles(property.Value))
                {
                    yield return text;
                }
            }
        }
        else if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var text in JsonTitles(item))
                {
                    yield return text;
                }
            }
        }
    }
    private void ReadPdf(string member, byte[] data)
    {
        var segments = new List<Segment>();
        var pending = new SortedSet<int>();
        var budget = settings.MaxTextChars - totalText;
        var remaining = budget;
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(data, new UglyToad.PdfPig.ParsingOptions { Password = password ?? "" }))
        {
            foreach (var page in pdf.GetPages())
            {
                var text = ContentOrderTextExtractor.GetText(page);
                if (string.IsNullOrWhiteSpace(text) && page.GetImages().Any())
                {
                    pending.Add(page.Number);
                    text = "";
                }
                if (!CollectSegment(segments, new("第 " + page.Number + " 页", text), ref remaining))
                {
                    break;
                }
            }
        }
        if (pending.Count == 0)
        {
            Add(member, "pdf", segments);
            return;
        }
        if (!settings.Ocr)
        {
            Add(member, "pdf", segments, segments.Any(s => s.Text.Length > 0) ? "部分" : "跳过", $"有 {pending.Count} 个扫描页未识别，图片文字识别已关闭。");
            return;
        }
        // 外层 PDF 的原生文字先交给监控进程，识别子进程被终止时仍可按文件版本提交。
        var output = member.Length == 0 ? PdfProgressOutput : null;
        PdfWorkerOutput.WriteNative(output, segments, pending, budget);
        remaining = budget;
        for (var index = 0; index < segments.Count; index++)
        {
            var pageNumber = index + 1;
            if (pending.Contains(pageNumber))
            {
                string text;
                try
                {
                    text = Ocr(PdfRenderer.Render(data, index, settings.PdfRenderWidth).GetAwaiter().GetResult());
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var detail = "第 " + pageNumber + " 页识别失败：" + ex.Message + " 未完成文字识别的页码：" + string.Join("、", pending) + "。";
                    Add(member, "pdf", segments, segments.Any(s => !string.IsNullOrWhiteSpace(s.Text)) ? "部分索引" : "失败", detail);
                    return;
                }
                pending.Remove(pageNumber);
                if (text.Length > remaining)
                {
                    text = text[..(remaining + 1)];
                }
                segments[index] = segments[index] with { Text = text, Recognition = lastRecognition };
                PdfWorkerOutput.WritePage(output, pageNumber, segments[index]);
            }
            if (segments[index].Text.Length > remaining)
            {
                break;
            }
            remaining -= segments[index].Text.Length;
        }
        Add(member, "pdf", segments);
    }
    private string Ocr(byte[] bytes)
    {
        recognizer ??= new PaddleTextRecognizer(settings.OcrLanguages, settings.MaxOcrImagePixels, settings.OcrThreads);
        var result = recognizer.Recognize(bytes);
        lastRecognition = result.Details;
        return result.Text;
    }
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && (bytes[0] == 0xff && bytes[1] == 0xfe || bytes[0] == 0xfe && bytes[1] == 0xff))
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.Unicode, true);
            return reader.ReadToEnd();
        }
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
    }
    private string Html(string text)
    {
        var timeout = TimeSpan.FromSeconds(settings.HtmlCleanupTimeoutSeconds);
        text = Regex.Replace(text, @"<(script|style)\b[^>]*>.*?</\1\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline, timeout);
        return WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", "\n", RegexOptions.None, timeout));
    }
}
