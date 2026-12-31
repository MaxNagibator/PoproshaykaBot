# The same deterministic populations, schedules and records as the WPF performance stand.
function New-ResponsivenessProfiles([string]$Destination) {
    $culture = [CultureInfo]::InvariantCulture
    $epoch = [DateTimeOffset]::new(2026, 12, 10, 12, 0, 0, [TimeSpan]::Zero)
    $namespaceDns = [Convert]::FromHexString('6BA7B8109DAD11D180B400C04FD430C8')
    $games = @('Just Chatting','Minecraft','Science & Technology','Cities: Skylines II','Music','Art')
    $profileNames = @('Лекция','Игра','Длинное название профиля для вечернего эфира с вопросами зрителей')

    function Get-AuditTime([DateTimeOffset]$Date) {
        $Date.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", $culture)
    }

    function New-AuditId([int]$Number) {
        $name = [Text.Encoding]::UTF8.GetBytes('audit.test.' + $Number.ToString($culture))
        $hash = [Security.Cryptography.SHA1]::HashData([byte[]]($namespaceDns + $name))
        $hash[6] = ($hash[6] -band 0x0F) -bor 0x50
        $hash[8] = ($hash[8] -band 0x3F) -bor 0x80
        [Guid]::ParseExact([Convert]::ToHexString([byte[]]$hash[0..15]), 'N').ToString()
    }

    function Save-AuditJson([string]$File, $Data) {
        ConvertTo-Json -InputObject $Data -Depth 14 | Set-Content -LiteralPath $File -Encoding utf8
    }

    $first = Get-AuditTime ($epoch.AddDays(-700))
    foreach ($seed in @(
        @{ Name = 'typical'; Twitch = 450; YouTube = 21; Streams = 269 },
        @{ Name = 'heavy'; Twitch = 5000; YouTube = 1500; Streams = 400 }
    )) {
        $folder = Join-Path $Destination $seed.Name
        $settings = Join-Path $folder 'settings'
        $null = New-Item -ItemType Directory -Path $settings
        $profiles = @(for ($i = 0; $i -lt 7; $i++) {
            [ordered]@{
                id = New-AuditId (-$i - 1); name = $profileNames[$i % 3] + ' ' + ($i + 1)
                title = 'Обсуждаем итоги недели и отвечаем на вопросы зрителей'
                gameId = '509658'; gameName = 'Just Chatting'; broadcasterLanguage = 'ru'
                tags = @('Общение'); obsSceneName = 'Основная'; currentNumber = 42 + $i
            }
        })
        Save-AuditJson (Join-Path $settings 'broadcast-profiles.json') @{ profiles = $profiles }

        $viewers = [Collections.Generic.List[object]]::new()
        $accounts = [Collections.Generic.List[object]]::new()
        $counters = [Collections.Generic.List[object]]::new()
        for ($i = 0; $i -lt ($seed.Twitch + $seed.YouTube); $i++) {
            $isTwitch = $i -lt $seed.Twitch
            $platform = if ($isTwitch) { 'Twitch' } else { 'YouTube' }
            $id = if ($isTwitch) { (50000 + $i).ToString($culture) } else { 'UC' + $i.ToString('D22', $culture) }
            $channel = if ($isTwitch) { '1001' } else { 'UC0000000000000000000001' }
            $name = if ($i -eq 1) { 'long_viewer_name_20261212' } else {
                $prefix = if ($i % 5 -eq 0) { 'alex' } else { 'viewer' }
                $prefix + '_' + $i.ToString('D5', $culture)
            }
            $last = Get-AuditTime ($epoch.AddMinutes(-$i))
            $count = 10 + (7919 * $i + 5300) % 6000
            if ($isTwitch) {
                $viewers.Add([ordered]@{ userId = $id; name = $name; messageCount = $count
                    penaltyPoints = $i % 19; bonusPoints = $i % 47; firstSeen = $first; lastSeen = $last })
            }
            $accounts.Add([ordered]@{ platform = $platform; userId = $id; name = $name; firstSeen = $first; lastSeen = $last })
            $counters.Add([ordered]@{ platform = $platform; channelId = $channel; userId = $id; messageCount = $count
                penaltyPoints = $i % 19; bonusPoints = $i % 47; firstSeen = $first; lastSeen = $last })
        }
        Save-AuditJson (Join-Path $folder 'users_statistics.json') $viewers
        Save-AuditJson (Join-Path $folder 'user_statistics_catalog.json') ([ordered]@{
            schemaVersion = 1
            migration = [ordered]@{ version = 1; completedAtUtc = Get-AuditTime $epoch; migratedPlatforms = @('Twitch','YouTube') }
            accounts = $accounts; channelCounters = $counters; unattributedCounters = @(); accountLinks = @()
        })

        $sessions = [Collections.Generic.List[object]]::new()
        $broadcasts = [Collections.Generic.List[object]]::new()
        for ($i = 0; $i -lt $seed.Streams; $i++) {
            $start = $epoch.AddDays(-$i)
            $minutes = 60 + (7 * $i) % 180
            $end = $start.AddMinutes($minutes)
            $people = if ($seed.Streams -lt 300) { 2 + $i % 4 } else { 30 + $i % 50 }
            $chatters = @(for ($j = 0; $j -lt $people; $j++) {
                $viewer = $viewers[($i * 37 + $j) % $seed.Twitch]
                [ordered]@{ userId = $viewer.userId; displayName = $viewer.name; messageCount = 1 + ($j * 13 + $i) % 28 }
            })
            $title = if ($i % 3 -eq 0) { 'Большой разбор вопросов зрителей и планы на новый сезон' } else { 'Вечерний эфир ' + ($seed.Streams - $i) }
            $count = [int]($chatters.messageCount | Measure-Object -Sum).Sum
            $parts = if ($i % 5 -eq 0) { 2 } else { 1 }
            $peak = 45 + $i % 40
            $average = 17 + $i % 19
            $segments = @(for ($j = 0; $j -lt $parts; $j++) {
                [ordered]@{
                    startedAt = Get-AuditTime ($start.AddMinutes($minutes * $j / $parts))
                    endedAt = Get-AuditTime ($start.AddMinutes($minutes * ($j + 1) / $parts))
                    game = $games[($i + $j) % $games.Count]; title = $title
                    messageCount = [int]([Math]::Floor($count * ($j + 1) / $parts) - [Math]::Floor($count * $j / $parts))
                    peakViewers = $peak; averageViewers = $average
                }
            })
            $streamId = New-AuditId $i
            $hidden = $seed.Streams -ge 300 -and $i % 27 -eq 26
            $startedAt = Get-AuditTime $start
            $endedAt = Get-AuditTime $end
            $item = [ordered]@{
                channel = 'studio_test'; title = $title; game = $segments[0].game
                messageCount = $count; chatterCount = $people; chatters = $chatters; segments = $segments
                startedAt = $startedAt; endedAt = $endedAt; peakViewers = $peak; averageViewers = $average
            }
            $session = [ordered]@{ id = $streamId; isHidden = $hidden }
            $platform = [ordered]@{ platform = 'Twitch'; streamId = $null }
            foreach ($key in $item.Keys) { $session[$key] = $item[$key]; $platform[$key] = $item[$key] }
            $sessions.Add($session)
            $broadcasts.Add([ordered]@{ id = $streamId; isHidden = $hidden
                startedAt = $startedAt; endedAt = $endedAt; peakViewers = $peak; averageViewers = $average
                platforms = @($platform) })
        }
        Save-AuditJson (Join-Path $folder 'stream_sessions.json') @{ sessions = $sessions }
        Save-AuditJson (Join-Path $folder 'broadcasts.json') ([ordered]@{
            schemaVersion = 1; broadcasts = $broadcasts; projectionOutOfDate = $false
        })
    }
}
