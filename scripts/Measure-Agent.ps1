[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Exe,
    [ValidateRange(1, 1000000)][int]$Files = 10000,
    [ValidateRange(1, 100)][int]$Runs = 30,
    [ValidateRange(5, 300)][int]$TimeoutSec = 60,
    [string]$ResultsPath
)

$ErrorActionPreference = 'Stop'
$exePath = (Resolve-Path -LiteralPath $Exe).Path
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts'))
$runId = [guid]::NewGuid().ToString('N')
$fixture = Join-Path $artifactRoot "measure-$runId"
$logPath = if ($ResultsPath) {
    [IO.Path]::GetFullPath($ResultsPath)
} else {
    Join-Path $artifactRoot "agent-review-results/measure-$runId.json"
}
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$records = [Collections.Generic.List[object]]::new()
$order = [Collections.Generic.List[string]]::new()
$sampleIntervalMs = 50

if (-not ('DirSizerMeasureIO' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

public static class DirSizerMeasureIO
{
    public static void CreateFixture(string root, int files)
    {
        byte[] data = { 120 };
        for (int first = 0; first < files; first += 100)
        {
            string directory = Path.Combine(root, $"d{first / 100:D5}");
            Directory.CreateDirectory(directory);
            int count = Math.Min(100, files - first);
            for (int file = 0; file < count; file++)
            {
                string extension = file % 10 == 0 ? ".cs" : ".txt";
                File.WriteAllBytes(Path.Combine(directory, $"f{file:D3}{extension}"), data);
            }
        }
    }

    public static async Task<(long End, byte[] Bytes)> ReadResponse(Stream stream)
    {
        var buffer = new byte[4096];
        using var response = new MemoryStream();
        while (true)
        {
            int count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            long end = Stopwatch.GetTimestamp();
            if (count == 0)
                throw new EndOfStreamException("Agent closed stdout before the response LF.");
            int lf = Array.IndexOf(buffer, (byte)10, 0, count);
            if (lf >= 0 && lf != count - 1)
                throw new InvalidDataException("Agent sent data after the response LF.");
            response.Write(buffer, 0, count);
            if (response.Length > 256 * 1024 || (lf < 0 && response.Length == 256 * 1024))
                throw new InvalidDataException("Agent response exceeds 256 KiB.");
            if (lf >= 0)
                return (end, response.ToArray());
        }
    }

    public static async Task<long> WaitForExit(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return Stopwatch.GetTimestamp();
    }

    [StructLayout(LayoutKind.Sequential)]
    public class MemoryStatus
    {
        public uint Length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile;
        public ulong TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus status);
}

public sealed class DirSizerMeasureCacheUnavailable : Exception
{
    public DirSizerMeasureCacheUnavailable(string reason) : base(reason) { }
}
"@
}

function New-Process([string]$Path, [string[]]$Arguments, [bool]$Session) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $Session
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) {
        $info.ArgumentList.Add($argument)
    }
    if ($Session) {
        $info.StandardInputEncoding = $utf8
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    return $process
}

function Get-ProcessMemory([Diagnostics.Process]$Process) {
    if ($null -eq $Process) { return }
    try {
        $Process.Refresh()
        if (-not $Process.HasExited) {
            return [pscustomobject]@{
                WorkingSetBytes = $Process.WorkingSet64
                PeakWorkingSetBytes = $Process.PeakWorkingSet64
                PrivateBytes = $Process.PrivateMemorySize64
            }
        }
    } catch [InvalidOperationException], [ComponentModel.Win32Exception] {
        # A short-lived process may exit before its counters can be read.
    }
}

function Update-MemoryMax($Statistics, [Diagnostics.Process]$Process) {
    if ($null -eq $Statistics) { return }
    $sample = Get-ProcessMemory $Process
    if ($null -eq $sample) { return }
    $Statistics.Samples++
    $Statistics.PeakWorkingSet64Bytes = [Math]::Max([long]$Statistics.PeakWorkingSet64Bytes, $sample.PeakWorkingSetBytes)
    $Statistics.PrivateSampleMaxBytes = [Math]::Max([long]$Statistics.PrivateSampleMaxBytes, $sample.PrivateBytes)
}

