[CmdletBinding()]
param(
    [string] $CatalogPath,
    [string] $SessionPath,
    [string] $CaptureOnePath,
    [switch] $CheckOnly,
    [switch] $WaitForPanel,
    [switch] $ShowTool,
    [ValidateRange(1, 180)][int] $PanelTimeoutSeconds = 45,
    [switch] $Shortcut,
    [string] $UserDataDirectory,
    [switch] $SkipCatalogLookRecovery,
    [switch] $RecoverUpdatedCatalogLooks,
    [string[]] $AdditionalCatalogPath,
    [Parameter(DontShow)][ValidateSet('Backup', 'Idle', 'Identity')][string] $NetworkCatalogOperation
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CatalogIntegrity.ps1')
. (Join-Path $PSScriptRoot 'ReferencePython.ps1')
$appName = 'Halide - a spektrafilm powered plugin for Capture One'
$userData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FilmToolsForCaptureOne'
$networkCatalogLauncher = $PSCommandPath

function Get-CaptureOneExecutable {
    if ($CaptureOnePath) {
        $candidates = @($CaptureOnePath)
    } else {
        $candidates = @(Join-Path $env:ProgramFiles 'Capture One\Capture One\CaptureOne.exe')
        $keys = @(
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\CaptureOne.exe',
            'HKLM:\Software\Microsoft\Windows\CurrentVersion\App Paths\CaptureOne.exe'
        )
        foreach ($key in $keys) {
            if (Test-Path -LiteralPath $key) {
                $candidate = (Get-Item -LiteralPath $key).GetValue('')
                if ($candidate) { $candidates += $candidate }
            }
        }
        $vendor = Join-Path $env:ProgramFiles 'Capture One'
        if (Test-Path -LiteralPath $vendor -PathType Container) {
            $candidates += @(Get-ChildItem -LiteralPath $vendor -Directory | Sort-Object Name | ForEach-Object { Join-Path $_.FullName 'CaptureOne.exe' })
        }
    }
    $available = @()
    foreach ($candidate in ($candidates | Select-Object -Unique)) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $file = Get-Item -LiteralPath $candidate
            if ($CaptureOnePath) { return $file.FullName }
            if ($file.VersionInfo.FileVersion -in $packagedVersions) { $available += $file.FullName }
        }
    }
    if ($available.Count) { return $available }
    if ($CaptureOnePath -or $CheckOnly) { throw "A matching Capture One installation could not be found. Pass -CaptureOnePath with the path to CaptureOne.exe." }
    return Select-ExistingFile 'Locate CaptureOne.exe' 'Capture One executable|CaptureOne.exe'
}

function Select-ExistingFile([string] $title, [string] $filter) {
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    try {
        $dialog.Title = $title
        $dialog.Filter = $filter
        $dialog.RestoreDirectory = $true
        $dialog.CheckFileExists = $true
        $dialog.CheckPathExists = $true
        if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { return $dialog.FileName }
    } finally {
        $dialog.Dispose()
    }
}

function Read-SpektrafilmLaunchStatus([string] $Path, [string] $SessionId, [int] $ProcessId) {
    try {
        if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
        if ((Get-Item -LiteralPath $Path).Length -gt 16KB) { return $null }
        $state = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
        if ($state.SchemaVersion -ne 1 -or $state.SessionId -cne $SessionId -or $state.ProcessId -ne $ProcessId -or
            $state.Phase -cnotin @('Starting','UnsupportedHost','CatalogUnavailable','WaitingForCatalog','WaitingForPalette','LoadingControls','Ready','Closed','Failed') -or
            $state.Export -cnotin @('Checking','Connected','Unavailable','Detached') -or
            $state.Viewer -cnotin @('Unchecked','Disabled','WaitingForImage','Rendering','Visible','ProcessingError')) {
            return $null
        }
        return $state
    } catch { return $null }
}

function Wait-SpektrafilmPanel([Diagnostics.Process] $Process, [string] $Path, [string] $SessionId, [int] $Seconds) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $state = $null
    while ($elapsed.Elapsed.TotalSeconds -lt $Seconds) {
        $Process.Refresh()
        if ($Process.HasExited) { throw "Capture One exited before the panel became ready (exit $($Process.ExitCode))." }
        $current = Read-SpektrafilmLaunchStatus $Path $SessionId $Process.Id
        if ($current) { $state = $current }
        if ($state.Phase -eq 'Ready') { return $state }
        switch ($state.Phase) {
            'UnsupportedHost' { throw 'The startup hook rejected this Capture One build.' }
            'CatalogUnavailable' { throw 'The startup hook could not access the selected catalog.' }
            'Closed' { throw 'Capture One closed before the panel became ready.' }
            'Failed' { throw 'The startup hook encountered an error. See panel.log beside the launch status folder.' }
        }
        Start-Sleep -Milliseconds 200
    }
    if (!$state) { throw "Capture One started but did not report the Spektrafilm startup hook within $Seconds seconds." }
    throw "Capture One is still starting Spektrafilm ($($state.Phase)). See the launch status file for updates."
}

function Confirm-RequiredFile([string] $path) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "A release file is missing: $path. Extract the full release ZIP before starting $appName."
    }
}

function Confirm-CaptureOneIsClosed {
    if (Get-Process -Name CaptureOne -ErrorAction SilentlyContinue) {
        throw 'Capture One is already running. Use its open window, or close Capture One and reopen it from the Spektrafilm shortcut.'
    }
}

function Enter-SpektrafilmLaunch([string] $Name = 'Local\FilmToolsForCaptureOne.Launch') {
    $lease = [Threading.Mutex]::new($false, $Name)
    $owned = $false
    try {
        try { $owned = $lease.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $owned = $true }
        if (!$owned) { throw 'Spektrafilm is already preparing a Capture One launch. Wait for that launch to finish.' }
        Confirm-CaptureOneIsClosed
        return $lease
    } catch {
        if ($owned) { $lease.ReleaseMutex() }
        $lease.Dispose()
        throw
    }
}

function Exit-SpektrafilmLaunch([Threading.Mutex] $Lease) {
    try { $Lease.ReleaseMutex() }
    finally { $Lease.Dispose() }
}

