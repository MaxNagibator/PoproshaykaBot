#requires -Version 7.0
<#
.SYNOPSIS
    Локальная публикация PoproshaykaBot — повторяет release.yml.

.DESCRIPTION
    Собирает framework-dependent и portable single-file сборки под win-x64/win-x86,
    переименовывает их в PoproshaykaBot-v<version>-<arch>[-portable].exe и упаковывает
    в одноимённые .zip. Артефакты складываются в <repo>/artifacts.

.PARAMETER Version
    Версия для подстановки в -p:Version. По умолчанию читается из Directory.Build.props.

.PARAMETER Arch
    Архитектуры для сборки. По умолчанию — обе (x64, x86).

.PARAMETER Variant
    Варианты сборки: framework-dependent, portable. По умолчанию — оба.

.PARAMETER OutputDir
    Куда сложить итоговые .exe и .zip. По умолчанию <repo>/artifacts.

.EXAMPLE
    pwsh ./scripts/publish.ps1
    pwsh ./scripts/publish.ps1 -Arch x64 -Variant portable
    pwsh ./scripts/publish.ps1 -Version 3.0.0.4
#>

[CmdletBinding()]
param(
    [string]$Version,
    [ValidateSet('x64', 'x86')]
    [string[]]$Arch = @('x64', 'x86'),
    [ValidateSet('framework-dependent', 'portable')]
    [string[]]$Variant = @('framework-dependent', 'portable'),
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$projectDir = Join-Path $repoRoot 'PoproshaykaBot.Wpf'
$csprojPath = Join-Path $projectDir 'PoproshaykaBot.Wpf.csproj'
$propsPath = Join-Path $repoRoot 'Directory.Build.props'

if (-not $Version) {
    [xml]$props = Get-Content -LiteralPath $propsPath
    $versionNode = $props.SelectSingleNode('/Project/PropertyGroup/Version')
    if (-not $versionNode) {
        throw "Не удалось извлечь <Version> из $propsPath."
    }

    $Version = $versionNode.InnerText.Trim()
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $repoRoot 'artifacts'
}

Write-Output "Версия: $Version"
Write-Output "Архитектуры: $($Arch -join ', ')"
Write-Output "Варианты: $($Variant -join ', ')"
Write-Output "Выходная папка: $OutputDir"

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$slot = $env:POPROSHAYKA_BUILD_SLOT
$publishRoot = if (-not [string]::IsNullOrWhiteSpace($slot)) {
    Join-Path $projectDir "publish-$slot"
}
else {
    Join-Path $projectDir 'publish'
}
if (Test-Path -LiteralPath $publishRoot) {
    Remove-Item -LiteralPath $publishRoot -Recurse -Force
}

function Clear-IntermediateOutputs {
    $currentSlot = $env:POPROSHAYKA_BUILD_SLOT
    foreach ($projectName in @('PoproshaykaBot.Core', 'PoproshaykaBot.Wpf')) {
        $objRoot = Join-Path $repoRoot $projectName 'obj'
        if (-not (Test-Path -LiteralPath $objRoot)) {
            continue
        }

        if (-not [string]::IsNullOrWhiteSpace($currentSlot)) {
            $slotObjDir = Join-Path $objRoot $currentSlot
            if (Test-Path -LiteralPath $slotObjDir) {
                Remove-Item -LiteralPath $slotObjDir -Recurse -Force
            }
        }
        else {
            Get-ChildItem -LiteralPath $objRoot -File | Remove-Item -Force
            $releaseDir = Join-Path $objRoot 'Release'
            if (Test-Path -LiteralPath $releaseDir) {
                Remove-Item -LiteralPath $releaseDir -Recurse -Force
            }
        }
    }
}

function Invoke-DotnetPublish {
    param(
        [string]$Arch,
        [string]$Variant
    )

    Clear-IntermediateOutputs

    $variantDir = Join-Path $publishRoot $Variant
    $publishArgs = @(
        'publish',
        $csprojPath,
        '--configuration', 'Release',
        '--runtime', "win-$Arch",
        '--output', $variantDir,
        '-p:PublishSingleFile=true',
        '-p:PublishReadyToRun=true',
        '-p:UpdatableBuild=true',
        "-p:Version=$Version"
    )

    if ($Variant -eq 'portable') {
        $publishArgs += @(
            '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-p:PortableMode=true',
            '--self-contained'
        )
    }
    else {
        $publishArgs += '--no-self-contained'
    }

    Write-Output ""
    Write-Output "==> dotnet $($publishArgs -join ' ')"
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish завершился с кодом $LASTEXITCODE (arch=$Arch, variant=$Variant)."
    }

    $sourceExe = Join-Path $variantDir 'PoproshaykaBot.Wpf.exe'
    if (-not (Test-Path -LiteralPath $sourceExe)) {
        throw "Ожидаемый файл не найден: $sourceExe"
    }

    $suffix = if ($Variant -eq 'portable') { "-$Arch-portable" } else { "-$Arch" }
    $exeName = "PoproshaykaBot-v$Version$suffix.exe"
    $zipName = "PoproshaykaBot-v$Version$suffix.zip"
    $exePath = Join-Path $OutputDir $exeName
    $zipPath = Join-Path $OutputDir $zipName

    if (Test-Path -LiteralPath $exePath) { Remove-Item -LiteralPath $exePath -Force }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

    Move-Item -LiteralPath $sourceExe -Destination $exePath
    Compress-Archive -Path $exePath -DestinationPath $zipPath

    Write-Output "  -> $exeName"
    Write-Output "  -> $zipName"
}

function Get-TargetFramework {
    $match = Select-String -LiteralPath $csprojPath -Pattern '<TargetFramework>(.*?)</TargetFramework>'
    if (-not $match) {
        throw "Не удалось извлечь <TargetFramework> из $csprojPath."
    }

    return $match.Matches[0].Groups[1].Value.Trim()
}

function Write-ReleaseMetadata {
    param(
        [string]$Arch
    )

    $files = @(
        Get-ChildItem -LiteralPath $OutputDir -Filter "PoproshaykaBot-v$Version-$Arch*.exe"
        Get-ChildItem -LiteralPath $OutputDir -Filter "PoproshaykaBot-v$Version-$Arch*.zip"
    ) | Sort-Object Name

    if ($files.Count -eq 0) {
        return
    }

    $sumsPath = Join-Path $OutputDir "SHA256SUMS-$Arch.txt"
    $lines = foreach ($file in $files) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLower()
        "$hash  $($file.Name)"
    }
    Set-Content -LiteralPath $sumsPath -Value $lines -Encoding ascii

    $tfm = Get-TargetFramework
    $runtimePath = Join-Path $OutputDir "RUNTIME-$Arch.txt"
    Set-Content -LiteralPath $runtimePath -Value $tfm -Encoding ascii -NoNewline

    Write-Output "  -> SHA256SUMS-$Arch.txt"
    Write-Output "  -> RUNTIME-$Arch.txt"
}

try {
    foreach ($a in $Arch) {
        foreach ($v in $Variant) {
            Invoke-DotnetPublish -Arch $a -Variant $v
        }

        Write-ReleaseMetadata -Arch $a
    }
}
finally {
    if (Test-Path -LiteralPath $publishRoot) {
        Remove-Item -LiteralPath $publishRoot -Recurse -Force
    }
}

Write-Output ""
Write-Output "Готово. Артефакты в $OutputDir"
