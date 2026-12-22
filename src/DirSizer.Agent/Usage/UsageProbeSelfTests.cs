using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DirSizer.Agent;

internal static class UsageProbeSelfTests
{
    private const string TestPath = @"\\?\C:\Work\usage\data.bin";

    private const int ErrorSharingViolation = 32;

    internal static void Run()
    {
        var id = new UsageFileId(0xfedcba9876543210, 0x8877665544332211, 0xaabbccddeeff0011);
        CheckRead("normal allocation and logical size both exceed 4 GiB",
            new() { Standard = new(4_294_967_301, 4_294_971_392, 1) },
            new(UsageProbeStatus.Success, 4_294_967_301, 4_294_971_392, 1), "open", "attributes", "standard");
        CheckRead("zero allocation and logical size are valid",
            new() { Standard = new(0, 0, 1) }, new(UsageProbeStatus.Success, 0, 0, 1),
            "open", "attributes", "standard");
        CheckRead("compressed files use the compression query",
            new() { Attributes = FileAttributes.Compressed, CompressedSize = 2_049 },
            new(UsageProbeStatus.Success, 100, 2_049, 1), "open", "attributes", "standard", "compression");
        CheckRead("sparse files use the compression query, including zero",
            new() { Attributes = FileAttributes.SparseFile, CompressedSize = 0 },
            new(UsageProbeStatus.Success, 100, 0, 1), "open", "attributes", "standard", "compression");
        CheckRead("large sparse allocation remains 64-bit",
            new()
            {
                Attributes = FileAttributes.SparseFile,
                Standard = new(8_589_934_592, 8_589_934_592, 1),
                CompressedSize = 4_294_971_392
            },
            new(UsageProbeStatus.Success, 8_589_934_592, 4_294_971_392, 1),
            "open", "attributes", "standard", "compression");
        CheckRead("hard links include the full volume serial and file ID",
            new() { Standard = new(100, 4_096, 3), Id = id }, new(UsageProbeStatus.Success, 100, 4_096, 3, id),
            "open", "attributes", "standard", "id");
        Check(id != (id with { VolumeSerialNumber = 1 }) && id != (id with { Low = 1 }) && id != (id with { High = 1 }),
            "ID equality uses every word");

        CheckRead("sharing violation leaves logical length to enumeration",
            new() { OpenError = ErrorSharingViolation }, new(UsageProbeStatus.OpenFailed, OpenError: ErrorSharingViolation),
            "open");
        CheckRead("attribute query failure",
            new() { FailAt = "attributes" }, new(UsageProbeStatus.MetadataUnavailable), "open", "attributes");
        CheckRead("standard query failure",
            new() { FailAt = "standard" }, new(UsageProbeStatus.MetadataUnavailable), "open", "attributes", "standard");
        CheckRead("negative logical length",
            new() { Standard = new(-1, 4_096, 1) }, new(UsageProbeStatus.MetadataUnavailable),
            "open", "attributes", "standard");
        CheckRead("negative allocation retains the handle's logical length",
            new() { Standard = new(100, -1, 1) }, new(UsageProbeStatus.MetadataUnavailable, 100),
            "open", "attributes", "standard");
        CheckRead("zero links leave allocation unknown",
            new() { Standard = new(100, 4_096, 0) }, new(UsageProbeStatus.MetadataUnavailable, 100),
            "open", "attributes", "standard");
        CheckRead("compression query failure leaves allocation unknown",
            new() { Attributes = FileAttributes.Compressed, FailAt = "compression" },
            new(UsageProbeStatus.MetadataUnavailable, 100), "open", "attributes", "standard", "compression");
        CheckRead("negative compressed size leaves allocation unknown",
            new() { Attributes = FileAttributes.SparseFile, CompressedSize = -1 },
            new(UsageProbeStatus.MetadataUnavailable, 100), "open", "attributes", "standard", "compression");
        CheckRead("ID query failure leaves allocation unknown",
            new() { Standard = new(100, 4_096, 2), FailAt = "id" }, new(UsageProbeStatus.MetadataUnavailable, 100),
            "open", "attributes", "standard", "id");

        CheckRead("a path replaced by a reparse point is excluded",
            new() { Attributes = FileAttributes.ReparsePoint }, new(UsageProbeStatus.ChangedType), "open", "attributes");
        CheckRead("a path replaced by a directory is excluded",
            new() { Attributes = FileAttributes.Directory }, new(UsageProbeStatus.ChangedType), "open", "attributes");
        CheckRead("standard information also detects a directory",
            new() { Standard = new(0, 0, 1, IsDirectory: true) }, new(UsageProbeStatus.ChangedType),
            "open", "attributes", "standard");
    }

