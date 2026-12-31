$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
[xml]$settings = Get-Content (Join-Path $root 'SettingsDialog.xaml') -Raw
[xml]$mainWindow = Get-Content (Join-Path $root 'MainWindow.xaml') -Raw
[xml]$project = Get-Content (Join-Path $root 'JuChuang.csproj') -Raw
$mainCode = Get-Content (Join-Path $root 'MainWindow.xaml.cs') -Raw
$ns = 'http://schemas.microsoft.com/winfx/2006/xaml'

$fontSizes = @{
    '常规' = '15'
    '消息通知' = '15'
    '开机自动启动' = '14'
    '任务栏闪烁' = '14'
    'Windows Toast 通知' = '14'
    '新消息提示音' = '14'
    '免打扰时段' = '14'
    '登录 Windows 后启动 JNest' = '13'
    '有新消息时，JNest 的任务栏图标会闪烁' = '13'
    'JNest 在后台或最小化时弹出系统通知' = '13'
    '收到新消息时，播放 Windows 提示音' = '13'
    '在设定时段内不弹出 Toast 通知和提示音' = '13'
    '开始' = '13'
    '结束' = '13'
    '设置即时生效并自动保存' = '13'
}
$descriptionNames = @(
    '登录 Windows 后启动 JNest'
    '有新消息时，JNest 的任务栏图标会闪烁'
    'JNest 在后台或最小化时弹出系统通知'
    '收到新消息时，播放 Windows 提示音'
    '在设定时段内不弹出 Toast 通知和提示音'
)
$textBlocks = @($settings.SelectNodes("//*[local-name()='TextBlock']"))
foreach ($name in $fontSizes.Keys) {
    $nodes = @($textBlocks | Where-Object { $_.GetAttribute('Text') -eq $name })
    if ($nodes.Count -ne 1) { throw "Expected 1 TextBlock '$name', got $($nodes.Count)" }
    if ($nodes[0].GetAttribute('FontSize') -ne $fontSizes[$name]) {
        throw "Unexpected font size for '$name'"
    }
    if ($name -in $descriptionNames -and
        ($nodes[0].GetAttribute('Foreground') -ne '#596273' -or
         $nodes[0].GetAttribute('Margin') -ne '0,3,0,0')) {
        throw "Unexpected description color/margin for '$name'"
    }
}
foreach ($name in @('DndStartTime','DndEndTime')) {
    $nodes = @($settings.SelectNodes("//*[local-name()='ComboBox']") |
        Where-Object { $_.GetAttribute('Name',$ns) -eq $name })
    if ($nodes.Count -ne 1 -or $nodes[0].GetAttribute('FontSize') -ne '13') {
        throw "Missing 13 DIP time combobox $name"
    }
}
$buttonStyle = @($settings.SelectNodes("//*[local-name()='Style']") |
    Where-Object { $_.GetAttribute('Key',$ns) -eq 'SettingsCloseButtonStyle' })
if ($buttonStyle.Count -ne 1) { throw 'Settings button style missing' }
foreach ($prop in @(@('Width','104'),@('Height','36'),@('FontSize','14'))) {
    $setters = @($buttonStyle[0].SelectNodes("*[local-name()='Setter']") |
        Where-Object { $_.GetAttribute('Property') -eq $prop[0] -and $_.GetAttribute('Value') -eq $prop[1] })
    if ($setters.Count -ne 1) { throw "Settings button $($prop[0]) must be $($prop[1])" }
}
$list = @($mainWindow.SelectNodes("//*[local-name()='ListBox']") |
    Where-Object { $_.GetAttribute('Name',$ns) -eq 'AccountsList' })
if ($list.Count -ne 1) { throw 'Missing AccountsList' }

# The compact selection has its own visual tile; the original expanded Card
# must retain its normal selected background and geometry.
$accountStyle = @($mainWindow.SelectNodes("//*[local-name()='Style']") |
    Where-Object { $_.GetAttribute('Key',$ns) -eq 'AccountItemStyle' })
