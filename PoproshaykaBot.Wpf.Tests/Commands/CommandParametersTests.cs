using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using System.IO;
using CoreCommandParameterKind = PoproshaykaBot.Core.Chat.Commands.CommandParameterKind;

namespace PoproshaykaBot.Wpf.Tests.Commands;

[TestFixture]
public class CommandParametersTests
{
    private sealed class SyntheticParameterizedCommand(CommandParametersDescriptor? descriptor) : IChatCommand
    {
        public string Canonical => "custom";
        public IReadOnlyCollection<string> Aliases => [];
        public string Description => "синтетическая команда с параметрами";
        public CommandParametersDescriptor? Parameters => descriptor;

        public bool CanExecute(CommandContext context) => true;

        public Task<OutgoingMessage?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult<OutgoingMessage?>(null);
    }

    private sealed class StubUnsavedPrompt : IUnsavedChangesPrompt
    {
        public UnsavedChangesDecision Ask(string subject, string action) => UnsavedChangesDecision.Save;
    }

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "poproshayka-cmd-params-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public void Synthetic_command_with_declared_parameters_renders_and_saves_without_modifying_TryCreate()
    {
        var descriptor = new CommandParametersDescriptor(
            "Свои поля",
            [
                new("Заголовок", "Подсказка текста", CoreCommandParameterKind.Text,
                    s => s.Twitch.Messages.DonateCommandMessage,
                    (s, text) => s.Twitch.Messages.DonateCommandMessage = text.Trim(),
                    text => string.IsNullOrWhiteSpace(text) ? "Поле не может быть пустым" : null),
                new("Многострочный блок", string.Empty, CoreCommandParameterKind.Multiline,
                    s => s.SpecialCommands.SuccessMessage,
                    (s, text) => s.SpecialCommands.SuccessMessage = text),
                new("Число", string.Empty, CoreCommandParameterKind.Number,
                    s => CommandParameterDescriptor.FormatNumber(s.SpecialCommands.X2IllsonCoins),
                    (s, text) => s.SpecialCommands.X2IllsonCoins = CommandParameterDescriptor.ParseNumber(text, 0)),
                new("Список", string.Empty, CoreCommandParameterKind.List,
                    s => string.Join(Environment.NewLine, s.SpecialCommands.AllowedUsers),
                    (s, text) => s.SpecialCommands.AllowedUsers = [.. CommandParameterDescriptor.SplitList(text)]),
            ]);

        var command = new SyntheticParameterizedCommand(descriptor);
        var vm = CommandParametersViewModel.TryCreate(command);

        Assert.That(vm, Is.Not.Null);

        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        vm!.Load(settingsManager.Current);

        Assert.Multiple(() =>
        {
            Assert.That(vm.Heading, Is.EqualTo("Свои поля"));
            Assert.That(vm.Items, Has.Count.EqualTo(4));
            Assert.That(vm.Items[0].Kind, Is.EqualTo(PoproshaykaBot.Wpf.ViewModels.CommandParameterKind.Text));
            Assert.That(vm.Items[0].HasHint, Is.True);
            Assert.That(vm.Items[1].Kind, Is.EqualTo(PoproshaykaBot.Wpf.ViewModels.CommandParameterKind.Multiline));
            Assert.That(vm.Items[1].IsMultiline, Is.True);
            Assert.That(vm.Items[2].Kind, Is.EqualTo(PoproshaykaBot.Wpf.ViewModels.CommandParameterKind.Number));
            Assert.That(vm.Items[3].Kind, Is.EqualTo(PoproshaykaBot.Wpf.ViewModels.CommandParameterKind.List));
            Assert.That(vm.Items[3].IsMultiline, Is.True);
            Assert.That(vm.IsDirty, Is.False);
        });

        vm.Items[0].Text = "   ";
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsDirty, Is.True);
            Assert.That(vm.Validate(), Is.False);
            Assert.That(vm.HasErrors, Is.True);
        });

        var settingsStore = new CommandSettingsStore(null, Path.Combine(_root, "commands.json"));
        var usage = new CommandUsageRepository(TimeProvider.System);
        var processor = new ChatCommandProcessor([command], settingsStore, usage, NullLogger<ChatCommandProcessor>.Instance);
        var page = new CommandsPageViewModel(
            processor,
            settingsStore,
            settingsManager,
            usage,
            new StubUnsavedPrompt(),
            new AccountsStore(null, Path.Combine(_root, "accounts.json")),
            NullLogger<CommandsPageViewModel>.Instance);

        page.SelectedRow = page.Rows.Single();
        page.Parameters!.Items[0].Text = "  Кастомный ответ  ";
        page.Parameters.Items[2].Text = "77,5";
        page.SaveParametersCommand.Execute(null);

        var reloaded = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json")).Current;

        Assert.Multiple(() =>
        {
            Assert.That(page.HasParameters, Is.True);
            Assert.That(reloaded.Twitch.Messages.DonateCommandMessage, Is.EqualTo("Кастомный ответ"));
            Assert.That(reloaded.SpecialCommands.X2IllsonCoins, Is.EqualTo(77.5m));
        });
    }

    [Test]
    public void Command_without_parameters_or_empty_descriptor_returns_null()
    {
        var empty = new SyntheticParameterizedCommand(new CommandParametersDescriptor("Пусто", []));
        var none = new SyntheticParameterizedCommand(null);

        Assert.Multiple(() =>
        {
            Assert.That(CommandParametersViewModel.TryCreate(empty), Is.Null);
            Assert.That(CommandParametersViewModel.TryCreate(none), Is.Null);
        });
    }
}
