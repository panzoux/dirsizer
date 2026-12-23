# dirsizer

**English** | [日本語](README-jp.md)

`dirsizer` is a small, read-only Windows CLI that calculates NTFS folder sizes from MFT metadata instead of recursively enumerating files and directories.

## License

DirSizer is released under the MIT License. See [LICENSE](LICENSE).

## Status

`dirsizer.exe` is the normal entry point: given a path, it automatically picks the best available, validated
scan method for that path's file system, so you never need to know which one ran. On an elevated NTFS drive
root it reads the master file table (MFT) directly; otherwise it walks the directory tree with
`FindFirstFileExW`, which needs no elevation and works on any filesystem. See
[dirsizer.exe (the unified entry point)](#dirsizerexe-the-unified-entry-point) below.

The same underlying code is also available as five dedicated executables, for anyone who already knows which
method they want, or for diagnosis, benchmarking and development: `dirsizer-fs.exe` (any filesystem, no
elevation), `dirsizer-mft.exe` (raw `$MFT`, experimental), `dirsizer-fsctl.exe` (`FSCTL_GET_NTFS_FILE_RECORD`,
the NTFS reference implementation), `dirsizer-inspect.exe` (looking inside the `$MFT`, not a usage scan), and
`dirsizer-index.exe` (experimental: a saved per-volume index kept current from the USN journal, for repeated
analysis). The three NTFS scanners read the master file table directly; they do not use `FindFirstFile`,
`Directory.EnumerateFiles`, the USN journal, or path traversal.

## The tools

DirSizer is six separate executables, all built from the same underlying code:

| Tool | What it is for | Notes |
| --- | --- | --- |
| `dirsizer.exe` | **Normal use.** Automatically picks the best available strategy for the path | Use `--mft` to require raw NTFS scanning. See [dirsizer.exe (the unified entry point)](#dirsizerexe-the-unified-entry-point) below and [docs/superpowers/specs/2026-09-23-unified-scan-strategy-design.md](docs/superpowers/specs/2026-09-23-unified-scan-strategy-design.md). |
| `dirsizer-fs.exe` | Folder-size scan of **any** filesystem, without elevation | Reads directory listings with `FindFirstFileExW` on several threads and never opens individual files. Slower than `dirsizer-mft` on NTFS, and its totals differ from the NTFS tools by design; see [dirsizer-fs.exe](#dirsizer-fsexe-any-filesystem-no-elevation) below and [docs/design_fs.md](docs/design_fs.md). |
| `dirsizer-mft.exe` | Fast folder-size scan | **Experimental.** Reads the raw `$MFT` in large blocks. About 1.4x faster than `dirsizer-fsctl` in measurements. Renamed from `dirsizer-bulk.exe`; same implementation. |
| `dirsizer-fsctl.exe` | The same folder-size scan through `FSCTL_GET_NTFS_FILE_RECORD` | The reference implementation. Use it to cross-check `dirsizer-mft`, to benchmark, or when you want the conservative method. |
| `dirsizer-inspect.exe` | Looking inside the NTFS `$MFT` | For investigating and developing: one record's attributes, the `$MFT` extents, slot counts, raw-vs-FSCTL comparison. Not a usage scan. |
| `dirsizer-index.exe` | **Experimental.** Repeated analysis from a saved per-volume index | Full `$MFT` scan the first time, then only the records the USN journal names. Any directory on the drive; `--changes` lists what shrank and grew since the previous run. See [docs/design_index.md](docs/design_index.md). |

`dirsizer-mft` and `dirsizer-fsctl` take the same options and print the same results; you choose the one you
want, and neither ever falls back to the other. `dirsizer-fs.exe` has its own options (`--workers`,
`--strict`, `--enumerator`). Run any tool with `--help` (`dirsizer-inspect --help` is the most detailed).

### Elevation

The three NTFS tools read raw NTFS metadata, so each of those executables carries a manifest that requires Administrator (`requireAdministrator`): Windows asks for elevation (UAC) when you start one. There is no `runas` logic in the code. In an already elevated terminal they simply run. `dirsizer-mft` and `dirsizer-inspect` also enable `SeBackupPrivilege` inside the process, and report a clear error if the account does not hold it.

One consequence you should know about: Windows cannot start a program that requires elevation *in place* from a non-elevated console. PowerShell reports that the operation requires elevation, and other launchers open a separate elevated window, where you cannot redirect or pipe the output. To use `> result.json` or a pipe, open an Administrator terminal first. (This behaviour comes from Windows and was observed with these executables.) The elevated window closes when the process exits, so when a tool finds it is the only process attached to its console it waits for Enter before exiting (`ConsolePause.cs`); in a terminal shared with a shell it does not wait. The manifest is the single file `src\Shared\app.manifest`; changing `level` there to `asInvoker` removes the requirement for all three.

`dirsizer.exe` and `dirsizer-fs.exe` need none of this: each has its own manifest with `asInvoker`, runs in any terminal, and `> file` and pipes work. `asInvoker` does not *prevent* running elevated, though: launched from an already-elevated console, `dirsizer.exe` inherits that token and its `$MFT`/FSCTL strategies become available; from a normal console, those are unavailable and it silently uses the same directory walk `dirsizer-fs.exe` does. Neither ever prompts for UAC on its own.

## Build

Install the .NET 8 SDK. Each tool is its own project; `DirSizer.Fs.Core` and `DirSizer.Core` are libraries, not executables, shared by more than one tool:

| Project | Executable |
| --- | --- |
| `src\DirSizer\DirSizer.csproj` | `dirsizer` (the unified entry point) |
| `src\DirSizer.Fs\DirSizer.Fs.csproj` | `dirsizer-fs` |
| `src\DirSizer.Bulk\DirSizer.Bulk.csproj` | `dirsizer-mft` |
| `src\DirSizer.Fsctl\DirSizer.Fsctl.csproj` | `dirsizer-fsctl` |
| `src\DirSizer.Inspect\DirSizer.Inspect.csproj` | `dirsizer-inspect` |
| `src\DirSizer.Index\DirSizer.Index.csproj` | `dirsizer-index` (experimental) |

Publish a small NativeAOT executable (this needs the Visual Studio C++ build tools):

```powershell
dotnet publish src\DirSizer\DirSizer.csproj -c Release -r win-x64
```

The executable is under `artifacts\publish\DirSizer\release_win-x64\`. NativeAOT removes the runtime dependency and enables trimming. `scripts\release.ps1` publishes all six (see "Releases").

For a fast local compile, build the solution (`DirSizer.sln`, every tool and the developer tool) or one project. Each project builds into its own folder, `artifacts\bin\<project>\release_win-x64\`:

```powershell
dotnet build -c Release
dotnet build src\DirSizer.Bulk\DirSizer.Bulk.csproj -c Release
dotnet artifacts\bin\DirSizer.Bulk\release_win-x64\dirsizer-mft.dll T:
```

See [docs/design_mft.md](docs/design_mft.md) for how the bulk reader works (extents, USA fixup, record order, live-volume check), the layout of the three tools, and the measured results.

Verify the two scan tools against each other on a quiescent test volume (a small NTFS volume labelled `NTFSTEST`), and compare their speed on any volume:

```powershell
.\scripts\New-AbFixture.ps1 -Volume T:                                # creates a fixture with links, streams, sparse and compressed files, deleted files
.\scripts\Compare-Readers.ps1 -Volume T:                              # dirsizer-fsctl vs dirsizer-mft, JSON and text; exit code 0 = EQUAL
.\scripts\Compare-Benchmark.ps1 -Volume C: -Runs 5                    # alternating, min/median/max per phase
.\scripts\Test-BulkInstability.ps1 -Volume T:                         # grows the MFT of a disposable NTFSTEST volume; see the script header
.\scripts\Compare-Fs.ps1 -Path .\src -Oracle                          # dirsizer-fs.exe vs an independent sum, on a quiescent tree
.\scripts\Compare-Fs.ps1 -Path T:\ -Bulk                              # dirsizer-fs.exe vs dirsizer-mft: lists the expected differences (docs\design_fs.md)
.\scripts\Compare-Fs.ps1 -Path C:\ -Sweep -Runs 3                     # walk time for 1, 2, 4 and 8 workers
```

`scripts\Get-ReferenceSnapshot.ps1` captures a tool's complete output with timings removed; it is also the regression check for refactoring the shared code: take a snapshot before, take one after, and they must be identical. To compare the two readers record by record, build and run the developer tool:

```powershell
dotnet build src\DirSizer.Compare\DirSizer.Compare.csproj -c Release
dotnet artifacts\bin\DirSizer.Compare\release_win-x64\DirSizer.Compare.exe T:
```

Each tool has built-in tests that need no volume:

```powershell
dotnet .\artifacts\bin\DirSizer.Fsctl\release_win-x64\dirsizer-fsctl.dll --self-test
dotnet .\artifacts\bin\DirSizer.Bulk\release_win-x64\dirsizer-mft.dll --self-test
dotnet .\artifacts\bin\DirSizer.Inspect\release_win-x64\dirsizer-inspect.dll --self-test
dotnet .\artifacts\bin\DirSizer.Fs\release_win-x64\dirsizer-fs.dll --self-test    # builds a fixture in %TEMP%; needs no elevation
dotnet .\artifacts\bin\DirSizer\release_win-x64\dirsizer.dll --self-test          # the unified entry point's own selector/CLI tests
```

## Repository layout

```
DirSizer.sln                 all projects
Directory.Build.props        the version (one place) and the shared build output settings
src\DirSizer\                dirsizer.exe: the unified, automatic entry point (IScanStrategy, ScanStrategySelector)
src\DirSizer.Fsctl\          dirsizer-fsctl
src\DirSizer.Bulk\           dirsizer-mft (folder name unchanged; only the executable was renamed)
src\DirSizer.Inspect\        dirsizer-inspect
src\DirSizer.Fs\             dirsizer-fs.exe: the thin host (directory enumeration, any filesystem, no elevation)
src\DirSizer.Fs.Core\        the directory-enumeration engine, shared by dirsizer-fs.exe and dirsizer.exe
src\DirSizer.Compare\        developer tool: record-by-record comparison of the two readers
src\DirSizer.Core\           the reader-independent pipeline (merge, relationships, aggregation)
src\Shared\                  files compiled into more than one tool (options and output, ConsolePause, app.manifest, ...)
src\Shared\BulkReader\       the raw $MFT reader, shared by dirsizer-mft, dirsizer-inspect, dirsizer.exe and the developer tool
scripts\                     benchmark, comparison and release scripts
docs\                        design notes and the roadmap
artifacts\                   build output (git-ignored)
dist\                        release packages (git-ignored)
```

## Releases

The version is defined once, in `Directory.Build.props`. To build and package the current
version without publishing it:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\release.ps1
```

This creates `dist\DirSizer-v<version>-win-x64.zip` containing the six NativeAOT
executables (dirsizer.exe, dirsizer-fs.exe, dirsizer-mft.exe, dirsizer-fsctl.exe, dirsizer-inspect.exe, dirsizer-index.exe), this README, and the license. To create the GitHub release, install and sign in
with GitHub CLI (`gh auth login`), create a Markdown release-notes file, and
run:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\release.ps1 `
  -Publish -NotesFile release-notes.md
```

Publishing requires a clean `master` branch and an unused version tag. The
script pushes `master` and `v<version>`, then attaches the ZIP to the GitHub
release.

## Usage

For normal use, just run `dirsizer.exe`; automatic mode works without elevation:

```powershell
.\dirsizer.exe C:\Users
.\dirsizer.exe D:\ --top=50 --files
.\dirsizer.exe C:\ --top=100 --json > result.json
```

Run the NTFS tools from an Administrator terminal (see "Elevation") when you want one specific method.
`dirsizer-mft` and `dirsizer-fsctl` share these options; `dirsizer-inspect` has its own (`dirsizer-inspect --help`); `dirsizer-fs.exe` is described in its own section below:

```powershell
.\dirsizer-mft.exe C:\
.\dirsizer-mft.exe D:\ --top=50 --files
.\dirsizer-mft.exe C:\ --top=100 --json > result.json
.\dirsizer-fsctl.exe C:\ --top=1 --json --benchmark
.\dirsizer-inspect.exe C: --record 5
```

The default is `--top=25`. The table output identifies the selected limit and
separates directories from files. Use `--top=N` to change it. With `--files`,
the output includes both sections; otherwise it shows only the largest
directories. Known NTFS metadata records are labeled under
`[NTFS metadata]` (for example `$MFT` and `$Bitmap`). An `[unresolved record
...]` path means the MFT record had data but its usable parent/name relationship
could not be reconstructed and it was not a known NTFS metadata record.

Progress is rendered on one updating line to stderr as `current/estimated (percent%)`. This keeps stdout suitable for table output or JSON redirection.

## dirsizer-agent usage

`usage` is a one-shot, read-only command for investigating disk space. It scans a directory below a local NTFS drive root and returns one JSON line.

```powershell
dotnet publish src\DirSizer.Agent\DirSizer.Agent.csproj -c Release -r win-x64
$agent = '.\artifacts\publish\DirSizer.Agent\release_win-x64\dirsizer-agent.exe'
& $agent usage --root . --sort allocated --limit 20
& $agent usage --root .\artifacts --sort logical
```

Each row covers a top-level directory and its descendants. Files directly under the root appear in the `.` row. The default sort is allocated bytes, largest first. Totals cover the whole scan even when the result returns fewer rows. The scan includes directories such as `.git`, `obj` and `artifacts`, skips reparse points, and measures the unnamed NTFS data stream. Exit code 3 indicates partial results, with `unknownFiles` counting paths whose allocation could not be determined.

Logical bytes count each hard-link name. Allocated bytes count each file once per row and once in the overall totals, so adding the rows can exceed the overall allocation. `sharedBytes` identifies allocation for files with multiple hard links, including links outside the scan. The space actually freed by deletion depends on those links and other filesystem conditions. [Usage design](docs/design_usage.md)

### One-shot queries and sessions

From the repository root, use the same `$agent` executable to find files by name or map directories up to a given depth. Each command scans the root and returns one JSON line.

```powershell
& $agent find '*.cs' --root . --limit 30
& $agent map --root . --depth 2 --limit 30
```

Each search response also has `excluded`, the number of entries below `--under` that were skipped: directories named `.git`, `bin`, `obj`, `node_modules`, `artifacts` or `dist`, and files and directories ignored by `.gitignore`. If it is not 0, a result with no matches does not prove that the file is absent. `notice` is `under_excluded` when `--under` is a skipped directory or inside one, and `under_not_found` when it was not found; it is otherwise `null`. To search an excluded directory, pass it as `--root`. If its files match an ignore rule themselves, add `--gitignore off`. One-shot and uncached searches open only the directories on the `--under` path and below it.

Inside a Git repository, `find` and `map` follow the `.gitignore` files and do not open ignored directories. As in ripgrep, a tracked file that matches a rule is skipped too. `.git/info/exclude` and the global excludes file are not read. Use `--gitignore off` to include ignored files; for `serve` it is set at startup.

`serve` takes one JSON request per line on stdin and returns one JSON response per line on stdout (NDJSON). The root stays fixed for the session. The default, `--cache off`, scans for each query and discards the worker before replying. For repeated queries against the same root, `--cache idle` can retain an in-memory index. This PowerShell pipeline sends requests to one session and closes stdin when it finishes.

```powershell
@(
    '{"op":"find","name":"*.cs","limit":30}'
    '{"op":"map","depth":2,"limit":30}'
    '{"op":"find","name":"*.cs","limit":30,"fresh":true}'
    '{"op":"release"}'
) | & $agent serve --root . --cache idle
```

On local NTFS drives each request first checks the USN change journal, without administrator rights. If nothing below the root changed, the answer comes from the index (`"source":"hit"`). Otherwise only the changed directories are read again (`"source":"update"`), or the whole tree when the changes cannot be followed (`"source":"build"`). `"upToDate":true` confirms that the answer reflects the disk at the time of the request. Where no journal is available, a hit has `"upToDate":false` and can be old: send `"fresh":true` to discard the index and scan again. Idle mode releases the index and its worker 60 seconds after the last query response by default. Send `{"op":"release"}` to free them immediately and keep the session open, or close stdin (EOF) to end the session and free them.

If available physical memory falls below 512 MiB or cannot be measured, `serve` releases the index and uses scans until memory recovers (`"reason":"pressure"` when applicable). A request already running can finish before release. If the index exceeds its budget (64 MiB by default), the query continues as a scan (`"reason":"budget"`). A later `release` or `fresh` request lets the session try building the index again. [Agent design](docs/design_agent.md)

### MCP server for AI clients

`mcp` offers the same searches to AI clients through the Model Context Protocol over stdio. The tools are `find_files`, `project_map`, `cache_status` and `release_cache`. All are read-only and return the same JSON as `serve`. To register it in Claude Code for every project:

```powershell
claude mcp add --scope user dirsizer -- C:\Tools\dirsizer-agent.exe mcp --root .
```

You can also give [these setup instructions](docs/agent_setup.md) to your AI assistant. `scripts\release-agent.ps1` builds a ZIP that contains the executable and the instructions. Other clients take the same command and arguments in their own settings. `--root .` is the directory in which the client starts the server; if that is not the project, give an absolute path. The server takes the options of `serve`, but `--cache` defaults to `idle`: the index is released 60 seconds after the last search. Register a copy outside `artifacts`, because Windows locks the file while a client is using it.

The server supports protocol version 2026-07-28, and 2025-11-25, 2025-06-18 and 2024-11-05 for clients that start with `initialize`.

### Cache benchmark

On an Intel Core i5-7300U with 8,082 MiB RAM and Windows 10.0.19045 x64, a Release Native AOT build ran `find '*.cs'` with a limit of 30 against 100,000 one-byte files (10% `.cs`). The OS file cache was warm. The first request was recorded separately, followed by 30 timed repetitions per case. Times measure from sending the request to reading the response.

| `serve` case | Median (ms) | p95 (ms) |
| --- | ---: | ---: |
| `off` scan | 264.69 | 344.22 |
| `keep` cache hit | 9.66 | 14.09 |

The median `idle` index build took 295.95 ms. Combining the measured `idle` build and `keep` cache hit medians gives a two-request break-even estimate against repeated `off` scans. This break-even point applies to this fixture and machine. `off` remains the default.

## dirsizer.exe (the unified entry point)

`dirsizer.exe` picks the best available, validated scan strategy for the path automatically -- the user
never names a backend. Full design: [docs/superpowers/specs/2026-09-23-unified-scan-strategy-design.md](docs/superpowers/specs/2026-09-23-unified-scan-strategy-design.md).

```powershell
.\dirsizer.exe C:\
.\dirsizer.exe D:\some\directory --top=50 --files
.\dirsizer.exe C:\ --json --benchmark
```

Selection policy: on an NTFS drive root, with an administrator token available (an already-elevated
console), it reads the `$MFT` directly (`strategy=mft`, the fastest); if that is unavailable but
`FSCTL_GET_NTFS_FILE_RECORD` is, it uses that (`strategy=fsctl`); otherwise -- a non-elevated console, a
non-NTFS filesystem, or a path that is not a whole drive (the other two strategies only read an entire
volume) -- it walks the directory tree (`strategy=filesystem`), exactly as `dirsizer-fs.exe` does. This
order is a documented, currently unmeasured preference (MFT and FSCTL are expected to beat the directory
walk on a large NTFS tree, having never been benchmarked against each other), not a guarantee; see the
design spec's "Selection policy is a prior, not a measurement".

By default the summary reports logical bytes and file count. Add `--dirs` or `--files` for the corresponding top-N rankings (both may be combined). JSON keeps unrequested ranking arrays empty.
Use `--filter "*.dll"` for filenames and `--path-filter "src/**"` for paths relative to the scan root. Both patterns must match when combined. Matching ignores case, accepts either path separator, and uses `*` and `?` within a component. A whole `**` component spans any depth. Filters apply before counts, sizes and rankings. NTFS readers use the selected hard-link name.
Use `--mft` to require a raw scan of an accessible NTFS drive root from an elevated terminal. Failure exits with code 1. Other options include `--top=N`, `--strict`, `--benchmark`, `--workers N` (filesystem only), and `--self-test`.

`--json` reports `statistics.performance.strategy`
(`"mft"`, `"fsctl"` or `"filesystem"`) and, if a fallback between strategies happened,
`strategy_fallback`/`strategy_fallback_reason`. Exit codes: 0 result written; 1 error; 3 with `--strict`,
part of the scan could not be completed.

## dirsizer-fs.exe (any filesystem, no elevation)

`dirsizer-fs.exe` measures folder sizes on **any** Windows filesystem (NTFS, ReFS, exFAT, FAT, network shares) by reading directory listings with `FindFirstFileExW`. It never opens individual files, reads directories on several threads at once, and runs without elevation: a directory you cannot read is skipped and counted. This is the same engine `dirsizer.exe` falls back to when no NTFS strategy is available.

```powershell
.\dirsizer-fs.exe C:\Users
.\dirsizer-fs.exe \\server\share --top=50 --files
.\dirsizer-fs.exe D:\ --json > result.json
.\dirsizer-fs.exe C:\ --strict --workers 8 --benchmark
```

The options are `--top`, `--files`, `--dirs`, `--json`, `--benchmark` and `--self-test` as in the NTFS tools (`--diagnostics` is not offered), plus `--workers N` (default: the number of processors, at most 8) and `--strict` (exit code 3 if a directory could not be read; the result is still written). The path may be any directory, not only a drive root. `--enumerator=NAME[:CLASS[:KiB]]` is an advanced option for comparisons: it chooses the API that reads the directories (`find`, the default, is `FindFirstFileExW`; `handle` is `GetFileInformationByHandleEx`; `nt` is `NtQueryDirectoryFileEx`, experimental; `auto` is `handle:full:64` with an automatic fallback to `find` if that information class is not supported on the file system being scanned); the measurements are in [docs/design_fs.md](docs/design_fs.md), "Enumerator comparison (P4)" and "Default enumerator with a fallback". The `idextd` class does not work on exFAT. Exit codes: 0 result written; 1 error; 3 with `--strict`, at least one directory could not be read. Progress is one updating line on stderr (`Scanning: N directories, M files`), shown only when stderr is a terminal. The JSON output is ASCII only (non-ASCII characters in paths are escaped), so it is exact under any console code page; the table output follows the console code page, so use `--json` when paths must be exact. The JSON has the same top-level layout as the NTFS tools' but different `statistics` and `performance` keys; see [docs/design_fs.md](docs/design_fs.md).

Its results are **not identical** to those of the NTFS tools, by design (details and measured differences: [docs/design_fs.md](docs/design_fs.md)):

| Case | `dirsizer-fs.exe` | NTFS tools |
| --- | --- | --- |
| Hard-linked file | counted in every directory that holds a name | counted once |
| NTFS metadata (`$MFT`, `$Bitmap`, ...) | not visible, not counted | counted |
| Directory you cannot read | skipped, counted in `directories_denied` | counted |
| Junction, symbolic link or mount point directory | not entered, counted in `reparse_skipped` | listed as an empty directory |

Sizes are logical (the size the directory listing reports); alternate data streams are not included. On NTFS `dirsizer-fs.exe` is expected to be slower than `dirsizer-mft`: use the NTFS tools when you want speed and can run elevated. Only local NTFS has been verified; other filesystems and network shares are supported by design and unverified until they are run.

## dirsizer-mft (experimental)

`dirsizer-mft` reads the raw `$MFT` from the volume in large blocks (the record offsets come from the `$MFT` extent map) and then runs exactly the same parsing, merging, relationship, aggregation, and output code as `dirsizer-fsctl`. In measurements on one machine it was about 1.4x faster on a live C: volume (median 1.37x to 1.52x in five benchmark sessions; per pair mostly 1.36x to 1.59x, and 2.14x once when the FSCTL run in that pair was unusually slow). All of the saving is in reading the MFT; parsing and merging cost the same. Do not treat the figure as a guarantee: it has only been measured on one machine and one volume, with a warm file cache. (Renamed from `dirsizer-bulk`; same implementation, same project folder `src\DirSizer.Bulk\`.)

- **No fallback.** If the raw read fails, `dirsizer-mft` reports the error and exits with 1. It never switches to `dirsizer-fsctl` on its own.
- **Same result.** On a quiescent NTFS test volume the complete output of `dirsizer-mft` (root size, every directory and file with path, size, and order, the root's children, counters, unresolved records) is identical to that of `dirsizer-fsctl`, in the JIT and the NativeAOT build. `scripts\Compare-Readers.ps1` checks this.
- **Progress.** Like `dirsizer-fsctl`, it writes progress to stderr on one updating line (`Scanning MFT: n/N (p%)`, then `Calculating folder sizes...`), so a scan that takes several seconds is not silent. stdout, and so `> result.json` and pipes, is unaffected.
- **Live-volume check.** `dirsizer-mft` records the MFT layout (volume serial number, geometry, valid data length, and extent map) before and after reading and rescans once if it changed. This detects the MFT growing or being relocated while it is read. It does **not** detect files being created, deleted, or changed inside existing records during the scan; a live volume can always change under either tool.

Exit codes of `dirsizer-mft` (`dirsizer-fsctl` uses 0 and 1):

| Code | Meaning |
| ---: | --- |
| 0 | The result was produced and the MFT layout did not change during the scan. |
| 1 | An error (bad option, invalid volume, not NTFS, no access, I/O failure); no result. |
| 3 | The result was produced, but the MFT layout changed during the scan even after one rescan, so the result should not be treated as a stable snapshot. A warning is written to stderr. This is not an error like exit code 1: the output is complete, only its consistency is not guaranteed. |

With `--json`, both tools write a `reader` field (`fsctl` or `bulk`). `dirsizer-mft` also writes a `bulk` object with the scan stability (`stable` or `unstable`), the number of attempts, the layout change that was seen, the phase timings, and the slot counts. For `dirsizer-mft`, `records_scanned` is the number of MFT slots examined, `records_skipped` counts slots that could not be read or parsed, and `statistics.performance.query_ms` is the whole acquisition phase (extents, raw read, USA fixup, layout re-check).

## dirsizer-inspect

A read-only tool for looking inside the NTFS master file table. `dirsizer-inspect --help` lists everything with the terms explained. In short:

```powershell
dirsizer-inspect C:                         # volume geometry, MFT size, number of record slots and extents
dirsizer-inspect C: --mft-extents           # every extent of the $MFT
dirsizer-inspect C: --slots [--diagnose]    # count slots: in use, deleted, unused, damaged
dirsizer-inspect C: --record 5 [--dump] [--raw]   # one record: header, update sequence array, every attribute
dirsizer-inspect C: --compare 12345         # the same record through the raw read and through FSCTL
```

`--record` shows a record's `$FILE_NAME` names with parent and namespace, its `$DATA` streams, and its `$ATTRIBUTE_LIST` entries, including the extension records a large list (for example a file with many hard links) points to, together with the model the shared parser builds from the record. A record number is decimal or `0x`-prefixed hexadecimal; `fsutil file queryFileID` gives a file's record number (its low 48 bits). Exit codes: 0 ok, 1 error, 2 `--compare` found a difference.
## Semantics and limitations

- **Logical size** = the file size: the amount of file content.
- Reported size is logical bytes in the unnamed NTFS `$DATA` attribute.
- Directories contribute no bytes; alternate data streams are excluded.
- Deleted records and reparse targets are excluded.
- Hard-linked records are counted once, using one selected parent/name relationship.
- MFT records are queried in descending order and parsed from a shared output buffer.
- Extension records are merged into their base record before paths and sizes are resolved.
- Malformed records are skipped and counters are reported in JSON.
- Only local NTFS drive roots such as `C:\` are accepted.
- `--self-test` runs parser fixtures without opening a volume.
- `--benchmark` adds phase timings and memory measurements to JSON and stderr.

The initial version does not implement `--allocated`, `--deleted`, `--ads`, or
non-NTFS fallback scanning. Physical allocation semantics are deferred until
resident, sparse, compressed, and hard-link cases have dedicated tests.

## JSON

JSON contains the selected `top` limit, the selected `size_mode`, numeric byte
values, paths, and scan counters:

```json
{
  "volume": "C:",
  "top": 25,
  "size_mode": "logical",
  "root": { "path": "C:\\", "size": 123456789 },
  "root_children": [{ "path": "C:\\Users", "size": 987654321 }],
  "directories": [{ "path": "C:\\Users", "size": 123 }],
  "files": [],
  "statistics": {
    "records_scanned": 100,
    "records_accepted": 90,
    "records_skipped": 10,
    "files": 70,
    "directories": 20
  }
}
```

`size_mode` is always `logical` in the current version.
`root` reports the aggregated volume root, while `root_children` reports its
direct children before the top-N filter. Directories and files in the
`directories` and `files` arrays are selected with a bounded priority queue,
then sorted only within the requested top-N result.
The counters are diagnostic and do not change the requested top limit:

- `records_scanned`: MFT metadata queries issued.
- `records_accepted`: active, parseable records retained for the result.
- `records_skipped`: slots that could not be read or parsed.
- `files` and `directories`: accepted records by type.

They are not required to calculate the table, but they show whether the scan
was complete. A nonzero `records_skipped` value means the reported sizes may be
incomplete. JSON currently has no automated test project; it is validated by
the release build and manual `--json` runs.

## Performance baseline

Run `C:\ --top=1 --json --benchmark` from an elevated terminal. The following
baseline was measured on September 20, 2026 against the local C: NTFS volume:

| Metric | Expected property | Measured result |
| --- | --- | ---: |
| MFT queries | One descending query per returned active record | 949,287-949,292 |
| Skipped records | Zero on a healthy volume | 0 |
| Query time | Dominant cost in the FSCTL reader | 5,032-5,288 ms |
| Parser time | Separate CPU phase using shared output buffer | 1,527-1,537 ms |
| Relationship resolution | Linear in retained records | 485-567 ms |
| Aggregation | Linear leaf-to-root pass | 281-302 ms |
| Total scan time | Sum of phases plus setup/output | 8,369-8,772 ms |
| Managed allocation | Lower than per-record buffer-copy design | about 736.5 MB |
| Peak working set | Bounded by retained model and buffers | about 460 MB |

The measured allocation is primarily the retained model (`FileRecord`, filename
strings, lists, and dictionaries), not the reused DeviceIoControl buffers.
Therefore no additional `ArrayPool` layer was introduced in P1; the next
allocation reduction should target model representation after profiling.

## P0/P1/P2 comparison

The comparison below uses live `C:` scans. File activity continued between
runs, so byte totals and record counts are expected to move slightly; the
structural and performance properties are the meaningful comparison.

| Stage | Should be | Real output |
| --- | --- | --- |
| P0 correctness | valid JSON, root aggregation, zero skipped records | root `203,707,362,244`, accepted `916,568`, skipped `0`; top file `pagefile.sys` |
| P1 performance | phase metrics, shared-buffer scan, no per-record copy | `949,287-949,292` queries, `8,369-8,772 ms`, about `736.5 MB` managed allocation |
| P2 output | root/direct children plus bounded top-N | root `203,710,737,592`; `root_children` present; top=3 returned 3 directories and 3 files in descending size |

The latest classified scan reported `949,503` queries, `949,503` parse-successful
records, `32,692` extension records, `916,811` logical records, `0` skipped
records, `10,177 ms` total time, and `161,585` query/second. `query_qps` is
calculated from query time; `overall_records_per_sec` is calculated from total
scan time.

The benchmark now includes `open_ms`, `volume_metadata_ms`, `other_ms`, and
`phase_sum_ms`. `phase_sum_ms` is asserted equal to `total_ms` at runtime. The
latest run measured `total_ms=9,570.3`, `phase_sum_ms=9,570.3`, and
`other_ms=107.4`.

Full 64-bit file references, including sequence numbers, remain in the model.
For live-volume relationship resolution, lookup uses the record number because
metadata can change between the parent `$FILE_NAME` and directory record reads;
strict sequence rejection caused valid current scans to lose the entire tree.
The full reference is still available for a future consistency policy or
snapshot reader.

The earlier aggregate relationship counters were superseded by the A/B/C
diagnostics below. The current classification treats A/B agreement as exact
and reports B/C disagreement separately.

## Sequence diagnostics

The scanner now preserves the MFT record-header sequence (`B`) and compares it
with the `$FILE_NAME` parent sequence (`A`). The FSCTL output is used only for
the returned record number; its upper sequence bits (`C`) are not used for
relationship validation. It reports A/B mismatch samples without using LINQ or
logging every record. On the prepared T: fixture, the result was:

| Check | Result |
| --- | ---: |
| A/B exact parent relationships | 32 |
| A/B mismatch | 0 |
| A=0 fallback | 0 |
| Unresolved relationships | 4 |

The first raw samples showed `A=1, B=1, C=0`. C is deliberately excluded from
the correctness decision: Microsoft documents that the FSCTL returned
identifier can differ from the requested identifier, but does not specify its
upper sequence bits as the record-header sequence. Sequence zero is not treated
as a valid NTFS reference; the reader reconstructs identity from the returned
record number and header sequence instead.

The production and self-test sources contain no LINQ calls. The controlled T:
scan produced `32` A/B exact relationships, `0` A/B mismatches, and `4`
unresolved relationships in `17.99 ms`. An isolated C: scan produced `917,442`
A/B exact relationships and `4` unresolved relationships. Its `42.36 s` runtime
was much slower than earlier C: runs and should be treated as an environmental
measurement, not as a code-regression result; the scan was otherwise valid and
`phase_sum_ms` equaled `total_ms`.

The C: `--diagnostics` run identified all four unresolved records:

| Record | Directory | Logical size | `$FILE_NAME` count | Parent |
|---:|:---:|---:|---:|:---:|
| 12 (`$Quota`) | false | 0 | 0 | none |
| 13 (`$ObjId`) | false | 0 | 0 | none |
| 14 (`$Reparse`) | false | 0 | 0 | none |
| 15 (`$UsnJrnl`) | false | 0 | 0 | none |

They are zero-size NTFS metadata records, so the unresolved relationships do
not reduce reported capacity. The FSCTL reader is now the correctness and
benchmark reference baseline for P3.

## Development direction

The next correctness work should add parser fixtures for long and Unicode names, reparse points, sparse/compressed files, and ADS exclusion. P1 performance measurements are available through `--benchmark`; future allocation work should target the retained model before introducing pooling or parallelism.