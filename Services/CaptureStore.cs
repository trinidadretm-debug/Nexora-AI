namespace NexoraAI.Services;

/// <summary>Capturas que ven los modelos (escritorio y navegador). Se guardan fuera del proyecto y caducan a los 7 días.</summary>
internal static class CaptureStore
{
    private const int MaxBytes = 15_000_000;
    public static string Folder => Path.Combine(AppStateStore.DataDirectory, "captures");

    public static string Save(byte[] image, string extension)
    {
        if (image.Length is 0 or > MaxBytes) throw new InvalidDataException("la imagen está vacía o supera 15 MB.");
        Directory.CreateDirectory(Folder);
        foreach (var old in Directory.EnumerateFiles(Folder, "captura-*"))
            try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-7)) File.Delete(old); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var path = Path.Combine(Folder, $"captura-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..4]}{extension}");
        File.WriteAllBytes(path, image);
        return path;
    }

    public static string? ExtensionOf(string? mime) => mime switch
    {
        "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp", "image/gif" => ".gif", _ => null
    };
}
