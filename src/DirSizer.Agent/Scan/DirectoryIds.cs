using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DirSizer.Agent;

internal interface IIdentifyingEnumerator : IDirectoryEnumerator
{
    // The NTFS file reference of the directory read last. Valid after a complete read.
    ulong DirectoryId { get; }
}

// Lists a directory and identifies it through the same handle, so the two cannot refer to different directories.
internal sealed class IdentifyingEnumerator() : BufferedEnumerator(BufferKiB, NameOffset(EntryClass.Full)), IIdentifyingEnumerator
{
    private const int BufferKiB = 64;
    private const int FullDirectoryInfo = 14;
    private const int FullDirectoryRestartInfo = 15;

    public ulong DirectoryId { get; private set; }

    protected override int Query(nint handle, bool first, out int bytes)
    {
        bytes = Buffer.Length;
        if (first)
        {
            if (!TryGetId(handle, out ulong id)) return Marshal.GetLastPInvokeError();
            DirectoryId = id;
        }
        return GetFileInformationByHandleEx(handle, first ? FullDirectoryRestartInfo : FullDirectoryInfo, ref Buffer[0],
            (uint)Buffer.Length) ? 0 : Marshal.GetLastPInvokeError();
    }

    internal static ulong? Identify(string extendedPath)
    {
        nint handle = DirectoryHandle.Open(extendedPath, out int error);
        if (error != 0) return null;
        try
        {
            return TryGetId(handle, out ulong id) ? id : null;
        }
        finally
        {
            DirectoryHandle.Close(handle);
        }
    }

    private static bool TryGetId(nint handle, out ulong id)
    {
        // BY_HANDLE_FILE_INFORMATION ends with the high and low halves of the file index.
        var information = new byte[52];
        bool ok = GetFileInformationByHandle(handle, ref information[0]);
        id = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(information.AsSpan(44)) << 32
            | BinaryPrimitives.ReadUInt32LittleEndian(information.AsSpan(48));
        return ok;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(nint file, ref byte information);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(nint file, int informationClass, ref byte information, uint bytes);
}
