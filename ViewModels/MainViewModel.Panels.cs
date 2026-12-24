using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NexoraAI.Services;

namespace NexoraAI.ViewModels;

/// <summary>Servidor de desarrollo lanzado por el agente (panel Servidores).</summary>
public sealed partial class DevServerItem(int id, string command, string? url) : ObservableObject
{
    public int Id { get; } = id;
    public string Command { get; } = command;
    public string? Url { get; } = url;
    public bool HasUrl => Url?.StartsWith("http", StringComparison.Ordinal) == true;
    public string Title => $"#{Id} · {Url ?? "sin URL"}";
}

public sealed partial class MainViewModel
{
    public ObservableCollection<DevServerItem> DevServers { get; } = [];

    [ObservableProperty] private string _serverLogTitle = string.Empty;
    [ObservableProperty] private string _serverLog = string.Empty;

    /// <summary>La interfaz abre esta URL en el navegador integrado (p. ej. cuando el agente levanta un servidor).</summary>
    public event Action<string>? BrowseRequested;

    private void InitializePanels()
    {
        // El narrador lee la configuración en cada lectura: motor, clave de Gemini (si la hay) y voz.
        Views.SpeechReader.Settings = () =>
        {
            var geminiKey = GeminiKey;
            var googleKey = GoogleCloudSpeech.ReadKey();
            var azureKey = AzureSpeech.ReadKey();
            var localReady = LocalSpeech.IsInstalled(LocalSpeech.Find(_state.LocalVoice));
            if (!localReady && _state.VoiceEngine is "auto" or "local") _ = DownloadLocalVoiceAsync();
            // Sin la clave del motor elegido se usa directamente la voz de Windows.
            var engine = _state.VoiceEngine switch
            {
                "auto" when localReady || azureKey.Length > 0 || geminiKey.Length > 0 || googleKey.Length > 0 => "auto",
                "local" when localReady => "local",
                "azure" when azureKey.Length > 0 => "azure",
                "gemini" when geminiKey.Length > 0 => "gemini",
                "google" when googleKey.Length > 0 => "google",
                _ => "windows"
            };
            return new Views.SpeechReader.VoiceSettings(engine, geminiKey, _state.GeminiVoice, googleKey, _state.GoogleVoice,
                azureKey, _state.AzureRegion, _state.AzureVoice, _state.WindowsVoice, _state.LocalVoice);
        };
        Views.SpeechReader.Warning += message => Post(() => Ui?.Notify(message, true));
        _servers.ServersChanged += () => Post(RefreshDevServers);
        _servers.ServerReady += url => Post(() => BrowseRequested?.Invoke(url));
    }

    private int _voiceDownload;

    /// <summary>
    /// La primera vez que hay que hablar se baja la voz local. Antes solo se hacía a mano desde Configuración: quien no lo sabía
    /// oía siempre la voz de Windows sin ningún aviso. Un intento por sesión; si falla, queda el botón de Configuración.
    /// </summary>
    private async Task DownloadLocalVoiceAsync()
    {
        if (Interlocked.Exchange(ref _voiceDownload, 1) != 0) return;
        var voice = LocalSpeech.Find(_state.LocalVoice);
        Post(() => Ui?.Notify($"Descargando la voz natural de Nexora ({voice.Megabytes} MB, solo una vez). Mientras tanto leo con la voz disponible."));
        try
        {
            await Task.Run(() => LocalSpeech.InstallAsync(voice));
            Views.SpeechReader.RetryOnlineVoices();
            Post(() => Ui?.Notify("La voz natural ya está lista: se usa desde la próxima lectura."));
        }
        catch (Exception error)
        {
            Post(() => Ui?.Notify($"No se pudo descargar la voz natural ({error.Message}). Sigo con otra voz; puedes reintentarlo en Configuración → Apariencia → Descargar esta voz.", true));
        }
    }

    /// <summary>Activa o desactiva una habilidad (SKILL.md) para el agente.</summary>
    public void SetSkillEnabled(string name, bool enabled)
    {
        // Lista nueva: el agente puede estar leyendo la anterior.
        var disabled = _state.DisabledSkills.Where(s => !s.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!enabled) disabled.Add(name);
        _state.DisabledSkills = disabled;
        SaveState();
    }

