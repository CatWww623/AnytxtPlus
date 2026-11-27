using Windows.Storage.Streams;

namespace AnytxtPlus.Core;

public static class PdfRenderer
{
    public static async Task<byte[]> Render(byte[] bytes, int pageIndex, int maxWidth = Settings.DefaultPdfRenderWidth)
    {
        using var input = new MemoryStream(bytes).AsRandomAccessStream();
        var document = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(input);
        using var page = document.GetPage((uint)pageIndex);
        using var output = new InMemoryRandomAccessStream();
        var width = (uint)Math.Min(maxWidth, Math.Max(1, page.Size.Width * 2));
        await page.RenderToStreamAsync(output, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = width });
        output.Seek(0);
        using var read = output.AsStreamForRead();
        using var memory = new MemoryStream();
        await read.CopyToAsync(memory);
        return memory.ToArray();
    }
}
