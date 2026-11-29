using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Settings;
using System.ComponentModel;
using CoreCommandParameterKind = PoproshaykaBot.Core.Chat.Commands.CommandParameterKind;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed class CommandParametersViewModel : ObservableObject
{
    private CommandParametersViewModel(string heading, IReadOnlyList<CommandParameterViewModel> items)
    {
        Heading = heading;
        Items = items;

        foreach (var item in items)
        {
            item.PropertyChanged += OnItemPropertyChanged;
        }
    }

    public string Heading { get; }

    public IReadOnlyList<CommandParameterViewModel> Items { get; }

    public bool IsDirty => Items.Any(item => item.IsDirty);

    public bool HasErrors => Items.Any(item => item.HasError);

    public static CommandParametersViewModel? TryCreate(IChatCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.Parameters is not { Items.Count: > 0 } descriptor)
        {
            return null;
        }

        var items = descriptor.Items
            .Select(static item => new CommandParameterViewModel(
                item.Label,
                item.Hint,
                MapKind(item.Kind),
                item.Read,
                item.Write,
                item.Validate))
            .ToList();

        return new(descriptor.Heading, items);
    }

    public void Load(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        foreach (var item in Items)
        {
            item.Load(settings);
        }

        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(HasErrors));
    }

    public bool Validate()
    {
        var failures = Items.Count(item => !item.Validate());

        OnPropertyChanged(nameof(HasErrors));

        return failures == 0;
    }

    public void Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        foreach (var item in Items)
        {
            item.Apply(settings);
        }
    }

    private static CommandParameterKind MapKind(CoreCommandParameterKind kind)
    {
        return kind switch
        {
            CoreCommandParameterKind.Multiline => CommandParameterKind.Multiline,
            CoreCommandParameterKind.Number => CommandParameterKind.Number,
            CoreCommandParameterKind.List => CommandParameterKind.List,
            _ => CommandParameterKind.Text,
        };
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.Equals(args.PropertyName, nameof(CommandParameterViewModel.IsDirty), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(IsDirty));
        }

        if (string.Equals(args.PropertyName, nameof(CommandParameterViewModel.HasError), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(HasErrors));
        }
    }
}
