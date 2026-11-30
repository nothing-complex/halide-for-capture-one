# Shared build/package integrity checks. Compatible with Windows PowerShell 5.1.
function Get-ReleaseRuntimeFiles {
    $paths = @('panel/NativePanel.dll','renderer/SpektraStillRenderer.exe',
        'renderer/SpektraHanatos2025Spectra.f32','renderer/SpektraOutputGamutCompression.f32','renderer/parameter-capabilities.json',
        'stocks.json','capture-one-hosts.json','profiles/preview/Linear Rec.2020.icc','profiles/preview/ProPhoto RGB.icc')
    foreach ($shader in @('Copy','CurveDevelop','Diffusion','Dir','FilmExposure','FormatConvert','Grain','Halation','PrintScan','ScannerPost')) {
        $paths += "renderer/shaders/Spektra$shader.comp.spv"
    }
    return $paths
}

function Get-CaptureOneHostProfiles([string] $Root) {
    $path = Join-Path $Root 'capture-one-hosts.json'
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 64KB) {
        throw 'The Capture One host compatibility manifest must be a small regular file.'
    }
    $profiles = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
    if ($profiles.SchemaVersion -ne 1 -or @($profiles.Hosts).Count -lt 1 -or @($profiles.Hosts).Count -gt 32) {
        throw 'The Capture One host compatibility manifest has an unsupported schema.'
    }
    $seen = @{}
    foreach ($profile in $profiles.Hosts) {
        $key = "$($profile.FileVersion):$($profile.Architecture):$($profile.AssemblySha256)"
        if ($profile.FileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or $profile.Architecture -cne 'x64' -or
            $profile.AssemblySha256 -notmatch '^[0-9a-fA-F]{64}$' -or @($profile.Capabilities).Count -lt 1 -or
            @($profile.Capabilities).Count -gt 20 -or $seen.ContainsKey($key)) {
            throw 'The Capture One host compatibility manifest contains a malformed or duplicate profile.'
        }
        $names = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        foreach ($name in $profile.Capabilities) {
            if ($name -isnot [string] -or [string]::IsNullOrWhiteSpace($name) -or $name.Length -gt 64 -or !$names.Add($name)) {
                throw 'The Capture One host profile contains an invalid capability list.'
            }
        }
        $seen[$key] = $true
    }
    return $profiles.Hosts
}

function Find-CaptureOneHost($Profiles, [string] $Version, [string] $Architecture, [string] $Sha256) {
    return $Profiles | Where-Object { $_.FileVersion -ceq $Version -and $_.Architecture -ceq $Architecture -and $_.AssemblySha256 -ieq $Sha256 } |
        Select-Object -First 1
}

function Get-AdditionalPanelPath([string] $Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw 'Invalid Capture One panel version.' }
    return "panel/$Version/NativePanel.dll"
}

function Get-PanelHostRecord([string] $Directory, $Profiles) {
    $components = @('CaptureOne.dll','P1.AppCore.dll','P1.C1.Core.dll','P1.C1.Framework.dll','P1.C1.Framework.Win10.dll','P1.C1.ImageCoreWrapper.dll','P1.C1.ModelEntities.dll','P1.C1.ViewModels.dll')
    $records = @($components | ForEach-Object { Get-ReleaseFileRecord $Directory $_ })
    $exe = Join-Path $Directory 'CaptureOne.exe'
    $version = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
    $profile = Find-CaptureOneHost $Profiles $version (Get-WindowsExecutableArchitecture $exe) $records[0].sha256
    if (!$profile) { throw "Capture One $version does not match a verified host profile." }
    return [ordered]@{version=$version; architecture=$profile.Architecture; capabilities=$profile.Capabilities; files=$records}
}

