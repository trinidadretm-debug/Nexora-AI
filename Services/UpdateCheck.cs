using System.Text.Json;

namespace NexoraAI.Services;

/// <summary>Versión publicada en GitHub más nueva que la instalada. Solo consulta; descargar e instalar lo decide el usuario.</summary>
public sealed record AppUpdate(string Version, string Download)
{
    private const string Repository = "trinidadretm-debug/Nexora-AI";
    private const string Page = "https://github.com/" + Repository + "/releases/";

    /// <summary>Null si no hay versión nueva, no hay internet o GitHub no responde.</summary>
    public static async Task<AppUpdate?> FindAsync(string current, CancellationToken token)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NexoraAI");
            return Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest", token), current);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException || error is OperationCanceledException && !token.IsCancellationRequested) { return null; }
    }

    internal static AppUpdate? Parse(string json, string current)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;
        var name = tag.GetString()!.TrimStart('v', 'V');
        if (!System.Version.TryParse(name, out var latest) || !System.Version.TryParse(current, out var installed) || latest <= installed) return null;
        // Solo se ofrece el instalador de este repositorio; si aún no está subido, la página de la versión.
        var installer = root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            ? assets.EnumerateArray().Select(asset => asset.TryGetProperty("browser_download_url", out var url) ? url.GetString() : null)
                .FirstOrDefault(url => url is not null && url.StartsWith(Page + "download/", StringComparison.OrdinalIgnoreCase) && url.EndsWith("-x64.exe", StringComparison.OrdinalIgnoreCase))
            : null;
        return new AppUpdate(name, installer ?? Page + "tag/v" + name);
    }
}