function Confirm-CatalogIsIdle([string] $path) {
    Confirm-CaptureOneIsClosed
    if (Test-CatalogTransactionFiles $path) {
        throw "Capture One left catalog transaction files. Open the catalog in Capture One normally, close it, then launch $appName again."
    }
}

function New-CaptureOneStart([string] $Executable, [string] $Document) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Executable
    # Both Capture One document types are files and cannot contain quotes.
    $start.Arguments = '"' + $Document + '"'
    $start.UseShellExecute = $false
    $start.WorkingDirectory = Split-Path -LiteralPath $Executable
    foreach ($name in @($start.EnvironmentVariables.Keys)) {
        if ($name -like 'SPEKTRAFILM_*' -or $name -eq 'DOTNET_STARTUP_HOOKS') {
            [void]$start.EnvironmentVariables.Remove($name)
        }
    }
    return $start
}

function Get-CatalogPath {
    param([string] $path)
    $item = Get-Item -LiteralPath $path
    if ($item.PSIsContainer) {
        $databases = @(Get-ChildItem -LiteralPath $item.FullName -File -Filter '*.cocatalogdb')
        if ($databases.Count -ne 1) { throw 'Choose a catalog bundle containing one .cocatalogdb file.' }
        $item = $databases[0]
    }
    if ($item.Extension -ine '.cocatalogdb') { throw 'Choose an existing Capture One .cocatalogdb catalog database.' }
    if (![string]::Equals($item.FullName, (Resolve-Path -LiteralPath $item.FullName).ProviderPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose the original catalog database path.'
    }
    return $item.FullName
}

function Test-NetworkCatalogPath([string] $path) {
    if ($path.StartsWith('\\?\UNC\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($path.StartsWith('\\')) { return !$path.StartsWith('\\?\') -and !$path.StartsWith('\\.\') }
    $root = [IO.Path]::GetPathRoot($path)
    if ($root -notmatch '^[A-Za-z]:\\$') { return $false }
    # A remembered mapping can be disconnected when we first see it.
    $mapping = Get-ItemProperty -LiteralPath ('HKCU:\Network\' + $root[0]) -Name RemotePath -ErrorAction SilentlyContinue
    return $mapping.RemotePath -like '\\*' -or [IO.DriveInfo]::new($root).DriveType -eq [IO.DriveType]::Network
}

function Invoke-NetworkCatalogPathProbe([string] $path, [int] $TimeoutMilliseconds = 8000) {
    # Keep the initial remote lookup and read in a child that can be stopped even
    # when Windows is still waiting on the share. It never starts the host or a backup.
    $body = @'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    $catalog = Get-CatalogPath $env:SPEKTRAFILM_CATALOG_PROBE_PATH
    $stream = [IO.File]::Open($catalog, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        if ($stream.ReadByte() -lt 0) { throw 'The selected catalog database is empty.' }
    } finally { $stream.Dispose() }
    [Console]::Out.WriteLine((@{catalog=$catalog} | ConvertTo-Json -Compress))
} catch {
    [Console]::Out.WriteLine((@{error=$_.Exception.Message} | ConvertTo-Json -Compress))
}
'@
    $resolver = (Get-Item -LiteralPath 'Function:Get-CatalogPath').ScriptBlock
    $script = 'function Get-CatalogPath {' + $resolver.ToString() + "}`n" + $body
    $remote = @{SPEKTRAFILM_CATALOG_PROBE_PATH=$path}
    $result = Invoke-NetworkCatalogWorker $script $remote $TimeoutMilliseconds 'The network catalog did not respond.'
    if ($result.error) { throw "Could not open the network catalog. $($result.error)" }
    if (!$result.catalog) { throw 'Spektrafilm could not resolve the network catalog.' }
    return [string]$result.catalog
}

function Invoke-NetworkCatalogWorker([string] $script, [hashtable] $variables,
    [int] $TimeoutMilliseconds, [string] $timeoutMessage) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = Join-Path $PSHOME $(if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' })
    $start.Arguments = '-NoLogo -NoProfile -NonInteractive -EncodedCommand ' + $encoded
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($name in $variables.Keys) { $start.EnvironmentVariables[$name] = $variables[$name] }
    [void]$start.EnvironmentVariables.Remove('DOTNET_STARTUP_HOOKS')
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($TimeoutMilliseconds)) {
            throw "$timeoutMessage Check the connection and launch Spektrafilm again."
        }
        if ($process.ExitCode -ne 0) {
            throw "Spektrafilm could not check the network catalog. $($errorOutput.GetAwaiter().GetResult().Trim())"
        }
        return ($output.GetAwaiter().GetResult() | ConvertFrom-Json)
    } finally {
        try {
            if (!$process.HasExited) { $process.Kill() }
        } catch [InvalidOperationException] {
            if (!$process.HasExited) { throw }
        } finally { $process.Dispose() }
    }
}

function Invoke-NetworkCatalogOperation([string] $path, [string] $operation, [int] $TimeoutMilliseconds) {
    $body = @'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    $output = @(& $env:SPEKTRAFILM_NETWORK_CATALOG_LAUNCHER -NetworkCatalogOperation $env:SPEKTRAFILM_NETWORK_CATALOG_OPERATION `
        -CatalogPath $env:SPEKTRAFILM_NETWORK_CATALOG_PATH -UserDataDirectory $env:SPEKTRAFILM_NETWORK_CATALOG_DATA 3>&1)
    $value = @($output | Where-Object { $_ -isnot [Management.Automation.WarningRecord] })
    if ($value.Count -ne 1) { throw 'The catalog worker did not return a result.' }
    $warnings = @($output | Where-Object { $_ -is [Management.Automation.WarningRecord] } | ForEach-Object Message)
    [Console]::Out.WriteLine((@{value=$value[0]; warnings=$warnings} | ConvertTo-Json -Compress))
} catch {
    [Console]::Out.WriteLine((@{error=$_.Exception.Message} | ConvertTo-Json -Compress))
}
'@
    $remote = @{
        SPEKTRAFILM_NETWORK_CATALOG_LAUNCHER = $networkCatalogLauncher
        SPEKTRAFILM_NETWORK_CATALOG_PATH = $path
        SPEKTRAFILM_NETWORK_CATALOG_DATA = $userData
        SPEKTRAFILM_NETWORK_CATALOG_OPERATION = $operation
    }
    $timeoutMessage = if ($operation -eq 'Backup') { 'The network catalog backup did not finish in time.' }
        else { 'The network catalog safety check did not respond.' }
    $result = Invoke-NetworkCatalogWorker $body $remote $TimeoutMilliseconds $timeoutMessage
    if ($result.error) { throw $result.error }
    if (!$result.value) { throw 'Spektrafilm could not prepare the network catalog.' }
    foreach ($warning in $result.warnings) { Write-Warning $warning }
    return $result.value
}

