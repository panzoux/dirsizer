## DirSizer v0.7.1

New tool for AI clients: **`dirsizer-agent.exe`**, a read-only MCP server and command for finding files and listing directories. It is a separate download. `dirsizer.exe` gains filters, and its default output is shorter.

### Changed behavior in `dirsizer.exe`

- **The largest directories are no longer listed by default.** The default output is a summary. Pass `--dirs` or `--files` for the rankings. `--files` alone lists only files.
- **This affects JSON too:** without `--dirs`, the `directories` array is empty. Add `--dirs` to scripts that read it.

### New in `dirsizer.exe`

- `--filter GLOB` counts only files whose name matches, and `--path-filter GLOB` only files whose path below the root matches.
- `--mft` requires the raw NTFS scan of a whole drive, and fails if it is not available. It needs an administrator terminal.

### New: `dirsizer-agent.exe`

- **MCP server** (`mcp`) with the tools `find_files`, `project_map`, `cache_status` and `release_cache`. It needs no administrator rights.
- **Fewer disk reads.** It follows `.gitignore`, skips directories such as `.git`, `bin`, `obj` and `node_modules`, and reports how many entries it skipped.
- **An index in memory that stays current.** On local NTFS drives it checks the USN change journal on every request and reads again only the directories that changed. By default it frees the index 60 seconds after the last search.
- **Command line:** `find` and `map` for single searches, `usage` for allocated and logical size by top-level directory, and `serve` for other programs.

To set it up, give `AGENT-SETUP.md` from the ZIP to your AI assistant, or in Claude Code run:

```powershell
claude mcp add --scope user dirsizer -- C:\Tools\dirsizer-agent.exe mcp --root .
```

Measured with `find *.cs` over a directory of repositories (one machine, warm file cache): 520 ms to build the index, 4.5 ms when nothing changed, and 6.8 ms after a file was added or deleted.

### Security

- All executables are built with ILCompiler 8.0.34, which fixes GHSA-p3jp-9v83-76w9 in the .NET Brotli decoder. DirSizer does not decompress Brotli.

### Limitations of `dirsizer-agent.exe`

- Tested on one Windows 10 machine, and with Claude Code as the only MCP client.
- It searches only below the root directory, and only names, not the contents of files.
- Sizes can be out of date for files that are still being written, or that were written through another hard link.

### Downloads

- `DirSizer-v0.7.1-win-x64.zip`: `dirsizer.exe`, `dirsizer-fs.exe`, `dirsizer-fsctl.exe`, `dirsizer-mft.exe`, `dirsizer-inspect.exe`, the experimental `dirsizer-index.exe`, the README (English and Japanese) and the license.
- `dirsizer-agent-v0.7.1-win-x64.zip`: `dirsizer-agent.exe`, the setup instructions and the license.

All executables are self-contained NativeAOT builds for `win-x64`.
