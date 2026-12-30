using RadioSignal.TelemetryHub;
using RadioSignal.Protocols;
using RadioSignal.Transmit;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>
/// Made-up air for trying Telemetry Hub without a radio: two weather stations and a remote, rendered as radio samples and
/// heard by the real receiver.
/// </summary>
internal sealed class TelemetryHubSimulator
{
    private readonly double _rate;
    private readonly double _centerMHz;
    private readonly Random _random = new(7);
    private readonly sbyte[] _noise = new sbyte[1 << 18];
    private readonly List<(byte[] Iq, long At)> _onAir = new();
    private readonly List<(double Every, double Next, Func<int[]> Make, double MHz, double Level)> _senders = new();
    private long _sample;
    private double _hours;

    public TelemetryHubSimulator(double sampleRateMHz, double centerMHz)
    {
        _rate = sampleRateMHz * 1e6;
        _centerMHz = centerMHz;
        for (int i = 0; i < _noise.Length; i++)
            _noise[i] = (sbyte)Math.Round(1.5 * Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble()));
        _senders.Add((6, 1, () => Weather("62", 4 + 6 * Math.Sin(_hours += 0.2)), 433.935, 0.4));
        _senders.Add((9, 3, () => Weather("145", 21.5), 433.88, 0.1));
        _senders.Add((11, 5, () => Button(_random.Next(2) == 0 ? "101110111000" : "101110110100"), 433.92, 0.6));
    }

    private static int[] Weather(string id, double celsius)
    {
        var signature = ProtocolDecoderEngine.FindSignature("AcuRite 606TX");
        if (signature == null)
            return Array.Empty<int>();
        var values = signature.Fields.ToDictionary(f => f.Name, _ => "");
        foreach (string name in values.Keys.ToList())
        {
            if (name.Contains("ID", StringComparison.OrdinalIgnoreCase)) values[name] = id;
            else if (name.Contains("Temp", StringComparison.OrdinalIgnoreCase)) values[name] = celsius.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            else if (name.Contains("Batt", StringComparison.OrdinalIgnoreCase)) values[name] = "1";
        }
        return PacketDissectorEngine.PackAndSynthesize(signature, values).TimingsUs;
    }

    private static int[] Button(string bits) => ProtocolDecoderEngine.FindSignature("CAME") is { } signature
        ? PacketDissectorEngine.SynthesizeTimingsForSignature(signature, bits, 5) : Array.Empty<int>();

    /// <summary>The next samples.</summary>
    public void Fill(byte[] iq)
    {
        int count = iq.Length / 2;
        for (int i = 0; i < _senders.Count; i++)
        {
            var s = _senders[i];
            if (_sample / _rate < s.Next)
                continue;
            var timings = s.Make();
            double offset = (s.MHz - _centerMHz) * 1e6;
            if (timings.Length > 0 && Math.Abs(offset) < _rate / 2)
            {
                var tx = TxModulator.GenerateTxBuffer(timings, _rate, false, 0, 0, out _, offsetHz: offset);
                for (int k = 0; k < tx.Length; k++)
                    tx[k] = (byte)(sbyte)((sbyte)tx[k] * s.Level);
                _onAir.Add((tx, _sample));
            }
            _senders[i] = s with { Next = _sample / _rate + s.Every };
        }

        int at = _random.Next(_noise.Length);
        for (int i = 0; i < iq.Length; i++)
            iq[i] = (byte)_noise[(at + i) & (_noise.Length - 1)];
        foreach (var (tx, start) in _onAir)
        {
            long from = (_sample - start) * 2;
            for (int i = 0; i < iq.Length && from + i < tx.Length; i++)
                iq[i] = (byte)(sbyte)Math.Clamp((sbyte)iq[i] + (sbyte)tx[from + i], -127, 127);
        }
        _sample += count;
        _onAir.RemoveAll(t => (_sample - t.At) * 2 >= t.Iq.Length);
    }
}
