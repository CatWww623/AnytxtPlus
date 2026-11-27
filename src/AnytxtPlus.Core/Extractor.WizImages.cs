using System.IO.Compression;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AnytxtPlus.Core;

public sealed partial class Extractor
{
    private static readonly Regex WizChineseSpacing = new(@"(?<=[\u3400-\u9fff])[ \t]+(?=[\u3400-\u9fff])", RegexOptions.CultureInvariant);
    private string ReadWizImages(ZipArchive package, List<string> references, List<Segment> segments)
    {
        var language = new Language(settings.OcrLanguages == "eng" ? "en-US" : "zh-Hans-CN");
        var engine = OcrEngine.TryCreateFromLanguage(language);
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var remaining = Math.Max(0, settings.MaxTextChars - totalText - segments[0].Text.Length);
        foreach (var reference in references)
        {
            var path = Uri.UnescapeDataString(reference.Split('?', '#')[0]).Replace('\\', '/');
            while (path.StartsWith("./", StringComparison.Ordinal))
            {
                path = path[2..];
            }
            if (!seen.Add(path))
            {
                continue;
            }
            if (seen.Count > settings.MaxArchiveDocuments)
            {
                problems.Add("图片数量超过归档条数上限。");
                break;
            }
            var index = seen.Count;
            if (path.Length == 0 || path.StartsWith('/') || path.Contains(':') || path.Split('/').Contains("..") || package.GetEntry(path) is not { } entry)
            {
                problems.Add($"第 {index} 张图片没有可读取的笔记内资源。");
                continue;
            }
            try
            {
                using var input = entry.Open();
                var bytes = Bounded(input, settings.MaxFileBytes);
                var before = segments.Count;
                foreach (var segment in RecognizeWizImage(bytes, engine, index))
                {
                    if (!CollectSegment(segments, segment, ref remaining))
                    {
                        return string.Join(" ", problems);
                    }
                }
                if (before == segments.Count)
                {
                    problems.Add($"第 {index} 张图片未识别到文字。");
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                problems.Add($"第 {index} 张图片处理失败：{ex.Message}");
            }
        }
        return string.Join(" ", problems);
    }
    private IEnumerable<Segment> RecognizeWizImage(byte[] bytes, OcrEngine? engine, int imageIndex)
    {
        using var memory = new MemoryStream(bytes, writable: false);
        using var input = memory.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(input).AsTask().GetAwaiter().GetResult();
        var pixels = (long)decoder.PixelWidth * decoder.PixelHeight;
        if (pixels > settings.MaxOcrImagePixels)
        {
            throw new InvalidDataException($"图片有 {pixels:N0} 像素，超过当前 {settings.MaxOcrImagePixels:N0} 像素上限。");
        }
        var width = Math.Min(decoder.PixelWidth, OcrEngine.MaxImageDimension);
        var height = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * (double)width / decoder.PixelWidth));
        // 条带上下各多读 96 像素，让跨界的字保持完整。按行中心归属到唯一条带。
        var overlap = engine == null ? 0u : 96u;
        var step = Math.Min(1536u, OcrEngine.MaxImageDimension - 2 * overlap);
        for (uint top = 0; top < height; top += step)
        {
            var end = Math.Min(height, top + step);
            var start = top > overlap ? top - overlap : 0;
            var bottom = Math.Min(height, end + overlap);
            var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height, Bounds = new BitmapBounds { X = 0, Y = start, Width = width, Height = bottom - start } };
            using var tile = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            string text;
            RecognitionDetails? details;
            if (engine != null)
            {
                var result = engine.RecognizeAsync(tile).AsTask().GetAwaiter().GetResult();
                var lines = new List<string>();
                foreach (var line in result.Lines.Where(l => l.Words.Count > 0))
                {
                    var center = start + (line.Words.Min(w => w.BoundingRect.Top) + line.Words.Max(w => w.BoundingRect.Bottom)) / 2;
                    if (center >= top && center < end)
                    {
                        lines.Add(WizChineseSpacing.Replace(line.Text, ""));
                    }
                }
                text = string.Join("\n", lines);
                details = new("Windows OCR", Environment.OSVersion.Version.ToString(), engine.RecognizerLanguage.LanguageTag, null);
            }
            else
            {
                using var encoded = new MemoryStream();
                using var output = encoded.AsRandomAccessStream();
                var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask().GetAwaiter().GetResult();
                encoder.SetSoftwareBitmap(tile);
                encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
                text = Ocr(encoded.ToArray());
                details = lastRecognition;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                yield return new($"图片 {imageIndex} · 第 {top / step + 1} 段", text.Trim(), details);
            }
        }
    }
}
