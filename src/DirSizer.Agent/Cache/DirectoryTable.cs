namespace DirSizer.Agent;

// One listed directory of an index: its NTFS file reference, the ignore rules used, and where its entries are.
internal sealed record DirectoryRecord(
    string Path, ulong Id, IgnoreRules? Inherited, IgnoreRules? Rules, string? IgnoreText, bool IsRepository, int Start, int Count)
{
    // Object, two hash entries and their slack.
    private const long FixedBytes = 200;

    internal long Bytes => FixedBytes + (IgnoreText is null ? 0 : EntryIndex.StringBytes(IgnoreText));
}

internal sealed class DirectoryTable(JournalMark mark, HashSet<ulong> ancestors, IgnoreRules? outerRules, string outerSignature)
{
    private readonly Dictionary<string, DirectoryRecord> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, DirectoryRecord> _byId = [];

    // Every change before this journal position is already in the index.
    internal JournalMark Mark { get; set; } = mark;
    internal HashSet<ulong> Ancestors { get; } = ancestors;
    internal IgnoreRules? OuterRules { get; } = outerRules;
    internal string OuterSignature { get; } = outerSignature;
    internal DirectoryRecord Root => _byPath[""];

    internal DirectoryRecord? Find(string path) => _byPath.GetValueOrDefault(path);
    internal bool Contains(ulong id) => _byId.ContainsKey(id);

    internal void Add(DirectoryRecord record)
    {
        _byPath.Add(record.Path, record);
        // A directory moved during the scan can be listed twice. Its journal record forces both places to be read again.
        _byId[record.Id] = record;
    }
}
