#requires -Version 7.0
<#
.SYNOPSIS
    Собирает WPF Release и измеряет задержки на рабочем столе Windows.
.DESCRIPTION
    Запускает видимые окна с синтетическими профилями и автоматической навигацией.
    Оставьте их полностью видимыми до завершения прогона. Окно другого приложения,
    сворачивание или недоступный показ кадра прерывают серию.
.PARAMETER Monitor
    Номер дисплея Windows (DISPLAY1, DISPLAY2 и т. д.). По умолчанию используется основной монитор.
.EXAMPLE
    pwsh -NoProfile -File .\scripts\measure-wpf-responsiveness.ps1
.EXAMPLE
    pwsh -NoProfile -File .\scripts\measure-wpf-responsiveness.ps1 -Monitor 3
#>
[CmdletBinding()]
param([ValidateRange(1, [int]::MaxValue)][Nullable[int]]$Monitor)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Измерение WPF доступно только в Windows.' }

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$support = Join-Path $PSScriptRoot 'wpf-responsiveness'
$stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMdd-HHmmss-fff', [CultureInfo]::InvariantCulture)
$work = Join-Path $repo ".kc/scratch/wpf-responsiveness/$stamp-$PID"
$artifacts = Join-Path $repo '.kc/artifacts/261212-performance-wpf-responsiveness'
$null = New-Item -ItemType Directory -Path $work
$sdk = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$dotnet = if ($sdk) { $sdk.Source } else { Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet/dotnet.exe' }
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw 'Установите .NET 10 SDK для Windows и запустите команду снова.' }

function Invoke-Build([string]$Project, [string[]]$Arguments, [string]$Log) {
    & $dotnet build $Project -c Release -nr:false @Arguments *> $Log
    if ($LASTEXITCODE -ne 0) { throw "Сборка Release завершилась с ошибкой. Журнал: $Log" }
}

