# Launcher organization lives outside Capture One documents and stored looks.
function ConvertTo-LauncherDocumentPath([string] $Path) {
    if (!$Path -or $Path -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\]+\\[^\\]+\\)' -or
        $Path -match '[\x00-\x1f"<*>?|]' -or $Path.StartsWith('\\.\')) { return }
    try {
        $full = [IO.Path]::GetFullPath($Path)
        if ([IO.Path]::GetExtension($full) -in '.cocatalogdb', '.cosessiondb' -and $full.Substring(2) -notmatch ':') { $full }
    } catch [ArgumentException] {} catch [NotSupportedException] {} catch [IO.PathTooLongException] {}
}

function Get-NativeLauncherRecents([string] $LocalData, [string] $Version) {
    if ($Version -notmatch '^\d+(\.\d+){2,3}$') { return }
    $folder = Join-Path $LocalData 'Capture_One'
    $config = Get-ChildItem -LiteralPath $folder -Directory -Filter 'CaptureOne_StrongName_*' -ErrorAction SilentlyContinue |
        ForEach-Object { Get-Item -LiteralPath (Join-Path $_.FullName "$Version\user.config") -ErrorAction SilentlyContinue } |
        Where-Object { $_.Length -le 4MB } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$config) { return }
    try {
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.MaxCharactersInDocument = 4MB
        $stream = [IO.File]::Open($config.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            $reader = [Xml.XmlReader]::Create($stream, $settings)
            try {
                $document = [xml]::new()
                $document.Load($reader)
            } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
        $root = "//setting[@name='DocumentManagerSettings']/value/DocumentManagerSettings"
        foreach ($list in @('LastOpenDocumentList/string','RecentlyUsedDocuments/internalList/string')) {
            foreach ($entry in $document.SelectNodes("$root/$list")) {
                ConvertTo-LauncherDocumentPath $entry.InnerText
            }
        }
    } catch [IO.IOException] {} catch [UnauthorizedAccessException] {} catch [Xml.XmlException] {}
}

function Read-LauncherCatalogState([string] $File) {
    $entries = @{}
    if (![IO.File]::Exists($File)) { return $entries }
    if ((Get-Item -LiteralPath $File).Length -gt 1MB) { throw 'The project list is too large to open.' }
    $state = [IO.File]::ReadAllText($File) | ConvertFrom-Json
    if (!$state -or $state.Version -ne 1 -or @($state.Catalogs).Count -gt 128) {
        throw 'The saved project list could not be read.'
    }
    foreach ($entry in $state.Catalogs) {
        $path = ConvertTo-LauncherDocumentPath $entry.Path
        if ($path -and !$entries.ContainsKey($path)) {
            $entries[$path] = [pscustomobject]@{
                Path = $path
                Pinned = $entry.Pinned -eq $true
                Hidden = $entry.Hidden -eq $true
                Opened = [long]$entry.Opened
                Updated = [long]$entry.Updated
            }
        }
    }
    return $entries
}

