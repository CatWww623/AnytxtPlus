using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models.Local;

namespace AnytxtPlus.Core;

public sealed record RecognitionDetails(string Engine, string Version, string Model, double? MeanConfidence, int OrientationCorrectionDegrees = 0);
public sealed record RecognizedText(string Text, RecognitionDetails Details);

public interface ILocalTextRecognizer : IDisposable
{
    RecognizedText Recognize(byte[] bytes);
}

public sealed class PaddleTextRecognizer : ILocalTextRecognizer
{
    public const string Revision = "PaddleOCR-3.3.1-MKL3.3.1.70-OpenCV4.11.0.20250507-LocalV5-3.0.0-pipeline5";
    private readonly PaddleOcrAll engine;
    private readonly string modelName;
    private readonly int maxImagePixels;
    public PaddleTextRecognizer(string languages, int maxImagePixels = Settings.DefaultImagePixels, int threads = Settings.DefaultOcrThreads)
    {
        if (languages is not ("eng" or "chi_sim" or "chi_sim+eng"))
        {
            throw new ArgumentException("识别语言配置无效，请使用内置中英文模式。");
        }
        // 兼容旧语言配置，统一使用已验证同时覆盖中英文的内置模型。
        modelName = "PP-OCRv5-ChineseEnglish";
        this.maxImagePixels = maxImagePixels;
        // 只使用自带本地模型；限制计算线程，避免后台识别抢占所有处理器资源。
        engine = new PaddleOcrAll(LocalFullModels.ChineseV5, PaddleDevice.OneDnn(cacheCapacity: 1, cpuMathThreadCount: threads)) { AllowRotateDetection = true, Enable180Classification = false };
    }
    public RecognizedText Recognize(byte[] bytes)
    {
        using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (image.Empty())
        {
            throw new InvalidDataException("无法读取图片内容。");
        }
        var pixels = (long)image.Width * image.Height;
        if (pixels > maxImagePixels)
        {
            throw new InvalidDataException($"图片有 {pixels:N0} 像素，超过当前 {maxImagePixels:N0} 像素上限。");
        }
        using var content = TrimWhiteMargins(image);
        var result = engine.Run(content);
        var confidence = Confidence(result);
        var orientation = 0;
        if (confidence < 0.90)
        {
            var baselineLength = Math.Max(1, result.Text.Count(char.IsLetterOrDigit));
            var quality = confidence;
            foreach (var (rotation, degrees) in new[] { (RotateFlags.Rotate90Clockwise, 90), (RotateFlags.Rotate180, 180), (RotateFlags.Rotate90Counterclockwise, 270) })
            {
                using var rotated = new Mat();
                Cv2.Rotate(content, rotated, rotation);
                var candidate = engine.Run(rotated);
                var candidateConfidence = Confidence(candidate);
                baselineLength = Math.Max(baselineLength, candidate.Text.Count(char.IsLetterOrDigit));
                quality = confidence * Math.Min(1, result.Text.Count(char.IsLetterOrDigit) / (double)baselineLength);
                // 防止仅识别出一个高分字符的方向覆盖完整的一行文字。
                var candidateQuality = candidateConfidence * Math.Min(1, candidate.Text.Count(char.IsLetterOrDigit) / (double)baselineLength);
                if (candidateQuality > quality + 0.01)
                {
                    result = candidate;
                    confidence = candidateConfidence;
                    orientation = degrees;
                    quality = candidateQuality;
                }
            }
        }
        return new(result.Text, new("PaddleOCR", "3.3.1 / MKL 3.3.1.70 / OpenCV 4.11.0 / LocalV5 3.0.0 / pipeline5", modelName, confidence, orientation));
    }
    private static Mat TrimWhiteMargins(Mat image)
    {
        // 扫描页的大面积白边会使检测阶段缩小文字，先裁掉外部白边，保留内部排版。
        using var gray = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, mask, 245, 255, ThresholdTypes.BinaryInv);
        var ink = Cv2.BoundingRect(mask);
        if (ink.Width == 0 || ink.Height == 0)
        {
            return image.Clone();
        }
        var left = Math.Max(0, ink.X - 24);
        var top = Math.Max(0, ink.Y - 24);
        var right = Math.Min(image.Width, ink.Right + 24);
        var bottom = Math.Min(image.Height, ink.Bottom + 24);
        using var region = new Mat(image, new Rect(left, top, right - left, bottom - top));
        return region.Clone();
    }
    private static double Confidence(PaddleOcrResult result)
    {
        var length = result.Regions.Sum(r => r.Text.Length);
        // 个别区域会返回非有限分值。保留其文字，以零分计入整页置信度。
        return length == 0 ? 0 : result.Regions.Sum(r => double.IsFinite(r.Score) ? Math.Clamp((double)r.Score, 0, 1) * r.Text.Length : 0) / length;
    }
    public void Dispose()
    {
        engine.Dispose();
    }
}