function Wait-TimedTask($Task, [long]$Started, $Session, $Memory) {
    while (-not $Task.Wait($sampleIntervalMs)) {
        Update-MemoryMax $Memory.Parent $Session.Parent
        Update-MemoryMax $Memory.Child $Session.Worker
        if ((([Diagnostics.Stopwatch]::GetTimestamp() - $Started) / [Diagnostics.Stopwatch]::Frequency) -ge $TimeoutSec) {
            throw "Measurement timed out after $TimeoutSec seconds."
        }
    }
}

function Start-Session([string]$Mode) {
    $arguments = @('serve', '--root', $fixture, '--cache', $Mode)
    if ($Mode -ne 'off') { $arguments += @('--budget-mib', '64') }
    if ($Mode -eq 'idle') { $arguments += @('--idle-sec', '300') }
    $parent = New-Process $exePath $arguments $true
    try {
        if (-not $parent.Start()) { throw 'Could not start serve.' }
        return [pscustomobject]@{
            Parent = $parent
            Worker = $null
            ErrorTask = $parent.StandardError.ReadToEndAsync()
        }
    } catch {
        $parent.Dispose()
        throw
    }
}

function Stop-Session($Session) {
    if ($null -eq $Session) { return }
    try {
        $parent = $Session.Parent
        if (-not $parent.HasExited) {
            $parent.StandardInput.Close()
            if (-not $parent.WaitForExit(2000)) {
                $parent.Kill($true)
                if (-not $parent.WaitForExit(5000)) { throw 'Owned session parent did not exit.' }
            }
        }
        if ($null -ne $Session.Worker -and -not $Session.Worker.WaitForExit(1000)) {
            $Session.Worker.Kill()
            [void]$Session.Worker.WaitForExit(5000)
            throw 'Owned worker survived parent EOF.'
        }
        if (-not $Session.ErrorTask.Wait(3000)) { throw 'Timed out draining serve stderr.' }
        if ($parent.ExitCode -ne 0 -or $Session.ErrorTask.Result) {
            throw "Serve exited with code $($parent.ExitCode). $($Session.ErrorTask.Result)"
        }
    } finally {
        if ($null -ne $Session.Worker) { $Session.Worker.Dispose() }
        $Session.Parent.Dispose()
    }
}

function Send-Request($Session, [hashtable]$Request, $Memory) {
    $wire = (ConvertTo-Json -InputObject $Request -Compress) + [char]10
    $inputStream = $Session.Parent.StandardInput
    $outputStream = $Session.Parent.StandardOutput.BaseStream
    $received = [DirSizerMeasureIO]::ReadResponse($outputStream)
    $started = [Diagnostics.Stopwatch]::GetTimestamp()
    $inputStream.Write($wire)
    $inputStream.Flush()
    Wait-TimedTask $received $started $Session $Memory
    $result = $received.Result
    Update-MemoryMax $Memory.Parent $Session.Parent
    Update-MemoryMax $Memory.Child $Session.Worker
    $raw = $utf8.GetString($result.Item2)
    return [pscustomobject]@{
        Ms = 1000.0 * ($result.Item1 - $started) / [Diagnostics.Stopwatch]::Frequency
        Bytes = $result.Item2.Length
        Response = ConvertFrom-Json -InputObject $raw -AsHashtable
    }
}