function New-ReleaseCapabilityMarkdown([string] $Root, [string] $ParameterContract, [string] $PanelInventoryPath, [string[]] $PackagedVersions) {
    $hosts = @(Get-CaptureOneHostProfiles $Root)
    if ($PackagedVersions) { $hosts = @($hosts | Where-Object { $_.FileVersion -in $PackagedVersions }) }
    $relative = 'renderer/parameter-capabilities.json'
    if ((Get-ReleaseFileRecord $Root $relative).bytes -gt 256KB) { throw 'Renderer capability description is too large.' }
    $renderer = [IO.File]::ReadAllText((Join-Path $Root $relative)) | ConvertFrom-Json
    if ($renderer.schemaVersion -ne 1 -or $renderer.rendererProtocol -ne 2 -or
        $renderer.parameterContract -notmatch '^[a-fA-F0-9]{64}$' -or $renderer.parameterContract -ine $ParameterContract -or
        @($renderer.parameters).Count -lt 1 -or @($renderer.parameters).Count -gt 256) {
        throw 'Renderer capability documentation requires the exact compiled parameter contract.'
    }
    $lines = [Collections.Generic.List[string]]::new()
    $lines.AddRange([string[]]@(
        '# Spektrafilm for Capture One capabilities',
        '',
        'Generated for this package from the verified Capture One host manifest and the compiled Vulkan renderer.',
        '',
        '## Capture One hosts',
        '',
        '| Capture One version | Platform | Verified integration capabilities |',
        '| --- | --- | --- |'
    ))
    foreach ($hostProfile in $hosts) {
        if (@($hostProfile.Capabilities | Where-Object { $_ -cnotmatch '^[a-z0-9-]+$' }).Count) {
            throw 'Capture One capability labels must be plain manifest identifiers.'
        }
        $lines.Add(('| {0} | Windows {1} | {2} |' -f $hostProfile.FileVersion, $hostProfile.Architecture, ($hostProfile.Capabilities -join ', ')))
    }
    $lines.AddRange([string[]]@(
        '',
        '## Vulkan worker options',
        '',
        'These are worker options and worker defaults. The Capture One panel applies its own defaults and offers controls that fit the still-image workflow. See the README for input, export and Viewer behavior.',
        '',
        ('Parameter contract `{0}` on worker protocol {1}.' -f $renderer.parameterContract, $renderer.rendererProtocol),
        '',
        '| Option | Type | Default | Range or choices |',
        '| --- | --- | --- | --- |'
    ))
    $format = [Globalization.CultureInfo]::InvariantCulture
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($parameter in $renderer.parameters) {
        $key = $parameter.key
        if ($key -cnotmatch '^[a-z0-9-]+$' -or !$seen.Add($key)) { throw 'Invalid or duplicate renderer option name.' }
        $default = [Convert]::ToString($parameter.default, $format)
        switch -CaseSensitive ($parameter.kind) {
            { $_ -in 'number','integer' } {
                if ($parameter.minimum -isnot [ValueType] -or $parameter.maximum -isnot [ValueType] -or
                    $parameter.default -isnot [ValueType] -or $parameter.default -lt $parameter.minimum -or
                    $parameter.default -gt $parameter.maximum) { throw "Invalid number contract for $key." }
                $range = '{0} to {1}' -f [Convert]::ToString($parameter.minimum, $format), [Convert]::ToString($parameter.maximum, $format)
            }
            'boolean' {
                if ($parameter.default -isnot [bool]) { throw "Invalid boolean contract for $key." }
                $default = $default.ToLowerInvariant()
                $range = 'true, false'
            }
            'choice' {
                if ($default -cnotin $parameter.choices -or @($parameter.choices | Where-Object { $_ -cnotmatch '^[a-z0-9._-]+$' }).Count) {
                    throw "Invalid choice contract for $key."
                }
                $range = $parameter.choices -join ', '
            }
            default { throw "Unknown renderer option type for $key." }
        }
        $lines.Add(('| `--{0}` | {1} | {2} | {3} |' -f $key, $parameter.kind, $default, $range))
    }
    if ($PanelInventoryPath) {
        $inventory = Get-Item -LiteralPath $PanelInventoryPath -ErrorAction Stop
        if ($inventory.PSIsContainer -or ($inventory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $inventory.Length -gt 128KB) {
            throw 'The Capture One control inventory must be a small regular file.'
        }
        $parsedInventory = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($inventory.FullName))
        $controls = @($parsedInventory)
        if ($controls.Count -lt 1 -or $controls.Count -gt 300) { throw 'Invalid Capture One control inventory size.' }
        $descriptions = @{
            'capture-one-metadata'='Capture One keywords'
            'color-delivery'='Linear-light look blending'
            'diagnostics'='Copy support information'
            'floating-tool'='Capture One floating tool'
            'look-state'='Per-variant saved look'
            'lut-export'='Film colour LUT'
            'native-export'='High-depth image export'
            'native-grain'='Capture One Grain'
            'optical-controls'='Optical effect or channel switch'
            'presets'='Portable or copied presets'
            'stock-favourites'='Stock favourites'
            'unavailable'='Unavailable in the current renderer'
            'viewer-analysis'='Settled Viewer histogram and clipping'
            'viewer-overlay'='Live Viewer or developed source'
            'viewer-quality'='Local Viewer performance preference'
            'workspace-layout'='Panel section expansion'
        }
        $previousRows = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $lines.AddRange([string[]]@(
            '',
            '## Capture One panel controls',
            '',
            'This inventory comes from the verified native panel. A renderer option can be shared by more than one control. Some controls only appear when a compatible image, look, or operation is active.',
            '',
            '| Section | Control | Type | Capability |',
            '| --- | --- | --- | --- |'
        ))
        foreach ($control in $controls) {
            if ($control.Section -isnot [string] -or $control.Label -isnot [string] -or
                [string]::IsNullOrWhiteSpace($control.Section) -or [string]::IsNullOrWhiteSpace($control.Label) -or
                $control.Section.Length -gt 240 -or $control.Label.Length -gt 160 -or
                $control.Section -match '[\r\n|<>`]' -or $control.Label -match '[\r\n|<>`]' -or
                $control.Kind -cnotin @('button','menu','section','select','slider','toggle') -or
                !$previousRows.Add("$($control.Section)|$($control.Label)")) {
                throw 'Invalid or duplicate Capture One control entry.'
            }
            if ($control.Capability -ceq 'vulkan') {
                $workerOption = $control.Option -creplace '^standalone-diffusion-', 'camera-diffusion-' -creplace '^optics-(input|output)-color$', '$1-color'
                if ($control.Option -isnot [string] -or !$seen.Contains($workerOption)) {
                    throw "Unknown renderer option for Capture One control $($control.Label)."
                }
                $feature = '`--{0}`' -f $workerOption
            } else {
                if ($control.Capability -isnot [string] -or !$descriptions.ContainsKey($control.Capability) -or
                    ($null -ne $control.Option -and ($control.Capability -cne 'optical-controls' -or $control.Option -cnotmatch '^(custom-[a-z0-9-]+|standalone-diffuse|standalone-lens|manual-optics-color)$'))) {
                    throw "Unknown capability for Capture One control $($control.Label)."
                }
                $feature = $descriptions[$control.Capability]
            }
            $lines.Add(('| {0} | {1} | {2} | {3} |' -f $control.Section, $control.Label, $control.Kind, $feature))
        }
    }
    return ($lines -join "`n") + "`n"
}

