using NexoraAI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace NexoraAI.Views;

/// <summary>Guarda imágenes pegadas o adjuntas como PNG reducido en la carpeta de datos de Nexora.</summary>
internal static class ImageImport
{
    private const uint MaxSide = 1568;

    public static string Folder => Path.Combine(AppStateStore.DataDirectory, "images");

    public static async Task<string> SaveAsync(IRandomAccessStream source)
    {
        Directory.CreateDirectory(Folder);
        var decoder = await BitmapDecoder.CreateAsync(source);
        var path = Path.Combine(Folder, $"imagen-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.png");
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, decoder.OrientedPixelWidth, decoder.OrientedPixelHeight,
            96, 96, pixels.DetachPixelData());
        var longest = Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        if (longest > MaxSide)
        {
            var scale = (double)MaxSide / longest;
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.OrientedPixelWidth * scale));
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.OrientedPixelHeight * scale));
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync();
        output.Seek(0);
        await using (var file = File.Create(path))
            await output.AsStreamForRead().CopyToAsync(file);
        return path;
    }

    public static async Task<string> SaveFileAsync(string sourcePath)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(sourcePath);
        using var stream = await file.OpenReadAsync();
        return await SaveAsync(stream);
    }
}
