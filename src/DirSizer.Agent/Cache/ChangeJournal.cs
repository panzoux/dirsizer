using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DirSizer.Agent;

internal readonly record struct JournalMark(ulong JournalId, long Next);

internal interface IChangeJournal
{
    // The current end of the journal, or null when changes cannot be followed on this volume.
    JournalMark? Mark();

    // Reports the file and parent references of every change since the mark. False when any may have been missed.
    bool TryRead(JournalMark from, Action<ulong, ulong> change, out JournalMark to);
}

// The NTFS change journal, read without elevation. FSCTL_READ_UNPRIVILEGED_USN_JOURNAL leaves file names empty, so it
// only says which directories to list again. The volume is opened for each call and never held open.
internal sealed class UsnChangeJournal(string volumePath) : IChangeJournal
{
    private const uint FileTraverse = 0x20;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint QueryJournal = 0x000900F4;
    private const uint ReadUnprivilegedJournal = 0x000903AB;
    private const int RecordHeaderBytes = 60;

    private readonly byte[] _buffer = new byte[256 * 1024];

    public JournalMark? Mark()
    {
        using SafeFileHandle volume = Open();
        // Reading at the end also proves that this Windows version permits the unprivileged read.
        return TryQuery(volume, out ulong id, out _, out long next) && ReadOnce(volume, id, next) >= 8
            ? new JournalMark(id, next)
            : null;
    }

    public bool TryRead(JournalMark from, Action<ulong, ulong> change, out JournalMark to)
    {
        to = from;
        using SafeFileHandle volume = Open();
        if (!TryQuery(volume, out ulong id, out long first, out long end)
            || id != from.JournalId || from.Next < first || from.Next > end)
            return false;

        long next = from.Next;
        while (next < end)
        {
            int bytes = ReadOnce(volume, id, next);
            if (bytes < 8) return false;
            long following = BinaryPrimitives.ReadInt64LittleEndian(_buffer);
            if (following <= next || !TryParse(_buffer.AsSpan(8, bytes - 8), change)) return false;
            next = following;
        }
        to = new JournalMark(id, next);
        return true;
    }

    internal static bool TryParse(ReadOnlySpan<byte> records, Action<ulong, ulong> change)
    {
        while (records.Length > 0)
        {
            if (records.Length < RecordHeaderBytes) return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(records);
            if (length < RecordHeaderBytes || length > records.Length
                || BinaryPrimitives.ReadUInt16LittleEndian(records[4..]) != 2)
                return false;
            change(BinaryPrimitives.ReadUInt64LittleEndian(records[8..]), BinaryPrimitives.ReadUInt64LittleEndian(records[16..]));
            records = records[length..];
        }
        return true;
    }

    private SafeFileHandle Open() => CreateFileW(volumePath, FileTraverse, ShareAll, 0, OpenExisting, 0, 0);

    private static bool TryQuery(SafeFileHandle volume, out ulong id, out long first, out long next)
    {
        var output = new byte[80];
        bool ok = !volume.IsInvalid && DeviceIoControl(volume, QueryJournal, null, 0, output, output.Length, out int bytes, 0)
            && bytes >= 24;
        id = BinaryPrimitives.ReadUInt64LittleEndian(output);
        first = BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(8));
        next = BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(16));
        return ok;
    }

    // Returns the byte count, or -1. READ_USN_JOURNAL_DATA_V0: every reason, version 2 records, no waiting.
    private int ReadOnce(SafeFileHandle volume, ulong id, long start)
    {
        var input = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(input, start);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), id);
        return DeviceIoControl(volume, ReadUnprivilegedJournal, input, input.Length, _buffer, _buffer.Length, out int bytes, 0)
            ? bytes
            : -1;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation,
        uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputBytes,
        byte[] output, int outputBytes, out int returned, nint overlapped);
}