function Get-WindowsExecutableArchitecture([string] $Path) {
    $reader = New-Object IO.BinaryReader([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) { return $null }
        $reader.BaseStream.Position = 0x3c
        $header = $reader.ReadUInt32()
        if ($header -lt 64 -or $header -gt $reader.BaseStream.Length - 6) { return $null }
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 0x00004550) { return $null }
        switch ($reader.ReadUInt16()) {
            0x8664 { return 'x64' }
            0x014c { return 'x86' }
            0xaa64 { return 'arm64' }
        }
        return $null
    } finally { $reader.Dispose() }
}

function Get-ReleaseFileRecord([string] $Root, [string] $Relative) {
    $base = [IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    if ([IO.Path]::IsPathRooted($Relative) -or $Relative.Contains(':') -or $Relative -match '(^|[\\/])\.\.([\\/]|$)') {
        throw "Invalid manifest path: $Relative"
    }
    $path = [IO.Path]::GetFullPath((Join-Path $base $Relative))
    if (!$path.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Manifest path escapes its root: $Relative" }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Expected plain manifest file: $Relative" }
    $parent = $file.Directory
    while ($parent -and ![string]::Equals($parent.FullName,$base,[StringComparison]::OrdinalIgnoreCase)) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked manifest directory: $Relative" }
        $parent = $parent.Parent
    }
    return [ordered]@{ path=$Relative.Replace('\','/'); bytes=$file.Length; sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
}

function Get-ReleaseSourceRecords([string] $Root) {
    $paths = @(& git -C $Root -c core.quotepath=false ls-files --cached --others --exclude-standard)
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate source files.' }
    $paths | Sort-Object -Unique | ForEach-Object { Get-ReleaseFileRecord $Root $_ }
}

function Get-ReleaseSourceTreeDigest($Records) {
    $identityText = ($Records | ForEach-Object { $_.path + ':' + $_.sha256 }) -join "`n"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identityText)))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-ReleaseSourceIdentity([string] $Root) {
    $commit = & git -C $Root rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Build provenance requires a Git checkout.' }
    $dirty = [bool](& git -C $Root status --porcelain=v1)
    $digest = Get-ReleaseSourceTreeDigest @(Get-ReleaseSourceRecords $Root)
    return [ordered]@{ commit=$commit.Trim(); dirty=$dirty; treeDigest=$digest }
}

