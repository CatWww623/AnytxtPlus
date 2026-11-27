using System.Text.Json;

namespace AnytxtPlus.Core;

internal sealed class PdfWorkerOutput
{
    private sealed record NativePages(List<Segment> Pages, SortedSet<int> Pending, int Budget);
    private sealed record RecognizedPage(int Number, Segment Content);
    private NativePages? native;

    internal static void WriteNative(TextWriter? writer, List<Segment> pages, SortedSet<int> pending, int budget)
    {
        if (writer != null)
        {
            WriteFrame(writer, 'N', new NativePages(pages, pending, budget));
        }
    }
    internal static void WritePage(TextWriter? writer, int number, Segment content)
    {
        if (writer != null)
        {
            WriteFrame(writer, 'P', new RecognizedPage(number, content));
        }
    }
    private static void WriteFrame<T>(TextWriter writer, char kind, T value)
    {
        var payload = JsonSerializer.Serialize(value);
        writer.Write(kind);
        writer.Write(payload);
        // 行尾制表符是提交标记，忽略子进程被终止时只写出一部分的帧。
        writer.WriteLine('\t');
        writer.Flush();
    }
    internal async Task<string> Read(StreamReader reader, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith('{'))
            {
                return line;
            }
            if (!line.EndsWith('\t'))
            {
                continue;
            }
            if (line[0] == 'N')
            {
                native = JsonSerializer.Deserialize<NativePages>(line.AsSpan(1))!;
            }
            else if (line[0] == 'P' && native != null)
            {
                var page = JsonSerializer.Deserialize<RecognizedPage>(line.AsSpan(1))!;
                native.Pages[page.Number - 1] = page.Content;
                native.Pending.Remove(page.Number);
            }
        }
        return "";
    }
    internal Extraction Recover(string reason)
    {
        if (native == null)
        {
            throw new TimeoutException(reason);
        }
        var state = "已索引";
        var detail = "";
        if (native.Pending.Count > 0)
        {
            detail = reason + " 未完成文字识别的页码：" + string.Join("、", native.Pending) + "。";
            if (!native.Pages.Any(s => !string.IsNullOrWhiteSpace(s.Text)))
            {
                throw new TimeoutException(detail);
            }
            state = "部分索引";
        }
        var used = 0;
        return new([Extractor.FitText(new("", "pdf", native.Pages, state, detail), native.Budget, ref used)]);
    }
}
