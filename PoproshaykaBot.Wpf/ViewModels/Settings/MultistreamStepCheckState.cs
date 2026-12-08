using KeepShell.ViewModels;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public enum MultistreamStepCheckKind
{
    None = 0,
    Idle = 1,
    Checking = 2,
    Ready = 3,
    Warning = 4,
    Error = 5,
    Neutral = 6,
}

public sealed record MultistreamStepCheckState(
    StatusSeverity Severity,
    string Title,
    string? Details = null,
    bool IsChecking = false,
    DateTimeOffset? CheckedAt = null,
    MultistreamStepCheckKind Kind = MultistreamStepCheckKind.None,
    int Completed = 0,
    int Total = 0)
{
    public bool IsProgressIndeterminate => Total == 0;

    public static MultistreamStepCheckState Idle(string? title = null, string? details = null) =>
        new(StatusSeverity.None, title ?? "Проверка не запускалась.", details, IsChecking: false, CheckedAt: null, Kind: MultistreamStepCheckKind.Idle);

    public static MultistreamStepCheckState Checking(string title, string? details = null) =>
        new(StatusSeverity.Info, title, details, IsChecking: true, CheckedAt: null, Kind: MultistreamStepCheckKind.Checking);

    public static MultistreamStepCheckState Ready(string title, string? details = null, DateTimeOffset? checkedAt = null) =>
        new(StatusSeverity.Success, title, details, IsChecking: false, CheckedAt: checkedAt, Kind: MultistreamStepCheckKind.Ready);

    public static MultistreamStepCheckState Warning(string title, string? details = null, DateTimeOffset? checkedAt = null) =>
        new(StatusSeverity.Warning, title, details, IsChecking: false, CheckedAt: checkedAt, Kind: MultistreamStepCheckKind.Warning);

    public static MultistreamStepCheckState Error(string title, string? details = null, DateTimeOffset? checkedAt = null) =>
        new(StatusSeverity.Error, title, details, IsChecking: false, CheckedAt: checkedAt, Kind: MultistreamStepCheckKind.Error);

    public static MultistreamStepCheckState Neutral(string title, string? details = null, DateTimeOffset? checkedAt = null) =>
        new(StatusSeverity.Info, title, details, IsChecking: false, CheckedAt: checkedAt, Kind: MultistreamStepCheckKind.Neutral);
}
