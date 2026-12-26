using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NexoraAI.Services;

/// <summary>
/// Voces gratuitas que hablan en el propio equipo, sin clave, cuota ni Internet una vez descargadas: una de mujer (Piper) y una de
/// hombre (Supertonic 3, con el programa sherpa-onnx). Todo se baja de sus páginas oficiales y se comprueba con su SHA-256.
/// </summary>
public static class LocalSpeech
{
    /// <summary>Archivo que se descarga; <paramref name="Result"/> es lo que queda en la carpeta de la voz cuando está instalado.</summary>
    internal sealed record Item(string Url, long Size, string Sha256, string Result);

    public sealed record Voice(string Name, string Description, string Folder)
    {
        internal Item[] Items { get; init; } = [];
        public int Megabytes => (int)(Items.Sum(item => item.Size) / 1_000_000);
    }

    private const string PiperVoices = "https://huggingface.co/rhasspy/piper-voices/resolve/97f2183611472245675bc257b5849a85ad0e853e/es/es_MX/claude/high/";
    private const string Sherpa = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";

    public static IReadOnlyList<Voice> Voices { get; } =
    [
        new("mujer", "Mujer · mexicana · rápida (Piper)", "piper")
        {
            Items =
            [
                new("https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip", 22_477_236, "f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea", "piper"),
                new(PiperVoices + "es_MX-claude-high.onnx", 63_122_309, "3ef40a71ea63852cd8ab7e6fa7d2ecdcfa67a0b47c9c48e3f10e02ee02083ea0", "es_MX-claude-high.onnx"),
                new(PiperVoices + "es_MX-claude-high.onnx.json", 4_963, "1afc81f703c0e4cb3b4d7c0dca096b8b54a98806807f0170cf5eb5557723c12d", "es_MX-claude-high.onnx.json")
            ]
        },
        new("hombre", "Hombre · español · natural, tarda algo más (Supertonic 3)", "supertonic")
        {
            Items =
            [
                new(Sherpa + "v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MD-MinSizeRel.tar.bz2", 24_963_185, "c4c9189610fdde0eea60420412f2e7563f1c6a55a85d2a644832fca23477f467", "bin"),
                new(Sherpa + "tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2", 128_774_318, "82fa96f91c4ef8abaae3a14a3f4153facf88bed821d1f7331cec2700f432c427", "voz")
            ]
        }
    ];

    /// <summary>Lo que necesita el dictado (<see cref="SpeechToText"/>): no es una voz, pero se descarga y comprueba igual.</summary>
    public static Voice Dictation { get; } = new("dictado", "Dictado en tu PC (Parakeet)", "dictado")
    {
        Items =
        [
            new(Sherpa + "v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MD-MinSizeRel.tar.bz2", 24_963_185, "c4c9189610fdde0eea60420412f2e7563f1c6a55a85d2a644832fca23477f467", "motor"),
            new(Sherpa + "asr-models/silero_vad.onnx", 643_854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6", "silero_vad.onnx"),
            new(Sherpa + "asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2", 488_140_948, "45894326b0394a80b928be7f80dad937e94275acd0ebbd8de356c95f4d539f9d", "modelo")
        ]
    };

    private static readonly SemaphoreSlim Installing = new(1, 1);

    public static string Root => Path.Combine(AppStateStore.DataDirectory, "voces");
    internal static string FolderOf(Voice voice) => Path.Combine(Root, voice.Folder);

    /// <summary>La voz elegida o, si el nombre no existe, la de mujer.</summary>
    public static Voice Find(string? name) => Voices.FirstOrDefault(voice => voice.Name == name) ?? Voices[0];
    public static bool IsInstalled(Voice voice) => voice.Items.All(item => Path.Exists(Path.Combine(FolderOf(voice), item.Result)));

    /// <summary>Descarga lo que falte. Cada parte solo ocupa su sitio cuando está completa y comprobada.</summary>
    public static async Task InstallAsync(Voice voice, IProgress<int>? progress = null, HttpClient? http = null, CancellationToken token = default)
    {
        await Installing.WaitAsync(token);
        try
        {
            var folder = FolderOf(voice);
            Directory.CreateDirectory(folder);
            using var own = http is null ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan } : null;
            long done = 0, total = voice.Items.Sum(item => item.Size);
            foreach (var item in voice.Items)
            {
                var target = Path.Combine(folder, item.Result);
                if (!Path.Exists(target))
                {
                    var part = target + ".part";
                    try
                    {
                        await DownloadAsync(http ?? own!, item, part, read => progress?.Report((int)((done + read) * 99 / total)), token);
                        if (item.Url.EndsWith(".zip", StringComparison.Ordinal) || item.Url.EndsWith(".tar.bz2", StringComparison.Ordinal)) await UnpackAsync(part, target, token);
                        else File.Move(part, target);
                    }
                    finally { File.Delete(part); }
                }
                done += item.Size;
            }
            progress?.Report(100);
        }
        finally { Installing.Release(); }
    }

