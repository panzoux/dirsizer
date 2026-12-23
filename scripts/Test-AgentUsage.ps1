#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Exe
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$resolvedExe = (Resolve-Path -LiteralPath $Exe).ProviderPath
$artifacts = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts'))
$results = Join-Path $artifacts 'agent-review-results'
$runId = [Guid]::NewGuid().ToString('N')
$fixture = Join-Path $artifacts "agent-usage-d04-$runId"
$reportPath = Join-Path $results "d04-$runId.json"
$junction = Join-Path $fixture 'junction'
$ownsFixture = $false
$failures = $false
$cases = [Collections.Generic.List[object]]::new()
$timings = [Collections.Generic.List[object]]::new()
$usageFields = 'files', 'logicalBytes', 'allocatedBytes', 'sharedBytes', 'singleLinkBytes', 'unknownFiles'
$volume = $null

function Add-Case([string]$Name, [string]$Status, [string]$Detail, $Data = $null) {
    $cases.Add([pscustomobject]@{ name = $Name; status = $Status; detail = $Detail; data = $Data })
    Write-Host "[$Status] $Name - $Detail"
}

function Invoke-Child([string]$FileName, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($FileName)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        if (-not $process.Start()) { throw "Could not start $FileName" }
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw "Timed out after 30 seconds running $FileName $($Arguments -join ' ')"
        }
        $timer.Stop()
        if (-not [Threading.Tasks.Task]::WaitAll(@($output, $errorOutput), 5000)) {
            throw "Timed out draining redirected output from $FileName"
        }
        return [pscustomobject]@{
            code = $process.ExitCode
            stdout = $output.GetAwaiter().GetResult()
            stderr = $errorOutput.GetAwaiter().GetResult()
            elapsedMs = $timer.Elapsed.TotalMilliseconds
        }
    } finally {
        $process.Dispose()
    }
}

function Invoke-Agent([string[]]$Arguments) {
    $run = Invoke-Child $resolvedExe $Arguments
    $timings.Add([pscustomobject]@{
        command = $Arguments
        elapsedMs = $run.elapsedMs
        exitCode = $run.code
    })
    if ($run.stdout -cnotmatch '\A[^\r\n]+\n\z') {
        throw "Expected exactly one LF-terminated JSON line for $($Arguments[0]); exit $($run.code); stderr: $($run.stderr)"
    }
    $json = $run.stdout | ConvertFrom-Json -AsHashtable
    Assert-Equal $json.code $run.code "$($Arguments[0]) process exit"
    return $json
}

function Invoke-FixtureTool([string]$Tool, [string[]]$Arguments) {
    $path = Join-Path ([Environment]::SystemDirectory) $Tool
    $run = Invoke-Child $path $Arguments
    if ($run.code -ne 0) {
        throw "$Tool exited $($run.code). $($run.stderr.Trim()) $($run.stdout.Trim())"
    }
}

function Assert-Equal($Actual, $Expected, [string]$Label) {
    if ($Actual -cne $Expected) { throw "$Label expected [$Expected], got [$Actual]" }
}

function Assert-Scan($Response, [int]$Matched, [int]$Limit = 100) {
    Assert-Equal $Response.v 1 'v'
    Assert-Equal $Response.source 'scan' 'source'
    Assert-Equal $Response.generation 0 'generation'
    Assert-Equal $Response.ageMs 0 'ageMs'
    Assert-Equal $Response.code 0 'code'
    Assert-Equal $null $Response.reason 'reason'
    Assert-Equal $Response.skipped 0 'skipped'
    Assert-Equal $Response.matched $Matched 'matched'
    $count = [Math]::Min($Matched, $Limit)
    Assert-Equal $Response.items.Count $count 'items.Count'
    Assert-Equal $Response.truncated ($count -lt $Matched) 'truncated'
}

function Assert-UsageCounts($Actual, $Expected, [string]$Label) {
    foreach ($field in $usageFields) {
        if ($Actual[$field] -isnot [long] -and $Actual[$field] -isnot [int]) {
            throw "$Label.$field did not contain a JSON integer"
        }
        Assert-Equal $Actual[$field] $Expected[$field] "$Label.$field"
    }
}

