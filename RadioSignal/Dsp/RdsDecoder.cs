using System;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming RDS decoder (RBDS in North America): reads the 57 kHz data subcarrier out of an FM station's
    /// multiplex (<see cref="WfmDemodulator.Multiplex"/>) and keeps the station's programme identification, its
    /// 8-character name, its radio text and its programme type up to date.
    /// <para>
    /// The chain: mix 57 kHz to DC and low-pass (decimating by 16), lock a Costas loop to the suppressed carrier,
    /// correlate with the two-chip bit shape, pick the bit instants where that correlation is strongest, decode
    /// differentially, then find the 26-bit blocks by their checkwords. Blocks whose checkword does not fit are
    /// dropped, never corrected, so noise does not turn into text.
    /// </para>
    /// Not thread-safe: one producer calls <see cref="Process"/>. The properties can be read from any thread.
    /// </summary>
    public sealed class RdsDecoder
    {
        private const double BitRateHz = RdsEncoder.ChipRateHz / 2;
        private const int Decimation = 16;
        private const int TimingBins = 16;

        // 57 kHz mixer: one period of the subcarrier against the sample rate, as a table
        private readonly float[] _mixCos, _mixSin;
        private int _mixIndex;
        private readonly RationalResampler _lowpassI, _lowpassQ;
        private float[] _mixedI = Array.Empty<float>(), _mixedQ = Array.Empty<float>();
        private float[] _basebandI = Array.Empty<float>(), _basebandQ = Array.Empty<float>();

        // Costas loop and gain control, at the decimated rate
        private readonly double _loopAlpha, _loopBeta, _maxLoopStep;
        private double _carrierPhase, _carrierStep;
        private double _power = 1e-6;

        // Bit shape correlator and bit timing
        private readonly float[] _shape;
        private readonly float[] _history;
        private int _historyIndex;
        private readonly double _bitStep;       // bits per decimated sample
        private double _bitPhase;
        private readonly double[] _timingEnergy = new double[TimingBins];
        private int _bestBin;
        private double _samplesSinceBit;
        private readonly double _minBitSpacing;
        private bool _previousSymbol;

        // Block synchronisation
        private int _register;
        private bool _synced;
        private int _bitsInBlock, _position;
        private long _bitCount, _lastGoodBit = -1;
        private int _lastGoodPosition;
        private double _errorRate;
        private readonly int[] _group = new int[4];
        private readonly bool[] _groupValid = new bool[4];
        private bool _groupCPrime;

        // Decoded fields
        private readonly char[] _name = new char[8];
        private readonly char[] _text = new char[64];
        private int _textFlag = -1;
        private int _pendingId = -1;

        public RdsDecoder(double multiplexSampleRateHz)
        {
            int rate = (int)Math.Round(multiplexSampleRateHz);
            if (rate < 2 * 60_000 || Math.Abs(rate - multiplexSampleRateHz) > 1e-6)
                throw new ArgumentOutOfRangeException(nameof(multiplexSampleRateHz), "The multiplex rate must be a whole number of Hz, at least 120 kHz.");

            // The subcarrier repeats against the sample rate every rate / gcd(rate, 57000) samples (625 at 312.5 kHz)
            int period = rate / (int)System.Numerics.BigInteger.GreatestCommonDivisor(rate, (int)RdsEncoder.SubcarrierHz);
            _mixCos = new float[period];
            _mixSin = new float[period];
            for (int i = 0; i < period; i++)
            {
                var (sin, cos) = Math.SinCos(2 * Math.PI * (RdsEncoder.SubcarrierHz * i / rate % 1.0));
                _mixCos[i] = (float)cos;
                _mixSin[i] = (float)sin;
            }

            // RDS occupies ±2.4 kHz around 57 kHz; the stereo difference signal ends 4 kHz below it
            var design = RationalResampler.CreateLowpass(rate, 1, Decimation, 2_400, 5_000, 50);
            _lowpassI = new RationalResampler(design);
            _lowpassQ = new RationalResampler(design);

            double basebandRate = (double)rate / Decimation;
            double samplesPerBit = basebandRate / BitRateHz;
            _bitStep = 1.0 / samplesPerBit;
            _minBitSpacing = samplesPerBit * 0.5;

            // One bit: a positive half-bit chip, then a negative one
            int length = (int)Math.Round(samplesPerBit);
            _shape = new float[length];
            for (int k = 0; k < length; k++)
                _shape[k] = (float)Math.Sin(2 * Math.PI * (k + 0.5) / length);
            _history = new float[length];

            // About 15 Hz of loop bandwidth, critically damped; the subcarrier is within a few Hz of nominal
            double natural = 2 * Math.PI * 15.0 / basebandRate;
            _loopAlpha = 2 * 0.707 * natural;
            _loopBeta = natural * natural;
            _maxLoopStep = 2 * Math.PI * 60.0 / basebandRate;
            Reset();
        }

        /// <summary>True while the 26-bit blocks are being found where they are expected.</summary>
        public bool Synced => _synced;

        /// <summary>Share of recent blocks whose checkword did not fit (0..1). Meaningful while <see cref="Synced"/>.</summary>
        public double BlockErrorRate => _errorRate;

        /// <summary>Groups received with a valid second block since construction or <see cref="Reset"/>.</summary>
        public long GroupCount { get; private set; }

        /// <summary>The 16-bit programme identification, once it has been seen twice in a row; null before.</summary>
        public int? ProgramId { get; private set; }

        /// <summary>The station name (PS, up to 8 characters); empty before any of it has arrived.</summary>
        public string ProgramService { get; private set; } = "";

        /// <summary>The radio text (up to 64 characters); empty before any of it has arrived.</summary>
        public string RadioText { get; private set; } = "";

        /// <summary>The programme type code (0..31), or −1 before the first group.</summary>
        public int ProgramType { get; private set; } = -1;

        /// <summary>The <see cref="ProgramType"/> by its North American (RBDS) name; empty when unknown or none.</summary>
        public string ProgramTypeName => ProgramType is > 0 and < 32 ? RbdsProgramTypes[ProgramType] : "";

        /// <summary>
        /// The station's call letters, which North American stations encode in <see cref="ProgramId"/> (KQED, WNYC);
        /// null when there is no identification yet or it is not such a code. Meaningless outside North America.
        /// </summary>
        public string? CallSign => ProgramId is int id ? CallSignOf(id) : null;

        private static readonly string[] RbdsProgramTypes =
        {
            "", "News", "Information", "Sports", "Talk", "Rock", "Classic Rock", "Adult Hits", "Soft Rock", "Top 40",
            "Country", "Oldies", "Soft", "Nostalgia", "Jazz", "Classical", "Rhythm and Blues", "Soft R&B",
            "Foreign Language", "Religious Music", "Religious Talk", "Personality", "Public", "College",
            "Spanish Talk", "Spanish Music", "Hip Hop", "", "", "Weather", "Emergency Test", "Emergency",
        };

        /// <summary>Call letters of a North American programme identification: K or W and three letters in base 26.</summary>
        internal static string? CallSignOf(int programId)
        {
            int value;
            char first;
            if (programId >= 0x1000 && programId <= 0x54A7) { first = 'K'; value = programId - 0x1000; }
            else if (programId >= 0x54A8 && programId <= 0x994F) { first = 'W'; value = programId - 0x54A8; }
            else return null;
            return new string(new[] { first, (char)('A' + value / 676), (char)('A' + value / 26 % 26), (char)('A' + value % 26) });
        }

        /// <summary>Forgets the signal and everything decoded from it.</summary>
        public void Reset()
        {
            _lowpassI.Reset();
            _lowpassQ.Reset();
            _mixIndex = 0;
            _carrierPhase = _carrierStep = 0;
            _power = 1e-6;
            Array.Clear(_history);
            Array.Clear(_timingEnergy);
            _historyIndex = 0;
            _bitPhase = 0;
            _bestBin = 0;
            _samplesSinceBit = 0;
            _previousSymbol = false;
            _register = 0;
            _synced = false;
            _bitCount = 0;
            _lastGoodBit = -1;
            _errorRate = 0;
            Array.Fill(_name, ' ');
            Array.Fill(_text, ' ');
            _textFlag = -1;
            _pendingId = -1;
            GroupCount = 0;
            ProgramId = null;
            ProgramService = "";
            RadioText = "";
            ProgramType = -1;
        }

        /// <summary>Takes the next samples of the station's multiplex (the FM discriminator's output).</summary>
        public void Process(ReadOnlySpan<float> multiplex)
        {
            int n = multiplex.Length;
            if (n == 0)
                return;
            if (_mixedI.Length < n)
            {
                _mixedI = new float[n];
                _mixedQ = new float[n];
            }
            int index = _mixIndex, period = _mixCos.Length;
            for (int i = 0; i < n; i++)
            {
                float x = multiplex[i];
                _mixedI[i] = x * _mixCos[index];
                _mixedQ[i] = -x * _mixSin[index];
                if (++index == period)
                    index = 0;
            }
            _mixIndex = index;

            int capacity = _lowpassI.MaxOutputCount(n);
            if (_basebandI.Length < capacity)
            {
                _basebandI = new float[capacity];
                _basebandQ = new float[capacity];
            }
            int count = _lowpassI.Process(_mixedI.AsSpan(0, n), _basebandI);
            _lowpassQ.Process(_mixedQ.AsSpan(0, n), _basebandQ);
            for (int k = 0; k < count; k++)
                Baseband(_basebandI[k], _basebandQ[k]);
        }

        private void Baseband(float i, float q)
        {
            // Gain control: the loop gains assume unit power
            _power += (i * (double)i + q * (double)q - _power) * 0.002;
            double gain = 1.0 / Math.Sqrt(_power + 1e-20);

            // Costas loop: turn the carrier onto the real axis; for two-phase data the product of the two axes says
            // which way it is off, whatever the data bit
            var (sin, cos) = Math.SinCos(_carrierPhase);
            double real = (i * cos + q * sin) * gain;
            double imaginary = (q * cos - i * sin) * gain;
            double error = real * imaginary;
            _carrierStep = Math.Clamp(_carrierStep + _loopBeta * error, -_maxLoopStep, _maxLoopStep);
            _carrierPhase += _carrierStep + _loopAlpha * error;
            if (_carrierPhase > Math.PI) _carrierPhase -= 2 * Math.PI;
            else if (_carrierPhase < -Math.PI) _carrierPhase += 2 * Math.PI;

            // Correlate the last bit's worth of samples with the bit shape
            _history[_historyIndex] = (float)real;
            if (++_historyIndex == _history.Length)
                _historyIndex = 0;
            float correlation = 0f;
            for (int k = 0, at = _historyIndex; k < _shape.Length; k++)
            {
                correlation += _history[at] * _shape[k];
                if (++at == _history.Length)
                    at = 0;
            }

            // Bit timing: the correlation is strongest, on average, where the shape lines up with a whole bit. Its
            // energy is collected by position within the bit period and the strongest position is where bits are
            // read. (Half a bit off there is a weaker peak that a simple early-late tracker can settle on.)
            int bin = Math.Min(TimingBins - 1, (int)(_bitPhase * TimingBins));
            _timingEnergy[bin] += correlation * (double)correlation;
            _samplesSinceBit++;
            if (bin == _bestBin && _samplesSinceBit >= _minBitSpacing)
            {
                _samplesSinceBit = 0;
                bool symbol = correlation > 0f;
                PushBit(symbol != _previousSymbol); // differential: a one is a change
                _previousSymbol = symbol;
            }

            _bitPhase += _bitStep;
            if (_bitPhase >= 1.0)
            {
                _bitPhase -= 1.0;
                int best = 0;
                for (int b = 0; b < TimingBins; b++)
                {
                    _timingEnergy[b] *= 0.99;
                    if (_timingEnergy[b] > _timingEnergy[best])
                        best = b;
                }
                _bestBin = best;
            }
        }

        /// <summary>Takes the next data bit: finds the blocks and decodes the groups.</summary>
        internal void PushBit(bool bit)
        {
            _register = ((_register << 1) | (bit ? 1 : 0)) & 0x3FFFFFF;
            _bitCount++;
            int position = RdsBlock.Position(_register, out bool cPrime);

            if (!_synced)
            {
                if (position < 0)
                    return;
                // Two good blocks a whole number of blocks apart, in the right order, are a block boundary
                long apart = _bitCount - _lastGoodBit;
                if (_lastGoodBit >= 0 && apart % 26 == 0 && apart <= 26 * 6 &&
                    (_lastGoodPosition + apart / 26) % 4 == position)
                {
                    _synced = true;
                    _errorRate = 0;
                    _bitsInBlock = 0;
                    _position = position;
                    Array.Clear(_groupValid);
                    TakeBlock(position, cPrime, valid: true);
                }
                _lastGoodBit = _bitCount;
                _lastGoodPosition = position;
                return;
            }

            if (++_bitsInBlock < 26)
                return;
            _bitsInBlock = 0;
            _position = (_position + 1) % 4;
            bool valid = position == _position;
            _errorRate += ((valid ? 0.0 : 1.0) - _errorRate) * 0.04;
            if (_errorRate > 0.7)
            {
                // Mostly bad blocks: the boundary was lost (or the signal went)
                _synced = false;
                _lastGoodBit = -1;
                return;
            }
            TakeBlock(_position, cPrime, valid);
        }

        private void TakeBlock(int position, bool cPrime, bool valid)
        {
            _group[position] = (_register >> 10) & 0xFFFF;
            _groupValid[position] = valid;
            if (position == 2)
                _groupCPrime = cPrime;
            if (position != 3)
                return;
            DecodeGroup();
            Array.Clear(_groupValid);
        }

        private void DecodeGroup()
        {
            if (_groupValid[0])
            {
                // Seen twice running before it is believed: a false block lock would show a random number
                int id = _group[0];
                if (id == _pendingId)
                    ProgramId = id;
                _pendingId = id;
            }
            if (!_groupValid[1])
                return;

            GroupCount++;
            int b = _group[1];
            int type = b >> 12;
            bool versionB = ((b >> 11) & 1) != 0;
            ProgramType = (b >> 5) & 0x1F;

            if (type == 0 && _groupValid[3])
            {
                int at = 2 * (b & 3);
                bool changed = Put(_name, at, _group[3] >> 8) | Put(_name, at + 1, _group[3] & 0xFF);
                if (changed)
                    ProgramService = new string(_name).TrimEnd();
            }
            else if (type == 2)
            {
                int flag = (b >> 4) & 1;
                bool changed = false;
                if (flag != _textFlag)
                {
                    // The text A/B flag flips when the station sends a new text: start from blank
                    if (_textFlag >= 0)
                    {
                        Array.Fill(_text, ' ');
                        changed = true;
                    }
                    _textFlag = flag;
                }
                int segment = b & 0xF;
                if (!versionB)
                {
                    if (_groupValid[2] && !_groupCPrime)
                        changed |= Put(_text, 4 * segment, _group[2] >> 8) | Put(_text, 4 * segment + 1, _group[2] & 0xFF);
                    if (_groupValid[3])
                        changed |= Put(_text, 4 * segment + 2, _group[3] >> 8) | Put(_text, 4 * segment + 3, _group[3] & 0xFF);
                }
                else if (_groupValid[3])
                {
                    changed |= Put(_text, 2 * segment, _group[3] >> 8) | Put(_text, 2 * segment + 1, _group[3] & 0xFF);
                }
                if (changed)
                {
                    // A carriage return ends a text shorter than the full length
                    int end = Array.IndexOf(_text, '\r');
                    RadioText = new string(_text, 0, end < 0 ? _text.Length : end).TrimEnd();
                }
            }
        }

        /// <summary>Stores a received character; true when it changed what was there.</summary>
        private static bool Put(char[] into, int at, int code)
        {
            // The basic RDS character set matches ASCII for the printable range; the rest is shown as a space
            char c = code == 0x0D ? '\r' : code >= 0x20 && code <= 0x7E ? (char)code : ' ';
            if (into[at] == c)
                return false;
            into[at] = c;
            return true;
        }
    }
}
