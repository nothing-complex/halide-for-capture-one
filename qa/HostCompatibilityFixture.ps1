function Get-CaptureOneCompatibilityCandidate([string] $ExecutablePath) {
    $exe = Get-Item -LiteralPath $ExecutablePath -Force
    if ($exe.PSIsContainer -or $exe.Name -cne 'CaptureOne.exe' -or
        (($exe.Attributes -bor $exe.Directory.Attributes) -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Pass the genuine CaptureOne.exe in an ordinary candidate application directory.'
    }

    # These QA identities come from exact signed installers. The production host
    # manifest stays independent of this compatibility fixture.
    $version = $exe.VersionInfo.FileVersion
    switch -CaseSensitive ($version) {
        '16.7.8.3529' {
            $target = 'net8.0-windows'
            $exeHash = 'D0A1257A2BC0F94FCF18066AD16FAD25EC607323052CE620389B3B7D57D65E91'
            $assemblyHash = '805CBE9C9B5884DB5F61B9DDFE6E7F83441DE54B321972BA88672BD1EF90EADA'
        }
        '16.9.1.3943' {
            $target = 'net10.0-windows'
            $exeHash = '992357053A56B55BB6D6541F904E083ADAAC4D881F0B3E123F60367BA8499181'
            $assemblyHash = '981E80CB024883B6D6AE9308A2BCF86AC0B0DC282FA026E9D878F9234C8179A9'
        }
        default { throw 'The compatibility fixture requires exact Windows Capture One 16.7.8.3529 or 16.9.1.3943.' }
    }
    if ((Get-FileHash -LiteralPath $exe.FullName).Hash -cne $exeHash) {
        throw "The candidate Capture One executable does not match the verified $version installer."
    }
    $assembly = Get-Item -LiteralPath (Join-Path $exe.DirectoryName 'CaptureOne.dll') -Force
    if ($assembly.PSIsContainer -or ($assembly.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $assembly.FullName).Hash -cne $assemblyHash) {
        throw 'The candidate Capture One assembly does not match the verified installer.'
    }
    [pscustomobject]@{
        Version = $version
        Directory = $exe.DirectoryName
        ExecutablePath = $exe.FullName
        ExecutableSha256 = $exeHash
        AssemblyPath = $assembly.FullName
        AssemblySha256 = $assemblyHash
        TargetFramework = $target
        RecipeFolder = 'Recipes165'
        WorkspaceFolder = 'Workspaces130'
    }
}

function Read-HostCompatibilityFixture([string] $Directory, [string] $ExecutablePath) {
    $candidate = Get-CaptureOneCompatibilityCandidate $ExecutablePath
    $root = Get-Item -LiteralPath $Directory -Force
    if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Pass the ordinary directory emitted by Build-HostCompatibilityFixture.ps1.'
    }
    $receipt = Get-Content -Raw -LiteralPath (Join-Path $root.FullName 'host-compatibility-fixture.json') | ConvertFrom-Json
    $panel = Get-Item -LiteralPath (Join-Path $root.FullName 'NativePanel.dll') -Force
    $schemaMatches = ($receipt.SchemaVersion -eq 1 -and $candidate.Version -ceq '16.7.8.3529') -or
        ($receipt.SchemaVersion -eq 2 -and $receipt.TargetFramework -ceq $candidate.TargetFramework)
    if (!$schemaMatches -or $receipt.Status -cne 'built-for-licensed-qa' -or
        $receipt.HostVersion -cne $candidate.Version -or $receipt.Architecture -cne 'x64' -or
        $receipt.ExecutableSha256 -cne $candidate.ExecutableSha256 -or $receipt.AssemblySha256 -cne $candidate.AssemblySha256 -or
        $panel.PSIsContainer -or ($panel.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $panel.FullName).Hash -cne $receipt.PanelSha256) {
        throw 'The QA panel or candidate identity does not match its build receipt.'
    }
    [pscustomobject]@{Panel=$panel; Candidate=$candidate}
}
