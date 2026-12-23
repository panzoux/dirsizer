namespace DirSizer.Agent;

internal static class IgnoreSelfTests
{
    private const uint Directory = Win32Find.DirectoryAttribute;
    private static readonly RootPath TestRoot = new(@"C:\Work", @"\\?\C:\Work");
    private static readonly ReadResult Complete = new(ReadOutcome.Complete, 0);

    internal static void Run()
    {
        CheckPatterns();
        CheckPrecedence();
        CheckPathologicalPattern();
        CheckTraversal();
        CheckOuterRules();
    }

    private static void CheckPatterns()
    {
        // A trailing slash on the path marks a directory.
        (string Pattern, string Path, bool Ignored)[] cases =
        [
            ("target", "a/target/", true), ("target", "a/target", true), ("target", "a/targets", false),
            ("target/", "target/", true), ("target/", "target", false), ("TARGET", "target", true),
            ("/target", "target", true), ("/target", "a/target", false), ("a/b", "a/b", true), ("a/b", "x/a/b", false),
            ("*.log", "x/y.LOG", true), ("*.log", "x/y.logs", false), ("*", "anything", true), ("a*c?", "abbcd", true),
            ("doc/*.txt", "doc/a.txt", true), ("doc/*.txt", "doc/x/a.txt", false),
            ("**/foo", "foo", true), ("**/foo", "a/b/foo", true), ("**/foo/bar", "x/foo/bar", true),
            ("a/**", "a/", false), ("a/**", "a/b/c", true), ("a/**/b", "a/b", true), ("a/**/b", "a/x/y/b", true),
            ("a/**/b", "a/x/bb", false), ("a**b", "axxb", true), ("a/x**y", "a/x/y", false),
            ("[Dd]ebug", "Debug/", true), ("[!a-c]x", "dx", true), ("[!a-c]x", "bx", false), ("[]]x", "]x", true),
            ("[a-", "[a-", false), ("[[:digit:]]", "5", false),
            ("# note", "# note", false), (@"\#x", "#x", true), (@"\!x", "!x", true), (@"a\*b", "a*b", true), (@"a\*b", "axb", false),
            ("trail  ", "trail", true), (@"space\ ", "space ", true), ("crlf\r", "crlf", true), ("", "x", false), ("/", "x", false),
            ("日本*", "a/日本語", true)
        ];
        foreach (var (pattern, path, ignored) in cases)
            Check(IgnoreRules.Repository.Add(pattern).IsIgnored(path.TrimEnd('/'), path.EndsWith('/')) == ignored,
                $"pattern '{pattern}' against '{path}'");
    }

    private static void CheckPrecedence()
    {
        IgnoreRules outer = IgnoreRules.Repository.Add("*.txt\n!keep.txt\n/only\n");
        IgnoreRules inner = outer.Add("!a.txt\nkeep.txt\n/local\n", "sub");
        Check(outer.IsIgnored("a.txt", false) && !outer.IsIgnored("keep.txt", false), "the last matching line wins");
        Check(!inner.IsIgnored("sub/a.txt", false) && inner.IsIgnored("sub/keep.txt", false)
            && inner.IsIgnored("sub/b.txt", false), "a deeper file overrides and otherwise inherits");
        Check(inner.IsIgnored("sub/local", false) && !inner.IsIgnored("sub/x/local", false)
            && !inner.IsIgnored("sub/only", false), "anchored lines are relative to their own file");
        IgnoreRules above = IgnoreRules.Repository.Add("src/app/gen\n/app\n", "", "src/app");
        Check(above.IsIgnored("gen", true) && !above.IsIgnored("app", true), "a file above the root sees the full path");
    }

    private static void CheckPathologicalPattern()
    {
        string pattern = Repeat("a*", 40) + "b";
        string deep = Repeat("**/a/", 30) + "b";
        string path = Repeat("a/", 120) + "c";
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        Check(!IgnoreRules.Repository.Add(pattern).IsIgnored(new string('a', 200), false)
            && !IgnoreRules.Repository.Add(deep).IsIgnored(path, false), "repeated wildcards do not match");
        Check(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < 2, "repeated wildcards stay cheap");
    }