function Invoke-Process([string]$Path, [string[]]$Arguments, $Memory) {
    $process = New-Process $Path $Arguments $false
    $output = [IO.MemoryStream]::new()
    $launched = $false
    try {
        $started = [Diagnostics.Stopwatch]::GetTimestamp()
        if (-not $process.Start()) { throw "Could not start $Path." }
        $launched = $true
        $exited = [DirSizerMeasureIO]::WaitForExit($process)
        $errorTask = $process.StandardError.ReadToEndAsync()
        $outputTask = $process.StandardOutput.BaseStream.CopyToAsync($output)
        Update-MemoryMax $Memory.Parent $process
        Wait-TimedTask $exited $started @{ Parent = $process; Worker = $null } $Memory
        if (-not $outputTask.Wait(3000) -or -not $errorTask.Wait(3000)) {
            throw "Timed out draining output of $Path."
        }
        if ($process.ExitCode -ne 0 -or $errorTask.Result) {
            throw "$Path exited with code $($process.ExitCode). $($errorTask.Result)"
        }
        return [pscustomobject]@{
            Ms = 1000.0 * ($exited.Result - $started) / [Diagnostics.Stopwatch]::Frequency
            Bytes = $output.Length
            Output = $output.ToArray()
        }
    } finally {
        if ($launched -and -not $process.HasExited) {
            $process.Kill($true)
            [void]$process.WaitForExit(5000)
        }
        $process.Dispose()
        $output.Dispose()
    }
}

function Assert-Response($Result, [string]$Source, [int]$Matched, [switch]$RetainedStatus) {
    $response = $Result.Response
    if ($response.code -ne 0 -or $response.matched -ne $Matched) {
        throw "Unexpected response: $(ConvertTo-Json -InputObject $response -Compress -Depth 8)"
    }
    if (($RetainedStatus -or $Source -in 'build', 'hit') -and $response.reason -in 'pressure', 'budget') {
        $records.Add([pscustomobject]@{
            Case = $route
            Kind = 'cache-unavailable-response'
            ResponseSource = $response.source
            Reason = $response.reason
            Ms = $Result.Ms
            OutputBytes = $Result.Bytes
        })
        throw [DirSizerMeasureCacheUnavailable]::new($response.reason)
    }
    if ($response.source -cne $Source -or $null -ne $response.reason) {
        throw "Expected $Source. Received $(ConvertTo-Json -InputObject $response -Compress -Depth 8)"
    }
}

function Open-Worker($Session, $Memory) {
    $status = Send-Request $Session @{ op = 'status' } $Memory
    Assert-Response $status 'none' 0 -RetainedStatus
    $workerId = $status.Response.workerPid
    if ($null -eq $workerId) {
        throw 'Worker status omitted the PID after a successful build.'
    }
    $worker = [Diagnostics.Process]::GetProcessById($workerId)
    try {
        $null = $worker.Handle
        $Session.Worker = $worker
        Update-MemoryMax $Memory.Child $worker
    } catch {
        $worker.Dispose()
        throw
    }
}

function Release-Worker($Session, $Memory) {
    $workerId = $Session.Worker.Id
    Update-MemoryMax $Memory.Parent $Session.Parent
    Update-MemoryMax $Memory.Child $Session.Worker
    # Capture post-release counters separately from active session samples.
    $release = Send-Request $Session @{ op = 'release' } $null
    Assert-Response $release 'none' 0
    if ($null -ne $release.Response.workerPid -or -not $Session.Worker.WaitForExit(1000)) {
        throw "Owned worker $workerId survived release."
    }
    $Session.Worker.Dispose()
    $Session.Worker = $null
    $sample = Get-ProcessMemory $Session.Parent
    $records.Add([pscustomobject]@{
        Case = $route
        Kind = 'release'
        ReleaseWorkerPid = $workerId
        ParentWorkingSetAfterReleaseBytes = $sample.WorkingSetBytes
        ParentPrivateBytesAfterRelease = $sample.PrivateBytes
    })
}

function New-MemoryStatistics {
    return [pscustomobject]@{
        Samples = 0
        PeakWorkingSet64Bytes = $null
        PrivateSampleMaxBytes = $null
    }
}

