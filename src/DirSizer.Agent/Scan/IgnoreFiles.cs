using System.Text;

namespace DirSizer.Agent;

internal static class IgnoreFiles
{
    internal const string FileName = ".gitignore";
    private const long MaxBytes = 1024 * 1024;

    // Null when the file is missing, unreadable, a link or oversized. The scan then shows more files, never fewer.
    internal static string? Read(string extendedPath)
    {
        try
        {
            var file = new FileInfo(extendedPath);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length <= MaxBytes
                ? File.ReadAllText(extendedPath)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A repository has a .git directory. A linked worktree or a submodule has a .git file.
    internal static bool IsRepository(string extendedDirectory) => Path.Exists(Join(extendedDirectory, ".git"));

    // Rules from the .gitignore files between the enclosing repository and the scan root. Null when the root is not
    // inside a repository, or is one itself: the scan finds that out while listing it.
    // signature receives everything the rules depend on.
    internal static IgnoreRules? FindOuterRules(string extendedRoot, Func<string, bool> isRepository, Func<string, string?> read,
        StringBuilder? signature = null)
    {
        if (isRepository(extendedRoot)) return null;

        var directories = new Stack<string>();
        string? directory = Parent(extendedRoot);
        for (; directory is not null; directory = Parent(directory))
        {
            directories.Push(directory);
            if (isRepository(directory)) break;
        }
        if (directory is null) return null;

        IgnoreRules rules = IgnoreRules.Repository;
        while (directories.TryPop(out string? current))
        {
            signature?.Append(current).Append('\0');
            if (read(Join(current, FileName)) is string text)
            {
                signature?.Append(text).Append('\0');
                rules = rules.Add(text, prefix: extendedRoot[current.Length..].Trim('\\').Replace('\\', '/'));
            }
        }
        return rules;
    }

    // Extended drive paths only (\\?\C:\...), which root validation guarantees.
    internal static string? Parent(string extendedDirectory)
    {
        const int driveRootLength = 7;
        if (extendedDirectory.Length <= driveRootLength) return null;
        return extendedDirectory[..Math.Max(extendedDirectory.LastIndexOf('\\'), driveRootLength)];
    }

    private static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : string.Concat(directory, "\\", name);
}
