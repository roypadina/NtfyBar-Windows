using System.Windows.Media.Imaging;

namespace NtfyBar.App;

internal static class PopupImage
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxPixels = 24_000_000;
    private const int DecodeEdge = 800;

    internal static Task<BitmapSource?> Load(string path) => Task.Run<BitmapSource?>(() =>
    {
        // Only read files already saved by NtfyBar. In particular, never follow a URL or open a network share.
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || path.AsSpan(2).Contains(':'))
            return null;

        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = file.Length;
            if (length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            using var data = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(data, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or GifBitmapDecoder or BmpBitmapDecoder or TiffBitmapDecoder))
                return null;
            var frame = decoder.Frames[0];
            var (width, height) = (frame.PixelWidth, frame.PixelHeight);
            if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return null;

            data.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = data;
            if (width >= height && width > DecodeEdge) image.DecodePixelWidth = DecodeEdge;
            else if (height > DecodeEdge) image.DecodePixelHeight = DecodeEdge;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            // File access, malformed formats and decoder failures all leave the attachment line visible.
            return null;
        }
    });
}
