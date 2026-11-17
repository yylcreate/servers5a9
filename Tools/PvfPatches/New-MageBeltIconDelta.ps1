#requires -Version 7.0
[CmdletBinding()]
param([string]$PvfPath, [string]$PvfLibPath, [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'

function Get-MageBeltIconSpecs {
    # 只支持已核验的三份260B脚本；566是保护项，不进入替换清单。
    @(
        [pscustomobject]@{ Id = 106530566; Frame = 506
            Before = '13ac9b2ac37202f9bf5d0871f877c839aee1314b01bc131eed4a2de8a2615da9'
            After = '13ac9b2ac37202f9bf5d0871f877c839aee1314b01bc131eed4a2de8a2615da9' }
        [pscustomobject]@{ Id = 106530567; Frame = 507
            Before = '985fab4794f7935937e66635744c7cd0afae6b74567abbbb1b43379a422777a7'
            After = '82ccda9aaea5aad820981c22bed2fae14f718737d186f2a1539653f34142d7e4' }
        [pscustomobject]@{ Id = 106530568; Frame = 508
            Before = '1e624172ad1c5bb514a1fa4267e914ed29dd7c9f1e9c0dc7ed19ce14b8434f18'
            After = 'b58838fdaa9ad49c083d9e57064134c05227a75d81a90e465430729c6a685c68' }
    )
}

function New-MageBeltIconPlan($Archive) {
    $index = [PvfLib.PvfScript]::List($Archive.ReadText('equipment/equipment.lst'))
    $plans = @()
    foreach ($spec in Get-MageBeltIconSpecs) {
        $relative = "character/mage/avatar/belt/chn_equ_pvp_avatar_mage_belt_$($spec.Id).equ"
        if (-not $index.ContainsKey($spec.Id) -or $index[$spec.Id] -cne $relative -or
            @($index.Values | Where-Object { $_ -ieq $relative }).Count -ne 1) {
            throw "Missing or changed mage belt mapping: $($spec.Id)."
        }
        $path = 'equipment/' + $relative
        $entry = $Archive.FindFile($path)
        if ($null -eq $entry -or $entry.DataType -ne 1) { throw "Missing token EQU: $($spec.Id)." }
        if ($entry.Size -ne 260) { throw "Unknown mage belt layout: $($spec.Id)." }
        [byte[]]$raw = $Archive.ReadRaw($path)
        $tokens = $Archive.ReadTokens($path)
        if ($raw.Length -ne 260 -or $tokens.Count -ne 52 -or $tokens.Count * 5 -ne $raw.Length) {
            throw "Unknown mage belt layout: $($spec.Id)."
        }
        $icons = @(for ($i = 0; $i -lt $tokens.Count; $i++) {
            if ($tokens[$i].Type -eq 3 -and $Archive.ResolveString($tokens[$i].Value) -ieq '[icon]') { $i }
        })
        if ($icons.Count -ne 1 -or $icons[0] -ne 14) { throw "Missing or duplicate mage belt icon: $($spec.Id)." }
        if ($tokens[15].Type -ne 6 -or
            $Archive.ResolveString($tokens[15].Value) -cne 'item/avatar/mage/mg_abelt.img') {
            throw "Unknown mage belt icon path: $($spec.Id)."
        }
        if ($tokens[16].Type -ne 0 -or $tokens[16].Value -notin @(506, $spec.Frame)) {
            throw "Unknown mage belt icon frame: $($spec.Id)."
        }
        # token16的整数从81开始。归一回506后核整条raw，拒绝任何非目标字节改动。
        $original = [byte[]]$raw.Clone()
        [BitConverter]::GetBytes([int]506).CopyTo($original, 81)
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($original)).ToLowerInvariant() -cne $spec.Before) {
            throw "Unknown mage belt baseline: $($spec.Id)."
        }
        if ($spec.Id -eq 106530566) { continue }
        $patched = [byte[]]$raw.Clone()
        [BitConverter]::GetBytes([int]$spec.Frame).CopyTo($patched, 81)
        $after = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($patched)).ToLowerInvariant()
        if ($after -cne $spec.After) { throw "Unexpected mage belt result: $($spec.Id)." }
        $plans += [pscustomobject]@{
            Id = $spec.Id; Path = $path; RawFile = "$($spec.Id).equ.raw"; Raw = $patched
            State = $(if ($tokens[16].Value -eq $spec.Frame) { 'already_applied' } else { 'patched' })
            BeforeSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($raw)).ToLowerInvariant()
            AfterSha256 = $after
        }
    }
    $plans
}

