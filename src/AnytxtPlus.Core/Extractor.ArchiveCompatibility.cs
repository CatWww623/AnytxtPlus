using System.Runtime.InteropServices;

namespace AnytxtPlus.Core;

public sealed partial class Extractor
{
    // 仅在首选解析器遇到已知格式差异时使用系统自带的 libarchive。
    private void ReadNativeArchive(string name, string member, MemoryStream compressed, int depth, bool rawXz)
    {
        var archive = archive_read_new();
        if (archive == 0)
        {
            throw new OutOfMemoryException();
        }
        var pin = GCHandle.Alloc(compressed.GetBuffer(), GCHandleType.Pinned);
        void Check(nint result)
        {
            if (result < 0)
            {
                throw new InvalidDataException(Marshal.PtrToStringUTF8(archive_error_string(archive)) ?? "归档读取失败。");
            }
        }
        try
        {
            if (rawXz)
            {
                Check(archive_read_support_filter_xz(archive));
                Check(archive_read_support_format_raw(archive));
            }
            else
            {
                Check(archive_read_support_format_tar(archive));
            }
            Check(archive_read_open_memory(archive, pin.AddrOfPinnedObject(), (nuint)compressed.Length));
            var before = documents.Count;
            int status;
            while ((status = archive_read_next_header(archive, out var entry)) != 1)
            {
                // 有的 PAX 条目仅在转换为系统代码页时产生警告，原始 UTF-8 路径仍然可读。
                var nameWarning = !rawXz && status == -20 && entry != 0 && archive_entry_pathname_utf8(entry) != 0 && Marshal.PtrToStringUTF8(archive_error_string(archive)) == "Pathname can't be converted from UTF-8 to current locale.";
                if (!nameWarning)
                {
                    Check(status);
                }
                using var stream = new ArchiveEntryStream(archive);
                if (rawXz)
                {
                    using var decoded = new MemoryStream();
                    ReadBoundedInto(stream, decoded, settings.MaxExpandedBytes);
                    ReadDecodedStream(name, member, decoded, depth);
                }
                else if (archive_entry_filetype(entry) == 0x8000 && archive_entry_hardlink(entry) == 0)
                {
                    var key = Marshal.PtrToStringUTF8(archive_entry_pathname_utf8(entry)) ?? "";
                    ProcessEntry(key, false, archive_entry_size(entry), () => stream, name, member, depth);
                }
            }
            if (documents.Count == before)
            {
                Add(member, Extension(name), []);
            }
        }
        finally
        {
            archive_read_free(archive);
            pin.Free();
        }
    }
    private sealed class ArchiveEntryStream(nint archive) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var target = offset == 0 ? buffer : new byte[count];
            var length = archive_read_data(archive, target, (nuint)count);
            if (length < 0)
            {
                throw new InvalidDataException(Marshal.PtrToStringUTF8(archive_error_string(archive)));
            }
            if (offset != 0)
            {
                Buffer.BlockCopy(target, 0, buffer, offset, (int)length);
            }
            return (int)length;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint archive_read_new();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_support_filter_xz(nint archive);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_support_format_raw(nint archive);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_support_format_tar(nint archive);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_open_memory(nint archive, nint buffer, nuint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_next_header(nint archive, out nint entry);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint archive_read_data(nint archive, [Out] byte[] buffer, nuint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint archive_error_string(nint archive);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int archive_read_free(nint archive);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint archive_entry_filetype(nint entry);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long archive_entry_size(nint entry);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint archive_entry_hardlink(nint entry);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("archiveint.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint archive_entry_pathname_utf8(nint entry);
}
