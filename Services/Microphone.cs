using System.Runtime.InteropServices;

namespace NexoraAI.Services;

/// <summary>Graba del micrófono predeterminado de Windows a 16 kHz y entrega el audio en tramos de 100 ms, en un hilo propio. No guarda nada.</summary>
internal sealed unsafe class Microphone : IDisposable
{
    private const int Buffers = 8, BufferBytes = SpeechToText.SampleRate / 10 * 2;
    private const uint Mapper = 0xFFFFFFFF, CallbackEvent = 0x50000, Done = 1;

    private readonly AutoResetEvent _ready = new(false);
    private readonly Action<float[]> _onAudio;
    private readonly Action<string> _onLost;
    private readonly Thread _thread;
    private volatile bool _closing;
    private nint _device, _memory;

    /// <param name="onLost">El micrófono se desconectó o dejó de responder.</param>
    public Microphone(Action<float[]> onAudio, Action<string> onLost)
    {
        (_onAudio, _onLost) = (onAudio, onLost);
        if (waveInGetNumDevs() == 0) throw new InvalidOperationException("Windows no encuentra ningún micrófono. Conéctalo y vuelve a pulsar.");
        var format = new Format { Tag = 1, Channels = 1, Rate = SpeechToText.SampleRate, BytesPerSecond = SpeechToText.SampleRate * 2, Align = 2, Bits = 16 };
        var error = waveInOpen(out _device, Mapper, format, _ready.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
        if (error != 0) { _ready.Dispose(); throw new InvalidOperationException(Explain(error)); }
        _memory = Marshal.AllocHGlobal(Buffers * (sizeof(Header) + BufferBytes));
        new Span<byte>((void*)_memory, Buffers * (sizeof(Header) + BufferBytes)).Clear();
        for (var i = 0; i < Buffers && error == 0; i++)
        {
            var header = HeaderAt(i);
            header->Data = _memory + Buffers * sizeof(Header) + i * BufferBytes;
            header->Length = BufferBytes;
            error = waveInPrepareHeader(_device, header, sizeof(Header));
            if (error == 0) error = waveInAddBuffer(_device, header, sizeof(Header));
        }
        if (error == 0) error = waveInStart(_device);
        _thread = new Thread(Run) { IsBackground = true, Name = "Micrófono" };
        if (error != 0) { Release(); throw new InvalidOperationException(Explain(error)); }
        _thread.Start();
    }

    private Header* HeaderAt(int index) => (Header*)_memory + index;

    private void Run()
    {
        try
        {
            var next = 0;
            var quiet = 0;
            while (!_closing)
            {
                // Sin ningún tramo en 3 s, el micrófono ya no está.
                if (!_ready.WaitOne(500)) { if (++quiet >= 6) { _onLost("El micrófono dejó de responder. Comprueba que siga conectado."); return; } continue; }
                while (!_closing && (Volatile.Read(ref HeaderAt(next)->Flags) & Done) != 0)
                {
                    quiet = 0;
                    var header = HeaderAt(next);
                    var samples = new float[header->Recorded / 2];
                    var data = (short*)header->Data;
                    for (var i = 0; i < samples.Length; i++) samples[i] = data[i] / 32768f;
                    header->Flags &= ~Done;
                    if (waveInAddBuffer(_device, header, sizeof(Header)) != 0) { _onLost("Se perdió la conexión con el micrófono."); return; }
                    next = (next + 1) % Buffers;
                    if (samples.Length > 0) _onAudio(samples);
                }
            }
        }
        catch (Exception error) { _onLost("El micrófono falló: " + error.Message); }
    }

    /// <summary>No se debe llamar desde los avisos de esta clase: espera a que termine su hilo.</summary>
    public void Dispose()
    {
        if (_closing) return;
        _closing = true;
        _ready.Set();
        _thread.Join();
        Release();
    }

    private void Release()
    {
        waveInReset(_device);
        for (var i = 0; i < Buffers; i++) waveInUnprepareHeader(_device, HeaderAt(i), sizeof(Header));
        waveInClose(_device);
        Marshal.FreeHGlobal(_memory);
        _ready.Dispose();
    }

    private static string Explain(uint error) => error switch
    {
        4 => "Otra aplicación está usando el micrófono. Ciérrala y vuelve a pulsar.",
        2 or 6 => "Windows no encuentra el micrófono. Conéctalo y vuelve a pulsar.",
        _ => $"Windows no dejó abrir el micrófono (error {error}). Revisa Configuración → Privacidad y seguridad → Micrófono (permitir a las aplicaciones de escritorio)."
    };

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Format { public ushort Tag, Channels; public int Rate, BytesPerSecond; public ushort Align, Bits, Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public nint Data; public uint Length, Recorded; public nint User; public uint Flags, Loops; public nint Next, Reserved; }

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll")] private static extern uint waveInOpen(out nint device, uint id, in Format format, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(nint device, Header* header, int size);
    [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(nint device, Header* header, int size);
    [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(nint device, Header* header, int size);
    [DllImport("winmm.dll")] private static extern uint waveInStart(nint device);
    [DllImport("winmm.dll")] private static extern uint waveInReset(nint device);
    [DllImport("winmm.dll")] private static extern uint waveInClose(nint device);
}