$slot = 'wpf-responsiveness'
$oldSlot = $env:POPROSHAYKA_BUILD_SLOT
$lockPath = Join-Path (Split-Path -Parent $work) 'build.lock'
try {
    $buildLock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
} catch [IO.IOException] {
    throw 'Другой прогон уже использует сборку измерителя. Дождитесь его завершения и повторите команду.'
}
try {
    Write-Host 'Собирается WPF Release.'
    $env:POPROSHAYKA_BUILD_SLOT = $slot
    $project = Join-Path $repo 'PoproshaykaBot.Wpf/PoproshaykaBot.Wpf.csproj'
    $appBin = Join-Path $repo "PoproshaykaBot.Wpf/bin/$slot/Release/net10.0-windows"
    Invoke-Build $project @('-p:RestoreLockedMode=true') (Join-Path $work 'build-app.log')

    [xml]$versions = Get-Content -LiteralPath (Join-Path $repo 'Directory.Packages.props') -Raw
    $version = $versions.SelectSingleNode("//PackageVersion[@Include='KeepShell.Testing']").Version
    $testing = Join-Path $work 'KeepShell.Testing.dll'
    $package = [IO.Compression.ZipFile]::OpenRead((Join-Path $repo "packages/KeepShell.Testing.$version.nupkg"))
    try {
        $library = @($package.Entries | Where-Object FullName -Match '^lib/net10\.0-windows[^/]*/KeepShell\.Testing\.dll$')
        if ($library.Count -ne 1) { throw "Не удалось найти измеритель в пакете KeepShell.Testing $version." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($library[0], $testing)
    } finally { $package.Dispose() }

    $probeBin = Join-Path $work 'probe'
    $probeProject = Join-Path $support 'Probe.csproj'
    Invoke-Build $probeProject @('-o', $probeBin, '-p:ImportDirectoryBuildProps=false',
        '-p:ImportDirectoryPackagesProps=false', "-p:AppOutput=$appBin", "-p:TestingAssembly=$testing") (Join-Path $work 'build-probe.log')
    $env:POPROSHAYKA_BUILD_SLOT = $oldSlot
    $exe = Join-Path $appBin 'PoproshaykaBot.Wpf.exe'
    $probe = Join-Path $probeBin 'Probe.dll'

    $fixtures = Join-Path $work 'profiles'
    $fixtureGenerator = Join-Path $support 'synthetic-profiles.ps1'
    . $fixtureGenerator
    . (Join-Path $support 'profile-copies.ps1')
    New-ResponsivenessProfiles $fixtures
    $profileCopies = [Collections.Generic.List[object]]::new()

    function Invoke-Scenario([string]$Name,[string]$Mode,[string]$Seed,[string]$Route,[int]$Width,[int]$Height) {
        $folder = Join-Path $work $Name
        $null = New-Item -ItemType Directory -Path $folder
        $profileCopies.AddRange(@(Copy-ScenarioProfile (Join-Path $fixtures $Seed) $folder))
        '{"twitch":{"clientId":"gallery"}}' | Set-Content -LiteralPath (Join-Path $folder 'settings/settings.json') -Encoding utf8
        @"
_system_theme = "light"
[ui.migration]
legacy_import_dismissed = true
[ui.window]
width = $Width.0
height = $Height.0
[ui.shell]
font_scale = "1.0"
last_page = "overview"
"@ | Set-Content -LiteralPath (Join-Path $folder 'settings/ui-preferences.toml') -Encoding utf8
        $path = Join-Path $folder 'result.json'
        $start = [Diagnostics.ProcessStartInfo]::new($exe, '--ui-smoke')
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.WorkingDirectory = $appBin
        $start.Environment['DOTNET_STARTUP_HOOKS'] = $probe
        $start.Environment['POPROSHAYKA_BASE_DIR'] = $folder
        $start.Environment['POPROSHAYKA_RESPONSIVENESS_RESULT'] = $path
        $start.Environment['POPROSHAYKA_RESPONSIVENESS_TESTING'] = $testing
        $start.Environment['POPROSHAYKA_RESPONSIVENESS_MODE'] = $Mode
        $start.Environment['POPROSHAYKA_RESPONSIVENESS_ROUTE'] = $Route
        $start.Environment['POPROSHAYKA_RESPONSIVENESS_MONITOR'] = if ($null -ne $Monitor) { "\\.\DISPLAY$Monitor" } else { '' }
        $stdout = [IO.File]::Create((Join-Path $folder 'app-stdout.log'))
        try {
            $stderr = [IO.File]::Create((Join-Path $folder 'app-stderr.log'))
            try {
                $process = [Diagnostics.Process]::Start($start)
                try {
                    $copyOut = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
                    $copyError = $process.StandardError.BaseStream.CopyToAsync($stderr)
                    while (!$process.WaitForExit(250)) {}
                    [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($copyOut, $copyError)).GetAwaiter().GetResult()
                    $code = $process.ExitCode
                } finally {
                    if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
                    $process.Dispose()
                }
            } finally { $stderr.Dispose() }
        } finally { $stdout.Dispose() }
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Приложение завершилось до результата измерения (код $code). Журналы прогона: $folder"
        }
        $result = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        if ($result.Status -eq 'refused') { throw $result.Message }
        if ($code -ne 0 -or $result.Status -ne 'ok') { throw "Измерение завершилось с ошибкой. Журналы прогона: $folder" }
        return $result
    }

    function Get-Metrics([double[]]$Values, [double]$MedianGoal, [Nullable[double]]$P95Goal) {
        $ordered = @($Values | Sort-Object)
        $left = [int][Math]::Floor(($ordered.Count - 1) / 2)
        $right = [int][Math]::Ceiling(($ordered.Count - 1) / 2)
        $median = ($ordered[$left] + $ordered[$right]) / 2
        $p95 = $ordered[[int][Math]::Ceiling($ordered.Count * 0.95) - 1]
        [ordered]@{
            TargetMedianMs = $MedianGoal; MedianMs = [Math]::Round($median, 3)
            TargetP95Ms = $P95Goal; P95Ms = [Math]::Round($p95, 3); Repeats = $ordered.Count
            Passed = $median -le $MedianGoal -and ($null -eq $P95Goal -or $p95 -le $P95Goal)
        }
    }

    Write-Host 'Откроются окна с синтетическими профилями. Оставьте их полностью видимыми до итога.'
    Write-Host '1/3. Четвёртый вход в «Бот».'
    $botRuns = @(foreach ($number in 1..4) { Invoke-Scenario "bot-$number" bot typical 'streams multistream users bot' 970 1050 })
    $bot = @(foreach ($run in $botRuns) {
        if (($run.Samples.Page -join ' ') -ne 'streams multistream users bot') { throw 'Неполный маршрут «Бот».' }
        $run.Samples[-1].InputMs
    })

    Write-Host '2/3. Первый обход большого профиля.'
    $orders = @('users streams multistream','users multistream streams','streams users multistream',
        'streams multistream users','multistream users streams','multistream streams users')
    $heavyRuns = @(for ($number = 0; $number -lt $orders.Count; $number++) {
        Invoke-Scenario "heavy-$($number + 1)" heavy heavy $orders[$number] 970 1050
    })
    $heavy = @(for ($number = 0; $number -lt $orders.Count; $number++) {
        $samples = $heavyRuns[$number].Samples
        if (($samples.Page -join ' ') -ne $orders[$number]) { throw 'Неполный обход большого профиля.' }
        ($samples.InputMs | Measure-Object -Sum).Sum
    })

    Write-Host '3/3. Изменение ширины истории стримов.'
    $resizeRuns = @(foreach ($number in 1..2) { Invoke-Scenario "resize-$number" resize typical 'streams' 1440 900 })
    $resize = @(foreach ($run in $resizeRuns) {
        if ($run.Samples.Count -ne 48) { throw 'Неполная серия изменения ширины.' }
        $run.Samples.Where({ $_.Cycle -gt 2 }).InputMs
    })
    if ($bot.Count -ne 4 -or $heavy.Count -ne 6 -or $resize.Count -ne 88) { throw 'Число наблюдений не совпало со сценарием.' }

    $metrics = [ordered]@{
        FourthBot = Get-Metrics $bot 250 $null
        HeavyFirst = Get-Metrics $heavy 650 $null
        HistoryResize = Get-Metrics $resize 62.37 78.22
    }
    $names = @{ FourthBot = 'Четвёртый вход в «Бот»'; HeavyFirst = 'Первый обход большого профиля'; HistoryResize = 'Ширина истории' }
    $null = New-Item -ItemType Directory -Path $artifacts -Force
    $output = Join-Path $artifacts "wpf-interactive-$stamp-$PID.json"
    [ordered]@{
        SchemaVersion = 1; Status = 'valid'; TimestampUtc = $stamp; Passed = -not ($metrics.Values.Passed -contains $false)
        AppVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion; KeepShellTestingVersion = $version
        ProfileGeneratorSHA256 = (Get-FileHash -LiteralPath $fixtureGenerator -Algorithm SHA256).Hash
        Metrics = $metrics; Runs = [ordered]@{ FourthBot = $botRuns; HeavyFirst = $heavyRuns; HistoryResize = $resizeRuns }
    } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$output.tmp" -Encoding utf8
    [IO.File]::Move("$output.tmp", $output)
    Remove-UnchangedProfileCopies $work $profileCopies.ToArray()

    $ru = [CultureInfo]::GetCultureInfo('ru-RU')
    foreach ($key in $metrics.Keys) {
        $item = $metrics[$key]
        $state = if ($item.Passed) { 'прошло' } else { 'нет' }
        $target = $item.TargetMedianMs.ToString('0.##', $ru)
        $value = $item.MedianMs.ToString('0.##', $ru)
        if ($null -ne $item.TargetP95Ms) {
            $target += '/' + $item.TargetP95Ms.ToString('0.##', $ru)
            $value += '/' + $item.P95Ms.ToString('0.##', $ru)
        }
        Write-Host ("{0} · цель {1} мс · медиана {2}{3} мс · наблюдений {4} · {5}" -f
            $names[$key], $target, $value, $(if($null -ne $item.TargetP95Ms){' (медиана/p95)'}else{''}), $item.Repeats, $state)
    }
    Write-Host "JSON: $output"
} catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    exit 2
} finally {
    $env:POPROSHAYKA_BUILD_SLOT = $oldSlot
    $buildLock.Dispose()
}
