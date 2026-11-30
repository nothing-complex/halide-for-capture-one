[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+([.-][a-zA-Z0-9.]+)?$')]
    [string] $Version,
    [switch] $Development
)

$ErrorActionPreference = 'Stop'
$distributionHold = Join-Path $PSScriptRoot 'DISTRIBUTION-HOLD.txt'
if (Test-Path -LiteralPath $distributionHold -PathType Leaf) {
    throw ([IO.File]::ReadAllText($distributionHold).Trim())
}
$root = $PSScriptRoot
. (Join-Path $root 'ReleaseManifest.ps1')
$sourceIdentity = Get-ReleaseSourceIdentity $root
if (!$Development) {
    if ($sourceIdentity.dirty) { throw 'Release packaging requires committed clean source. Use -Development for an explicitly uncommitted test package.' }
    $tag = & git -C $root rev-parse --verify "refs/tags/v$Version^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0 -or $tag -ne $sourceIdentity.commit) { throw "Tag v$Version must identify the exact tested source commit before release packaging." }
}
$dist = Join-Path $root 'dist'
$archiveName = "Spektrafilm-for-Capture-One-v$Version-windows-x64.zip"
$archive = Join-Path $dist $archiveName
$stage = Join-Path $dist ('stage-' + [Guid]::NewGuid().ToString('N'))
$package = Join-Path $stage 'Spektrafilm for Capture One'
$files = @(
    'Install Spektrafilm for Capture One.cmd', 'Install-Spektrafilm.ps1', 'InstallUpgradeState.ps1',
    'ReleaseManifest.ps1', 'CatalogIntegrity.ps1', 'Restore-SpektrafilmCatalog.ps1', 'build-manifest.json', 'runtime-manifest.required',
    'Start Spektrafilm for Capture One.cmd', 'Start-Spektrafilm.ps1', 'LauncherCatalogs.ps1', 'LauncherCatalogs.xaml', 'LaunchSpektrafilm.vbs',
    'Setup LUT Export.cmd', 'Setup-LutExport.ps1', 'ReferencePython.ps1', 'lut_worker.py', 'requirements-lut.txt',
    'README.md', 'LICENSE', 'THIRD-PARTY.md', 'UPSTREAM-CHANGES.md', 'capture-one-hosts.json','stocks.json',
    'assets\Spektrafilm.ico', 'assets\Spektrafilm.png', 'panel\NativePanel.dll',
    'profiles\preview\Linear Rec.2020.icc', 'profiles\preview\ProPhoto RGB.icc',
    'renderer\SpektraStillRenderer.exe', 'renderer\SpektraHanatos2025Spectra.f32',
    'renderer\SpektraOutputGamutCompression.f32', 'renderer\parameter-capabilities.json', 'upstream-ofx\LICENSE.txt',
    'upstream-ofx\Legal\THIRD_PARTY_NOTICES.txt', 'upstream-ofx\Legal\SPEKTRAFILM_OFX_LICENSE.txt',
    'upstream-ofx\Legal\SPEKTRAFILM_OFX_LUT_LICENSE.txt'
)
$shaders = 'Copy', 'CurveDevelop', 'Diffusion', 'Dir', 'FilmExposure', 'FormatConvert', 'Grain', 'Halation', 'PrintScan', 'ScannerPost'
$stagedBuild = Test-ReleaseManifest $root
foreach ($extra in $stagedBuild.additionalHosts) { $files += Get-AdditionalPanelPath $extra.version }
$files += $shaders | ForEach-Object { "renderer\shaders\Spektra$_.comp.spv" }
$files += 'upstream-spektrafilm\LICENSE', 'upstream-spektrafilm\SPEKTRAFILM_LICENSE.txt',
    'upstream-spektrafilm\CITATION.cff', 'upstream-spektrafilm\README.md'
$pythonSource = Join-Path $root 'upstream-spektrafilm\src\spektrafilm'
$pythonFiles = Get-ChildItem -LiteralPath $pythonSource -Recurse -File |
    Where-Object { $_.Extension -in '.py', '.json', '.txt', '.md' -and $_.FullName -notmatch '[\\/]__pycache__[\\/]' }
$files += $pythonFiles | ForEach-Object { $_.FullName.Substring($root.Length + 1) }
$localInputs = Get-Content -LiteralPath (Join-Path $root 'qa/local-spectral-inputs.json') -Raw | ConvertFrom-Json
$files += $localInputs.PSObject.Properties.Name | ForEach-Object { "upstream-spektrafilm/src/spektrafilm/data/$_" }