function Invoke-Series([string]$Name, [scriptblock]$Measure) {
    # Reclaim the harness's prior route allocations before starting the next timer.
    [GC]::Collect()
    $route = $Name
    $order.Add($route)
    $session = $null
    $memory = @{ Parent = New-MemoryStatistics; Child = New-MemoryStatistics }
    $times = [Collections.Generic.List[double]]::new()
    $bytes = [Collections.Generic.List[long]]::new()
    $initial = $null
    try {
        if ($route -eq 'serve-off') { $session = Start-Session 'off' }
        if ($route -in 'hit', 'release-rebuild') {
            $session = Start-Session 'keep'
            $build = Send-Request $session $request $memory
            Assert-Response $build 'build' $cs
            Open-Worker $session $memory
        }
        for ($iteration = 0; $iteration -le $Runs; $iteration++) {
            $sample = & $Measure
            if ($iteration -eq 0) {
                $initial = $sample
                $records.Add([pscustomobject]@{
                    Case = $route
                    Kind = 'independent-initial'
                    Ms = $sample.Ms
                    OutputBytes = $sample.Bytes
                })
            } else {
                $times.Add($sample.Ms)
                $bytes.Add($sample.Bytes)
            }
        }
        if ($route -eq 'hit') { Release-Worker $session $memory }
        $sorted = @($times | Sort-Object)
        $middle = [int][Math]::Floor($Runs / 2)
        $median = if ($Runs % 2) { $sorted[$middle] } else { ($sorted[$middle - 1] + $sorted[$middle]) / 2 }
        $p95 = $sorted[[int]([Math]::Ceiling(0.95 * $Runs) - 1)]
        $records.Add([pscustomobject]@{
            Case = $route
            Kind = 'repeat-summary'
            Stats = [pscustomobject]@{
                MedianMs = [Math]::Round($median, 3)
                P95Ms = [Math]::Round($p95, 3)
                RawMs = $times.ToArray()
                Samples = $times.Count
            }
            OutputBytes = $bytes.ToArray()
        })
    } catch [DirSizerMeasureCacheUnavailable] {
        $records.Add([pscustomobject]@{
            Case = $route
            Kind = 'blocked'
            Reason = $_.Exception.Message
            InitialMeasured = $null -ne $initial
            RepeatMs = $times.ToArray()
            RepeatOutputBytes = $bytes.ToArray()
        })
    } finally {
        if ($route -notlike 'baseline:*') {
            $records.Add([pscustomobject]@{
                Case = $route
                Kind = 'memory-samples'
                Parent = $memory.Parent
                Child = $memory.Child
                SampleIntervalMs = $sampleIntervalMs
            })
        }
        Stop-Session $session
    }
}

