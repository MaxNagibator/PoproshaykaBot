[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+(\.\d+){1,3}$')][string]$Version,
    [string]$Repository = 'TheVSAKeeper/PoproshaykaBot',
    [string]$Dist,
    [switch]$Online,
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$lock = Get-Content "$PSScriptRoot/../PoproshaykaBot.Wpf/packages.lock.json" -Raw | ConvertFrom-Json -AsHashtable
$tool = @($lock.dependencies.Values | ForEach-Object { $_['KeepShell.ReleaseNotes'] })[0]
if ($tool.resolved -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing release tool version.' }
$archive = "$PSScriptRoot/../packages/KeepShell.ReleaseNotes.$($tool.resolved).nupkg"
$stream = [IO.File]::OpenRead($archive)
try {
  $hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData($stream))
  if ($hash -cne $tool.contentHash) { throw 'Release tool hash mismatch.' }
  $stream.Position = 0
  $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
  try {
    $module = $zip.GetEntry('tools/KeepShell.ReleaseNotes.psm1')
    $temp = [IO.Directory]::CreateTempSubdirectory('release-notes-')
    try {
      $path = Join-Path $temp.FullName 'KeepShell.ReleaseNotes.psm1'
      [IO.Compression.ZipFileExtensions]::ExtractToFile($module, $path)
      Import-Module $path -Force -Scope Local
    } finally { $temp.Delete($true) }
  } finally { $zip.Dispose() }
} finally { $stream.Dispose() }

$journal = "$root/CHANGELOG.md"
if ($CheckOnly) {
    $null = Get-ReleaseSection $journal $Version
    return
}
$range = Get-ReleaseRange -Root $root -Repository $Repository -Version $Version -Online:$Online
$assets = if ($Dist) {
    Get-ChildItem -LiteralPath $Dist -File -Name
} else {
    foreach ($arch in 'x64','x86') {
        foreach ($suffix in '.exe','.zip','-portable.exe','-portable.zip') { "PoproshaykaBot-v$Version-$arch$suffix" }
    }
}
$downloads = Get-Content "$PSScriptRoot/release-body.md" -Raw
New-ReleaseBody -Repository $Repository -Version $Version -Downloads $downloads -Assets $assets -Journals @{ru=$journal} @range
