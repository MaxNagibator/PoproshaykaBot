using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Chat;

public abstract class BotImageSettings
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? OverlayImages { get; set; }

    public string? ImageFor(string key) => OverlayImages?.GetValueOrDefault(key);

    public void SetImage(string key, string? id)
    {
        if (OverlayImageStore.IsId(id)) (OverlayImages ??= [])[key] = id!;
        else if (OverlayImages is { } images && images.Remove(key) && images.Count == 0) OverlayImages = null;
    }

    public CommandResponseMark? MarkFor(string key) => CommandResponseMark.ForImage(key, ImageFor(key));
}
