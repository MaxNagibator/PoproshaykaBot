#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'profile-copies.ps1')
. (Join-Path $PSScriptRoot 'synthetic-profiles.ps1')
$pool = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../.kc/scratch/wpf-responsiveness'))
$work = Join-Path $pool ([guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
try {
    New-ResponsivenessProfiles "$work/profiles"
    $copies = [Collections.Generic.List[object]]::new()
    foreach ($seed in 'typical', 'heavy') {
        $null = New-Item -ItemType Directory -Path "$work/$seed"
        $copies.AddRange(@(Copy-ScenarioProfile "$work/profiles/$seed" "$work/$seed"))
    }
    $unchanged = "$work/heavy/stream_sessions.json"
    $changed = "$work/typical/users_statistics.json"
    $evidence = "$work/heavy/result.json"
    if (!(Test-Path -LiteralPath $unchanged)) { throw 'Fixture missing' }
    Set-Content -LiteralPath $changed -Value 'changed'
    Set-Content -LiteralPath $evidence -Value 'result'
    Remove-UnchangedProfileCopies $work $copies.ToArray()
    if (Test-Path -LiteralPath $unchanged) { throw 'Unchanged copy retained' }
    if ((Get-Content -LiteralPath $changed) -ne 'changed' -or
        (Get-Content -LiteralPath $evidence) -ne 'result' -or
        !(Test-Path -LiteralPath "$work/profiles/heavy/stream_sessions.json")) { throw 'Data lost' }
    $bad = [pscustomobject]@{ Path = Join-Path $pool 'outside.json'; Hash = 'unused' }
    $blocked = $false
    try { Remove-UnchangedProfileCopies $work @($bad) } catch { $blocked = $true }
    if (!$blocked) { throw 'Accepted an external path' }
    Write-Output "OK $($copies.Count) profile files"
} finally {
    if ([IO.Path]::GetDirectoryName($work) -eq $pool -and
        !(Get-Item -LiteralPath $work).LinkTarget -and
        !(Get-ChildItem -LiteralPath $work -Recurse -Force -Attributes ReparsePoint)) {
        [IO.Directory]::Delete($work, $true)
    }
}
