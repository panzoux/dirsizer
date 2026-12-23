[CmdletBinding()]
param(
    [ValidateSet('Fixture', 'Cli', 'Session', 'Refresh', 'Mcp')][string]$Mode = 'Fixture',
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
        Remove-OwnedDirectory $root $Parent 'dirsizer-agent-'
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
    $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $false
    foreach ($arg in $Arguments) { [void]$psi.ArgumentList.Add($arg) }
    $p = [Diagnostics.Process]::new(); $p.StartInfo = $psi
    try {
        if (-not $p.Start()) { throw "Could not start $Path" }
        $out = [IO.MemoryStream]::new()
        try {
            $copy = $p.StandardOutput.BaseStream.CopyToAsync($out)
            if (-not $p.WaitForExit(30000)) { try { $p.Kill($true) } catch {}; throw "Timed out: $Path" }
            if (-not $copy.Wait(30000)) { try { $p.Kill($true) } catch {}; throw "Timed out draining output: $Path" }
            [pscustomobject]@{ ExitCode=$p.ExitCode; Bytes=$out.ToArray(); Stderr='' }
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

function Assert-Response($Actual, $Expected, [string]$Source = 'scan', $Reason = $null) {
    $required = @('v','code','items','matched','truncated','skipped','source','generation','ageMs','reason','excluded','notice','upToDate')
    $names = @($Actual.Keys)
    if ($names.Count -ne $required.Count -or @($names | Where-Object { $_ -cnotin $required }).Count -ne 0 -or @($required | Where-Object { $_ -cnotin $names }).Count -ne 0) { throw "Unexpected response field names: $($names -join ', ')" }
    foreach ($key in @('code','matched','skipped','v','generation','ageMs','excluded')) {
        if ($Actual[$key] -isnot [long] -and $Actual[$key] -isnot [int]) { throw "Response '$key' must be an integer." }
    }
    foreach ($key in @('code','matched','truncated','skipped','items','excluded','notice')) {
        $a = ConvertTo-Canonical $Actual[$key]; $e = ConvertTo-Canonical $Expected[$key]
        if ($a -cne $e) { throw "Response '$key' mismatch. expected=$e actual=$a" }
    }
    if ($Actual.v -ne 1 -or $Actual.source -cne $Source -or $Actual.generation -ne 0 -or $Actual.ageMs -ne 0 -or $Actual.reason -cne $Reason -or $Actual.upToDate -isnot [bool] -or $Actual.upToDate -ne ($Source -cne 'none')) { throw 'Unexpected response metadata.' }
}

function Assert-Failure($Run, [int]$Code, [string]$Reason) {
    if ($Run.ExitCode -ne $Code) { throw "CLI exit $($Run.ExitCode), expected ${Code}: $($Run.Stderr)" }
    $expected = @{ code=$Code; matched=0; truncated=$false; skipped=0; items=@(); excluded=0; notice=$null }
    Assert-Response (Read-JsonLine $Run.Bytes) $expected 'none' $Reason
}

function Start-AgentSession([string]$Path, [string]$Root, [string]$Cache, [int]$IdleSec = 60, [int]$BudgetMiB = 16, [string]$GitIgnore = 'on') {
    $psi = [Diagnostics.ProcessStartInfo]::new(); $psi.FileName = $Path; $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $false
    foreach ($arg in @('serve','--root',$Root,'--cache',$Cache,'--gitignore',$GitIgnore)) { [void]$psi.ArgumentList.Add($arg) }
    if ($Cache -eq 'idle') { [void]$psi.ArgumentList.Add('--idle-sec'); [void]$psi.ArgumentList.Add([string]$IdleSec) }
    if ($Cache -ne 'off') { [void]$psi.ArgumentList.Add('--budget-mib'); [void]$psi.ArgumentList.Add([string]$BudgetMiB) }
    $p = [Diagnostics.Process]::new(); $p.StartInfo = $psi
    if (-not $p.Start()) { throw 'Could not start serve process.' }
    return $p
}
function Send-SessionLine($Process, [string]$Line, [int]$TimeoutMs = 10000) {
    $Process.StandardInput.WriteLine($Line); $Process.StandardInput.Flush()
    $task = $Process.StandardOutput.ReadLineAsync()
    if (-not $task.Wait($TimeoutMs)) { try { $Process.Kill($true) } catch {}; throw "Session response timed out for $Line" }
    if ($null -eq $task.Result) { throw "Session closed before response for $Line (exit $($Process.ExitCode))." }
    try { $response = ConvertFrom-Json -InputObject $task.Result -AsHashtable } catch { throw "Bad session JSON: $($task.Result)" }
    if ($response.code -eq 0 -and $response.reason -ceq 'pressure') {
        throw "BLOCKED_PRESSURE: the agent returned $($response.source)/pressure for request $Line."
    }
    return $response
}
function Stop-AgentSession($Process, [int]$TimeoutMs = 4000) {
    if ($Process.HasExited) { return }
    try { $Process.StandardInput.Close() } catch {}
    if (-not $Process.WaitForExit($TimeoutMs)) { try { $Process.Kill($true) } catch {}; [void]$Process.WaitForExit(2000) }
}
function Get-SessionWorkerHandle($Session, [string]$Phase) {
    $status = Send-SessionLine $Session '{"op":"status"}'
    if ($status.reason -ceq 'pressure') { throw "BLOCKED_PRESSURE: $Phase status reported pressure." }
    if ($null -eq $status.workerPid) { throw "$Phase status has no worker PID." }
    $workerPid = [int]$status.workerPid
    if ($workerPid -le 0) { throw "$Phase status has an invalid worker PID." }
    $worker = [Diagnostics.Process]::GetProcessById($workerPid)
    try { $null = $worker.Handle }
    catch { $worker.Dispose(); throw "$Phase could not open the reported worker process handle." }
    return $worker
}
function Assert-RetentionResponse($Response, [string]$Source, [int]$Generation, [string]$Phase) {
    if ($Response.reason -ceq 'pressure' -and $Response.source -ceq 'scan') {
        throw "BLOCKED_PRESSURE: $Phase returned scan/pressure."
    }
    if ($Response.code -ne 0 -or $Response.source -cne $Source -or $Response.generation -ne $Generation -or $Response.reason -ne $null) {
        throw "$Phase expected $Source generation $Generation; got $(ConvertTo-Json $Response -Compress -Depth 20)."
    }
}
function Remove-OwnedDirectory([string]$Path, [string]$ExpectedParent, [string]$NamePrefix) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    $parentPath = [IO.Path]::GetFullPath($ExpectedParent).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $fullPath.StartsWith($parentPath, [StringComparison]::OrdinalIgnoreCase) -or
        -not ([IO.Path]::GetFileName($fullPath)).StartsWith($NamePrefix, [StringComparison]::Ordinal)) {
        throw "Refusing cleanup outside owned test directory: $fullPath"
    }
    if ([IO.Directory]::Exists($fullPath)) { [IO.Directory]::Delete($fullPath, $true) }
}
function New-SessionFind([string]$Name='*.cs', [string]$Under=$null, [bool]$Fresh=$false) {
    $r = [ordered]@{ op='find'; name=$Name }
    if ($Under) { $r.under=$Under }; if ($Fresh) { $r.fresh=$true }
    return ($r | ConvertTo-Json -Compress)
}
function Assert-SessionItems($Response, $Expected, [string]$Source, [int]$Generation) {
    if ($Response.code -ne 0 -or $Response.source -cne $Source -or $Response.generation -ne $Generation -or $Response.reason -ne $null) { throw "Unexpected session metadata: $(ConvertTo-Json $Response -Compress -Depth 20)" }
    if ((ConvertTo-Canonical $Response.items) -cne (ConvertTo-Canonical $Expected)) { throw 'Session item set differs from expected.' }
}
function Assert-GitIgnore([string]$Exe) {
    # Git itself is the reference: untracked files left after applying only the .gitignore files.
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Write-Output 'SKIPPED: .gitignore comparison (git not found)'; return }
    $repo = Join-Path $artifactRoot ('dirsizer-agent-git-' + [guid]::NewGuid().ToString('N'))
    try {
        $files = '!first.tmp','a.tmp','keep.tmp','a.log','x/a.LOG','x/keep.log','x/y/b.log','out/a.cs','x/out/a.cs','only','x/only',
            'doc/a.txt','doc/x/a.txt','deep/a/b/c.cs','deep/c.cs','Debug/a.cs','x/debug/a.cs','ax/file','bx/file','sp ace','#hash','x/#hash',
            'q1.dat','q12.dat','logs/1/keep.cs','logs/keep.cs','日本/語.cs','x/日本語.txt','x/y/local','x/local','partial/no.cs','partial/yes.cs'
        foreach ($file in $files) {
            $path = Join-Path $repo $file
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            [IO.File]::WriteAllText($path, 'x')
        }
        $text = "# comment`n*.tmp`r`n!keep.tmp`n*.log`nout/`n/only`ndoc/*.txt`ndeep/**/c.cs`n[Dd]ebug`n[!b-z]x/`nsp\ ace  `n\#hash`nq?.dat`nlogs/**`n!logs/keep.cs`n日本/`npartial/*`n!partial/yes.cs`n"
        [IO.File]::WriteAllText((Join-Path $repo '.gitignore'), $text)
        [IO.File]::WriteAllText((Join-Path $repo 'x/.gitignore'), "!keep.log`n/local`n")
        & git -C $repo init -q
        if ($LASTEXITCODE -ne 0) { throw 'git init failed.' }
        foreach ($sub in '', 'x') {
            $root = if ($sub) { Join-Path $repo $sub } else { $repo }
            $previous = [Console]::OutputEncoding
            try {
                [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $expected = @((& git -C $root ls-files --others --exclude-per-directory=.gitignore -z) -join '' -split "`0" | Where-Object { $_ })
            } finally { [Console]::OutputEncoding = $previous }
            if ($expected.Count -lt 3) { throw 'git returned too few files for a meaningful comparison.' }
            $on = Read-JsonLine (Invoke-Agent $Exe @('find','*','--limit','200','--root',$root)).Bytes
            $actual = @($on.items | ForEach-Object { $_.path })
            $difference = @(Compare-Object @($expected | Sort-Object) @($actual | Sort-Object) -CaseSensitive)
            if ($difference.Count) { throw ".gitignore result differs from git under '$sub': $($difference | ForEach-Object { $_.SideIndicator + $_.InputObject })" }
            if ($on.excluded -lt 1) { throw 'Ignored entries were not counted.' }
        }
        $off = Read-JsonLine (Invoke-Agent $Exe @('find','*','--limit','200','--root',$repo,'--gitignore','off')).Bytes
        if ($off.matched -ne $files.Count + 2) { throw "--gitignore off returned $($off.matched) files, expected $($files.Count + 2)." }
        foreach ($setting in 'on', 'off') {
            $p = Start-AgentSession $Exe $repo 'off' -GitIgnore $setting
            try {
                $whole = Send-SessionLine $p '{"op":"find","name":"*"}'
                if (($setting -eq 'off') -ne ($whole.matched -eq $off.matched)) { throw "serve --gitignore $setting returned $($whole.matched) files." }
            } finally { Stop-AgentSession $p; $p.Dispose() }
        }
        Write-Output 'PASS: .gitignore results equal git, from the repository and from a subdirectory'
    } finally { Remove-OwnedDirectory $repo $artifactRoot 'dirsizer-agent-git-' }
}
function Assert-SessionOff([string]$Exe, [string]$Root) {
    $p=Start-AgentSession $Exe $Root 'off'
    try {
        foreach ($case in $spec.cases) {
            $obj=[ordered]@{}; foreach ($e in $case.request.GetEnumerator()) { $obj[$e.Key]=$e.Value }
            $a=Send-SessionLine $p ($obj | ConvertTo-Json -Compress)
            Assert-Response $a $case.expected 'scan'
            $status=Send-SessionLine $p '{"op":"status"}'
            if ($status.cache -cne 'off' -or $null -ne $status.workerPid -or $status.indexBytes -ne 0) { throw 'off status after request retained worker or index bytes.' }
        }
        $s=Send-SessionLine $p '{"op":"status"}'
        if ($s.cache -cne 'off' -or $null -ne $s.workerPid -or $s.indexBytes -ne 0) { throw 'off status did not report an empty cache.' }
    } finally { Stop-AgentSession $p; $p.Dispose() }
}
function Assert-SessionKeep([string]$Exe, [string]$Root) {
    $p=Start-AgentSession $Exe $Root 'keep'
    try {
        $r=Send-SessionLine $p (New-SessionFind '*.CS' 'src')
        Assert-SessionItems $r @(@{path='src/A.cs';bytes=0L},@{path='src/b.cs';bytes=2L},@{path='src/sub/日本.cs';bytes=5L}) 'build' 1
        $initialWorker = Get-SessionWorkerHandle $p 'keep build'
        $pid0 = $initialWorker.Id
        $initialWorker.Dispose()
        $m=Send-SessionLine $p '{"op":"map","depth":1}'
        Assert-RetentionResponse $m 'hit' 1 'kept map'
        $single=Invoke-Agent $Exe @('map','--depth','1','--root',$Root)
        if ($single.ExitCode -ne 0 -or (ConvertTo-Canonical $m.items) -cne (ConvertTo-Canonical (Read-JsonLine $single.Bytes).items)) { throw 'keep map differs from single-shot map.' }
        if ($m.source -cne 'hit' -or $m.generation -ne 1) { throw 'map did not hit same generation.' }
        $a=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $a 'hit' 1 'kept full find'
        $single=Invoke-Agent $Exe @('find','*.cs','--root',$Root)
        if ((ConvertTo-Canonical $a.items) -cne (ConvertTo-Canonical (Read-JsonLine $single.Bytes).items)) { throw 'keep find differs from single-shot find.' }
        [IO.File]::WriteAllText((Join-Path $Root 'new.cs'),'new')
        $added=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $added 'update' 2 'addition'
        if ($added.matched -ne 5 -or -not $added.upToDate) { throw 'kept index did not follow an addition.' }
        $fresh=Send-SessionLine $p (New-SessionFind '*.cs' $null $true)
        Assert-RetentionResponse $fresh 'build' 3 'fresh'
        if ((ConvertTo-Canonical $fresh.items) -cne (ConvertTo-Canonical $added.items)) { throw 'fresh differs from the updated index.' }
        [IO.File]::Delete((Join-Path $Root 'new.cs'))
        $deleted=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $deleted 'update' 4 'deletion'
        if ($deleted.matched -ne 4 -or $deleted.items.path -contains 'new.cs') { throw 'kept index did not follow a deletion.' }
        [IO.File]::Move((Join-Path $Root 'src2/Z.cs'),(Join-Path $Root 'src2/R.cs'))
        $renamed=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $renamed 'update' 5 'rename'
        if ($renamed.items.path -contains 'src2/Z.cs' -or $renamed.items.path -notcontains 'src2/R.cs') { throw 'kept index did not follow a rename.' }
        $same=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $same 'hit' 5 'unchanged'
        if (-not $same.upToDate) { throw 'an unchanged tree was not confirmed by the change journal.' }
        [IO.File]::Move((Join-Path $Root 'src2/R.cs'),(Join-Path $Root 'src2/Z.cs'))
        $tracked = Get-SessionWorkerHandle $p 'release'
        try {
            $rel = Send-SessionLine $p '{"op":"release"}'
            Assert-RetentionResponse $rel 'none' 0 'first release'
            $rel2 = Send-SessionLine $p '{"op":"release"}'
            Assert-RetentionResponse $rel2 'none' 0 'second release'
            if ($null -ne $rel.workerPid -or $null -ne $rel2.workerPid -or $rel.indexBytes -ne 0 -or $rel2.indexBytes -ne 0 -or $rel.ageMs -ne 0 -or $rel2.ageMs -ne 0) {
                throw 'release did not return empty worker state.'
            }
            if (-not $tracked.WaitForExit(3000)) { throw 'release status cleared PID but original worker handle remained alive.' }
        } finally {
            if (-not $tracked.HasExited) {
                try { $tracked.Kill() } catch {}
                [void]$tracked.WaitForExit(2000)
            }
            $tracked.Dispose()
        }
        $again=Send-SessionLine $p (New-SessionFind '*.cs')
        Assert-RetentionResponse $again 'build' 6 'post-release rebuild'
    } finally { Stop-AgentSession $p; $p.Dispose() }
}
# The real executable as an MCP server, for the current protocol version and for clients that start with initialize.
function Assert-Mcp([string]$Exe, [string]$Root) {
    $tools = @{ find='find_files'; map='project_map'; status='cache_status'; release='release_cache' }
    foreach ($modern in $true, $false) {
        $label = if ($modern) { '2026-07-28' } else { '2025-06-18' }
        $psi = [Diagnostics.ProcessStartInfo]::new($Exe); $psi.UseShellExecute = $false
        $psi.RedirectStandardInput = $psi.RedirectStandardOutput = $true
        $psi.StandardInputEncoding = $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
        foreach ($arg in 'mcp','--root',$Root,'--budget-mib','16') { [void]$psi.ArgumentList.Add($arg) }
        $p = [Diagnostics.Process]::Start($psi)
        $script:mcpId = 0
        $send = {
            param([string]$Method, $Params)
            $body = if ($Params) { $Params.Clone() } else { @{} }
            if ($modern) { $body['_meta'] = @{ 'io.modelcontextprotocol/protocolVersion'=$label; 'io.modelcontextprotocol/clientCapabilities'=@{} } }
            $script:mcpId++
            $p.StandardInput.WriteLine((@{ jsonrpc='2.0'; id=$script:mcpId; method=$Method; params=$body } | ConvertTo-Json -Compress -Depth 20)); $p.StandardInput.Flush()
            $task = $p.StandardOutput.ReadLineAsync()
            if (-not $task.Wait(10000) -or $null -eq $task.Result) { throw "No MCP reply to $Method." }
            $reply = ConvertFrom-Json -InputObject $task.Result -AsHashtable
            if ($reply.id -ne $script:mcpId -or $reply.jsonrpc -cne '2.0' -or -not $reply.ContainsKey('result')) { throw "Unexpected MCP reply: $($task.Result)" }
            return $reply.result
        }
        $call = {
            param([string]$Op, $Arguments)
            $result = & $send 'tools/call' @{ name=$tools[$Op]; arguments=$Arguments }
            if ($result.isError -or $result.content.Count -ne 1) { throw "Tool failed: $(ConvertTo-Json $result -Compress -Depth 20)" }
            $value = ConvertFrom-Json -InputObject $result.content[0].text -AsHashtable
            if ($value.reason -ceq 'pressure') { throw "BLOCKED_PRESSURE: MCP $Op returned pressure." }
            return $value
        }
        try {
            if ($modern) { if ((& $send 'server/discover').supportedVersions -cnotcontains $label) { throw 'discover does not list the version.' } }
            else {
                if ((& $send 'initialize' @{ protocolVersion=$label; capabilities=@{}; clientInfo=@{ name='test'; version='1' } }).protocolVersion -cne $label) { throw 'initialize chose another version.' }
                $p.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
            }
            if ((& $send 'tools/list').tools.Count -ne 4) { throw 'Four tools were expected.' }
            foreach ($case in $spec.cases) {
                $arguments = @{}; foreach ($entry in $case.request.GetEnumerator()) { if ($entry.Key -ne 'op') { $arguments[$entry.Key] = $entry.Value } }
                $actual = & $call $case.request.op $arguments
                foreach ($key in 'code','items','matched','truncated','skipped','excluded','notice') {
                    if ((ConvertTo-Canonical $actual[$key]) -cne (ConvertTo-Canonical $case.expected[$key])) { throw "MCP result '$key' differs from the fixture." }
                }
            }
            $added = Join-Path $Root 'mcp-new.cs'
            try {
                [IO.File]::WriteAllText($added, 'x')
                $found = & $call 'find' @{ name='mcp-*.cs' }
                if ($found.source -cne 'update' -or $found.matched -ne 1 -or -not $found.upToDate) { throw 'MCP search did not follow an addition.' }
            } finally { [IO.File]::Delete($added) }
            $status = & $call 'status' @{}
            $worker = [Diagnostics.Process]::GetProcessById([int]$status.workerPid)
            try {
                $null = $worker.Handle
                [void](& $call 'release' @{})
                if (-not $worker.WaitForExit(3000)) { throw 'release_cache left the worker running.' }
            } finally { $worker.Dispose() }
            $p.StandardInput.Close()
            if (-not $p.WaitForExit(4000) -or $p.ExitCode -ne 0) { throw 'The MCP server did not exit at EOF.' }
        } finally { Stop-AgentSession $p; $p.Dispose() }
        Write-Output "PASS: MCP $label, $($spec.cases.Count) fixture cases, update, release and EOF"
    }
    foreach ($bad in @(@('mcp'), 2), @(@('mcp','--root',(Join-Path $Root 'missing')), 1)) {
        $run = Invoke-Agent $Exe $bad[0]
        if ($run.ExitCode -ne $bad[1] -or $run.Bytes.Length -ne 0) { throw 'A failed MCP start must leave stdout empty.' }
    }
}
# Without elevation, a recursive .NET delete reports "access denied" for a tree that contains a junction.
function Remove-Junctions([string]$Path) {
    $links = [IO.EnumerationOptions]@{ RecurseSubdirectories=$true; AttributesToSkip=0 }
    foreach ($link in [IO.Directory]::GetDirectories($Path, '*', $links)) {
        if ([IO.Directory]::Exists($link) -and ([IO.File]::GetAttributes($link) -band [IO.FileAttributes]::ReparsePoint)) { [IO.Directory]::Delete($link) }
    }
}
# Random changes on a real NTFS tree. After each round the kept index must equal a separate one-shot scan.
function Assert-SessionRefresh([string]$Exe, [int]$Seconds = 35) {
    $base = Join-Path $artifactRoot ('dirsizer-agent-refresh-' + [guid]::NewGuid().ToString('N'))
    $root = Join-Path $base 'root'; $outside = Join-Path $base 'outside'
    $seed = [Environment]::TickCount -band 0xFFFF
    $random = [Random]::new($seed)
    # Never walk through the junctions that the test creates.
    $real = [IO.EnumerationOptions]@{ RecurseSubdirectories=$true; AttributesToSkip=[IO.FileAttributes]::ReparsePoint }
    $sources = @{ update=0; hit=0; build=0 }; $rounds = 0
    try {
        [void][IO.Directory]::CreateDirectory($root); [void][IO.Directory]::CreateDirectory($outside)
        [void][IO.Directory]::CreateDirectory((Join-Path $root '.git'))
        foreach ($i in 1..60) {
            $path = Join-Path $root "d$($i % 5)/e$($i % 3)/f$i.txt"
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)); [IO.File]::WriteAllText($path, 'x' * $i)
        }
        $p = Start-AgentSession $Exe $root 'keep'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        try {
            while ($rounds -lt 80 -and $clock.Elapsed.TotalSeconds -lt $Seconds) {
                foreach ($change in 1..$random.Next(1, 5)) {
                    $dirs = @($root) + @([IO.Directory]::GetDirectories($root, '*', $real) | Where-Object { $_ -notmatch '\\\.git' })
                    $files = @([IO.Directory]::GetFiles($root, '*', $real))
                    $dir = $dirs[$random.Next($dirs.Count)]; $name = 'n' + $random.Next(12)
                    $target = Join-Path $dir $name
                    $free = -not (Test-Path -LiteralPath $target)
                    $file = if ($files.Count) { $files[$random.Next($files.Count)] }
                    $moving = $dirs[$random.Next($dirs.Count)]
                    $canMove = $free -and $moving -ne $root -and -not ($dir + '\').StartsWith($moving + '\', [StringComparison]::OrdinalIgnoreCase)
                    switch ($random.Next(10)) {
                        0 { if ($free) { [IO.File]::WriteAllText($target, 'new') } }
                        1 { if ($free) { [void][IO.Directory]::CreateDirectory((Join-Path $target 'sub')); [IO.File]::WriteAllText((Join-Path $target 'sub/a.txt'), 'a') } }
                        2 { if ($file) { [IO.File]::AppendAllText($file, 'more') } }
                        3 { if ($file -and $files.Count -gt 20) { [IO.File]::Delete($file) } }
                        4 { if ($file -and $free) { [IO.File]::Move($file, $target) } }
                        5 { if ($canMove) { [IO.Directory]::Move($moving, $target) } }
                        6 { if ($moving -ne $root -and $files.Count -gt 40) { Remove-Junctions $moving; [IO.Directory]::Delete($moving, $true) } }
                        7 { [IO.File]::WriteAllText((Join-Path $dir '.gitignore'), @('n1','*.txt','!n2',"e1/`nn3",'','/sub')[$random.Next(6)]) }
                        8 { # Leave the tree and come back under another name.
                            if ($canMove) { $away = Join-Path $outside $name; [IO.Directory]::Move($moving, $away); [IO.File]::WriteAllText((Join-Path $away 'away.cs'), 'y'); [IO.Directory]::Move($away, $target) } }
                        9 { if ($free) { [void](New-Item -ItemType Junction -Path $target -Target $outside); if ($random.Next(2)) { [IO.Directory]::Delete($target) } } }
                    }
                }
                $rounds++
                foreach ($query in @{ Line='{"op":"find","name":"*","limit":200}'; Args=@('find','*','--limit','200') },
                                   @{ Line='{"op":"map","depth":8,"limit":200}'; Args=@('map','--depth','8','--limit','200') }) {
                    $kept = Send-SessionLine $p $query.Line
                    if ($kept.reason -ceq 'pressure') { throw "BLOCKED_PRESSURE: refresh round $rounds." }
                    $single = Read-JsonLine (Invoke-Agent $Exe ($query.Args + @('--root', $root))).Bytes
                    foreach ($key in 'code','items','matched','excluded','truncated') {
                        if ((ConvertTo-Canonical $kept[$key]) -cne (ConvertTo-Canonical $single[$key])) { throw "Refresh differs from a full scan in '$key' (seed $seed, round $rounds, $($kept.source))." }
                    }
                    if (-not $kept.upToDate) { throw 'A kept result was not verified by the change journal.' }
                    $sources[$kept.source]++
                }
            }
        } finally { Stop-AgentSession $p; $p.Dispose() }
        if ($rounds -lt 10 -or $sources.update -lt $rounds / 2) { throw "Too few incremental updates to be meaningful: $rounds rounds, $($sources | ConvertTo-Json -Compress)" }
        Write-Output "PASS: $rounds random rounds equal a full scan (seed $seed, update $($sources.update), hit $($sources.hit), build $($sources.build))"
    } finally {
        if ([IO.Directory]::Exists($root)) {
            Remove-Junctions $root
        }
        Remove-OwnedDirectory $base $artifactRoot 'dirsizer-agent-refresh-'
    }
}
function Assert-SessionValidation([string]$Exe, [string]$Root) {
    # Input error recovery is independent of retention pressure and is always exercised.
    $p=Start-AgentSession $Exe $Root 'off'
    try {
        $bad=@('{','{"op":"nope"}','{"op":"find","name":"*","limit":0}','{"op":"status","x":1}',('{"op":"status"}' + (' ' * 65540)))
        foreach ($request in $spec.invalid) {
            $line=ConvertTo-Json -InputObject $request -Compress
            $x=Send-SessionLine $p $line
            if ($x.code -ne 2 -or $x.reason -cne 'invalid_request') { throw "Invalid fixture request was not rejected: $line" }
        }
        foreach ($line in $bad) { $x=Send-SessionLine $p $line; if ($x.code -ne 2) { throw 'Invalid/oversized input did not return code 2.' } }
        $ok=Send-SessionLine $p (New-SessionFind); if ($ok.code -ne 0 -or $ok.source -cne 'scan') { throw 'Valid request failed after invalid input.' }
    } finally { Stop-AgentSession $p; $p.Dispose() }
}

