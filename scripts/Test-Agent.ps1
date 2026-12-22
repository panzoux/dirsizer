[CmdletBinding()]
param(
    [ValidateSet('Fixture', 'Cli')][string]$Mode = 'Fixture',
    [string]$Exe
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$casesPath = Join-Path $repoRoot 'docs\agent_cases.json'
$spec = Get-Content -LiteralPath $casesPath -Raw | ConvertFrom-Json -AsHashtable

function New-AgentFixture([string]$Parent) {
    $root = Join-Path $Parent ('dirsizer-agent-' + [guid]::NewGuid().ToString('N'))
    try {
        [void][IO.Directory]::CreateDirectory($root)
        foreach ($relative in $spec.files.Keys) {
            $path = Join-Path $root ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $content = [string]::new([char]'x', [int]$spec.files[$relative])
            [IO.File]::WriteAllText($path, $content, [Text.Encoding]::ASCII)
        }
        foreach ($relative in $spec.emptyDirs) { [void][IO.Directory]::CreateDirectory((Join-Path $root $relative)) }
    } catch {
        if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root, $true) }
        throw
    }
    return $root
}

function Assert-Fixture([string]$Root) {
    $expectedFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expectedDirs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $spec.files.Keys) {
        [void]$expectedFiles.Add($relative.Replace('/', '\'))
        $parent = [IO.Path]::GetDirectoryName($relative.Replace('/', '\'))
        while ($parent) { [void]$expectedDirs.Add($parent); $parent = [IO.Path]::GetDirectoryName($parent) }
    }
    foreach ($relative in $spec.emptyDirs) { [void]$expectedDirs.Add($relative.Replace('/', '\')) }
    $actualFiles = @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force)
    $actualDirs = @(Get-ChildItem -LiteralPath $Root -Recurse -Directory -Force)
    if ($actualFiles.Count -ne $expectedFiles.Count) { throw "Fixture file count $($actualFiles.Count) != $($expectedFiles.Count)." }
    if ($actualDirs.Count -ne $expectedDirs.Count) { throw "Fixture directory count $($actualDirs.Count) != $($expectedDirs.Count)." }
    foreach ($item in $actualFiles) {
        $relative = [IO.Path]::GetRelativePath($Root, $item.FullName)
        if (-not $expectedFiles.Contains($relative)) { throw "Unexpected fixture file: $relative" }
        $expectedLength = [long]$spec.files[$relative.Replace('\', '/')]
        if ($item.Length -ne $expectedLength) { throw "Wrong length for ${relative}: $($item.Length) != $expectedLength" }
    }
    foreach ($item in $actualDirs) {
        $relative = [IO.Path]::GetRelativePath($Root, $item.FullName)
        if (-not $expectedDirs.Contains($relative)) { throw "Unexpected fixture directory: $relative" }
    }
    foreach ($case in $spec.cases) {
        if ($case.expected.items.Count -gt $case.expected.matched) { throw 'Expected items exceed matched count.' }
        if ($case.expected.truncated -ne ($case.expected.items.Count -lt $case.expected.matched)) { throw "Inconsistent truncation expectation for $($case.request.op)." }
    }
    return [pscustomobject]@{ Files=$actualFiles.Count; Directories=$actualDirs.Count; Cases=$spec.cases.Count }
}

function Invoke-Agent([string]$Path, [string[]]$Arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Path; $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    foreach ($arg in $Arguments) { [void]$psi.ArgumentList.Add($arg) }
    $p = [Diagnostics.Process]::new(); $p.StartInfo = $psi
    try {
        if (-not $p.Start()) { throw "Could not start $Path" }
        $out = [IO.MemoryStream]::new()
        try {
            $err = $p.StandardError.ReadToEndAsync()
            $copy = $p.StandardOutput.BaseStream.CopyToAsync($out)
            if (-not $p.WaitForExit(30000)) { try { $p.Kill($true) } catch {}; throw "Timed out: $Path" }
            if (-not $copy.Wait(30000) -or -not $err.Wait(30000)) { try { $p.Kill($true) } catch {}; throw "Timed out draining output: $Path" }
            [pscustomobject]@{ ExitCode=$p.ExitCode; Bytes=$out.ToArray(); Stderr=$err.Result }
        } finally { $out.Dispose() }
    } finally { $p.Dispose() }
}

function Read-JsonLine([byte[]]$Bytes) {
    if ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF) { throw 'stdout must not contain a UTF-8 BOM.' }
    try { $text = [Text.UTF8Encoding]::new($false, $true).GetString($Bytes) } catch { throw 'stdout is not valid UTF-8.' }
    if ($text.Contains("`r") -or -not $text.EndsWith("`n", [StringComparison]::Ordinal) -or $text.Split("`n").Length -ne 2 -or [string]::IsNullOrWhiteSpace($text.TrimEnd("`n"))) { throw 'stdout must be exactly one nonempty JSON line terminated by LF.' }
    try { return ConvertFrom-Json -InputObject $text.TrimEnd("`n") -AsHashtable } catch { throw "Invalid JSON response: $text" }
}

function ConvertTo-Canonical($Value) {
    if ($null -eq $Value) { return 'null' }
    if ($Value -is [System.Collections.IDictionary]) {
        $parts = foreach ($key in @($Value.Keys | Sort-Object -CaseSensitive)) { (ConvertTo-Json -InputObject ([string]$key) -Compress) + ':' + (ConvertTo-Canonical $Value[$key]) }
        return '{' + ($parts -join ',') + '}'
    }
    if ($Value -is [array]) { return '[' + (($Value | ForEach-Object { ConvertTo-Canonical $_ }) -join ',') + ']' }
    return ConvertTo-Json -InputObject $Value -Compress -Depth 32
}

function Assert-Response($Actual, $Expected) {
    $required = @('v','code','items','matched','truncated','skipped','source','generation','ageMs','reason')
    $names = @($Actual.Keys)
    if ($names.Count -ne $required.Count -or @($names | Where-Object { $_ -cnotin $required }).Count -ne 0 -or @($required | Where-Object { $_ -cnotin $names }).Count -ne 0) { throw "Unexpected response field names: $($names -join ', ')" }
    foreach ($key in @('code','matched','skipped','v','generation','ageMs')) {
        if ($Actual[$key] -isnot [ValueType] -or $Actual[$key] -is [bool] -or $Actual[$key] -is [string]) { throw "Response '$key' must be numeric." }
    }
    foreach ($key in @('code','matched','truncated','skipped','items')) {
        $a = ConvertTo-Canonical $Actual[$key]; $e = ConvertTo-Canonical $Expected[$key]
        if ($a -cne $e) { throw "Response '$key' mismatch. expected=$e actual=$a" }
    }
    if ($Actual.v -ne 1 -or $Actual.source -cne 'scan' -or $Actual.generation -ne 0 -or $Actual.ageMs -ne 0 -or $null -ne $Actual.reason) { throw 'Response metadata does not match a single-process scan.' }
}

$artifactRoot = Join-Path $repoRoot 'artifacts'
[void][IO.Directory]::CreateDirectory($artifactRoot)
$fixture = $null
try {
    $fixture = New-AgentFixture $artifactRoot
    $fixtureSummary = Assert-Fixture $fixture
    if ($Mode -eq 'Fixture') { $fixtureSummary | ConvertTo-Json -Compress; exit 0 }
    if (-not $Exe) { throw '-Exe is required for Cli mode.' }
    $Exe = (Resolve-Path -LiteralPath $Exe).Path
    foreach ($case in $spec.cases) {
        $args = [Collections.Generic.List[string]]::new(); $args.Add([string]$case.request.op)
        foreach ($entry in $case.request.GetEnumerator()) {
            if ($entry.Key -eq 'op') { continue }
            if ($entry.Key -eq 'name') { $args.Add([string]$entry.Value) }
            else { $switch = switch ($entry.Key) { 'pathFilter' {'--path-filter'} default { "--$($entry.Key)" } }; $args.Add($switch); $args.Add([string]$entry.Value) }
        }
        $args.Add('--root'); $args.Add($fixture)
        $run = Invoke-Agent $Exe $args.ToArray()
        if ($run.ExitCode -ne [int]$case.expected.code) { throw "CLI exit $($run.ExitCode), expected $($case.expected.code): $($run.Stderr)" }
        $actual = Read-JsonLine $run.Bytes
        Assert-Response $actual $case.expected
    }
    $invalidChecks = 0
    foreach ($request in $spec.invalid) {
        if ($request.op -eq 'map' -and $request.ContainsKey('root')) { continue }
        $badArgs = [Collections.Generic.List[string]]::new(); $badArgs.Add([string]$request.op)
        foreach ($entry in $request.GetEnumerator()) {
            if ($entry.Key -eq 'op') { continue }
            if ($entry.Key -eq 'name') { $badArgs.Add([string]$entry.Value) }
            else { $switch = switch ($entry.Key) { 'pathFilter' {'--path-filter'} default { "--$($entry.Key)" } }; $badArgs.Add($switch); $badArgs.Add([string]$entry.Value) }
        }
        $badArgs.Add('--root'); $badArgs.Add($fixture)
        $run = Invoke-Agent $Exe $badArgs.ToArray()
        if ($run.ExitCode -ne 2) { throw "Invalid request exit $($run.ExitCode), expected 2: $($run.Stderr)" }
        $actual = Read-JsonLine $run.Bytes
        if ($actual.code -ne 2) { throw "Invalid response code $($actual.code), expected 2." }
        $invalidChecks++
    }
    $checks = @(
        @{ Args=@('find','*','--root',$fixture,'--mystery','x'); Code=2 },
        @{ Args=@('find','*','--root',$fixture,'--root',$fixture); Code=2 },
        @{ Args=@('find','*','--root',(Join-Path $fixture 'missing-root')); Code=1; Reason='root_unreadable' }
    )
    foreach ($check in $checks) {
        $run = Invoke-Agent $Exe $check.Args
        if ($run.ExitCode -ne $check.Code) { throw "Invalid-argument check exit $($run.ExitCode), expected $($check.Code): $($run.Stderr)" }
        $actual = Read-JsonLine $run.Bytes
        if ($actual.code -ne $check.Code) { throw "Response code $($actual.code), expected $($check.Code)." }
        $expectedReason = if ($check.ContainsKey('Reason')) { $check.Reason } else { 'invalid_request' }
        if ($actual.reason -cne $expectedReason -or $actual.items.Count -ne 0 -or $actual.matched -ne 0 -or $actual.truncated -ne $false -or $actual.skipped -ne 0 -or $actual.source -cne 'none' -or $actual.generation -ne 0 -or $actual.ageMs -ne 0) { throw 'Invalid request response does not match the failure envelope.' }
        $expectedKeys = @('v','code','items','matched','truncated','skipped','source','generation','ageMs','reason')
        if (@($actual.Keys | Where-Object { $_ -cnotin $expectedKeys }).Count -gt 0 -or @($expectedKeys | Where-Object { $_ -cnotin $actual.Keys }).Count -gt 0 -or $actual.Keys.Count -ne $expectedKeys.Count) { throw 'Invalid response field names.' }
    }
    Write-Output "PASS: $($spec.cases.Count) valid fixture cases and $($invalidChecks + $checks.Count) CLI rejection checks"
} finally {
    if ($fixture -and [IO.Directory]::Exists($fixture)) { [IO.Directory]::Delete($fixture, $true) }
}
