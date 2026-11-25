param(
    [Parameter(Mandatory)][string]$InputPvf,
    [Parameter(Mandatory)][string]$OutputPvf,
    [Parameter(Mandatory)][string]$PvfCat,
    [Parameter(Mandatory)][string]$PvfTextReplace,
    [Parameter(Mandatory)][string]$PvfRawDump,
    [Parameter(Mandatory)][string]$PvfReplace,
    [string]$LayoutPvf
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputPvf) { throw 'Choose a new candidate output file.' }
$inputPath = (Resolve-Path -LiteralPath $InputPvf).Path
$catalogPath = Join-Path $PSScriptRoot '../../Server/DfoServer/Resources/epic-collection.txt'
$tree = Join-Path ([IO.Path]::GetTempPath()) ('epic-collection-pvf-' + [Guid]::NewGuid().ToString('N'))
$target = Join-Path $tree 'localization/collectbox'
New-Item -ItemType Directory -Path $target | Out-Null

function Read-Script([string]$Source, [string]$Name) {
    $lines = & $PvfCat $Source cat "localization/collectbox/$Name"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read $Name." }
    return ($lines -join [Environment]::NewLine).Trim()
}

$layoutPath = if ($LayoutPvf) { (Resolve-Path -LiteralPath $LayoutPvf).Path } else { $inputPath }
$box = Read-Script $layoutPath 'collectboxinfo.etc'
$rewards = Read-Script $inputPath 'collectboxbuffinfo.etc'
$sourceBoxes = @{}
foreach ($entry in [regex]::Matches($box, '(?is)\[Collect Box Info\](.*?)\[/Collect Box Info\]')) {
    $sourceIndex = [regex]::Match($entry.Groups[1].Value, '(?i)\[Index\]\s+(\d+)')
    if ($sourceIndex.Success) { $sourceBoxes[[int]$sourceIndex.Groups[1].Value] = $entry.Groups[1].Value }
}

$slotsByLevel = @{85=@(); 90=@(); 95=@()}
foreach ($row in (Get-Content -LiteralPath $catalogPath)) {
    if ($row -notmatch '^(85|90|95) +(\d+)$') { throw "Invalid collection row: $row" }
    $slotsByLevel[[int]$Matches[1]] += [int]$Matches[2]
}

