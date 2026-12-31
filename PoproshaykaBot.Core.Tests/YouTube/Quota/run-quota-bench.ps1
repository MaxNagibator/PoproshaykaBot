#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$project = Join-Path $root 'PoproshaykaBot.Core.Tests/PoproshaykaBot.Core.Tests.csproj'
$out = Join-Path $root 'artifacts/youtube-quota-bench' (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
$dotnet = Join-Path $env:ProgramFiles 'dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
}
[void][IO.Directory]::CreateDirectory($out)
$log = Join-Path $out 'test.log'
$trx = Join-Path $out 'results.trx'
$csv = Join-Path $out 'results.csv'
Push-Location -LiteralPath $root
try {
    & $dotnet test $project --filter 'TestCategory=YouTubeQuotaBench' --nologo --verbosity quiet `
        '-p:POPROSHAYKA_BUILD_SLOT=quota-bench' --results-directory $out --logger 'trx;LogFileName=results.trx' *> $log
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $trx)) {
        throw "Не удалось выполнить проверки. Журнал $log"
    }
}
finally {
    Pop-Location
}
[xml]$result = Get-Content -LiteralPath $trx -Raw
$rows = foreach ($test in $result.TestRun.Results.UnitTestResult) {
    if ($test.outcome -ne 'Passed') {
        throw "Проверка не прошла. Подробности в $trx"
    }
    foreach ($line in ($test.Output.StdOut -split '\r?\n')) {
        if ($line -match '^quota-bench (.+)$') {
            $item = ConvertFrom-Json -InputObject $Matches[1]
            [pscustomobject]@{
                'Сценарий' = $item.scenario
                'Режим' = $item.mode
                'Период' = $item.period
                'Запросы' = $item.calls
                'Единицы' = $item.units
                'Сообщения' = $item.delivered
                'Макс. задержка, с' = $item.maxSeconds
            }
        }
    }
}
if (-not $rows) {
    throw "В результатах нет измерений. Проверьте $trx"
}
$rows = $rows | Sort-Object -Property 'Сценарий', 'Режим', 'Период'
$rows | Export-Csv -LiteralPath $csv -Encoding utf8BOM -UseCulture -NoTypeInformation
Write-Host 'Модель без обращений к YouTube. В таблице указаны запросы Data API и расчётные единицы квоты.'
$rows | Format-Table -AutoSize -Wrap
Write-Host "Результаты сохранены в $csv"
