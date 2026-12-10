using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.Tests.Settings;

[TestFixture, Apartment(ApartmentState.STA)]
public sealed class OverlayImageChoiceTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void BothFormatsAreDecodedFromContentAndSurviveLossOfOriginal(bool jpeg)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "picture.bin");
            BitmapEncoder encoder = jpeg ? new JpegBitmapEncoder() : new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null, new byte[3], 3)));
            using (var stream = File.Create(file)) encoder.Save(stream);
            var first = OverlayImageChoice.Import(file);
            var second = OverlayImageChoice.Import(file);
            File.Delete(file);
            Assert.That(first.Id, Is.EqualTo(second.Id));
            Assert.That(OverlayImageStore.IsId(first.Id), Is.True);
            Assert.That(first.Thumbnail()?.PixelHeight, Is.EqualTo(1));
            Assert.That(directory.GetFiles(), Is.Empty);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void VeryLargeFilesAreRejectedBeforeDecode()
    {
        var file = Path.GetTempFileName();
        try
        {
            using (var stream = File.OpenWrite(file)) stream.SetLength(OverlayImageStore.MaxBytes + 1);
            Assert.That(() => OverlayImageChoice.Import(file), Throws.TypeOf<InvalidDataException>());
        }
        finally { File.Delete(file); }
    }
}
