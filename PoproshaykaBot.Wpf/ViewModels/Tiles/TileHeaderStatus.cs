using KeepShell.ViewModels;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed record TileHeaderStatus(
    string Text,
    string Description,
    StatusSeverity Severity,
    string? StripText = null);
