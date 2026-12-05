using RadioSignal.Remote;
using Tmds.DBus.Protocol;

namespace RadioSignalProbe.Host;

/// <summary>
/// The Bluetooth LE setup service on BlueZ (Linux): registers a GATT application with the setup service
/// (<see cref="ProbeSetupGatt"/>) and an advertisement naming it, over the system D-Bus. Written requests are put back
/// together (<see cref="ProbeSetupAssembler"/>), answered by <see cref="ProbeSetupServer"/>, and the reply is left on the
/// reply characteristic with a notification. Needs the service's user in the <c>bluetooth</c> group.
/// </summary>
internal sealed class BlueZSetupGatt : IPathMethodHandler, IDisposable
{
    private const string BlueZ = "org.bluez";
    private const string Root = "/radiosignal";
    private const string AppPath = Root + "/setup";
    private const string ServicePath = AppPath + "/service0";
    private const string RequestPath = ServicePath + "/request";
    private const string ReplyPath = ServicePath + "/reply";
    private const string AdvertPath = Root + "/advert";

    private const string ObjectManager = "org.freedesktop.DBus.ObjectManager";
    private const string Properties = "org.freedesktop.DBus.Properties";
    private const string Introspectable = "org.freedesktop.DBus.Introspectable";
    private const string GattService = "org.bluez.GattService1";
    private const string GattCharacteristic = "org.bluez.GattCharacteristic1";
    private const string Advertisement = "org.bluez.LEAdvertisement1";

    private readonly ProbeSetupServer _server;
    private readonly string _adapterPath;
    private readonly Action<string> _log;
    private readonly ProbeSetupAssembler _assembler = new();
    private readonly object _gate = new();
    private DBusConnection? _bus;
    private byte[] _replyValue = ProbeSetupGatt.ReplyValue(0, ProbeSetupGatt.StateReady, ReadOnlySpan<byte>.Empty);
    private bool _notifying;

    public BlueZSetupGatt(ProbeSetupServer server, string adapter, Action<string> log)
    {
        _server = server;
        _adapterPath = "/org/bluez/" + adapter;
        _log = log;
    }

    public string Path => Root;

    public bool HandlesChildPaths => true;

    /// <summary>Connects to the system bus, powers the adapter, and registers the service and the advertisement.</summary>
    public async Task StartAsync()
    {
        var bus = new DBusConnection(DBusAddress.System!);
        await bus.ConnectAsync();
        _bus = bus;
        bus.AddMethodHandler(this);

        await bus.CallMethodAsync(SetProperty(bus, _adapterPath, "org.bluez.Adapter1", "Powered", VariantValue.Bool(true)));
        await bus.CallMethodAsync(Call(bus, _adapterPath, "org.bluez.GattManager1", "RegisterApplication", AppPath));
        await bus.CallMethodAsync(Call(bus, _adapterPath, "org.bluez.LEAdvertisingManager1", "RegisterAdvertisement", AdvertPath));
    }

    /// <summary>Completes when the bus connection drops (bluetoothd or D-Bus restarted, or <see cref="Dispose"/>).</summary>
    public Task<Exception?> Disconnected => _bus?.DisconnectedAsync() ?? Task.FromResult<Exception?>(null);

