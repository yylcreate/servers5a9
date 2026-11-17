[CmdletBinding()]
param([string]$PvfPath, [string]$PvfLibPath, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'

function New-PumpkinballAmplifierPlan($Archive) {
    $plans = [Collections.Generic.List[object]]::new()
    $path = 'etc/amplifyupgrade.etc'
    $before = $Archive.ReadRaw($path)
    $raw = [byte[]]$before.Clone()
    $tokens = $Archive.ReadTokens($path)
    $headers = @(for ($i = 0; $i -lt $tokens.Count; $i++) {
        if ($tokens[$i].Type -eq 3 -and $Archive.ResolveString($tokens[$i].Value) -ceq '[new amplify max upgrade level by rarity]') { $i }
    })
    if ($headers.Count -ne 1) { throw 'Missing or duplicate new amplify maximum section.' }
    $epic = -1
    for ($i = $headers[0] + 1; $i -lt $tokens.Count -and $tokens[$i].Type -ne 3; $i += 2) {
        if ($tokens[$i].Type -ne 6 -or $tokens[$i + 1].Type -ne 0) { throw 'Invalid new amplify rarity maximum.' }
        if ($Archive.ResolveString($tokens[$i].Value) -ceq 'epic') {
            if ($epic -ge 0 -or $tokens[$i + 1].Value -notin @(7, 31)) { throw 'Unknown epic amplification maximum.' }
            $epic = $i + 1
        } elseif ($tokens[$i + 1].Value -ne 0) { throw 'Unexpected eligible rarity in new amplify.' }
    }
    if ($epic -lt 0) { throw 'Missing epic amplification maximum.' }
    [BitConverter]::GetBytes([int]31).CopyTo($raw, $epic * 5 + 1)
    $plans.Add([pscustomobject]@{ Path = $path; Before = $before; Raw = $raw; RawFile = 'amplifyupgrade.etc.raw' })

    # 恢复星河裂缝所掉旧版碎片的原生商品；新版活动商品和各自原有限购保持原定义。
    $path = 'itemshop/400000099_npc400001108_chn_event.shp'
    $before = $Archive.ReadRaw($path)
    $tokens = $Archive.ReadTokens($path)
    $legacy = @($tokens | Where-Object { $_.Type -eq 0 -and $_.Value -in @(490013730, 490013731, 490013733) })
    if ($legacy.Count -notin @(0, 3)) { throw 'Partial legacy pumpkinball shop registration.' }
    $raw = [Collections.Generic.List[byte]]::new()
    for ($i = 0; $i -lt $tokens.Count; $i++) {
        $token = $tokens[$i]
        if ($legacy.Count -eq 0 -and $token.Type -eq 3 -and $Archive.ResolveString($token.Value) -ceq '[/sell info]') {
            foreach ($entry in @(@(3, '[tab]'), @(6, '星河裂缝'), @(3, '[item list]'),
                @(0, 490013730), @(0, 490013731), @(0, 490013733), @(3, '[/item list]'), @(3, '[/tab]'))) {
                $value = 0
                if ($entry[0] -eq 0) { $value = $entry[1] }
                elseif (-not $Archive.TryFindStringValue($entry[1], [ref]$value)) { throw "Required token is absent: $($entry[1])" }
                $raw.Add([byte]$entry[0]); $raw.AddRange([BitConverter]::GetBytes([int]$value))
            }
        }
        $raw.Add($token.Type); $raw.AddRange([BitConverter]::GetBytes([int]$token.Value))
        if ($legacy.Count -eq 0 -and $token.Type -eq 0 -and $token.Value -eq 490014159) {
            $raw.Add([byte]0); $raw.AddRange([BitConverter]::GetBytes([int]490013717))
        }
    }
    $plans.Add([pscustomobject]@{ Path = $path; Before = $before; Raw = $raw.ToArray(); RawFile = 'pumpkinball.shp.raw' })
    return $plans.ToArray()
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (-not $PvfPath -or -not $PvfLibPath -or -not $OutputDirectory) { throw 'PvfPath, PvfLibPath and OutputDirectory are required.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output already exists.' }
Add-Type -Path (Resolve-Path -LiteralPath $PvfLibPath).ProviderPath
$archive = [PvfLib.PvfArchive]::Open((Resolve-Path -LiteralPath $PvfPath).ProviderPath)
try {
    $plans = @(New-PumpkinballAmplifierPlan $archive)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory))
    $replacements = @(foreach ($plan in $plans) {
        $rawPath = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) $plan.RawFile
        [IO.File]::WriteAllBytes($rawPath, $plan.Raw)
        if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$plan.Before, [byte[]]$plan.Raw)) {
            [ordered]@{ path = $plan.Path; raw_file = $rawPath
                expected_before_sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$plan.Before))
                after_sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$plan.Raw)) }
        }
    })
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'manifest.json'),
        (@{ replacements = $replacements } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    Write-Output "PASS pumpkinball delta: $($replacements.Count) resources, epic cap 31 and legacy fragment shop."
} finally { $archive.Dispose() }
