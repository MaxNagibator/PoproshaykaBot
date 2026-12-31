namespace PoproshaykaBot.Core.Chat.Commands;

public sealed class ByeCommand(
    AudienceTracker audienceTracker,
    Settings.Stores.AutomaticMessageStore? automaticMessages = null) : IChatCommand
{
    public string Canonical => "пока";
    public IReadOnlyCollection<string> Aliases => ["bye"];
    public string Description => "попрощаться";

    public bool CanExecute(CommandContext context)
    {
        return true;
    }

    public Task<OutgoingMessage?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var audience = audienceTracker.ForPlatform(context.Platform, context.ChannelKey);
        var rule = automaticMessages?.Load().FarewellCommandRule;
        var farewell = automaticMessages is null
            ? audience.CreateFarewell(context.UserId, context.DisplayName)
            : audience.CreateFarewell(context.UserId, context.DisplayName, rule is { Enabled: true } ? rule.Text : null);

        if (string.IsNullOrWhiteSpace(farewell))
        {
            return Task.FromResult<OutgoingMessage?>(null);
        }

        return Task.FromResult<OutgoingMessage?>(OutgoingMessage.Reply(farewell, context.MessageId) with
        {
            TemplateKey = automaticMessages is null ? BotMessageKeys.Farewell : null,
            TemplateImageId = rule?.ImageId,
        });
    }
}
