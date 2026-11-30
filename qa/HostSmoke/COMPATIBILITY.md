# Capture One compatibility QA

The source fixture targets Windows x64 Capture One **16.7.8.3529** and **16.9.1.3943**. It builds a separate panel gated to the candidate’s exact version and assembly fingerprint. The builder and runner also verify the executable fingerprint. The production launcher and package use the production host manifest. Viewer and export results come from a running, licensed copy.

## Inspect a new reference build

For candidate builds offering **Include Masks as Alpha Channels**, compare a 16-bit PSD or PSB recipe with that setting enabled and disabled. The current Spektrafilm path requires approval for a single-recipe omission and names the affected recipe in a multi-recipe batch. Check that a TIFF recipe works when the Photoshop option was previously enabled. Capture One adds these channels to Photoshop formats. [Capture One mask channel export](https://support.captureone.com/hc/en-us/articles/32398712990237-Export-masks-from-Capture-One-to-Photoshop)

Use the application directory from an official installer or installation. The metadata check reads the DLL without launching Capture One. It reports the assembly fingerprint, the referenced .NET runtime and the document, Viewer and Export modal signatures. Compare the result with the current release reference before choosing a panel target framework or changing the adapter. A resolved signature still needs the licensed checks below. [Capture One downloads](https://support.captureone.com/hc/en-us/articles/360002470258-Download-install-and-update-Capture-One)

```powershell
$references = 'D:\QA\Extracted Capture One application'
Get-AuthenticodeSignature -LiteralPath (Join-Path $references 'CaptureOne.dll')
dotnet run --project qa/HostReferenceCheck/HostReferenceCheck.csproj -c Release -- --inspect-host $references
```

## Compile against the Windows 16.9.1 references

The official Windows updater lists build **16.9.1.3943**. Extract its application files from the verified Capture One A/S installer and verify both `CaptureOne.exe` and `CaptureOne.dll` with Authenticode. The current reference receipt identifies `CaptureOne.dll` at SHA-256 `981E80CB024883B6D6AE9308A2BCF86AC0B0DC282FA026E9D878F9234C8179A9`. The native application configuration and managed reference both require .NET 10. [Capture One 16.9.1 release notes](https://support.captureone.com/hc/en-us/articles/40617282859677-Capture-One-16-9-1-release-notes) · [Windows updater feed](https://www.captureone.com/update/capture-one-win.xml) · [Microsoft .NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

```powershell
$references = 'D:\QA\Extracted Capture One 16.9.1 application'
$dotnet10 = 'D:\QA\dotnet10\dotnet.exe'
& $dotnet10 build NativePanel/NativePanel.csproj -c Release `
    -p:CaptureOneTargetFramework=net10.0-windows "-p:CaptureOneDirectory=$references" `
    --artifacts-path '.test-results\build-16.9.1'
```

The two compiled panels share 850 native references. The 16.9.1 panel binds a different `INamingManager.RetrieveName` overload and `InspectorToolHeaderViewModel` constructor, which require the separate build output. The reference build emits one MSBuild warning about the host’s version of `System.Runtime.Serialization.Formatters`. The emitted panel contains no dependency on it. Test the real Viewer, both native Export routes, the Windows Source Filename token, settings reuse and restart on a licensed 16.9.1 installation with a disposable upgraded catalog before admission.

## Run the first licensed 16.9.1 checks

Use a licensed 16.9.1 installation with its own Windows QA profile, a disposable catalog upgraded in that version and the existing `16.9.1.3943\user.config`. The runner checks the full host fingerprint and backs up that preferences file before launch. Candidate recipe and workspace backups use `Recipes165` and `Workspaces130`. Both locations can be shared with other versions in the same account.

Build the renderer and test hook as in the 16.7.8 instructions below. Set `$exe`, `$donor`, `$nativeSettings` and `$trial` to this candidate's paths, and `$dotnet10` to the .NET 10 SDK executable. In the 16.9.1 donor, import a private copy of a RAW, rename that copy in Capture One and leave it selected. Use simple names such as `Imported-042.DNG` and `Renamed-042.DNG` so Source Filename and Image Name have distinct expected stems. The fixture checks the recorded name before export and leaves the original media alone. [Capture One naming tokens](https://support.captureone.com/hc/en-us/articles/360002578618-Tokens-and-their-definitions)

Start with the Viewer tools and one native multi-recipe Export run. The two recipes use 1,024 and 896 pixels on the long edge and write six images total. On a host with Source Filename, the first recipe pairs it with the native counter and the second uses Image Name with the same counter. Both effects commands must agree with an unmodified native export on filenames, dimensions, profiles and counter advancement. The smoke check also verifies 16-bit output and measures the changed RGB samples.

```powershell
.\qa\Build-HostCompatibilityFixture.ps1 -CaptureOnePath $exe -OutputDirectory "$trial\build" -DotnetPath $dotnet10
$hostArgs = @{
    CaptureOnePath = $exe
    HostCompatibilityFixtureDirectory = "$trial\build\panel"
    SourceCatalog = $donor
    NativeSettingsConfig = $nativeSettings
}

.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeViewerTools -ResultsDirectory "$trial\viewer-tools"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeMultiRecipeSmoke -ResultsDirectory "$trial\native-recipes"
```

The reference-only run verified the candidate-only manifest and confirmed that the runner stops before launch when the fixture is missing or the preferences come from 16.4.6. The licensed checks below still apply, including real Viewer paint and the native Export naming and recipe checks.

## Run licensed 16.7.8 checks

Use a machine already running the licensed candidate. Close Capture One before starting the suite. Use a disposable catalog with externally referenced DNG, CR3, RAF and NEF files. Upgrade that disposable donor in 16.7.8 first if needed, then close it cleanly. The runner copies the closed donor for each case and backs up its version-specific native settings before launching. Capture One documents how older catalogs are upgraded and which files are shared across side-by-side installations. [Catalog compatibility](https://support.captureone.com/hc/en-us/articles/36002887363741-Capture-One-16-7-8-release-notes) · [Side-by-side installations](https://support.captureone.com/hc/en-us/articles/360004180998-Can-I-run-two-Capture-One-versions-on-the-same-computer)

From the source root, build the renderer and the QA hook. Use the path to the installed candidate executable and its existing per-version `user.config`. The candidate build checks the vendor signatures. Set `$trial` to a new output directory.

```powershell
$exe = 'C:\Program Files\Capture One\Capture One\CaptureOne.exe'
$donor = 'D:\QA\Disposable four-RAW 16.7 catalog\Fixture.cocatalogdb'
$nativeSettings = 'C:\Users\YourName\AppData\Local\Capture_One\<application-profile>\16.7.8.3529\user.config'
$trial = '.test-results\candidate-16.7.8'

.\Build-Windows.ps1
dotnet build qa/HostSmoke/HostSmoke.csproj -c Release
.\qa\Build-HostCompatibilityFixture.ps1 -CaptureOnePath $exe -OutputDirectory "$trial\build"

$hostArgs = @{
    CaptureOnePath = $exe
    HostCompatibilityFixtureDirectory = "$trial\build\panel"
    SourceCatalog = $donor
    NativeSettingsConfig = $nativeSettings
}

.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -ViewerStress -ResultsDirectory "$trial\viewer"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -ColorMatrix -ResultsDirectory "$trial\source-colour"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeEffectExportMatrix -ResultsDirectory "$trial\native-export"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeEffectOutputProfiles -ResultsDirectory "$trial\recipe-profiles"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeEffectInputSharpening -ResultsDirectory "$trial\recipe-sharpening"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -NativeEffectFolders -ResultsDirectory "$trial\recipe-paths"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -FloatingWorkspaceLayout -ResultsDirectory "$trial\floating"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -DurableSliderEdits -ResultsDirectory "$trial\durability"
.\qa\HostSmoke\Run-HostSmoke.ps1 @hostArgs -ResultsDirectory "$trial\attach-undo-detach"
```

Capture One 16.7.8 uses `Recipes165`, `Workspaces130` and version-scoped stability markers. The runner verifies the recipe files after each recipe fixture and the source catalog at the end of each successful run. Record the exact host and candidate receipt, the first and restart outcomes, and independently reopened 16-bit TIFF and PNG results with their embedded ICCs. For each native Export command, record whether the dialog completes once and whether a disabled look delegates to Capture One. Move the Developer Exhaustion and Camera Diffusion controls and record whether Viewer updates continue and settings stay within their expected ranges. Exercise a native C2PA-enabled recipe separately and record its disclosed delivery behavior. Attach the check results in the audit PR with screenshots or pixel reports where useful. [Contributor PR](https://github.com/nothing-complex/spektrafilm-for-capture-one/pull/2)

For the Content Credentials case, use a disposable supported TIFF recipe and select an image with an enabled film look. Turn on **Include Content Credentials** and exercise both native commands. The warning should name the recipe, and no Spektrafilm job, output folder, file or counter change should appear. Test one other unsigned recipe enabled alongside the signed recipe to confirm the group stops before delivery. Turn off the signing switch and verify a 16-bit film export. With Spektrafilm disabled on every selected image, verify the confirmation delegates to Capture One. An actual signed control file requires a Capture One license with Content Credentials and the native account connection. [Capture One Content Credentials](https://support.captureone.com/hc/en-us/articles/21230910200477-Content-Credentials-All-in-One-Studio)

The reference-only result and any rejected, skipped or unrun runtime cases belong in the audit separately. Admission to the production host manifest requires the observed Viewer, native Export, color, Undo, floating, persistence, fallback and teardown results on the exact licensed build.
