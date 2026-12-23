namespace DirSizer.Agent;

// One traversal at a time. Relative directories are empty for the validated root or come from an emitted Entry.
internal sealed class DirectoryTraversal(
    RootPath root, IDirectoryEnumerator enumerator, bool excludeDirectoryNames, CancellationToken stop,
    Func<string, string?>? readIgnoreFile = null, IgnoreRules? outerRules = null) : IEntrySink
{
    private const int MaxDepth = 256;

    private string _relativeDirectory = "";
    private int _depth;
    private Action<Entry>? _accept;
    private bool _sawRepository;
    private bool _sawIgnoreFile;

    internal int Skipped { get; private set; }
    internal long SkippedReparse { get; private set; }

    internal string GetExtendedPath(string relativePath) => relativePath.Length == 0
        ? root.Extended
        : string.Concat(root.Extended, "\\", relativePath.Replace('/', '\\'));

    internal ReadResult ReadDirectory(string relativeDirectory, int depth, Action<Entry> accept)
    {
        stop.ThrowIfCancellationRequested();
        _relativeDirectory = relativeDirectory;
        _depth = depth;
        _accept = accept;
        try
        {
            ReadResult result = enumerator.Read(GetExtendedPath(relativeDirectory), this);
            stop.ThrowIfCancellationRequested();
            if (depth != 0 && result.Outcome != ReadOutcome.Complete)
                Skipped = checked(Skipped + 1);
            return result;
        }
        finally
        {
            _accept = null;
        }
    }

    internal ScanReport VisitTree(string relativeDirectory, int depth, Action<Entry> accept, string under = ".")
    {
        var pending = new Stack<(string RelativePath, int Depth, IgnoreRules? Rules)>();
        pending.Push((relativeDirectory, depth, outerRules));
        int childDepth = 0;
        IgnoreRules? rules = null;
        void AcceptAndQueue(Entry entry)
        {
            accept(entry);
            if (entry.IsDirectory && !entry.Excluded && UnderScope.IsOnPath(entry.RelativePath, under))
                pending.Push((entry.RelativePath, childDepth, rules));
        }

        // Entries can arrive before the .gitignore beside them, so with ignore files one directory is held at a time.
        List<Entry>? held = readIgnoreFile is null ? null : [];
        Action<Entry> receive = held is null ? AcceptAndQueue : held.Add;
        while (pending.TryPop(out var directory))
        {
            childDepth = directory.Depth + 1;
            _sawRepository = _sawIgnoreFile = false;
            ReadResult result = ReadDirectory(directory.RelativePath, directory.Depth, receive);
            if (directory.Depth == 0 && result.Outcome != ReadOutcome.Complete)
                return new ScanReport(0, "root_unreadable");
            if (held is null) continue;

            // A nested repository does not inherit the rules around it.
            rules = _sawRepository ? IgnoreRules.Repository : directory.Rules;
            if (_sawIgnoreFile && rules is not null
                && readIgnoreFile!(string.Concat(GetExtendedPath(directory.RelativePath), "\\", IgnoreFiles.FileName)) is string text)
                rules = rules.Add(text, directory.RelativePath);
            foreach (Entry entry in held)
            {
                stop.ThrowIfCancellationRequested();
                AcceptAndQueue(!entry.Excluded && rules is not null && rules.IsIgnored(entry.RelativePath, entry.IsDirectory)
                    ? entry with { Excluded = true }
                    : entry);
            }
            held.Clear();
        }
        return new ScanReport(Skipped, null);
    }

    void IEntrySink.OnEntry(uint attributes, long size, ReadOnlySpan<char> name)
    {
        stop.ThrowIfCancellationRequested();
        if ((attributes & Win32Find.ReparsePointAttribute) != 0)
        {
            SkippedReparse = checked(SkippedReparse + 1);
            return;
        }

        bool isDirectory = (attributes & Win32Find.DirectoryAttribute) != 0;
        if (name.Equals(".git", StringComparison.OrdinalIgnoreCase))
            _sawRepository = true;
        else if (!isDirectory && name.Equals(IgnoreFiles.FileName, StringComparison.OrdinalIgnoreCase))
            _sawIgnoreFile = true;

        bool excluded = isDirectory && excludeDirectoryNames && IsExcludedDirectory(name);
        if (isDirectory && !excluded)
        {
            if (_depth == MaxDepth)
            {
                Skipped = checked(Skipped + 1);
                return;
            }
        }

        string path = _relativeDirectory.Length == 0
            ? new string(name)
            : string.Concat(_relativeDirectory.AsSpan(), "/", name);
        _accept!(new Entry(path, isDirectory, isDirectory ? 0 : size, excluded));
    }

    private static bool IsExcludedDirectory(ReadOnlySpan<char> name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
        || name.Equals("artifacts", StringComparison.OrdinalIgnoreCase)
        || name.Equals("dist", StringComparison.OrdinalIgnoreCase);
}
