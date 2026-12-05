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
        private readonly char[] _text = new char[64];       // the live text, character by character
        private readonly char[] _cleanText = new char[64];  // the confirmed text, whole segments only
        private int _textFlag = -1;
        private int _textSeen, _textConfirmed;  // per text segment: received since the text last changed, and received again the same
        private int _nameSeen;                  // per name segment: received
        private double _nameChangeScore;
        private int _pendingId = -1;

        // Further fields: decoder information, alternative frequencies, programme type name, long name, RT+
        private int _di, _diSeen;
        private readonly SortedSet<int> _af = new();            // in units of 100 kHz above 87.5 MHz
        private int _pendingEcc = -1;
        private readonly char[] _ptyn = new char[8];
        private int _ptynFlag = -1, _ptynSeen;
        private readonly byte[] _longName = new byte[32];
        private int _longNameSeen;
        private readonly Dictionary<int, string> _odas = new();  // AID → the group carrying it
        private int _rtPlusGroup;                                // group type code (type × 2 + version) carrying RT+, 0 for none
        private int _rtPlusToggle = -1;
        private readonly Dictionary<int, (int Start, int Length)> _rtPlusTags = new();
        private readonly SortedDictionary<int, string> _rtPlusItems = new();
        private string _rtPlusTextAtTags = "";
        private int _frameSeen;
        private bool _frameChanging;
        private readonly long[] _groupCounts = new long[32];

        // The raw groups, for whoever keeps them (a recording): a ring the reader catches up with
        private readonly RdsGroup[] _raw = new RdsGroup[256];
        private long _rawCount;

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

        /// <summary>
        /// True while the station keeps changing its name: some scroll song titles or slogans through the eight
        /// characters, a few at a time. <see cref="ProgramService"/> is then whatever piece is on air this moment.
        /// </summary>
        public bool NameScrolls { get; private set; }

        /// <summary>
        /// The station name when it can be trusted as one: all eight characters received and not scrolling. Empty
        /// otherwise. Use this, not <see cref="ProgramService"/>, for anything kept (a file name, a title).
        /// </summary>
        public string StableName => _nameSeen == 0xF && !NameScrolls ? ProgramService : "";

        /// <summary>
        /// The radio text (up to 64 characters) as it arrives, character by character: for showing live. It is
        /// half-filled at first, and a text the station replaces in place shows mixed with the old one until all of
        /// it has come in. Empty before any of it has arrived.
        /// </summary>
        public string RadioText { get; private set; } = "";

        /// <summary>
        /// The radio text once every part of it has arrived twice the same, so a half-received text or two texts
        /// overlaid are never given. Empty before the first; keeps the previous text until the next one is complete.
        /// Use this, not <see cref="RadioText"/>, for anything kept (a recording's title or event log).
        /// </summary>
        public string StableRadioText { get; private set; } = "";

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

        /// <summary>TP: the station carries traffic announcements. Null before the first group.</summary>
        public bool? TrafficProgram { get; private set; }

        /// <summary>TA: a traffic announcement is on air now (group 0). Null before the first group 0.</summary>
        public bool? TrafficAnnouncement { get; private set; }

        /// <summary>MS: true while music is on air, false for speech (group 0). Null before the first group 0.</summary>
        public bool? Music { get; private set; }

        /// <summary>
        /// DI, the decoder identification, once all four of its bits have arrived (group 0): bit 0 stereo, 1 artificial
        /// head, 2 compressed, 3 dynamic programme type. Null before.
        /// </summary>
        public int? DecoderInfo { get; private set; }

        /// <summary>Alternative frequencies the station lists (group 0A), in MHz, lowest first. Replaced when one is added.</summary>
        public IReadOnlyList<double> AlternativeFrequencies { get; private set; } = Array.Empty<double>();

        /// <summary>Extended country code (group 1A, variant 0), once seen twice the same; null before.</summary>
        public int? ExtendedCountryCode { get; private set; }

        /// <summary>PTYN, the station's own name for its programme type (group 10A), once both halves have arrived; empty before.</summary>
        public string ProgramTypeLabel { get; private set; } = "";

        /// <summary>The long station name (group 15A, up to 32 UTF-8 bytes), once all of it has arrived; empty before.</summary>
        public string LongName { get; private set; } = "";

        /// <summary>Open data applications announced (group 3A): AID, as four hex digits, to the group that carries it.</summary>
        public IReadOnlyDictionary<int, string> OpenDataApplications => _odas;

        /// <summary>
        /// RT+ tags of the item on air (artist, title…), as content type name and the text they mark in the radio text.
        /// Replaced when they change; emptied when a new item starts.
        /// </summary>
        public IReadOnlyList<KeyValuePair<string, string>> RadioTextPlus { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

        /// <summary>Counts RT+ items: goes up each time the station marks a new one (the item toggle).</summary>
        public int RadioTextPlusItem { get; private set; }

        /// <summary>RT+ item running bit: true while the item marked is still on air.</summary>
        public bool RadioTextPlusRunning { get; private set; }

        /// <summary>CT: the clock time last sent (group 4A), in UTC, to the minute. Null before.</summary>
        public DateTime? ClockTime { get; private set; }

        /// <summary>The local time offset sent with <see cref="ClockTime"/>.</summary>
        public TimeSpan ClockOffset { get; private set; }

        /// <summary>Counts clock-time groups received: goes up with each, even when the time is the same.</summary>
        public long ClockCount { get; private set; }

        /// <summary>
        /// For a station that scrolls text through its name (<see cref="NameScrolls"/>): the last whole eight
        /// characters on air, once all four of its parts have arrived since the one before. Empty before.
        /// </summary>
        public string NameFrame { get; private set; } = "";

        /// <summary>Counts <see cref="NameFrame"/>s.</summary>
        public long NameFrameCount { get; private set; }

        /// <summary>Groups received by type: index type × 2 + version (0 for A, 1 for B), so 4 is 2A and 23 is 11B.</summary>
        public ReadOnlySpan<long> GroupTypeCounts => _groupCounts;

        /// <summary>How many groups with at least one good block have been received: for <see cref="CopyRawGroups"/>.</summary>
        public long RawGroupCount => System.Threading.Interlocked.Read(ref _rawCount);

        /// <summary>
        /// Copies the raw groups received after the first <paramref name="since"/> into <paramref name="into"/>, oldest
        /// first, and returns how many. Only the last 256 are kept: a reader further behind loses the oldest. Call from
        /// the thread that calls <see cref="Process"/>.
        /// </summary>
        public int CopyRawGroups(long since, Span<RdsGroup> into)
        {
            long from = Math.Max(since, _rawCount - _raw.Length);
            int n = (int)Math.Min(into.Length, Math.Max(0, _rawCount - from));
            for (int i = 0; i < n; i++)
                into[i] = _raw[(int)((from + i) % _raw.Length)];
            return n;
        }

        /// <summary>The name of an RT+ content type (0..63).</summary>
        public static string RadioTextPlusTypeName(int type) => type >= 0 && type < RtPlusTypes.Length ? RtPlusTypes[type] : $"Type {type}";

        private static readonly string[] RtPlusTypes =
        {
            "Dummy", "Title", "Album", "Track number", "Artist", "Composition", "Movement", "Conductor", "Composer", "Band",
            "Comment", "Genre", "News", "Local news", "Stock market", "Sport", "Lottery", "Horoscope", "Daily diversion",
            "Health", "Event", "Scene", "Cinema", "Stupidity machine", "Date and time", "Weather", "Traffic", "Alarm",
            "Advertisement", "URL", "Other", "Short station name", "Long station name", "Programme now", "Programme next",
            "Programme part", "Host", "Editorial staff", "Frequency", "Homepage", "Subchannel", "Phone hotline",
            "Phone studio", "Phone other", "SMS studio", "SMS other", "Email hotline", "Email studio", "Email other",
            "MMS other", "Chat", "Chat centre", "Vote question", "Vote centre", "Reserved 54", "Reserved 55", "Private 56",
            "Private 57", "Private 58", "Place", "Appointment", "Identifier", "Purchase", "Get data",
        };

        /// <summary>The name of an open data application by its AID, where it is a well-known one.</summary>
        public static string? OpenDataApplicationName(int aid) => aid switch
        {
            0x4BD7 => "RT+",
            0x4BD8 => "RT+ for eRT",
            0xCD46 or 0xCD47 => "TMC",
            0x6552 => "Enhanced RadioText",
            0x0093 => "DAB cross-referencing",
            0x4BD2 => "RDS-TMC (ALERT-C) EWS",
            0xC737 => "Radio Paging",
            0x0D45 or 0x1D47 => "TMC (Alert-C)",
            0x7373 => "iTunes tagging",
            0x0BCB => "Leisure and travel",
            _ => null,
        };

        /// <summary>A group type code (type × 2 + version) as it is written: 2A, 11B.</summary>
        public static string GroupTypeName(int code) => $"{code >> 1}{((code & 1) == 0 ? 'A' : 'B')}";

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
            _textSeen = _textConfirmed = 0;
            _nameSeen = 0;
            _nameChangeScore = 0;
            NameScrolls = false;
            _pendingId = -1;
            GroupCount = 0;
            ProgramId = null;
            ProgramService = "";
            RadioText = "";
            StableRadioText = "";
            Array.Fill(_cleanText, ' ');
            ProgramType = -1;

            TrafficProgram = TrafficAnnouncement = Music = null;
            DecoderInfo = null;
            _di = _diSeen = 0;
            _af.Clear();
            AlternativeFrequencies = Array.Empty<double>();
            _pendingEcc = -1;
            ExtendedCountryCode = null;
            Array.Fill(_ptyn, ' ');
            _ptynFlag = -1;
            _ptynSeen = 0;
            ProgramTypeLabel = "";
            Array.Clear(_longName);
            _longNameSeen = 0;
            LongName = "";
            _odas.Clear();
            _rtPlusGroup = 0;
            _rtPlusToggle = -1;
            _rtPlusTags.Clear();
            _rtPlusItems.Clear();
            _rtPlusTextAtTags = "";
            RadioTextPlus = Array.Empty<KeyValuePair<string, string>>();
            RadioTextPlusItem = 0;
            RadioTextPlusRunning = false;
            ClockTime = null;
            ClockOffset = TimeSpan.Zero;
            ClockCount = 0;
            _frameSeen = 0;
            _frameChanging = false;
            NameFrame = "";
            NameFrameCount = 0;
            Array.Clear(_groupCounts);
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

        /// <summary>
        /// Takes a group another decoder received (a probe that demodulates the station): decoded and kept raw exactly
        /// as if this decoder had found its blocks. Call from the thread that would call <see cref="Process"/>.
        /// </summary>
        public void ProcessGroup(RdsGroup group)
        {
            _group[0] = group.A;
            _group[1] = group.B;
            _group[2] = group.C;
            _group[3] = group.D;
            for (int i = 0; i < 4; i++)
                _groupValid[i] = group.IsValid(i);
            _groupCPrime = (group.Valid & 16) != 0;
            DecodeGroup();
            Array.Clear(_groupValid);
        }

        /// <summary>The block sync and error rate of the decoder feeding <see cref="ProcessGroup"/>.</summary>
        public void SetReceiverState(bool synced, double blockErrorRate)
        {
            _synced = synced;
            _errorRate = blockErrorRate;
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
            // Every group with anything good in it is kept raw, before any of it is believed
            int validMask = (_groupValid[0] ? 1 : 0) | (_groupValid[1] ? 2 : 0) | (_groupValid[2] ? 4 : 0) | (_groupValid[3] ? 8 : 0);
            if (validMask != 0)
            {
                _raw[(int)(_rawCount % _raw.Length)] = new RdsGroup((ushort)_group[0], (ushort)_group[1], (ushort)_group[2], (ushort)_group[3],
                    (byte)(validMask | (_groupCPrime ? 16 : 0)));
                System.Threading.Interlocked.Increment(ref _rawCount);
            }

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
            TrafficProgram = ((b >> 10) & 1) != 0;
            int code = (b >> 11) & 0x1F;
            _groupCounts[code]++;
            int c = _group[2], d = _group[3];
            bool cValid = _groupValid[2] && !(_groupCPrime && !versionB), dValid = _groupValid[3];

            // The score of recent name changes fades over about 500 groups (45 s)
            _nameChangeScore *= 0.998;
            if (NameScrolls && _nameChangeScore < 0.5)
                NameScrolls = false;

            if (type == 0)
            {
                // TA, MS and one bit of DI ride in block B of every group 0
                TrafficAnnouncement = ((b >> 4) & 1) != 0;
                Music = ((b >> 3) & 1) != 0;
                int segment = b & 3;
                int diBit = 3 - segment; // segment 0 carries d3 (dynamic PTY) … segment 3 carries d0 (stereo)
                _di = (_di & ~(1 << diBit)) | (((b >> 2) & 1) << diBit);
                _diSeen |= 1 << segment;
                if (_diSeen == 0xF)
                    DecoderInfo = _di;

                // 0A lists alternative frequencies in block C, two codes at a time
                if (!versionB && cValid)
                {
                    bool added = AddAlternativeFrequency(c >> 8) | AddAlternativeFrequency(c & 0xFF);
                    if (added)
                        AlternativeFrequencies = _af.Select(f => Math.Round(87.5 + f / 10.0, 1)).ToArray();
                }
            }

            if (type == 0 && dValid)
            {
                int segment = b & 3;
                int at = 2 * segment;
                bool changed = Put(_name, at, _group[3] >> 8) | Put(_name, at + 1, _group[3] & 0xFF);
                if (changed)
                {
                    // A segment that replaces one already received is the name changing, not filling in. Stations
                    // that scroll text through the name do it every few seconds.
                    if ((_nameSeen & (1 << segment)) != 0 && ++_nameChangeScore >= 3)
                        NameScrolls = true;
                    ProgramService = new string(_name).TrimEnd();
                }
                _nameSeen |= 1 << segment;

                // A station scrolling text through its name: once all four parts have come round since it last
                // started changing, that is one frame of what it is spelling out. Parts received before the change
                // began belong to the frame before, so they are counted again.
                if (changed && !_frameChanging)
                {
                    _frameSeen = 0;
                    _frameChanging = true;
                }
                _frameSeen |= 1 << segment;
                if (_frameSeen == 0xF)
                {
                    _frameSeen = 0;
                    _frameChanging = false;
                    if (NameScrolls)
                    {
                        string frame = new string(_name);
                        if (frame != NameFrame)
                        {
                            NameFrame = frame;
                            NameFrameCount++;
                        }
                    }
                }
            }
            else if (type == 1 && !versionB && cValid && ((c >> 12) & 7) == 0)
            {
                // 1A variant 0: the extended country code, believed when seen twice running
                int ecc = c & 0xFF;
                if (ecc == _pendingEcc)
                    ExtendedCountryCode = ecc;
                _pendingEcc = ecc;
            }
            else if (type == 3 && !versionB && dValid)
            {
                // 3A: an open data application is announced: its AID in block D, the group that carries it in B
                int carrier = b & 0x1F;
                _odas[d] = carrier == 0 ? "3A" : GroupTypeName(carrier);
                if (d == 0x4BD7 && carrier != 0)
                    _rtPlusGroup = carrier;
            }
            else if (type == 4 && !versionB && cValid && dValid)
            {
                // 4A: clock time. Modified Julian day across B and C, then hour, minute and local offset
                int mjd = ((b & 3) << 15) | (c >> 1);
                int hour = ((c & 1) << 4) | (d >> 12);
                int minute = (d >> 6) & 0x3F;
                int offset = d & 0x1F;
                if (hour < 24 && minute < 60 && mjd > 50_000 && mjd < 80_000 && offset <= 24)
                {
                    ClockTime = new DateTime(1858, 11, 17, 0, 0, 0, DateTimeKind.Utc).AddDays(mjd).AddHours(hour).AddMinutes(minute);
                    ClockOffset = TimeSpan.FromMinutes((((d >> 5) & 1) == 1 ? -30 : 30) * offset);
                    ClockCount++;
                }
            }
            else if (type == 10 && !versionB && cValid && dValid)
            {
                // 10A: the programme type name, two halves of four characters; an A/B flag starts a new one
                int flag = (b >> 4) & 1;
                if (flag != _ptynFlag)
                {
                    Array.Fill(_ptyn, ' ');
                    _ptynSeen = 0;
                    _ptynFlag = flag;
                }
                int at = 4 * (b & 1);
                Put(_ptyn, at, c >> 8); Put(_ptyn, at + 1, c & 0xFF); Put(_ptyn, at + 2, d >> 8); Put(_ptyn, at + 3, d & 0xFF);
                _ptynSeen |= 1 << (b & 1);
                if (_ptynSeen == 3)
                    ProgramTypeLabel = new string(_ptyn).Trim();
            }
            else if (type == 15 && !versionB && cValid && dValid)
            {
                // 15A: the long station name, eight parts of four UTF-8 bytes, ended early by a carriage return
                int segment = b & 7;
                _longName[4 * segment] = (byte)(c >> 8);
                _longName[4 * segment + 1] = (byte)c;
                _longName[4 * segment + 2] = (byte)(d >> 8);
                _longName[4 * segment + 3] = (byte)d;
                _longNameSeen |= 1 << segment;
                int end = Array.IndexOf(_longName, (byte)0x0D);
                int length = end < 0 ? 32 : end;
                int needed = (1 << ((length + 3) / 4)) - 1;
                if (length > 0 && (_longNameSeen & needed) == needed)
                {
                    try
                    {
                        string name = new System.Text.UTF8Encoding(false, true).GetString(_longName, 0, length).TrimEnd('\0', ' ');
                        if (name.Length > 0)
                            LongName = name;
                    }
                    catch (System.Text.DecoderFallbackException) { }
                }
            }

            if (_rtPlusGroup != 0 && code == _rtPlusGroup && cValid && dValid)
                TakeRadioTextPlus(b, c, d);
            ApplyRadioTextPlus();

            if (type == 2)
            {
                int flag = (b >> 4) & 1;
                int segment = b & 0xF;
                int width = versionB ? 2 : 4;

                // Two views of the text are kept. The live one (RadioText) takes every character as it arrives, as
                // a car radio does: quick to appear, but half-filled at first, and a text replaced in place shows
                // mixed with the old one until it has all come in.
                bool changed = false;
                if (flag != _textFlag)
                {
                    // The text A/B flag flips when the station sends a new text: start from blank
                    if (_textFlag >= 0)
                    {
                        Array.Fill(_text, ' ');
                        ClearText();
                        changed = true;
                    }
                    _textFlag = flag;
                }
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
                    int liveEnd = Array.IndexOf(_text, '\r');
                    RadioText = new string(_text, 0, liveEnd < 0 ? _text.Length : liveEnd).TrimEnd();
                }

                // The confirmed one (StableRadioText) is for what is kept: built in its own buffer from whole
                // segments only, and shown once every segment has arrived twice the same.
                bool whole = versionB ? _groupValid[3] : _groupValid[2] && !_groupCPrime && _groupValid[3];
                if (!whole)
                    return; // half a segment could confirm nothing

                Span<int> codes = stackalloc int[4];
                if (versionB)
                {
                    codes[0] = _group[3] >> 8;
                    codes[1] = _group[3] & 0xFF;
                }
                else
                {
                    codes[0] = _group[2] >> 8;
                    codes[1] = _group[2] & 0xFF;
                    codes[2] = _group[3] >> 8;
                    codes[3] = _group[3] & 0xFF;
                }
                bool differs = false;
                for (int k = 0; k < width; k++)
                    differs |= _cleanText[width * segment + k] != Character(codes[k]);

                int bit = 1 << segment;
                if (differs && (_textSeen & bit) != 0)
                {
                    // A segment already received has changed without the flag flipping: some stations replace the
                    // text in place. What is left of the old text must go, or the two would show overlaid.
                    ClearText();
                }
                for (int k = 0; k < width; k++)
                    _cleanText[width * segment + k] = Character(codes[k]);
                if ((_textSeen & bit) != 0)
                    _textConfirmed |= bit; // the same again
                _textSeen |= bit;

                // The text is shown once every segment of it has arrived twice the same. A carriage return ends a
                // text shorter than the full length; without one it runs to the last segment received.
                int end = Array.IndexOf(_cleanText, '\r');
                int segments = end >= 0 ? end / width + 1 : 32 - int.LeadingZeroCount(_textSeen);
                int needed = (int)((1L << segments) - 1);
                if ((_textConfirmed & needed) == needed)
                {
                    string text = new string(_cleanText, 0, end < 0 ? _cleanText.Length : end).TrimEnd();
                    if (text != StableRadioText)
                    {
                        StableRadioText = text;
                        ApplyRadioTextPlus();
                    }
                }
            }
        }

        /// <summary>An AF code: 1..204 are 87.6 to 107.9 MHz; the rest (counts, fillers, LF/MF) are not frequencies.</summary>
        private bool AddAlternativeFrequency(int code) => code >= 1 && code <= 204 && _af.Count < 32 && _af.Add(code);

        /// <summary>
        /// An RT+ group: an item toggle, a running bit, and two tags, each a content type with the start and length
        /// of what it marks in the radio text.
        /// </summary>
        private void TakeRadioTextPlus(int b, int c, int d)
        {
            int toggle = (b >> 4) & 1;
            RadioTextPlusRunning = ((b >> 3) & 1) != 0;
            if (toggle != _rtPlusToggle)
            {
                // A new item: what was marked before belongs to the last one
                if (_rtPlusToggle >= 0)
                    RadioTextPlusItem++;
                _rtPlusToggle = toggle;
                _rtPlusTags.Clear();
                if (_rtPlusItems.Count > 0)
                {
                    _rtPlusItems.Clear();
                    RadioTextPlus = Array.Empty<KeyValuePair<string, string>>();
                }
            }
            int type1 = ((b & 7) << 3) | (c >> 13);
            int start1 = (c >> 7) & 0x3F, length1 = (c >> 1) & 0x3F;
            int type2 = ((c & 1) << 5) | (d >> 11);
            int start2 = (d >> 5) & 0x3F, length2 = d & 0x1F;
            if (_rtPlusTextAtTags != StableRadioText)
            {
                // Tags mark the text sent with them: those for an earlier text no longer apply
                _rtPlusTags.Clear();
                _rtPlusTextAtTags = StableRadioText;
            }
            if (type1 != 0) _rtPlusTags[type1] = (start1, length1 + 1);
            if (type2 != 0) _rtPlusTags[type2] = (start2, length2 + 1);
        }

        /// <summary>Reads what the RT+ tags mark, once the radio text they mark has been received whole and holds still.</summary>
        private void ApplyRadioTextPlus()
        {
            if (_rtPlusTags.Count == 0 || StableRadioText.Length == 0 || RadioText != StableRadioText || _rtPlusTextAtTags != StableRadioText)
                return;
            bool changed = false;
            foreach (var (type, (start, length)) in _rtPlusTags)
            {
                if (start + length > StableRadioText.Length)
                    continue;
                string value = StableRadioText.Substring(start, length).Trim();
                if (value.Length == 0 || _rtPlusItems.TryGetValue(type, out var had) && had == value)
                    continue;
                _rtPlusItems[type] = value;
                changed = true;
            }
            if (changed)
                RadioTextPlus = _rtPlusItems.Select(p => new KeyValuePair<string, string>(RadioTextPlusTypeName(p.Key), p.Value)).ToArray();
        }

        private void ClearText()
        {
            Array.Fill(_cleanText, ' ');
            _textSeen = 0;
            _textConfirmed = 0;
        }

        /// <summary>The character of a received code: the basic RDS set matches ASCII for the printable range; the rest is shown as a space.</summary>
        private static char Character(int code) => code == 0x0D ? '\r' : code >= 0x20 && code <= 0x7E ? (char)code : ' ';

        /// <summary>Stores a received character; true when it changed what was there.</summary>
        private static bool Put(char[] into, int at, int code)
        {
            char c = Character(code);
            if (into[at] == c)
                return false;
            into[at] = c;
            return true;
        }
    }

    /// <summary>
    /// One RDS group as received: its four 16-bit blocks and which of them passed their checkword (bits 0 to 3 for A
    /// to D; bit 4 set when block C came with the C′ offset of a version B group).
    /// </summary>
    public readonly record struct RdsGroup(ushort A, ushort B, ushort C, ushort D, byte Valid)
    {
        public bool IsValid(int block) => (Valid & (1 << block)) != 0;

        /// <summary>Group type code (type × 2 + version), or −1 when block B was not received.</summary>
        public int TypeCode => IsValid(1) ? B >> 11 : -1;
    }
}
