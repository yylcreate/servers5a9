param(
    [Parameter(Mandatory)][string]$InputPvf,
    [Parameter(Mandatory)][string]$OutputPvf,
    [Parameter(Mandatory)][string]$PvfCat,
    [Parameter(Mandatory)][string]$PvfTextReplace
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputPvf) { throw 'Choose a new candidate output file.' }
$inputPath = (Resolve-Path -LiteralPath $InputPvf).Path
$tree = Join-Path ([System.IO.Path]::GetTempPath()) ('epic-collection-pvf-' + [Guid]::NewGuid().ToString('N'))
$target = Join-Path $tree 'localization/collectbox'
New-Item -ItemType Directory -Path $target | Out-Null

function Read-Script([string]$Name) {
    $lines = & $PvfCat $inputPath cat "localization/collectbox/$Name"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read $Name." }
    return ($lines -join [Environment]::NewLine).Trim()
}

$box = Read-Script 'collectboxinfo.etc'
$effects = Read-Script 'collectboxbuffinfo.etc'
if ($box -match '\[Index\]\s+9\b' -or $effects -match '\[Enchant Info\]\s+(10[1-9]|11[0-9]|12[0-4])\b') {
    throw 'The reserved collection box or reward indexes are already defined.'
}

$ids = [Collections.Generic.List[int]]::new()
foreach ($record in [regex]::Matches($box,'(?is)\[Item Position Info\]([^[]+)\[/Item Position Info\]')) {
    $values = @([regex]::Matches($record.Groups[1].Value,'-?\d+') | ForEach-Object { [int]$_.Value })
    for ($i = 2; $i -lt $values.Count; $i += 2) {
        if ($values[$i] -gt 0 -and !$ids.Contains($values[$i])) { $ids.Add($values[$i]) }
    }
}
if ($ids.Count -lt 24) { throw 'At least 24 distinct native carrier templates are required.' }

$slots = [Collections.Generic.List[int]]::new()
$slots.Add(4)
$slots.Add(6)
$definitions = [Collections.Generic.List[string]]::new()
for ($i = 0; $i -lt 24; $i++) {
    $index = 101 + $i
    $value = 2 -shl ($i % 8)
    $slots.Add($ids[$i])
    $slots.Add($index)
    $definition = if ($i -lt 8) {
        "[physical attack]\n$value $value\n[magical attack]\n$value $value\n[physical defense]\n$value $value\n[magical defense]\n$value $value"
    } elseif ($i -lt 16) {
        "[separate attack]\n$value 0"
    } else {
        "[equipment physical attack]\n$value 0\n[equipment magical attack]\n$value 0"
    }
    $definitions.Add(("[Enchant Info]\n$index\n$definition\n[/Enchant Info]").Replace('\n',[Environment]::NewLine))
}
$carrier = @"
[Collect Box Info]
[Index]
9
[Extend Item]
[/Extend Item]
[Item Position Info]
$($slots -join ' ')
[/Item Position Info]
[UI Explain 1]
"@
$carrier += [Environment]::NewLine + ([char]96) + '史诗收集' + ([char]96)
$carrier += [Environment]::NewLine + '[/Collect Box Info]'

Set-Content -LiteralPath (Join-Path $target 'collectboxinfo.etc') -Value ($box + [Environment]::NewLine + $carrier) -Encoding utf8
Set-Content -LiteralPath (Join-Path $target 'collectboxbuffinfo.etc') -Value ($effects + [Environment]::NewLine + ($definitions -join [Environment]::NewLine)) -Encoding utf8
& $PvfTextReplace $inputPath $tree $OutputPvf
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $OutputPvf -PathType Leaf)) { throw "PVF replacement failed for $tree." }
