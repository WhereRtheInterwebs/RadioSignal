using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Wire format between a remote probe (<see cref="ProbeSession"/>, on the phone with the HackRF) and the desktop
    /// (<see cref="RemoteProbeRadio"/>). One connection carries everything:
    /// <code>
    ///   frame   = u32 bodyLength (little-endian), u8 type, body[bodyLength]
    ///   string  = u16 byteLength, UTF-8 bytes
    /// </code>
    /// The connection is a WebSocket the phone opens to the desktop's HTTPS address (<see cref="ProbeUplink"/>, each
    /// frame one binary message), or a TCP connection the desktop opens to the phone on the LAN
    /// (<see cref="ProbeServer"/>, frames back to back). Who dialed doesn't change the roles: the desktop (client)
    /// opens with <see cref="ProbeMessageType.ClientHello"/>; the probe answers with
    /// <see cref="ProbeMessageType.ServerHello"/>. From then on the desktop sends <see cref="ProbeMessageType.Request"/>s
    /// (each answered by a <see cref="ProbeMessageType.Response"/> with the same id), and while receiving the probe
    /// sends <see cref="ProbeMessageType.Channel"/> blocks and <see cref="ProbeMessageType.Spectrum"/> frames.
    /// <para>
    /// Only the filtered channel crosses the network: the probe channelizes on the phone and sends the channel as
    /// 16-bit I/Q: channel rate × 4 bytes (e.g. 8 MSPS / 16 = 500 kSPS ≈ 16 Mbit/s, 1/8 of the raw 128 Mbit/s) plus ~10
    /// spectra a second of 512 bins (~4 KB each).
    /// </para>
    /// </summary>
    public static class ProbeProtocol
    {
        public const uint Magic = 0x42505352; // "RSPB" little-endian
        public const ushort Version = 1;

        /// <summary>Writes a <see cref="ProbeMessageType.DeviceStatus"/> body.</summary>
        public static void WriteDeviceStatus(BinaryWriter w, ProbeDeviceStatus status, DateTime nowUtc)
        {
            w.Write((sbyte)Math.Clamp(status.BatteryPercent, -1, 100));
            w.Write((byte)(status.Charging ? 1 : 0));
            w.Write((byte)status.Power);
            w.Write((ushort)Math.Clamp(status.UnderVoltageEvents, 0, ushort.MaxValue));
            double ago = status.FirstUnderVoltage is { } first ? (nowUtc - first).TotalSeconds : 0;
            w.Write((uint)Math.Clamp(ago, 0, uint.MaxValue));
        }

        /// <summary>
        /// Reads a <see cref="ProbeMessageType.DeviceStatus"/> body, the short ones of older probes included (no power
        /// flags then); null when it's too short to be one.
        /// </summary>
        public static ProbeDeviceStatus? ReadDeviceStatus(ReadOnlySpan<byte> body, DateTime nowUtc)
        {
            if (body.Length < 2)
                return null;
            var status = new ProbeDeviceStatus((sbyte)body[0], body[1] != 0);
            if (body.Length < 9)
                return status;
            var power = (ProbePowerFlags)body[2];
            int events = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(3));
            uint ago = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(5));
            DateTime? first = (power & ProbePowerFlags.UnderVoltageSinceStart) != 0 ? nowUtc - TimeSpan.FromSeconds(ago) : null;
            return status with { Power = power, UnderVoltageEvents = events, FirstUnderVoltage = first };
        }

        /// <summary>The probe's LAN listener port (<see cref="ProbeServer"/>).</summary>
        public const int DefaultPort = 5317;

        /// <summary>Path of the desktop's WebSocket endpoint that phones dial (<see cref="ProbeUplink"/>).</summary>
        public const string StreamPath = "/probe/stream";

        /// <summary>u32 bodyLength + u8 type.</summary>
        internal const int HeaderBytes = 5;

        /// <summary>Largest body accepted: guards against a corrupt or hostile length prefix.</summary>
        internal const int MaxBodyBytes = 16 * 1024 * 1024;

        /// <summary>Bytes of the radio description at the end of <see cref="ProbeMessageType.ServerHello"/>.</summary>
        internal const int RadioCapabilitiesBytes = 1 + 8 * 8;

        /// <summary>
        /// Appends what the probe's own radio is and can do, so the desktop doesn't take every probe for a HackRF:
        /// u8 kind (<see cref="Radios.RadioKind"/>), f64 rxLowMHz, f64 rxHighMHz, f64 txLowMHz, f64 txHighMHz (both 0 when
        /// it can't transmit), f64 minSampleRateMHz, f64 maxSampleRateMHz, f64 usableBandwidthFraction, f64 dcKeepOutKHz.
        /// The sweep, channelizing and packing flags are not here: the desktop knows those from the link itself.
        /// </summary>
        internal static void WriteRadioCapabilities(BinaryWriter w, Hardware.IRadioDevice radio)
        {
            var caps = radio.Capabilities;
            w.Write((byte)radio.Kind);
            w.Write(caps.Receive.LowMHz);
            w.Write(caps.Receive.HighMHz);
            w.Write(caps.Transmit?.LowMHz ?? 0);
            w.Write(caps.Transmit?.HighMHz ?? 0);
            w.Write(caps.MinSampleRateMHz);
            w.Write(caps.MaxSampleRateMHz);
            w.Write(caps.UsableBandwidthFraction);
            w.Write(caps.DcKeepOutKHz);
        }

        /// <summary>
        /// Reads <see cref="WriteRadioCapabilities"/>, or returns null when the span is too short (an older probe) or
        /// the values make no sense.
        /// </summary>
        internal static (Radios.RadioKind Kind, Radios.RadioCapabilities Capabilities)? ReadRadioCapabilities(ReadOnlySpan<byte> span)
        {
            if (span.Length < RadioCapabilitiesBytes)
                return null;
            var kind = (Radios.RadioKind)span[0];
            var f = new double[8];
            for (int i = 0; i < f.Length; i++)
                f[i] = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(1 + 8 * i));
            double rxLow = f[0], rxHigh = f[1], txLow = f[2], txHigh = f[3], minRate = f[4], maxRate = f[5], usable = f[6], dc = f[7];
            bool Sane(double v) => double.IsFinite(v) && v >= 0;
            if (!Enum.IsDefined(kind) || !Sane(rxLow) || !Sane(rxHigh) || rxHigh <= rxLow || !Sane(txLow) || !Sane(txHigh)
                || !Sane(minRate) || !Sane(maxRate) || maxRate <= 0 || minRate > maxRate || !(usable > 0 && usable <= 1) || !Sane(dc))
                return null;
            return (kind, new Radios.RadioCapabilities
            {
                Receive = new Radios.FrequencyRange(rxLow, rxHigh),
                Transmit = txHigh > txLow ? new Radios.FrequencyRange(txLow, txHigh) : null,
                MinSampleRateMHz = minRate,
                MaxSampleRateMHz = maxRate,
                UsableBandwidthFraction = usable,
                DcKeepOutKHz = dc,
            });
        }

        /// <summary>
        /// Appends <paramref name="about"/>: u16 length, then string platform, string version, string runtime, string
        /// model, u8 flags (1 can update, 2 can configure Wi-Fi). The length lets a later probe add fields an older
        /// desktop skips.
        /// </summary>
        internal static void WriteAbout(BinaryWriter w, ProbeAbout about)
        {
            using var body = new MemoryStream();
            using (var b = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
            {
                WriteString(b, about.Platform);
                WriteString(b, about.Version);
                WriteString(b, about.Runtime);
                WriteString(b, about.Model);
                b.Write((byte)((about.CanUpdate ? 1 : 0) | (about.CanConfigureWifi ? 2 : 0)));
            }
            w.Write((ushort)body.Length);
            w.Write(body.GetBuffer(), 0, (int)body.Length);
        }

        /// <summary>Reads <see cref="WriteAbout"/> at the start of <paramref name="span"/>, or null when there's none (an older probe) or it's malformed.</summary>
        internal static ProbeAbout? ReadAbout(ReadOnlySpan<byte> span)
        {
            try
            {
                if (span.Length < 2)
                    return null;
                int length = BinaryPrimitives.ReadUInt16LittleEndian(span);
                if (span.Length < 2 + length)
                    return null;
                var body = span.Slice(2, length);
                string platform = ReadString(ref body);
                string version = ReadString(ref body);
                string runtime = ReadString(ref body);
                string model = ReadString(ref body);
                byte flags = body.Length > 0 ? body[0] : (byte)0;
                if (platform.Length == 0 || platform.Length > 32 || version.Length > 100)
                    return null;
                return new ProbeAbout(platform, version, runtime, model, (flags & 1) != 0, (flags & 2) != 0);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        internal static string ReadString(ref ReadOnlySpan<byte> span)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(span);
            string s = Encoding.UTF8.GetString(span.Slice(2, length));
            span = span.Slice(2 + length);
            return s;
        }

        internal static void WriteString(BinaryWriter w, string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
            if (bytes.Length > ushort.MaxValue)
                Array.Resize(ref bytes, ushort.MaxValue);
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }
    }

    internal enum ProbeMessageType : byte
    {
        /// <summary>Client → server: u32 magic, u16 version.</summary>
        ClientHello = 1,

        /// <summary>
        /// Server → client: u32 magic, u16 version, string name, string description, u8 supportsSweep,
        /// u8 supportsTransmit, then (newer probes) u8 supportsOutbox, u8 supportsPacking, u8 supportsLinkTransmit,
        /// u8 supportsProbeSweep, u8 supportsAdsb, u8 supportsPackedAudio (demodulates packed channels and sends Opus,
        /// <see cref="ProbeOp.SetPackedAudioControls"/>), then the probe's radio (<see cref="ProbeProtocol.WriteRadioCapabilities"/>;
        /// a desktop that finds none takes the radio for a HackRF), then u8 radioIndex, u8 radioCount (0: no radio is plugged in
        /// behind this link, which only shows the probe online; then u8 links, how many the probe has), then (newer probes) what the probe is (<see cref="ProbeProtocol.WriteAbout"/>). Readers ignore what they don't know. <c>supportsTransmit</c> stays 0, so desktops from
        /// before transmit over the link keep falling back to loopback; <c>supportsLinkTransmit</c> is the real flag
        /// (<see cref="ProbeOp.StartTx"/>). Likewise the legacy <c>supportsSweep</c> (the raw firmware sweep, which the
        /// link can't carry) stays 0; <c>supportsProbeSweep</c> is the real flag (<see cref="ProbeOp.StartSweep"/>).
        /// </summary>
        ServerHello = 2,

        /// <summary>
        /// Client → server: u32 id, u8 <see cref="ProbeOp"/>, f64 a, f64 b, i32 c, then optionally string text (for
        /// ops that take one; older probes ignore it).
        /// </summary>
        Request = 3,

        /// <summary>Server → client: u32 id, u8 <see cref="ProbeStatus"/>, string message.</summary>
        Response = 4,

        /// <summary>
        /// Server → client: u8 <see cref="ProbeSampleFormat"/>, f64 channelCentreMHz, f64 channelRateMHz,
        /// f64 channelBandwidthKHz, i32 decimation, i64 droppedTransfers (total), f32 ringFill, then the samples.
        /// </summary>
        Channel = 5,

        /// <summary>Server → client: f64 centreMHz, f64 rateMHz, u16 bins, then bins × (f32 powerDb, f32 peakDb).</summary>
        Spectrum = 6,

        /// <summary>Server → client: the RX stream stopped on its own (radio error, unplugged): string reason.</summary>
        RxEnded = 7,

        /// <summary>
        /// Server → client: the outbox recording stopped on the probe's side (storage cap reached, disk error):
        /// string reason. What it recorded is kept and uploaded.
        /// </summary>
        RecordingEnded = 8,

        /// <summary>
        /// Server → client, while receiving packed (<see cref="ProbeOp.StartPackedRx"/>): one block of the band, the
        /// wanted channels only. See <see cref="PackedBlockCodec"/> for the layout.
        /// </summary>
        PackedBlock = 9,

        /// <summary>Paired LAN link, desktop → phone, before <see cref="ClientHello"/>: see <see cref="ProbeLanSecurity"/>.</summary>
        LanHello = 10,

        /// <summary>Paired LAN link, phone → desktop: see <see cref="ProbeLanSecurity"/>.</summary>
        LanReply = 11,

        /// <summary>Paired LAN link, desktop → phone: see <see cref="ProbeLanSecurity"/>.</summary>
        LanConfirm = 12,

        /// <summary>Paired LAN link, both ways after the handshake: one encrypted frame (see <see cref="ProbeLanSecurity"/>).</summary>
        Sealed = 13,

        /// <summary>LAN pairing, desktop → phone: a <see cref="LanHello"/> keyed by the QR code's secret (see <see cref="ProbeLanPairing"/>).</summary>
        LanPairHello = 14,

        /// <summary>LAN pairing, desktop → phone, sealed: what the phone stores (JSON <see cref="ProbeLanPairOffer"/>).</summary>
        LanPairOffer = 15,

        /// <summary>LAN pairing, phone → desktop, sealed: stored (empty body).</summary>
        LanPairDone = 16,

        /// <summary>
        /// Server → client, after the handshake, as soon as it changes, and every ~30 s: i8 batteryPercent
        /// (−1 unknown), u8 charging, then (newer probes) u8 <see cref="ProbePowerFlags"/>, u16 underVoltageEvents,
        /// u32 secondsSinceFirstUnderVoltage (<see cref="ProbeProtocol.WriteDeviceStatus"/>).
        /// Older desktops ignore it or read the first two bytes; older probes don't send it, or send only those.
        /// </summary>
        DeviceStatus = 17,

        /// <summary>
        /// Client → server, during a transmission: u8 <see cref="ProbeTxCodec"/>, u32 rawLength, then the samples
        /// (interleaved signed 8-bit I/Q at the TX rate), raw or deflated. Never answered: the probe's
        /// <see cref="TxStatus"/> is the flow control.
        /// </summary>
        TxData = 18,

        /// <summary>
        /// Client → server, in order with <see cref="TxData"/>: u8 idleExpected. From this point in the sample stream
        /// an empty TX queue is intended silence (a drain), not an underrun. Also keys up a transmission still
        /// waiting for its start threshold, since nothing more comes before the drain.
        /// </summary>
        TxIdle = 19,

        /// <summary>
        /// Server → client, ~every 20 ms while transmitting: i64 bytesRadiated (handed to the radio's USB transfers),
        /// u16 count, then count × (i64 atByte, i64 bytes): underruns since the previous status.
        /// </summary>
        TxStatus = 20,

        /// <summary>Server → client: the transmission failed on the probe (radio error, unplugged): string reason.</summary>
        TxEnded = 21,

        /// <summary>
        /// Server → client, ~10 a second while sweeping: the passes the phone assembled since the previous update
        /// (<see cref="ProbeSweepUpdate"/> has the layout). Replaces the raw firmware blocks (~105 Mbit/s) with the
        /// display trace, the peak candidates and each pass's burst events (well under 1 Mbit/s).
        /// </summary>
        SweepUpdate = 22,

        /// <summary>
        /// Server → client, about 20 a second while receiving ADS-B (<see cref="ProbeOp.StartAdsbRx"/>): the messages
        /// the phone decoded from one block, already checked and corrected, with the block's counts for the gain
        /// finder. A few kbit/s instead of the raw IQ's 64+ Mbit/s. <see cref="AdsbBatchCodec"/> has the layout.
        /// </summary>
        AdsbBatch = 23,

        /// <summary>
        /// Server → client, about once a second while receiving packed: f32 load, f32 peakLoad, f32 sendBusy,
        /// f32 queueSeconds, i64 droppedBlocks (<see cref="ProbePumpStatus"/>): whether the phone and the link keep up.
        /// Older desktops ignore it.
        /// </summary>
        PumpStatus = 24,

        /// <summary>
        /// LAN pairing by typed code, desktop → probe: u32 magic, u16 version, string serverId, string serverName,
        /// share[256] (SPAKE2 over the 6-digit code, see <see cref="ProbeCodePake"/>). Answered with a
        /// <see cref="LanReply"/>, then <see cref="LanConfirm"/>; see <see cref="ProbeLanSecurity"/>.
        /// </summary>
        LanCodeHello = 25,

        /// <summary>
        /// Software update link, desktop → probe: a <see cref="LanHello"/> (same body, same LAN key) that opens a
        /// maintenance link instead of a probe session. It doesn't touch the radio or the running session, so it works
        /// without a HackRF. The probe answers the handshake, then sends <see cref="UpdateInfo"/>. See <see cref="ProbeUpdateSession"/>.
        /// Older probes don't know it and close the connection.
        /// </summary>
        LanUpdateHello = 26,

        /// <summary>Update link, probe → desktop, first: JSON <see cref="ProbeUpdateInfo"/>.</summary>
        UpdateInfo = 27,

        /// <summary>Update link, desktop → probe: JSON <see cref="ProbeUpdateOffer"/>. Answered by <see cref="UpdateReply"/>.</summary>
        UpdateBegin = 28,

        /// <summary>Update link, desktop → probe: the next bytes of the bundle, in order. Not answered.</summary>
        UpdateData = 29,

        /// <summary>Update link, desktop → probe: the bundle is all sent (empty body). Answered by <see cref="UpdateReply"/>.</summary>
        UpdateCommit = 30,

        /// <summary>Update link, probe → desktop: JSON <see cref="ProbeUpdateReply"/>.</summary>
        UpdateReply = 31,

        /// <summary>
        /// Server → client: the radio behind this link changed (unplugged, or one plugged in) while the link stays up:
        /// string name, string description, u8 supportsLinkTransmit, u8 supportsProbeSweep, the radio
        /// (<see cref="ProbeProtocol.WriteRadioCapabilities"/>), u8 radioIndex, u8 radioCount, u8 hasRadio. Any stream
        /// on the old radio has ended. Older desktops ignore it.
        /// </summary>
        RadioChanged = 32,

        /// <summary>
        /// Client → server, on a probe link: asks what the probe runs, for an update over the link itself (empty body).
        /// A probe that takes updates answers <see cref="UpdateInfo"/>, then takes <see cref="UpdateBegin"/>,
        /// <see cref="UpdateData"/> and <see cref="UpdateCommit"/> on the same link, as on an update link. Probes that
        /// don't say <see cref="ProbeAbout.CanUpdate"/> in their hello ignore it.
        /// </summary>
        UpdateQuery = 33,

        /// <summary>
        /// Client → server, on a probe link: one setup frame, exactly as Bluetooth setup carries it (<see cref="ProbeSetupServer"/>:
        /// the owner exchange with the pairing key, then sealed requests), so a connected probe's Wi-Fi is changed over
        /// its link. Answered by <see cref="SetupReply"/>; one at a time. Probes that don't say
        /// <see cref="ProbeAbout.CanConfigureWifi"/> in their hello ignore it.
        /// </summary>
        SetupRequest = 34,

        /// <summary>Server → client: the setup server's answer to the last <see cref="SetupRequest"/>.</summary>
        SetupReply = 35,
    }

    /// <summary>Encoding of a <see cref="ProbeMessageType.TxData"/> payload.</summary>
    internal enum ProbeTxCodec : byte
    {
        Raw = 0,

        /// <summary>Raw deflate (RFC 1951). OOK and FSK bursts are mostly silence and repeating tones, so they shrink 10–100×.</summary>
        Deflate = 1,
    }

    /// <summary>
    /// What a probe is, at the end of its <see cref="ProbeMessageType.ServerHello"/> (<see cref="ProbeProtocol.WriteAbout"/>),
    /// so the desktop knows a phone from a Raspberry Pi before it asks anything: which version it runs, and what it can
    /// do beside being a radio. Probes from before it send none.
    /// </summary>
    /// <param name="Platform"><see cref="Android"/>, <see cref="Linux"/> or <see cref="Windows"/>.</param>
    /// <param name="Version">The probe's version (<see cref="ProbeVersion"/>): the app's on a phone, the probe host's elsewhere.</param>
    /// <param name="Runtime">The .NET runtime identifier an update bundle must be built for ("linux-arm64"); empty on a phone.</param>
    /// <param name="Model">The hardware, when it can say ("Raspberry Pi 3 Model B Rev 1.2", "Google Pixel 9").</param>
    /// <param name="CanUpdate">It installs updates its desktop sends (<see cref="ProbeUpdateClient"/>).</param>
    /// <param name="CanConfigureWifi">Its Wi-Fi networks can be set up from the desktop (<see cref="ProbeSetupRequest"/>).</param>
    public sealed record ProbeAbout(string Platform, string Version, string Runtime = "", string Model = "", bool CanUpdate = false,
        bool CanConfigureWifi = false)
    {
        public const string Android = "android";
        public const string Linux = "linux";
        public const string Windows = "windows";

        public bool IsPhone => Platform == Android;

        /// <summary>The platform this process runs on (not Android: the app says so itself).</summary>
        public static string CurrentPlatform => OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsAndroid() ? Android : Linux;
    }

    /// <summary>The probe's own state, as it reports it (<see cref="ProbeMessageType.DeviceStatus"/>).</summary>
    /// <param name="BatteryPercent">0–100, or −1 when the probe can't say (or has no battery).</param>
    /// <param name="Power">The board's supply monitor (a Raspberry Pi's); none on probes without one.</param>
    /// <param name="UnderVoltageEvents">How many times under-voltage started since the probe started.</param>
    /// <param name="FirstUnderVoltage">When the first of them started (UTC), if any.</param>
    public readonly record struct ProbeDeviceStatus(int BatteryPercent, bool Charging, ProbePowerFlags Power = ProbePowerFlags.None,
        int UnderVoltageEvents = 0, DateTime? FirstUnderVoltage = null)
    {
        public bool UnderVoltageNow => (Power & ProbePowerFlags.UnderVoltageNow) != 0;
        public bool UnderVoltageSinceStart => (Power & ProbePowerFlags.UnderVoltageSinceStart) != 0;
        public bool RadioPoweredDown => (Power & ProbePowerFlags.RadioPoweredDown) != 0;
    }

    /// <summary>The supply flags of a <see cref="ProbeMessageType.DeviceStatus"/>.</summary>
    [Flags]
    public enum ProbePowerFlags : byte
    {
        None = 0,
        /// <summary>The supply is under-voltage now: a Pi then holds its CPU at half speed.</summary>
        UnderVoltageNow = 1,
        /// <summary>It was at some point since the probe started.</summary>
        UnderVoltageSinceStart = 2,
        /// <summary>This link's radio (an RTL-SDR) is powered down while idle; the next stream powers it up.</summary>
        RadioPoweredDown = 4,
    }

    internal enum ProbeOp : byte
    {
        SetCarrierMHz = 1,
        SetSampleRateMHz = 2,
        SetFilterBandwidthMHz = 3,
        SetLnaDb = 4,
        SetVgaDb = 5,
        SetTxVgaDb = 6,
        /// <summary>c = 0 off / 1 on.</summary>
        SetAmp = 7,
        /// <summary>a = offset Hz, b = bandwidth Hz, c = decimation.</summary>
        SetChannel = 8,
        /// <summary>c = enableAmp (0/1).</summary>
        StartRx = 9,
        /// <summary>Stops the stream, whether RX or a sweep.</summary>
        StopRx = 10,
        /// <summary>
        /// Record the full-rate band on the probe, into its outbox (uploaded to the desktop later): text = the name
        /// the desktop wants for the capture. Needs RX running. Response message: the recording's id.
        /// </summary>
        StartRecording = 11,
        /// <summary>c = 0 keep (stage for upload) / 1 discard. Response message: "bytes;droppedBytes".</summary>
        StopRecording = 12,
        /// <summary>Response message: "bytes;droppedBytes;capBytes" of the recording in progress (empty when none).</summary>
        RecordingStatus = 13,
        /// <summary>
        /// Receive the band packed (<see cref="RadioSignal.Dsp.BandPacker"/>): a = FFT size, c = enableAmp (0/1). Sends
        /// <see cref="ProbeMessageType.PackedBlock"/>s instead of Channel and Spectrum messages.
        /// </summary>
        StartPackedRx = 14,
        /// <summary>
        /// The channels to pack, replacing the previous list: text = <see cref="PackedBlockCodec.FormatChannels"/>.
        /// Applies from the next block.
        /// </summary>
        SetPackedChannels = 15,
        /// <summary>
        /// Prepare a transmission: a = sample rate MHz, b = bytes to buffer before keying up, c = enableAmp (0/1).
        /// Stops RX. Samples follow as <see cref="ProbeMessageType.TxData"/>; the radio starts once b bytes have
        /// arrived, on a <see cref="ProbeMessageType.TxIdle"/>, or on <see cref="StopTx"/>, whichever comes first.
        /// </summary>
        StartTx = 16,
        /// <summary>
        /// Send everything queued, flush, and return the radio to idle (amplifier off). Answered once the last sample
        /// has left the radio. Response message: the final status, "bytesRadiated;at:len,at:len,…" (underruns).
        /// </summary>
        StopTx = 17,
        /// <summary>
        /// Run the firmware frequency sweep on the probe and assemble it there: a = start MHz, b = stop MHz,
        /// c = FFT size | <see cref="ProbeOpFlags.SweepAmpFlag"/> when the RF amplifier is on. Stops RX (one stream at a time).
        /// The probe then sends <see cref="ProbeMessageType.SweepUpdate"/>s until <see cref="StopRx"/>. Response message:
        /// "startMHz;stopMHz;fftSize" as the probe normalized them.
        /// </summary>
        StartSweep = 18,
        /// <summary>Clears the running sweep's max-hold trace, peak "last seen" times and duty cycles.</summary>
        ResetSweepMaxHold = 19,
        /// <summary>
        /// Decode ADS-B on the phone at the tuning already set: c = link (1 = 1090 MHz Mode S, 2 = 978 MHz UAT) |
        /// <see cref="ProbeOpFlags.AdsbAmpFlag"/> when the RF amplifier should be on. Stops RX. The probe then sends
        /// <see cref="ProbeMessageType.AdsbBatch"/>es until <see cref="StopRx"/>.
        /// </summary>
        StartAdsbRx = 20,
        /// <summary>
        /// The desktop's settings for the packed channels the probe demodulates (asked for with audio in
        /// <see cref="SetPackedChannels"/>), replacing the previous: text = <see cref="RadioSignal.ListeningPost.PackedAudioControl.Format"/>.
        /// A channel with no setting yet is demodulated with the squelch on, unlisted and in mono.
        /// </summary>
        SetPackedAudioControls = 21,
        /// <summary>
        /// The desktop revoked this probe (Probes page > Revoke): the probe forgets the pairing, after it answers, and
        /// goes back to waiting for one. Older probes answer Unsupported and learn on their next link (401).
        /// </summary>
        Revoked = 22,
        /// <summary>
        /// The desktop's auto power-down setting for this link's radio: c = 0 keep it powered / 1 power an RTL-SDR down
        /// after a while without a stream (the probe's default). Other radios ignore it. Older probes answer Unsupported.
        /// </summary>
        SetPowerDownWhenIdle = 23,
    }

    internal static class ProbeOpFlags
    {
        /// <summary>Set in <see cref="ProbeOp.StartSweep"/>'s c when the RF amplifier should be on.</summary>
        public const int SweepAmpFlag = 1 << 20;

        /// <summary>Set in <see cref="ProbeOp.StartAdsbRx"/>'s c when the RF amplifier should be on.</summary>
        public const int AdsbAmpFlag = 1 << 20;
    }

    internal enum ProbeStatus : byte
    {
        Ok = 0,
        /// <summary>The radio cannot take the value (maps to <see cref="ArgumentOutOfRangeException"/>).</summary>
        OutOfRange = 1,
        /// <summary>The radio failed (maps to <see cref="IOException"/>: the client disconnects it).</summary>
        Failed = 2,
        Unsupported = 3,
    }

    /// <summary>Sample encoding of a <see cref="ProbeMessageType.Channel"/> block.</summary>
    public enum ProbeSampleFormat : byte
    {
        /// <summary>Interleaved signed 8-bit I/Q, the HackRF / .cs8 format.</summary>
        Cs8 = 1,

        /// <summary>
        /// Interleaved signed 16-bit little-endian I/Q, <see cref="ProbeSampleScale.Cs16Scale"/> counts per 8-bit step. What the probe sends: a
        /// channel filtered out of a much wider band has its noise far below one 8-bit step (200 kHz of 8 MHz: ~16 dB
        /// down), so rounding it to 8 bits would erase the noise floor and weak signals with it.
        /// </summary>
        Cs16 = 2,
    }

    public static class ProbeSampleScale
    {
        /// <summary>Cs16 counts per 8-bit (HackRF) step: the full 8-bit range fits with 7 bits below one step.</summary>
        public const float Cs16Scale = 128f;
    }

    /// <summary>
    /// Framed message I/O over a TCP socket or a WebSocket. Writes are serialized (the probe's response and data
    /// threads share the connection); reads belong to one thread. Both transports carry the same frame bytes.
    /// </summary>
    internal sealed class ProbeConnection : IDisposable
    {
        private readonly IProbeFrameLink _link;
        private readonly object _writeGate = new();
        private readonly MemoryStream _scratch = new();
        private readonly BinaryWriter _scratchWriter;
        private volatile bool _disposed;
        private long _bytesSent;

        /// <summary>A connection over a connected TCP socket (the probe's LAN listener, or a desktop dialing it).</summary>
        public ProbeConnection(Socket socket) : this(new SocketFrameLink(socket))
        {
        }

        /// <summary>A connection over an open WebSocket (the phone dialing the desktop's HTTPS address).</summary>
        public ProbeConnection(WebSocket webSocket, string remoteEndPoint) : this(new WebSocketFrameLink(webSocket, remoteEndPoint))
        {
        }

        internal ProbeConnection(IProbeFrameLink link)
        {
            _link = link;
            _scratchWriter = new BinaryWriter(_scratch, Encoding.UTF8, leaveOpen: true);
        }

        public string RemoteEndPoint => _link.RemoteEndPoint;

        /// <summary>Bytes sent so far, framing included (what the link carried).</summary>
        public long BytesSent => Interlocked.Read(ref _bytesSent);

        /// <summary>Sends one message: the body is written by <paramref name="writeBody"/>, then <paramref name="tail"/> appended as is.</summary>
        public void Send(ProbeMessageType type, Action<BinaryWriter>? writeBody, ReadOnlySpan<byte> tail = default)
        {
            lock (_writeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _scratch.SetLength(0);
                _scratchWriter.Write(0u); // body length, patched below
                _scratchWriter.Write((byte)type);
                writeBody?.Invoke(_scratchWriter);
                _scratchWriter.Flush();
                if (!tail.IsEmpty)
                    _scratch.Write(tail);
                int frameLength = (int)_scratch.Length;
                byte[] frame = _scratch.GetBuffer();
                BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(frameLength - ProbeProtocol.HeaderBytes));
                _link.Write(frame.AsMemory(0, frameLength));
                Interlocked.Add(ref _bytesSent, frameLength);
            }
        }

        /// <summary>
        /// Reads the next message. Throws <see cref="EndOfStreamException"/> when the peer closed the connection, and
        /// <see cref="InvalidDataException"/> for a malformed or oversized frame.
        /// </summary>
        public (ProbeMessageType Type, byte[] Body) Receive() => _link.Read();

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _link.Dispose();
            _scratchWriter.Dispose();
        }
    }

    /// <summary>Moves whole frames (u32 bodyLength, u8 type, body) over one transport.</summary>
    internal interface IProbeFrameLink : IDisposable
    {
        string RemoteEndPoint { get; }

        void Write(ReadOnlyMemory<byte> frame);

        (ProbeMessageType Type, byte[] Body) Read();
    }

    /// <summary>Frames back to back on a TCP stream.</summary>
    internal sealed class SocketFrameLink : IProbeFrameLink
    {
        private readonly Socket _socket;
        private readonly NetworkStream _stream;

        public SocketFrameLink(Socket socket)
        {
            _socket = socket;
            _socket.NoDelay = true;
            _socket.SendBufferSize = 1 << 20;
            _socket.ReceiveBufferSize = 1 << 20;
            _stream = new NetworkStream(socket, ownsSocket: true);
            RemoteEndPoint = socket.RemoteEndPoint?.ToString() ?? "?";
        }

        public string RemoteEndPoint { get; }

        public void Write(ReadOnlyMemory<byte> frame) => _stream.Write(frame.Span);

        public (ProbeMessageType Type, byte[] Body) Read()
        {
            Span<byte> header = stackalloc byte[ProbeProtocol.HeaderBytes];
            _stream.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length > ProbeProtocol.MaxBodyBytes)
                throw new InvalidDataException($"Probe message of {length} bytes exceeds the {ProbeProtocol.MaxBodyBytes}-byte limit.");
            var body = new byte[length];
            _stream.ReadExactly(body);
            return ((ProbeMessageType)header[4], body);
        }

        public void Dispose()
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            _stream.Dispose();
        }
    }

    /// <summary>
    /// One frame per binary WebSocket message. Large frames go out in 64 KB fragments, so no proxy on the way
    /// (Cloudflare, a reverse proxy) sees one huge WebSocket frame. The probe's threads are dedicated (no
    /// synchronization context), so blocking on the async API is safe here.
    /// </summary>
    internal sealed class WebSocketFrameLink : IProbeFrameLink
    {
        private const int FragmentBytes = 64 * 1024;
        private const int MaxFrameBytes = ProbeProtocol.HeaderBytes + ProbeProtocol.MaxBodyBytes;

        private readonly WebSocket _socket;
        private byte[] _receive = new byte[FragmentBytes];

        public WebSocketFrameLink(WebSocket socket, string remoteEndPoint)
        {
            _socket = socket;
            RemoteEndPoint = remoteEndPoint;
        }

        public string RemoteEndPoint { get; }

        public void Write(ReadOnlyMemory<byte> frame)
        {
            try
            {
                for (int offset = 0; offset < frame.Length; offset += FragmentBytes)
                {
                    int count = Math.Min(FragmentBytes, frame.Length - offset);
                    _socket.SendAsync(frame.Slice(offset, count), WebSocketMessageType.Binary, offset + count == frame.Length, CancellationToken.None)
                        .AsTask().GetAwaiter().GetResult();
                }
            }
            catch (WebSocketException ex)
            {
                throw new IOException($"The probe link is down: {ex.Message}", ex);
            }
        }

        public (ProbeMessageType Type, byte[] Body) Read()
        {
            int total = 0;
            try
            {
                while (true)
                {
                    if (total == _receive.Length)
                    {
                        if (total >= MaxFrameBytes)
                            throw new InvalidDataException($"Probe message exceeds the {ProbeProtocol.MaxBodyBytes}-byte limit.");
                        Array.Resize(ref _receive, Math.Min(_receive.Length * 2, MaxFrameBytes));
                    }
                    var result = _socket.ReceiveAsync(_receive.AsMemory(total), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new EndOfStreamException("The probe link was closed.");
                    if (result.MessageType != WebSocketMessageType.Binary)
                        throw new InvalidDataException("The probe link carries binary messages only.");
                    total += result.Count;
                    if (result.EndOfMessage)
                        break;
                }
            }
            catch (WebSocketException ex)
            {
                throw new IOException($"The probe link is down: {ex.Message}", ex);
            }
            if (total < ProbeProtocol.HeaderBytes)
                throw new InvalidDataException("Probe message shorter than its header.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(_receive);
            if (length != total - ProbeProtocol.HeaderBytes)
                throw new InvalidDataException($"Probe message says {length} bytes but carries {total - ProbeProtocol.HeaderBytes}.");
            return ((ProbeMessageType)_receive[4], _receive.AsSpan(ProbeProtocol.HeaderBytes, (int)length).ToArray());
        }

        public void Dispose()
        {
            // Abort ends a blocked receive on the reader thread at once; a close handshake would have to wait for a
            // send in flight on another thread. Either side treats the abort as the link ending.
            try { _socket.Abort(); } catch { }
            _socket.Dispose();
        }
    }
}