    private static MessageBuffer Call(DBusConnection bus, string path, string iface, string member, string objectPath)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(BlueZ, path, iface, member, "oa{sv}");
        writer.WriteObjectPath(objectPath);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        return writer.CreateMessage();
    }

    private static MessageBuffer SetProperty(DBusConnection bus, string path, string iface, string name, VariantValue value)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(BlueZ, path, Properties, "Set", "ssv");
        writer.WriteString(iface);
        writer.WriteString(name);
        writer.WriteVariant(value);
        return writer.CreateMessage();
    }

    // ---- The exported objects ------------------------------------------------------------------------------------------

    private static Dictionary<string, Dictionary<string, VariantValue>>? InterfacesOf(string path) => path switch
    {
        ServicePath => new()
        {
            [GattService] = new()
            {
                ["UUID"] = ProbeSetupGatt.ServiceUuid,
                ["Primary"] = VariantValue.Bool(true),
            },
        },
        RequestPath => new()
        {
            [GattCharacteristic] = new()
            {
                ["UUID"] = ProbeSetupGatt.RequestUuid,
                ["Service"] = VariantValue.ObjectPath(ServicePath),
                ["Flags"] = VariantValue.Array(new[] { "write" }),
            },
        },
        ReplyPath => new()
        {
            [GattCharacteristic] = new()
            {
                ["UUID"] = ProbeSetupGatt.ReplyUuid,
                ["Service"] = VariantValue.ObjectPath(ServicePath),
                ["Flags"] = VariantValue.Array(new[] { "read", "notify" }),
            },
        },
        AdvertPath => new()
        {
            [Advertisement] = new()
            {
                ["Type"] = "peripheral",
                ["ServiceUUIDs"] = VariantValue.Array(new[] { ProbeSetupGatt.ServiceUuid }),
                ["LocalName"] = ProbeSetupGatt.AdvertisedName,
            },
        },
        _ => null,
    };

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var request = context.Request;
        string path = request.PathAsString ?? "";
        string iface = request.InterfaceAsString ?? "";
        string member = request.MemberAsString ?? "";
        try
        {
            switch (iface, member)
            {
                case (ObjectManager, "GetManagedObjects") when path is AppPath or AdvertPath:
                    ReplyManagedObjects(context, path == AppPath ? new[] { ServicePath, RequestPath, ReplyPath } : new[] { AdvertPath });
                    break;
                case (Properties, "GetAll"):
                    ReplyGetAll(context, path, request.GetBodyReader().ReadString());
                    break;
                case (Properties, "Get"):
                    var reader = request.GetBodyReader();
                    string forIface = reader.ReadString(), name = reader.ReadString();
                    if (InterfacesOf(path)?.GetValueOrDefault(forIface)?.TryGetValue(name, out var value) == true)
                    {
                        using var writer = context.CreateReplyWriter("v");
                        writer.WriteVariant(value);
                        context.Reply(writer.CreateMessage());
                    }
                    else
                        context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"No property {name}");
                    break;
                case (Introspectable, "Introspect"):
                    ReplyIntrospect(context, path);
                    break;
                case (GattCharacteristic, "WriteValue") when path == RequestPath:
                    WriteValue(context);
                    break;
                case (GattCharacteristic, "ReadValue") when path == ReplyPath:
                    ReadValue(context);
                    break;
                case (GattCharacteristic, "StartNotify") when path == ReplyPath:
                    _notifying = true;
                    ReplyEmpty(context);
                    break;
                case (GattCharacteristic, "StopNotify") when path == ReplyPath:
                    _notifying = false;
                    ReplyEmpty(context);
                    break;
                case (Advertisement, "Release") when path == AdvertPath:
                    _log("Bluetooth: BlueZ released the advertisement.");
                    ReplyEmpty(context);
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
        }
        catch (Exception ex)
        {
            _log($"Bluetooth: {iface}.{member} on {path} failed: {ex.Message}");
            if (!context.ReplySent && !context.NoReplyExpected)
                context.ReplyError("org.bluez.Error.Failed", ex.Message);
        }
        return ValueTask.CompletedTask;
    }

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected)
            return;
        using var writer = context.CreateReplyWriter(null!);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyManagedObjects(MethodContext context, string[] paths)
    {
        using var writer = context.CreateReplyWriter("a{oa{sa{sv}}}");
        var objects = writer.WriteDictionaryStart();
        foreach (string path in paths)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteObjectPath(path);
            var interfaces = writer.WriteDictionaryStart();
            foreach (var (iface, properties) in InterfacesOf(path)!)
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString(iface);
                writer.WriteDictionary(properties);
            }
            writer.WriteDictionaryEnd(interfaces);
        }
        writer.WriteDictionaryEnd(objects);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyGetAll(MethodContext context, string path, string iface)
    {
        using var writer = context.CreateReplyWriter("a{sv}");
        writer.WriteDictionary(InterfacesOf(path)?.GetValueOrDefault(iface) ?? new Dictionary<string, VariantValue>());
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyIntrospect(MethodContext context, string path)
    {
        string children = path switch
        {
            Root => "<node name=\"setup\"/><node name=\"advert\"/>",
            AppPath => "<node name=\"service0\"/>",
            ServicePath => "<node name=\"request\"/><node name=\"reply\"/>",
            _ => "",
        };
        string interfaces = string.Concat((InterfacesOf(path)?.Keys ?? Enumerable.Empty<string>()).Select(i => $"<interface name=\"{i}\"/>"));
        if (path is AppPath or AdvertPath)
            interfaces += $"<interface name=\"{ObjectManager}\"/>";
        using var writer = context.CreateReplyWriter("s");
        writer.WriteString($"<!DOCTYPE node PUBLIC \"-//freedesktop//DTD D-BUS Object Introspection 1.0//EN\" " +
            $"\"http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd\"><node>{interfaces}{children}</node>");
        context.Reply(writer.CreateMessage());
    }

    // ---- The two characteristics ---------------------------------------------------------------------------------------

    private void WriteValue(MethodContext context)
    {
        var reader = context.Request.GetBodyReader();
        byte[] value = reader.ReadArrayOfByte();
        var options = reader.ReadDictionaryOfStringToVariantValue();
        int offset = options.TryGetValue("offset", out var o) ? o.GetUInt16() : 0;

        (byte Seq, byte[] Message)? request;
        lock (_gate)
            request = _assembler.Write(value, offset);
        ReplyEmpty(context);
        if (request is not { } whole)
            return;

        SetReply(ProbeSetupGatt.ReplyValue(whole.Seq, ProbeSetupGatt.StateWorking, ReadOnlySpan<byte>.Empty));
        _ = Task.Run(async () =>
        {
            byte[] reply = await _server.HandleAsync(whole.Message);
            SetReply(ProbeSetupGatt.ReplyValue(whole.Seq, ProbeSetupGatt.StateReady, reply));
        });
    }

    private void ReadValue(MethodContext context)
    {
        var options = context.Request.GetBodyReader().ReadDictionaryOfStringToVariantValue();
        int offset = options.TryGetValue("offset", out var o) ? o.GetUInt16() : 0;
        byte[] value;
        lock (_gate)
            value = _replyValue;
        if (offset > value.Length)
        {
            context.ReplyError("org.bluez.Error.InvalidOffset", "Offset past the end of the value");
            return;
        }
        using var writer = context.CreateReplyWriter("ay");
        writer.WriteArray(value.AsSpan(offset));
        context.Reply(writer.CreateMessage());
    }

    /// <summary>Puts a new value on the reply characteristic and notifies its first two bytes (seq, state).</summary>
    private void SetReply(byte[] value)
    {
        lock (_gate)
            _replyValue = value;
        if (!_notifying || _bus is not { } bus)
            return;
        using var writer = bus.GetMessageWriter();
        writer.WriteSignalHeader(null, ReplyPath, Properties, "PropertiesChanged", "sa{sv}as");
        writer.WriteString(GattCharacteristic);
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["Value"] = VariantValue.Array(value.AsSpan(0, 2).ToArray()) });
        writer.WriteArray(Array.Empty<string>());
        bus.TrySendMessage(writer.CreateMessage());
    }

    public void Dispose()
    {
        _bus?.Dispose();
        _bus = null;
    }
}
