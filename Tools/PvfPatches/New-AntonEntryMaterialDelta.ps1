[CmdletBinding()]
param([string]$PvfPath, [string]$PvfLibPath, [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'

function New-AntonEntryMaterialPlan($Archive) {
    $path = 'stackable/10096001/10096296.stk'
    $entry = $Archive.FindFile($path)
    if ($null -eq $entry -or $entry.DataType -ne 1) { throw 'Missing token STK.' }
    $raw = $Archive.ReadRaw($path)
    $tokens = $Archive.ReadTokens($path)
    if ($raw.Length -ne 205 -or $tokens.Count * 5 -ne $raw.Length) { throw 'Unknown Anton ticket layout.' }
    $starts = @(for ($i = 0; $i -lt $tokens.Count; $i++) {
        if ($tokens[$i].Type -eq 3 -and $Archive.ResolveString($tokens[$i].Value) -ceq '[need material]') { $i }
    })
    if ($starts.Count -ne 1) { throw 'Missing or duplicate ticket materials.' }
    $at = $starts[0] + 1
    if ($at + 4 -ge $tokens.Count -or
        @($tokens[$at..($at + 3)] | Where-Object Type -ne 0).Count -ne 0 -or
        $tokens[$at].Value -notin @(10093971, 3341) -or $tokens[$at + 1].Value -ne 50 -or
        $tokens[$at + 2].Value -ne 3262 -or $tokens[$at + 3].Value -ne 100 -or
        $tokens[$at + 4].Type -ne 3 -or $Archive.ResolveString($tokens[$at + 4].Value) -cne '[/need material]') {
        throw 'Unknown Anton ticket materials.'
    }
    # 只将这份STK的材料ID归一回原值校验，金币、第二材料、期限及其它字段不能漂移。
    $original = [byte[]]$raw.Clone()
    [BitConverter]::GetBytes([int]10093971).CopyTo($original, $at * 5 + 1)
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($original)) -cne
        'F04DE1E6AAF8CCA36188562974DF653F826BDF363323CB4A4D2B13F7ECAC938D') {
        throw 'Unknown Anton ticket baseline.'
    }
    $patched = [byte[]]$raw.Clone()
    [BitConverter]::GetBytes([int]3341).CopyTo($patched, $at * 5 + 1)
    [pscustomobject]@{
        Path = $path; RawFile = '10096296.stk.raw'; Raw = $patched; MaterialOffset = $at * 5 + 1
        State = $(if ($tokens[$at].Value -eq 3341) { 'already_applied' } else { 'patched' })
        BeforeSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$raw)).ToLowerInvariant()
        AfterSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($patched)).ToLowerInvariant()
    }
}

function Write-AntonEntryMaterialDelta($Plan, [string]$Directory) {
    $target = [IO.Path]::GetFullPath($Directory)
    if (Test-Path -LiteralPath $target) { throw 'Output already exists.' }
    [void][IO.Directory]::CreateDirectory($target)
    [IO.File]::WriteAllBytes((Join-Path $target $Plan.RawFile), $Plan.Raw)
    $replacements = @()
    if ($Plan.State -eq 'patched') {
        $replacements += [ordered]@{
            path = $Plan.Path; raw_file = Join-Path $target $Plan.RawFile
            expected_before_sha256 = $Plan.BeforeSha256; after_sha256 = $Plan.AfterSha256
        }
    }
    [IO.File]::WriteAllText((Join-Path $target 'manifest.json'),
        (@{ replacements = $replacements } | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (-not $PvfPath -or -not $PvfLibPath -or -not $OutputDirectory) { throw 'PvfPath, PvfLibPath and OutputDirectory are required.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output already exists.' }
Add-Type -Path (Resolve-Path -LiteralPath $PvfLibPath).ProviderPath
$archive = [PvfLib.PvfArchive]::Open((Resolve-Path -LiteralPath $PvfPath).ProviderPath,
    [PvfLib.PvfReadOptions]@{ ChunkCacheBytes = 0; TextCacheBytes = 0 })
try {
    $plan = New-AntonEntryMaterialPlan $archive
    Write-AntonEntryMaterialDelta $plan $OutputDirectory
    Write-Output "PASS Anton entry material=3341 count=50 state=$($plan.State)"
} finally { $archive.Dispose() }
