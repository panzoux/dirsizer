using System.Globalization;

namespace DirSizer.Agent;

internal enum CommandKind { Help, SelfTest, Find, Map, Serve, Mcp, Usage }

internal sealed record UsageOptions(UsageSort Sort, int Limit);

internal sealed record CliCommand(
    CommandKind Kind,
    Request? Request = null,
    string Root = ".",
    string Cache = "off",
    int BudgetMiB = 64,
    int IdleSeconds = 60,
    UsageOptions? Usage = null,
    bool Gitignore = true);

internal static class CommandLine
{
    internal const string Help = """
        dirsizer-agent find <name-glob> [--path-filter <glob>] [--under <dir>] [--limit N] [--root <dir>] [--gitignore on|off]
        dirsizer-agent map [--depth N] [--under <dir>] [--limit N] [--root <dir>] [--gitignore on|off]
        dirsizer-agent usage [--sort allocated|logical] [--limit N] [--root <dir>]
        dirsizer-agent serve --root <dir> [--cache off|idle|keep] [--budget-mib N] [--idle-sec N] [--gitignore on|off]
        dirsizer-agent mcp --root <dir> [--cache off|idle|keep] [--budget-mib N] [--idle-sec N] [--gitignore on|off]
        dirsizer-agent --help | --self-test
        """;

    internal static CliCommand? Parse(string[] args)
    {
        if (args.Length == 0)
            return null;

        if (args.Length == 1)
        {
            if (args[0] == "--help")
                return new CliCommand(CommandKind.Help);
            if (args[0] == "--self-test")
                return new CliCommand(CommandKind.SelfTest);
        }

        CommandKind kind;
        var request = new Request(args[0]);
        int firstOption = 1;
        switch (args[0])
        {
            case "find" when args.Length >= 2:
                kind = CommandKind.Find;
                request = request with { Name = args[1] };
                firstOption = 2;
                break;
            case "map":
                kind = CommandKind.Map;
                break;
            case "usage":
                kind = CommandKind.Usage;
                break;
            case "serve":
                kind = CommandKind.Serve;
                break;
            case "mcp":
                kind = CommandKind.Mcp;
                break;
            default:
                return null;
        }

        string? root = null;
        int limit = Request.DefaultLimit;
        UsageSort sort = UsageSort.Allocated;
        // A model repeats searches within seconds of each other, so an MCP server keeps its index for a while by default.
        string cache = kind == CommandKind.Mcp ? "idle" : "off";
        bool gitignore = true;
        int? budget = null;
        int? idleSeconds = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = firstOption; i < args.Length; i += 2)
        {
            string option = args[i];
            if (!seen.Add(option) || i + 1 == args.Length)
                return null;

            string value = args[i + 1];
            if (value.Length == 0)
                return null;

            switch (option)
            {
                case "--root":
                    root = value;
                    break;
                case "--under" when kind is CommandKind.Find or CommandKind.Map:
                    request = request with { Under = value };
                    break;
                case "--limit" when kind is CommandKind.Find or CommandKind.Map or CommandKind.Usage:
                    if (!TryReadInt(value, out limit))
                        return null;
                    break;
                case "--sort" when kind == CommandKind.Usage && value is ("allocated" or "logical"):
                    sort = value == "logical" ? UsageSort.Logical : UsageSort.Allocated;
                    break;
                case "--path-filter" when kind == CommandKind.Find:
                    request = request with { PathFilter = value };
                    break;
                case "--depth" when kind == CommandKind.Map:
                    if (!TryReadInt(value, out int depth))
                        return null;
                    request = request with { Depth = depth };
                    break;
                case "--cache" when kind is CommandKind.Serve or CommandKind.Mcp && value is ("off" or "idle" or "keep"):
                    cache = value;
                    break;
                case "--gitignore" when kind != CommandKind.Usage && value is ("on" or "off"):
                    gitignore = value == "on";
                    break;
                case "--budget-mib" when kind is CommandKind.Serve or CommandKind.Mcp:
                    if (!TryReadInt(value, out int parsedBudget) || parsedBudget is < 16 or > 512)
                        return null;
                    budget = parsedBudget;
                    break;
                case "--idle-sec" when kind is CommandKind.Serve or CommandKind.Mcp:
                    if (!TryReadInt(value, out int parsedIdleSeconds) || parsedIdleSeconds is < 5 or > 3600)
                        return null;
                    idleSeconds = parsedIdleSeconds;
                    break;
                default:
                    return null;
            }
        }

        if (kind is CommandKind.Serve or CommandKind.Mcp)
        {
            if (root is null || (budget.HasValue && cache == "off") || (idleSeconds.HasValue && cache != "idle"))
                return null;
            return new CliCommand(kind, Root: root, Cache: cache,
                BudgetMiB: budget ?? 64, IdleSeconds: idleSeconds ?? 60, Gitignore: gitignore);
        }

        if (kind == CommandKind.Usage)
            return limit is >= 1 and <= Request.MaxLimit
                ? new CliCommand(kind, Root: root ?? ".", Usage: new UsageOptions(sort, limit))
                : null;

        return RequestValidation.TryNormalize(request with { Limit = limit }, out Request normalized)
            ? new CliCommand(kind, normalized, root ?? ".", Gitignore: gitignore)
            : null;
    }

    private static bool TryReadInt(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}
