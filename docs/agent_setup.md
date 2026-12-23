# Set up dirsizer-agent (instructions for an AI assistant)

The user wants you to use `dirsizer-agent.exe` for finding files and listing directories. It is a read-only MCP server for Windows. It needs no administrator rights and no .NET installation.

## Install

1. Put `dirsizer-agent.exe` in a permanent folder outside any project, for example `C:\Tools`. Ask the user which folder to use. If the file is being replaced, close the clients that use it first, because Windows locks a running executable.
2. Run `dirsizer-agent.exe --self-test`. It must print `dirsizer-agent self-test passed.`
3. Changing the settings of an AI client affects all later sessions. Show the user the command or the change, and get their approval first.
   - Claude Code, all projects: `claude mcp add --scope user dirsizer -- C:\Tools\dirsizer-agent.exe mcp --root .`
   - Other clients: add a stdio server with the command `C:\Tools\dirsizer-agent.exe` and the arguments `mcp`, `--root`, `.`
4. `--root .` is the directory in which the client starts the server. If that is not the project, use the absolute path of the project. A drive root such as `C:\` and network paths are refused.
5. Restart the client. Check that it lists `find_files`, `project_map`, `cache_status` and `release_cache`, and that `project_map` returns the directories of the project.

## Use

- Prefer `find_files` and `project_map` to directory listings and shell searches. They search names, not the contents of files.
- `under` and `pathFilter` are relative to the root. An absolute path is refused.
- `truncated: true` means that more files matched than were returned. Narrow the search or raise `limit` (at most 200).
- `excluded` counts entries that were not searched: matches of `.gitignore`, and directories named `.git`, `bin`, `obj`, `node_modules`, `artifacts` or `dist`. If it is not 0, do not conclude from an empty result that a file does not exist. Use another tool to look there.
- `upToDate: false` means that the result can be older than the disk. Repeat the request with `fresh: true`.
- `code: 3` means that some directories could not be read.

## Options

Add these after `--root <dir>`:

| Option | Meaning |
| --- | --- |
| `--gitignore off` | Include files that `.gitignore` excludes |
| `--cache idle` with `--idle-sec N` | Keep the index for N seconds after the last search (default, 60 seconds) |
| `--cache keep` | Keep the index until the client closes |
| `--cache off` | Scan the disk for every request and keep nothing in memory |

## Remove

Remove the server from the client (`claude mcp remove --scope user dirsizer`), close the client, and delete the executable. No other files or settings are created.
