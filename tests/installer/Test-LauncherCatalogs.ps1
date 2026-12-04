[CmdletBinding()]
param([string] $ResultsDirectory, [switch] $Ui)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'LauncherCatalogs.ps1')
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path $repo '.test-results' }
$root = Join-Path ([IO.Path]::GetFullPath($ResultsDirectory)) ('launcher-catalogs-' + [guid]::NewGuid().ToString('N'))
$profile = Join-Path $root 'Capture_One/CaptureOne_StrongName_fixture/16.4.6.2414'
[void][IO.Directory]::CreateDirectory($profile)
$history = Join-Path $root 'catalogs.json'
$first = Join-Path $root 'Pictures/Weekend/Weekend.cocatalogdb'
$second = Join-Path $root 'Archive/Portraits & travel.cocatalogdb'
$third = Join-Path $root 'Client work/Work.cocatalogdb'
$session = Join-Path $root 'Studio.cosessiondb'
$native = Join-Path $profile 'user.config'
$xml = @"
<configuration><setting name="DocumentManagerSettings"><value><DocumentManagerSettings>
<LastOpenDocumentList><string>$first</string></LastOpenDocumentList>
<RecentlyUsedDocuments><internalList>
<string>$first</string><string>$([Security.SecurityElement]::Escape($second))</string>
<string>$session</string><string>relative.cocatalogdb</string>
</internalList></RecentlyUsedDocuments>
</DocumentManagerSettings></value></setting></configuration>
"@
[IO.File]::WriteAllText($native, $xml)
$hash = (Get-FileHash -LiteralPath $native).Hash
$checks = [System.Collections.Generic.List[string]]::new()
function Assert([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw "FAIL $Message" }
    $checks.Add($Message)
}

$recent = @(Get-NativeLauncherRecents $root '16.4.6.2414')
Assert ($recent.Count -eq 4 -and $recent[2] -eq $second -and $recent[3] -eq $session) 'Native profile supplies both document formats and escaped names'
Assert (@(Get-NativeLauncherRecents $root '16.9.1.1').Count -eq 0) 'Profile matches the selected host version'
Assert (@(Get-LauncherCatalogs $history $recent).Count -eq 3) 'Native recents deduplicate without creating a file'
Assert (@(Get-LauncherCatalogs $history $recent RecentCatalogs).Count -eq 2) 'Recent catalogs excludes the Session'
Assert ((Get-LauncherCatalogs $history $recent RecentSessions).Path -eq $session) 'Recent Sessions excludes catalogs'
Assert ((Get-LauncherCatalogs $history $recent RecentSessions).Kind -eq 'Session') 'Session cards identify their document type'
Assert (!(Test-Path -LiteralPath $history)) 'Reading history has no write side effect'
$temporarySession = Join-Path $root 'Studio rehearsal.cosessiondb'
Set-LauncherCatalog $history $temporarySession Opened
Assert ((Get-LauncherCatalogs $history $recent RecentSessions)[0].Path -eq $temporarySession) 'Opening a Session updates its recents'
[IO.File]::Delete($history)
Assert ((ConvertTo-LauncherDocumentPath '\\host\share\Archive.cocatalogdb') -eq '\\host\share\Archive.cocatalogdb') 'Network catalogs are listed without accessing storage'
Assert (!(ConvertTo-LauncherDocumentPath 'C:relative.cocatalogdb')) 'Drive-relative inputs are ignored'
Set-LauncherCatalog $history $third Add
Assert (@(Get-LauncherCatalogs $history $recent RecentCatalogs).Count -eq 2) 'Adding a catalog leaves recents intact until launch'
Set-LauncherCatalog $history $third Pin
Assert ((Get-LauncherCatalogs $history $recent Pinned).Path -eq $third) 'A catalog can be pinned before opening'
Set-LauncherCatalog $history $third.ToUpperInvariant() Opened
Assert (@(Get-LauncherCatalogs $history $recent RecentCatalogs)[0].Path -ieq $third) 'Successful launch updates recents and keeps the pin regardless of path casing'
Set-LauncherCatalog $history $first Remove
Assert (@(Get-LauncherCatalogs $history $recent All | Where-Object Path -eq $first).Count -eq 0) 'Removing a native recent hides it on reload'
Set-LauncherCatalog $history $first Add
Assert ((Get-LauncherCatalogs $history $recent All 'WEEKEND').Location -eq (Join-Path $root 'Pictures')) 'Browsing re-adds a dismissed catalog and search matches case-insensitively'
Set-LauncherCatalog $history $third Unpin
Assert (@(Get-LauncherCatalogs $history $recent Pinned).Count -eq 0) 'Unpinning retains the catalog elsewhere'
Assert ((Get-FileHash -LiteralPath $native).Hash -eq $hash) 'Catalog organization preserves Capture One preferences byte-for-byte'
$future = Join-Path $root 'future.json'
[IO.File]::WriteAllText($future, '{"Version":2,"Catalogs":[]}')
$refused = $false
try { Set-LauncherCatalog $future $first Pin } catch { $refused = $true }
Assert ($refused -and [IO.File]::ReadAllText($future) -eq '{"Version":2,"Catalogs":[]}') 'Existing settings in an unknown format are preserved'