function Assert-SessionProcessExits([string]$Exe, [string]$Root) {
    # Retained EOF must close the exact child reported by status.
    $p = Start-AgentSession $Exe $Root 'keep'
    $child = $null
    try {
        $response = Send-SessionLine $p (New-SessionFind)
        Assert-RetentionResponse $response 'build' 1 'retained EOF build'
        $child = Get-SessionWorkerHandle $p 'retained EOF'
        Stop-AgentSession $p
        if (-not $child.WaitForExit(5000)) { throw "worker $($child.Id) survived retained EOF." }
    } finally {
        if (-not $p.HasExited) { Stop-AgentSession $p }
        if ($child) {
            if (-not $child.HasExited) {
                try { $child.Kill() } catch {}
                [void]$child.WaitForExit(2000)
            }
            $child.Dispose()
        }
        $p.Dispose()
    }
    # Abrupt parent termination: capture its worker, kill only this parent, then check exact child.
    $p = Start-AgentSession $Exe $Root 'keep'
    $child = $null
    try {
        $response = Send-SessionLine $p (New-SessionFind)
        Assert-RetentionResponse $response 'build' 1 'abrupt-parent build'
        $child = Get-SessionWorkerHandle $p 'abrupt parent'
        $childPid = $child.Id
        $p.Kill()
        if (-not $p.WaitForExit(3000)) { throw 'serve parent did not exit after Kill().' }
        if (-not $child.WaitForExit(5000)) { throw "worker $childPid survived abrupt parent." }
    } finally {
        if (-not $p.HasExited) { try { $p.Kill() } catch {} }
        if ($child) {
            if (-not $child.HasExited) {
                try { $child.Kill() } catch {}
                [void]$child.WaitForExit(2000)
            }
            $child.Dispose()
        }
        $p.Dispose()
    }
    $p=Start-AgentSession $Exe $Root 'keep'
    try {
        $ok = Send-SessionLine $p (New-SessionFind)
        Assert-RetentionResponse $ok 'build' 1 'worker-kill build'
        $child = Get-SessionWorkerHandle $p 'worker kill'
        try {
            $child.Kill()
            if (-not $child.WaitForExit(3000)) { throw 'worker kill did not terminate the process handle.' }
        } finally { $child.Dispose() }
        $err=Send-SessionLine $p (New-SessionFind); if ($err.code -ne 1 -or $err.reason -cne 'worker_error') { throw 'Killed worker was not reported as worker_error.' }
        $rec=Send-SessionLine $p (New-SessionFind); if ($rec.code -ne 0 -or $rec.source -cne 'build') { throw 'Session failed to recover after worker death.' }
    } finally { Stop-AgentSession $p; $p.Dispose() }
}
function Assert-SessionIdle([string]$Exe,[string]$Root) {
    $p=Start-AgentSession $Exe $Root 'idle' 5
    $child = $null
    try {
        $response = Send-SessionLine $p (New-SessionFind)
        Assert-RetentionResponse $response 'build' 1 'idle initial build'
        $child = Get-SessionWorkerHandle $p 'idle initial build'

        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $status = $null
        while ($deadline.Elapsed.TotalSeconds -lt 8) {
            Start-Sleep -Milliseconds 400
            $status = Send-SessionLine $p '{"op":"status"}'
            if ($null -eq $status.workerPid) { break }
        }
        if ($null -eq $status -or $status.workerPid -or $deadline.Elapsed.TotalSeconds -gt 8) {
            throw 'idle worker did not expire within 8 seconds.'
        }
        if (-not $child.WaitForExit(1000)) {
            throw 'idle status cleared PID while original worker handle remained alive.'
        }
        $child.Dispose()
        $child = $null

        $again = Send-SessionLine $p (New-SessionFind)
        Assert-RetentionResponse $again 'build' 2 'post-idle rebuild'
    } finally {
        if ($child) {
            if (-not $child.HasExited) {
                try { $child.Kill() } catch {}
                [void]$child.WaitForExit(2000)
            }
            $child.Dispose()
        }
        Stop-AgentSession $p
        $p.Dispose()
    }
}
function Assert-SessionBudget([string]$Exe,[string]$Parent) {
    $root=Join-Path $Parent ('budget-' + [guid]::NewGuid().ToString('N')); [void][IO.Directory]::CreateDirectory($root)
    $p=$null
    try {
        # Deep valid components produce ~2,200-character paths: their retained strings alone exceed 16 MiB.
        $leaf = $root
        for ($depth = 0; $depth -lt 10; $depth++) {
            $component = ('d{0:D2}' -f $depth) + ('x' * 217)
            $leaf = Join-Path $leaf $component
            [void][IO.Directory]::CreateDirectory($leaf)
        }
        for ($number = 0; $number -lt 4500; $number++) {
            $name = 'f{0:D5}.cs' -f $number
            [IO.File]::WriteAllBytes((Join-Path $leaf $name), [byte[]]@())
        }
        $p=Start-AgentSession $Exe $root 'keep' 60 16
        $r=Send-SessionLine $p '{"op":"find","name":"*.cs","limit":1}' 120000
        if ($r.source -cne 'scan' -or $r.reason -cne 'budget' -or $r.code -ne 0 -or $r.items.Count -ne 1 -or $r.matched -ne 4500) { throw "Budget overflow was not surfaced correctly: $(ConvertTo-Json $r -Compress -Depth 10)" }
        foreach ($dir in [IO.Directory]::GetDirectories($root)) { Remove-OwnedDirectory $dir $root 'd00' }
        [IO.File]::WriteAllText((Join-Path $root 'single.cs'),'x')
        $again=Send-SessionLine $p '{"op":"find","name":"*.cs","limit":1}' 120000
        if ($again.code -ne 0 -or $again.source -cne 'scan' -or $again.generation -ne 0 -or $again.reason -cne 'budget' -or $again.matched -ne 1 -or $again.items[0].path -cne 'single.cs') {
            throw 'Budget suppression did not preserve complete scan results after tree shrank.'
        }
        $released=Send-SessionLine $p '{"op":"release"}'
        if ($released.workerPid) { throw 'release after budget overflow retained worker.' }
        $retry=Send-SessionLine $p '{"op":"find","name":"*.cs","limit":1}' 120000
        if ($retry.source -cne 'build' -or $retry.reason -ne $null -or $retry.matched -ne 1 -or $retry.generation -ne 1 -or $retry.items[0].path -cne 'single.cs') { throw 'release did not permit a successful rebuild on the smaller tree.' }
    } finally {
        if($p){Stop-AgentSession $p; $p.Dispose()}
        Remove-OwnedDirectory $root $Parent 'budget-'
    }
}

