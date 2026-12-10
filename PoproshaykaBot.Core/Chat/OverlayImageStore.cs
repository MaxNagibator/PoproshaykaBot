using System.Security.Cryptography;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Persistence;

namespace PoproshaykaBot.Core.Chat;

/// <summary>Immutable PNG copies shared by settings and chat history. IDs never name arbitrary files.</summary>
public sealed class OverlayImageStore(string directory)
{
    private static readonly Lock WriteLock = new();
    public const string FolderName = "overlay-images";
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxDimension = 4096;
    public static OverlayImageStore Current => new(AppPaths.Combine(FolderName));

    public static bool IsId(string? id) => id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public string? Find(string? id)
    {
        if (!IsId(id)) return null;
        var path = Path.Combine(directory, id + ".png");
        var info = new FileInfo(path);
        return info.Exists && info.Length is > 0 and <= MaxBytes && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ? path : null;
    }

    public static string Identify(ReadOnlySpan<byte> png) => Convert.ToHexStringLower(SHA256.HashData(png));

    public string Save(byte[] png)
    {
        Validate(png);
        var id = Identify(png);
        lock (WriteLock)
        {
            var path = Path.Combine(directory, id + ".png");
            if (Find(id) is not null && Matches(path, id)) return id;
            if (Directory.Exists(directory) && File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
                || File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Каталог изображений не должен содержать перенаправлений.");
            AtomicFile.Save(path, png, keepBackup: false);
        }
        return id;
    }

    internal static void CopyVerified(string source, string destination, string id)
    {
        using var input = File.OpenRead(source);
        if (input.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Недопустимый размер файла изображения.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        Validate(bytes);
        if (Identify(bytes) != id) throw new InvalidDataException("Содержимое изображения не соответствует сохранённому идентификатору.");
        File.WriteAllBytes(destination, bytes);
    }

    private static bool Matches(string path, string id)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file)) == id;
    }

    private static void Validate(byte[] png)
    {
        if (png.Length is < 8 or > MaxBytes || !png.AsSpan().StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]))
            throw new InvalidDataException("Некорректное изображение для OBS.");
    }
}
