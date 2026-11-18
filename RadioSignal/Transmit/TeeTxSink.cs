using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Transmits on the HackRF and copies every byte handed to it into a .cs8 file.
    /// Pacing and back-pressure follow the hardware ring.
    /// </summary>
    internal sealed class TeeTxSink : ITxSink
    {
        private readonly ITxSink _primary;
        private readonly Cs8SegmentWriter _tap;
        private string _sessionDescription = string.Empty;

        public TeeTxSink(ITxSink primary, string? tapDirectory, double sampleRateMHz)
        {
            _primary = primary;
            _tap = new Cs8SegmentWriter(tapDirectory, sampleRateMHz)
            {
                DescribeSegment = () => $"TX tap ({_primary.Name}): {_sessionDescription} | {_primary.Stats.Summarize()}"
            };
        }

        public string Name => $"{_primary.Name} + File";
        public bool UsesHardware => _primary.UsesHardware;
        public TxSinkStats Stats => _primary.Stats;
        public IReadOnlyList<string> OutputFiles => _tap.Files;
        public long QueuedBytes => _primary.QueuedBytes;
        public long QueueHighWaterBytes => _primary.QueueHighWaterBytes;

        public void Open(TxSessionInfo info)
        {
            _sessionDescription = info.Description;
            _primary.Open(info);
            _tap.StartSegment(info.CenterFrequencyMHz);
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            _primary.Write(buffer, offset, count);
            _tap.Write(new ReadOnlySpan<byte>(buffer, offset, count));
        }

        public async Task DrainToSilenceAsync()
        {
            long before = _primary.Stats.BytesWritten;
            await _primary.DrainToSilenceAsync();
            long cushion = _primary.Stats.BytesWritten - before;
            if (cushion > 0)
                _tap.Write(new byte[cushion]);
        }

        public void Retune(double frequencyMHz)
        {
            _primary.Retune(frequencyMHz);
            _tap.StartSegment(frequencyMHz);
        }

        public async ValueTask DisposeAsync()
        {
            await _primary.DisposeAsync();
            _tap.Dispose();
        }
    }
}
