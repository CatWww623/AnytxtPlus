using System.Runtime.InteropServices;
using System.Text;

namespace AnytxtPlus.Core;

public static class LegacyFilter
{
    private const string LimitMessage = "系统过滤器文字量超过限制。";
    internal const string TextLimitError = nameof(InvalidDataException) + "：" + LimitMessage;
    [DllImport("query.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int LoadIFilter(string path, IntPtr outer, out IFilter filter);
    [ComImport, Guid("89BCB740-6119-101A-BCB7-00DD010655AF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFilter
    {
        [PreserveSig] int Init(uint flags, uint count, IntPtr attributes, out uint result);
        [PreserveSig] int GetChunk(out Chunk chunk);
        [PreserveSig] int GetText(ref uint count, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer);
        [PreserveSig] int GetValue(ref IntPtr value);
        [PreserveSig] int BindRegion(IntPtr region, ref Guid id, ref IntPtr result);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Property
    {
        public uint Kind;
        public IntPtr Value;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FullProperty
    {
        public Guid Set;
        public Property Spec;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Chunk
    {
        public uint Id;
        public uint Break;
        public uint Flags;
        public uint Locale;
        public FullProperty Attribute;
        public uint Source;
        public uint Start;
        public uint Length;
    }
    public static string ExtractBytes(byte[] bytes, string extension, int maxTextChars = Settings.DefaultTextChars, bool keepPrefix = false)
    {
        // 系统过滤器要求文件名，临时文件只写入本产品自己的缓存目录。
        var directory = Path.Combine(Path.GetTempPath(), "AnytxtPlus-extract");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) + extension);
        File.WriteAllBytes(path, bytes);
        var result = LoadIFilter(path, IntPtr.Zero, out var filter);
        if (result < 0 || filter == null)
        {
            throw new NotSupportedException("该旧版或专有格式需要已安装的 Windows 内容过滤器，当前不可用。临时输入保留在产品缓存中。");
        }
        try
        {
            Marshal.ThrowExceptionForHR(filter.Init(0x19, 0, IntPtr.Zero, out _));
            var text = new StringBuilder();
            while ((result = filter.GetChunk(out var chunk)) == 0)
            {
                if ((chunk.Flags & 1) == 0)
                {
                    continue;
                }
                while (true)
                {
                    uint count = 4096;
                    var buffer = new StringBuilder((int)count);
                    var code = filter.GetText(ref count, buffer);
                    if (code < 0)
                    {
                        break;
                    }
                    text.Append(buffer.ToString());
                    if (text.Length > maxTextChars)
                    {
                        if (keepPrefix)
                        {
                            return text.ToString(0, maxTextChars + 1);
                        }
                        throw new InvalidDataException(LimitMessage);
                    }
                    if (code != 0)
                    {
                        break;
                    }
                }
                text.AppendLine();
                if (text.Length > maxTextChars)
                {
                    if (keepPrefix)
                    {
                        return text.ToString(0, maxTextChars + 1);
                    }
                    throw new InvalidDataException(LimitMessage);
                }
            }
            return text.ToString();
        }
        finally
        {
            Marshal.ReleaseComObject(filter);
        }
    }
}
