using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DirSizer.Agent;

internal interface IUsageProbe
{
    UsageProbeResult Read(string extendedPath);
}

internal enum UsageProbeStatus { MetadataUnavailable, Success, OpenFailed, ChangedType }

internal readonly record struct UsageFileId(ulong VolumeSerialNumber, ulong Low, ulong High);

internal readonly record struct UsageProbeResult(
    UsageProbeStatus Status, long? LogicalBytes = null, long? AllocatedBytes = null,
    uint? LinkCount = null, UsageFileId? FileId = null, int OpenError = 0);

internal sealed class NtfsUsageProbe(IUsageFileApi fileApi) : IUsageProbe
{
    internal NtfsUsageProbe() : this(new Win32UsageFileApi()) { }

    public UsageProbeResult Read(string extendedPath)
    {
        using SafeFileHandle handle = fileApi.OpenForAttributes(extendedPath, out int openError);
        if (handle.IsInvalid)
            return new(UsageProbeStatus.OpenFailed, OpenError: openError);

        if (!fileApi.TryReadAttributes(handle, out FileAttributes attributes))
            return new(UsageProbeStatus.MetadataUnavailable);

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return new(UsageProbeStatus.ChangedType);

        if (!fileApi.TryReadStandardInfo(handle, out UsageStandardInfo standard))
            return new(UsageProbeStatus.MetadataUnavailable);

        if (standard.IsDirectory)
            return new(UsageProbeStatus.ChangedType);

        if (standard.LogicalBytes < 0)
            return new(UsageProbeStatus.MetadataUnavailable);

        if (standard.AllocatedBytes < 0 || standard.LinkCount == 0)
            return new(UsageProbeStatus.MetadataUnavailable, standard.LogicalBytes);

        long allocated = standard.AllocatedBytes;
        if ((attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0
            && (!fileApi.TryReadCompressedSize(handle, out allocated) || allocated < 0))
            return new(UsageProbeStatus.MetadataUnavailable, standard.LogicalBytes);

        UsageFileId? id = null;
        if (standard.LinkCount > 1)
        {
            if (!fileApi.TryReadFileId(handle, out UsageFileId fileId))
                return new(UsageProbeStatus.MetadataUnavailable, standard.LogicalBytes);
            id = fileId;
        }

        return new(UsageProbeStatus.Success, standard.LogicalBytes, allocated, standard.LinkCount, id);
    }
}

internal readonly record struct UsageStandardInfo(
    long LogicalBytes, long AllocatedBytes, uint LinkCount, bool IsDirectory = false);

internal interface IUsageFileApi
{
    SafeFileHandle OpenForAttributes(string extendedPath, out int error);
    bool TryReadAttributes(SafeFileHandle handle, out FileAttributes attributes);
    bool TryReadStandardInfo(SafeFileHandle handle, out UsageStandardInfo standard);
    bool TryReadCompressedSize(SafeFileHandle handle, out long compressedFileSize);
    bool TryReadFileId(SafeFileHandle handle, out UsageFileId id);
}

internal sealed class Win32UsageFileApi : IUsageFileApi
{
    private const uint FileReadAttributes = 0x00000080;
    private const uint ShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    public SafeFileHandle OpenForAttributes(string extendedPath, out int error)
    {
        // BACKUP_SEMANTICS allows attribute queries if a listed file was replaced by a directory.
        SafeFileHandle handle = CreateFileW(extendedPath, FileReadAttributes, ShareReadWriteDelete, 0,
            OpenExisting, OpenReparsePoint | BackupSemantics, 0);
        error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return handle;
    }

    public bool TryReadAttributes(SafeFileHandle handle, out FileAttributes attributes)
    {
        bool succeeded = GetAttributes(handle, FileInfoClass.FileAttributeTagInfo, out FileAttributeTagInfo data,
            FileAttributeTagInfo.Size);
        attributes = data.Attributes;
        return succeeded;
    }

    public bool TryReadStandardInfo(SafeFileHandle handle, out UsageStandardInfo standard)
    {
        bool succeeded = GetStandardInfo(handle, FileInfoClass.FileStandardInfo, out FileStandardInfo data,
            FileStandardInfo.Size);
        standard = new(data.EndOfFile, data.AllocationSize, data.NumberOfLinks, data.Directory != 0);
        return succeeded;
    }

    public bool TryReadCompressedSize(SafeFileHandle handle, out long compressedFileSize)
    {
        bool succeeded = GetCompressionInfo(handle, FileInfoClass.FileCompressionInfo, out FileCompressionInfo data,
            FileCompressionInfo.Size);
        compressedFileSize = data.CompressedFileSize;
        return succeeded;
    }

    public bool TryReadFileId(SafeFileHandle handle, out UsageFileId id)
    {
        bool succeeded = GetIdInfo(handle, FileInfoClass.FileIdInfo, out FileIdInfo data, FileIdInfo.Size);
        id = new(data.VolumeSerialNumber, data.FileIdLow, data.FileIdHigh);
        return succeeded;
    }

    private enum FileInfoClass
    {
        FileStandardInfo = 1,
        FileCompressionInfo = 8,
        FileAttributeTagInfo = 9,
        FileIdInfo = 18
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public const uint Size = 8;
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public const uint Size = 24;
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Explicit, Size = (int)FileCompressionInfo.Size)]
    private struct FileCompressionInfo
    {
        public const uint Size = 16;
        [FieldOffset(0)] public long CompressedFileSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public const uint Size = 24;
        public ulong VolumeSerialNumber;
        // FILE_ID_128 is an opaque 16-byte value. Keep both words as returned.
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint securityAttributes,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle, FileInfoClass infoClass,
        out FileAttributeTagInfo data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, FileInfoClass infoClass,
        out FileStandardInfo data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCompressionInfo(SafeFileHandle handle, FileInfoClass infoClass,
        out FileCompressionInfo data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdInfo(SafeFileHandle handle, FileInfoClass infoClass,
        out FileIdInfo data, uint size);
}
