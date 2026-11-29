namespace PoproshaykaBot.Core.Chat.Commands;

public sealed class CommandParametersDescriptor
{
    public CommandParametersDescriptor(string heading, IReadOnlyList<CommandParameterDescriptor> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(heading);
        ArgumentNullException.ThrowIfNull(items);

        Heading = heading;
        Items = items;
    }

    public string Heading { get; }

    public IReadOnlyList<CommandParameterDescriptor> Items { get; }
}