$fixtureCreated = $false
$failure = $null
try {
    [void][IO.Directory]::CreateDirectory($artifactRoot)
    if (([IO.File]::GetAttributes($artifactRoot) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "The artifact root is a reparse point: $artifactRoot"
    }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($logPath))
    if (Test-Path -LiteralPath $fixture) { throw "Fixture path already exists: $fixture" }
    [void][IO.Directory]::CreateDirectory($fixture)
    $fixtureCreated = $true
    $folders = [int][Math]::Ceiling($Files / 100.0)
    [DirSizerMeasureIO]::CreateFixture($fixture, $Files)
    $cs = [int][Math]::Ceiling($Files / 10.0)
    $request = @{ op = 'find'; name = '*.cs'; limit = 30 }
    $singleArgs = @('find', '*.cs', '--limit', '30', '--root', $fixture)
    $mem = [DirSizerMeasureIO+MemoryStatus]::new()
    $memoryRead = [DirSizerMeasureIO]::GlobalMemoryStatusEx($mem)
    $cpu = Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -ErrorAction SilentlyContinue
    $records.Add([pscustomobject]@{
        Case = 'environment'
        Cpu = $cpu.ProcessorNameString
        RamMiB = if ($memoryRead) { [Math]::Round($mem.TotalPhys / 1MB) }
        AvailableRamMiBAfterFixture = if ($memoryRead) { [Math]::Round($mem.AvailPhys / 1MB, 1) }
        Os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
        Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        Build = (Get-Item -LiteralPath $exePath).VersionInfo.FileVersion
        Exe = $exePath
        ExeSha256 = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash
        Files = $Files
        FolderCount = $folders
        BytesPerFile = 1
        CsCount = $cs
        Runs = $Runs
    })
    Invoke-Series 'single' {
        $x = Invoke-Process $exePath $singleArgs $memory
        $x | Add-Member -NotePropertyName Response -NotePropertyValue (ConvertFrom-Json -InputObject ($utf8.GetString($x.Output)) -AsHashtable)
        Assert-Response $x 'scan' $cs
        $x
    }
    Invoke-Series 'serve-off' {
        $x = Send-Request $session $request $memory
        Assert-Response $x 'scan' $cs
        $x
    }
    Invoke-Series 'idle-initial' {
        $idle = Start-Session 'idle'
        try {
            $x = Send-Request $idle $request $memory
            Assert-Response $x 'build' $cs
            Open-Worker $idle $memory
            Release-Worker $idle $memory
            $x
        } finally {
            Stop-Session $idle
        }
    }
    Invoke-Series 'hit' {
        $x = Send-Request $session $request $memory
        Assert-Response $x 'hit' $cs
        $x
    }
    Invoke-Series 'release-rebuild' {
        Release-Worker $session $memory
        $x = Send-Request $session $request $memory
        Assert-Response $x 'build' $cs
        Open-Worker $session $memory
        $x
    }
    Invoke-Series 'baseline:Get-ChildItem-Recurse-File-Filter' {
        $started = [Diagnostics.Stopwatch]::GetTimestamp()
        $items = @(Get-ChildItem -LiteralPath $fixture -Recurse -File -Filter '*.cs')
        $end = [Diagnostics.Stopwatch]::GetTimestamp()
        if ($items.Count -ne $cs) { throw "Get-ChildItem returned $($items.Count) files, expected $cs." }
        # The cmdlet returns objects. Report their full paths rendered as UTF-8 with LF.
        $byteCount = 0L
        foreach ($item in $items) {
            $byteCount += $utf8.GetByteCount($item.FullName) + 1
        }
        [pscustomobject]@{
            Ms = 1000.0 * ($end - $started) / [Diagnostics.Stopwatch]::Frequency
            Bytes = $byteCount
        }
    }
    $rg = Get-Command rg -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($rg) {
        Invoke-Series 'baseline:rg-files-hidden-no-ignore' {
            $x = Invoke-Process $rg.Source @('--files', '--hidden', '--no-ignore', '-g', '*.cs', $fixture) $null
            $lines = ($utf8.GetString($x.Output)).TrimEnd([char]10).Split([char]10)
            if ($lines.Count -ne $cs) { throw "rg returned $($lines.Count) files, expected $cs." }
            $x
        }
    } else {
        $records.Add([pscustomobject]@{ Case = 'baseline:rg-files-hidden-no-ignore'; Kind = 'unavailable' })
    }
} catch {
    $failure = $_.Exception.Message
    $records.Add([pscustomobject]@{ Case = 'run-failure'; Reason = $failure })
    throw
} finally {
    try {
        $result = [pscustomobject]@{
            RunId = $runId
            FixtureFiles = $Files
            FixtureRoot = $fixture
            Order = $order.ToArray()
            Failure = $failure
            MemoryNote = 'Peak working set is the process-lifetime OS peak. Private bytes are sampled. Null means unavailable.'
            GetChildItemOutputNote = 'Full path names encoded as UTF-8 with LF, calculated outside the enumeration timer.'
            Records = $records.ToArray()
        }
        [IO.File]::WriteAllText($logPath, ($result | ConvertTo-Json -Depth 10), $utf8)
        Write-Output "Wrote measurement results: $logPath"
    } finally {
        if ($fixtureCreated -and [IO.Directory]::Exists($fixture)) {
            $resolved = [IO.Path]::GetFullPath($fixture)
            $expected = [IO.Path]::Combine($artifactRoot, "measure-$runId")
            if ($resolved -cne $expected -or
                (([IO.File]::GetAttributes($artifactRoot) -bor [IO.File]::GetAttributes($resolved)) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to clean unexpected fixture directory: $resolved"
            }
            [IO.Directory]::Delete($resolved, $true)
        }
    }
}

if ($records | Where-Object Kind -EQ 'blocked' | Select-Object -First 1) { exit 2 }
