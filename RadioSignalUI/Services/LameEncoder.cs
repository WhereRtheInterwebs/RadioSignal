using System.Reflection;
using System.Runtime.InteropServices;

namespace RadioSignalUI.Services;

/// <summary>
/// Constant-bit-rate MP3 encoder over libmp3lame, written to a stream. It replaces NAudio.Lame's writer, which loads
/// the library through kernel32 and so cannot start on Linux. The library is found per platform:
/// Windows <c>libmp3lame.64.dll</c>/<c>.32.dll</c> (copied next to the executable by the NAudio.Lame package),
/// Linux <c>libmp3lame.so.0</c> (<c>apt install libmp3lame0</c>), macOS <c>libmp3lame.dylib</c> (<c>brew install lame</c>).
/// </summary>
public sealed class LameEncoder : IDisposable
{
    private const string Lib = "libmp3lame";

    [DllImport(Lib)] private static extern IntPtr lame_init();
    [DllImport(Lib)] private static extern int lame_close(IntPtr gfp);
    [DllImport(Lib)] private static extern int lame_set_in_samplerate(IntPtr gfp, int rate);
    [DllImport(Lib)] private static extern int lame_set_num_channels(IntPtr gfp, int channels);
    [DllImport(Lib)] private static extern int lame_set_brate(IntPtr gfp, int kbps);
    [DllImport(Lib)] private static extern int lame_set_mode(IntPtr gfp, int mode);
    [DllImport(Lib)] private static extern int lame_set_VBR(IntPtr gfp, int vbr);
    [DllImport(Lib)] private static extern int lame_set_bWriteVbrTag(IntPtr gfp, int write);
    [DllImport(Lib)] private static extern int lame_init_params(IntPtr gfp);
    [DllImport(Lib)] private static extern int lame_encode_buffer_interleaved(IntPtr gfp, short[] pcm, int samplesPerChannel, byte[] mp3, int mp3Size);
    [DllImport(Lib)] private static extern int lame_encode_flush(IntPtr gfp, byte[] mp3, int mp3Size);

    static LameEncoder() => NativeLibrary.SetDllImportResolver(typeof(LameEncoder).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib)
            return IntPtr.Zero;
        string[] candidates = OperatingSystem.IsWindows()
            ? [IntPtr.Size == 8 ? "libmp3lame.64.dll" : "libmp3lame.32.dll", "libmp3lame.dll"]
            : OperatingSystem.IsMacOS()
                ? ["libmp3lame.0.dylib", "libmp3lame.dylib", "/opt/homebrew/lib/libmp3lame.dylib", "/usr/local/lib/libmp3lame.dylib"]
                : ["libmp3lame.so.0", "libmp3lame.so"];
        foreach (string candidate in candidates)
        {
            // Beside the executable first (the Windows DLL lives there), then the system's search path
            string beside = Path.Combine(AppContext.BaseDirectory, candidate);
            if (File.Exists(beside) && NativeLibrary.TryLoad(beside, out var handle))
                return handle;
            if (NativeLibrary.TryLoad(candidate, assembly, path, out handle))
                return handle;
        }
        throw new DllNotFoundException(OperatingSystem.IsWindows()
            ? "libmp3lame.64.dll was not found next to the application."
            : OperatingSystem.IsMacOS()
                ? "libmp3lame was not found. Install it with: brew install lame"
                : "libmp3lame was not found. Install it with: sudo apt install libmp3lame0");
    }

    private readonly Stream _output;
    private readonly int _channels;
    private IntPtr _gfp;
    private short[] _samples = Array.Empty<short>();
    private byte[] _mp3 = Array.Empty<byte>();

    /// <summary>16-bit interleaved PCM in, constant-bit-rate joint-stereo (or mono) MPEG audio out, with no Xing/Info frame.</summary>
    public LameEncoder(Stream output, int sampleRateHz, int channels, int bitrateKbps)
    {
        _output = output;
        _channels = channels;
        _gfp = lame_init();
        if (_gfp == IntPtr.Zero)
            throw new InvalidOperationException("lame_init failed.");
        lame_set_in_samplerate(_gfp, sampleRateHz);
        lame_set_num_channels(_gfp, channels);
        lame_set_brate(_gfp, bitrateKbps);
        lame_set_mode(_gfp, channels == 1 ? 3 : 1); // MONO / JOINT_STEREO
        lame_set_VBR(_gfp, 0);                      // vbr_off: constant bit rate
        lame_set_bWriteVbrTag(_gfp, 0);             // an index frame would have to be rewritten at the end
        if (lame_init_params(_gfp) < 0)
        {
            lame_close(_gfp);
            _gfp = IntPtr.Zero;
            throw new InvalidOperationException("lame_init_params failed.");
        }
    }

    /// <summary>Encodes 16-bit little-endian interleaved PCM and writes whatever frames are ready.</summary>
    public void Write(byte[] pcm, int offset, int count)
    {
        int perChannel = count / (2 * _channels);
        if (perChannel == 0)
            return;
        if (_samples.Length < perChannel * _channels)
            _samples = new short[perChannel * _channels];
        MemoryMarshal.Cast<byte, short>(pcm.AsSpan(offset, perChannel * _channels * 2)).CopyTo(_samples);
        int need = (int)(1.25 * perChannel) + 7200; // the worst case LAME documents
        if (_mp3.Length < need)
            _mp3 = new byte[need];
        int n = lame_encode_buffer_interleaved(_gfp, _samples, perChannel, _mp3, _mp3.Length);
        if (n < 0)
            throw new InvalidOperationException($"lame_encode_buffer_interleaved failed ({n}).");
        _output.Write(_mp3, 0, n);
    }

    public void Dispose()
    {
        if (_gfp == IntPtr.Zero)
            return;
        var gfp = _gfp;
        _gfp = IntPtr.Zero;
        try
        {
            if (_mp3.Length < 7200)
                _mp3 = new byte[7200];
            int n = lame_encode_flush(gfp, _mp3, _mp3.Length);
            if (n > 0)
                _output.Write(_mp3, 0, n);
        }
        finally
        {
            lame_close(gfp);
        }
    }
}
