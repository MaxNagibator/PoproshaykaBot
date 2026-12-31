using KeepShell.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using KeepShell.Bootstrap;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Di;
using PoproshaykaBot.Core.Infrastructure.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Infrastructure.Runtime;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.GameArt;
using KeepShell.Updates;
using PoproshaykaBot.Core.Update;
using PoproshaykaBot.Core.Users.Avatars;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Infrastructure.Diagnostics;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels.Diagnostics;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Parsing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using KeepShell.Updates.Wpf;

namespace PoproshaykaBot.Wpf.Tests.Diagnostics;

[TestFixture]
public class BotDiagnosticsBundleSourceTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task Экспорт_читает_реальный_ZIP_и_сохраняет_исходные_журналы(bool crashed)
    {
        const string login = "testfixturechannel";
        const string display = "Test Fixture Channel";
        const string user = "testfixtureviewer";
        const string userDisplay = "Test Fixture Viewer";
        const string message = "Напоминание из тестового эфира";
        const string token = "diagnostic-token-fixture";
        const string password = "diagnostic-password-fixture";
        var profile = Directory.CreateTempSubdirectory("diagnostics-zip");
        try
        {
            string InProfile(string name) => Path.Combine(profile.FullName, name);
            var logging = new KeepShellLoggingOptions { LogsDirectory = profile.FullName };
            var options = new DiagnosticsOptions
            {
                AppName = "PoproshaykaBot",
                DataDirectory = profile.FullName,
                BundleLogTailLines = 4,
            };
            var time = new ManualTimeProvider();
            var historyPath = InProfile(RunStateStore.FileName);
            var testedRun = Guid.NewGuid();
            var otherRun = Guid.NewGuid();
            var first = new RunStateStore(historyPath, time);
            var launch = RunLaunchInfo.Capture(profile.FullName, afterUpdate: false);
            first.BeginSession("3.2.5", launch: launch, runId: testedRun);
            if (crashed)
            {
                first.MarkFailure(RunStateStatus.FatalShutdown, new InvalidOperationException("private exception text"));
            }
            else
            {
                first.ClearCleanExit();
            }

            var attempts = new UpdateAttemptJournal(NullLogger<UpdateAttemptJournal>.Instance,
                InProfile("update-attempt.json"), testedRun);
            attempts.BeforeSwap(new PendingUpdate("3.2.6", InProfile("staged.exe"), InProfile("bot.exe"), "hash"));
            if (!crashed)
            {
                await File.WriteAllTextAsync(InProfile("update-attempt.json"), "{");
            }
            time.Advance(TimeSpan.FromMinutes(1));
            var history = new RunStateStore(historyPath, time);
            var previous = history.BeginSession("3.2.6", launch: launch, runId: otherRun);
            await File.WriteAllTextAsync(InProfile("launch-history/run-invalid.json"), "{");

            var logPath = InProfile("log-20260902.log");
            var text = $"{login} | @{login} | {display} | {user} | @{user} | {userDisplay} | {message}";
            var logFormatter = new MessageTemplateTextFormatter(BotDiagnosticLog.OutputTemplate, CultureInfo.InvariantCulture);
            var logTemplate = new MessageTemplateParser().Parse("{Message}");
            var logStart = new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero);
            string LogLine(int seconds, LogEventLevel level, string category, Guid runId, string body)
            {
                using var writer = new StringWriter(CultureInfo.InvariantCulture);
                logFormatter.Format(new LogEvent(logStart.AddSeconds(seconds), level, null, logTemplate,
                [
                    new("SourceContext", new ScalarValue(category)),
                    new("RunId", new ScalarValue(runId.ToString("N"))),
                    new("Message", new ScalarValue(body)),
                ]), writer);
                return writer.ToString().TrimEnd('\r', '\n');
            }

            await File.WriteAllLinesAsync(logPath,
            [
                "[12:00:00 INF] [Test] начало журнала без идентификатора",
                LogLine(1, LogEventLevel.Information, "ChatSender", testedRun, $"ChatSender: сообщение отправлено в канал {login} – {message}"),
                LogLine(2, LogEventLevel.Error, "Test", testedRun, $"{text} | {profile.FullName}"),
                LogLine(3, LogEventLevel.Error, "Test", testedRun, $"access_token={token} password={password}"),
                LogLine(60, LogEventLevel.Information, "Test", otherRun, "событие соседнего запуска"),
            ]);
            await using var lockedLog = new FileStream(InProfile("log-20260901.log"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, InProfile("app-settings.json"));
            settings.Mutate(value => value.Twitch.Channel = login);
            var catalog = new ChannelCatalogStore(filePath: InProfile("channels.json"));
            catalog.Mutate(value => value.Channels.Add(new ChannelCatalogEntry
            {
                ChannelId = "314159265", Platform = StreamingPlatform.Twitch, Handle = login, DisplayName = display,
            }));
            var users = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
            users.TrackMessage(new PlatformUserKey(StreamingPlatform.Twitch, "83247"), user);
            users.TrackMessage(new PlatformUserKey(StreamingPlatform.Twitch, "83248"), userDisplay);
            var privacy = new BotDiagnosticsPrivacySource(logging, settings,
                new DebugChannelStore(filePath: InProfile("debug.json")), catalog,
                new YouTubeSettingsStore(filePath: InProfile("youtube.json")), [], users);

            await using var provider = BuildProvider(withYouTubeSources: true,
                memoryHistoryPath: InProfile("memory-history.json"));
            await provider.GetRequiredService<IEventBus>().PublishAsync(
                new PlatformAuthorizationRefreshed(StreamingPlatform.Twitch, PlatformAuthRole.Bot));
            var snapshots = provider.GetRequiredService<DiagnosticsSnapshotSource>();
            var dispatcher = new ManualUiDispatcher();
            var publisher = new DiagnosticsSnapshotPublisher(dispatcher, snapshots.Capture,
                NullLogger<DiagnosticsSnapshotPublisher>.Instance);
            var card = new EventBusDiagnosticsCardViewModel(publisher).ForReport(provider.GetRequiredService<EventBusMetrics>());
            var source = new BotDiagnosticsBundleSource(
                [new DelegateSettingsSnapshotContributor(() => [new("Наблюдения", text), new("Проверка", $"{token} | {password}")])],
                snapshots, NullLogger<BotDiagnosticsBundleSource>.Instance, previous,
                webView2VersionProvider: () => null, displayMonitorProvider: () => [],
                runStateStore: history, updateAttempts: attempts, logging: logging, privacy: privacy);
            var monitor = new PerformanceMonitor(options, dispatcher, NullLogger<PerformanceMonitor>.Instance);
            var secrets = new BotDiagnosticsSecretSource(
                [new DelegateSecretValueProvider("проверка", () => [token, password])],
                NullLogger<BotDiagnosticsSecretSource>.Instance);
            var collector = new DiagnosticsCollector(monitor, new PerformanceFormat(options), options, logging, [source], [secrets], [card]);
            var files = new[] { logPath, InProfile("update-attempt.json") }
                .Concat(Directory.GetFiles(InProfile("launch-history"), "run-*.json")).ToArray();
            string[] Hashes() => files.Select(file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
            var hashes = Hashes();

            foreach (var raw in new[] { false, true })
            {
                var archivePath = collector.Save(collector.Build(raw));
                using var archive = await ZipFile.OpenReadAsync(archivePath);
                var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    await using var entryStream = await entry.OpenAsync();
                    using var reader = new StreamReader(entryStream);
                    entries.Add(entry.FullName, await reader.ReadToEndAsync());
                }

                using (Assert.EnterMultipleScope())
                {
                    var contents = entries[DiagnosticsBundle.ContentsEntry];
                    Assert.That(contents, Does.Contain("launch-history.txt | truncated | 1–2"));
                    Assert.That(contents, Does.Contain(time.GetUtcNow().ToString("O")));
                    Assert.That(contents, Does.Contain("logs/log-20260902.log | truncated | 2–5"));
                    Assert.That(contents, Does.Contain("logs/log-20260901.log | read error"));
                    Assert.That(contents, Does.Contain("2026-09-02T12:00:01.0000000+00:00 – 2026-09-02T12:01:00.0000000+00:00"));
                    Assert.That(contents, Does.Contain(crashed ? "update-attempt.json | collected" : "update-attempt.json | read error"));
                    Assert.That(entries[DiagnosticsBundle.SummaryEntry],
                        Does.Contain("PlatformAuthorizationRefreshed: 1 · 0"), "ZIP event counters in summary");
                    Assert.That(entries["bot-snapshot.txt"],
                        Does.Contain("PlatformAuthorizationRefreshed: публикаций 1, сбоев 0"));
                    Assert.That(entries["bot-snapshot.txt"], Does.Contain("liveChatMessages.streamList – вызовов 1, единиц 5")
                        .And.Contain("videos.list – вызовов 9, единиц 9")
                        .And.Contain("отказов по авторизации или квоте – 2 (оценка по 1 единице)")
                        .And.Contain("InnerTube.RateLimited – 2")
                        .And.Contain("HttpStream.RetryAfter – 3")
                        .And.Contain("REST.RetryAfter – 1")
                        .And.Contain("Увеличенные паузы без новых событий чата с запуска приложения – gRPC 4, REST 7, поток HTTP 2")
                        .And.Contain("Сигналы закрытия или недоступности чата – 5, запросы обновления эфира по ним – 1")
                        .And.Contain("Интервал чтения чата 00:00:30")
                        .And.Contain("InnerTube – 00:03:00")
                        .And.Contain("сигналы запуска OBS для поиска эфира 0")
                        .And.Contain("успешных групповых запросов 2, видео в них 8")
                        .And.Contain("Ответов мониторинга с паузой Retry-After с запуска приложения – 3")
                        .And.Contain("Предотвращено повторных действий в чате с запуска приложения: 3")
                        .And.Contain("ответов с паузой Retry-After 4, сообщений со сроком короче паузы 2"));
                    Assert.That(entries["bot-snapshot.txt"], Does.Contain("2026-11-15 PT")
                        .And.Contain("ChatRead=5, ChatSend=20").And.Contain("2026-11-14 PT")
                        .And.Contain("StreamMonitoring=9"));
                    Assert.That(entries.ContainsKey(DiagnosticsBundle.IncidentEntry), Is.EqualTo(crashed), "ZIP incident membership");
                    if (crashed && entries.TryGetValue(DiagnosticsBundle.IncidentEntry, out var incident))
                    {
                        Assert.That(incident, Does.Contain(testedRun.ToString("N")));
                        Assert.That(incident, Does.Contain(nameof(InvalidOperationException)));
                        Assert.That(incident, Does.Contain("VerifiedAndPrepared"));
                        Assert.That(incident, Does.Not.Contain("событие соседнего запуска"));
                    }

                    foreach (var entry in entries.Values)
                    {
                        Assert.That(entry, Does.Not.Contain(token).And.Not.Contain(password));
                    }

                    foreach (var name in new[] { login, display, user, userDisplay, "@" + login, "@" + user, message })
                    {
                        Assert.That(entries["settings.txt"], raw ? Does.Contain(name) : Does.Not.Contain(name), "ZIP support facts");
                        Assert.That(entries["logs/log-20260902.log"], raw ? Does.Contain(name) : Does.Not.Contain(name), "ZIP support facts");
                        if (!raw)
                        {
                            Assert.That(string.Join('\n', entries.Values), Does.Not.Contain(name), "ZIP support facts");
                        }
                    }

                    if (!raw)
                    {
                        var anonymized = entries["settings.txt"].Split(Environment.NewLine)[0]["Наблюдения: ".Length..];
                        Assert.That(anonymized, Does.Contain("<CHANNEL").And.Contain("<USER").And.Contain("<MESSAGE>"));
                        Assert.That(entries["logs/log-20260902.log"], Does.Contain(anonymized));
                        Assert.That(string.Join('\n', entries.Values), Does.Not.Contain(profile.FullName));
                    }

                    Assert.That(Hashes(), Is.EqualTo(hashes), "ZIP leaves source journal hashes unchanged");
                }
            }
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Пакет_содержит_последние_замеры_и_этап_отказа_после_перезапуска()
    {
        var profile = Directory.CreateTempSubdirectory("diagnostics-memory-history");
        try
        {
            var file = Path.Combine(profile.FullName, "memory-history.json");
            var past = new MemoryUsageSink(file, NullLogger<MemoryUsageSink>.Instance);
            var at = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
            for (var index = 0; index < 31; index++)
            {
                past.Record(new(at.AddSeconds(index * 2), 123, 32, 12345, 654321, 99, 4, MemorySampleStage.Complete));
            }

            var failedAt = at.AddSeconds(62);
            past.Record(new(failedAt, 123, 32, null, 643210, 100, null, MemorySampleStage.OwnProcess));
            await using var provider = BuildProvider(withYouTubeSources: false, memoryHistoryPath: file);
            var current = provider.GetRequiredService<MemoryUsageSink>();
            current.Record(new(failedAt.AddMinutes(2), 456, 64, 23456, 345678, 98, 3, MemorySampleStage.Complete));
            var source = new BotDiagnosticsBundleSource(
                provider.GetServices<ISettingsSnapshotContributor>(),
                provider.GetRequiredService<DiagnosticsSnapshotSource>(),
                NullLogger<BotDiagnosticsBundleSource>.Instance);

            var text = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt").Text;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(text, Does.Not.Contain(at.ToString("O")));
                Assert.That(text, Does.Contain("PID 123 (32 бит) | private bytes 12345 | доступный системный commit 654321"
                    + " | процессов в системе 99 | дочерних 4 | замер завершён"));
                Assert.That(text, Does.Contain($"{failedAt:O} | PID 123 (32 бит) | private bytes {DiagnosticsFormat.Unset}"
                    + $" | доступный системный commit 643210 | процессов в системе 100 | дочерних {DiagnosticsFormat.Unset}"
                    + " | сбой: чтение сведений о приложении"));
                Assert.That(text, Does.Contain("PID 456 (64 бит) | private bytes 23456"));
            }
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Пакет_показывает_начало_и_длительность_публикации_и_её_обработчика()
    {
        await using var provider = BuildProvider(withYouTubeSources: false);
        var metrics = provider.GetRequiredService<EventBusMetrics>();
        var start = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var handlerStart = start.AddMilliseconds(10);
        var handlerDuration = TimeSpan.FromMilliseconds(1250);
        var duration = TimeSpan.FromMilliseconds(1261);
        metrics.RecordPublish("IncomingMessage", duration, start + duration, start,
            [new("MessageHandler", handlerStart, handlerDuration)], 1);
        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance);

        var text = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt").Text;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain($"IncomingMessage | начало {start:O} | длительность {duration:c}"));
            Assert.That(text, Does.Contain($"MessageHandler | начало {handlerStart:O} | длительность {handlerDuration:c}"));
        }
    }

    [TestCase(UpdateDetailsAction.Install, "Install", "Failed", "ExecutableReplaced")]
    [TestCase(UpdateDetailsAction.Install, "Install", "Completed", "NewVersionRendered")]
    [TestCase(UpdateDetailsAction.Dismiss, "ApplyOnExit", "Completed", "NewVersionRendered")]
    public async Task Пакет_содержит_этап_и_итог_попытки_после_перезапуска(
        UpdateDetailsAction dialogAction, string recordedAction, string result, string stage)
    {
        var profile = Directory.CreateTempSubdirectory("diagnostics-update-attempt");
        try
        {
            var file = Path.Combine(profile.FullName, "attempt.json");
            var logger = NullLogger<UpdateAttemptJournal>.Instance;
            var original = new UpdateAttemptJournal(logger, file);
            const string asset = "PoproshaykaBot-v3.2.6-x64.zip";
            var version = new Version(3, 2, 6);
            var candidate = new UpdateCandidate(version, "v3.2.6",
                new UpdateVariant(UpdateKind.SingleFile, "x64", false, 10, asset, null, 1),
                "http://127.0.0.1/asset", "http://127.0.0.1/release", "Обновление");
            var pending = new PendingUpdate("3.2.6.0", Path.Combine(profile.FullName, "staged.exe"),
                Path.Combine(profile.FullName, "bot.exe"), "hash");
            original.OpenDialog(candidate, null);
            original.CloseDialog(candidate, dialogAction == UpdateDetailsAction.Dismiss ? pending : null, dialogAction);
            original.BeforeSwap(pending);
            original.Swapped(pending);

            var restarted = new UpdateAttemptJournal(logger, file);
            if (result == "Completed")
            {
                restarted.Launched(version);
            }
            else
            {
                restarted.Failed(pending);
            }

            await using var provider = BuildProvider(withYouTubeSources: false);
            var source = new BotDiagnosticsBundleSource(
                provider.GetServices<ISettingsSnapshotContributor>(),
                provider.GetRequiredService<DiagnosticsSnapshotSource>(),
                NullLogger<BotDiagnosticsBundleSource>.Instance,
                updateAttempts: restarted);
            var text = source.Collect().Single(entry => entry.Name == "update-attempt.json").Text;
            using var json = JsonDocument.Parse(text);
            var attempt = json.RootElement;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(attempt.GetProperty("sourceVersion").GetString(), Is.EqualTo(PoproshaykaBot.Wpf.Bootstrap.AppInfo.Version));
                Assert.That(attempt.GetProperty("targetVersion").GetString(), Is.EqualTo("3.2.6"));
                Assert.That(attempt.GetProperty("asset").GetString(), Is.EqualTo(asset));
                Assert.That(attempt.GetProperty("action").GetString(), Is.EqualTo(recordedAction));
                Assert.That(attempt.GetProperty("stage").GetString(), Is.EqualTo(stage));
                Assert.That(attempt.GetProperty("result").GetString(), Is.EqualTo(result));
                Assert.That(text, Does.Not.Contain(profile.FullName));
            }
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Пакет_содержит_историю_запусков_без_пути_к_профилю()
    {
        var profile = Directory.CreateTempSubdirectory("diagnostics-launch-history");
        try
        {
            var store = new RunStateStore(Path.Combine(profile.FullName, RunStateStore.FileName));
            var launch = RunLaunchInfo.Capture(profile.FullName, afterUpdate: true);
            store.BeginSession("3.2.6", "2222222", launch: launch);
            store.ClearCleanExit();
            await using var provider = BuildProvider(withYouTubeSources: false);
            var source = new BotDiagnosticsBundleSource(
                provider.GetServices<ISettingsSnapshotContributor>(),
                provider.GetRequiredService<DiagnosticsSnapshotSource>(),
                NullLogger<BotDiagnosticsBundleSource>.Instance,
                runStateStore: store);

            var text = source.Collect().Single(entry => entry.Name == "launch-history.txt").Text;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(text, Does.Contain("версия 3.2.6 | коммит 2222222"));
                Assert.That(text, Does.Contain($"процесс {launch.Architecture} | профиль {launch.ProfileId}"));
                Assert.That(text, Does.Contain("запуск после обновления: да | штатное завершение"));
                Assert.That(text, Does.Not.Contain(profile.FullName));
            }
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    // Сборка старше метки запуска писала только время; к аварии такие строки привязывает окно от старта
    // аварийного запуска до старта следующего, а дату даёт имя суточного файла.
    [Test]
    public void Аварийный_фрагмент_берёт_строки_старого_формата_по_времени_запуска()
    {
        var profile = Directory.CreateTempSubdirectory("diagnostics-old-log");
        try
        {
            var time = new ManualTimeProvider();
            var start = time.GetUtcNow();
            var historyPath = Path.Combine(profile.FullName, RunStateStore.FileName);
            var crashed = new RunStateStore(historyPath, time);
            var launch = RunLaunchInfo.Capture(profile.FullName, afterUpdate: false);
            crashed.BeginSession("3.2.4", launch: launch);
            crashed.MarkFailure(RunStateStatus.FatalShutdown, new InvalidOperationException("сбой"));
            time.Advance(TimeSpan.FromMinutes(1));
            var history = new RunStateStore(historyPath, time);
            history.BeginSession("3.2.5", launch: launch, runId: Guid.NewGuid());

            string Line(int seconds, string body) =>
                $"[{start.AddSeconds(seconds).ToLocalTime():HH:mm:ss.fff} INF] [Test] {body}";
            File.WriteAllLines(Path.Combine(profile.FullName, $"log-{start.ToLocalTime():yyyyMMdd}.log"),
            [
                Line(-10, "прошлый запуск"),
                Line(10, "перед аварией"),
                Line(90, "следующий запуск"),
            ]);
            var source = new BotDiagnosticsBundleSource([], null!, NullLogger<BotDiagnosticsBundleSource>.Instance,
                runStateStore: history, logging: new KeepShellLoggingOptions { LogsDirectory = profile.FullName });

            var events = string.Join('\n', source.CollectIncident()!.NearbyEvents);

            Assert.That(events, Does.Contain("перед аварией").And.Not.Contain("прошлый запуск").And.Not.Contain("следующий запуск"));
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Снимок_без_YouTube_источников_пишет_строки_отсутствия_данных()
    {
        await using var provider = BuildProvider(withYouTubeSources: false);
        var drops = provider.GetRequiredService<SseDropMetrics>();
        drops.IncrementClientDrops();
        provider.GetRequiredService<IBroadcastMessenger>().Send(StreamingPlatform.YouTube, "приветствие", ChatSendCategory.Greeting);
        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance);

        var snapshotEntry = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshotEntry.Text, Does.Contain("Мониторинг YouTube: данных нет"));
            Assert.That(snapshotEntry.Text, Does.Contain("Чат YouTube: данных нет"));
            Assert.That(snapshotEntry.Text, Does.Contain("Квота YouTube: данных нет"));
            Assert.That(snapshotEntry.Text, Does.Contain("потери в общей очереди 0, потери в очередях клиентов 1"));
            Assert.That(snapshotEntry.Text, Does.Contain("Отправки YouTube: пропущено до очереди 1, принято 0, отправлено 0, ошибок после приёма 0"));
            Assert.That(snapshotEntry.Text, Does.Contain("Отправки Twitch: пропущено до очереди 0"));
        }
    }

    [Test]
    public async Task Снимок_с_YouTube_источниками_форматирует_мониторинг_чат_и_квоту()
    {
        await using var provider = BuildProvider(withYouTubeSources: true);
        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance);

        var snapshotEntry = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                snapshotEntry.Text,
                Does.Contain("Мониторинг YouTube: онлайн, канал UCtarget, видео vid-1, чат chat-1, состояние: несколько активных трансляций (2)"));
            Assert.That(
                snapshotEntry.Text,
                Does.Contain($"Чат YouTube: {DiagnosticsFormat.Describe(ConnectionState.Connected)} (gRPC), канал @creator, чат chat-1, сообщений {DiagnosticsFormat.Number(42)}, разрывов курсора 1"));
            Assert.That(
                snapshotEntry.Text,
                Does.Contain(
                    $"Квота YouTube (proj-1): {DiagnosticsFormat.Number(125)} из {DiagnosticsFormat.Number(10_000)} "
                    + $"(в резерве {DiagnosticsFormat.Number(10)}, бот {DiagnosticsFormat.Number(25)}, ведущий {DiagnosticsFormat.Number(100)}"));
            Assert.That(snapshotEntry.Text, Does.Contain("запись заморожена до перезапуска"));
            Assert.That(snapshotEntry.Text, Does.Contain("локальная оценка за 2026-11-15 PT"));
            Assert.That(snapshotEntry.Text, Does.Contain("ChatRead=5, ChatSend=20, без категории=100"));
            Assert.That(snapshotEntry.Text, Does.Contain("liveChatMessages.streamList – вызовов 1, единиц 5"));
            Assert.That(snapshotEntry.Text, Does.Contain("InnerTube – 00:03:00"));
            Assert.That(snapshotEntry.Text, Does.Contain("InnerTube.RateLimited – 2"));
            Assert.That(snapshotEntry.Text, Does.Contain("поток HTTP 2"));
            Assert.That(snapshotEntry.Text, Does.Contain("Предотвращено повторных действий в чате с запуска приложения: 3"));
            Assert.That(snapshotEntry.Text, Does.Contain("сигналы запуска OBS для поиска эфира 0"));
            Assert.That(snapshotEntry.Text, Does.Contain("успешных групповых запросов 2, видео в них 8"));
            Assert.That(snapshotEntry.Text, Does.Contain("Без разбивки по методам – единиц 120"));
            Assert.That(snapshotEntry.Text, Does.Contain("videos.list – вызовов 9, единиц 9"));
            Assert.That(snapshotEntry.Text, Does.Contain("Предыдущие сутки: локальная оценка за 2026-11-14 PT"));
            Assert.That(snapshotEntry.Text, Does.Contain("2026-11-15T07:59:00.0000000+00:00, категории: StreamMonitoring=9, всего 9 из 10000"));
        }
    }

    [Test]
    public async Task Снимок_форматирует_нехватку_авторизации_бота_YouTube()
    {
        await using var provider = BuildProvider(
            withYouTubeSources: true,
            youtubeMonitor: new StubYouTubeMonitorMissingBotAuth());
        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance);

        var snapshotEntry = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt");

        Assert.That(snapshotEntry.Text, Does.Contain("состояние: нужна авторизация бота"));
    }

    [Test]
    public async Task Снимок_форматирует_неподтверждённый_доступ_аккаунта_YouTube()
    {
        await using var provider = BuildProvider(
            withYouTubeSources: true,
            youtubeMonitor: new StubYouTubeMonitorAccessUnverified());
        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance);

        var snapshotEntry = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt");

        Assert.That(snapshotEntry.Text, Does.Contain("состояние: доступ аккаунта не подтверждён"));
    }

    [Test]
    public async Task Снимок_включает_прошлый_сбой_фоновые_исключения_мониторы_и_хранилища_без_ленивого_чтения()
    {
        await using var provider = BuildProvider(withYouTubeSources: false);
        var previousRun = new PreviousRunState(
            WasUnclean: true,
            new RunStateRecord(
                1234,
                new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero),
                "3.1.0.15",
                "коммит abc1234",
                RunStateStatus.MemoryWatchdog,
                null,
                new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero)));
        var tracker = new UnobservedTaskExceptionTracker();
        tracker.Record(new AggregateException(new InvalidOperationException("do-not-leak-message")));
        tracker.Record(new AggregateException(new OperationCanceledException()));

        var userLoader = provider.GetRequiredService<UserStatisticsLoader>();
        var pollStore = provider.GetRequiredService<PollHistoryStore>();

        var source = new BotDiagnosticsBundleSource(
            provider.GetServices<ISettingsSnapshotContributor>(),
            provider.GetRequiredService<DiagnosticsSnapshotSource>(),
            NullLogger<BotDiagnosticsBundleSource>.Instance,
            previousRun: previousRun,
            unobservedExceptions: tracker,
            updateEnvironment: provider.GetRequiredService<IUpdateEnvironment>(),
            userStatisticsLoader: userLoader,
            userStatisticsRepository: provider.GetRequiredService<UserStatisticsRepository>(),
            broadcastHistoryStore: provider.GetRequiredService<BroadcastHistoryStore>(),
            activeBroadcastStore: provider.GetRequiredService<ActiveBroadcastStore>(),
            pollHistoryStore: pollStore,
            webView2VersionProvider: static () => "130.0.2849.80",
            displayMonitorProvider: static () =>
            [
                new DisplayMonitorInfo(1, true, 0, 0, 2560, 1440, 144, 144),
                new DisplayMonitorInfo(2, false, 2560, 0, 1920, 1080, null, null),
            ]);

        var entries = source.Collect().ToList();
        var settingsEntry = entries.Single(entry => entry.Name == "settings.txt");
        var snapshotEntry = entries.Single(entry => entry.Name == "bot-snapshot.txt");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settingsEntry.Text, Does.Contain("BroadcastProfileYouTubeSettings:"));
            Assert.That(settingsEntry.Text, Does.Contain("RecentCategoriesSettings:"));
            Assert.That(settingsEntry.Text, Does.Contain("Account.Contexts:"));
            Assert.That(snapshotEntry.Text, Does.Contain("Прошлый запуск: нештатно (статус MemoryWatchdog, PID 1234"));
            Assert.That(snapshotEntry.Text, Does.Contain("WebView2 Runtime: 130.0.2849.80"));
            Assert.That(snapshotEntry.Text, Does.Contain("монитор 1, основной: 0,0 2560x1440, DPI 144x144 (150 %)"));
            Assert.That(snapshotEntry.Text, Does.Contain("монитор 2: 2560,0 1920x1080, DPI недоступен"));
            Assert.That(snapshotEntry.Text, Does.Contain("Необработанные фоновые задачи: сбоев 1, отмен 1"));
            Assert.That(snapshotEntry.Text, Does.Contain("System.InvalidOperationException"));
            Assert.That(snapshotEntry.Text, Does.Not.Contain("do-not-leak-message"));
            Assert.That(snapshotEntry.Text, Does.Contain("Статистика пользователей: состояние NotRead"));
            Assert.That(snapshotEntry.Text, Does.Contain("История голосований: чтение NotRead"));
            Assert.That(userLoader.LoadState, Is.EqualTo(StatisticsLoadState.NotRead));
            Assert.That(pollStore.IsLoaded, Is.False);
        }
    }

    [Test]
    public async Task Пакет_показывает_границы_наблюдения_и_причины_из_сохранённой_истории()
    {
        var profile = Directory.CreateTempSubdirectory("diagnostics-observation-history");
        try
        {
            var historyPath = Path.Combine(profile.FullName, "broadcasts.json");
            var sessionsPath = Path.Combine(profile.FullName, "sessions.json");
            var store = new BroadcastHistoryStore(broadcastsFilePath: historyPath, streamSessionsFilePath: sessionsPath);
            var start = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
            var end = start.AddHours(1);
            Assert.That(store.TryAppend(new BroadcastRecord
            {
                StartedAt = start,
                EndedAt = end,
                Platforms =
                [
                    new()
                    {
                        Platform = StreamingPlatform.Twitch,
                        Channel = "fixture",
                        StartedAt = start,
                        EndedAt = end,
                        TrackedIntervals =
                        [
                            new()
                            {
                                StartedAt = start.AddMinutes(5),
                                EndedAt = start.AddMinutes(15),
                                OpenReason = ObservationBoundary.ChatSubscribed,
                                CloseReason = ObservationBoundary.LastCheckpoint,
                            },
                            new() { StartedAt = start.AddMinutes(40), EndedAt = end },
                        ],
                    },
                ],
            }), Is.True);

            var reopened = new BroadcastHistoryStore(broadcastsFilePath: historyPath, streamSessionsFilePath: sessionsPath);
            await using var provider = BuildProvider(withYouTubeSources: false);
            var source = new BotDiagnosticsBundleSource(
                provider.GetServices<ISettingsSnapshotContributor>(),
                provider.GetRequiredService<DiagnosticsSnapshotSource>(),
                NullLogger<BotDiagnosticsBundleSource>.Instance,
                broadcastHistoryStore: reopened);
            var snapshot = source.Collect().Single(entry => entry.Name == "bot-snapshot.txt").Text;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot, Does.Contain("учтено 00:30:00"));
                Assert.That(snapshot, Does.Contain("начало: подписка на чат установлена, конец: последнее сохранённое состояние"));
                Assert.That(snapshot, Does.Contain("начало: причина не записана, конец: причина не записана"));
                Assert.That(reopened.CaptureDiagnosticsSummary().Recent.Single().Observations.Single().Intervals!
                    .Select(interval => (interval.StartedAt, interval.EndedAt)),
                    Is.EqualTo(new[] { (start.AddMinutes(5), start.AddMinutes(15)), (start.AddMinutes(40), end) }));
            }
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    private static ServiceProvider BuildProvider(
        bool withYouTubeSources,
        IYouTubeMonitorDiagnostics? youtubeMonitor = null,
        string? memoryHistoryPath = null)
    {
        var services = new ServiceCollection();
        services
            .AddCoreInfrastructure(new UiLogSink(), disposeSerilog: false)
            .AddStatistics()
            .AddSettingsStores()
            .AddDebugChannel(DebugChannelOverride.None)
            .AddTwitchClients()
            .AddGameBoxArt(cacheOnly: true)
            .AddUserAvatars(cacheOnly: true)
            .AddChatPipeline()
            .AddStreamMonitoring()
            .AddBroadcasting()
            .AddPolls()
            .AddHttpServer()
            .AddObsIntegration()
            .AddSelfUpdate();

        if (withYouTubeSources)
        {
            services.AddSingleton<IYouTubeMonitorDiagnostics>(youtubeMonitor ?? new StubYouTubeMonitorDiagnostics());
            services.AddSingleton<IYouTubeChatDiagnostics>(new StubYouTubeChatDiagnostics());
            services.AddSingleton<IYouTubeQuotaGovernor>(new StubYouTubeQuotaGovernor());
        }

        services.AddDiagnostics(memoryHistoryPath);
        services.AddSingleton<BotConnectionManager>();
        services.AddSingleton<IBotConnectionController>(sp => sp.GetRequiredService<BotConnectionManager>());

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }

    private sealed class StubYouTubeMonitorMissingBotAuth : IYouTubeMonitorDiagnostics
    {
        public YouTubeMonitoringStatus CaptureDiagnostics() =>
            new(
                Enabled: true,
                StreamStatus.Unknown,
                YouTubeMonitorIssue.MissingBotAuth,
                "UCtarget",
                null,
                null,
                0,
                DateTimeOffset.UtcNow,
                0);
    }

    private sealed class StubYouTubeMonitorAccessUnverified : IYouTubeMonitorDiagnostics
    {
        public YouTubeMonitoringStatus CaptureDiagnostics() =>
            new(
                Enabled: true,
                StreamStatus.Unknown,
                YouTubeMonitorIssue.AccessUnverified,
                "UCtarget",
                null,
                null,
                0,
                DateTimeOffset.UtcNow,
                0);
    }

    private sealed class StubYouTubeMonitorDiagnostics : IYouTubeMonitorDiagnostics
    {
        public YouTubeMonitoringStatus CaptureDiagnostics() =>
            new(
                Enabled: true,
                StreamStatus.Online,
                YouTubeMonitorIssue.MultipleActiveBroadcasts,
                "UCtarget",
                "vid-1",
                "chat-1",
                2,
                DateTimeOffset.UtcNow,
                0, BatchedVideoRequests: 2, BatchedVideoIds: 8, RetryAfterResponses: 3);
    }

    private sealed class StubYouTubeChatDiagnostics : IYouTubeChatDiagnostics
    {
        public YouTubeChatStatus CaptureDiagnostics() =>
            new(
                ConnectionState.Connected,
                YouTubeChatTransport.GrpcStream,
                ChatReadIssue.None,
                "@creator",
                "chat-1",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                DateTimeOffset.UtcNow.AddSeconds(-2),
                DateTimeOffset.UtcNow.AddSeconds(-1),
                42,
                1,
                0,
                PollingInterval: TimeSpan.FromSeconds(30),
                TransportTime: new Dictionary<YouTubeChatTransport, TimeSpan> { [YouTubeChatTransport.InnerTube] = TimeSpan.FromMinutes(3) },
                TransportReasons: new Dictionary<string, int>
                {
                    ["InnerTube.RateLimited"] = 2, ["HttpStream.RetryAfter"] = 3, ["REST.RetryAfter"] = 1,
                },
                IdleGrpcDelays: 4, IdleRestDelays: 7, EndedChatSignals: 5, EndedChatRefreshes: 1, IdleHttpStreamDelays: 2);
    }

    private sealed class StubYouTubeQuotaGovernor : IYouTubeQuotaGovernor
    {
        public bool CanAfford(YouTubeQuotaPriority priority, int cost) => false;

        public bool TryReserve(
            PlatformAuthRole role,
            YouTubeQuotaPriority priority,
            int cost,
            out YouTubeQuotaLease lease,
            YouTubeQuotaCategory category = YouTubeQuotaCategory.Other)
        {
            lease = default!;
            return false;
        }

        public void MarkExhaustedFromServer(PlatformAuthRole role)
        {
        }

        public YouTubeQuotaStatus CaptureDiagnostics() =>
            new(
                "proj-1",
                new DateOnly(2026, 11, 15),
                DateTimeOffset.UtcNow.AddHours(3),
                10_000,
                125,
                10,
                25,
                100,
                7_500,
                ExhaustedByServer: false,
                YouTubeQuotaReliability.Reliable,
                CanWriteFile: false,
                CategoryUnits: new Dictionary<YouTubeQuotaCategory, int>
                {
                    [YouTubeQuotaCategory.ChatSend] = 20,
                    [YouTubeQuotaCategory.ChatRead] = 5,
                },
                PreviousDay: new(new(2026, 11, 14), 10_000, 9, 0, 9, true,
                    new DateTimeOffset(2026, 11, 15, 10, 59, 0, TimeSpan.FromHours(3)),
                    new Dictionary<YouTubeQuotaCategory, int> { [YouTubeQuotaCategory.StreamMonitoring] = 9 },
                    new Dictionary<string, YouTubeMethodUsage> { ["videos.list"] = new(9, 9, 2) }),
                Methods: new Dictionary<string, YouTubeMethodUsage> { ["liveChatMessages.streamList"] = new(1, 5) },
                DuplicateWrites: 3, SendRetryAfterResponses: 4, SendsExpiringBeforeRetry: 2);
    }
}
