using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cslive.Running;

/// <summary>Windows のジャンクション。フォルダーにしか使えないが、シンボリックリンクと違って、作るのに特別な権限がいらない。</summary>
internal static partial class WindowsJunction
{
    private const uint GenericWrite = 0x40000000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint SetReparsePoint = 0x000900A4;
    private const uint MountPointTag = 0xA0000003;

    public static void Create(string path, string target)
    {
        Directory.CreateDirectory(path);
        try
        {
            byte[] data = CreateData(target);
            using SafeFileHandle handle = CreateFile(path, GenericWrite, ShareAll, 0, OpenExisting, OpenReparsePoint | BackupSemantics, 0);
            if (handle.IsInvalid || !DeviceIoControl(handle, SetReparsePoint, data, data.Length, 0, 0, out _, 0))
            {
                throw new IOException(new Win32Exception().Message);
            }
        }
        catch
        {
            Directory.Delete(path);
            throw;
        }
    }

    /// <summary>REPARSE_DATA_BUFFER の MountPointReparseBuffer。</summary>
    private static byte[] CreateData(string target)
    {
        const int HeaderLength = 8;
        const int NamesOffset = 16;
        byte[] actual = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] shown = Encoding.Unicode.GetBytes(target);
        byte[] data = new byte[NamesOffset + actual.Length + sizeof(char) + shown.Length + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(data, MountPointTag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - HeaderLength));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)actual.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(actual.Length + sizeof(char)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)shown.Length);
        actual.CopyTo(data, NamesOffset);
        shown.CopyTo(data, NamesOffset + actual.Length + sizeof(char));
        return data;
    }

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);
}
