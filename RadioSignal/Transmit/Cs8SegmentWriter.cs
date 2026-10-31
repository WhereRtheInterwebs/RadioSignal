using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using RadioSignal.Capture;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Writes a transmit session to .cs8 files with <see cref="CaptureMetadata"/> sidecars, starting a new
    /// segment file whenever the carrier frequency changes. Never drops data (unlike the RX recorder).
    /// </summary>
    internal sealed class Cs8SegmentWriter : IDisposable
    {
        private readonly string _directory;
        private readonly double _sampleRateMHz;
        private readonly List<string> _files = new();
        private FileStream? _stream;
        private string? _path;
        private double _frequencyMHz;
        private long _segmentBytes;

        public Cs8SegmentWriter(string? directory, double sampleRateMHz)
        {
            _directory = directory ?? CaptureManager.DefaultCaptureDirectory;
            _sampleRateMHz = sampleRateMHz;
        }

        public IReadOnlyList<string> Files => _files;

        /// <summary>Description written into each sidecar when its segment closes.</summary>
        public Func<string> DescribeSegment { get; set; } = () => string.Empty;

        public void StartSegment(double frequencyMHz)
        {
            CloseSegment();
            _frequencyMHz = frequencyMHz;
            _segmentBytes = 0;
            _path = CreateUniquePath(frequencyMHz, _files.Count + 1);
            _stream = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20);
            _files.Add(_path);
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (_stream == null) return;
            _stream.Write(data);
            _segmentBytes += data.Length;
        }

        public void CloseSegment()
        {
            if (_stream == null || _path == null) return;
            try
            {
                _stream.Flush();
                _stream.Dispose();
            }
            finally
            {
                _stream = null;
            }

            var meta = new CaptureMetadata
            {
                FileName = Path.GetFileName(_path),
                CenterFrequencyMHz = _frequencyMHz,
                SampleRateMHz = _sampleRateMHz,
                SampleCount = (int)Math.Min(int.MaxValue, _segmentBytes / 2),
                CapturedAtUtc = DateTime.UtcNow,
                Description = DescribeSegment()
            };
            File.WriteAllText(_path + ".json", JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        }

        private string CreateUniquePath(double frequencyMHz, int segment)
        {
            // Trailing ".cs8" is what GenerateCaptureFilePath strips, so the "." in "433.920MHz" survives
            string name = segment > 1 ? $"tx_{frequencyMHz:F3}MHz_seg{segment}.cs8" : $"tx_{frequencyMHz:F3}MHz.cs8";
            string path = CaptureManager.GenerateCaptureFilePath(frequencyMHz, _sampleRateMHz, name, ".cs8", _directory);

            // Several transmissions in the same second get the same timestamp
            string stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
            for (int n = 2; File.Exists(path); n++)
                path = $"{stem}_{n}.cs8";
            return path;
        }

        public void Dispose() => CloseSegment();
    }
}
