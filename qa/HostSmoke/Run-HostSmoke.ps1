[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $SourceCatalog,
    [string] $CaptureOnePath='C:\Program Files\Capture One\Capture One\CaptureOne.exe',
    [string] $HostCompatibilityFixtureDirectory,
    [string] $TestHookPath=(Join-Path $PSScriptRoot 'bin\Release\net8.0-windows\HostSmoke.dll'),
    [string] $PackagedRuntime,
    [string] $UpgradeFromPackage,
    [Alias('ProofingSettingsConfig')][string] $NativeSettingsConfig,
    [string] $SavedLooksBackup,
    [switch] $SavedLooksFromUpdatedCatalog,
    [switch] $DiscoverSavedLooks,
    [ValidateRange(-6,6)][double] $LatestLocalLookExposure,
    [switch] $CatalogIsolation,
    [switch] $NativeLookClipboard,
    [switch] $NativeQuickLook,
    [switch] $NativeIndependentOptics,
    [string] $RadialOpticsSource,
    [switch] $NativeAdjustmentClipboardModel,
    [switch] $ConcurrentCatalogs,
    [switch] $ApprovedConcurrentCatalogs,
    [switch] $ViewerInactiveRetention,
    [switch] $SessionIsolation,
    [switch] $NativeSessionRestore,
    [switch] $ViewerLayouts,
    [switch] $FloatingWorkspaceLayout,
    [switch] $NativeToolHeader,
    [switch] $NativeWorkspaceSwitch,
    [switch] $NativeWorkspaceOrder,
    [switch] $NativeTabRemoval,
    [ValidateRange(0,200)][int] $ViewerChurn=0,
    [ValidateSet('1200','2048','4096','native')][string] $ViewerChurnResolution='2048',
    [ValidateRange(0,600)][int] $ViewerTelemetrySeconds=0,
    [ValidateRange(0,200)][int] $NativeLifetimeCycles=0,
    [switch] $ViewerNativeBaseline,
    [switch] $DurableSliderEdits,
    [switch] $JournalLookSaves,
    [switch] $LooseLookSaves,
    [switch] $ViewerDuringDurableEdits,
    [switch] $NativeSliderInteraction,
    [switch] $NativeGrainRecovery,
    [switch] $NativeOpticalAvailability,
    [switch] $NativeLookBatch,
    [switch] $NativeLookBatchCrash,
    [switch] $NativeBatchExport,
    [switch] $NativeBatchRecipeSnapshot,
    [switch] $NativeBatchExportCrash,
    [switch] $NativeNumberedBatchCrash,
    [switch] $NativeVariantLineage,
    [switch] $NativeSupportDiagnostics,
    [switch] $NativeExportReconnect,
    [switch] $NativeLookSession,
    [string] $NativeLookParityDirectory,
    [switch] $RecordNativeLookSources,
    [string] $MetadataFixtureRoot,
    [switch] $SkipRestart,
    [switch] $CheckOrdinaryLaunch,
    [switch] $OrdinaryLaunchOnly,
    [switch] $NativeLauncherBusyGuard,
    [ValidateSet('Normal','Minimized')][string] $LaunchWindowStyle='Normal',
    [switch] $ShowTool,
    [switch] $ColorMatrix,
    [switch] $NativeInputProfileAvailability,
    [switch] $NativeSourceMutations,
    [string] $ViewerCropProfile,
    [switch] $ViewerStress,
    [switch] $NativeViewerTools,
    [switch] $NativeProofingProfiles,
    [switch] $ViewerCacheAllowance,
    [switch] $NativePrintCacheSources,
    [switch] $PanelInventory,
    [switch] $NativeEffectExport,
    [switch] $NativeExportSelection,
    [switch] $NativeEffectExportMatrix,
    [switch] $NativeEffectGrain,
    [switch] $NativeEffectCompression,
    [switch] $NativeEffectOutputProfiles,
    [switch] $NativeEffectFolders,
    [switch] $NativeEffectRecipeRestart,
    [switch] $NativeEffectRecipeDestination,
    [switch] $NativeCrossRecipeTokens,
    [switch] $NativeWideOpticsExport,
    [switch] $NativeWideOpticsLarge,
    [switch] $NativeMultiRecipeExport,
    [switch] $NativeMultiRecipeSmoke,
    [switch] $NativeMultiRecipeSharedTokens,
    [switch] $NativeRecipePreparationStop,
    [switch] $NativeMultiRecipeCrash,
    [switch] $NativeBatchOverwriteCrash,
    [switch] $NativeMixedRecipeCollisions,
    [switch] $NativeEffectInputSharpening,
    [switch] $NativeEffectWatermark,
    [switch] $NativeEffectPanelModes,
    [switch] $NativeEffectSourceRevision,
    [switch] $NativeEffectMaskedSource,
    [switch] $NativeEffectProfileSidecars,
    [switch] $NativeEffectClone,
    [ValidateSet('DevelopingSource','RenderingFilm','Encoding','Published','PublishedNumbered','RecoveredCounter','GpuQueue')][string] $NativeExportInterruption,
    [switch] $OriginalAvailabilityProbe,
    [switch] $NativeOriginalReplacement,
    [switch] $NativeDeliveryProfileApproval,
    [switch] $NativeRetrySourceApproval,
    [switch] $NativeDevelopmentDeadline,
    [string] $DevelopmentLeaseFixtureDirectory,
    [string] $DeviceLossFixtureDirectory,
    [string] $CalibrationChart,
    [string] $NativeAlphaFixture,
    [switch] $CalibratedViewerAnalysis,
    [string] $ResultsDirectory
)
$ErrorActionPreference='Stop'
if ($RadialOpticsSource -and (!$NativeIndependentOptics -or [IO.Path]::GetFileName($RadialOpticsSource) -ne $RadialOpticsSource)) {
    throw 'For the radial comparison supply -NativeIndependentOptics and a fixture filename.'
}
if ($NativeQuickLook -or $NativeIndependentOptics) {
    $allowed=@('NativeQuickLook','NativeIndependentOptics','RadialOpticsSource','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle','PackagedRuntime','HostCompatibilityFixtureDirectory')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The quick-look fixture needs its own disposable catalog and a verified preferences backup.'
    }
    $ShowTool=$true
}
if ($NativeLookClipboard) {
    $allowed=@('NativeLookClipboard','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The copied-settings fixture needs two disposable catalogs and a verified preferences backup.'
    }
    $CatalogIsolation=$true
    $ShowTool=$true
}
if ($NativeAdjustmentClipboardModel) {
    $allowed=@('NativeAdjustmentClipboardModel','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The native clipboard model probe needs a disposable catalog and verified preferences backup.'
    }
    $SkipRestart=$true
}
if ($CalibratedViewerAnalysis) {
    $allowed=@('CalibratedViewerAnalysis','CalibrationChart','SourceCatalog','CaptureOnePath','HostCompatibilityFixtureDirectory','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$CalibrationChart -or !$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Calibrated Viewer analysis requires its own copied chart, test catalog and native settings backup.'
    }
}
if ($NativeAlphaFixture) {
    $allowed=@('NativeAlphaFixture','SourceCatalog','CaptureOnePath','HostCompatibilityFixtureDirectory','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Native alpha verification requires an isolated catalog and a verified preferences backup.'
    }
    $alphaRoot=Get-Item -LiteralPath $NativeAlphaFixture -Force
    if (!$alphaRoot.PSIsContainer -or ($alphaRoot.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Use an ordinary directory from make-alpha-chart.py.'
    }
    $alphaInputs=@(foreach ($name in 'Alpha16.tif','Alpha16.png','reference.json') {
        $asset=Get-Item -LiteralPath (Join-Path $alphaRoot.FullName $name) -Force
        if ($asset.PSIsContainer -or ($asset.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $asset.Length -lt 1 -or $asset.Length -gt 1MB) { throw "Invalid native alpha fixture file: $name" }
        $asset
    })
    $SkipRestart=$true
    $ShowTool=$true
}
if ($NativeProofingProfiles) {
    $allowed=@('NativeProofingProfiles','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The named proof profiles fixture requires its own disposable catalog and verified preferences backup.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($NativePrintCacheSources) {
    $allowed = @('NativePrintCacheSources','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Use a disposable catalog and the verified native preferences backup for the print-slider measurement.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($NativeViewerTools) {
    $allowed=@('NativeViewerTools','SourceCatalog','CaptureOnePath','HostCompatibilityFixtureDirectory','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle','SkipRestart')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The native Viewer tools fixture requires an isolated catalog and a verified preferences backup.'
    }
}
if ($NativeLauncherBusyGuard) { $OrdinaryLaunchOnly=$true }
if ($OrdinaryLaunchOnly) {
    $allowed=@('OrdinaryLaunchOnly','NativeLauncherBusyGuard','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'An ordinary-only launch needs a disposable catalog and verified preferences backup, without other fixture modes.'
    }
}
if ($NativeLookBatchCrash) { $NativeLookBatch=$true }
if ($NativeLookParityDirectory) {
    $allowed=@('NativeLookParityDirectory','SourceCatalog','NativeSettingsConfig','CaptureOnePath',
        'ResultsDirectory','LaunchWindowStyle','PackagedRuntime','RecordNativeLookSources')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Native look parity needs its own copied catalog and verified preferences backup.'
    }
    $NativeLookParityDirectory=(Resolve-Path -LiteralPath $NativeLookParityDirectory).ProviderPath
    foreach($mode in 'print','scan','scan-inverted') {
        $look=Get-Item -LiteralPath (Join-Path $NativeLookParityDirectory "renderer-look-$mode.json")
        if ($look.PSIsContainer -or ($look.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Pass regular serialized look specimens from the baseline optical fixture.'
        }
    }
    $SkipRestart=$true
    $ShowTool=$true
} elseif ($RecordNativeLookSources) {
    throw 'Recording developed sources requires the native look parity fixture.'
}
if ($NativeLookSession) {
    $allowed=@('NativeLookSession','SourceCatalog','NativeSettingsConfig','CaptureOnePath','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Native look-session verification needs its own copied catalog and verified preferences backup.'
    }
    $ShowTool=$true
}
if ($NativeExportSelection) {
    if (!$NativeSettingsConfig -or $PackagedRuntime -or $UpgradeFromPackage -or $NativeBatchExport -or
        $NativeEffectExport -or $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or $ColorMatrix) {
        throw 'Native Export selection verification needs a copied catalog and a verified preferences backup.'
    }
    $SkipRestart=$true
}
if ($NativeSliderInteraction -or $NativeOpticalAvailability -or $ViewerCacheAllowance) {
    if (!$NativeSettingsConfig -or ($PackagedRuntime -and !$NativeOpticalAvailability) -or $UpgradeFromPackage -or
        $NativeEffectExport -or $NativeBatchExport -or $CatalogIsolation) {
        throw 'Native control and Viewer cache checks need a copied catalog and verified preferences backup.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($NativeGrainRecovery) {
    $allowed = @('NativeGrainRecovery','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle','HostCompatibilityFixtureDirectory')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Native grain recovery needs its own disposable launch and restart with a verified preferences backup.'
    }
    $ShowTool = $true
}
if ($NativeNumberedBatchCrash) {
    if ($NativeBatchExportCrash -or $MetadataFixtureRoot) {
        throw 'The numbered recovery fixture uses one custom recipe root and its own host phases.'
    }
    $NativeBatchExportCrash=$true
}
if ($NativeBatchExportCrash) {
    if ($SkipRestart) { throw 'Batch recovery needs a second host process.' }
    $NativeBatchExport=$true
}
if ($NativeBatchRecipeSnapshot) {
    if ($NativeBatchExport -or $NativeBatchExportCrash) { throw 'Run the recipe snapshot separately from other batch fixtures.' }
    $NativeBatchExport=$true
}
if ($NativeBatchExport) {
    if (!$NativeSettingsConfig -or $NativeLookBatch -or $NativeVariantLineage -or $NativeEffectExport -or $NativeExportInterruption -or
        $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or $PackagedRuntime -or $UpgradeFromPackage) {
        throw 'Native batch export needs its own copied four-RAW catalog and verified preferences backup.'
    }
    if (!$NativeBatchExportCrash) { $SkipRestart=$true }
}
if ($NativeExportReconnect) {
    $allowed=@('NativeExportReconnect','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Native Export reconnect verification needs its own copied catalog and native preferences backup.'
    }
    $NativeSupportDiagnostics=$true
}
if ($NativeSupportDiagnostics) {
    if (!$NativeSettingsConfig -or $PackagedRuntime -or $UpgradeFromPackage -or $CatalogIsolation -or $ConcurrentCatalogs -or
        $NativeLookBatch -or $NativeVariantLineage -or $ViewerLayouts -or $ColorMatrix -or $ViewerStress -or $NativeEffectExport) {
        throw 'Native support diagnostics need their own disposable launch with a verified preferences backup.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($NativeVariantLineage -and (!$NativeSettingsConfig -or $SkipRestart -or $PackagedRuntime -or $UpgradeFromPackage -or
    $CatalogIsolation -or $ConcurrentCatalogs -or $DurableSliderEdits -or $NativeLookBatch -or $ViewerChurn -or
    $ViewerLayouts -or $ColorMatrix -or $NativeEffectExport -or $CheckOrdinaryLaunch)) {
    throw 'Native variant lineage needs its own disposable launch and restart with a verified preferences backup.'
}
if ($NativeLookBatch -and (!$NativeSettingsConfig -or $SkipRestart -or $PackagedRuntime -or $UpgradeFromPackage -or
    $CatalogIsolation -or $ConcurrentCatalogs -or $DurableSliderEdits -or $ViewerLayouts -or $ViewerChurn -or
    $ColorMatrix -or $NativeEffectExport -or $CheckOrdinaryLaunch)) {
    throw 'Native batch copy needs its own disposable launch and restart with a verified preferences backup.'
}
if ($SavedLooksFromUpdatedCatalog -and !$SavedLooksBackup) { throw 'An updated catalog fixture needs its saved-look backup.' }
if ($DiscoverSavedLooks -and (!$SavedLooksBackup -or $PackagedRuntime)) {
    throw 'Discovered saved looks use a source fixture and a verified catalog backup.'
}
if ($PSBoundParameters.ContainsKey('LatestLocalLookExposure') -and !$DiscoverSavedLooks) {
    throw 'The latest local look fixture needs discovery and a verified catalog backup.'
}
if ($SavedLooksBackup -and (!$NativeSettingsConfig -or $UpgradeFromPackage -or $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation)) {
    throw 'Moved-catalog look verification requires a single disposable catalog and a native preferences backup.'
}
if ($NativeEffectClone) { $NativeEffectGrain=$true; $SkipRestart=$true }
if ($NativeBatchOverwriteCrash) { $NativeMultiRecipeCrash=$true }
$focusedMultiRecipe=@($NativeMultiRecipeSmoke,$NativeMultiRecipeSharedTokens,$NativeRecipePreparationStop) | Where-Object { $_ }
if ($focusedMultiRecipe) {
    if ($NativeMultiRecipeExport -or $NativeMultiRecipeCrash -or $NativeMixedRecipeCollisions -or @($focusedMultiRecipe).Count -gt 1) {
        throw 'Run focused, full, recovery and collision multi-recipe fixtures separately.'
    }
    $NativeMultiRecipeExport=$true
}
if ($NativeMixedRecipeCollisions) {
    if ($NativeMultiRecipeCrash) { throw 'Run the mixed collision and crash fixtures separately.' }
    $NativeMultiRecipeExport=$true
}
if ($NativeMultiRecipeCrash) {
    if ($SkipRestart) { throw 'Multi-recipe recovery needs a second host process.' }
    $NativeMultiRecipeExport=$true
}
if (($NativeWideOpticsExport -or $NativeWideOpticsLarge) -and
    ($NativeCrossRecipeTokens -or $NativeEffectRecipeDestination -or ($NativeWideOpticsExport -and $NativeWideOpticsLarge))) {
    throw 'Run each wide optics or recipe naming fixture in its own launch.'
}
if ($NativeCrossRecipeTokens -or $NativeWideOpticsExport -or $NativeWideOpticsLarge) { $NativeEffectRecipeDestination=$true }
$isolatedEffects=@($NativeEffectCompression,$NativeEffectOutputProfiles,$NativeEffectFolders,$NativeEffectPanelModes,$NativeEffectSourceRevision,$NativeEffectMaskedSource,$NativeEffectProfileSidecars,$NativeEffectRecipeRestart,$NativeEffectRecipeDestination,$NativeMultiRecipeExport,$NativeEffectInputSharpening,$NativeEffectWatermark) | Where-Object { $_ }
if ($NativeEffectRecipeRestart -and $SkipRestart) { throw 'The native recipe persistence fixture requires both launches.' }
if ($NativeEffectRecipeDestination -or ($NativeMultiRecipeExport -and !$NativeMultiRecipeCrash)) { $SkipRestart=$true }
if ($isolatedEffects -and (!$NativeSettingsConfig -or $NativeEffectGrain -or $NativeEffectExportMatrix -or
    $UpgradeFromPackage -or @($isolatedEffects).Count -ne 1)) {
    throw 'A native recipe or workspace fixture needs its own selected recipe and a verified preferences backup.'
}
if ($NativeEffectGrain -and $NativeEffectExportMatrix) {
    throw 'The native grain comparison uses one RAW in its own effects Export fixture.'
}
if ($NativeEffectExportMatrix -or $NativeEffectGrain -or $isolatedEffects) { $NativeEffectExport=$true }
if ($NativeToolHeader) {
    $allowed=@('NativeToolHeader','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle','PackagedRuntime','HostCompatibilityFixtureDirectory')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'The inspector header fixture needs its own disposable catalog and verified preferences backup.'
    }
    $ShowTool=$true
    $SkipRestart=$true
}
if (($FloatingWorkspaceLayout -or $NativeWorkspaceSwitch) -and (!$NativeSettingsConfig -or $SkipRestart -or $UpgradeFromPackage -or $ViewerLayouts -or
    ($FloatingWorkspaceLayout -and $NativeWorkspaceSwitch) -or
    $NativeEffectExport -or $NativeExportInterruption -or $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or
    $ViewerChurn -or $ViewerTelemetrySeconds -or $NativeLifetimeCycles -or $ViewerStress -or $PanelInventory -or
    $SavedLooksBackup -or $DurableSliderEdits -or $MetadataFixtureRoot -or $CalibrationChart -or $ColorMatrix -or
    $NativeSourceMutations -or $OriginalAvailabilityProbe -or $NativeDevelopmentDeadline -or
    $DevelopmentLeaseFixtureDirectory -or $DeviceLossFixtureDirectory)) {
    throw 'Workspace verification requires a separate disposable catalog and native preferences backup.'
}
if ($NativeWorkspaceSwitch) { $SkipRestart=$true }
if ($NativeWorkspaceOrder) {
    if (!$NativeSettingsConfig -or $NativeWorkspaceSwitch -or $FloatingWorkspaceLayout -or $SkipRestart -or
        $UpgradeFromPackage -or $NativeEffectExport -or $CatalogIsolation -or $ConcurrentCatalogs -or $CalibrationChart) {
        throw 'Native workspace order needs its own disposable launch and restart with verified workspace backups.'
    }
    $CheckOrdinaryLaunch=$true
}
if ($NativeTabRemoval -and (!$NativeSettingsConfig -or $NativeWorkspaceSwitch -or $NativeWorkspaceOrder -or $FloatingWorkspaceLayout -or
    $ShowTool -or $CheckOrdinaryLaunch -or $UpgradeFromPackage -or $NativeEffectExport -or
    $CatalogIsolation -or $ConcurrentCatalogs -or $CalibrationChart)) {
    throw 'Native tab removal needs separate disposable launches with verified settings and workspace backups.'
}
if ($NativeExportInterruption -and (!$NativeSettingsConfig -or $SkipRestart -or $NativeEffectExport -or $ColorMatrix -or
    $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or $ViewerLayouts -or $ViewerChurn -or
    $ViewerTelemetrySeconds -or $NativeLifetimeCycles -or $DurableSliderEdits -or $MetadataFixtureRoot -or
    $ViewerStress -or $PanelInventory -or $CheckOrdinaryLaunch -or $CalibrationChart -or $UpgradeFromPackage -or
    $NativeDevelopmentDeadline -or $DevelopmentLeaseFixtureDirectory -or $DeviceLossFixtureDirectory)) {
    throw 'The abrupt export interruption fixture requires its own disposable first launch, restart and native preferences backup.'
}
if ($ViewerTelemetrySeconds) {
    if ($ViewerTelemetrySeconds -lt 20 -or !$NativeSettingsConfig -or $UpgradeFromPackage -or $CatalogIsolation -or
        $ConcurrentCatalogs -or $SessionIsolation -or $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or
        $MetadataFixtureRoot -or $CheckOrdinaryLaunch -or $ColorMatrix -or $NativeSourceMutations -or $ViewerStress -or
        $PanelInventory -or $NativeEffectExport -or $OriginalAvailabilityProbe -or $NativeDevelopmentDeadline -or
        $DevelopmentLeaseFixtureDirectory -or $DeviceLossFixtureDirectory -or $CalibrationChart) {
        throw 'The Viewer telemetry fixture requires a separate disposable launch of at least 20 seconds and a native preferences backup.'
    }
    $SkipRestart=$true
}
if ($NativeLifetimeCycles) {
    if (!$NativeSettingsConfig -or $UpgradeFromPackage -or $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or
        $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or $CheckOrdinaryLaunch -or
        $ColorMatrix -or $NativeSourceMutations -or $ViewerStress -or $PanelInventory -or $NativeEffectExport -or
        $OriginalAvailabilityProbe -or $NativeDevelopmentDeadline -or $DevelopmentLeaseFixtureDirectory -or
        $DeviceLossFixtureDirectory -or $CalibrationChart) {
        throw 'The native tool lifetime fixture requires its own disposable launch and native preferences backup.'
    }
    $SkipRestart=$true
}
if ($DevelopmentLeaseFixtureDirectory) {
    if (!$NativeSettingsConfig -or $PackagedRuntime -or $UpgradeFromPackage -or $NativeDevelopmentDeadline -or
        $DeviceLossFixtureDirectory -or $NativeEffectExport -or $ColorMatrix -or $NativeSourceMutations -or $CatalogIsolation -or
        $SessionIsolation -or $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or
        $ViewerStress -or $PanelInventory -or $CheckOrdinaryLaunch -or $CalibrationChart) {
        throw 'The development lease fixture requires its own disposable launch and native preferences backup.'
    }
    $leaseFixture=Get-Item -LiteralPath $DevelopmentLeaseFixtureDirectory -Force
    if (!$leaseFixture.PSIsContainer -or ($leaseFixture.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The development lease fixture must use a regular isolated directory.'
    }
    $leasePanel=Get-Item -LiteralPath (Join-Path $leaseFixture.FullName 'NativePanel.dll') -Force
    $leaseReceipt=Join-Path $leaseFixture.FullName 'development-lease-fixture.sha256'
    $leaseHash=[IO.File]::ReadAllText($leaseReceipt).Trim()
    if ($leasePanel.PSIsContainer -or ($leasePanel.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $leaseHash -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash -LiteralPath $leasePanel.FullName).Hash -ine $leaseHash) {
        throw 'The test panel must match its isolated development fixture receipt.'
    }
    $SkipRestart=$true
}
if ($OriginalAvailabilityProbe -and !$CalibrationChart) {
    throw 'The original availability fixture requires a private calibrated RAW chart.'
}
if ($NativeOriginalReplacement -and (!$CalibrationChart -or $OriginalAvailabilityProbe -or $NativeEffectExport -or $NativeBatchExport -or $PackagedRuntime)) {
    throw 'Original replacement requires its own disposable calibration launch with the source build.'
}
if ($NativeDeliveryProfileApproval -or $NativeRetrySourceApproval) {
    if (!$NativeSettingsConfig -or $NativeBatchExport -or $NativeEffectExport -or $PackagedRuntime -or
        ($NativeDeliveryProfileApproval -and $NativeRetrySourceApproval)) {
        throw 'Run one approval fixture at a time with an isolated source build and verified native settings backup.'
    }
    $SkipRestart=$true
}
if ($NativeDevelopmentDeadline) {
    if (!$NativeSettingsConfig -or $NativeEffectExport -or $ColorMatrix -or $NativeSourceMutations -or $CatalogIsolation -or
        $ConcurrentCatalogs -or $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or
        $ViewerStress -or $PanelInventory -or $CheckOrdinaryLaunch -or $CalibrationChart -or $UpgradeFromPackage) {
        throw 'The native development deadline fixture requires its own launch and a native preferences backup.'
    }
    $SkipRestart=$true
}
if ($DeviceLossFixtureDirectory) {
    if (!$NativeSettingsConfig -or $PackagedRuntime -or $UpgradeFromPackage -or $NativeDevelopmentDeadline -or
        $NativeEffectExport -or $ColorMatrix -or $NativeSourceMutations -or $CatalogIsolation -or $ConcurrentCatalogs -or
        $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or $ViewerStress -or
        $PanelInventory -or $CheckOrdinaryLaunch -or $CalibrationChart) {
        throw 'The injected device-loss fixture requires its own development launch and native preferences backup.'
    }
    $fixtureDirectory=Get-Item -LiteralPath $DeviceLossFixtureDirectory -Force
    if (!$fixtureDirectory.PSIsContainer -or ($fixtureDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The device-loss worker must be in a regular fixture directory.'
    }
    $fixtureExecutable=Join-Path $fixtureDirectory.FullName 'SpektraStillRenderer.exe'
    $fixtureReceipt=Join-Path $fixtureDirectory.FullName 'device-loss-fixture.sha256'
    $expectedHash=[IO.File]::ReadAllText($fixtureReceipt).Trim()
    if ($expectedHash -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash -LiteralPath $fixtureExecutable).Hash -ine $expectedHash) {
        throw 'The injected worker does not match its disposable build receipt.'
    }
    $SkipRestart=$true
}
if ($NativeSourceMutations) {
    if (!$NativeSettingsConfig) { throw 'The native source mutation matrix requires a verified preferences backup.' }
    $ColorMatrix=$true
    $SkipRestart=$true
}
if ($NativeInputProfileAvailability) {
    $allowed=@('NativeInputProfileAvailability','SourceCatalog','CaptureOnePath','NativeSettingsConfig','ResultsDirectory','LaunchWindowStyle')
    if (!$NativeSettingsConfig -or ($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed })) {
        throw 'Input-profile availability verification needs its own copied runtime and native preferences backup.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($ViewerCropProfile) {
    if (!$NativeSettingsConfig -or $NativeSourceMutations -or $ColorMatrix -or $PackagedRuntime -or $UpgradeFromPackage -or
        $NativeEffectExport -or $CatalogIsolation -or $ConcurrentCatalogs -or $SessionIsolation -or $CalibrationChart) {
        throw 'Viewer crop profile verification needs one copied catalog with local ICC sidecars and a preferences backup.'
    }
    $SkipRestart=$true
    $ShowTool=$true
}
if ($ViewerStress -and (!$NativeSettingsConfig -or $ColorMatrix -or $CatalogIsolation -or $ConcurrentCatalogs -or
    $SessionIsolation -or $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or
    $CheckOrdinaryLaunch -or $CalibrationChart -or $UpgradeFromPackage)) {
    throw 'The Viewer stress fixture is a separate launch and requires a native preferences backup.'
}
if ($PanelInventory) {
    if (!$NativeSettingsConfig -or $CatalogIsolation -or $ConcurrentCatalogs -or $ViewerLayouts -or $ViewerChurn -or
        $DurableSliderEdits -or $MetadataFixtureRoot -or $ColorMatrix -or $ViewerStress -or $CheckOrdinaryLaunch -or
        $CalibrationChart -or $UpgradeFromPackage) {
        throw 'The panel inventory fixture is a separate launch and requires a native preferences backup.'
    }
    $SkipRestart=$true
}
if ($NativeEffectExport -and (!$NativeSettingsConfig -or $ColorMatrix -or $CatalogIsolation -or $ConcurrentCatalogs -or
    $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or $ViewerStress -or $PanelInventory -or
    $CheckOrdinaryLaunch -or ($CalibrationChart -and !$NativeEffectProfileSidecars) -or $UpgradeFromPackage)) {
    throw 'The native effects export fixture is a separate launch and requires a native preferences backup.'
}
if ($UpgradeFromPackage -and (!$PackagedRuntime -or !$NativeSettingsConfig -or $CatalogIsolation -or $ConcurrentCatalogs -or
    $ViewerLayouts -or $ViewerChurn -or $DurableSliderEdits -or $MetadataFixtureRoot -or $ColorMatrix -or $CheckOrdinaryLaunch)) {
    throw 'The installed-upgrade fixture requires two extracted packages, a native preferences backup and a separate launch.'
}
if ($CatalogIsolation -and ($SkipRestart -or $CheckOrdinaryLaunch -or $ColorMatrix)) {
    throw 'The catalog isolation fixture controls all four launches.'
}
if ($ViewerLayouts -and (!$NativeSettingsConfig -or $CatalogIsolation -or $ColorMatrix -or $CheckOrdinaryLaunch)) {
    throw 'The Viewer layouts fixture requires a verified preferences backup and runs as a separate launch.'
}
if ($LooseLookSaves -and $JournalLookSaves) { throw 'Choose only one durability comparison writer.' }
if (($JournalLookSaves -or $LooseLookSaves -or $ViewerDuringDurableEdits) -and (!$DurableSliderEdits -or !$NativeSettingsConfig)) {
    throw 'Journal and live Viewer measurements need the durable slider fixture and verified preferences backup.'
}
if ($ViewerDuringDurableEdits) { $ShowTool=$true }
if ($DurableSliderEdits -and ($CatalogIsolation -or $ViewerLayouts -or $SkipRestart -or $ColorMatrix -or $CheckOrdinaryLaunch)) {
    throw 'The durable slider fixture requires its own first launch and restart.'
}
if ($ViewerInactiveRetention) {
    if ($SessionIsolation -or $DevelopmentLeaseFixtureDirectory) { throw 'Run inactive Viewer retention as its own concurrent catalog fixture.' }
    $ConcurrentCatalogs=$true
}
if ($ApprovedConcurrentCatalogs) {
    if ($SessionIsolation -or $ViewerInactiveRetention -or $DevelopmentLeaseFixtureDirectory) {
        throw 'Run both approved catalogs as a separate concurrent fixture.'
    }
    $ConcurrentCatalogs=$true
}
if ($ConcurrentCatalogs) {
    if (!$NativeSettingsConfig -or $CatalogIsolation -or $ViewerLayouts -or $DurableSliderEdits -or $ColorMatrix -or $ViewerChurn -or $MetadataFixtureRoot -or $CheckOrdinaryLaunch) {
        throw 'The concurrent catalog fixture controls both disposable catalogs in one licensed launch.'
    }
    $SkipRestart=$true
}
if ($NativeSessionRestore -and !$SessionIsolation) {
    throw 'Native Session restore uses the isolated Session fixture.'
}
if ($SessionIsolation -and !$ConcurrentCatalogs) {
    throw 'Session isolation extends the dedicated concurrent-catalog fixture.'
}
if ($ViewerChurn) {
    if (!$NativeSettingsConfig -or $CatalogIsolation -or $ViewerLayouts -or $DurableSliderEdits -or $ColorMatrix -or $CheckOrdinaryLaunch -or $MetadataFixtureRoot) {
        throw 'The Viewer churn probe requires a dedicated launch and a verified native settings backup.'
    }
    $SkipRestart=$true
}
if ($ViewerNativeBaseline -and !$ViewerChurn) {
    throw 'The native Viewer baseline uses the same navigation sequence as -ViewerChurn.'
}
if ($CalibrationChart) {
    if (!$NativeSettingsConfig -or $CatalogIsolation -or $ConcurrentCatalogs -or $ViewerLayouts -or $ViewerChurn -or
        $DurableSliderEdits -or $MetadataFixtureRoot -or $ColorMatrix -or $CheckOrdinaryLaunch -or $UpgradeFromPackage) {
        throw 'The calibration chart requires its own disposable catalog launch and native preferences backup.'
    }
    $chartSource = Get-Item -LiteralPath $CalibrationChart -Force
    $chartReference = Get-Item -LiteralPath (Join-Path $chartSource.Directory.FullName 'reference.json') -Force
    if ($chartSource.PSIsContainer -or $chartReference.PSIsContainer -or $chartSource.Extension -ine '.dng' -or
        $chartSource.Length -lt 1 -or $chartSource.Length -gt 32MB -or $chartReference.Length -gt 64KB -or
        ($chartSource.Attributes -bor $chartReference.Attributes) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Pass the regular DNG and reference.json generated by the calibration fixture.'
    }
    $SkipRestart = $true
}
if ($MetadataFixtureRoot) {
    if (!$NativeSettingsConfig -or $CatalogIsolation -or $ViewerLayouts -or $DurableSliderEdits -or $ColorMatrix -or $CheckOrdinaryLaunch) {
        throw 'The native metadata fixture requires a settings backup and a separate launch.'
    }
    $MetadataFixtureRoot=(Resolve-Path -LiteralPath $MetadataFixtureRoot).ProviderPath
    if (!(Test-Path -LiteralPath (Join-Path $MetadataFixtureRoot 'metadata-fixture.marker') -PathType Leaf)) {
        throw 'The metadata fixture requires a dedicated copy of the catalog and RAW files.'
    }
    if (!$NativeBatchExportCrash) { $SkipRestart=$true }
}
$root=(Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$tokens=$null
$parseErrors=$null
$launcher=[Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'Start-Spektrafilm.ps1'), [ref]$tokens, [ref]$parseErrors)
if($parseErrors.Count){throw 'Launcher syntax failed.'}
$launcherHelpers = @('Read-SpektrafilmLaunchStatus','Wait-SpektrafilmPanel')
if ($DiscoverSavedLooks -or $NativeVariantLineage -or $ApprovedConcurrentCatalogs) {
    . (Join-Path $root 'CatalogIntegrity.ps1')
    $networkCatalogLauncher = Join-Path $root 'Start-Spektrafilm.ps1'
    $launcherHelpers += @('Confirm-CaptureOneIsClosed','Confirm-CatalogIsIdle','Test-CatalogLookState','New-LookBackup','Save-CatalogBackup',
        'Test-NetworkCatalogPath','Invoke-NetworkCatalogWorker','Invoke-NetworkCatalogOperation','Save-LaunchCatalogBackup','Confirm-LaunchCatalogIsIdle',
        'Read-LookRecoveryManifest','Find-CatalogLookBackup','Test-CurrentBackupLookState','Restore-DiscoveredCatalogLooks','Prepare-SpektrafilmCatalog')
}
if ($ApprovedConcurrentCatalogs) {
    $launcherHelpers += @('Get-CatalogPath','Invoke-NetworkCatalogPathProbe',
        'Resolve-LaunchCatalogPath','New-CatalogLaunchPlan')
}
foreach($name in $launcherHelpers){
    $definition=$launcher.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name}, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
if(Get-Process CaptureOne -ErrorAction SilentlyContinue){throw 'Close Capture One before running the isolated host test.'}
$hostExecutable=Get-Item -LiteralPath $CaptureOnePath -Force
$hostVersion=$hostExecutable.VersionInfo.FileVersion
if ($hostExecutable.PSIsContainer -or $hostExecutable.Name -cne 'CaptureOne.exe' -or $hostVersion -notmatch '^(\d+\.){3}\d+$') {
    throw 'Pass an exact CaptureOne.exe application path.'
}
$CaptureOnePath=$hostExecutable.FullName
$candidatePanel=$null
$recipeFolderName=if ($hostVersion -eq '16.9.1.3943') { 'Recipes165' } else { 'Recipes143' }
$workspaceFolderName='Workspaces130'
if ($HostCompatibilityFixtureDirectory) {
    if (!$PSBoundParameters.ContainsKey('CaptureOnePath') -or !$NativeSettingsConfig -or $PackagedRuntime -or
        $DevelopmentLeaseFixtureDirectory -or $DeviceLossFixtureDirectory -or $ViewerNativeBaseline) {
        throw 'Candidate QA requires an explicit executable, matching preferences and its compatibility fixture with the source renderer.'
    }
    . (Join-Path (Split-Path -Parent $PSScriptRoot) 'HostCompatibilityFixture.ps1')
    $compatibility=Read-HostCompatibilityFixture $HostCompatibilityFixtureDirectory $hostExecutable.FullName
    $candidatePanel=$compatibility.Panel
    $recipeFolderName=$compatibility.Candidate.RecipeFolder
    $workspaceFolderName=$compatibility.Candidate.WorkspaceFolder
} elseif (!$ViewerNativeBaseline) {
    $manifest=Get-Content -Raw -LiteralPath (Join-Path $root 'capture-one-hosts.json') | ConvertFrom-Json
    if ($hostVersion -cnotin $manifest.Hosts.FileVersion) {
        throw 'Use an exact supported host or supply its specific compatibility fixture.'
    }
    if ($hostVersion -eq '16.9.1.3943' -and !$PackagedRuntime -and !$OrdinaryLaunchOnly) {
        throw 'Supply the dual-version packaged runtime or the version-specific trial fixture for 16.9.'
    }
}
$localAppData=[Environment]::GetFolderPath('LocalApplicationData')
$stabilityRoot=Join-Path $localAppData "CaptureOne\Stability\$hostVersion"
$markerNames=@('TerminatedWhileRunning.crh','TerminatedByBsodOrPower.crh')
function Get-CrashMarkers {
    if(Test-Path -LiteralPath $stabilityRoot){Get-ChildItem -LiteralPath $stabilityRoot -Recurse -File | Where-Object {$_.Name -in $markerNames}}
}
if(@(Get-CrashMarkers).Count){throw 'Capture One has pre-existing crash markers. Resolve its startup recovery before this test; pre-existing markers will not be changed.'}
function Clear-TestCrashMarkers([datetime] $started,[string] $phase) {
    if(Get-Process CaptureOne -ErrorAction SilentlyContinue){throw 'A Capture One process remains; crash markers will not be touched.'}
    $backup=Join-Path $folder ($phase+'-crash-markers-backup')
    foreach($marker in @(Get-CrashMarkers)){
        if($marker.LastWriteTimeUtc -lt $started){throw 'Crash marker predates this test; refusing cleanup.'}
        if(!$marker.FullName.StartsWith([IO.Path]::GetFullPath($stabilityRoot)+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected crash marker path.'}
        [void][IO.Directory]::CreateDirectory($backup)
        $copy=Join-Path $backup ($marker.Directory.Name+'-'+$marker.Name)
        Copy-Item -LiteralPath $marker.FullName -Destination $copy
        if((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $marker.FullName).Hash){throw 'Crash marker backup failed.'}
        Remove-Item -LiteralPath $marker.FullName
    }
}
function Restore-TestCatalogPreferences([string] $profile,[string] $backup,[string[]] $catalogs,[string] $folder,
    [bool] $restoreWindowPreference=$false,[bool] $restoreWorkspacePreferences=$false) {
    if(Get-Process CaptureOne -ErrorAction SilentlyContinue){throw 'Capture One is still active. Its verified preference backup was retained.'}
    $original=(Get-FileHash -LiteralPath $backup).Hash
    $observed=(Get-FileHash -LiteralPath $profile).Hash
    $removedFixtureCatalogs=$false
    $rewroteWindowPreference=$false
    $rewroteWorkspacePreferences=$false
    if($original -ne $observed){
        $before=[xml](Get-Content -Raw -LiteralPath $backup)
        $container="//setting[@name='DocumentManagerSettings']/value/DocumentManagerSettings"
        $xmlPath="$container/RecentlyUsedDocuments/internalList/string | $container/LastOpenDocumentList/string"
        if(@($before.SelectNodes($xmlPath) | Where-Object {$catalogs -ccontains $_.InnerText}).Count){
            throw 'The disposable catalog was already in the settings backup.'
        }
        $captured=Join-Path $folder 'Capture One user.config.after-proofing'
        Copy-Item -LiteralPath $profile -Destination $captured
        if((Get-FileHash -LiteralPath $captured).Hash -ne $observed){throw 'Could not verify changed preferences.'}
        $after=[xml](Get-Content -Raw -LiteralPath $captured)
        $entries=@($after.SelectNodes($xmlPath) | Where-Object {$catalogs -ccontains $_.InnerText})
        $removedFixtureCatalogs=$entries.Count -gt 0
        $settingParent='/configuration/userSettings/P1.C1.ApplicationSettings'
        $settingNames=@()
        if ($restoreWindowPreference) { $settingNames+='MultipleSessions' }
        if ($restoreWorkspacePreferences) { $settingNames+=@('WorkspaceCustomSettings','WorkspaceActiveSettings') }
        $changed=@{}
        foreach ($name in $settingNames) {
            $path="$settingParent/setting[@name='$name']"
            $prior=$before.SelectSingleNode($path)
            if ($prior.OuterXml -cne $after.SelectSingleNode($path).OuterXml) { $changed[$name]=$prior }
        }
        $rewroteWindowPreference=$changed.ContainsKey('MultipleSessions')
        $rewroteWorkspacePreferences=$changed.ContainsKey('WorkspaceActiveSettings') -or $changed.ContainsKey('WorkspaceCustomSettings')
        function Restore-ScopedSettings([xml] $document,[xml] $original=$before) {
            foreach ($name in $settingNames) {
                if (!$changed.ContainsKey($name)) { continue }
                $settingPath="$settingParent/setting[@name='$name']"
                $existing=$document.SelectSingleNode($settingPath)
                if ($changed[$name]) {
                    $node=$document.ImportNode($original.SelectSingleNode($settingPath),$true)
                    if ($existing) { [void]$existing.ParentNode.ReplaceChild($node,$existing) }
                    else {
                        $parent=$document.SelectSingleNode($settingParent)
                        if (!$parent) { throw 'The native settings group is missing.' }
                        [void]$parent.AppendChild($node)
                    }
                } elseif ($existing) {
                    $blank=$existing.PreviousSibling
                    if ($null -ne $blank -and $blank.NodeType -eq [Xml.XmlNodeType]::Whitespace) {
                        [void]$existing.ParentNode.RemoveChild($blank)
                    }
                    [void]$existing.ParentNode.RemoveChild($existing)
                }
            }
        }
        if(@($entries | Group-Object -Property {$_.ParentNode.LocalName}, InnerText | Where-Object Count -gt 1).Count){
            throw 'Several entries in one document list matched a single disposable catalog.'
        }
        if(!$removedFixtureCatalogs -and !$changed.Count){
            [ordered]@{before=$original;afterTest=$observed;restored=$observed;removedRecentCatalog=$false;restoredWindowPreference=$false;restoredWorkspacePreferences=$false} |
                ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $folder 'proof-settings-receipt.json')
            return
        }
        foreach($entry in $entries){[void]$entry.ParentNode.RemoveChild($entry)}
        Restore-ScopedSettings $after
        $id=[Guid]::NewGuid().ToString('N')
        $temp=$profile+'.'+$id+'.restore'
        $replaced=$profile+'.'+$id+'.previous'
        try {
            if($before.OuterXml -ceq $after.OuterXml){
                [IO.File]::Copy($backup,$temp)
            } else {
                # Restore the fixture catalog entries and scoped settings. Keep independent host changes.
                $preserved=[xml]::new()
                $preserved.PreserveWhitespace=$true
                $preserved.Load($captured)
                foreach($entry in @($preserved.SelectNodes($xmlPath) | Where-Object {$catalogs -ccontains $_.InnerText})){
                    $previous=$entry.PreviousSibling
                    if($null -ne $previous -and $previous.NodeType -eq [Xml.XmlNodeType]::Whitespace){
                        [void]$entry.ParentNode.RemoveChild($previous)
                    }
                    [void]$entry.ParentNode.RemoveChild($entry)
                }
                $preservedBefore=[xml]::new()
                $preservedBefore.PreserveWhitespace=$true
                $preservedBefore.Load($backup)
                Restore-ScopedSettings $preserved $preservedBefore
                $preserved.Save($temp)
                $candidate=[xml](Get-Content -Raw -LiteralPath $temp)
                if($candidate.OuterXml -cne $after.OuterXml){throw 'The candidate did not preserve other Capture One preferences.'}
            }
            $expected=(Get-FileHash -LiteralPath $temp).Hash
            if((Get-FileHash -LiteralPath $profile).Hash -ne $observed -or (Get-Process CaptureOne -ErrorAction SilentlyContinue)){
                throw 'Preferences changed again before restoration.'
            }
            [IO.File]::Replace($temp,$profile,$replaced,$true)
            if((Get-FileHash -LiteralPath $profile).Hash -ne $expected -or (Get-FileHash -LiteralPath $replaced).Hash -ne $observed){
                throw 'Restored preferences did not match the verified snapshot.'
            }
            [IO.File]::Delete($replaced)
        } finally { if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)} }
    }
    [ordered]@{before=$original;afterTest=$observed;restored=(Get-FileHash -LiteralPath $profile).Hash;removedRecentCatalog=$removedFixtureCatalogs;restoredWindowPreference=$rewroteWindowPreference;restoredWorkspacePreferences=$rewroteWorkspacePreferences} |
        ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $folder 'proof-settings-receipt.json')
}
function Test-FixtureRawFiles([string] $root, $marker) {
    foreach ($entry in $marker.raw_sha256.PSObject.Properties) {
        if ([IO.Path]::GetFileName($entry.Name) -cne $entry.Name -or $entry.Value -notmatch '^[0-9a-f]{64}$') {
            throw 'The metadata fixture contains an invalid RAW receipt.'
        }
        $rawFolder=Join-Path $root 'Raw'
        if ($marker.separate_raw_folders) {
            $rawFolder=Join-Path $rawFolder ([IO.Path]::GetFileNameWithoutExtension($entry.Name))
            if ((Get-Item -Force -LiteralPath $rawFolder).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'The fixture RAW folder must be private.'
            }
        }
        $raw=Get-Item -LiteralPath (Join-Path $rawFolder $entry.Name)
        if ($raw.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The fixture RAW must be a private copy.' }
        if ((Get-FileHash -LiteralPath $raw.FullName).Hash -ne $entry.Value) { throw 'A metadata fixture RAW fingerprint changed.' }
    }
}
function Assert-CurrentManagedBuild([string] $binary, [string] $projectDirectory, [string[]] $additionalSources) {
    $assembly=Get-Item -LiteralPath $binary -ErrorAction SilentlyContinue
    $inputs=@(Get-ChildItem -LiteralPath $projectDirectory -File |
        Where-Object { $_.Extension -in '.cs','.csproj' })
    foreach($inputFile in $additionalSources){ $inputs+=Get-Item -LiteralPath $inputFile }
    if(!$assembly -or ($inputs | Where-Object { $_.LastWriteTimeUtc -gt $assembly.LastWriteTimeUtc } | Select-Object -First 1)){
        throw "The Release build in '$projectDirectory' is missing or older than its source. Run dotnet build -c Release for that project."
    }
}
$source=(Get-Item -LiteralPath $SourceCatalog).FullName
if([IO.Path]::GetExtension($source) -ine '.cocatalogdb'){throw 'A catalog database is required.'}
foreach($suffix in '-wal','-shm','-journal'){if(Test-Path -LiteralPath ($source+$suffix)){throw 'Source catalog has transaction sidecars; close it cleanly first.'}}
if ($MetadataFixtureRoot) {
    $metadataMarker=Get-Content -Raw -LiteralPath (Join-Path $MetadataFixtureRoot 'metadata-fixture.marker') | ConvertFrom-Json
    if ($NativeBatchExportCrash -and !$metadataMarker.separate_raw_folders) {
        throw 'Image-folder batch recovery needs private RAWs in separate directories.'
    }
    if ((Split-Path -Parent $source) -ne $MetadataFixtureRoot -or (Get-FileHash -LiteralPath $source).Hash -ne $metadataMarker.catalog_sha256) {
        throw 'The closed source catalog must be the verified metadata fixture copy.'
    }
    Test-FixtureRawFiles $MetadataFixtureRoot $metadataMarker
}
$runtimeSource=$root
$panelBuild=Join-Path $root 'NativePanel\bin\Release\net8.0-windows\NativePanel.dll'
if ($DevelopmentLeaseFixtureDirectory) { $panelBuild=$leasePanel.FullName }
if ($candidatePanel) { $panelBuild=$candidatePanel.FullName }
$rendererBuild=Join-Path $root 'build\still-renderer\Release'
if ($DeviceLossFixtureDirectory) { $rendererBuild=$fixtureDirectory.FullName }
if ($PackagedRuntime) {
    $runtimeSource=(Resolve-Path -LiteralPath $PackagedRuntime).ProviderPath
    . (Join-Path $root 'ReleaseManifest.ps1')
    $packagedBuild=Test-ReleaseManifest $runtimeSource
    $panelPath='panel\NativePanel.dll'
    $bound=$packagedBuild.host
    if ($bound.version -cne $hostVersion) {
        $versions=@($packagedBuild.additionalHosts | Where-Object { $_.version -ceq $hostVersion })
        if ($versions.Count -ne 1) { throw "The package contains no panel for $hostVersion." }
        $bound=$versions[0]
        $panelPath=Get-AdditionalPanelPath $hostVersion
    }
    foreach ($component in $bound.files) {
        if ((Get-ReleaseFileRecord $hostExecutable.DirectoryName $component.path).sha256 -ine $component.sha256) {
            throw "The installed Capture One component differs from the packaged panel reference: $($component.path)"
        }
    }
    $panelBuild=Join-Path $runtimeSource $panelPath
    $rendererBuild=Join-Path $runtimeSource 'renderer'
}
if (!$OrdinaryLaunchOnly -and !$PackagedRuntime -and !$DevelopmentLeaseFixtureDirectory -and !$candidatePanel) {
    Assert-CurrentManagedBuild $panelBuild (Join-Path $root 'NativePanel') @((Join-Path $root 'capture-one-hosts.json'))
}
if (!$OrdinaryLaunchOnly -and !$UpgradeFromPackage -and !$PSBoundParameters.ContainsKey('TestHookPath')) {
    Assert-CurrentManagedBuild $TestHookPath $PSScriptRoot @()
}
if(!$OrdinaryLaunchOnly -and !(Test-Path -LiteralPath (Join-Path $rendererBuild 'parameter-capabilities.json') -PathType Leaf)){
    throw 'Run Build-Windows.ps1 to build the renderer and generate its parameter capabilities before testing the host.'
}
if ($NativeSettingsConfig) {
    $profileFile=Get-Item -LiteralPath $NativeSettingsConfig -Force
    $profile=$profileFile.FullName
    if ([IO.Path]::GetFileName($profile) -ne 'user.config') { throw 'Pass the existing Capture One user.config to back up before testing.' }
    if (($candidatePanel -or $hostVersion -eq '16.9.1.3943') -and ($profileFile.PSIsContainer -or
        (($profileFile.Attributes -bor $profileFile.Directory.Attributes) -band [IO.FileAttributes]::ReparsePoint) -or
        $profileFile.Directory.Name -cne $hostVersion -or
        !$profile.StartsWith((Join-Path $localAppData 'Capture_One\'), [StringComparison]::OrdinalIgnoreCase))) {
        throw 'Pass the regular Capture One user.config for the exact candidate version in the current Windows account.'
    }
}
if(!$ResultsDirectory){$ResultsDirectory=Join-Path $root ('.test-results\host-'+[guid]::NewGuid().ToString('N'))}
$folder=[IO.Path]::GetFullPath($ResultsDirectory)
if(Test-Path -LiteralPath $folder){throw 'Use a new empty results directory.'}
[void][IO.Directory]::CreateDirectory($folder)
if ($candidatePanel) {
    Copy-Item -LiteralPath (Join-Path $candidatePanel.DirectoryName 'host-compatibility-fixture.json') -Destination $folder
}
if ($NativeSettingsConfig) {
    $backup=Join-Path $folder 'Capture One user.config.before-proofing'
    Copy-Item -LiteralPath $profile -Destination $backup
    if ((Get-FileHash -LiteralPath $profile).Hash -ne (Get-FileHash -LiteralPath $backup).Hash) {
        throw 'Could not verify the Capture One preferences backup before proof tests.'
    }
}
$nativeRecipes=$null
$recipeHashes=@{}
function Get-ScopedNativeFolder([string] $name) {
    $parent=Get-Item -LiteralPath (Join-Path $localAppData 'CaptureOne') -Force
    if (!$parent.PSIsContainer -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The native Capture One user settings directory is unavailable.'
    }
    $directory=Get-Item -LiteralPath (Join-Path $parent.FullName $name) -Force
    if (!$directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $directory.Parent.FullName -ine $parent.FullName -or $directory.Name -ine $name) {
        throw 'The expected native settings directory is unavailable or redirected.'
    }
    return $directory
}
if ($NativeIndependentOptics -or $NativeExportReconnect -or $ApprovedConcurrentCatalogs -or $NativeBatchExport -or $NativeExportInterruption -in @('Published','PublishedNumbered','RecoveredCounter','GpuQueue') -or $NativeExportSelection -or $NativeOriginalReplacement -or $NativeDeliveryProfileApproval -or $NativeRetrySourceApproval -or $NativeEffectCompression -or $NativeEffectOutputProfiles -or $NativeEffectFolders -or $NativeEffectSourceRevision -or $NativeEffectMaskedSource -or $NativeEffectProfileSidecars -or $NativeEffectRecipeRestart -or $NativeEffectRecipeDestination -or $NativeMultiRecipeExport -or $NativeEffectInputSharpening -or $NativeEffectWatermark) {
    $recipeRoot=Get-ScopedNativeFolder $recipeFolderName
    $nativeRecipes=$recipeRoot.FullName
    $recipeBackup=Join-Path $folder 'native-recipes-before-test'
    [void][IO.Directory]::CreateDirectory($recipeBackup)
    foreach ($item in Get-ChildItem -LiteralPath $nativeRecipes -Force -Recurse) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected redirected recipe path.' }
        if ($item.PSIsContainer) { continue }
        $relative=$item.FullName.Substring($recipeRoot.FullName.Length+1)
        $target=Join-Path $recipeBackup $relative
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
        Copy-Item -LiteralPath $item.FullName -Destination $target
        $digest=(Get-FileHash -LiteralPath $target).Hash
        if ((Get-FileHash -LiteralPath $item.FullName).Hash -ne $digest) { throw 'Native recipe backup did not verify.' }
        $recipeHashes[$relative]=$digest
    }
    if (!$recipeHashes.Count) { throw 'Native recipe backup did not contain any files.' }
    $recipeHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'native-recipe-backup.json')
}
$catalogRecipeFixture=$null
function Remove-CatalogRecipeFixture {
    if (!$catalogRecipeFixture -or !(Test-Path -LiteralPath $catalogRecipeFixture)) { return }
    $fixture=Get-Item -LiteralPath $catalogRecipeFixture -Force
    if ($fixture.Directory.FullName -cne $recipeRoot.FullName -or
        $fixture.Name -cnotmatch '^Spektrafilm QA [0-9a-f]{12}\.xml$' -or $recipeHashes.ContainsKey($fixture.Name) -or
        $fixture.PSIsContainer -or ($fixture.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The temporary native export recipe could not be verified for cleanup.'
    }
    Remove-Item -LiteralPath $fixture.FullName
}
function Test-NativeRecipeHashes([string] $phase) {
    if (!$nativeRecipes) { return }
    $actual=@(Get-ChildItem -LiteralPath $nativeRecipes -Force -Recurse -File)
    if ($actual.Count -ne $recipeHashes.Count) { throw "Native recipe file inventory changed. Verified backup: $recipeBackup" }
    foreach ($item in $actual) {
        $relative=$item.FullName.Substring($recipeRoot.FullName.Length+1)
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $recipeHashes[$relative] -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
            throw "Native recipe bytes changed. Verified backup: $recipeBackup"
        }
    }
    $recipeHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder "$phase-native-recipe-verified.json")
    Write-Output "PASS $($recipeHashes.Count) native recipe files match their verified backup after $phase."
}
$workspaceHashes=@{}
$workspaceFixtureName=$null
$workspaceFixtureNames=@()
if ($NativeWorkspaceSwitch -or $NativeWorkspaceOrder -or $NativeTabRemoval) {
    $workspaceRoot=Get-ScopedNativeFolder $workspaceFolderName
    $workspaceBackup=Join-Path $folder 'native-workspaces-before-test'
    [void][IO.Directory]::CreateDirectory($workspaceBackup)
    foreach ($item in Get-ChildItem -LiteralPath $workspaceRoot.FullName -Force) {
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected redirected or nested native workspace path.'
        }
        $target=Join-Path $workspaceBackup $item.Name
        Copy-Item -LiteralPath $item.FullName -Destination $target
        $digest=(Get-FileHash -LiteralPath $target).Hash
        if ((Get-FileHash -LiteralPath $item.FullName).Hash -ne $digest) { throw 'Native workspace backup did not verify.' }
        $workspaceHashes[$item.Name]=$digest
    }
    $workspaceHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'native-workspace-backup.json')
    if ($NativeWorkspaceOrder) {
        $workspaceFixtureName='SpektrafilmTabAudit'+[Guid]::NewGuid().ToString('N')
        $workspaceFixtureNames=@($workspaceFixtureName, ($workspaceFixtureName+'Copy'))
        foreach ($name in $workspaceFixtureNames) {
            if (Test-Path -LiteralPath (Join-Path $workspaceRoot.FullName ($name+'.xml'))) {
                throw 'A workspace fixture file already exists.'
            }
        }
    }
}
function Test-NativeWorkspaceFiles {
    if (!$NativeWorkspaceSwitch -and !$NativeWorkspaceOrder -and !$NativeTabRemoval) { return }
    $actual=@(Get-ChildItem -LiteralPath $workspaceRoot.FullName -Force)
    if ($actual.Count -ne $workspaceHashes.Count) { throw "Native workspace inventory changed. Verified backup: $workspaceBackup" }
    foreach ($item in $actual) {
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $workspaceHashes[$item.Name] -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
            throw "Native workspace file changed. Verified backup: $workspaceBackup"
        }
    }
    $workspaceHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'native-workspace-files-verified.json')
    Write-Output "PASS $($workspaceHashes.Count) native workspace files match their verified backup."
}
$catalog=Join-Path $folder 'Host Smoke.cocatalogdb'
$sourceHash=(Get-FileHash -LiteralPath $source).Hash
$fixtureCatalogs=@($catalog)
if($CatalogIsolation -or $ConcurrentCatalogs){
    $fixtureCatalogs=foreach($copy in 'A','B'){
        $directory=Join-Path $folder $copy
        [void][IO.Directory]::CreateDirectory($directory)
        $copyPath=Join-Path $directory 'Host Smoke.cocatalogdb'
        Copy-Item -LiteralPath $source -Destination $copyPath
        if((Get-FileHash -LiteralPath $copyPath).Hash -ne $sourceHash){throw 'Isolated catalog bytes did not match the original.'}
        $copyPath
    }
} else {
    Copy-Item -LiteralPath $source -Destination $catalog
}
if ($NativeVariantLineage) {
    $userData = $folder
    $appName = 'Spektrafilm variant identity fixture'
    $preVariantBackup = Save-CatalogBackup $catalog
}
$originalProfileHashes=@{}
if (($NativeEffectProfileSidecars -and !$CalibrationChart) -or $NativeRetrySourceApproval -or $ViewerCropProfile) {
    $iccSource=Join-Path (Split-Path -Parent $source) 'Adjustments\ICC'
    $profileRoot=Get-Item -LiteralPath $iccSource -Force
    if (!$profileRoot.PSIsContainer -or ($profileRoot.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Pass a closed catalog with real local ICC sidecars.' }
    $iccTarget=Join-Path $folder 'ICC fixture inputs'
    [void][IO.Directory]::CreateDirectory($iccTarget)
    foreach($profileItem in @(Get-ChildItem -LiteralPath $profileRoot.FullName -File | Where-Object Extension -In '.icc','.icm')) {
        if ($profileItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'An ICC fixture sidecar is redirected.' }
        $copyPath=Join-Path $iccTarget $profileItem.Name
        $digest=(Get-FileHash -LiteralPath $profileItem.FullName).Hash
        Copy-Item -LiteralPath $profileItem.FullName -Destination $copyPath
        if ((Get-FileHash -LiteralPath $copyPath).Hash -ne $digest) { throw 'The isolated ICC sidecar copy could not be verified.' }
        $originalProfileHashes[$profileItem.FullName]=$digest
    }
    if (!$originalProfileHashes.Count) { throw 'Pass a catalog that contains at least one local ICC sidecar.' }
}
if ($ViewerCropProfile) {
    $replacement=Get-Item -LiteralPath $ViewerCropProfile -Force
    if ($replacement.PSIsContainer -or $replacement.Extension -notin '.icc','.icm' -or
        ($replacement.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Pass a regular alternate ICC profile.' }
    $alternate=Join-Path $folder 'Alternate camera profile.icm'
    $digest=(Get-FileHash -LiteralPath $replacement.FullName).Hash
    Copy-Item -LiteralPath $replacement.FullName -Destination $alternate
    if ((Get-FileHash -LiteralPath $alternate).Hash -ne $digest) { throw 'The alternate profile copy could not be verified.' }
    $originalProfileHashes[$replacement.FullName]=$digest
}
if ($SavedLooksBackup) {
    $SavedLooksBackup=(Resolve-Path -LiteralPath $SavedLooksBackup).ProviderPath
    $restoreScript = Join-Path $runtimeSource 'Restore-SpektrafilmCatalog.ps1'
    if ($DiscoverSavedLooks) {
        $userData = $folder
        $appName = 'Spektrafilm catalog discovery fixture'
        $archived = Read-LookRecoveryManifest ($SavedLooksBackup + '.manifest.json')
        if (!$archived) { throw 'The discovery fixture needs a valid archived manifest.' }
        $seed = Join-Path (Join-Path $folder 'Catalog backups') $archived.catalogKey.Substring(0, 20)
        [void][IO.Directory]::CreateDirectory($seed)
        foreach ($suffix in @('', '.spektrafilm.zip', '.manifest.json')) {
            Copy-Item -LiteralPath ($SavedLooksBackup + $suffix) -Destination $seed
        }
        if ($PSBoundParameters.ContainsKey('LatestLocalLookExposure')) {
            $saved = @($archived.files | Where-Object path -CMatch '^Variant looks/[0-9a-f]{32}\.json$')
            if ($saved.Count -ne 1) { throw 'The latest local fixture needs one archived variant look.' }
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($SavedLooksBackup + '.spektrafilm.zip')
            try {
                $reader = New-Object IO.StreamReader($zip.GetEntry($saved[0].path).Open())
                try { $look = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            } finally { $zip.Dispose() }
            if ($look.Look.Exposure -eq $LatestLocalLookExposure -or !$look.Enabled) { throw 'The fixture needs an enabled and changed look.' }
            $look.Look.Exposure = $LatestLocalLookExposure
            $leaf = [IO.Path]::GetFileName($saved[0].path)
            $sourceRoot = Join-Path (Join-Path $folder 'Variant looks') $archived.catalogKey
            [void][IO.Directory]::CreateDirectory($sourceRoot)
            $local = Join-Path $sourceRoot $leaf
            [IO.File]::WriteAllText($local, ($look | ConvertTo-Json -Depth 24 -Compress))
            $latestHash = (Get-FileHash -LiteralPath $local).Hash
            $expected = @{sha256=$latestHash; exposure=$LatestLocalLookExposure}
            [IO.File]::WriteAllText((Join-Path $folder 'latest-local-look.json'), ($expected | ConvertTo-Json -Compress))
        }
        $prepared = Prepare-SpektrafilmCatalog $catalog $restoreScript -AcceptUpdated:$SavedLooksFromUpdatedCatalog
        $manifest = Read-LookRecoveryManifest ($prepared + '.manifest.json')
        if (!$manifest -or @($manifest.files).Count -eq 0 -or !(Test-CatalogLookState (Get-CatalogKey $catalog))) {
            throw 'The actual launcher preparation did not attach and back up the discovered saved looks.'
        }
        if ($PSBoundParameters.ContainsKey('LatestLocalLookExposure') -and
            (($manifest.files | Where-Object path -CEQ $saved[0].path).sha256 -ne $latestHash -or
                (Get-FileHash -LiteralPath $local).Hash -ne $latestHash)) {
            throw 'Discovery did not back up the latest exact look bytes while preserving their source.'
        }
        [IO.File]::WriteAllText((Join-Path $folder 'discovered-catalog-look.txt'), $prepared)
    } else {
        $allowUpdated=@{AllowUpdatedCatalog=[bool]$SavedLooksFromUpdatedCatalog}
        & $restoreScript -BackupDatabase $SavedLooksBackup -DestinationDatabase $catalog `
            -UserDataRoot $folder -SavedLooksOnly -Apply @allowUpdated
    }
    if ((Get-FileHash -LiteralPath $catalog).Hash -ne $sourceHash) { throw 'The saved-look restore wrote to the copied catalog.' }
}
if($ConcurrentCatalogs){$catalog=$fixtureCatalogs[0]}
$approvedCatalogPlan=$null
if ($ApprovedConcurrentCatalogs) {
    $userData=$folder
    $appName='Spektrafilm concurrent catalog fixture'
    $approvedCatalogPlan=New-CatalogLaunchPlan $fixtureCatalogs[0] @($fixtureCatalogs[1]) (Join-Path $root 'Restore-SpektrafilmCatalog.ps1')
    if ($approvedCatalogPlan.Backups.Count -ne 2 -or @($approvedCatalogPlan.Backups |
        Where-Object {(Get-FileHash -LiteralPath $_).Hash -eq $sourceHash}).Count -ne 2) {
        throw 'Both approved disposable catalog backups must verify before launch.'
    }
    $approvedCatalogPlan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $folder 'approved-launch-plan.json')
}
$sessionDatabase=$null
if($SessionIsolation){
    $sessionFolder=Join-Path $folder 'Session'
    $sessionDatabase=Join-Path $sessionFolder 'Spektrafilm Session.cosessiondb'
    $fixtureCatalogs+=@($sessionDatabase,$sessionFolder)
    if ($NativeSessionRestore) {
        $restored=Join-Path $folder 'Restored Session'
        $fixtureCatalogs+=@((Join-Path $restored 'Spektrafilm Session.cosessiondb'),$restored)
        [IO.File]::WriteAllLines((Join-Path $folder 'session-restore-tool.txt'), [string[]]@(
            (Get-Command python -CommandType Application | Select-Object -First 1 -ExpandProperty Source),
            (Join-Path $root 'qa/session-backup-check.py')))
    }
}
[IO.File]::WriteAllText((Join-Path $folder 'disposable-catalog.marker'),$sourceHash)
$fixtureChart=$null
$fixtureAlpha=$null
if ($NativeAlphaFixture) {
    $fixtureAlpha=Join-Path $folder 'Calibration'
    [void][IO.Directory]::CreateDirectory($fixtureAlpha)
    foreach ($asset in $alphaInputs) {
        $copy=Join-Path $fixtureAlpha $asset.Name
        Copy-Item -LiteralPath $asset.FullName -Destination $copy
        if ((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $asset.FullName).Hash) {
            throw "Native alpha fixture was not copied exactly: $($asset.Name)"
        }
    }
}
if ($CalibrationChart) {
    $calibration=Join-Path $folder 'Calibration'
    [void][IO.Directory]::CreateDirectory($calibration)
    $fixtureChart=Join-Path $calibration 'Calibrated Bayer chart.dng'
    $chartHash=(Get-FileHash -LiteralPath $chartSource.FullName).Hash
    Copy-Item -LiteralPath $chartSource.FullName -Destination $fixtureChart
    Copy-Item -LiteralPath $chartReference.FullName -Destination (Join-Path $calibration 'reference.json')
    if ((Get-FileHash -LiteralPath $fixtureChart).Hash -ne $chartHash) { throw 'Calibration DNG was not copied exactly.' }
}
if ($UpgradeFromPackage) {
    $priorPackage=(Resolve-Path -LiteralPath $UpgradeFromPackage).ProviderPath
    if ($priorPackage -eq $runtimeSource) { throw 'Choose two distinct extracted package roots for the upgrade.' }
    [void](Test-ReleaseManifest $priorPackage 'package-manifest.json')
    [void](Test-ReleaseManifest $runtimeSource 'package-manifest.json')
    . (Join-Path $PSScriptRoot 'InstalledUpgrade.ps1')
    $upgradeError=$null
    try {
        Test-NativeInstalledUpgrade $priorPackage $runtimeSource $folder $catalog $CaptureOnePath
        if((Get-FileHash -LiteralPath $source).Hash -ne $sourceHash){throw 'Source catalog changed unexpectedly.'}
        Write-Output "Host test passed; source catalog unchanged. Evidence: $folder"
    } catch {
        $upgradeError=$_
        throw
    } finally {
        try { Restore-TestCatalogPreferences $profile $backup $fixtureCatalogs $folder }
        catch {
            if (!$upgradeError) { throw }
            Write-Warning "The upgrade test and its recent catalog cleanup both failed. Preferences backup retained. $($_.Exception.Message)"
        }
    }
    return
}
$runtime=Join-Path $folder 'runtime'
$testHook=Join-Path $runtime 'HostSmoke.dll'
if (!$OrdinaryLaunchOnly) {
    [void][IO.Directory]::CreateDirectory($runtime)
    Copy-Item -LiteralPath (Join-Path $runtimeSource 'stocks.json') -Destination $runtime
    Copy-Item -LiteralPath (Join-Path $runtimeSource 'profiles') -Destination $runtime -Recurse
    Copy-Item -LiteralPath $rendererBuild -Destination (Join-Path $runtime 'renderer') -Recurse
    Copy-Item -LiteralPath $panelBuild -Destination $runtime
    if ($PackagedRuntime) {
        Copy-Item -LiteralPath (Join-Path $runtimeSource 'build-manifest.json') -Destination $runtime
    }
    if(!(Test-Path -LiteralPath $TestHookPath -PathType Leaf)){throw 'Build qa/HostSmoke and NativePanel first.'}
    Copy-Item -LiteralPath $TestHookPath -Destination $testHook
}
$names=@(
    'DOTNET_STARTUP_HOOKS','SPEKTRAFILM_ROOT','SPEKTRAFILM_CATALOG','SPEKTRAFILM_ADDITIONAL_CATALOGS','SPEKTRAFILM_DATA_ROOT',
    'SPEKTRAFILM_PANEL_LOG','SPEKTRAFILM_HOST_SMOKE','SPEKTRAFILM_LAUNCH_ID','SPEKTRAFILM_HOST_SMOKE_COLOR_MATRIX',
    'SPEKTRAFILM_HOST_VIEWER_STRESS','SPEKTRAFILM_HOST_NATIVE_VIEWER_TOOLS','SPEKTRAFILM_HOST_VIEWER_CACHE_ALLOWANCE','SPEKTRAFILM_HOST_PANEL_INVENTORY','SPEKTRAFILM_EXPECTED_CONTROL_INVENTORY',
    'SPEKTRAFILM_HOST_NATIVE_EFFECT_EXPORT','SPEKTRAFILM_HOST_MOVED_LOOK_BACKUP',
    'SPEKTRAFILM_SHOW_TOOL','SPEKTRAFILM_HOST_PROOF_TEST','SPEKTRAFILM_HOST_CATALOG_ISOLATION','SPEKTRAFILM_HOST_QUICK_LOOK','SPEKTRAFILM_HOST_INDEPENDENT_OPTICS',
    'SPEKTRAFILM_HOST_RADIAL_OPTICS_SOURCE','SPEKTRAFILM_HOST_VIEWER_LAYOUTS','SPEKTRAFILM_HOST_FLOATING_WORKSPACE','SPEKTRAFILM_HOST_NATIVE_TOOL_HEADER','SPEKTRAFILM_HOST_NATIVE_WORKSPACE_SWITCH','SPEKTRAFILM_HOST_NATIVE_WORKSPACE_ORDER','SPEKTRAFILM_HOST_NATIVE_TAB_REMOVAL',
    'SPEKTRAFILM_HOST_NATIVE_TAB_REVEAL_ONLY',
    'SPEKTRAFILM_HOST_DURABLE_EDITS','SPEKTRAFILM_HOST_JOURNAL_SAVES','SPEKTRAFILM_HOST_LOOSE_LOOK_SAVES','SPEKTRAFILM_HOST_DURABLE_VIEWER',
    'SPEKTRAFILM_HOST_SLIDER_INTERACTION','SPEKTRAFILM_HOST_GRAIN_RECOVERY','SPEKTRAFILM_HOST_OPTICAL_AVAILABILITY','SPEKTRAFILM_HOST_LOOK_BATCH','SPEKTRAFILM_HOST_BATCH_EXPORT','SPEKTRAFILM_HOST_VARIANT_LINEAGE','SPEKTRAFILM_HOST_SUPPORT_DIAGNOSTICS','SPEKTRAFILM_HOST_LOOK_SESSION','SPEKTRAFILM_HOST_LOOK_PARITY','SPEKTRAFILM_HOST_RECORD_LOOK_SOURCES','SPEKTRAFILM_HOST_METADATA_FIXTURE',
    'SPEKTRAFILM_HOST_VIEWER_CHURN','SPEKTRAFILM_HOST_VIEWER_CHURN_RESOLUTION','SPEKTRAFILM_HOST_VIEWER_TELEMETRY_SECONDS','SPEKTRAFILM_HOST_EXPORT_INTERRUPTION',
    'SPEKTRAFILM_HOST_NATIVE_VIEWER_BASELINE','SPEKTRAFILM_HOST_OTHER_CATALOG',
    'SPEKTRAFILM_HOST_NATIVE_LIFETIME',
    'SPEKTRAFILM_HOST_SESSION','SPEKTRAFILM_HOST_CALIBRATION','SPEKTRAFILM_HOST_CALIBRATED_VIEWER_ANALYSIS','SPEKTRAFILM_HOST_ORIGINAL_AVAILABILITY_PROBE','SPEKTRAFILM_HOST_ORIGINAL_REPLACEMENT',
    'SPEKTRAFILM_HOST_NATIVE_DEVELOPMENT_DEADLINE','SPEKTRAFILM_HOST_DEVICE_LOSS','SPEKTRAFILM_HOST_DEVELOPMENT_LEASE'
)
$prior=@{}
foreach($name in $names){$prior[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
$testError=$null
$captureOneDirectory=Split-Path -LiteralPath (Resolve-Path -LiteralPath $CaptureOnePath).ProviderPath
try {
    if ($ApprovedConcurrentCatalogs) {
        # Native commands may save their effective recipe even when test property notifications are suppressed.
        $recipeFixtureName='Spektrafilm QA '+[guid]::NewGuid().ToString('N').Substring(0,12)
        $recipeFixturePath=Join-Path $nativeRecipes ($recipeFixtureName+'.xml')
        $template=$recipeHashes.Keys | Where-Object { $_ -like '*.xml' } | Sort-Object | Select-Object -First 1
        if (!$template) { throw 'A verified native XML recipe template is required for the catalog Export fixture.' }
        [IO.File]::Copy((Join-Path $recipeBackup $template), $recipeFixturePath, $false)
        $catalogRecipeFixture=$recipeFixturePath
        [IO.File]::WriteAllText((Join-Path $folder 'catalog-export-recipe.txt'), $recipeFixtureName)
    }
    $env:DOTNET_STARTUP_HOOKS=if($OrdinaryLaunchOnly){$null}elseif($ViewerNativeBaseline){$testHook}else{(Join-Path $runtime 'NativePanel.dll')+';'+$testHook}
    $env:SPEKTRAFILM_ROOT=$runtime
    $env:SPEKTRAFILM_CATALOG=$catalog
    $env:SPEKTRAFILM_DATA_ROOT=$folder
    $env:SPEKTRAFILM_PANEL_LOG=Join-Path $folder 'panel.log'
    $env:SPEKTRAFILM_HOST_SMOKE=$folder
    $env:SPEKTRAFILM_HOST_SMOKE_COLOR_MATRIX=if($NativeInputProfileAvailability){'input-availability'}elseif($ViewerCropProfile){'profile-crop'}elseif($NativeSourceMutations){'source-mutations'}elseif($ColorMatrix){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_VIEWER_STRESS=if($ViewerStress){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_CALIBRATED_VIEWER_ANALYSIS=if($CalibratedViewerAnalysis){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_VIEWER_TOOLS=if($NativeProofingProfiles){'profiles'}elseif($NativeViewerTools){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_VIEWER_CACHE_ALLOWANCE=if($NativePrintCacheSources){'print-sources'}elseif($ViewerCacheAllowance){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_PANEL_INVENTORY=if($PanelInventory){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_EFFECT_EXPORT=if($NativeRetrySourceApproval){'retry-source-approval'}elseif($NativeDeliveryProfileApproval){'delivery-approval'}elseif($NativeExportSelection){'selection'}elseif($NativeEffectExportMatrix){'matrix'}elseif($NativeEffectClone){'clone'}elseif($NativeEffectGrain){'grain'}elseif($NativeEffectCompression){'compression'}elseif($NativeEffectOutputProfiles){'profiles'}elseif($NativeEffectFolders){'folders'}elseif($NativeEffectPanelModes){'panel-modes'}elseif($NativeEffectSourceRevision){'source-revision'}elseif($NativeEffectMaskedSource){'masked-source'}elseif($NativeEffectProfileSidecars){'profile-sidecars'}elseif($NativeEffectRecipeRestart){'recipe-restart'}elseif($NativeWideOpticsLarge){'wide-optics-large'}elseif($NativeWideOpticsExport){'wide-optics'}elseif($NativeCrossRecipeTokens){'cross-recipe-tokens'}elseif($NativeEffectRecipeDestination){'recipe-destination'}elseif($NativeEffectInputSharpening){'input-sharpening'}elseif($NativeEffectWatermark){'watermark'}elseif($NativeEffectExport){'1'}else{$null}
    if ($NativeMultiRecipeExport) {
        $env:SPEKTRAFILM_HOST_NATIVE_EFFECT_EXPORT=if($NativeBatchOverwriteCrash){'batch-overwrite-crash'}elseif($NativeMultiRecipeCrash){'multi-recipe-crash'}elseif($NativeMixedRecipeCollisions){'mixed-recipe-collisions'}elseif($NativeRecipePreparationStop){'recipe-preparation-stop'}elseif($NativeMultiRecipeSharedTokens){'multi-recipe-shared-tokens'}elseif($NativeMultiRecipeSmoke){'multi-recipe-smoke'}else{'multi-recipe'}
    }
    $env:SPEKTRAFILM_HOST_MOVED_LOOK_BACKUP=$SavedLooksBackup
    $env:SPEKTRAFILM_EXPECTED_CONTROL_INVENTORY=Join-Path $root 'qa\panel-controls.json'
    $env:SPEKTRAFILM_SHOW_TOOL=if($ShowTool){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_PROOF_TEST=if($NativeSettingsConfig -and !$CatalogIsolation -and !$ViewerLayouts -and !$DurableSliderEdits -and !$MetadataFixtureRoot -and !$ViewerChurn -and !$ConcurrentCatalogs){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_CATALOG_ISOLATION=if($NativeLookClipboard){'look-clipboard'}elseif($NativeAdjustmentClipboardModel){'native-clipboard-model'}elseif($CatalogIsolation){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_QUICK_LOOK=if($NativeQuickLook){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_INDEPENDENT_OPTICS=if($NativeIndependentOptics){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_RADIAL_OPTICS_SOURCE=$RadialOpticsSource
    $env:SPEKTRAFILM_HOST_VIEWER_LAYOUTS=if($ViewerLayouts){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_FLOATING_WORKSPACE=if($FloatingWorkspaceLayout){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_TOOL_HEADER=if($NativeToolHeader){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_WORKSPACE_SWITCH=if($NativeWorkspaceSwitch){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_WORKSPACE_ORDER=$workspaceFixtureName
    $env:SPEKTRAFILM_HOST_NATIVE_TAB_REMOVAL=if($NativeTabRemoval){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_TAB_REVEAL_ONLY=if($NativeTabRemoval -and $SkipRestart){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_DURABLE_EDITS=if($DurableSliderEdits){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_JOURNAL_SAVES=if($JournalLookSaves){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_LOOSE_LOOK_SAVES=if($LooseLookSaves){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_DURABLE_VIEWER=if($ViewerDuringDurableEdits){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_LOOK_BATCH=if($NativeLookBatchCrash){'crash'}elseif($NativeLookBatch){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_SLIDER_INTERACTION=if($NativeSliderInteraction){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_GRAIN_RECOVERY=if($NativeGrainRecovery){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_OPTICAL_AVAILABILITY=if($NativeOpticalAvailability){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_BATCH_EXPORT=if($NativeNumberedBatchCrash){'numbered-crash'}elseif($NativeBatchExportCrash){'crash'}elseif($NativeBatchRecipeSnapshot){'recipe-snapshot'}elseif($NativeBatchExport){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_VARIANT_LINEAGE=if($NativeVariantLineage){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_SUPPORT_DIAGNOSTICS=if($NativeExportReconnect){'export-reconnect'}elseif($NativeSupportDiagnostics){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_LOOK_SESSION=if($NativeLookSession){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_LOOK_PARITY=$NativeLookParityDirectory
    $env:SPEKTRAFILM_HOST_RECORD_LOOK_SOURCES=if($RecordNativeLookSources){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_METADATA_FIXTURE=if($MetadataFixtureRoot){$MetadataFixtureRoot}else{$null}
    $env:SPEKTRAFILM_HOST_VIEWER_CHURN=if($ViewerChurn){[string]$ViewerChurn}else{$null}
    $env:SPEKTRAFILM_HOST_VIEWER_CHURN_RESOLUTION=if($ViewerChurn){$ViewerChurnResolution}else{$null}
    $env:SPEKTRAFILM_HOST_VIEWER_TELEMETRY_SECONDS=if($ViewerTelemetrySeconds){[string]$ViewerTelemetrySeconds}else{$null}
    $env:SPEKTRAFILM_HOST_EXPORT_INTERRUPTION=$NativeExportInterruption
    $env:SPEKTRAFILM_HOST_NATIVE_LIFETIME=if($NativeLifetimeCycles){[string]$NativeLifetimeCycles}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_VIEWER_BASELINE=if($ViewerNativeBaseline){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_OTHER_CATALOG=if($ConcurrentCatalogs){$fixtureCatalogs[1]}else{$null}
    $env:SPEKTRAFILM_ADDITIONAL_CATALOGS=if($ApprovedConcurrentCatalogs){$approvedCatalogPlan.AdditionalJson}else{$null}
    $env:SPEKTRAFILM_HOST_INACTIVE_VIEWER=if($ViewerInactiveRetention){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_SESSION=$sessionDatabase
    $env:SPEKTRAFILM_HOST_CALIBRATION=$fixtureChart
    $env:SPEKTRAFILM_HOST_ALPHA_FIXTURE=$fixtureAlpha
    $env:SPEKTRAFILM_HOST_ORIGINAL_AVAILABILITY_PROBE=if($OriginalAvailabilityProbe){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_ORIGINAL_REPLACEMENT=if($NativeOriginalReplacement){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_NATIVE_DEVELOPMENT_DEADLINE=if($NativeDevelopmentDeadline){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_DEVELOPMENT_LEASE=if($DevelopmentLeaseFixtureDirectory){'1'}else{$null}
    $env:SPEKTRAFILM_HOST_DEVICE_LOSS=if($DeviceLossFixtureDirectory){'1'}else{$null}
    $phases=if($OrdinaryLaunchOnly){@()}elseif($NativeLookClipboard){@('A-first','B-first')}elseif($CatalogIsolation){@('A-first','B-first','A-restart','B-restart')}elseif($NativeTabRemoval -and !$SkipRestart){@('first','restart','restore-tab')}elseif($SkipRestart -or $ViewerLayouts){@('first')}else{@('first','restart')}
    if (!$OrdinaryLaunchOnly -and !$SkipRestart -and !$CatalogIsolation -and !$ViewerLayouts -and !$DurableSliderEdits) { [IO.File]::WriteAllText((Join-Path $folder 'verify-grain-restart.marker'), 'test only') }
    if ($RadialOpticsSource) { $phases=@('first') }
    if ($NativeExportInterruption -eq 'RecoveredCounter') { $phases=@('first','counter','restart') }
    if ($NativeExportInterruption -eq 'GpuQueue') {
        $phases=@('first')
        $peer=Get-Item -LiteralPath (Join-Path $root 'tests/renderer/bin/Release/net8.0/RendererContracts.exe')
        [IO.File]::WriteAllText((Join-Path $folder 'gpu-queue-peer.txt'), $peer.FullName)
    }
    foreach($phase in $phases){
        [IO.File]::WriteAllText((Join-Path $folder 'phase.txt'),$phase)
        if($phase -ne $phases[0]){Start-Sleep -Seconds 10}
        if($NativeTabRemoval){$env:SPEKTRAFILM_SHOW_TOOL=if($phase -eq 'restore-tab'){'1'}else{$null}}
        if($CatalogIsolation){$catalog=$fixtureCatalogs[[int]($phase.StartsWith('B'))]}
        $env:SPEKTRAFILM_CATALOG=$catalog
        $phaseStarted=[DateTime]::UtcNow
        $env:SPEKTRAFILM_LAUNCH_ID=[Guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllText((Join-Path $folder ($phase+'.launch')), $env:SPEKTRAFILM_LAUNCH_ID)
        # This is an interactive host UI integration test, not a background helper.
        $process=Start-Process -FilePath $CaptureOnePath -WorkingDirectory $captureOneDirectory -ArgumentList ('"'+$catalog+'"') -WindowStyle $LaunchWindowStyle -PassThru
        [IO.File]::WriteAllText((Join-Path $folder ($phase+'.pid')),[string]$process.Id)
        try {
            $status=Join-Path (Join-Path $folder 'Launch status') ($env:SPEKTRAFILM_LAUNCH_ID+'.json')
            if (!$ViewerNativeBaseline) {
                $ready=Wait-SpektrafilmPanel $process $status $env:SPEKTRAFILM_LAUNCH_ID 90
                $ready | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $folder ($phase+'.ready.json'))
            }
            $deadline=[DateTime]::UtcNow.AddMinutes($(if($ViewerTelemetrySeconds){$ViewerTelemetrySeconds / 60 + 4}elseif($ViewerChurn -or $NativeLifetimeCycles -or $ViewerDuringDurableEdits){10}elseif($NativeDevelopmentDeadline){6}elseif($ApprovedConcurrentCatalogs){2}else{4}))
            $result=Join-Path $folder ($phase+'.passed')
            $failure=Join-Path $folder 'failed.txt'
            while(!(Test-Path -LiteralPath $result)){
                if(Test-Path -LiteralPath $failure){throw ([IO.File]::ReadAllText($failure))}
                if($process.HasExited -and !(Test-Path -LiteralPath $result)){throw "Test Capture One exited early: $($process.ExitCode)"}
                if([DateTime]::UtcNow -gt $deadline){throw "Timed out. Inspect $folder"}
                Start-Sleep -Milliseconds 500
                $process.Refresh()
            }
            Get-Content -LiteralPath $result
            if (($NativeVariantLineage -or $NativeWorkspaceOrder -or ($NativeTabRemoval -and !$SkipRestart) -or
                (($NativeEffectRecipeRestart -or ($NativeIndependentOptics -and !$RadialOpticsSource)) -and $phase -eq 'first')) -and !$process.HasExited) {
                # Capture One owns persistence of its catalog settings and variants.
                if (!$process.CloseMainWindow() -or !$process.WaitForExit(20000) -or $process.ExitCode -ne 0) {
                    throw 'Capture One did not finish a clean close of the disposable catalog.'
                }
            }
        } finally {
            # Deliberate crash/restart test of this newly launched disposable process.
            # No pre-existing Capture One process can reach this branch.
            if(!$process.HasExited){Stop-Process -Id $process.Id}
            $process.WaitForExit()
            $process.Dispose()
            # The handle can signal before Windows stops enumerating the host.
            $settle=[DateTime]::UtcNow.AddSeconds(8)
            while ([DateTime]::UtcNow -lt $settle -and (Get-Process CaptureOne -ErrorAction SilentlyContinue)){
                Start-Sleep -Milliseconds 100
            }
            Clear-TestCrashMarkers $phaseStarted $phase
            Remove-CatalogRecipeFixture
            Test-NativeRecipeHashes $phase
        }
    }
    if ($NativeVariantLineage) {
        Confirm-CatalogIsIdle $catalog
        $native = Get-Content -Raw -LiteralPath (Join-Path $folder 'native-variant-lineage.json') | ConvertFrom-Json
        $variant = [guid]$native.NewVariant
        $relocated = Join-Path $folder 'Relocated.cocatalogdb'
        Copy-Item -LiteralPath $catalog -Destination $relocated
        $relocatedHash = (Get-FileHash -LiteralPath $relocated).Hash
        $unproven = $null
        try { Confirm-RelatedCatalogs $preVariantBackup $relocated ([guid[]]@($variant)) }
        catch { $unproven = $_.Exception.Message }
        if ($unproven -notmatch 'does not uniquely identify') { throw 'The new variant was expected to be absent from the original SQLite backup.' }
        $prepared = Prepare-SpektrafilmCatalog $relocated (Join-Path $runtimeSource 'Restore-SpektrafilmCatalog.ps1') -AcceptUpdated
        $preparedManifest = Read-LookRecoveryManifest ($prepared + '.manifest.json')
        $origin = @(Get-CatalogLookFiles $folder (Get-CatalogKey $catalog))
        $restored = @(Get-CatalogLookFiles $folder (Get-CatalogKey $relocated))
        foreach ($entry in @("Variant looks/$($variant.ToString('N')).json", "Look recovery/$($variant.ToString('N')).identity.json")) {
            $before = @($origin | Where-Object Relative -CEQ $entry)
            $after = @($restored | Where-Object Relative -CEQ $entry)
            if ($before.Count -ne 1 -or $after.Count -ne 1 -or
                (Get-CatalogLookEntryHash $before[0]) -ne (Get-CatalogLookEntryHash $after[0])) {
                throw "Native relocation did not keep the exact saved bytes for $entry"
            }
        }
        if (!$preparedManifest -or $preparedManifest.files.Count -lt 2 -or
            (Get-FileHash -LiteralPath $relocated).Hash -ne $relocatedHash -or (Get-FileHash -LiteralPath $catalog).Hash -ne $relocatedHash) {
            throw 'Relocation changed the native database or did not back up the migrated look.'
        }
        $evidence = @{variant=$variant; oldBackup=$preVariantBackup; newBackup=$prepared; catalogSha256=$relocatedHash;
            previouslyUnverifiable=$unproven; restoredFiles=$restored.Count}
        [IO.File]::WriteAllText((Join-Path $folder 'native-older-backup-relocation.json'), ($evidence | ConvertTo-Json -Compress))
        Write-Output 'PASS native relocation carried the look of a variant created after the original catalog backup.'
    }
    if($CheckOrdinaryLaunch -or $OrdinaryLaunchOnly){
        if (!$OrdinaryLaunchOnly) { Start-Sleep -Seconds 10 }
        $phaseStarted=[DateTime]::UtcNow
        [Environment]::SetEnvironmentVariable('DOTNET_STARTUP_HOOKS',$null,'Process')
        $env:SPEKTRAFILM_LAUNCH_ID=[Guid]::NewGuid().ToString('N')
        $status=Join-Path (Join-Path $folder 'Launch status') ($env:SPEKTRAFILM_LAUNCH_ID+'.json')
        $process=Start-Process -FilePath $CaptureOnePath -WorkingDirectory $captureOneDirectory -ArgumentList ('"'+$catalog+'"') -WindowStyle $LaunchWindowStyle -PassThru
        $ordinary=[ordered]@{status='failed'; pid=$process.Id; hostVersion=$hostVersion; startupHook=$false;
            windowStyle=$LaunchWindowStyle; startedUtc=$phaseStarted.ToString('o'); finishedUtc=$null; sawCatalogWindow=$false;
            exitCode=$null; failure=$null; sourceCatalogUnchanged=$false; duplicateLaunch=$null; fixtureTerminated=$false}
        try {
            $deadline=[DateTime]::UtcNow.AddSeconds(90)
            do {
                $process.Refresh()
                if($process.HasExited){throw "Ordinary Capture One exited before opening the test catalog (exit $($process.ExitCode))."}
                $title=$process.MainWindowTitle
                if($title -like '*Host Smoke*'){$ordinary.sawCatalogWindow=$true; break}
                if([DateTime]::UtcNow -gt $deadline){throw "Ordinary Capture One did not open the disposable catalog. Last title: $title"}
                Start-Sleep -Milliseconds 300
            } while($true)
            $failure=$null
            try { Wait-SpektrafilmPanel $process $status $env:SPEKTRAFILM_LAUNCH_ID 2 | Out-Null } catch { $failure=$_.Exception.Message }
            if($failure -notlike '*did not report the Spektrafilm startup hook*' -or (Test-Path -LiteralPath $status)){
                throw "Ordinary launch unexpectedly reported startup state: $failure"
            }
            if ($NativeLauncherBusyGuard) {
                $launcher = Join-Path $root 'Start-Spektrafilm.ps1'
                $busyData = Join-Path $folder 'busy-launch-data'
                $check = [Diagnostics.ProcessStartInfo]::new()
                $check.FileName = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
                $check.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $launcher +
                    '" -CaptureOnePath "' + $CaptureOnePath + '" -CatalogPath "' + $catalog + '" -UserDataDirectory "' + $busyData + '"'
                $check.UseShellExecute = $false
                $check.CreateNoWindow = $true
                $check.RedirectStandardOutput = $true
                $check.RedirectStandardError = $true
                $before = @(Get-Process -Name CaptureOne | Select-Object -ExpandProperty Id)
                $elapsed = [Diagnostics.Stopwatch]::StartNew()
                $secondLaunch = [Diagnostics.Process]::Start($check)
                try {
                    $stdout = $secondLaunch.StandardOutput.ReadToEndAsync()
                    $stderr = $secondLaunch.StandardError.ReadToEndAsync()
                    if (!$secondLaunch.WaitForExit(10000)) {
                        $secondLaunch.Kill()
                        throw 'The launcher did not reject the open catalog promptly.'
                    }
                    $process.Refresh()
                    $after = @(Get-Process -Name CaptureOne -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
                    $ordinary.duplicateLaunch = [ordered]@{
                        exitCode=$secondLaunch.ExitCode; milliseconds=[math]::Round($elapsed.Elapsed.TotalMilliseconds)
                        message=$stderr.GetAwaiter().GetResult().Trim(); output=$stdout.GetAwaiter().GetResult().Trim()
                        originalStillOpen=!$process.HasExited; sameProcessSet=!([bool](Compare-Object $before $after))
                        dataCreated=Test-Path -LiteralPath $busyData
                    }
                    $result = $ordinary.duplicateLaunch
                    if ($result.exitCode -ne 1 -or $result.message -notlike '*Capture One is already running*' -or
                        !$result.originalStillOpen -or !$result.sameProcessSet -or $result.dataCreated) {
                        throw 'The second launcher did not preserve the running Capture One session.'
                    }
                    Write-Output 'PASS launcher leaves the open Capture One catalog, process set and backup data intact.'
                } finally { $secondLaunch.Dispose() }
            } elseif (!$process.CloseMainWindow() -or !$process.WaitForExit(20000) -or $process.ExitCode -ne 0) {
                throw 'Ordinary Capture One did not finish a clean close of the disposable catalog.'
            }
            $message="PASS ordinary Capture One opened $title without a Spektrafilm startup report."
            [IO.File]::WriteAllText((Join-Path $folder 'ordinary.passed'),$message)
            $ordinary.status='passed'
            Write-Output $message
        } catch {
            $ordinary.failure=$_.Exception.Message
            throw
        } finally {
            if (!$process.HasExited) {
                Stop-Process -Id $process.Id
                $process.WaitForExit()
                $ordinary.fixtureTerminated=$true
            }
            $ordinary.exitCode=$process.ExitCode
            $process.Dispose()
            $ordinary.finishedUtc=[DateTime]::UtcNow.ToString('o')
            $ordinary.sourceCatalogUnchanged=(Get-FileHash -LiteralPath $source).Hash -eq $sourceHash
            $ordinary | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $folder 'ordinary-launch.json') -Encoding utf8
            Clear-TestCrashMarkers $phaseStarted 'ordinary'
        }
    }
    if((Get-FileHash -LiteralPath $source).Hash -ne $sourceHash){throw 'Source catalog changed unexpectedly.'}
    foreach ($profilePath in $originalProfileHashes.Keys) {
        if ((Get-FileHash -LiteralPath $profilePath).Hash -ne $originalProfileHashes[$profilePath]) { throw 'A source catalog ICC sidecar changed unexpectedly.' }
    }
    if ($originalProfileHashes.Count) { Write-Output 'PASS original ICC profile files verified after the disposable fixture.' }
    if($fixtureChart -and ((Get-FileHash -LiteralPath $fixtureChart).Hash -ne $chartHash -or
        (Get-FileHash -LiteralPath $chartSource.FullName).Hash -ne $chartHash)){throw 'Calibration DNG changed unexpectedly.'}
} catch {
    $testError=$_
    throw
} finally {
    try {
        Remove-CatalogRecipeFixture
        if ($NativeSettingsConfig) { Restore-TestCatalogPreferences $profile $backup $fixtureCatalogs $folder ([bool]$ConcurrentCatalogs) ([bool]($NativeWorkspaceSwitch -or $NativeWorkspaceOrder -or $NativeTabRemoval)) }
        foreach ($name in $workspaceFixtureNames) {
            $fixturePath=Join-Path $workspaceRoot.FullName ($name+'.xml')
            if (Test-Path -LiteralPath $fixturePath) {
                $fixture=Get-Item -LiteralPath $fixturePath -Force
                if ($fixture.FullName -cne $fixturePath -or $fixture.Directory.FullName -cne $workspaceRoot.FullName -or
                    $fixture.PSIsContainer -or ($fixture.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    $workspaceHashes.ContainsKey($fixture.Name) -or $fixture.Name -cne ($name+'.xml')) {
                    throw 'The new workspace file could not be verified for cleanup.'
                }
                Remove-Item -LiteralPath $fixture.FullName
            }
        }
        Test-NativeWorkspaceFiles
        if ($MetadataFixtureRoot) { Test-FixtureRawFiles $MetadataFixtureRoot $metadataMarker }
    } catch {
        if ($null -eq $testError) { throw }
        Write-Warning "The host test and its recent catalog cleanup both failed. Preferences backup retained. $($_.Exception.Message)"
    } finally {
        foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$prior[$name],'Process')}
        Write-Output "Host evidence directory: $folder"
    }
}
Write-Output "Host test passed; source catalog unchanged. Evidence: $folder"
