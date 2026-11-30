using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;

namespace PoproshaykaBot.Core.Tests.Settings.Stores;

[TestFixture]
public sealed class SettingsSecretsBackupTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("settings-secrets-backup");
    }

    [TearDown]
    public void TearDown()
    {
        _directory.Delete(recursive: true);
    }

    [Test]
    public void ObsIntegrationStore_Save_LeavesNoBackupWithPassword()
    {
        var path = Path.Combine(_directory.FullName, "obs-integration.json");
        var store = new ObsIntegrationStore(Substitute.For<IEventBus>(), NullLogger<ObsIntegrationStore>.Instance, path);

        store.Save(new ObsIntegrationSettings { Password = "old-obs-password" });
        store.Save(new ObsIntegrationSettings { Password = "new-obs-password" });

        var leaks = _directory.GetFiles()
            .Where(file => file.FullName != path && File.ReadAllText(file.FullName).Contains("obs-password", StringComparison.Ordinal))
            .Select(file => file.Name);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(path + ".bak"), Is.False);
            Assert.That(leaks, Is.Empty);
            Assert.That(new ObsIntegrationStore(Substitute.For<IEventBus>(), NullLogger<ObsIntegrationStore>.Instance, path).Load().Password,
                Is.EqualTo("new-obs-password"));
        }
    }

    [Test]
    public void ObsIntegrationStore_CorruptFile_RedactsPasswordInInvalidBackup()
    {
        var path = Path.Combine(_directory.FullName, "obs-integration.json");
        File.WriteAllText(path, """{"port":"not-a-number","password":"secret-obs-password"}""");

        var loaded = new ObsIntegrationStore(Substitute.For<IEventBus>(), NullLogger<ObsIntegrationStore>.Instance, path).Load();
        var backups = Directory.GetFiles(_directory.FullName, "obs-integration.invalid-*.json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.Password, Is.Empty);
            Assert.That(backups, Has.Length.EqualTo(1));
            Assert.That(File.ReadAllText(backups[0]), Does.Not.Contain("secret-obs-password"));
        }
    }

    [Test]
    public void SettingsManager_SaveAndMutate_LeaveNoBackupWithClientSecret()
    {
        var path = Path.Combine(_directory.FullName, "settings.json");
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, path);

        var first = new AppSettings();
        first.Twitch.ClientSecret = "first-client-secret";
        manager.SaveSettings(first);

        manager.Mutate(settings => settings.Twitch.ClientSecret = "second-client-secret");

        var second = new AppSettings();
        second.Twitch.ClientSecret = "third-client-secret";
        manager.SaveSettings(second);

        var leaks = _directory.GetFiles()
            .Where(file => file.FullName != path && File.ReadAllText(file.FullName).Contains("client-secret", StringComparison.Ordinal))
            .Select(file => file.Name);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(path + ".bak"), Is.False);
            Assert.That(leaks, Is.Empty);
            Assert.That(new SettingsManager(NullLogger<SettingsManager>.Instance, path).Current.Twitch.ClientSecret,
                Is.EqualTo("third-client-secret"));
        }
    }
}
