using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>A device in the USB tree: its Windows instance id and what Windows calls it.</summary>
    public sealed record UsbNode(string InstanceId, string Name);

    /// <summary>
    /// Where a radio is plugged in: its host controller, the hubs between that and the radio (the controller's root hub
    /// first), and the port, as Windows describes it ("Port_#0003.Hub_#0002").
    /// </summary>
    public sealed record UsbPath(UsbNode Controller, IReadOnlyList<UsbNode> Hubs, string? Port)
    {
        /// <summary>
        /// An older USB 2 controller (EHCI): all its ports share one 480 Mbit/s bus. A USB 3 (xHCI) controller gives each
        /// root port its own.
        /// </summary>
        public bool IsUsb2Controller =>
            Controller.Name.Contains("Enhanced", StringComparison.OrdinalIgnoreCase)
            || Controller.Name.Contains("EHCI", StringComparison.OrdinalIgnoreCase);

        /// <summary>The hubs past the controller's own root hub: each one is a single upstream link its radios share.</summary>
        public IEnumerable<UsbNode> ExternalHubs => Hubs.Where(h => !IsRootHub(h));

        internal static bool IsRootHub(UsbNode hub) => hub.InstanceId.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase);

        public override string ToString() =>
            string.Join(" › ", new[] { Controller.Name }.Concat(ExternalHubs.Select(h => h.Name)).Append(Port ?? "port ?"));
    }

    /// <summary>A radio's place in the USB tree and the data it moves now, for <see cref="UsbTopology.Assess"/>.</summary>
    public sealed record UsbRadio(string RadioId, string RadioName, UsbPath Path, double MegabytesPerSecond);

    /// <summary>A non-radio device in the USB tree: what it is called, a hint at its kind ("Camera"), and where it is plugged in.</summary>
    public sealed record UsbPeripheral(string InstanceId, string Name, string? Kind, UsbPath Path);

    /// <summary>A shared link that matters: the radios on it and what they move together.</summary>
    public sealed record UsbWarning(string Message, IReadOnlyList<string> RadioIds, double MegabytesPerSecond, bool Severe);

    /// <summary>
    /// Finds where each local radio is plugged in (Windows: the device tree from cfgmgr32) and judges shared links. A
    /// USB 2 device runs at most 480 Mbit/s, about 35-40 MB/s in practice, and a HackRF at 20 MSPS needs 40 MB/s. So
    /// radios behind one hub share that link (a real limit), while radios on separate root ports of a USB 3 controller
    /// each have their own.
    /// </summary>
    public static class UsbTopology
    {
        /// <summary>What one USB 2 link carries in practice, MB/s.</summary>
        public const double Usb2PracticalMBps = 38;

        /// <summary>True where <see cref="Locate"/> can work (Windows).</summary>
        public static bool IsSupported => OperatingSystem.IsWindows();

        /// <summary>
        /// Where <paramref name="host"/>'s radio is plugged in, or null when it isn't on this computer's USB (a probe),
        /// isn't found (not Windows, or the serial doesn't tell it apart), or the tree can't be read.
        /// </summary>
        public static UsbPath? Locate(RadioHost host)
        {
            ArgumentNullException.ThrowIfNull(host);
            if (!IsSupported)
                return null;
            var (vid, pids, serial) = host.Device switch
            {
                HackRfDevice hackrf => ("1D50", new[] { "6089", "604B", "CC15" }, hackrf.SerialNumber),
                RtlSdrDevice rtl => ("0BDA", new[] { "2838", "2832" }, rtl.UsbSerial),
                _ => ("", Array.Empty<string>(), ""),
            };
            if (pids.Length == 0 || string.IsNullOrEmpty(serial))
                return null;
            try
            {
                return WindowsUsb.Find(vid, pids, serial);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
            {
                Console.WriteLine($"[USB] Could not read the USB tree: {ex.Message}");
                return null;
            }
        }

        /// <summary>Every USB host controller on this computer, whether or not a radio is plugged into it (empty when unreadable).</summary>
        public static IReadOnlyList<UsbNode> Controllers()
        {
            if (!IsSupported)
                return Array.Empty<UsbNode>();
            try
            {
                return WindowsUsb.Controllers();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
            {
                Console.WriteLine($"[USB] Could not list the USB controllers: {ex.Message}");
                return Array.Empty<UsbNode>();
            }
        }

        /// <summary>
        /// Everything else plugged into the USB tree besides hubs and radios: one entry per physical device, with a name that
        /// isn't a generic driver title where Windows knows a better one. Empty when it can't be read.
        /// </summary>
        public static IReadOnlyList<UsbPeripheral> Peripherals()
        {
            if (!IsSupported)
                return Array.Empty<UsbPeripheral>();
            try
            {
                return WindowsUsb.Peripherals(new[] { ("1D50", new[] { "6089", "604B", "CC15" }), ("0BDA", new[] { "2838", "2832" }) });
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
            {
                Console.WriteLine($"[USB] Could not list the USB devices: {ex.Message}");
                return Array.Empty<UsbPeripheral>();
            }
        }

        /// <summary>Whether a controller's name marks it as an older USB 2 (EHCI) one.</summary>
        public static bool IsUsb2Controller(UsbNode controller) =>
            controller.Name.Contains("Enhanced", StringComparison.OrdinalIgnoreCase)
            || controller.Name.Contains("EHCI", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The shared links worth knowing about:
        /// <list type="bullet">
        /// <item>radios behind the same external hub (one USB 2 link between them);</item>
        /// <item>radios on the same controller, on any port (the radios are USB 2 devices, so they share its USB 2 bandwidth).</item>
        /// </list>
        /// A warning is severe when what the radios move together now is more than one USB 2 link carries.
        /// </summary>
        public static IReadOnlyList<UsbWarning> Assess(IEnumerable<UsbRadio> radios)
        {
            var list = radios.ToList();
            var warnings = new List<UsbWarning>();
            foreach (var hub in list.SelectMany(r => r.Path.ExternalHubs.Select(h => (Hub: h, Radio: r)))
                         .GroupBy(x => x.Hub.InstanceId, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1))
            {
                var on = hub.Select(x => x.Radio).DistinctBy(r => r.RadioId).ToList();
                if (on.Count < 2)
                    continue;
                double total = on.Sum(r => r.MegabytesPerSecond);
                warnings.Add(new UsbWarning(
                    $"{Names(on)} share {hub.First().Hub.Name}: one USB 2 link, about {Usb2PracticalMBps:0} MB/s between them ({total:0.#} MB/s now)",
                    on.Select(r => r.RadioId).ToList(), total, total > Usb2PracticalMBps));
            }
            // Every radio is a USB 2 device, so on any controller they all draw on its USB 2 bandwidth, even on separate
            // ports. Skipped where a hub already warned about exactly these radios.
            foreach (var controller in list.GroupBy(r => r.Path.Controller.InstanceId, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1))
            {
                var on = controller.ToList();
                var ids = on.Select(r => r.RadioId).ToList();
                if (warnings.Any(w => w.RadioIds.Count == ids.Count && !w.RadioIds.Except(ids).Any()))
                    continue;
                double total = on.Sum(r => r.MegabytesPerSecond);
                warnings.Add(new UsbWarning(
                    $"{Names(on)} share the USB controller {on[0].Path.Controller.Name}: separate ports, but one USB 2 bandwidth, about {Usb2PracticalMBps:0} MB/s between them ({total:0.#} MB/s now)",
                    ids, total, total > Usb2PracticalMBps));
            }
            return warnings;
        }

        private static string Names(IEnumerable<UsbRadio> radios)
        {
            var names = radios.Select(r => r.RadioName).ToList();
            return names.Count <= 2 ? string.Join(" and ", names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        }

        /// <summary>The device tree through cfgmgr32 (Windows only).</summary>
        private static class WindowsUsb
        {
            private const int CrSuccess = 0;
            private const uint FilterEnumerator = 0x1, FilterPresent = 0x100;
            private const uint DrpDeviceDesc = 0x1, DrpService = 0x5, DrpClass = 0x8, DrpFriendlyName = 0xD, DrpLocationInformation = 0xE;

            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_List_SizeW")]
            private static extern int CM_Get_Device_ID_List_Size(out uint length, string? filter, uint flags);

            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_ListW")]
            private static extern int CM_Get_Device_ID_List(string? filter, char[] buffer, uint length, uint flags);

            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
            private static extern int CM_Locate_DevNode(out uint devInst, string deviceId, uint flags);

            [DllImport("cfgmgr32.dll")]
            private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

            [DllImport("cfgmgr32.dll")]
            private static extern int CM_Get_Child(out uint child, uint devInst, uint flags);

            [DllImport("cfgmgr32.dll")]
            private static extern int CM_Get_Sibling(out uint sibling, uint devInst, uint flags);

            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_IDW")]
            private static extern int CM_Get_Device_ID(uint devInst, char[] buffer, int length, uint flags);

            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
            private static extern int CM_Get_DevNode_Registry_Property(uint devInst, uint property, out uint type, byte[]? buffer,
                ref uint length, uint flags);

            /// <summary>Every USB host controller present, found as the parent of each root hub.</summary>
            public static IReadOnlyList<UsbNode> Controllers()
            {
                var result = new List<UsbNode>();
                if (CM_Get_Device_ID_List_Size(out uint length, "USB", FilterEnumerator | FilterPresent) != CrSuccess || length == 0)
                    return result;
                var buffer = new char[length];
                if (CM_Get_Device_ID_List("USB", buffer, length, FilterEnumerator | FilterPresent) != CrSuccess)
                    return result;
                foreach (string id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)
                        || CM_Locate_DevNode(out uint hub, id, 0) != CrSuccess
                        || CM_Get_Parent(out uint parent, hub, 0) != CrSuccess)
                        continue;
                    string parentId = DeviceId(parent);
                    if (parentId.Length > 0 && !result.Any(c => c.InstanceId.Equals(parentId, StringComparison.OrdinalIgnoreCase)))
                        result.Add(new UsbNode(parentId, Property(parent, DrpFriendlyName) ?? Property(parent, DrpDeviceDesc) ?? parentId));
                }
                return result;
            }

            private static List<string> UsbDeviceIds()
            {
                if (CM_Get_Device_ID_List_Size(out uint length, "USB", FilterEnumerator | FilterPresent) != CrSuccess || length == 0)
                    return new List<string>();
                var buffer = new char[length];
                if (CM_Get_Device_ID_List("USB", buffer, length, FilterEnumerator | FilterPresent) != CrSuccess)
                    return new List<string>();
                return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
            }

            /// <summary>
            /// The things plugged into the USB tree that aren't hubs or the given radios: one entry per physical device (not
            /// per interface), named as helpfully as Windows allows.
            /// </summary>
            public static IReadOnlyList<UsbPeripheral> Peripherals(IReadOnlyCollection<(string Vid, string[] Pids)> radios)
            {
                var result = new List<UsbPeripheral>();
                foreach (string id in UsbDeviceIds())
                {
                    // USB\VID_046D&PID_085E\1234; interfaces of composite devices are USB\VID_046D&PID_085E&MI_00\...
                    var parts = id.Split('\\');
                    if (parts.Length != 3 || !parts[1].StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                        || parts[1].Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (radios.Any(r => r.Pids.Any(pid => parts[1].Equals($"VID_{r.Vid}&PID_{pid}", StringComparison.OrdinalIgnoreCase))))
                        continue;
                    if (CM_Locate_DevNode(out uint node, id, 0) != CrSuccess)
                        continue;
                    if ((Property(node, DrpService) ?? "").StartsWith("usbhub", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var path = PathOf(node);
                    if (path == null)
                        continue;
                    string name = Property(node, DrpFriendlyName) ?? Property(node, DrpDeviceDesc) ?? "";
                    if (IsGeneric(name))
                        name = BetterName(node, 3) ?? (name.Length > 0 ? $"{name} ({parts[1].Replace("&", " ")})" : parts[1].Replace("&", " "));
                    result.Add(new UsbPeripheral(id, name, Kinds(node), path));
                }
                return result;
            }

            private static readonly string[] GenericNames =
            {
                "USB Composite Device", "USB Input Device", "USB Mass Storage Device", "HID-compliant", "Unknown USB Device",
                "USB Device", "Generic", "USB Audio Device", "USB Video Device",
            };

            private static bool IsGeneric(string name) =>
                name.Length == 0 || GenericNames.Any(g => name.StartsWith(g, StringComparison.OrdinalIgnoreCase));

            /// <summary>The first non-generic name among a device's children, grandchildren and so on (a webcam's camera, a stick's disk).</summary>
            private static string? BetterName(uint node, int depth)
            {
                if (depth == 0)
                    return null;
                for (int hasChild = CM_Get_Child(out uint child, node, 0); hasChild == CrSuccess; hasChild = CM_Get_Sibling(out child, child, 0))
                {
                    string name = Property(child, DrpFriendlyName) ?? Property(child, DrpDeviceDesc) ?? "";
                    if (!IsGeneric(name))
                        return name;
                    if (BetterName(child, depth - 1) is { } deeper)
                        return deeper;
                }
                return null;
            }

            /// <summary>What it is, from the device classes of its interfaces: "Camera, Audio" ("USB" and plain HID leave nothing).</summary>
            private static string? Kinds(uint node)
            {
                var kinds = new List<string>();
                void Add(uint n)
                {
                    string? cls = Property(n, DrpClass);
                    string? label = cls?.ToLowerInvariant() switch
                    {
                        "camera" or "image" => "Camera",
                        "media" or "audioendpoint" => "Audio",
                        "keyboard" => "Keyboard",
                        "mouse" => "Mouse",
                        "diskdrive" or "scsiadapter" or "wpd" => "Storage",
                        "net" => "Network",
                        "ports" or "modem" => "Serial",
                        "bluetooth" => "Bluetooth",
                        "printer" => "Printer",
                        "hidclass" => "HID",
                        _ => null,
                    };
                    if (label != null && !kinds.Contains(label))
                        kinds.Add(label);
                }
                void Walk(uint n, int depth)
                {
                    for (int has = CM_Get_Child(out uint child, n, 0); has == CrSuccess; has = CM_Get_Sibling(out child, child, 0))
                    {
                        Add(child);
                        if (depth > 0)
                            Walk(child, depth - 1);
                    }
                }
                Add(node);
                Walk(node, 2);
                // A bare HID entry says little next to a real kind
                if (kinds.Count > 1)
                    kinds.Remove("HID");
                return kinds.Count == 0 ? null : string.Join(", ", kinds);
            }

            public static UsbPath? Find(string vid, string[] pids, string serial)
            {
                string? match = UsbDeviceIds().FirstOrDefault(id =>
                {
                    // USB\VID_1D50&PID_6089\0000000000000000F77C60DC299F6DC3
                    var parts = id.Split('\\');
                    return parts.Length == 3
                        && pids.Any(pid => parts[1].Equals($"VID_{vid}&PID_{pid}", StringComparison.OrdinalIgnoreCase))
                        && parts[2].Equals(serial, StringComparison.OrdinalIgnoreCase);
                });
                if (match == null || CM_Locate_DevNode(out uint node, match, 0) != CrSuccess)
                    return null;
                return PathOf(node);
            }

            private static UsbPath? PathOf(uint node)
            {
                string? port = Property(node, DrpLocationInformation);
                var hubs = new List<UsbNode>();
                uint current = node;
                while (CM_Get_Parent(out uint parent, current, 0) == CrSuccess)
                {
                    current = parent;
                    string id = DeviceId(current);
                    var named = new UsbNode(id, Property(current, DrpFriendlyName) ?? Property(current, DrpDeviceDesc) ?? id);
                    if (!id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase))
                    {
                        hubs.Reverse(); // root hub first
                        return new UsbPath(named, hubs, PortName(port));
                    }
                    hubs.Add(named);
                }
                return null;
            }

            private static string DeviceId(uint node)
            {
                var buffer = new char[512];
                return CM_Get_Device_ID(node, buffer, buffer.Length, 0) == CrSuccess ? new string(buffer).TrimEnd('\0') : "";
            }

            private static string? Property(uint node, uint property)
            {
                uint length = 0;
                CM_Get_DevNode_Registry_Property(node, property, out _, null, ref length, 0);
                if (length == 0)
                    return null;
                var bytes = new byte[length];
                if (CM_Get_DevNode_Registry_Property(node, property, out _, bytes, ref length, 0) != CrSuccess)
                    return null;
                string text = System.Text.Encoding.Unicode.GetString(bytes, 0, (int)length).TrimEnd('\0');
                return text.Length > 0 ? text : null;
            }

            /// <summary>"Port_#0003.Hub_#0002" → "port 3".</summary>
            private static string? PortName(string? location)
            {
                if (location == null)
                    return null;
                int at = location.IndexOf("Port_#", StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    return location;
                var digits = new string(location.Skip(at + 6).TakeWhile(char.IsDigit).ToArray());
                return int.TryParse(digits, out int n) ? $"port {n}" : location;
            }
        }
    }
}