    public void RefreshDevServers()
    {
        var active = _servers.Active;
        DevServers.Clear();
        foreach (var (id, command, url) in active) DevServers.Add(new DevServerItem(id, command, url));
        if (DevServers.Count == 0) { ServerLogTitle = string.Empty; ServerLog = string.Empty; }
    }

    [RelayCommand]
    private async Task StopDevServerAsync(DevServerItem? item)
    {
        if (item is null) return;
        // El MySQL del laboratorio se apaga de forma ordenada y puede tardar unos segundos.
        await Task.Run(() => _servers.StopServer(item.Id));
        RefreshDevServers();
    }

    [RelayCommand]
    private void ShowDevServerLogs(DevServerItem? item)
    {
        if (item is null) return;
        ServerLogTitle = $"Log de #{item.Id} · {item.Command}";
        ServerLog = _servers.ReadLogs(item.Id, 300);
    }

    [RelayCommand]
    private void BrowseDevServer(DevServerItem? item)
    {
        if (item?.HasUrl == true) BrowseRequested?.Invoke(item.Url!);
    }

    /// <summary>Lectura automática de los mensajes del agente (se guarda entre sesiones).</summary>
    public bool AutoSpeak
    {
        get => _state.AutoSpeak;
        set
        {
            if (_state.AutoSpeak == value) return;
            _state.AutoSpeak = value;
            SaveState();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoSpeakTip));
            if (!value) Views.SpeechReader.Stop();
        }
    }

    public string AutoSpeakTip => AutoSpeak
        ? "Lectura automática ACTIVADA: cada mensaje del agente se lee al terminar, uno tras otro. Pulsa para desactivarla."
        : "Lectura automática desactivada. Pulsa para que el agente lea en voz alta cada mensaje al terminar.";

    [RelayCommand]
    private void ToggleAutoSpeak() => AutoSpeak = !AutoSpeak;

    /// <summary>Mensaje del agente terminado: si la lectura automática está activa, se añade a la cola de voz.</summary>
    private void SpeakIfAuto(string text)
    {
        if (AutoSpeak && !string.IsNullOrWhiteSpace(text)) Views.SpeechReader.Enqueue(text, text);
    }

    /// <summary>Clave de Gemini guardada (para «Probar voz» en Configuración).</summary>
    public string GeminiKey => ModelProviders.ReadKey(ModelProviders.All.First(p => p.Id == "gemini"), _state);

    public void SetVoice(string engine, string geminiVoice, string googleVoice, string azureVoice, string azureRegion, string windowsVoice, string localVoice)
    {
        _state.VoiceEngine = engine;
        _state.GeminiVoice = geminiVoice;
        if (googleVoice.Length > 0) _state.GoogleVoice = googleVoice;
        _state.AzureVoice = azureVoice;
        _state.AzureRegion = azureRegion;
        _state.WindowsVoice = windowsVoice;
        _state.LocalVoice = localVoice;
        Views.SpeechReader.RetryOnlineVoices();
        SaveState();
    }

    public string GoogleVoice => _state.GoogleVoice;

    /// <summary>Adjunta un archivo del explorador al próximo prompt (como el botón +).</summary>
    public void AttachFile(string path)
    {
        if (AttachmentChip.IsImagePath(path)) { _ = AddImageFileAsync(path); return; }
        if (!Attachments.Any(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) Attachments.Add(new AttachmentChip(path));
    }

    /// <summary>Marca Git de un archivo o carpeta del explorador (vacía si no tiene cambios).</summary>
    public string GitBadgeFor(FileEntry entry)
    {
        var files = UnstagedFiles.Concat(StagedFiles);
        if (!entry.IsDirectory)
            return files.FirstOrDefault(f => f.Path.Replace('\\', '/').Equals(entry.GitPath, StringComparison.OrdinalIgnoreCase))?.Badge ?? string.Empty;
        var prefix = entry.GitPath.TrimEnd('/') + "/";
        return files.Any(f => f.Path.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ? "•" : string.Empty;
    }

    /// <summary>Carpeta raíz del explorador de archivos.</summary>
    public string? WorkspaceRoot => ActiveProject?.Path is { Length: > 0 } path && Directory.Exists(path) ? path : null;
}