$artifactRoot = Join-Path $repoRoot 'artifacts'
[void][IO.Directory]::CreateDirectory($artifactRoot)
$fixture = $null
try {
    $fixture = New-AgentFixture $artifactRoot
    $fixtureSummary = Assert-Fixture $fixture
    if ($Mode -eq 'Fixture') { $fixtureSummary | ConvertTo-Json -Compress; exit 0 }
    if (-not $Exe) { throw '-Exe is required for Cli or Session mode.' }
    $Exe = (Resolve-Path -LiteralPath $Exe).Path
    if ($Mode -eq 'Mcp') { Assert-Mcp $Exe $fixture; exit 0 }
    if ($Mode -eq 'Refresh') { Assert-SessionRefresh $Exe; exit 0 }
    if ($Mode -eq 'Session') {
        Assert-SessionOff $Exe $fixture
        Assert-SessionValidation $Exe $fixture
        Write-Output 'PASS: off parity and invalid or oversized input recovery'
        $blocked = $false
        $phases = [ordered]@{
            'keep freshness and release' = { Assert-SessionKeep $Exe $fixture }
            'EOF, parent exit and worker recovery' = { Assert-SessionProcessExits $Exe $fixture }
            'idle expiry' = { Assert-SessionIdle $Exe $fixture }
            'budget overflow and retry' = { Assert-SessionBudget $Exe $artifactRoot }
        }
        foreach ($phase in $phases.GetEnumerator()) {
            try {
                & $phase.Value
                Write-Output "PASS: $($phase.Key)"
            } catch {
                if (-not $_.Exception.Message.StartsWith('BLOCKED_PRESSURE:', [StringComparison]::Ordinal)) { throw }
                $blocked = $true
                Write-Output "BLOCKED: $($phase.Key). $($_.Exception.Message)"
            }
        }
        if ($blocked) { exit 2 }
        exit 0
    }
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
        Assert-Failure (Invoke-Agent $Exe $badArgs.ToArray()) 2 'invalid_request'
        $invalidChecks++
    }
    $checks = @(
        @{ Args=@('find','*','--root',$fixture,'--mystery','x'); Code=2 },
        @{ Args=@('find','*','--root',$fixture,'--root',$fixture); Code=2 },
        @{ Args=@('find','*','--root',(Join-Path $fixture 'missing-root')); Code=1; Reason='root_unreadable' }
    )
    foreach ($check in $checks) {
        $expectedReason = if ($check.ContainsKey('Reason')) { $check.Reason } else { 'invalid_request' }
        Assert-Failure (Invoke-Agent $Exe $check.Args) $check.Code $expectedReason
    }
    Assert-GitIgnore $Exe
    Write-Output "PASS: $($spec.cases.Count) valid fixture cases and $($invalidChecks + $checks.Count) CLI rejection checks"
} catch {
    if ($_.Exception.Message.StartsWith('BLOCKED_PRESSURE:', [StringComparison]::Ordinal)) {
        Write-Output "BLOCKED: $($_.Exception.Message)"
        exit 2
    }
    throw
} finally {
    if ($fixture) { Remove-OwnedDirectory $fixture $artifactRoot 'dirsizer-agent-' }
}