    private static string Repeat(string text, int count) => new System.Text.StringBuilder().Insert(0, text, count).ToString();

    private static void CheckTraversal()
    {
        var files = new Dictionary<string, string>
        {
            [@"\.gitignore"] = "loose\n",
            [@"\repo\.gitignore"] = "out/\n*.tmp\n!a.tmp\n",
            [@"\repo\sub\.gitignore"] = "!b.tmp\n",
            [@"\repo\nested\.gitignore"] = "private\n"
        };
        var enumerator = new FakeEnumerator((path, sink) =>
        {
            void Names(params string[] names)
            {
                foreach (string name in names)
                    sink.OnEntry(name.EndsWith('/') ? Directory : 0, 1, name.TrimEnd('/'));
            }
            switch (path[TestRoot.Extended.Length..])
            {
                case "": Names(".gitignore", "loose", "repo/"); break;
                // The first name sorts before .git, so rules must apply to entries seen before the ignore file.
                case @"\repo": Names("!first.tmp", ".git/", ".gitignore", "a.tmp", "nested/", "out/", "sub/"); break;
                case @"\repo\sub": Names(".gitignore", "b.tmp", "c.tmp"); break;
                case @"\repo\nested": Names(".git", ".gitignore", "d.tmp", "private/"); break;
                default: throw new InvalidOperationException($"Ignored directory was opened ({path}).");
            }
            return Complete;
        });
        var reads = new List<string>();
        string? Read(string path)
        {
            string key = path[TestRoot.Extended.Length..];
            reads.Add(key);
            return files[key];
        }

        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, CancellationToken.None, Read);
        var excluded = new List<string>();
        var kept = new List<string>();
        ScanReport report = traversal.VisitTree("", depth: 0,
            entry => (entry.Excluded ? excluded : kept).Add(entry.RelativePath));
        Check(report == default, "ignored entries do not make the scan partial");
        excluded.Sort(StringComparer.Ordinal);
        Check(string.Join('|', excluded) == "repo/!first.tmp|repo/.git|repo/nested/private|repo/out|repo/sub/c.tmp",
            $"ignored entries ({string.Join('|', excluded)})");
        Check(kept.Contains("loose") && kept.Contains("repo/a.tmp") && kept.Contains("repo/sub/b.tmp")
            && kept.Contains("repo/nested/d.tmp"), "rules need a repository, and a nested repository starts over");
        Check(!reads.Contains(@"\.gitignore") && reads.Count == 3, "only ignore files that apply are read");
    }

    private static void CheckOuterRules()
    {
        var files = new Dictionary<string, string>
        {
            [@"\\?\C:\.gitignore"] = "wrong\n",
            [@"\\?\C:\repo\.gitignore"] = "/src/app/gen\n",
            [@"\\?\C:\repo\src\.gitignore"] = "*.log\n"
        };
        IgnoreRules? Find(string root, string repository) => IgnoreFiles.FindOuterRules(root,
            directory => directory == repository, path => files.GetValueOrDefault(path));

        IgnoreRules? rules = Find(@"\\?\C:\repo\src\app", @"\\?\C:\repo");
        Check(rules is not null && rules.IsIgnored("gen", true) && rules.IsIgnored("x/a.log", false)
            && !rules.IsIgnored("wrong", false), "rules between the repository and the root apply");
        Check(Find(@"\\?\C:\repo\src\app", @"\\?\C:\repo\src\app") is null, "a root that is a repository has no outer rules");
        Check(Find(@"\\?\C:\repo\src\app", "none") is null, "no repository means no rules");
        Check(Find(@"\\?\C:\repo", @"\\?\C:\")?.IsIgnored("wrong", false) == true, "the drive root can be a repository");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Ignore check failed ({description}).");
    }

    private sealed class FakeEnumerator(Func<string, IEntrySink, ReadResult> read) : IDirectoryEnumerator
    {
        public ReadResult Read(string directoryPath, IEntrySink sink) => read(directoryPath, sink);
    }
}
