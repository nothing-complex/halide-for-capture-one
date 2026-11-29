[CmdletBinding()]
param([string] $ResultsDirectory)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path $repo '.test-results' }
$fixture = Join-Path $ResultsDirectory ('launch-status-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
$launcher = Join-Path $repo 'Start-Spektrafilm.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($launcher, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Launcher syntax failed.' }
foreach ($name in @('Read-SpektrafilmLaunchStatus','Wait-SpektrafilmPanel','Enter-SpektrafilmLaunch','Exit-SpektrafilmLaunch')) {
    $definition = $ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name}, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
$count = 0
function Assert([bool] $value, [string] $name) { if (!$value) { throw "FAIL: $name" }; $script:count++ }
function Assert-Failure([scriptblock] $check, [string] $message) {
    $observed = $null
    try { & $check | Out-Null } catch { $observed = $_.Exception.Message }
    Assert ($null -ne $observed -and $observed.Contains($message)) "Expected separate outcome: $message"
}
$path = Join-Path $fixture 'status.json'
$id = [Guid]::NewGuid().ToString('N')
$process = [Diagnostics.Process]::GetCurrentProcess()
$status = [ordered]@{
    SchemaVersion=1;SessionId=$id;ProcessId=$process.Id;UpdatedUtc=[DateTime]::UtcNow.ToString('o')
    Phase='Ready';HostVersion='16.4.6.2414';Export='Unavailable';Viewer='Disabled'
}
function Save-Status { [IO.File]::WriteAllText($path, ($status | ConvertTo-Json -Compress)) }

function Confirm-CaptureOneIsClosed {} # The native fixture checks real process detection.

function Test-LaunchLease {
    $name = 'Local\FilmToolsForCaptureOne.LaunchTest.' + [Guid]::NewGuid().ToString('N')
    $ready = Join-Path $fixture 'launcher-lease.ready'
    $code = @'
$ErrorActionPreference = 'Stop'
$mutex = [Threading.Mutex]::new($false, $env:SPEKTRAFILM_FIXTURE_MUTEX)
try {
    if (!$mutex.WaitOne(5000)) { throw 'Fixture launch lease unavailable.' }
    [IO.File]::WriteAllText($env:SPEKTRAFILM_FIXTURE_MUTEX_READY, 'owned')
    [Threading.Thread]::Sleep(30000)
} finally { $mutex.Dispose() }
'@
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $process.MainModule.FileName
    $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.EnvironmentVariables['SPEKTRAFILM_FIXTURE_MUTEX'] = $name
    $start.EnvironmentVariables['SPEKTRAFILM_FIXTURE_MUTEX_READY'] = $ready
    $worker = [Diagnostics.Process]::Start($start)
    $observer = $null
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        while (!(Test-Path -LiteralPath $ready -PathType Leaf)) {
            if ($worker.HasExited -or [DateTime]::UtcNow -ge $deadline) { throw 'The fixture could not acquire its launch lease.' }
            Start-Sleep -Milliseconds 40
        }
        $observer = [Threading.Mutex]::OpenExisting($name)
        Assert-Failure { Enter-SpektrafilmLaunch $name } 'already preparing a Capture One launch'
        $worker.Kill()
        Assert ($worker.WaitForExit(5000)) 'The owned fixture process terminates before reacquisition'
        $lease = Enter-SpektrafilmLaunch $name
        try { Assert ($lease -is [Threading.Mutex]) 'The next launch recovers the abandoned session lease' }
        finally { Exit-SpektrafilmLaunch $lease }
    } finally {
        if ($observer) { $observer.Dispose() }
        if (!$worker.HasExited) { $worker.Kill(); [void]$worker.WaitForExit(5000) }
        $worker.Dispose()
    }
}

try {
    Assert-Failure { Wait-SpektrafilmPanel $process $path $id 1 } 'did not report the Spektrafilm startup hook'
    Save-Status
    $observed = Wait-SpektrafilmPanel $process $path $id 1
    Assert ($observed.Phase -eq 'Ready' -and $observed.Export -eq 'Unavailable' -and $observed.Viewer -eq 'Disabled') 'Panel ready can coexist with disabled Viewer and missing native Export'
    Assert ($null -eq (Read-SpektrafilmLaunchStatus $path ([Guid]::NewGuid().ToString('N')) $process.Id)) 'Different launch session rejected'
    Assert ($null -eq (Read-SpektrafilmLaunchStatus $path $id ($process.Id + 1))) 'Different process rejected'
    $status.Phase = 'WaitingForCatalog'
    Save-Status
    Assert-Failure { Wait-SpektrafilmPanel $process $path $id 1 } 'still starting Spektrafilm (WaitingForCatalog)'
    $status.Phase = 'UnsupportedHost'
    Save-Status
    Assert-Failure { Wait-SpektrafilmPanel $process $path $id 1 } 'rejected this Capture One build'
    $status.Phase = 'CatalogUnavailable'
    Save-Status
    Assert-Failure { Wait-SpektrafilmPanel $process $path $id 1 } 'could not access the selected catalog'
    $status.Phase = 'Failed'
    Save-Status
    Assert-Failure { Wait-SpektrafilmPanel $process $path $id 1 } 'startup hook encountered an error'
    $status.Phase = 'Ready'
    $status.Viewer = 'ProcessingError'
    Save-Status
    Assert ((Read-SpektrafilmLaunchStatus $path $id $process.Id).Viewer -eq 'ProcessingError') 'Viewer failure is reported independently'
    [IO.File]::WriteAllText($path, '{"Phase":"Ready"')
    Assert ($null -eq (Read-SpektrafilmLaunchStatus $path $id $process.Id)) 'Malformed readiness file cannot make a launch ready'
    [IO.File]::WriteAllText($path, ('x' * 20000))
    Assert ($null -eq (Read-SpektrafilmLaunchStatus $path $id $process.Id)) 'Oversized report rejected'
    Test-LaunchLease
} finally { $process.Dispose() }
Write-Output "PASS: $count launch status assertions. Evidence: $fixture"