$boxes = [Collections.Generic.List[string]]::new()
$effects = [Collections.Generic.List[string]]::new()
$configurations = @(
    @{ Level=85; Index=3; Reward=201; Count=185; Skin=1; Help='每收录一件，力量、智力、体力、精神各 +2。'; Summary='力量 +%d、智力 +%d、体力 +%d、精神 +%d'; Effect="[physical attack]`n2 2`n[magical attack]`n2 2`n[physical defense]`n2 2`n[magical defense]`n2 2" },
    @{ Level=90; Index=2; Reward=202; Count=147; Skin=2; Help='每收录一件，基础独立攻击 +3。'; Summary='每收录一件，基础独立攻击 +3'; Effect="[separate attack]`n3 0" },
    @{ Level=95; Index=1; Reward=203; Count=245; Skin=3; Help='每收录一件，基础物理、魔法攻击各 +1。'; Summary='每收录一件，基础物理、魔法攻击各 +1'; Effect="[equipment physical attack]`n1 0`n[equipment magical attack]`n1 0" }
)
$quote = [char]96
$artPath = 'interface2/CollectBox/95jp_epic_titles.img'
$art = "$quote$artPath$quote"
$columns = 4
foreach ($config in $configurations) {
    $ids = $slotsByLevel[$config.Level]
    if ($ids.Count -ne $config.Count -or @($ids | Select-Object -Unique).Count -ne $ids.Count) {
        throw "Unexpected collection size at level $($config.Level)."
    }
    $definition = $sourceBoxes[$config.Skin]
    if (-not $definition) { throw "Missing native layout $($config.Skin)." }
    $backImage = [regex]::Match($definition, '(?is)\[UI Back Image\]\s*([^[]+)')
    if (!$backImage.Success) { throw "Missing background in native layout $($config.Skin)." }
    $layout = @("[UI Back Image]`n$($backImage.Groups[1].Value.Trim())")
    $layout += "[UI Slot Image]`n$art 0"
    $layout += "[UI Slot Image Info]`n36 36 4 4"
    $firstButtonFrame = 1 + ($config.Skin - 1) * 4
    $layout += "[UI Btn Image]`n$art $firstButtonFrame $($firstButtonFrame + 1) $($firstButtonFrame + 2) $($firstButtonFrame + 3)"

    $rows = [int][Math]::Ceiling($ids.Count / [double]$columns)
    $cells = @($ids | ForEach-Object { "$_ $($config.Reward)" })
    $cells += @('-1 -1') * ($rows * $columns - $ids.Count)
    $boxes.Add(@"
[Collect Box Info]
[Index]
$($config.Index)
[Item Position Info]
$rows $columns $($cells -join ' ')
[/Item Position Info]
$($layout -join "`n")
[Box Explain]
$quote$($config.Help)$quote
[UI Explain 1]
$quote$($config.Level)级史诗收集箱$quote 255 184 76 255
[UI Explain 2]
$quote$($config.Summary)$quote 255 255 0 255
[UI Explain 3]
${quote}永久收录$quote 255 209 107 255
[/Collect Box Info]
"@)
    $effects.Add("[Enchant Info]`n$($config.Reward)`n$($config.Effect)`n[/Enchant Info]")
}

Set-Content -LiteralPath (Join-Path $target 'collectboxinfo.etc') -Value ($boxes -join "`n") -Encoding utf8
$configuredRewards = @([regex]::Matches($rewards, '(?is)\[Enchant Info\]\s+20[1-3]\b.*?\[/Enchant Info\]') | ForEach-Object Value)
$rewardFile = Join-Path $target 'collectboxbuffinfo.etc'
$previousEffects = @(
    $effects[0]
    "[Enchant Info]`n202`n[separate attack]`n2 0`n[/Enchant Info]"
    "[Enchant Info]`n203`n[equipment physical attack]`n2 0`n[equipment magical attack]`n2 0`n[/Enchant Info]"
)
$previousBalancedEffects = @(
    $effects[0]
    "[Enchant Info]`n202`n[separate attack]`n3 0`n[/Enchant Info]"
    "[Enchant Info]`n203`n[equipment physical attack]`n1 0`n[equipment magical attack]`n1 0`n[/Enchant Info]"
)
if (!$configuredRewards.Count) {
    Set-Content -LiteralPath $rewardFile -Value ($rewards + "`n" + ($effects -join "`n")) -Encoding utf8
} elseif ((($configuredRewards -join '' -replace '\s+', '') -ceq ($previousEffects -join '' -replace '\s+', '')) -or
    (($configuredRewards -join '' -replace '\s+', '') -ceq ($previousBalancedEffects -join '' -replace '\s+', ''))) {
    $rewards = $rewards.Replace($configuredRewards[1], $effects[1]).Replace($configuredRewards[2], $effects[2])
    Set-Content -LiteralPath $rewardFile -Value $rewards -Encoding utf8
} elseif (($configuredRewards -join '' -replace '\s+', '') -cne ($effects -join '' -replace '\s+', '')) {
    throw 'The collection rewards do not match the expected definitions.'
}
$stagedPvf = $OutputPvf + '.layout-stage'
if (Test-Path -LiteralPath $stagedPvf) { throw 'Choose a new staging path.' }
& $PvfTextReplace $inputPath $tree $stagedPvf
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $stagedPvf -PathType Leaf)) { throw "PVF replacement failed for $tree." }

$windowPath = 'ui/collectbox/collectbox.xui'
$windowFile = $OutputPvf + '.collectbox.xui'
& $PvfRawDump $layoutPath $windowPath $windowFile
if ($LASTEXITCODE -ne 0) { throw 'Cannot extract the original collection window.' }
$windowText = [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($windowFile))
# 保留原生 XUI 的文件头、换行和终止符，只调整文字框的横坐标和宽度。
foreach ($id in 401,402,403) {
    $pattern = [regex]('(<CNUIControlText ID="STR:{0}" Pos="VECTOR:)-?\d+(, \d+" Size="VECTOR:)\d+(, 11")' -f $id)
    if ($pattern.Matches($windowText).Count -ne 1) { throw "Unexpected native label $id." }
    $windowText = $pattern.Replace($windowText, '${1}132${2}200${3}')
}

[IO.File]::WriteAllBytes($windowFile, [Text.Encoding]::Unicode.GetBytes($windowText))
& $PvfReplace $stagedPvf $OutputPvf "$windowPath=$windowFile"
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $OutputPvf -PathType Leaf)) { throw 'Collection window replacement failed.' }