try {
    foreach ($relative in $files) {
        $source = Get-Item -LiteralPath (Join-Path $root $relative)
        if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected an ordinary file at $relative"
        }
        $destination = Join-Path $package $relative
        [void] [IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
        [IO.File]::Copy($source.FullName, $destination)
    }

    # Verify and test the private copies that will enter the ZIP. A separate
    # build can replace the shared renderer and its manifest in the meantime.
    $receipt = Get-ReleaseFileRecord $package 'build-manifest.json'
    $build = Test-ReleaseManifest $package
    if ($sourceIdentity.treeDigest -ne $build.source.treeDigest -or $sourceIdentity.commit -ne $build.source.commit) {
        throw 'Source no longer matches staged runtime. Run Build-Windows.ps1 -BuildPanel -StageRuntime again.'
    }
    $releaseValidation = $null
    if (!$Development) {
        if ($build.source.dirty -or $build.validation.rendererSmoke -ne 'passed' -or $build.validation.panelBuild -ne 'passed') {
            throw 'Release packaging requires a clean source build, successful renderer smoke test and panel build.'
        }
        $results = Join-Path $root ('.test-results/release-' + [Guid]::NewGuid().ToString('N'))
        $renderer = Join-Path $package 'renderer/SpektraStillRenderer.exe'
        & (Join-Path $root 'Test-Windows.ps1') -Gpu -RendererPath $renderer -ResultsDirectory $results
        $summaryPath = Join-Path $results 'summary.json'
        $summary = Get-Content -Raw -LiteralPath $summaryPath | ConvertFrom-Json
        $passed = Confirm-ReleaseContractSummary @($summary)
        if ((Get-ReleaseFileRecord $package 'build-manifest.json').sha256 -cne $receipt.sha256) {
            throw 'The staged build receipt changed during validation.'
        }
        [void](Test-ReleaseManifest $package)
        $releaseValidation = [ordered]@{verifiedContracts=$passed; rendererSmoke='passed'; licensedCaptureOne='separate validation required';
            summarySha256=(Get-FileHash -LiteralPath $summaryPath -Algorithm SHA256).Hash.ToLowerInvariant()}
    }

    $sourceText = @("Spektrafilm for Capture One v$Version", 'Corresponding source and build instructions')
    if ($Development) {
        # A public base commit does not identify the source actually compiled for a development package.
        $records = @(Get-ReleaseSourceRecords $root)
        if ((Get-ReleaseSourceTreeDigest $records) -cne $sourceIdentity.treeDigest) {
            throw 'The development source changed during packaging.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $sourcePath = Join-Path $package 'Source.zip'
        $sourceArchive = [IO.Compression.ZipFile]::Open($sourcePath, 'Create')
        try {
            foreach ($record in $records) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $sourceArchive, (Join-Path $root $record.path), $record.path, 'Optimal')
            }
        } finally { $sourceArchive.Dispose() }

        $sourceArchive = [IO.Compression.ZipFile]::OpenRead($sourcePath)
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            foreach ($record in $records) {
                $entry = $sourceArchive.GetEntry($record.path)
                if (!$entry -or $entry.Length -ne $record.bytes) { throw "Source archive file changed: $($record.path)." }
                $contents = $entry.Open()
                try {
                    $digest = [BitConverter]::ToString($sha.ComputeHash($contents)).Replace('-','').ToLowerInvariant()
                    if ($digest -cne $record.sha256) { throw "Source archive content changed: $($record.path)." }
                } finally { $contents.Dispose() }
            }
        } finally { $sha.Dispose(); $sourceArchive.Dispose() }
        $files += 'Source.zip'
        $sourceText += @(
            'Source.zip contains the exact source snapshot used for this development build.',
            'Extract Source.zip, initialize the extracted folder as a Git checkout, and follow the Build section of README.md.',
            "Source tree SHA-256: $($sourceIdentity.treeDigest)"
        )
    } else {
        $sourceText += "https://github.com/nothing-complex/spektrafilm-for-capture-one/tree/v$Version"
    }
    $sourceText | Set-Content -LiteralPath (Join-Path $package 'SOURCE.txt') -Encoding ascii
    $packagedVersions = @($build.host.version) + @($build.additionalHosts | ForEach-Object { if ($_) { $_.version } })
    $capabilities = New-ReleaseCapabilityMarkdown $package $build.parameterContract (Join-Path $root 'qa\panel-controls.json') $packagedVersions
    [IO.File]::WriteAllText((Join-Path $package 'CAPABILITIES.md'), $capabilities, [Text.UTF8Encoding]::new($false))
    $packageManifest = [ordered]@{
        schemaVersion=1; kind='package'; version=$Version; development=[bool]$Development
        source=$sourceIdentity; rendererProtocol=$build.rendererProtocol; parameterContract=$build.parameterContract
        files=@(($files + 'SOURCE.txt' + 'CAPABILITIES.md') | Sort-Object -Unique | ForEach-Object { Get-ReleaseFileRecord $package $_ })
    }
    if ($releaseValidation) { $packageManifest.validation=$releaseValidation }
    [IO.File]::WriteAllText((Join-Path $package 'package-manifest.json'),($packageManifest | ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
    [void](Test-ReleaseManifest $package 'package-manifest.json')
    if (!$Development) {
        $stillCurrent = Get-ReleaseSourceIdentity $root
        if ($stillCurrent.dirty -or $stillCurrent.commit -ne $sourceIdentity.commit -or $stillCurrent.treeDigest -ne $sourceIdentity.treeDigest) {
            throw 'Source changed while release contracts were running. Rebuild and rerun the release check.'
        }
    }
    $temporaryArchive = Join-Path $stage $archiveName
    Compress-Archive -LiteralPath $package -DestinationPath $temporaryArchive -CompressionLevel Optimal
    Move-Item -LiteralPath $temporaryArchive -Destination $archive -Force
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $archiveName" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
    Write-Output $archive
} finally {
    if (Test-Path -LiteralPath $stage -PathType Container) {
        $stageItem = Get-Item -LiteralPath $stage
        $distItem = Get-Item -LiteralPath $dist
        if ($stageItem.Parent.FullName -eq $distItem.FullName -and
            $stageItem.Name -match '^stage-[a-f0-9]{32}$' -and
            !(($stageItem.Attributes -bor $distItem.Attributes) -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $stageItem.FullName -Recurse -Force
        }
    }
}