if ($accountStyle.Count -ne 1) { throw 'Missing AccountItemStyle' }
$itemTemplate = $accountStyle[0].SelectSingleNode(".//*[local-name()='ControlTemplate']")
$selectedCard = @($itemTemplate.SelectNodes("./*[local-name()='ControlTemplate.Triggers']/*[local-name()='Trigger']") |
    Where-Object { $_.GetAttribute('Property') -eq 'IsSelected' -and $_.GetAttribute('Value') -eq 'True' })
if ($selectedCard.Count -ne 1 -or
    @($selectedCard[0].SelectNodes("./*[local-name()='Setter']") |
        Where-Object { $_.GetAttribute('TargetName') -eq 'Card' -and
            $_.GetAttribute('Value') -eq '{StaticResource SelectionBrush}' }).Count -ne 1) {
    throw 'Expanded account selection has changed'
}
$compactTile = @($itemTemplate.SelectNodes(".//*[local-name()='Border']") |
    Where-Object { $_.GetAttribute('Name',$ns) -eq 'CollapsedSelectionTile' })
if ($compactTile.Count -ne 1 -or
    $compactTile[0].GetAttribute('Width') -ne '50' -or
    $compactTile[0].GetAttribute('Height') -ne '50' -or
    $compactTile[0].GetAttribute('CornerRadius') -ne '12' -or
    $compactTile[0].GetAttribute('BorderThickness') -ne '0' -or
    $compactTile[0].GetAttribute('Visibility') -ne 'Collapsed' -or
    $compactTile[0].GetAttribute('SnapsToDevicePixels') -ne 'True' -or
    $compactTile[0].GetAttribute('UseLayoutRounding') -ne 'True') {
    throw 'Missing 50-DIP borderless collapsed-only selection tile'
}
$collapsedTriggers = @($itemTemplate.SelectNodes("./*[local-name()='ControlTemplate.Triggers']/*[local-name()='DataTrigger']") |
    Where-Object { $_.GetAttribute('Binding') -match 'IsSidebarCollapsed' })
if ($collapsedTriggers.Count -ne 1) { throw 'Missing collapsed selection override' }
if (@($collapsedTriggers[0].SelectNodes("./*[local-name()='Setter']") |
    Where-Object { $_.GetAttribute('TargetName') -eq 'Card' -and
        $_.GetAttribute('Property') -eq 'Background' -and
        $_.GetAttribute('Value') -eq 'Transparent' }).Count -ne 1 -or
    @($collapsedTriggers[0].SelectNodes("./*[local-name()='Setter']") |
    Where-Object { $_.GetAttribute('TargetName') -eq 'CollapsedSelectionTile' -and
        $_.GetAttribute('Property') -eq 'Visibility' -and
        $_.GetAttribute('Value') -eq 'Visible' }).Count -ne 1) {
    throw 'Collapsed tile visibility and large-card override must be paired'
}
# A ControlTemplate's IsSelected and IsMouseOver are properties of the templated
# ListBoxItem. Do not use FindAncestor=ListBoxItem inside trigger bindings.
$tileSelectedSetters = @($selectedCard[0].SelectNodes("./*[local-name()='Setter']") |
    Where-Object { $_.GetAttribute('TargetName') -eq 'CollapsedSelectionTile' })
if ($tileSelectedSetters.Count -ne 1 -or
    @($tileSelectedSetters | Where-Object {
        $_.GetAttribute('Property') -eq 'Background' -and
        $_.GetAttribute('Value') -eq '{StaticResource SelectionBrush}'
    }).Count -ne 1) {
    throw 'Collapsed selected tile is not bound to owning ListBoxItem.IsSelected'
}
$hoverTrigger = @($itemTemplate.SelectNodes("./*[local-name()='ControlTemplate.Triggers']/*[local-name()='Trigger']") |
    Where-Object { $_.GetAttribute('Property') -eq 'IsMouseOver' -and $_.GetAttribute('Value') -eq 'True' })