    internal static UsageProbeResult RunRealNtfs(string artifactsPath)
    {
        Check(RootValidation.Validate(artifactsPath, out RootPath artifacts) is null,
            "real fixture parent exists on a local drive without reparse points");
        Check(new DriveInfo(artifacts.Display[..3]).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase),
            "real fixture volume is NTFS");

        string name = $"agent-d01-{Guid.NewGuid():N}";
        string fixture = Path.Combine(artifacts.Display, name);
        string path = Path.Combine(fixture, "normal.bin");
        Check(!Directory.Exists(fixture), "real fixture directory is fresh");
        Directory.CreateDirectory(fixture);
        bool createdFile = false;
        try
        {
            const int length = 128 * 1024 + 1;
            using (var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdFile = true;
                writer.Write(new byte[length]);
            }

            FileAttributes special = FileAttributes.ReparsePoint | FileAttributes.Compressed | FileAttributes.SparseFile;
            Check((File.GetAttributes(path) & special) == 0, "real fixture is an ordinary file");

            ReferenceStandardInfo reference;
            const int fileStandardInformation = 5;
            using (SafeFileHandle expectedHandle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                int status = NtQueryInformationFile(expectedHandle, out _, out reference,
                    (uint)Marshal.SizeOf<ReferenceStandardInfo>(), fileStandardInformation);
                Check(status == 0, $"independent standard information query returned 0x{status:x8}");
            }
            Check(reference.EndOfFile == length && reference.AllocationSize > 0 && reference.NumberOfLinks == 1,
                "reference returns the expected normal-file metadata");

            var probe = new NtfsUsageProbe();
            string extendedFixture = Path.Combine(artifacts.Extended, name);
            UsageProbeResult result = probe.Read(Path.Combine(extendedFixture, "normal.bin"));
            Check(result == new UsageProbeResult(UsageProbeStatus.Success, reference.EndOfFile,
                reference.AllocationSize, reference.NumberOfLinks), "real normal-file probe agrees with independent NTFS query");
            Check(probe.Read(extendedFixture) == new UsageProbeResult(UsageProbeStatus.ChangedType),
                "real directory opens for attribute recheck and is excluded");
            return result;
        }
        finally
        {
            if (createdFile)
                File.Delete(path);
            Directory.Delete(fixture);
        }
    }

    private static void CheckRead(string description, FakeFileApi fileApi, UsageProbeResult expected, params string[] calls)
    {
        UsageProbeResult observed = new NtfsUsageProbe(fileApi).Read(TestPath);
        Check(observed == expected, $"{description}. Expected {expected}, got {observed}");
        Check(fileApi.Calls.ToArray().AsSpan().SequenceEqual(calls), $"{description}. Native calls");
        Check(fileApi.Handle!.IsClosed, $"{description}. Handle disposed");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Usage probe check failed ({description}).");
    }

    private sealed class FakeFileApi : IUsageFileApi
    {
        internal FileAttributes Attributes { get; init; } = FileAttributes.Normal;
        internal UsageStandardInfo Standard { get; init; } = new(100, 4_096, 1);
        internal long CompressedSize { get; init; }
        internal UsageFileId Id { get; init; }
        internal int OpenError { get; init; }
        internal string? FailAt { get; init; }
        internal SafeFileHandle? Handle { get; private set; }
        internal List<string> Calls { get; } = [];

        public SafeFileHandle OpenForAttributes(string extendedPath, out int error)
        {
            Check(extendedPath == TestPath && Handle is null, "open the original path exactly once");
            Calls.Add("open");
            error = OpenError;
            Handle = new SafeFileHandle(error == 0 ? (nint)123 : (nint)(-1), ownsHandle: false);
            return Handle;
        }

        public bool TryReadAttributes(SafeFileHandle handle, out FileAttributes attributes)
        {
            attributes = Attributes;
            return RecordQuery(handle, "attributes");
        }

        public bool TryReadStandardInfo(SafeFileHandle handle, out UsageStandardInfo standard)
        {
            standard = Standard;
            return RecordQuery(handle, "standard");
        }

        public bool TryReadCompressedSize(SafeFileHandle handle, out long compressedFileSize)
        {
            compressedFileSize = CompressedSize;
            return RecordQuery(handle, "compression");
        }

        public bool TryReadFileId(SafeFileHandle handle, out UsageFileId id)
        {
            id = Id;
            return RecordQuery(handle, "id");
        }

        private bool RecordQuery(SafeFileHandle handle, string query)
        {
            Check(ReferenceEquals(handle, Handle) && !handle.IsInvalid && !handle.IsClosed,
                "every query uses the same open handle");
            Calls.Add(query);
            return FailAt != query;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReferenceStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock statusBlock,
        out ReferenceStandardInfo data, uint size, int infoClass);
}
