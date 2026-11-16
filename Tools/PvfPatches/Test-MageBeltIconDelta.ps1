#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PvfPath, [Parameter(Mandatory)][string]$PvfLibPath,
    [Parameter(Mandatory)][string]$TemporaryDirectory)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $TemporaryDirectory) { throw 'Output already exists.' }
. (Join-Path $PSScriptRoot 'New-MageBeltIconDelta.ps1') -PvfPath $PvfPath -PvfLibPath $PvfLibPath
Add-Type -Path (Resolve-Path -LiteralPath $PvfLibPath).ProviderPath

function Assert-True($Value, [string]$Message) { if (-not $Value) { throw $Message } }
function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    $rejected = $false
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        $rejected = $true
    }
    Assert-True $rejected "Expected rejection: $Message"
}

$inputPath = (Resolve-Path -LiteralPath $PvfPath).ProviderPath
$guard = [IO.File]::Open($inputPath, 'Open', 'Read', 'Read')
$archive = $null
try {
    $archive = [PvfLib.PvfArchive]::Open($inputPath)
    $actual = @(New-MageBeltIconPlan $archive)
    $indexText = $archive.ReadText('equipment/equipment.lst')
    $originals = @{}
    $paths = @{}
    foreach ($id in @(106530566, 106530567, 106530568)) {
        $paths[$id] = "equipment/character/mage/avatar/belt/chn_equ_pvp_avatar_mage_belt_$id.equ"
        [byte[]]$raw = $archive.ReadRaw($paths[$id])
        [BitConverter]::GetBytes([int]506).CopyTo($raw, 81)
        $originals[$paths[$id]] = $raw
    }
    $proxy = [pscustomobject]@{ Archive = $archive; Raws = @{}; Index = $indexText; Missing = $false; DataType = 1; Size = 260 }
    $proxy | Add-Member ScriptMethod ReadText { param($Path) return $this.Index }
    $proxy | Add-Member ScriptMethod FindFile { param($Path)
        if ($this.Missing) { return $null }
        [pscustomobject]@{ DataType = $this.DataType; Size = $this.Size }
    }
    $proxy | Add-Member ScriptMethod ReadRaw { param($Path) return ,$this.Raws[$Path] }
    $proxy | Add-Member ScriptMethod ReadTokens { param($Path)
        $raw = $this.Raws[$Path]
        $tokens = [PvfLib.PvfToken[]]::new([int][Math]::Floor($raw.Length / 5))
        for ($i = 0; $i -lt $tokens.Length; $i++) {
            $tokens[$i] = [PvfLib.PvfToken]::new($raw[$i * 5], [BitConverter]::ToInt32($raw, $i * 5 + 1))
        }
        return ,$tokens
    }
    $proxy | Add-Member ScriptMethod ResolveString { param($Value) $this.Archive.ResolveString($Value) }
    function Reset-Inputs {
        $proxy.Raws = @{}
        foreach ($path in $originals.Keys) { $proxy.Raws[$path] = [byte[]]$originals[$path].Clone() }
        $proxy.Index = $indexText; $proxy.Missing = $false; $proxy.DataType = 1; $proxy.Size = 260
    }
    function Assert-Output($Plan, [string]$Directory) {
        $manifest = Get-Content -LiteralPath (Join-Path $Directory 'manifest.json') -Raw | ConvertFrom-Json
        $changes = @($Plan | Where-Object State -eq 'patched')
        Assert-True ($manifest.replacements.Count -eq $changes.Count) 'Unexpected manifest replacement count.'
        $members = @(Get-ChildItem -LiteralPath $Directory -Force)
        Assert-True ($members.Count -eq 3 -and @($members | Where-Object PSIsContainer).Count -eq 0) 'Unexpected output members.'
        for ($i = 0; $i -lt $changes.Count; $i++) {
            $row = $manifest.replacements[$i]; $item = $changes[$i]
            Assert-True ($row.path -ceq $item.Path -and $row.expected_before_sha256 -ceq $item.BeforeSha256 -and
                $row.after_sha256 -ceq $item.AfterSha256 -and
                $row.raw_file -ceq (Join-Path ([IO.Path]::GetFullPath($Directory)) $item.RawFile)) 'Manifest contract changed.'
        }
        foreach ($item in $Plan) {
            Assert-True ((Get-FileHash -LiteralPath (Join-Path $Directory $item.RawFile)).Hash.ToLowerInvariant() -ceq
                $item.AfterSha256) 'Output raw hash differs.'
        }
    }

    # 真实累计输入只读一次；后续原/已应用/混合/拒绝矩阵在三份raw代理上运行，不写PVF。
    Write-MageBeltIconDelta $actual $TemporaryDirectory
    Assert-Output $actual $TemporaryDirectory
    $resolve = [Func[int, string]]{ param($Value) $archive.ResolveString($Value) }
    foreach ($case in @(
        @{ Name = 'original'; Applied = @(); Changes = 2 },
        @{ Name = 'applied'; Applied = @(106530567, 106530568); Changes = 0 },
        @{ Name = 'mixed567'; Applied = @(106530567); Changes = 1 },
        @{ Name = 'mixed568'; Applied = @(106530568); Changes = 1 },
        @{ Name = 'original-trailing'; Applied = @(); Changes = 2; Trailing = $true }
    )) {
        Reset-Inputs
        foreach ($id in $case.Applied) {
            [BitConverter]::GetBytes([int]$(if ($id -eq 106530567) { 507 } else { 508 })).CopyTo($proxy.Raws[$paths[$id]], 81)
        }
        $plan = @(New-MageBeltIconPlan $proxy)
        Assert-True ($plan.Count -eq 2 -and @($plan | Where-Object State -eq 'patched').Count -eq $case.Changes) 'Idempotence state differs.'
        foreach ($item in $plan) {
            $expectedFrame = $(if ($item.Id -eq 106530567) { 507 } else { 508 })
            $expectedHash = $(if ($item.Id -eq 106530567) {
                '82ccda9aaea5aad820981c22bed2fae14f718737d186f2a1539653f34142d7e4'
            } else { 'b58838fdaa9ad49c083d9e57064134c05227a75d81a90e465430729c6a685c68' })
            Assert-True ($item.AfterSha256 -ceq $expectedHash -and [BitConverter]::ToInt32($item.Raw, 81) -eq $expectedFrame) 'Candidate differs from reviewed raw.'
            for ($offset = 0; $offset -lt 260; $offset++) {
                if ($offset -eq 81) { continue }
                Assert-True ($item.Raw[$offset] -eq $originals[$item.Path][$offset]) "Unrelated byte changed at $offset."
            }
            $proxy.Raws[$item.Path] = $item.Raw
            $document = [PvfLib.PvfTokenDocument]::new($proxy.ReadTokens($item.Path), $resolve)
            $icon = @($document.Sections | Where-Object Name -eq 'icon')
            Assert-True ($icon.Count -eq 1 -and $icon[0].Values.Length -eq 2 -and
                $icon[0].Values[0].Type -eq 6 -and $resolve.Invoke($icon[0].Values[0].Value) -ceq 'item/avatar/mage/mg_abelt.img' -and
                $icon[0].Values[1].Type -eq 0 -and $icon[0].Values[1].Value -eq $expectedFrame) 'Parsed icon declaration differs.'
        }
        Assert-True ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$proxy.Raws[$paths[106530566]])).ToLowerInvariant() -ceq
            '13ac9b2ac37202f9bf5d0871f877c839aee1314b01bc131eed4a2de8a2615da9') 'Protected 566 changed.'
        $directory = Join-Path $TemporaryDirectory $case.Name
        if ($case.Trailing) { $directory += [IO.Path]::DirectorySeparatorChar }
        Write-MageBeltIconDelta $plan $directory
        Assert-Output $plan $directory
    }

    Reset-Inputs
    $proxy.Missing = $true
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing token EQU'
    $proxy.Missing = $false; $proxy.DataType = 3
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing token EQU'
    $proxy.DataType = 1; $proxy.Size = 261
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt layout'
    Reset-Inputs
    $proxy.Index = ''
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing or changed mage belt mapping'
    $relative = $paths[106530567].Substring(10)
    $proxy.Index = $indexText.Replace($relative, 'character/mage/avatar/belt/other.equ')
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing or changed mage belt mapping'
    $proxy.Index = $indexText + "`n106530567 ``$relative``"
    Assert-Rejected { New-MageBeltIconPlan $proxy } '重复 PVF 列表 ID'
    # 三个ID各自映射唯一；别的ID也不能别名指向目标脚本。
    $proxy.Index = "106530566 ``$($paths[106530566].Substring(10))`` `n106530567 ``$relative`` `n106530568 ``$($paths[106530568].Substring(10))`` `n1 ``$relative``"
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing or changed mage belt mapping'

    foreach ($id in @(106530567, 106530568)) {
        $path = $paths[$id]
        Reset-Inputs
        $proxy.Raws[$path] = [byte[]]::new(0)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt layout'
        Reset-Inputs
        $proxy.Raws[$path] = [byte[]]::new(261)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt layout'
        Reset-Inputs
        [Array]::Copy($proxy.Raws[$path], 70, $proxy.Raws[$path], 10, 5)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing or duplicate mage belt icon'
        Reset-Inputs
        [Array]::Copy($proxy.Raws[$path], 0, $proxy.Raws[$path], 70, 5)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Missing or duplicate mage belt icon'
        Reset-Inputs
        [Array]::Copy($proxy.Raws[$path], 5, $proxy.Raws[$path], 75, 5)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt icon path'
        Reset-Inputs
        $proxy.Raws[$path][75] = 0
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt icon path'
        Reset-Inputs
        $proxy.Raws[$path][80] = 4
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt icon frame'
        Reset-Inputs
        [BitConverter]::GetBytes([int]509).CopyTo($proxy.Raws[$path], 81)
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt icon frame'
        Reset-Inputs
        $proxy.Raws[$path][66] = 2
        Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt baseline'
    }
    Reset-Inputs
    [BitConverter]::GetBytes([int]507).CopyTo($proxy.Raws[$paths[106530566]], 81)
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt icon frame'
    Reset-Inputs
    $proxy.Raws[$paths[106530566]][66] = 2
    Assert-Rejected { New-MageBeltIconPlan $proxy } 'Unknown mage belt baseline'

    $manifestHash = (Get-FileHash -LiteralPath (Join-Path $TemporaryDirectory 'manifest.json')).Hash
    Assert-Rejected { Write-MageBeltIconDelta $actual ([IO.Path]::GetPathRoot($inputPath)) } 'Output cannot be a filesystem root'
    Assert-Rejected { Write-MageBeltIconDelta $actual $TemporaryDirectory } 'Output already exists'
    Assert-True ((Get-FileHash -LiteralPath (Join-Path $TemporaryDirectory 'manifest.json')).Hash -ceq $manifestHash) 'Existing output changed.'
    $invalid = @($actual | ForEach-Object { $_ | Select-Object * })
    $invalid[1].RawFile = '../other.raw'
    $refused = Join-Path $TemporaryDirectory 'refused'
    Assert-Rejected { Write-MageBeltIconDelta $invalid $refused } 'Invalid mage belt output plan'
    Assert-True (-not (Test-Path -LiteralPath $refused)) 'Rejected plan left output.'
    Assert-True (@(Get-ChildItem -LiteralPath $TemporaryDirectory -Force | Where-Object Name -like '.mage-belt-icon-*').Count -eq 0) 'Staging output leaked.'
    Write-Output 'PASS mage belt icons: reviewed raw hashes, exact byte/token changes, protected 566, original/applied/both mixed states, mapping/layout/field/baseline rejection and manifest output. No PVF/NPK writes.'
} finally {
    if ($null -ne $archive) { $archive.Dispose() }
    $guard.Dispose()
}
