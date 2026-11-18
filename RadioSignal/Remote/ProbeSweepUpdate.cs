using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using RadioSignal.Dsp;
using RadioSignal.Models;

namespace RadioSignal.Remote
{
    /// <summary>
    /// One <see cref="ProbeMessageType.SweepUpdate"/>: what the probe's <see cref="SweepSpectrumAssembler"/> made of the
    /// passes since the previous update. The phone does the per-block FFTs and pass assembly; the desktop runs the hop
    /// analysis on <see cref="Passes"/> and tags <see cref="Candidates"/> with it (<see cref="SweepHopAnalysis"/>).
    /// <code>
    ///   i32 startMHz, i32 stopMHz, i32 fftSize, i32 binCount, i32 bucket, i64 passCount, f32 passesPerSecond,
    ///   f32 noiseFloorDb, i64 droppedTransfers, f32 ringFill,
    ///   u16 points, points × i16 (dB × 100)                      the display trace (max since the previous update)
    ///   u16 count, count × (f64 MHz, f32 dB, i64 lastSeenTicks, f32 duty)          peak candidates, strongest first
    ///   u16 passes, passes × (i64 pass, i64 utcTicks, u16 n, n × (i64 utcTicks, f64 MHz, f32 widthKHz, f32 dB))
    /// </code>
    /// Times are the phone's clock (UTC ticks). The trace's x values aren't sent: both sides compute the bucket centres
    /// (<see cref="SweepSpectrumAssembler.DisplayPointMHz"/>).
    /// </summary>
    internal sealed class ProbeSweepUpdate
    {
        public int StartMHz { get; init; }
        public int StopMHz { get; init; }
        public int FftSize { get; init; }
        public int BinCount { get; init; }
        public int Bucket { get; init; }
        public long PassCount { get; init; }
        public double PassesPerSecond { get; init; }
        public double NoiseFloorDb { get; init; }
        public long DroppedTransfers { get; init; }
        public double RingFill { get; init; }
        public ChartData[] Spectrum { get; set; } = Array.Empty<ChartData>();
        public IReadOnlyList<SweepPeakCandidate> Candidates { get; init; } = Array.Empty<SweepPeakCandidate>();
        public List<(long Pass, DateTime TimeUtc, SweepEvent[] Events)> Passes { get; init; } = new();

        public double BinWidthKHz => SweepSpectrumAssembler.SweepSampleRateMHz * 1000.0 / FftSize;

        /// <summary>The update for a frame the probe's assembler just produced, with the passes completed since the last one.</summary>
        public static ProbeSweepUpdate FromFrame(SweepFrame frame, int fftSize, int binCount, int maxPoints,
            List<(long, DateTime, SweepEvent[])> passes, long droppedTransfers, double ringFill) => new()
        {
            StartMHz = (int)frame.StartMHz,
            StopMHz = (int)frame.StopMHz,
            FftSize = fftSize,
            BinCount = binCount,
            Bucket = SweepSpectrumAssembler.DisplayBucket(binCount, maxPoints),
            PassCount = frame.PassCount,
            PassesPerSecond = frame.PassesPerSecond,
            NoiseFloorDb = frame.NoiseFloorDb,
            DroppedTransfers = droppedTransfers,
            RingFill = ringFill,
            Spectrum = frame.Spectrum,
            Candidates = frame.PeakCandidates,
            Passes = passes,
        };

        public void Write(BinaryWriter w)
        {
            w.Write(StartMHz);
            w.Write(StopMHz);
            w.Write(FftSize);
            w.Write(BinCount);
            w.Write(Bucket);
            w.Write(PassCount);
            w.Write((float)PassesPerSecond);
            w.Write((float)NoiseFloorDb);
            w.Write(DroppedTransfers);
            w.Write((float)RingFill);

            int points = Math.Min(Spectrum.Length, ushort.MaxValue);
            w.Write((ushort)points);
            for (int i = 0; i < points; i++)
                w.Write(ToCentiDb(Spectrum[i].y));

            int candidates = Math.Min(Candidates.Count, ushort.MaxValue);
            w.Write((ushort)candidates);
            for (int i = 0; i < candidates; i++)
            {
                var c = Candidates[i];
                w.Write(c.FrequencyMHz);
                w.Write((float)c.PowerDb);
                w.Write(c.LastSeenUtc.Ticks);
                w.Write((float)c.DutyCycle);
            }

            int passes = Math.Min(Passes.Count, ushort.MaxValue);
            w.Write((ushort)passes);
            for (int i = Passes.Count - passes; i < Passes.Count; i++)
            {
                var (pass, time, events) = Passes[i];
                w.Write(pass);
                w.Write(time.Ticks);
                int n = Math.Min(events.Length, ushort.MaxValue);
                w.Write((ushort)n);
                for (int e = 0; e < n; e++)
                {
                    w.Write(events[e].TimeUtc.Ticks);
                    w.Write(events[e].FrequencyMHz);
                    w.Write((float)events[e].BandwidthKHz);
                    w.Write((float)events[e].PowerDb);
                }
            }
        }