function Write-MageBeltIconDelta($Plan, [string]$Directory) {
    if ([string]::IsNullOrWhiteSpace($Directory)) { throw 'Output directory is required.' }
    $target = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Directory))
    $parent = [IO.Path]::GetDirectoryName($target)
    if ([string]::IsNullOrEmpty($parent)) { throw 'Output cannot be a filesystem root.' }
    if (Test-Path -LiteralPath $target) { throw 'Output already exists.' }
    # 写入器只接受这两条完整计划，文件名不得由外部输入扩展到目录之外。
    $specs = @(Get-MageBeltIconSpecs | Where-Object Id -ne 106530566)
    if (@($Plan).Count -ne 2) { throw 'Invalid mage belt output plan.' }
    for ($i = 0; $i -lt 2; $i++) {
        $item = $Plan[$i]
        $spec = $specs[$i]
        if ($item.Id -ne $spec.Id -or $item.RawFile -cne "$($spec.Id).equ.raw" -or
            $item.Path -cne "equipment/character/mage/avatar/belt/chn_equ_pvp_avatar_mage_belt_$($spec.Id).equ" -or
            $item.Raw.Length -ne 260 -or $item.AfterSha256 -cne $spec.After -or
            [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$item.Raw)).ToLowerInvariant() -cne $spec.After -or
            $item.State -notin @('patched', 'already_applied') -or
            $item.BeforeSha256 -cne $(if ($item.State -eq 'patched') { $spec.Before } else { $spec.After })) {
            throw 'Invalid mage belt output plan.'
        }
    }
    [void][IO.Directory]::CreateDirectory($parent)
    $temporaryName = '.mage-belt-icon-' + [Guid]::NewGuid().ToString('N')
    $temporary = [IO.Path]::GetFullPath((Join-Path $parent $temporaryName))
    $owned = $false
    try {
        if (Test-Path -LiteralPath $temporary) { throw 'Temporary output already exists.' }
        [void][IO.Directory]::CreateDirectory($temporary)
        $owned = $true
        $replacements = @()
        foreach ($item in $Plan) {
            [IO.File]::WriteAllBytes((Join-Path $temporary $item.RawFile), $item.Raw)
            if ($item.State -eq 'patched') {
                $replacements += [ordered]@{
                    path = $item.Path; raw_file = Join-Path $target $item.RawFile
                    expected_before_sha256 = $item.BeforeSha256; after_sha256 = $item.AfterSha256
                }
            }
        }
        [IO.File]::WriteAllText((Join-Path $temporary 'manifest.json'),
            (@{ replacements = $replacements } | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
        # 同父目录原子发布；目标若被并发创建，Move拒绝覆盖，finally仅回收本次暂存。
        [IO.Directory]::Move($temporary, $target)
    } finally {
        if ($owned -and [IO.Directory]::Exists($temporary)) {
            $cleanup = [IO.Path]::GetFullPath($temporary)
            if ([IO.Path]::GetDirectoryName($cleanup) -cne $parent -or
                [IO.Path]::GetFileName($cleanup) -cne $temporaryName -or
                ([IO.File]::GetAttributes($cleanup) -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Unsafe temporary cleanup path.'
            }
            # 暂存目录只含本工具的三个普通文件；不递归进入任何未知目录或链接。
            foreach ($child in Get-ChildItem -LiteralPath $cleanup -Force) {
                if ($child.Name -notin @('106530567.equ.raw', '106530568.equ.raw', 'manifest.json') -or
                    ($child.Attributes -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint))) {
                    throw 'Unsafe temporary cleanup member.'
                }
                [IO.File]::Delete($child.FullName)
            }
            [IO.Directory]::Delete($cleanup)
        }
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (-not $PvfPath -or -not $PvfLibPath -or -not $OutputDirectory) { throw 'PvfPath, PvfLibPath and OutputDirectory are required.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output already exists.' }
Add-Type -Path (Resolve-Path -LiteralPath $PvfLibPath).ProviderPath
$inputPath = (Resolve-Path -LiteralPath $PvfPath).ProviderPath
$guard = [IO.File]::Open($inputPath, 'Open', 'Read', 'Read')
$archive = $null
try {
    $archive = [PvfLib.PvfArchive]::Open($inputPath)
    $plan = @(New-MageBeltIconPlan $archive)
    Write-MageBeltIconDelta $plan $OutputDirectory
    Write-Output "PASS mage belt icons: 106530567=507 state=$($plan[0].State); 106530568=508 state=$($plan[1].State); 106530566 unchanged."
} finally {
    if ($null -ne $archive) { $archive.Dispose() }
    $guard.Dispose()
}
