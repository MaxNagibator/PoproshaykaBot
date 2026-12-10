using PoproshaykaBot.Core.Chat.Commands;

namespace PoproshaykaBot.Core.Chat;

public sealed record CommandResponseMark(string Canonical, CommandResponseTarget Target)
{
    public OverlayImageAttachment? Image { get; init; }

    public CommandResponseMark WithImage(string? id) => Target.GoesToOverlay() && !Target.WhispersToCaller() && OverlayImageStore.IsId(id)
        ? this with { Image = new(id!, Guid.NewGuid()) } : this;

    public static CommandResponseMark? ForImage(string key, string? id) => OverlayImageStore.IsId(id)
        ? new CommandResponseMark(key, CommandSettings.ChatAndOverlay).WithImage(id) : null;
}

public sealed record OverlayImageAttachment(string ImageId, Guid PublicationId);
