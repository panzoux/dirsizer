namespace DirSizer.Agent;

internal static class RootValidation
{
    internal static string? Validate(string argument, out RootPath root,
        Func<string, FileAttributes>? readAttributes = null, Func<string, DriveType>? readDriveType = null)
    {
        root = default;
        ReadOnlySpan<char> text = argument.AsSpan().Trim();
        if (text.Length >= 2 && text[0] is ('\\' or '/') && text[1] is ('\\' or '/'))
            return "invalid_request";

        RootPath normalized;
        try
        {
            normalized = RootPath.Normalize(argument);
        }
        catch (ArgumentException)
        {
            return "invalid_request";
        }

        string display = normalized.Display;
        if (display.Length <= 3 || !char.IsAsciiLetter(display[0]) || display[1] != ':' || display[2] != '\\'
            || display.AsSpan(3).IndexOfAny(':', '*', '?') >= 0)
            return "invalid_request";

        readAttributes ??= File.GetAttributes;
        readDriveType ??= static drive => new DriveInfo(drive).DriveType;
        try
        {
            DriveType driveType = readDriveType(display[..3]);
            if (driveType == DriveType.Network)
                return "invalid_request";
            if (driveType is DriveType.Unknown or DriveType.NoRootDirectory)
                return "root_unreadable";

            // Walk the normalized ancestors from the drive down, so we never read through a known reparse point.
            string extended = normalized.Extended;
            int end = extended.Length - display.Length + 3;
            while (true)
            {
                FileAttributes attributes = readAttributes(extended[..end]);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    return "invalid_request";
                if (end == extended.Length)
                    break;

                int nextSeparator = extended.IndexOf('\\', end + 1);
                end = nextSeparator < 0 ? extended.Length : nextSeparator;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "root_unreadable";
        }

        root = normalized;
        return null;
    }
}
