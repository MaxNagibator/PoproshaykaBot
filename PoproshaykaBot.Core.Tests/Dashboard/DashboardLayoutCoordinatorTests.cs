using PoproshaykaBot.Core.Dashboard;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Settings.Ui;

namespace PoproshaykaBot.Core.Tests.Dashboard;

[TestFixture]
public sealed class DashboardLayoutCoordinatorTests
{
    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("dashboard-layout-coordinator");
        _coordinator = new(new(null, Path.Combine(_directory.FullName, "dashboard-layout.json")));
    }

    [TearDown]
    public void TearDown()
    {
        _directory.Delete(recursive: true);
    }

    private DirectoryInfo _directory = null!;
    private DashboardLayoutCoordinator _coordinator = null!;

    [Test]
    public void Mutate_ThatWrites_RaisesTheRevisionAndTellsTheOtherSurface()
    {
        var seen = new List<int>();

        _coordinator.LayoutChanged += (_, e) => seen.Add(e.Snapshot.Revision);

        _coordinator.Mutate(_ => TwoColumns());
        _coordinator.Mutate(current =>
        {
            current!.Tiles[0].IsCollapsed = true;

            return current;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seen, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(_coordinator.Read().Revision, Is.EqualTo(2));
            Assert.That(_coordinator.Read().Layout?.Tiles[0].IsCollapsed, Is.True);
        }
    }

    [Test]
    public void Mutate_ThatDeclinesToWrite_ChangesNothing()
    {
        _coordinator.Mutate(_ => TwoColumns());

        var raised = 0;

        _coordinator.LayoutChanged += (_, _) => raised++;

        var layout = _coordinator.Mutate(current =>
        {
            current!.Tiles[0].IsCollapsed = true;

            return null;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(raised, Is.Zero);
            Assert.That(_coordinator.Read().Revision, Is.EqualTo(1));
            Assert.That(layout?.Tiles[0].IsCollapsed, Is.False, "Отменённая правка не должна утекать в файл через возвращённую раскладку.");
        }
    }

    [Test]
    public void Commit_OfADraftTakenBeforeTheDashboardWrote_KeepsBothEdits()
    {
        _coordinator.Mutate(_ => TwoColumns());

        var draft = _coordinator.Read();

        _coordinator.Mutate(current =>
        {
            current!.Tiles[0].IsCollapsed = true;

            return current;
        });

        draft.Layout!.ColumnCount = 3;

        var result = _coordinator.Commit(draft.Layout, draft.Revision);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Merged, Is.True, "Ревизия разошлась – коммит обязан признать, что писал не в ту версию.");
            Assert.That(result.Snapshot.Layout?.ColumnCount, Is.EqualTo(3), "Правка настроек не должна пропадать из-за свёртки на дашборде.");
            Assert.That(result.Snapshot.Layout?.Tiles[0].IsCollapsed, Is.True, "Свёртка на дашборде не должна откатываться сохранением настроек.");
        }
    }

    [Test]
    public void Commit_OfAFreshDraft_ReportsNoMerge()
    {
        _coordinator.Mutate(_ => TwoColumns());

        var draft = _coordinator.Read();
        var result = _coordinator.Commit(draft.Layout!, draft.Revision);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Merged, Is.False);
            Assert.That(result.Snapshot.Revision, Is.EqualTo(2));
        }
    }

    [Test]
    public void MigrateIfLegacyOrIncompatible_CreatesBackupAndResetsLegacyLayout_PreservingAllTypeIdsHidden()
    {
        var layoutPath = Path.Combine(_directory.FullName, "dashboard-layout.json");
        var legacyJson = """
            {
              "dashboard": {
                "columnCount": 3,
                "rowCount": 5,
                "tiles": [
                  { "id": "stream-info", "typeId": "stream-info", "order": 0, "row": 0, "column": 0, "columnSpan": 1, "rowSpan": 1, "isVisible": true },
                  { "id": "logs", "typeId": "logs", "order": 1, "row": 1, "column": 0, "columnSpan": 1, "rowSpan": 1, "isVisible": true },
                  { "id": "twitch-chat", "typeId": "twitch-chat", "order": 2, "row": 0, "column": 2, "columnSpan": 1, "rowSpan": 5, "isVisible": true }
                ]
              },
              "mainWindow": { "width": 1100, "height": 800 }
            }
            """;
        File.WriteAllText(layoutPath, legacyJson);

        var coordinator = new DashboardLayoutCoordinator(new(null, layoutPath));
        var hostTypeIds = new HashSet<string>(StringComparer.Ordinal) { "stream-channels", "stream-info", "twitch-chat", "multiplatform-chat" };
        var markerTypeIds = new HashSet<string>(StringComparer.Ordinal) { "stream-channels", "multiplatform-chat" };

        var migrated = coordinator.MigrateIfLegacyOrIncompatible(TwoColumnsWithMarkers, hostTypeIds, markerTypeIds);

        var backups = Directory.GetFiles(_directory.FullName, "dashboard-layout.pre-migration-*.json");
        var persisted = coordinator.Read().Layout!;
        var mainWindow = new DashboardLayoutStore(null, layoutPath).LoadMainWindow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrated, Is.Not.Null);
            Assert.That(backups, Has.Length.EqualTo(1));
            Assert.That(File.ReadAllText(backups[0]), Is.EqualTo(legacyJson));
            Assert.That(persisted.Tiles.Single(t => t.TypeId == "logs").IsVisible, Is.False);
            Assert.That(persisted.Tiles.Single(t => t.TypeId == "stream-info").IsVisible, Is.False);
            Assert.That(persisted.Tiles.Single(t => t.TypeId == "stream-channels").IsVisible, Is.True);
            Assert.That(persisted.Tiles.Single(t => t.TypeId == "twitch-chat").IsVisible, Is.True);
            Assert.That(persisted.Tiles.Single(t => t.TypeId == "multiplatform-chat").IsVisible, Is.False);
            Assert.That(persisted.Root, Is.Not.Null);
            Assert.That(mainWindow?.Width, Is.EqualTo(1100));
        }

        var secondPass = coordinator.MigrateIfLegacyOrIncompatible(TwoColumnsWithMarkers, hostTypeIds, markerTypeIds);
        Assert.Multiple(() =>
        {
            Assert.That(secondPass, Is.Null, "Повторная загрузка валидной раскладки не должна вызывать автосброс.");
            Assert.That(Directory.GetFiles(_directory.FullName, "dashboard-layout.pre-migration-*.json"), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void MigrateIfLegacyOrIncompatible_ResetsBrokenGridWithBackup()
    {
        var layoutPath = Path.Combine(_directory.FullName, "dashboard-layout.json");
        File.WriteAllText(layoutPath, """
            {
              "dashboard": {
                "columnCount": 0,
                "rowCount": 2,
                "tiles": [
                  { "id": "stream-channels", "typeId": "stream-channels", "order": 0, "row": 0, "column": 0, "columnSpan": 1, "rowSpan": 1, "isVisible": true }
                ]
              }
            }
            """);

        var coordinator = new DashboardLayoutCoordinator(new(null, layoutPath));
        var migrated = coordinator.MigrateIfLegacyOrIncompatible(TwoColumnsWithMarkers);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrated, Is.Not.Null);
            Assert.That(migrated!.ColumnCount, Is.EqualTo(2));
            Assert.That(Directory.GetFiles(_directory.FullName, "dashboard-layout.pre-migration-*.json"), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void MigrateIfLegacyOrIncompatible_WhenBackupFails_LeavesFileUntouchedAndReturnsNull()
    {
        var layoutPath = Path.Combine(_directory.FullName, "dashboard-layout.json");
        var legacyJson = """
            {
              "dashboard": {
                "columnCount": 0,
                "rowCount": 2,
                "tiles": [
                  { "id": "stream-channels", "typeId": "stream-channels", "order": 0, "row": 0, "column": 0, "columnSpan": 1, "rowSpan": 1, "isVisible": true }
                ]
              }
            }
            """;
        File.WriteAllText(layoutPath, legacyJson);

        var coordinator = new DashboardLayoutCoordinator(new FailingBackupLayoutStore(layoutPath));
        var migrated = coordinator.MigrateIfLegacyOrIncompatible(TwoColumnsWithMarkers);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrated, Is.Null);
            Assert.That(File.ReadAllText(layoutPath), Is.EqualTo(legacyJson));
        }
    }

    private sealed class FailingBackupLayoutStore(string filePath) : DashboardLayoutStore(null, filePath)
    {
        public override bool TryCreateBackup(string suffix = "pre-migration") => false;
    }

    private static DashboardLayoutSettings TwoColumnsWithMarkers()
    {
        return new()
        {
            ColumnCount = 2,
            RowCount = 1,
            Tiles =
            [
                new() { Id = "stream-channels", TypeId = "stream-channels", Order = 0, Column = 0, IsVisible = true },
                new() { Id = "twitch-chat", TypeId = "twitch-chat", Order = 1, Column = 1, IsVisible = true },
            ],
        };
    }

    private static DashboardLayoutSettings TwoColumns()
    {
        return new()
        {
            ColumnCount = 2,
            RowCount = 1,
            Tiles =
            [
                new() { Id = "stream-info", TypeId = "stream-info", Order = 0 },
                new() { Id = "polls-control", TypeId = "polls-control", Order = 1, Column = 1 },
            ],
        };
    }
}