function Get-UsageCounts($Files) {
    $counts = [ordered]@{ files = 0; logicalBytes = 0L; allocatedBytes = 0L; sharedBytes = 0L
        singleLinkBytes = 0L; unknownFiles = 0 }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $Files) {
        $counts.files++
        $counts.logicalBytes += $file.logicalBytes
        if ($seen.Add($file.identity)) {
            $counts.allocatedBytes += $file.allocatedBytes
            if ($file.links -gt 1) { $counts.sharedBytes += $file.allocatedBytes }
        }
    }
    $counts.singleLinkBytes = $counts.allocatedBytes - $counts.sharedBytes
    return $counts
}

function Assert-Usage($Response, $Rows, $Totals, [string]$Sort, [int]$Reparse, [int]$Limit = 100) {
    Assert-Scan $Response $Rows.Count $Limit
    Assert-Equal $Response.sort $Sort 'sort'
    Assert-Equal $Response.skippedReparse $Reparse 'skippedReparse'
    if ($Response.totals.Contains('path')) { throw 'totals contains a path' }
    Assert-UsageCounts $Response.totals $Totals 'totals'

    $sortField = $Sort + 'Bytes'
    $sorted = @($Rows.Keys | Sort-Object -Property @{ Expression = { $Rows[$_][$sortField] }; Descending = $true }, @{ Expression = { $_ } })
    for ($i = 0; $i -lt $Response.items.Count; $i++) {
        $item = $Response.items[$i]
        Assert-Equal $item.path $sorted[$i] "items[$i].path"
        Assert-UsageCounts $item $Rows[$item.path] $item.path
    }
}

function New-ExpectedFile([string]$RelativePath, [long]$Length, [string]$Identity = $RelativePath,
    [uint32]$Links = 1, [string]$Kind = 'ordinary') {
    $path = Join-Path $fixture $RelativePath
    $standard = [DirSizerD04Oracle]::ReadStandard($path)
    Assert-Equal $standard.Directory 0 "$RelativePath handle directory bit"
    Assert-Equal $standard.EndOfFile $Length "$RelativePath handle logical length"
    Assert-Equal $standard.NumberOfLinks $Links "$RelativePath handle link count"
    $allocated = $standard.AllocationSize
    if ($Kind -ne 'ordinary') {
        $allocated = [DirSizerD04Oracle]::ReadCompressedSize($path)
        if ($allocated -le 0 -or $allocated -ge $Length) {
            throw "$RelativePath expected positive physical allocation smaller than the logical length, got $allocated"
        }
    }
    if ($allocated -lt 0) { throw "$RelativePath returned negative allocation" }
    $separator = $RelativePath.IndexOf('/')
    $group = if ($separator -lt 0) { '.' } else { $RelativePath.Substring(0, $separator) }
    return [pscustomobject]@{
        path = $RelativePath
        group = $group
        identity = $Identity
        logicalBytes = $Length
        allocatedBytes = $allocated
        links = $Links
        oracle = if ($Kind -eq 'ordinary') { 'NtQueryInformationFile(FileStandardInformation)' } else { 'GetCompressedFileSizeW' }
    }
}

function New-PlainFile([string]$RelativePath, [byte[]]$Bytes) {
    $path = Join-Path $fixture $RelativePath
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllBytes($path, $Bytes)
    return $path
}

function Initialize-Oracle {
    if ('DirSizerD04Oracle' -as [type]) { return }
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class DirSizerD04Oracle
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock status,
        out StandardInfo info, uint length, int informationClass);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    public static StandardInfo ReadStandard(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        const int fileStandardInformation = 5;
        int status = NtQueryInformationFile(file, out _, out StandardInfo info,
            (uint)Marshal.SizeOf<StandardInfo>(), fileStandardInformation);
        if (status != 0)
            throw new IOException($"NtQueryInformationFile returned NTSTATUS 0x{status:X8} for {path}");
        return info;
    }

    public static long ReadCompressedSize(string path)
    {
        uint low = GetCompressedFileSizeW(path, out uint high);
        int error = Marshal.GetLastWin32Error();
        if (low == uint.MaxValue && error != 0)
            throw new Win32Exception(error, $"GetCompressedFileSizeW failed for {path}");
        return checked((long)(((ulong)high << 32) | low));
    }
}
"@
}