function Set-LauncherCatalog([string] $File, [string] $Path,
    [ValidateSet('Add','Opened','Pin','Unpin','Remove')][string] $Action) {
    $path = ConvertTo-LauncherDocumentPath $Path
    if (!$path) { throw 'Choose a Capture One project (.cocatalogdb or .cosessiondb).' }
    $lease = [Threading.Mutex]::new($false, 'Local\Spektrafilm.Catalogs')
    $held = $false
    try {
        try { $held = $lease.WaitOne(2000) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (!$held) { throw 'The project list is busy. Try again.' }
        $entries = Read-LauncherCatalogState $File
        $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        $previous = $entries[$path]
        $entry = [pscustomobject]@{
            Path = $path
            Pinned = ($Action -eq 'Pin' -or ($previous.Pinned -and $Action -notin 'Unpin','Remove'))
            Hidden = $Action -eq 'Remove'
            Opened = if ($Action -eq 'Opened') { $now } elseif ($Action -ne 'Remove') { [long]$previous.Opened } else { 0L }
            Updated = $now
        }
        $entries[$path] = $entry
        $catalogs = @($entries.Values | Sort-Object -Property @{Expression='Pinned';Descending=$true},
            @{Expression='Updated';Descending=$true}, 'Path' | Select-Object -First 128)
        if ($catalogs.Path -notcontains $path) { throw 'The project list is full. Unpin a project and try again.' }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($File))
        $temporary = $File + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        try {
            $json = [ordered]@{Version=1;Catalogs=$catalogs} | ConvertTo-Json -Depth 4
            [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
            if ([IO.File]::Exists($File)) {
                [IO.File]::Replace($temporary, $File, [NullString]::Value)
            } else { [IO.File]::Move($temporary, $File) }
        } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
    } finally {
        if ($held) { $lease.ReleaseMutex() }
        $lease.Dispose()
    }
}

function Get-LauncherCatalogs([string] $File, [string[]] $NativePaths,
    [ValidateSet('All','RecentCatalogs','RecentSessions','Pinned')][string] $Filter = 'All', [string] $Search = '') {
    $entries = Read-LauncherCatalogState $File
    $nativeOrder = @{}
    foreach ($nativePath in $NativePaths) {
        $path = ConvertTo-LauncherDocumentPath $nativePath
        if (!$path -or $nativeOrder.ContainsKey($path)) { continue }
        $nativeOrder[$path] = $nativeOrder.Count + 1
        if (!$entries.ContainsKey($path)) {
            $entries[$path] = [pscustomobject]@{Path=$path; Pinned=$false; Hidden=$false; Opened=0L}
        }
    }
    $searchText = $Search.Trim()
    foreach ($catalog in ($entries.Values | Sort-Object -Property @{Expression={ $Filter -in 'All','Pinned' -and $_.Pinned };Descending=$true},
        @{Expression='Opened';Descending=$true}, @{Expression={ if ($nativeOrder[$_.Path]) { $nativeOrder[$_.Path] } else { [int]::MaxValue } }}, 'Path')) {
        $session = [IO.Path]::GetExtension($catalog.Path) -ieq '.cosessiondb'
        $recent = $catalog.Opened -gt 0 -or $nativeOrder.ContainsKey($catalog.Path)
        if ($catalog.Hidden -or ($Filter -eq 'Pinned' -and !$catalog.Pinned) -or
            ($Filter -eq 'RecentCatalogs' -and (!$recent -or $session)) -or
            ($Filter -eq 'RecentSessions' -and (!$recent -or !$session)) -or
            $catalog.Path.IndexOf($searchText, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
        $name = [IO.Path]::GetFileNameWithoutExtension($catalog.Path)
        $parent = [IO.Path]::GetDirectoryName($catalog.Path)
        $location = if ([IO.Path]::GetFileName($parent) -ieq $name) { [IO.Path]::GetDirectoryName($parent) } else { $parent }
        $drive = [IO.Path]::GetPathRoot($location)
        $folder = [IO.Path]::GetFileName($location)
        $folderLabel = if ($folder) { $folder + '  ' + [char]0x00b7 + '  ' + $drive } else { $drive }
        $opened = $null
        if ($catalog.Opened -gt 0 -and $catalog.Opened -le 253402300799999L) {
            $opened = [DateTimeOffset]::FromUnixTimeMilliseconds($catalog.Opened).LocalDateTime
        }
        [pscustomobject]@{
            Path = $catalog.Path
            Name = $name
            Kind = if ($session) { 'Session' } else { 'Catalog' }
            Location = $location
            FolderLabel = $folderLabel
            Pinned = $catalog.Pinned
            PinLabel = if ($catalog.Pinned) { 'Pinned' } else { '' }
            Detail = if ($opened) { 'Opened ' + $opened.ToString('MMM d, yyyy') }
                elseif ($nativeOrder[$catalog.Path]) { 'Recent in Capture One' } else { 'Added to launcher' }
        }
    }
}

function Show-LauncherCatalogs([string] $Root, [string] $HistoryFile, [string[]] $NativePaths,
    [scriptblock] $Browse, [scriptblock] $ConfirmOpen, [hashtable] $HostChoice) {
    if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
        throw 'Open the catalog launcher from the desktop shortcut or the Start Spektrafilm for Capture One command file.'
    }
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Data
    $window = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $Root 'LauncherCatalogs.xaml')))
    $icon = [Windows.Media.Imaging.BitmapFrame]::Create([uri](Join-Path $Root 'assets\Spektrafilm.ico'))
    $window.Icon = $icon
    $window.FindName('BrandIcon').Source = [Windows.Media.Imaging.BitmapImage]::new([uri](Join-Path $Root 'assets\Spektrafilm.png'))
    $list = $window.FindName('CatalogList')
    $search = $window.FindName('SearchCatalogs')
    $status = $window.FindName('CatalogStatus')
    $empty = $window.FindName('EmptyCatalogs')
    $heading = $window.FindName('CatalogHeading')
    $open = $window.FindName('OpenCatalog')
    $pin = $window.FindName('PinCatalog')
    $remove = $window.FindName('RemoveCatalog')
    $filters = [ordered]@{
        All = $window.FindName('AllCatalogs')
        RecentCatalogs = $window.FindName('RecentCatalogs')
        RecentSessions = $window.FindName('RecentSessions')
        Pinned = $window.FindName('PinnedCatalogs')
    }
    $view = @{Filter='All'; Refreshing=$false; HistoryReadable=$true; History=$HistoryFile; NativePaths=$NativePaths}

    function Update-CatalogActions {
        if ($view.Refreshing) { return }
        $selected = $list.SelectedItem
        $open.IsEnabled = $null -ne $selected
        $pin.IsEnabled = $open.IsEnabled -and $view.HistoryReadable
        $remove.IsEnabled = $pin.IsEnabled
        $pin.Content = if ($selected -and $selected.Row['Pinned']) { 'Unpin' } else { 'Pin' }
        $isSession = $selected -and $selected.Row['Kind'] -eq 'Session'
        $open.Content = if ($isSession) { 'Open Session' } else { 'Open with Spektrafilm' }
        $open.ToolTip = if ($isSession) { "Open this Session with Capture One's native tools." } else { $null }
        $status.Text = if (!$view.HistoryReadable) { 'Saved project list unavailable' }
            elseif ($selected) { [string]$selected.Row['Path'] } else { '' }
        $window.FindName('BrowseCatalog').Content = if ($view.HistoryReadable) { 'Browse' } else { 'Browse and open' }
    }

    function Update-CatalogGrid([string] $SelectPath) {
        if (!$SelectPath -and $list.SelectedItem) { $SelectPath = [string]$list.SelectedItem.Row['Path'] }
        $heading.Text = $filters[$view.Filter].Content
        $view.HistoryReadable = $true
        try {
            $items = @(Get-LauncherCatalogs $view.History $view.NativePaths $view.Filter $search.Text)
        } catch {
            $view.HistoryReadable = $false
            $items = @(Get-LauncherCatalogs '' $view.NativePaths $view.Filter $search.Text)
        }
        $rows = [Data.DataTable]::new()
        foreach ($key in @('Path','Name','Kind','FolderLabel','PinLabel','Detail')) { [void]$rows.Columns.Add($key, [string]) }
        [void]$rows.Columns.Add('Pinned', [bool])
        $index = 0
        foreach ($item in $items) {
            if ($SelectPath -ieq $item.Path) { $index = $rows.Rows.Count }
            [void]$rows.Rows.Add($item.Path, $item.Name, $item.Kind, $item.FolderLabel, $item.PinLabel, $item.Detail, $item.Pinned)
        }
        $view.Refreshing = $true
        try {
            $list.ItemsSource = $rows.DefaultView
            if ($items.Count) { $list.SelectedIndex = $index }
        } finally { $view.Refreshing = $false }
        $empty.Text = if ($items.Count) { '' }
            elseif ($search.Text.Trim()) { 'No projects match your search.' }
            elseif ($view.Filter -eq 'Pinned') { 'Pin a project to keep it here.' }
            elseif ($view.Filter -eq 'RecentSessions') { 'No recent Sessions. Browse to open a Session.' }
            elseif ($view.Filter -eq 'RecentCatalogs') { 'No recent catalogs. Browse to open a catalog.' }
            else { 'Browse to add a Capture One catalog or Session.' }
        Update-CatalogActions
    }

    function Open-SelectedCatalog {
        if (!$list.SelectedItem) { return }
        try {
            $path = [string]$list.SelectedItem.Row['Path']
            & $ConfirmOpen $path
            $window.Tag = $path
            $window.DialogResult = $true
        } catch { $status.Text = $_.Exception.Message }
    }

    $list.Add_SelectionChanged({ Update-CatalogActions })
    $list.Add_MouseDoubleClick({
        param($sender, $event)
        $row = [Windows.Controls.ItemsControl]::ContainerFromElement($list, $event.OriginalSource)
        if ($row -is [Windows.Controls.ListBoxItem]) { Open-SelectedCatalog }
    })
    $search.Add_TextChanged({ Update-CatalogGrid })
    foreach ($filter in $filters.GetEnumerator()) {
        $filter.Value.Tag = $filter.Key
        $filter.Value.Add_Checked({
            param($sender, $event)
            $view.Filter = [string]$sender.Tag
            Update-CatalogGrid
        })
    }
    $open.Add_Click({ Open-SelectedCatalog })
    $window.FindName('CloseLauncher').Add_Click({ $window.Close() })
    $pin.Add_Click({
        $item = $list.SelectedItem
        if (!$item) { return }
        $action = if ($item.Row['Pinned']) { 'Unpin' } else { 'Pin' }
        try {
            Set-LauncherCatalog $view.History $item.Row['Path'] $action
            Update-CatalogGrid $item.Row['Path']
        } catch { $status.Text = $_.Exception.Message }
    })
    $remove.Add_Click({
        if (!$list.SelectedItem) { return }
        try {
            Set-LauncherCatalog $view.History $list.SelectedItem.Row['Path'] Remove
            Update-CatalogGrid
        } catch { $status.Text = $_.Exception.Message }
    })
    $window.FindName('BrowseCatalog').Add_Click({
        try {
            $path = ConvertTo-LauncherDocumentPath (& $Browse $window)
            if (!$path) { return }
            if (!$view.HistoryReadable) {
                & $ConfirmOpen $path
                $window.Tag = $path
                $window.DialogResult = $true
                return
            }
            Set-LauncherCatalog $view.History $path Add
            $filters.All.IsChecked = $true
            $search.Clear()
            Update-CatalogGrid $path
            if ($list.SelectedItem) { $list.ScrollIntoView($list.SelectedItem) }
        } catch { $status.Text = $_.Exception.Message }
    })
    $window.Add_PreviewKeyDown({
        param($sender, $event)
        if ($event.Key -eq 'Escape' -and !$picker.IsDropDownOpen) { $window.Close(); $event.Handled = $true }
        if ($event.Key -eq 'F' -and [Windows.Input.Keyboard]::Modifiers -eq 'Control') {
            [void]$search.Focus()
            $search.SelectAll()
            $event.Handled = $true
        }
    })
    $picker = $window.FindName('HostVersion')
    if ($HostChoice -and $HostChoice.Options.Count -gt 1) {
        $picker.ItemsSource = $HostChoice.Options
        $picker.SelectedItem = $HostChoice.Current
        $picker.Add_SelectionChanged({
            if (!$picker.SelectedItem) { return }
            $HostChoice.Current = $picker.SelectedItem
            $view.NativePaths = $HostChoice.Current.NativePaths
            $view.History = $HostChoice.Current.History
            Update-CatalogGrid
        })
        $window.FindName('HostOptions').Visibility = 'Visible'
    }
    Update-CatalogGrid
    if ($window.ShowDialog() -eq $true) { [string]$window.Tag }
}