if ($hoverTrigger.Count -ne 1 -or
    @($hoverTrigger[0].SelectNodes("./*[local-name()='Setter']") |
        Where-Object { $_.GetAttribute('TargetName') -eq 'CollapsedSelectionTile' -and
            $_.GetAttribute('Property') -eq 'Background' -and
            $_.GetAttribute('Value') -eq '#E9EDF5' }).Count -ne 1) {
    throw 'Collapsed tile hover state missing'
}
if (@($itemTemplate.SelectNodes("./*[local-name()='ControlTemplate.Triggers']/*[local-name()='MultiDataTrigger']")).Count -ne 0) {
    throw 'Unreliable ancestor-binding collapsed selection triggers reintroduced'
}

foreach ($gesture in @('PreviewMouseRightButtonDown', 'PreviewMouseRightButtonUp')) {
    if ($list[0].GetAttribute($gesture) -ne 'AccountsList_IgnoreRightClick') {
        throw "Right-click guard missing for $gesture"
    }
}
if ($mainCode -notmatch '(?s)void\s+AccountsList_IgnoreRightClick\s*\([^)]*\)\s*\{\s*if\s*\(AccountSelectionInputPolicy\.ShouldSuppress\(e\.ChangedButton\)\)\s*e\.Handled\s*=\s*true;\s*\}') {
    throw 'Stable account right-click handler no longer applies input policy'
}
# Settings is a single natural-height page: no hidden overflow or nested scroll bars.
if ($settings.DocumentElement.GetAttribute('SizeToContent') -ne 'Height') { throw 'Settings window must fit its content' }
if ($settings.OuterXml -match '<ScrollViewer|<ScrollBar|JNestSettingsScroll') { throw 'Settings must not contain a scrollbar' }
if (@($textBlocks | Where-Object { $_.GetAttribute('Text') -eq '设置' }).Count -ne 0) {
    throw 'Redundant Settings heading remains'
}
$gridRows = @($settings.SelectNodes("//*[local-name()='Grid.RowDefinitions']/*[local-name()='RowDefinition']"))
if ($gridRows.Count -lt 2 -or $gridRows[0].GetAttribute('Height') -ne 'Auto') {
    throw 'Settings content must use natural height'
}
$versionText = [string]$project.Project.PropertyGroup.Version
if ($versionText -cnotmatch '^([0-9]+\.[0-9]+\.[0-9]+)(?:-beta\.([0-9]+))?$') {
    throw "Project version '$versionText' must be a valid semantic version (X.Y.Z or X.Y.Z-beta.N)"
}
$baseVersion = [version]$Matches[1]
$isPrerelease = -not [string]::IsNullOrEmpty($Matches[2])
$minApprovedVersion = [version]'2.1.1'
if ($baseVersion -lt $minApprovedVersion -or ($baseVersion -eq $minApprovedVersion -and $isPrerelease)) {
    throw "Project version '$versionText' regressed below approved baseline $minApprovedVersion"
}
$gitTags = @(git tag -l 'v[0-9]*.[0-9]*.[0-9]*' 2>$null | Where-Object { $_ -cmatch '^v[0-9]+\.[0-9]+\.[0-9]+$' })
if ($gitTags.Count -gt 0) {
    $latestTagVersion = ($gitTags | ForEach-Object { [version]($_.Substring(1)) } | Sort-Object | Select-Object -Last 1)
    Write-Host "Monotonicity check: project=$versionText vs latest official tag v$latestTagVersion"
    if ($baseVersion -lt $latestTagVersion -or ($baseVersion -eq $latestTagVersion -and $isPrerelease)) {
        throw "Project version '$versionText' regressed below latest official tag v$latestTagVersion"
    }
} elseif ($env:GITHUB_ACTIONS -eq 'true') {
    throw 'No official vX.Y.Z git tags found in CI; checkout must include fetch-tags: true'
} else {
    Write-Warning 'No local vX.Y.Z git tags found; monotonicity checked against floor only.'
}
if ($settings.OuterXml -match 'ChangeLockPasswordButton|ChangeLockPassword_Click|隐私与安全') { throw 'Obsolete password settings UI remains' }
if ($settings.OuterXml -notmatch 'DndAllDayHint') { throw 'Missing all-day DND hint' }
Write-Host 'PASS: natural-height settings layout, typography, DND hint, right-click guard and version'