    /// <summary>Se extrae aparte y se mueve al final: una extracción a medias no debe parecer una instalación completa.</summary>
    private static async Task UnpackAsync(string archive, string target, CancellationToken token)
    {
        var staging = target + "-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            if (Path.GetFileName(target) == "piper") await Task.Run(() => ZipFile.ExtractToDirectory(archive, staging), token);
            else
            {
                // .NET no abre bzip2; el tar que trae Windows sí. Rutas relativas para que las tildes no estorben.
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe")) { WorkingDirectory = Path.GetDirectoryName(archive)!, UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { "-xf", Path.GetFileName(archive), "-C", Path.GetFileName(staging) }) start.ArgumentList.Add(argument);
                using var tar = Process.Start(start) ?? throw new InvalidOperationException("no se pudo abrir el archivo descargado");
                await tar.WaitForExitAsync(token);
                if (tar.ExitCode != 0) throw new InvalidDataException("no se pudo abrir el archivo descargado");
            }
            var content = Directory.GetDirectories(staging).Single();
            if (Path.GetFileName(target) == "bin")
            {
                content = Path.Combine(content, "bin");
                // El paquete trae otros veinte programas que no hacen falta.
                foreach (var extra in Directory.EnumerateFiles(content, "*.exe").Where(file => Path.GetFileName(file) != "sherpa-onnx-offline-tts.exe").ToList()) File.Delete(extra);
                AcceptUtf8(Path.Combine(content, "sherpa-onnx-offline-tts.exe"));
            }
            if (Path.GetFileName(target) == "motor") content = Path.Combine(content, "lib");
            Directory.Move(content, target);
        }
        finally { try { Directory.Delete(staging, true); } catch (IOException) { } }
    }

    /// <summary>Este programa recibe el texto como argumento y en Windows perdería tildes y eñes: su manifiesto pasa a pedir UTF-8.</summary>
    private static void AcceptUtf8(string program)
    {
        var manifest = Encoding.UTF8.GetBytes("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0"><application xmlns="urn:schemas-microsoft-com:asm.v3"><windowsSettings><activeCodePage xmlns="http://schemas.microsoft.com/SMI/2019/WindowsSettings">UTF-8</activeCodePage></windowsSettings></application></assembly>""");
        var update = BeginUpdateResource(program, false);
        if (update == 0 || !UpdateResource(update, 24, 1, 1033, manifest, manifest.Length) || !EndUpdateResource(update, false))
            throw new InvalidOperationException("no se pudo preparar el programa de voz");
    }

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint BeginUpdateResource(string file, bool deleteExisting);
    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW", SetLastError = true)] private static extern bool UpdateResource(nint update, nint type, nint name, ushort language, byte[] data, int size);
    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW", SetLastError = true)] private static extern bool EndUpdateResource(nint update, bool discard);

    private static async Task DownloadAsync(HttpClient client, Item item, string part, Action<long> onRead, CancellationToken token)
    {
        using var response = await client.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = await response.Content.ReadAsStreamAsync(token))
        await using (var file = File.Create(part))
        {
            var buffer = new byte[128 * 1024];
            long read = 0;
            while (true)
            {
                // Una conexión muda no debe dejar la descarga colgada para siempre.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                int count;
                try { count = await source.ReadAsync(buffer, idle.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("la descarga se quedó parada"); }
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
                await file.WriteAsync(buffer.AsMemory(0, count), token);
                onRead(read += count);
                if (read > item.Size + 1_000_000) throw new InvalidDataException("el archivo ocupa más de lo esperado");
            }
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("el archivo descargado no coincide con el original");
    }

    /// <summary>WAV con la voz indicada.</summary>
    public static async Task<byte[]> SynthesizeAsync(string text, string voiceName, CancellationToken token = default)
    {
        var voice = Find(voiceName);
        if (!IsInstalled(voice)) throw new InvalidOperationException("Primero descarga esta voz con el botón «Descargar»");
        var isPiper = voice.Folder == "piper";
        var folder = FolderOf(voice);
        var output = $"voz-{Guid.NewGuid():N}.wav";
        // Una sola línea: con varias, Piper sobrescribiría el audio de la anterior.
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // Rutas relativas a la carpeta: estos programas no abren bien las que llevan tildes, como un usuario «José».
        var start = new ProcessStartInfo(isPiper ? Path.Combine(folder, "piper", "piper.exe") : Path.Combine(folder, "bin", "sherpa-onnx-offline-tts.exe"))
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        string[] arguments = isPiper
            ? ["-m", "es_MX-claude-high.onnx", "-f", output, "--espeak_data", "piper/espeak-ng-data", "--sentence_silence", "0.25", "-q"]
            : ["--supertonic-duration-predictor=voz/duration_predictor.int8.onnx", "--supertonic-text-encoder=voz/text_encoder.int8.onnx", "--supertonic-vector-estimator=voz/vector_estimator.int8.onnx",
                "--supertonic-vocoder=voz/vocoder.int8.onnx", "--supertonic-tts-json=voz/tts.json", "--supertonic-unicode-indexer=voz/unicode_indexer.bin", "--supertonic-voice-style=voz/voice.bin",
                "--lang=es", "--num-steps=8", $"--num-threads={Math.Clamp(Environment.ProcessorCount / 4, 1, 4)}", "--sid=5", "--output-filename=" + output, line.TrimStart('-', ' ')];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var path = Path.Combine(folder, output);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("el programa de voz no arrancó");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(token);
            var ignored = process.StandardOutput.ReadToEndAsync(token);
            if (isPiper) try { await process.StandardInput.WriteLineAsync(line.AsMemory(), token); } catch (IOException) { }
            try { process.StandardInput.Close(); } catch (IOException) { }
            await process.WaitForExitAsync(token);
            await ignored;
            // 0xC0000135: a este PC le falta una biblioteca del sistema.
            if (process.ExitCode == unchecked((int)0xC0000135)) throw new InvalidOperationException("a Windows le falta Visual C++ 2015-2022: instálalo con «winget install Microsoft.VCRedist.2015+.x64»");
            if (process.ExitCode != 0 || !File.Exists(path)) throw new InvalidDataException("el programa de voz no generó el audio. " + (await errors).Trim());
            return await File.ReadAllBytesAsync(path, token);
        }
        finally
        {
            try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(2_000); } } catch (Exception) { }
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