function Test-ReleaseManifest([string] $Root, [string] $Name = 'build-manifest.json') {
    $record = Get-ReleaseFileRecord $Root $Name
    if ($record.bytes -gt 8MB) { throw 'Release manifest is too large.' }
    $manifest = [IO.File]::ReadAllText((Join-Path $Root $Name)) | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1 -or @($manifest.files).Count -eq 0) { throw "Unsupported or empty $Name." }
    $seen = @{}
    foreach ($expected in $manifest.files) {
        if ($expected.path -isnot [string] -or $expected.sha256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Invalid release file record.' }
        $key = $expected.path.Replace('\','/')
        if ($seen.ContainsKey($key)) { throw "Duplicate manifest path: $key" }
        $seen[$key]=$expected
        $actual=Get-ReleaseFileRecord $Root $expected.path
        if ($actual.bytes -ne $expected.bytes -or $actual.sha256 -ne $expected.sha256) { throw "Release file does not match its build: $($expected.path). Extract or rebuild the complete release." }
    }
    if ($Name -eq 'build-manifest.json') {
        if ($manifest.kind -ne 'build' -or $manifest.rendererProtocol -ne 2 -or $manifest.parameterContract -notmatch '^[a-fA-F0-9]{64}$') {
            throw 'The renderer build contract is missing or incompatible.'
        }
        foreach ($required in Get-ReleaseRuntimeFiles) {
            if (!$seen.ContainsKey($required)) { throw "Build manifest omits $required." }
            if ($seen[$required].bytes -le 0) { throw "Build manifest has an empty runtime file: $required." }
        }
        $versions = @($manifest.host.version)
        foreach ($extra in $manifest.additionalHosts) {
            $panelPath = Get-AdditionalPanelPath $extra.version
            if ($extra.version -in $versions -or !$seen.ContainsKey($panelPath) -or $seen[$panelPath].bytes -le 0 -or
                @($extra.files | Where-Object path -eq 'CaptureOne.dll').Count -ne 1) {
                throw 'The additional Capture One build is missing its distinct panel or host fingerprint.'
            }
            $versions += $extra.version
        }
    }
    return $manifest
}

function Confirm-ReleaseContractSummary([object[]] $Results) {
    $required=@('RendererContracts','StateContracts','ViewerContracts','runner-environment','manifest','launch-status','launcher-catalogs',
        'reference-selection','catalog-backup','installer','renderer-smoke')
    $observed=@{}
    foreach ($result in $Results) {
        if ($result.name -isnot [string] -or [string]::IsNullOrWhiteSpace($result.name) -or $observed.ContainsKey($result.name)) {
            throw 'The release validation summary contains an invalid or duplicate result.'
        }
        $observed[$result.name]=$result
        if ($result.status -eq 'failed' -or ($null -ne $result.exitCode -and $result.exitCode -ne 0)) {
            throw "The release contract failed: $($result.name)."
        }
    }
    foreach ($name in $required) {
        $result=$observed[$name]
        if ($null -eq $result -or $result.status -eq 'not-run' -or
            ($result.exitCode -isnot [int] -and $result.exitCode -isnot [long]) -or $result.exitCode -ne 0) {
            throw "Successful contract results are required for release packaging: $name."
        }
    }
    if ($observed['capture-one-integration'].status -cne 'not-run') {
        throw 'Release contract results must identify licensed Capture One validation as a separate test.'
    }
    return $required.Count
}

function Write-ReleaseBuildManifest([string] $Root, $SourceIdentity, [string] $CaptureOneDirectory, [string] $SmokeStatus, [string] $PythonPath, [string] $VulkanSdkPath, [string] $AdditionalCaptureOneDirectory) {
    $profiles = @(Get-CaptureOneHostProfiles $Root)
    $primary = Get-PanelHostRecord $CaptureOneDirectory $profiles
    $additional = @()
    $files = @(Get-ReleaseRuntimeFiles) + 'LauncherCatalogs.ps1','LauncherCatalogs.xaml'
    if ($AdditionalCaptureOneDirectory) {
        $extra = Get-PanelHostRecord $AdditionalCaptureOneDirectory $profiles
        if ($extra.version -eq $primary.version) { throw 'Select two different Capture One builds.' }
        $additional += $extra
        $files += Get-AdditionalPanelPath $extra.version
    }
    $manifest = [ordered]@{
        schemaVersion=1; kind='build'; createdUtc=[DateTime]::UtcNow.ToString('o'); source=$SourceIdentity
        rendererProtocol=2
        parameterContract=(Get-FileHash -LiteralPath (Join-Path $Root 'upstream-ofx/src/SpektraParameters.h') -Algorithm SHA256).Hash.ToLowerInvariant()
        host=$primary; additionalHosts=$additional
        tools=[ordered]@{ dotnet=(& dotnet --version); cmake=((& cmake --version | Select-Object -First 1)); python=(& $PythonPath --version); vulkanSdk=$VulkanSdkPath }
        validation=[ordered]@{ rendererSmoke=$SmokeStatus; panelBuild='passed' }
        files=@($files | ForEach-Object { Get-ReleaseFileRecord $Root $_ })
    }
    $destination = Join-Path $Root 'build-manifest.json'
    $temporary = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary,($manifest | ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
    try { Move-Item -LiteralPath $temporary -Destination $destination -Force }
    finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
    [void](Test-ReleaseManifest $Root)
    Write-Output $destination
}