        /// <summary>Decodes an update. Throws <see cref="InvalidDataException"/> when the body is malformed.</summary>
        public static ProbeSweepUpdate Read(ReadOnlySpan<byte> span)
        {
            try
            {
                var r = new SpanReader(span);
                int start = r.I32(), stop = r.I32(), fft = r.I32(), binCount = r.I32(), bucket = r.I32();
                if (fft <= 0 || bucket <= 0 || binCount <= 0 || stop <= start)
                    throw new InvalidDataException("Sweep update with an impossible layout.");
                long passCount = r.I64();
                double pps = r.F32(), floor = r.F32();
                long dropped = r.I64();
                double fill = r.F32();

                int points = r.U16();
                double binMHz = SweepSpectrumAssembler.SweepSampleRateMHz / fft;
                var spectrum = new ChartData[points];
                for (int p = 0; p < points; p++)
                {
                    spectrum[p] = new ChartData
                    {
                        x = SweepSpectrumAssembler.DisplayPointMHz(start, binMHz, binCount, bucket, p),
                        y = r.I16() / 100.0
                    };
                }

                int count = r.U16();
                var candidates = new SweepPeakCandidate[count];
                for (int i = 0; i < count; i++)
                    candidates[i] = new SweepPeakCandidate(r.F64(), r.F32(), Utc(r.I64()), r.F32());

                int passCountInUpdate = r.U16();
                var passes = new List<(long, DateTime, SweepEvent[])>(passCountInUpdate);
                for (int i = 0; i < passCountInUpdate; i++)
                {
                    long pass = r.I64();
                    var time = Utc(r.I64());
                    var events = new SweepEvent[r.U16()];
                    for (int e = 0; e < events.Length; e++)
                        events[e] = new SweepEvent(pass, Utc(r.I64()), r.F64(), r.F32(), r.F32());
                    passes.Add((pass, time, events));
                }

                return new ProbeSweepUpdate
                {
                    StartMHz = start,
                    StopMHz = stop,
                    FftSize = fft,
                    BinCount = binCount,
                    Bucket = bucket,
                    PassCount = passCount,
                    PassesPerSecond = pps,
                    NoiseFloorDb = floor,
                    DroppedTransfers = dropped,
                    RingFill = fill,
                    Spectrum = spectrum,
                    Candidates = candidates,
                    Passes = passes,
                };
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new InvalidDataException("Truncated sweep update.", ex);
            }
        }

        /// <summary>
        /// Folds a newer update into this one when the desktop hasn't taken this one yet: the trace keeps the max of
        /// both (a burst in either survives), the passes are kept in order (the hop analysis needs every one), and the
        /// rest comes from the newer update.
        /// </summary>
        public ProbeSweepUpdate MergeNewer(ProbeSweepUpdate newer)
        {
            var spectrum = newer.Spectrum;
            if (spectrum.Length == Spectrum.Length)
            {
                for (int i = 0; i < spectrum.Length; i++)
                {
                    if (Spectrum[i].y > spectrum[i].y)
                        spectrum[i] = new ChartData { x = spectrum[i].x, y = Spectrum[i].y };
                }
            }
            var passes = new List<(long, DateTime, SweepEvent[])>(Passes.Count + newer.Passes.Count);
            passes.AddRange(Passes);
            passes.AddRange(newer.Passes);
            return new ProbeSweepUpdate
            {
                StartMHz = newer.StartMHz,
                StopMHz = newer.StopMHz,
                FftSize = newer.FftSize,
                BinCount = newer.BinCount,
                Bucket = newer.Bucket,
                PassCount = newer.PassCount,
                PassesPerSecond = newer.PassesPerSecond,
                NoiseFloorDb = newer.NoiseFloorDb,
                DroppedTransfers = newer.DroppedTransfers,
                RingFill = newer.RingFill,
                Spectrum = spectrum,
                Candidates = newer.Candidates,
                Passes = passes,
            };
        }

        private static short ToCentiDb(double db) =>
            (short)Math.Clamp(Math.Round(db * 100.0), short.MinValue, short.MaxValue);

        private static DateTime Utc(long ticks) =>
            ticks <= 0 || ticks > DateTime.MaxValue.Ticks ? default : new DateTime(ticks, DateTimeKind.Utc);

        /// <summary>Little-endian reads that throw <see cref="ArgumentOutOfRangeException"/> past the end.</summary>
        private ref struct SpanReader
        {
            private ReadOnlySpan<byte> _span;

            public SpanReader(ReadOnlySpan<byte> span) => _span = span;

            private ReadOnlySpan<byte> Take(int n)
            {
                var s = _span.Slice(0, n);
                _span = _span.Slice(n);
                return s;
            }

            public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
            public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
            public int U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            public double F64() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
        }
    }
}