if ($Ui) {
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
    $options = @([pscustomobject]@{Version='16.4.6.2414'; History=$history; NativePaths=$recent},
        [pscustomobject]@{Version='16.9.1.3943'; History=(Join-Path $root 'trial-history.json'); NativePaths=@($second)})
    $hostChoice = @{Options=$options; Current=$options[0]}
    $fixture = @{Error=$null; Started=[DateTime]::UtcNow; CanOpen=$false; Evidence=$root}
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(100)
    $timer.Add_Tick({
        $window = [Windows.PresentationSource]::CurrentSources | ForEach-Object RootVisual |
            Where-Object { $_ -is [Windows.Window] -and $_.IsVisible -and $_.Title -eq 'Halide - a spektrafilm powered plugin for Capture One' } |
            Select-Object -First 1
        if (!$window) {
            if (([DateTime]::UtcNow - $fixture.Started).TotalSeconds -gt 12) {
                $timer.Stop()
                $fixture.Error = 'The catalog launcher did not load.'
                [Windows.Threading.Dispatcher]::CurrentDispatcher.BeginInvokeShutdown('Send')
            }
            return
        }
        $timer.Stop()
        try {
            $list = $window.FindName('CatalogList')
            $search = $window.FindName('SearchCatalogs')
            $open = $window.FindName('OpenCatalog')
            $versionPicker = $window.FindName('HostVersion')
            $versionPicker.Focus() | Out-Null
            $versionPicker.IsDropDownOpen = $true
            $window.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
            $menu = $versionPicker.Template.FindName('PART_Popup', $versionPicker)
            Assert ($menu.IsOpen -and [Math]::Abs($menu.Child.ActualWidth - $versionPicker.ActualWidth) -lt 1) 'Version menu aligns with the full width of the sidebar field'
            $selectedRow = $versionPicker.ItemContainerGenerator.ContainerFromIndex(0)
            Assert ($selectedRow.Template.FindName('Check', $selectedRow).IsVisible) 'The open menu marks the current build'
            $escape = [Windows.Input.KeyEventArgs]::new([Windows.Input.Keyboard]::PrimaryDevice,
                [Windows.PresentationSource]::FromVisual($versionPicker), 0, [Windows.Input.Key]::Escape)
            $escape.RoutedEvent = [Windows.Input.Keyboard]::PreviewKeyDownEvent
            $versionPicker.RaiseEvent($escape)
            $escape.RoutedEvent = [Windows.Input.Keyboard]::KeyDownEvent
            $versionPicker.RaiseEvent($escape)
            Assert (!$versionPicker.IsDropDownOpen -and $window.IsVisible) 'Escape dismisses the version menu and keeps the launcher open'
            $versionPicker.SelectedIndex = 1
            Assert ($hostChoice.Current.Version -eq '16.9.1.3943' -and $list.Items.Count -eq 1 -and $list.SelectedItem.Row['Path'] -eq $second) 'Trial picker reads its own project list'
            $versionPicker.SelectedIndex = 0
            Assert ($hostChoice.Current.Version -eq '16.4.6.2414' -and $list.Items.Count -gt 1) 'Switching back restores the previous version and projects'
            function Click([string] $Control) {
                $window.FindName($Control).RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
            }
            Assert ($list.Items.Count -eq 4) 'Launcher renders both document types and the tracked catalog'
            Assert ($window.WindowStyle -eq 'None' -and $window.FindName('CloseLauncher').IsVisible) 'Custom chrome includes an in-body close button'
            $window.FindName('RecentSessions').IsChecked = $true
            Assert ($list.Items.Count -eq 1 -and $list.SelectedItem.Row['Path'] -eq $session -and $open.Content -eq 'Open Session') 'Session tab and native Open action agree'
            $window.FindName('AllCatalogs').IsChecked = $true
            $window.UpdateLayout()
            $firstCard = $list.ItemContainerGenerator.ContainerFromIndex(0)
            function Has-Text([Windows.DependencyObject] $Parent, [string] $Text) {
                if ($Parent -is [Windows.Controls.TextBlock] -and $Parent.Text -eq $Text) { return $true }
                for ($i=0; $i -lt [Windows.Media.VisualTreeHelper]::GetChildrenCount($Parent); $i++) {
                    if (Has-Text ([Windows.Media.VisualTreeHelper]::GetChild($Parent,$i)) $Text) { return $true }
                }
                return $false
            }
            Assert (Has-Text $firstCard $list.Items[0].Row['Name']) 'Catalog names are painted from the item template'
            $content = $window.Content
            $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new(
                [int]$content.ActualWidth, [int]$content.ActualHeight, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
            $bitmap.Render($content)
            $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
            $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
            $output = [IO.File]::Create((Join-Path $fixture.Evidence 'launcher.png'))
            try { $png.Save($output) } finally { $output.Dispose() }
            $search.Text = 'portraits'
            Assert ($list.Items.Count -eq 1 -and $list.SelectedItem.Row['Path'] -eq $second) 'Search filters the real selection'
            Click 'PinCatalog'
            $window.FindName('PinnedCatalogs').IsChecked = $true
            $search.Clear()
            Assert ($list.Items.Count -eq 1 -and $list.SelectedItem.Row['Path'] -eq $second) 'Pin and Pinned navigation work in the dialog'
            Click 'RemoveCatalog'
            Assert ($list.Items.Count -eq 0 -and !$open.IsEnabled) 'Removing from the list disables Open on an empty filter'
            Click 'BrowseCatalog'
            Assert ($list.SelectedItem.Row['Path'] -eq $second) 'Browse adds and selects a catalog'
            Click 'OpenCatalog'
            Assert ($window.IsVisible -and $window.FindName('CatalogStatus').Text -eq 'Capture One is busy') 'An unavailable launch leaves the list open'
            $fixture.CanOpen = $true
            Click 'OpenCatalog'
        } catch {
            $fixture.Error = $_.Exception
            $window.Close()
        }
    })
    $timer.Start()
    try {
        $selection = Show-LauncherCatalogs $repo $history $recent { $second } {
            if (!$fixture.CanOpen) { throw 'Capture One is busy' }
        } $hostChoice
    } finally { $timer.Stop() }
    if ($fixture.Error) { throw $fixture.Error }
    Assert ($selection -eq $second) 'Open returns the exact catalog path to the launcher'
}
Write-Output ("PASS " + $checks.Count + ' catalog launcher assertions')
Write-Output "Evidence: $root"
