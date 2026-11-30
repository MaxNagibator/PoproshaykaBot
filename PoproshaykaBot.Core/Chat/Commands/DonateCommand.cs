using PoproshaykaBot.Core.Settings;

namespace PoproshaykaBot.Core.Chat.Commands;

public sealed class DonateCommand(SettingsManager settingsManager) : IChatCommand
{
    private static readonly MessageSettings MessageDefaults = new();

    private static readonly CommandParametersDescriptor CommandParameters = new("Ответ",
    [
        new("Текст ответа",
            "Пустое поле вернёт стандартный ответ.",
            CommandParameterKind.Multiline,
            settings => settings.Twitch.Messages.DonateCommandMessage,
            (settings, text) => settings.Twitch.Messages.DonateCommandMessage =
                CommandParameterDescriptor.TrimOrDefault(text, MessageDefaults.DonateCommandMessage)),
    ]);

    public string Canonical => "донат";
    public IReadOnlyCollection<string> Aliases => ["donate", "деньги"];
    public string Description => "информация о донате";
    public CommandParametersDescriptor Parameters => CommandParameters;

    public bool CanExecute(CommandContext context)
    {
        return true;
    }

    public Task<OutgoingMessage?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var text = settingsManager.Current.Twitch.Messages.DonateCommandMessage;
        return Task.FromResult<OutgoingMessage?>(OutgoingMessage.Normal(text));
    }
}
