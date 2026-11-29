using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Settings;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class CommandParameterViewModel : ObservableObject
{
    private readonly Func<AppSettings, string> _read;
    private readonly Action<AppSettings, string> _write;
    private readonly Func<string, string?>? _validate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    private string _text = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    public CommandParameterViewModel(
        string label,
        string hint,
        CommandParameterKind kind,
        Func<AppSettings, string> read,
        Action<AppSettings, string> write,
        Func<string, string?>? validate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(write);

        Label = label;
        Hint = hint;
        Kind = kind;

        _read = read;
        _write = write;
        _validate = validate;
    }

    public string Label { get; }

    public string Hint { get; }

    public CommandParameterKind Kind { get; }

    public bool IsMultiline => Kind is CommandParameterKind.Multiline or CommandParameterKind.List;

    public bool HasHint => Hint.Length > 0;

    public bool HasError => Error is not null;

    public string LoadedText { get; private set; } = string.Empty;

    public bool IsDirty => !string.Equals(Text, LoadedText, StringComparison.Ordinal);

    public static string FormatNumber(decimal value) => CommandParameterDescriptor.FormatNumber(value);

    public static bool TryParseNumber(string text, out decimal value) =>
        CommandParameterDescriptor.TryParseNumber(text, out value);

    public static IReadOnlyList<string> SplitList(string text) => CommandParameterDescriptor.SplitList(text);

    public void Load(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        LoadedText = _read(settings);
        Text = LoadedText;
        Error = null;

        OnPropertyChanged(nameof(IsDirty));
    }

    public bool Validate()
    {
        Error = _validate?.Invoke(Text);

        return Error is null;
    }

    public void Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _write(settings, Text);
    }

    partial void OnTextChanged(string value)
    {
        Error = null;
    }
}