function Test-Usage {
    Initialize-Oracle
    $empty = Join-Path $fixture 'empty'
    [void][IO.Directory]::CreateDirectory($empty)

    $singleFiles = [Collections.Generic.List[object]]::new()
    $ordinary = [ordered]@{
        'empty-file/empty.bin' = [byte[]]::new(0)
        'small/small.bin' = [byte[]](1..137)
        'normal/normal.bin' = [byte[]]([byte[]](0..255) * 4097)
        'obj/object.bin' = [byte[]](10..99)
    }
    foreach ($path in $ordinary.Keys) {
        $bytes = $ordinary[$path]
        $null = New-PlainFile $path $bytes
        $singleFiles.Add((New-ExpectedFile $path $bytes.Length))
    }

    $compressed = $null
    try {
        $pattern = [byte[]]::new(1MB)
        for ($i = 0; $i -lt $pattern.Length; $i += 4096) { $pattern[$i] = 42 }
        $compressed = New-PlainFile 'compressed/compressed.bin' $pattern
        Invoke-FixtureTool 'compact.exe' @('/C', $compressed)
        if (([IO.File]::GetAttributes($compressed) -band [IO.FileAttributes]::Compressed) -eq 0) {
            throw 'The compressed attribute was absent after compact.exe.'
        }
    } catch {
        Add-Case 'compressed allocation' 'BLOCKED' $_.Exception.Message
        if ($null -ne $compressed) {
            [IO.File]::Delete($compressed)
            [IO.Directory]::Delete((Split-Path -Parent $compressed))
        }
        $compressed = $null
    }
    if ($null -ne $compressed) {
        $singleFiles.Add((New-ExpectedFile 'compressed/compressed.bin' 1MB -Kind compressed))
    }

    $sparse = $null
    try {
        $block = [byte[]]::new(1MB)
        [Array]::Fill[byte]($block, 42)
        $sparse = New-PlainFile 'sparse/sparse.bin' $block
        $file = [IO.File]::Open($sparse, [IO.FileMode]::Append)
        try {
            for ($i = 1; $i -lt 16; $i++) { $file.Write($block, 0, $block.Length) }
            $file.Flush($true)
        } finally {
            $file.Dispose()
        }
        $beforeHole = [DirSizerD04Oracle]::ReadCompressedSize($sparse)
        Invoke-FixtureTool 'fsutil.exe' @('sparse', 'setflag', $sparse)
        Invoke-FixtureTool 'fsutil.exe' @('sparse', 'setrange', $sparse, '4194304', '4194304')
        if (([IO.File]::GetAttributes($sparse) -band [IO.FileAttributes]::SparseFile) -eq 0) {
            throw 'The sparse attribute was absent after fsutil.exe.'
        }
        $afterHole = [DirSizerD04Oracle]::ReadCompressedSize($sparse)
        if ($beforeHole - $afterHole -lt 4MB) {
            throw "The interior 4 MiB range did not deallocate (before $beforeHole B, after $afterHole B)."
        }
    } catch {
        Add-Case 'sparse allocation' 'BLOCKED' $_.Exception.Message
        if ($null -ne $sparse) {
            [IO.File]::Delete($sparse)
            [IO.Directory]::Delete((Split-Path -Parent $sparse))
        }
        $sparse = $null
    }
    if ($null -ne $sparse) {
        $hole = New-ExpectedFile 'sparse/sparse.bin' 16MB -Kind sparse
        Assert-Equal $hole.allocatedBytes $afterHole 'sparse allocation after deallocation'
        $singleFiles.Add($hole)
    }

    $linkNames = @('hard-a.bin', 'obj/hard-b.bin', 'obj/nested/hard-c.bin')
    try {
        $target = New-PlainFile $linkNames[0] ([byte[]](21..120))
        [void][IO.Directory]::CreateDirectory((Join-Path $fixture 'obj/nested'))
        foreach ($name in $linkNames[1..2]) {
            $null = New-Item -ItemType HardLink -Path (Join-Path $fixture $name) -Target $target
        }
    } catch {
        Add-Case 'hardlink accounting' 'BLOCKED' $_.Exception.Message
        foreach ($name in $linkNames) { [IO.File]::Delete((Join-Path $fixture $name)) }
        $linkNames = @()
    }

    $skippedReparse = 0
    try {
        $null = New-Item -ItemType Junction -Path $junction -Target (Join-Path $fixture 'normal')
        if (([IO.File]::GetAttributes($junction) -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            throw 'The junction did not have the reparse point attribute.'
        }
        if (-not [IO.File]::Exists((Join-Path $junction 'normal.bin'))) {
            throw 'The junction did not resolve to the nonempty normal fixture.'
        }
        $skippedReparse = 1
    } catch {
        if (Test-Path -LiteralPath $junction) { throw }
        Add-Case 'junction exclusion' 'BLOCKED' $_.Exception.Message
    }

    $states = [Collections.Generic.List[object]]::new()
    $lastState = if ($linkNames.Count -eq 0) { 0 } else { 2 }
    for ($step = 0; $step -le $lastState; $step++) {
        if ($step -gt 0) { [IO.File]::Delete((Join-Path $fixture $linkNames[$step - 1])) }
        $linkCount = $linkNames.Count - $step
        $files = $singleFiles.ToArray()
        for ($i = $step; $i -lt $linkNames.Count; $i++) {
            $files += New-ExpectedFile $linkNames[$i] 100 -Identity hardlink -Links $linkCount
        }

        $rows = [ordered]@{ empty = (Get-UsageCounts @()) }
        foreach ($group in ($files | Group-Object -Property group)) {
            $rows[$group.Name] = Get-UsageCounts $group.Group
        }
        $totals = Get-UsageCounts $files
        $allocated = Invoke-Agent @('usage', '--root', $fixture, '--limit', '100')
        Assert-Usage $allocated $rows $totals 'allocated' $skippedReparse
        $states.Add([pscustomobject]@{
            remaining = $linkCount
            references = @($files | Where-Object identity -eq 'hardlink')
            elapsedMs = $timings[$timings.Count - 1].elapsedMs
            expected = [pscustomobject]@{ rows = $rows; totals = $totals }
            actual = [pscustomobject]@{ rows = $allocated.items; totals = $allocated.totals }
        })

        if ($step -eq 0) {
            $logical = Invoke-Agent @('usage', '--root', $fixture, '--sort', 'logical', '--limit', '100')
            Assert-Usage $logical $rows $totals 'logical' $skippedReparse
            $limited = Invoke-Agent @('usage', '--root', $fixture, '--sort', 'allocated', '--limit', '1')
            Assert-Usage $limited $rows $totals 'allocated' $skippedReparse 1
            Add-Case 'sorts and limit' 'PASS' 'Both complete row orders matched. Limit 1 preserved every totals field.' @{
                allocatedOrder = @($allocated.items.path); logicalOrder = @($logical.items.path); limitedRows = $limited.items
            }

            $m1Files = @($files | Where-Object group -cne 'obj' | Sort-Object path)
            $find = Invoke-Agent @('find', '*.bin', '--root', $fixture, '--limit', '100')
            Assert-Scan $find $m1Files.Count
            for ($i = 0; $i -lt $m1Files.Count; $i++) {
                Assert-Equal $find.items[$i].path $m1Files[$i].path "find.items[$i].path"
                Assert-Equal $find.items[$i].bytes $m1Files[$i].logicalBytes "find.items[$i].bytes"
            }

            $m1Paths = @($rows.Keys | Where-Object { $_ -cne '.' -and $_ -cne 'obj' } | Sort-Object)
            $map = Invoke-Agent @('map', '--root', $fixture, '--depth', '4', '--limit', '100')
            Assert-Scan $map $m1Paths.Count
            for ($i = 0; $i -lt $m1Paths.Count; $i++) {
                $path = $m1Paths[$i]
                Assert-Equal $map.items[$i].path $path "map.items[$i].path"
                Assert-Equal $map.items[$i].files $rows[$path].files "map.items[$i].files"
                Assert-Equal $map.items[$i].bytes $rows[$path].logicalBytes "map.items[$i].bytes"
            }
            $detail = 'Exact logical lengths on the usage tree, with obj excluded.'
            if ($skippedReparse -eq 1) { $detail += ' The junction was excluded as well.' }
            Add-Case 'find and map' 'PASS' $detail @{
                find = $find.items; map = $map.items; probeCalls = 'See Program.RunQuery and DiskSource source review.'
            }
        }
    }

    Add-Case 'ordinary allocation and obj traversal' 'PASS' 'The independent handle values matched ordinary usage rows and totals. The empty directory was returned.' @{
        references = @($singleFiles | Where-Object oracle -like 'NtQueryInformationFile*')
        initialUsage = $states[0]
    }
    if ($null -ne $compressed) {
        Add-Case 'compressed allocation' 'PASS' 'The single-file usage row matched GetCompressedFileSizeW.' @{
            reference = @($singleFiles | Where-Object group -ceq 'compressed')[0]
            actual = @($states[0].actual.rows | Where-Object path -ceq 'compressed')[0]
        }
    }
    if ($null -ne $sparse) {
        Add-Case 'sparse allocation' 'PASS' 'The single-file usage row matched GetCompressedFileSizeW after deallocation of an interior 4 MiB range.' @{
            allocationBeforeHole = $beforeHole; reference = $hole
            actual = @($states[0].actual.rows | Where-Object path -ceq 'sparse')[0]
        }
    }
    if ($linkNames.Count -gt 0) {
        Add-Case 'hardlink accounting' 'PASS' 'All affected rows and totals matched at 3, 2, and 1 names.' @{
            states = $states.ToArray()
        }
    }
    if ($skippedReparse -eq 1) {
        Add-Case 'junction exclusion' 'PASS' 'The nonempty junction was excluded, skippedReparse was 1, and the result remained complete.'
    }
}

function Assert-RegularDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a regular directory at $Path"
    }
}