function Save-LaunchCatalogBackup([string] $path) {
    if (Test-NetworkCatalogPath $path) { Invoke-NetworkCatalogOperation $path 'Backup' 120000 }
    else { Save-CatalogBackup $path }
}

function Confirm-LaunchCatalogIsIdle([string] $path) {
    if (Test-NetworkCatalogPath $path) { $null = Invoke-NetworkCatalogOperation $path 'Idle' 8000 }
    else { Confirm-CatalogIsIdle $path }
}

function Test-CatalogLookState([string] $key) {
    foreach ($scope in @('Variant looks', 'Look recovery', 'Look generations')) {
        if (Test-Path -LiteralPath (Join-Path (Join-Path $userData $scope) $key)) { return $true }
    }
    return $false
}

function New-LookBackup([string] $path, [string] $archive) {
    $key = Get-CatalogKey $path
    $zipStream = [IO.File]::Open($archive, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $manifest = Write-CatalogLookArchive $zipStream $key @(Get-CatalogLookFiles $userData $key)
        $zipStream.Flush($true)
    } finally { $zipStream.Dispose() }
    return $manifest
}

function Save-CatalogBackup([string] $path, [scriptblock] $Clock = { [DateTime]::UtcNow }) {
    Confirm-CatalogIsIdle $path
    $restoreReceipt = Get-CatalogRestoreReceiptPath $userData $path
    if (Test-Path -LiteralPath $restoreReceipt) { throw 'Resume the interrupted catalog restore before backing up this catalog.' }
    $catalogKey = Get-CatalogKey $path
    $backupRoot = Join-Path $userData 'Catalog backups'
    $folder = Join-Path $backupRoot $catalogKey.Substring(0, 20)
    $name = [IO.Path]::GetFileNameWithoutExtension($path)
    foreach ($directory in @($userData, $backupRoot, $folder)) {
        if (Test-Path -LiteralPath $directory) {
            $entry = Get-Item -LiteralPath $directory -Force
            if (!$entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Choose an ordinary backup directory without links.'
            }
        }
    }
    [System.IO.Directory]::CreateDirectory($folder) | Out-Null
    $tempPath = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.sftmp')
    $tempLooks = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.sftmp')
    $tempManifest = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.sftmp')
    try {
        $backupLock = [IO.File]::Open((Join-Path $folder '.backup.lock'), [IO.FileMode]::OpenOrCreate,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        throw "Could not lock this catalog's backup folder. If another launch is making a backup, wait for it to finish. $($_.Exception.Message)"
    }
    try {
        # The exclusive backup lock makes staging files from earlier runs safe
        # to reclaim. Leave completed generations and unrelated files alone.
        foreach ($scratch in Get-ChildItem -LiteralPath $folder -File -Force -Filter '*.sftmp') {
            if ($scratch.Name -cnotmatch '^[0-9a-f]{32}\.sftmp$' -or
                ($scratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
            try { Remove-Item -LiteralPath $scratch.FullName -Force -ErrorAction Stop }
            catch { Write-Warning "Could not remove interrupted backup staging file $($scratch.Name)." }
        }
        # The database is the commit marker. A manifest published first also
        # identifies any archive left behind when publication stopped early.
        $databaseName = '^' + [Regex]::Escape($name) + '-\d{8}-\d{6}-\d{3}-\d{6}\.cocatalogdb'
        $manifestPattern = $databaseName + '\.manifest\.json$'
        foreach ($index in Get-ChildItem -LiteralPath $folder -File -Force -Filter '*.manifest.json') {
            if ($index.Name -notmatch $manifestPattern) { continue }
            $uncommittedDb = $index.FullName.Substring(0, $index.FullName.Length - '.manifest.json'.Length)
            if (Test-Path -LiteralPath $uncommittedDb) { continue }
            $orphan = Read-LookRecoveryManifest $index.FullName
            if (!$orphan -or $orphan.catalogKey -cne $catalogKey -or $orphan.looksSha256 -notmatch '^[0-9a-f]{64}$') { continue }
            try {
                try { $archive = Get-Item -LiteralPath ($uncommittedDb + '.spektrafilm.zip') -Force -ErrorAction Stop }
                catch [Management.Automation.ItemNotFoundException] { $archive = $null }
                if ($archive) {
                    if ($archive.PSIsContainer -or ($archive.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                        (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256 -ErrorAction Stop).Hash -ne $orphan.looksSha256) { continue }
                    Remove-Item -LiteralPath $archive.FullName -ErrorAction Stop
                }
                Remove-Item -LiteralPath $index.FullName -ErrorAction Stop
            } catch { Write-Warning "Could not remove interrupted backup files for $($index.Name)." }
        }
        try {
            $inputDb = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        } catch [IO.IOException] {
            throw "The catalog is busy. Close the program using it before starting $appName. $($_.Exception.Message)"
        }
        try {
            Confirm-CatalogIsIdle $path
            if (Test-Path -LiteralPath $restoreReceipt) { throw 'Resume the interrupted catalog restore before backing up this catalog.' }
            $header = New-Object byte[] 16
            if ($inputDb.Read($header, 0, $header.Length) -ne $header.Length -or
                [Text.Encoding]::ASCII.GetString($header) -cne "SQLite format 3`0") {
                throw 'The selected catalog database does not have a valid SQLite header.'
            }
            $inputDb.Position = 0
            $outputDb = [IO.File]::Open($tempPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $inputDb.CopyTo($outputDb); $outputDb.Flush($true) }
            finally { $outputDb.Dispose() }
            $looks = New-LookBackup $path $tempLooks
            Confirm-CatalogIsIdle $path
        } finally {
            $inputDb.Dispose()
        }
        Confirm-CatalogIsIdle $path
        # Only recognize this catalog's generated triplets. A manual copy,
        # foreign manifest, linked file, or damaged look archive stays intact.
        $existing = @(foreach ($database in Get-ChildItem -LiteralPath $folder -Filter '*.cocatalogdb' -File | Sort-Object Name -Descending) {
            if ($database.Name -notmatch ($databaseName + '$') -or
                ($database.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Test-CatalogTransactionFiles $database.FullName)) { continue }
            $manifestPath = $database.FullName + '.manifest.json'
            $manifest = Read-LookRecoveryManifest $manifestPath
            if (!$manifest -or $manifest.catalogKey -ine $catalogKey -or
                $manifest.looksSha256 -notmatch '^[0-9a-f]{64}$' -or $manifest.stateDigest -notmatch '^[0-9a-f]{64}$') { continue }
            try {
                $archive = Get-Item -LiteralPath ($database.FullName + '.spektrafilm.zip') -Force -ErrorAction Stop
                if ($archive.PSIsContainer -or ($archive.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256 -ErrorAction Stop).Hash -ne $manifest.looksSha256) { continue }
                [pscustomobject]@{ Database=$database; Archive=$archive.FullName; ManifestPath=$manifestPath; Manifest=$manifest }
            } catch { Write-Verbose "Could not verify the saved-look archive for $($database.Name)." }
        })
        $previous = if ($existing.Count -gt 0) { $existing[0] }
        $previousState = if ($previous) { $previous.Manifest }
        $catalogHash = (Get-FileHash -LiteralPath $tempPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $verifiedDatabase = $false
        if ($previousState.catalogSha256 -eq $catalogHash -and $previous.Database.Length -eq (Get-Item -LiteralPath $tempPath).Length) {
            try { $verifiedDatabase = $catalogHash -eq (Get-FileHash -LiteralPath $previous.Database.FullName -Algorithm SHA256 -ErrorAction Stop).Hash }
            catch { Write-Verbose "Could not verify the most recent backup database." }
        }
        if ($verifiedDatabase -and $previousState.stateDigest -eq $looks.stateDigest -and
            !(Test-CatalogTransactionFiles $previous.Database.FullName)) {
            return $previous.Database.FullName
        }
        if (!$verifiedDatabase) { Confirm-CatalogIntegrity $tempPath }
        $documentId = if ($verifiedDatabase -and $previousState.nativeDocumentId) { $previousState.nativeDocumentId }
            else { Get-CatalogDocumentId $tempPath }
        $created = [DateTime](& $Clock)
        $time = $created.ToString('yyyyMMdd-HHmmss-fff', [Globalization.CultureInfo]::InvariantCulture)
        $stem = "$name-$time"
        $sequence = 0
        $generationPattern = '^' + [Regex]::Escape($stem) + '-(\d{6})\.cocatalogdb(?:\.spektrafilm\.zip|\.manifest\.json)?$'
        foreach ($file in @(Get-ChildItem -LiteralPath $folder -File)) {
            if ($file.Name -match $generationPattern) { $sequence = [Math]::Max($sequence, 1 + [int]$Matches[1]) }
        }
        $ordinal = $sequence.ToString('D6', [Globalization.CultureInfo]::InvariantCulture)
        $destination = Join-Path $folder "$stem-$ordinal.cocatalogdb"
        $joint = [ordered]@{schemaVersion=$looks.schemaVersion;createdUtc=$created.ToString('o');catalogKey=$looks.catalogKey;
            stateDigest=$looks.stateDigest;catalogSha256=$catalogHash;nativeDocumentId=$documentId;databaseIntegrity='ok';
            looksSha256=(Get-FileHash -LiteralPath $tempLooks -Algorithm SHA256).Hash.ToLowerInvariant();files=$looks.files}
        $manifestStream = [IO.File]::Open($tempManifest, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes(($joint | ConvertTo-Json -Depth 6))
            $manifestStream.Write($bytes, 0, $bytes.Length)
            $manifestStream.Flush($true)
        } finally { $manifestStream.Dispose() }
        $published = [Collections.Generic.List[string]]::new()
        try {
            foreach ($part in @(@($tempManifest, ($destination + '.manifest.json')),
                @($tempLooks, ($destination + '.spektrafilm.zip')), @($tempPath, $destination))) {
                [IO.File]::Move($part[0], $part[1])
                $published.Add($part[1])
            }
        } catch {
            for ($i = $published.Count - 1; $i -ge 0; $i--) {
                try { Remove-Item -LiteralPath $published[$i] -ErrorAction Stop }
                catch { break }
            }
            throw
        }
        foreach ($older in @($existing | Select-Object -Skip 4)) {
            try {
                if ((Get-FileHash -LiteralPath $older.Database.FullName -Algorithm SHA256 -ErrorAction Stop).Hash -ne $older.Manifest.catalogSha256) {
                    Write-Verbose "Preserved an older backup with a damaged database at $($older.Database.FullName)."
                    continue
                }
                if (Test-CatalogTransactionFiles $older.Database.FullName) { continue }
                Remove-Item -LiteralPath $older.Database.FullName -ErrorAction Stop
                Remove-Item -LiteralPath $older.Archive, $older.ManifestPath -ErrorAction Stop
            }
            catch { Write-Warning "Could not remove an older backup at $($older.Database.FullName)." }
        }
        return $destination
    } finally {
        try {
            foreach ($temp in @($tempPath, $tempLooks, $tempManifest)) {
                if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
            }
        } finally { $backupLock.Dispose() }
    }
}

function Read-LookRecoveryManifest([string] $path) {
    try {
        $file = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 32MB) { return }
        $manifest = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
        if ($manifest.schemaVersion -in 1, 2 -and $manifest.databaseIntegrity -eq 'ok' -and
            $manifest.catalogKey -match '^[0-9A-F]{64}$' -and $manifest.catalogSha256 -match '^[0-9A-F]{64}$') {
            return $manifest
        }
    } catch { Write-Verbose "Could not read catalog backup index: $($_.Exception.Message)" }
}

function Find-CatalogLookBackup([string] $path, [string] $backup) {
    $destinationKey = Get-CatalogKey $path
    if (Test-CatalogLookState $destinationKey) { return }
    $selected = Read-LookRecoveryManifest ($backup + '.manifest.json')
    if (!$selected -or $selected.catalogKey -ne $destinationKey) { return }
    $backups = Get-Item -LiteralPath (Join-Path $userData 'Catalog backups') -Force
    if ($backups.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $documentId = $selected.nativeDocumentId
    if (!$documentId) { $documentId = Get-CatalogDocumentId $backup }
    $legacyDocumentIds = @{}
    $liveLookKeys = @{}
    $exactBySource = @{}
    $relatedBySource = @{}
    foreach ($origin in Get-ChildItem -LiteralPath $backups.FullName -Directory -Force) {
        if ($origin.Name -notmatch '^[0-9A-F]{20}$' -or ($origin.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        foreach ($candidate in Get-ChildItem -LiteralPath $origin.FullName -Filter '*.cocatalogdb' -File -Force |
                Sort-Object LastWriteTimeUtc, Name -Descending) {
            if (($candidate.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Test-CatalogTransactionFiles $candidate.FullName)) { continue }
            $manifest = Read-LookRecoveryManifest ($candidate.FullName + '.manifest.json')
            if (!$manifest -or !$manifest.catalogKey.StartsWith($origin.Name, [StringComparison]::OrdinalIgnoreCase)) { continue }
            $exact = $manifest.catalogSha256 -eq $selected.catalogSha256
            if (!$exact) {
                if (!$documentId) { continue }
                $candidateId = $manifest.nativeDocumentId
                if (!$candidateId) {
                    $digest = $manifest.catalogSha256
                    if (!$legacyDocumentIds.ContainsKey($digest)) {
                        $legacyDocumentIds[$digest] = Get-CatalogDocumentId $candidate.FullName
                    }
                    $candidateId = $legacyDocumentIds[$digest]
                }
                if ($documentId -ne $candidateId) { continue }
            }
            if (!(Test-HasRecoverableLook $manifest.files.path)) {
                $sourceKey = $manifest.catalogKey
                if (!$liveLookKeys.ContainsKey($sourceKey)) {
                    $liveLookKeys[$sourceKey] = Test-HasRecoverableLook @(Get-CatalogLookFiles $userData $sourceKey | ForEach-Object Relative)
                }
                if (!$liveLookKeys[$sourceKey]) { continue }
            }
            $matchesBySource = if ($exact) { $exactBySource } else { $relatedBySource }
            if (!$matchesBySource.ContainsKey($manifest.catalogKey)) {
                $matchesBySource[$manifest.catalogKey] = [pscustomobject]@{
                    Database = $candidate.FullName
                    Manifest = $manifest
                    Exact = $exact
                }
            }
        }
    }
    # Once a catalog is forked, otherwise identical databases can have different film looks.
    # Never select a different lineage just because its archive was created more recently.
    $lineages = @(@($exactBySource.Keys) + @($relatedBySource.Keys) | Sort-Object -Unique)
    foreach ($key in $lineages) {
        if ($exactBySource.ContainsKey($key)) { $exactBySource[$key] }
        else { $relatedBySource[$key] }
    }
}

function Test-CurrentBackupLookState($manifest) {
    $key = [string]$manifest.catalogKey
    if (!$key -or $key -notmatch '^[0-9A-F]{64}$') { return $false }
    if (!(Test-CatalogLookState $key)) { return $true }
    $live = @(Get-CatalogLookFiles $userData $key)
    if ($live.Count -ne @($manifest.files).Count) { return $false }
    $archives = @{}
    foreach ($record in $manifest.files) { $archives[$record.path] = $record }
    foreach ($file in $live) {
        $record = $archives[$file.Relative]
        if (!$record -or (Get-CatalogLookEntryHash $file) -ne $record.sha256) { return $false }
    }
    return $true
}

function Restore-DiscoveredCatalogLooks {
    [CmdletBinding()]
    param([string] $path, [string] $backup, [string] $restoreScript,
        [switch] $AcceptUpdated, [switch] $AskAboutUpdated)
    try {
        $candidates = @(Find-CatalogLookBackup $path $backup)
        if ($candidates.Count -eq 0) { return $false }
        if ($candidates.Count -gt 1) {
            Write-Warning ("Several catalog paths have matching Spektrafilm backups. Choose a source using Restore-SpektrafilmCatalog.ps1: " +
                (($candidates | ForEach-Object { $_.Database }) -join '; '))
            return $false
        }
        $match = $candidates[0]
        $newerLocal = !(Test-CurrentBackupLookState $match.Manifest)
        $options = @{
            BackupDatabase = $match.Database
            DestinationDatabase = $path
            UserDataRoot = $userData
            SavedLooksOnly = $true
            AllowUpdatedCatalog = !$match.Exact
            LatestLocalLooks = $newerLocal
        }
        if (!$match.Exact -and !$AcceptUpdated) {
            if (!$AskAboutUpdated) {
                Write-Warning "A Spektrafilm backup may match this updated catalog. Launch with -RecoverUpdatedCatalogLooks to verify and restore it: $($match.Database)"
                return $false
            }
            $null = & $restoreScript @options
            Add-Type -AssemblyName System.Windows.Forms
            $description = if ($newerLocal) { 'Restore the newer local looks verified against this backup?' }
                else { 'Restore the saved looks from this verified backup?' }
            $answer = [System.Windows.Forms.MessageBox]::Show(
                "$description`n`n$($match.Database)", $appName,
                [System.Windows.Forms.MessageBoxButtons]::YesNo, [System.Windows.Forms.MessageBoxIcon]::Question,
                [System.Windows.Forms.MessageBoxDefaultButton]::Button2)
            if ($answer -ne [System.Windows.Forms.DialogResult]::Yes) { return $false }
        }
        Confirm-LaunchCatalogIsIdle $path
        $null = & $restoreScript @options -Apply
        if ($newerLocal) { Write-Host "Restored newer local Spektrafilm looks verified against $($match.Database)" }
        else { Write-Host "Restored Spektrafilm looks from $($match.Database)" }
        return $true
    } catch {
        Write-Warning "Could not recover Spektrafilm looks from a matching backup. $($_.Exception.Message)"
        return $false
    }
}

function Prepare-SpektrafilmCatalog([string] $path, [string] $restoreScript, [switch] $SkipRecovery,
    [switch] $AcceptUpdated, [switch] $AskAboutUpdated) {
    $receipt = Get-CatalogRestoreReceiptPath $userData $path
    $pending = Read-CatalogRestoreReceipt $receipt
    if ($pending) {
        Confirm-LaunchCatalogIsIdle $path
        $options = @{
            BackupDatabase=$pending.BackupDatabase; DestinationDatabase=$path; UserDataRoot=$userData
            SavedLooksOnly=$pending.SavedLooksOnly; AllowUpdatedCatalog=$pending.AllowUpdatedCatalog
            LatestLocalLooks=[bool]$pending.LatestLocalLooks
        }
        $null = & $restoreScript @options -Apply
        Write-Host 'Resumed an interrupted Spektrafilm catalog restore.'
    }
    $backup = Save-LaunchCatalogBackup $path
    if (!$SkipRecovery) {
        $recovered = Restore-DiscoveredCatalogLooks $path $backup $restoreScript -AcceptUpdated:$AcceptUpdated -AskAboutUpdated:$AskAboutUpdated
        if (Test-Path -LiteralPath $receipt) { throw 'The saved-look restore was interrupted. Close Capture One and launch Spektrafilm again to resume.' }
        if ($recovered) { $backup = Save-LaunchCatalogBackup $path }
    }
    return $backup
}

function Resolve-LaunchCatalogPath([string] $path) {
    $candidate = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path)
    if (Test-NetworkCatalogPath $candidate) { Invoke-NetworkCatalogPathProbe $candidate }
    else { Get-CatalogPath $path }
}

function New-CatalogLaunchPlan([string] $primary, [string[]] $additional, [string] $restoreScript,
    [switch] $SkipRecovery, [switch] $AcceptUpdated, [switch] $AskAboutUpdated) {
    $paths = @(Resolve-LaunchCatalogPath $primary; foreach ($extra in $additional) { Resolve-LaunchCatalogPath $extra })
    $multiple = $paths.Count -gt 1
    $extraJson = $null
    if ($multiple) {
        if ($AcceptUpdated) { throw 'Recover updated saved looks in a separate single-catalog launch.' }
        $extraJson = ConvertTo-Json -InputObject ([string[]]$paths[1..($paths.Count - 1)]) -Compress
        if ($extraJson.Length -gt 16384) { throw 'The additional catalog paths are too long for one launch.' }
        $identities = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($path in $paths) {
            $identity = if (Test-NetworkCatalogPath $path) { Invoke-NetworkCatalogOperation $path 'Identity' 8000 }
                else { Confirm-CatalogIsIdle $path; Get-CatalogStorageIdentity $path }
            if (!$identities.Add($identity)) {
                throw 'Select separate catalog files. The same database was selected more than once.'
            }
        }
    }
    # Exact copies can share native document and variant IDs. Keep the stored
    # looks scoped to each path when the user approves a group of catalogs.
    $options = @{SkipRecovery=($SkipRecovery -or $multiple); AcceptUpdated=$AcceptUpdated; AskAboutUpdated=$AskAboutUpdated}
    $backups = @(foreach ($path in $paths) { Prepare-SpektrafilmCatalog $path $restoreScript @options })
    foreach ($path in $paths) { Confirm-LaunchCatalogIsIdle $path }
    [pscustomobject]@{Primary=$paths[0]; AdditionalJson=$extraJson; Backups=$backups}
}

function Confirm-VulkanRenderer([string] $renderer) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $renderer
    $start.Arguments = '1 1'
    $start.WorkingDirectory = Split-Path -LiteralPath $renderer
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($name in @($start.EnvironmentVariables.Keys)) {
        if ($name -like 'SPEKTRAFILM_*' -or $name -eq 'DOTNET_STARTUP_HOOKS') {
            [void] $start.EnvironmentVariables.Remove($name)
        }
    }
    $start.EnvironmentVariables['SPEKTRAFILM_RESOURCE_DIR'] = $start.WorkingDirectory
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = New-Object IO.MemoryStream
        try {
            $stdout = $process.StandardOutput.BaseStream.CopyToAsync($output)
            $stderr = $process.StandardError.ReadToEndAsync()
            $pixel = New-Object byte[] 16
            [Array]::Copy([BitConverter]::GetBytes([single] 1), 0, $pixel, 12, 4)
            $process.StandardInput.BaseStream.Write($pixel, 0, $pixel.Length)
            $process.StandardInput.Close()
            if (!$process.WaitForExit(20000)) { throw 'The Vulkan renderer did not return a test pixel in 20 seconds.' }
            [void] $stdout.GetAwaiter().GetResult()
            $detail = $stderr.GetAwaiter().GetResult().Trim()
            if ($process.ExitCode -ne 0 -or $output.Length -ne 16) {
                throw "The Vulkan renderer could not run on this computer. $detail"
            }
            for ($offset = 0; $offset -lt 16; $offset += 4) {
                $value = [BitConverter]::ToSingle($output.GetBuffer(), $offset)
                if ([single]::IsNaN($value) -or [single]::IsInfinity($value)) { throw 'The Vulkan renderer returned an invalid test pixel.' }
            }
        } finally {
            $output.Dispose()
        }
    } finally {
        if (!$process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}

if ($NetworkCatalogOperation) {
    if (!$CatalogPath -or !$UserDataDirectory) { throw 'The catalog worker requires a catalog and data directory.' }
    $userData = $UserDataDirectory
    if ($NetworkCatalogOperation -eq 'Backup') { Save-CatalogBackup $CatalogPath }
    else {
        Confirm-CatalogIsIdle $CatalogPath
        if ($NetworkCatalogOperation -eq 'Identity') { Get-CatalogStorageIdentity $CatalogPath }
        else {
            if (!(Test-Path -LiteralPath $CatalogPath -PathType Leaf)) { throw 'The network catalog is no longer available.' }
            return $true
        }
    }
    return
}

$launchLease = $null
try {
    if (![Environment]::Is64BitOperatingSystem) { throw "$appName requires 64-bit Windows." }
    if ($CatalogPath -and $SessionPath) { throw 'Choose either a catalog or a Session.' }
    if (!$CheckOnly -and ($CatalogPath -or $SessionPath)) { Confirm-CaptureOneIsClosed }
    . (Join-Path $PSScriptRoot 'ReleaseManifest.ps1')
    $hostProfiles = @(Get-CaptureOneHostProfiles $PSScriptRoot)
    if ((Test-Path -LiteralPath (Join-Path $PSScriptRoot 'runtime-manifest.required')) -and
        !(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'build-manifest.json'))) {
        throw 'The staged runtime is incomplete. Rebuild or extract the complete release before launching.'
    }
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'build-manifest.json')) {
        $buildManifest = Test-ReleaseManifest $PSScriptRoot
    }
    $packagedVersions = @($hostProfiles.FileVersion)
    if ($buildManifest) { $packagedVersions = @($buildManifest.host.version) + @($buildManifest.additionalHosts | ForEach-Object { if ($_) { $_.version } }) }
    $apps = @(Get-CaptureOneExecutable | Where-Object { $_ })
    if (!$apps.Count) { return }
    $app = $apps[0]
    if ($UserDataDirectory) { $userData = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($UserDataDirectory) }
    . (Join-Path $PSScriptRoot 'LauncherCatalogs.ps1')
    $choices = @(foreach ($path in $apps) {
        $version = (Get-Item -LiteralPath $path).VersionInfo.FileVersion
        $historyName = if ($version -eq '16.4.6.2414') { 'Launcher catalogs.json' } else { "Launcher catalogs $version.json" }
        [pscustomobject]@{Version=$version; Path=$path; History=(Join-Path $userData $historyName); NativePaths=@()}
    })
    $choice = @{Options=$choices; Current=$choices[0]}
    if (!$CheckOnly -and !$CatalogPath -and !$SessionPath) {
        foreach ($option in $choices) { $option.NativePaths = @(Get-NativeLauncherRecents ([Environment]::GetFolderPath('LocalApplicationData')) $option.Version) }
        $selected = Show-LauncherCatalogs $PSScriptRoot $choice.Current.History $choice.Current.NativePaths {
            param($owner)
            $dialog = [Microsoft.Win32.OpenFileDialog]::new()
            $dialog.Title = 'Choose a Capture One catalog or Session'
            $dialog.Filter = 'Capture One projects|*.cocatalogdb;*.cosessiondb|Catalogs|*.cocatalogdb|Sessions|*.cosessiondb'
            if ($dialog.ShowDialog($owner) -eq $true) { $dialog.FileName }
        } {
            param($selectedPath)
            Confirm-CaptureOneIsClosed
            if (!(Test-NetworkCatalogPath $selectedPath) -and ![IO.File]::Exists($selectedPath)) {
                throw 'This project could not be found. Reconnect its drive or browse to its current location.'
            }
        } $choice
        if (!$selected) { return }
        if ([IO.Path]::GetExtension($selected) -ieq '.cosessiondb') { $SessionPath = $selected } else { $CatalogPath = $selected }
        $app = $choice.Current.Path
    }
    $historyFile = $choice.Current.History
    if ([IO.Path]::GetFileName($app) -ine 'CaptureOne.exe') { throw 'Select CaptureOne.exe from the Capture One installation.' }
    $appDirectory = Split-Path -LiteralPath $app
    $appVersion = (Get-Item -LiteralPath $app).VersionInfo.FileVersion
    $architecture = Get-WindowsExecutableArchitecture $app
    $appAssembly = Get-ReleaseFileRecord $appDirectory 'CaptureOne.dll'
    $verified = Find-CaptureOneHost $hostProfiles $appVersion $architecture $appAssembly.sha256
    if (!$verified) {
        $versions = (@($hostProfiles.FileVersion | Sort-Object -Unique) -join ', ')
        throw "$appName supports verified Capture One builds $versions (Windows x64). The selected installation ($appVersion) does not match."
    }
    $panelRelative = 'panel\NativePanel.dll'
    if ($buildManifest) {
        $hostBuild = $buildManifest.host
        if ($hostBuild.version -cne $appVersion) {
            $extra = @($buildManifest.additionalHosts | Where-Object { $_.version -ceq $appVersion })
            if ($extra.Count -ne 1) { throw "This package has no panel compiled for Capture One $appVersion." }
            $hostBuild = $extra[0]
            $panelRelative = Get-AdditionalPanelPath $appVersion
        }
        foreach ($dependency in $hostBuild.files) {
            $actual = if ($dependency.path -ieq 'CaptureOne.dll') { $appAssembly } else { Get-ReleaseFileRecord $appDirectory $dependency.path }
            if ($actual.sha256 -ne $dependency.sha256) { throw "The panel was built against different Capture One components ($($dependency.path)). Rebuild against this supported installation." }
        }
    }

    $hook = Join-Path $PSScriptRoot $panelRelative
    $renderer = Join-Path $PSScriptRoot 'renderer\SpektraStillRenderer.exe'
    Confirm-RequiredFile $hook
    Confirm-RequiredFile $renderer
    foreach ($file in @('stocks.json', 'profiles\preview\Linear Rec.2020.icc', 'profiles\preview\ProPhoto RGB.icc',
        'renderer\SpektraHanatos2025Spectra.f32', 'renderer\SpektraOutputGamutCompression.f32', 'renderer\parameter-capabilities.json')) {
        Confirm-RequiredFile (Join-Path $PSScriptRoot $file)
    }
    foreach ($shader in @('Copy','CurveDevelop','Diffusion','Dir','FilmExposure','FormatConvert','Grain','Halation','PrintScan','ScannerPost')) {
        Confirm-RequiredFile (Join-Path $PSScriptRoot "renderer\shaders\Spektra$shader.comp.spv")
    }

    $python = Get-SpektrafilmReferencePython $PSScriptRoot
    if ($CheckOnly) {
        Confirm-VulkanRenderer $renderer
        Write-Output "Capture One $appVersion ($architecture) matches the supported build. Release files and Vulkan render passed."
        Write-Output ("Verified host capabilities: " + ($verified.Capabilities -join ', '))
        if ($python) { Write-Output "Optional reference/developer Python found at $python" }
        else { Write-Output 'Optional reference/developer Python is not installed; panel and LUT use do not require it.' }
        return
    }

    if ($SessionPath) {
        if ($WaitForPanel -or $AdditionalCatalogPath -or $RecoverUpdatedCatalogLooks) {
            throw "Sessions open with Capture One's native tools. These Spektrafilm launch options require a catalog."
        }
        $session = Get-Item -LiteralPath $SessionPath
        if ($session.PSIsContainer -or $session.Extension -ine '.cosessiondb') {
            throw 'Choose an existing Capture One Session database (.cosessiondb).'
        }
        $launchLease = Enter-SpektrafilmLaunch
        try {
            $process = [Diagnostics.Process]::Start((New-CaptureOneStart $app $session.FullName))
            try {
                try { Set-LauncherCatalog $historyFile $session.FullName Opened }
                catch { Write-Warning 'Capture One opened, but the launcher could not update recent Sessions.' }
                Write-Output "Started Capture One ($($process.Id)) with the selected Session."
            } finally { $process.Dispose() }
        } finally {
            Exit-SpektrafilmLaunch $launchLease
            $launchLease = $null
        }
        return
    }
    if (!$CatalogPath) { return }
    # Keep catalog recovery, backup and process creation under the same
    # Windows session lease. Readiness waits belong to the started process.
    $launchLease = Enter-SpektrafilmLaunch
    $restoreScript = Join-Path $PSScriptRoot 'Restore-SpektrafilmCatalog.ps1'
    $recoveryOptions = @{SkipRecovery=$SkipCatalogLookRecovery; AcceptUpdated=$RecoverUpdatedCatalogLooks; AskAboutUpdated=$Shortcut}
    $plan = New-CatalogLaunchPlan $CatalogPath $AdditionalCatalogPath $restoreScript @recoveryOptions
    $database = $plan.Primary
    $start = New-CaptureOneStart $app $database
    $start.EnvironmentVariables['DOTNET_STARTUP_HOOKS'] = $hook
    $start.EnvironmentVariables['SPEKTRAFILM_ROOT'] = $PSScriptRoot
    $start.EnvironmentVariables['SPEKTRAFILM_CATALOG'] = $database
    if ($plan.AdditionalJson) { $start.EnvironmentVariables['SPEKTRAFILM_ADDITIONAL_CATALOGS'] = $plan.AdditionalJson }
    $start.EnvironmentVariables['SPEKTRAFILM_DATA_ROOT'] = $userData
    $start.EnvironmentVariables['SPEKTRAFILM_PANEL_LOG'] = Join-Path $userData 'panel.log'
    $launchId = [Guid]::NewGuid().ToString('N')
    $launchStatus = Join-Path (Join-Path $userData 'Launch status') ($launchId + '.json')
    $start.EnvironmentVariables['SPEKTRAFILM_LAUNCH_ID'] = $launchId
    if ($ShowTool -or $Shortcut) { $start.EnvironmentVariables['SPEKTRAFILM_SHOW_TOOL'] = '1' }
    if ($python) { $start.EnvironmentVariables['SPEKTRAFILM_PYTHON'] = $python }
    else { [void] $start.EnvironmentVariables.Remove('SPEKTRAFILM_PYTHON') }
    try {
        $upgradeScript = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'InstallUpgradeState.ps1') -Force
        if ($upgradeScript.PSIsContainer -or ($upgradeScript.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Expected a regular installation upgrade script.'
        }
        . $upgradeScript.FullName
        $upgrade = Get-LaunchUpgradeCandidate $PSScriptRoot
    } catch { Write-Warning "Could not read the pending upgrade. Previous installations are retained. $($_.Exception.Message)" }
    Confirm-CaptureOneIsClosed
    $process = [Diagnostics.Process]::Start($start)
    try {
        Exit-SpektrafilmLaunch $launchLease
        $launchLease = $null
        try { Set-LauncherCatalog $historyFile $database Opened }
        catch { Write-Warning 'Capture One opened, but the launcher could not update its recent projects.' }
        Write-Output "Started Capture One ($($process.Id)). Catalog backup: $($plan.Backups[0])"
        foreach ($extraBackup in @($plan.Backups | Select-Object -Skip 1)) { Write-Output "Additional catalog backup: $extraBackup" }
        Write-Output "Launch status file: $launchStatus"
        if ($WaitForPanel -or $upgrade) {
            try {
                $status = Wait-SpektrafilmPanel $process $launchStatus $launchId $PanelTimeoutSeconds
                Write-Output "Spektrafilm panel ready. Native Export: $($status.Export). Viewer: $($status.Viewer)."
            } catch {
                if ($WaitForPanel) { throw }
                Write-Warning "Launch is not yet confirmed. The previous installation is retained. $($_.Exception.Message)"
            }
            if ($upgrade -and $status) {
                try { Complete-SpektrafilmUpgrade $PSScriptRoot $upgrade $status }
                catch { Write-Warning "The previous installation could not be retired. $($_.Exception.Message)" }
            }
        }
    } finally { $process.Dispose() }
} catch {
    if ($launchLease) {
        Exit-SpektrafilmLaunch $launchLease
        $launchLease = $null
    }
    $message = $_.Exception.Message
    [Console]::Error.WriteLine("${appName}: $message")
    if ($Shortcut) {
        Add-Type -AssemblyName System.Windows.Forms
        [void] [System.Windows.Forms.MessageBox]::Show($message, $appName,
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error)
    }
    exit 1
}
