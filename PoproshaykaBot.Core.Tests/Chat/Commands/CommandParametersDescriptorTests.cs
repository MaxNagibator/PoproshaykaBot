using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Settings;
using System.Net.Http;

namespace PoproshaykaBot.Core.Tests.Chat.Commands;

[TestFixture]
public class CommandParametersDescriptorTests
{
    private sealed class PlainCommand : IChatCommand
    {
        public string Canonical => "plain";
        public IReadOnlyCollection<string> Aliases => [];
        public string Description => "plain";
        public bool CanExecute(CommandContext context) => true;
        public Task<OutgoingMessage?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult<OutgoingMessage?>(null);
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "poproshayka-cmd-desc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public void Plain_command_has_no_parameters_by_default()
    {
        IChatCommand command = new PlainCommand();

        Assert.That(command.Parameters, Is.Null);
    }

    [Test]
    public void Donate_command_declares_multiline_message_parameter_with_default_fallback()
    {
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings.json"));
        IChatCommand command = new DonateCommand(manager);
        var descriptor = command.Parameters;

        Assert.That(descriptor, Is.Not.Null);
        Assert.That(descriptor!.Heading, Is.EqualTo("Ответ"));
        Assert.That(descriptor.Items, Has.Count.EqualTo(1));

        var item = descriptor.Items[0];
        var settings = new AppSettings();
        item.Write(settings, "  Новая ссылка  ");

        Assert.Multiple(() =>
        {
            Assert.That(item.Kind, Is.EqualTo(CommandParameterKind.Multiline));
            Assert.That(item.Read(settings), Is.EqualTo("Новая ссылка"));
        });

        item.Write(settings, "   ");
        Assert.That(item.Read(settings), Is.EqualTo(new MessageSettings().DonateCommandMessage));
    }

    [Test]
    public void Trump_command_declares_five_parameters_with_validation_and_list_parsing()
    {
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings.json"));
        IChatCommand command = new TrumpCommand(manager, new DummyHttpClientFactory());
        var descriptor = command.Parameters;

        Assert.That(descriptor, Is.Not.Null);
        Assert.That(descriptor!.Heading, Is.EqualTo("Параметры команды"));
        Assert.That(descriptor.Items, Has.Count.EqualTo(5));

        var coins = descriptor.Items[2];
        var price = descriptor.Items[3];
        var users = descriptor.Items[4];
        var settings = new AppSettings();

        coins.Write(settings, "12,5");
        price.Write(settings, "42.25");
        users.Write(settings, "alice\r\nBOB, alice; charlie");

        Assert.Multiple(() =>
        {
            Assert.That(coins.Kind, Is.EqualTo(CommandParameterKind.Number));
            Assert.That(coins.Validate!("-1"), Is.Not.Null);
            Assert.That(coins.Validate("0"), Is.Null);
            Assert.That(price.Kind, Is.EqualTo(CommandParameterKind.Number));
            Assert.That(price.Validate!("0"), Is.Not.Null);
            Assert.That(price.Validate("not-a-number"), Is.Not.Null);
            Assert.That(price.Validate("10,5"), Is.Null);
            Assert.That(settings.SpecialCommands.X2IllsonCoins, Is.EqualTo(12.5m));
            Assert.That(settings.SpecialCommands.X2IllsonPurchasePrice, Is.EqualTo(42.25m));
            Assert.That(users.Kind, Is.EqualTo(CommandParameterKind.List));
            Assert.That(settings.SpecialCommands.AllowedUsers, Is.EqualTo(new[] { "alice", "BOB", "charlie" }));
        });
    }
}
