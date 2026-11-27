using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AnytxtPlus.Core;

public sealed record JournalPosition(ulong Id, long First, long Next);
public sealed record JournalEntry(ulong Id, ulong Parent, string Name, uint Attributes, long Usn, uint Reason)
{
    public bool Directory => (Attributes & 16) != 0;
    public bool Reparse => (Attributes & 1024) != 0;
}

// 仅通过公开的只读卷接口访问元数据，不创建、删除或修改系统变更日志。
public sealed class NtfsJournal : IDisposable
{
    private readonly SafeFileHandle volume;
    public string Root
    {
        get;
    }
    public NtfsJournal(string path)
    {
        Root = Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new IOException("目录没有本地卷。");
        var drive = new DriveInfo(Root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("自动断点增量需要可访问的本地 NTFS 卷。");
        }
        volume = CreateFileW(@"\\.\" + Root.TrimEnd('\\'), 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (volume.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法只读打开卷；需要具有卷读取权限的后台主机。");
        }
    }
    public JournalPosition Query()
    {
        var data = Control(0x900f4, [], 128);
        if (data.Length < 56)
        {
            throw new IOException("系统没有返回有效的变更日志状态。");
        }
        return new(U64(data, 0), Math.Max(I64(data, 8), I64(data, 24)), I64(data, 16));
    }
    public IEnumerable<JournalEntry> Enumerate(CancellationToken token)
    {
        var input = new byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), long.MaxValue);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte[] data;
            try
            {
                data = Control(0x900b3, input, 1024 * 1024);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 38)
            {
                yield break;
            }
            if (data.Length < 8)
            {
                throw new IOException("主文件表枚举返回了不完整的数据。");
            }
            foreach (var entry in Parse(data))
            {
                yield return entry;
            }
            var next = U64(data, 0);
            if (next <= U64(input, 0))
            {
                yield break;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(input, next);
            // 批量枚举之间主动让出处理器，避免首次发现长期占满单核。
            token.WaitHandle.WaitOne(4);
        }
    }
    public (long Next, List<JournalEntry> Entries) Read(JournalPosition position, long cursor)
    {
        var input = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(input, cursor);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), position.Id);
        var data = Control(0x900bb, input, 256 * 1024);
        if (data.Length < 8)
        {
            throw new IOException("变更日志返回了不完整的数据。");
        }
        return (I64(data, 0), Parse(data).ToList());
    }
    public string? Resolve(ulong id)
    {
        var descriptor = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, 24);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(8), id);
        using var file = OpenFileById(volume, descriptor, 0, 7, IntPtr.Zero, 0x02000000);
        if (file.IsInvalid)
        {
            return null;
        }
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(file, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            return null;
        }
        var path = buffer.ToString();
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }
    public static ulong IdOf(string path)
    {
        using var file = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        var info = new byte[52];
        if (file.IsInvalid || !GetFileInformationByHandle(file, info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(44)) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(48));
    }
    public static IEnumerable<JournalEntry> Parse(byte[] data)
    {
        for (var offset = 8; offset < data.Length;)
        {
            if (data.Length - offset < 60)
            {
                throw new IOException("变更记录被截断。");
            }
            var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)));
            var major = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4));
            if (length < 60 || length > data.Length - offset || major != 2)
            {
                throw new IOException("不支持或损坏的变更记录版本：" + major);
            }
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 56));
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 58));
            if (nameOffset < 60 || nameOffset + nameLength > length || nameLength % 2 != 0)
            {
                throw new IOException("变更记录的文件名范围无效。");
            }
            yield return new(U64(data, offset + 8), U64(data, offset + 16), Encoding.Unicode.GetString(data, offset + nameOffset, nameLength), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 52)), I64(data, offset + 24), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 40)));
            offset += length;
        }
    }
    private byte[] Control(uint code, byte[] input, int capacity)
    {
        var output = new byte[capacity];
        if (!DeviceIoControl(volume, code, input, input.Length, output, output.Length, out var returned, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return output[..returned];
    }
    private static ulong U64(byte[] value, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(offset));
    private static long I64(byte[] value, int offset) => BinaryPrimitives.ReadInt64LittleEndian(value.AsSpan(offset));
    public void Dispose() => volume.Dispose();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volume, byte[] descriptor, uint access, uint share, IntPtr security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, byte[] information);
}