try {
    [void][IO.Directory]::CreateDirectory($artifacts)
    Assert-RegularDirectory $artifacts
    [void][IO.Directory]::CreateDirectory($results)
    Assert-RegularDirectory $results

    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($artifacts))
    $volume = $drive.DriveFormat
    if ($volume -ne 'NTFS' -or $drive.DriveType -eq [IO.DriveType]::Network) {
        Add-Case 'local NTFS' 'BLOCKED' "The artifacts volume is $volume ($($drive.DriveType))."
    } else {
        $null = New-Item -ItemType Directory -Path $fixture
        $ownsFixture = $true
        Test-Usage
    }
} catch {
    $failures = $true
    Add-Case 'test execution' 'FAIL' $_.Exception.Message @{ stack = $_.ScriptStackTrace }
} finally {
    if ($ownsFixture) {
        try {
            $resolved = (Resolve-Path -LiteralPath $fixture).ProviderPath
            if ([IO.Path]::GetDirectoryName($resolved) -ine $artifacts -or
                [IO.Path]::GetFileName($resolved) -cne "agent-usage-d04-$runId") {
                throw "Unsafe fixture cleanup path: $resolved"
            }
            Assert-RegularDirectory $resolved
            if (Test-Path -LiteralPath $junction) {
                if (([IO.File]::GetAttributes($junction) -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
                    throw "Refusing to remove an unexpected junction entry: $junction"
                }
                [IO.Directory]::Delete($junction)
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        } catch {
            $failures = $true
            Add-Case 'fixture cleanup' 'FAIL' $_.Exception.Message
        }
    }
}
$blocked = @($cases | Where-Object status -ceq 'BLOCKED')
$status = if ($failures) { 'FAIL' } elseif ($blocked.Count -gt 0) { 'BLOCKED' } else { 'PASS' }
$report = [pscustomobject]@{
    schema = 1; status = $status; exe = $resolvedExe; fixture = $fixture; volume = $volume
    cases = $cases.ToArray(); timings = $timings.ToArray()
}
Assert-RegularDirectory $results
$report | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Host "Report at $reportPath"
if ($failures) { exit 1 }
if ($blocked.Count -gt 0) { exit 3 }
