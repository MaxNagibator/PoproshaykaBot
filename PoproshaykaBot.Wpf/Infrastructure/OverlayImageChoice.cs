using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PoproshaykaBot.Core.Chat;

namespace PoproshaykaBot.Wpf.Infrastructure;

/// <summary>A pending selection owns only memory until its message is saved or sent.</summary>
public sealed class OverlayImageChoice
{
    private readonly byte[]? _png;
    private OverlayImageChoice(string id, byte[]? png = null) => (Id, _png) = (id, png);
    public string Id { get; }
    public bool IsPending => _png is not null;
    public static OverlayImageChoice? Stored(string? id) => OverlayImageStore.IsId(id) ? new(id!) : null;
    public string Commit() => _png is null ? Id : OverlayImageStore.Current.Save(_png);

    public static OverlayImageChoice Import(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > OverlayImageStore.MaxBytes) throw new InvalidDataException("Выберите PNG или JPEG размером до 8 МиБ.");
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder) || decoder.Frames.Count != 1)
            throw new InvalidDataException("Поддерживаются только статические PNG и JPEG.");
        BitmapSource frame = decoder.Frames[0];
        if (frame.PixelWidth is <= 0 or > OverlayImageStore.MaxDimension || frame.PixelHeight is <= 0 or > OverlayImageStore.MaxDimension)
            throw new InvalidDataException("Допустимый размер — до 4096 × 4096 пикселей.");
        var scale = Math.Min(1, 1280d / Math.Max(frame.PixelWidth, frame.PixelHeight));
        if (scale < 1) frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        // Recreate from pixels: never publish embedded metadata, profiles or the source file itself.
        var stride = pixels.PixelWidth * 4;
        var data = new byte[stride * pixels.PixelHeight];
        pixels.CopyPixels(data, stride, 0);
        var clean = BitmapSource.Create(pixels.PixelWidth, pixels.PixelHeight, 96, 96, PixelFormats.Bgra32, null, data, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(clean));
        using var output = new MemoryStream();
        encoder.Save(output);
        var png = output.ToArray();
        return new(OverlayImageStore.Identify(png), png);
    }

    public BitmapSource? Thumbnail()
    {
        using Stream? input = _png is not null ? new MemoryStream(_png, false)
            : OverlayImageStore.Current.Find(Id) is { } path ? File.OpenRead(path) : null;
        if (input is null) return null;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = Math.Min(128, frame.PixelWidth);
        else bitmap.DecodePixelHeight = Math.Min(128, frame.PixelHeight);
        input.Position = 0;
        bitmap.StreamSource = input;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
