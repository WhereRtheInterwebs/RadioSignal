using System.Linq;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="UsbTopology.Assess"/>: radios behind one hub, or on one controller (any port), share bandwidth worth
/// warning about. Radios on different controllers don't.
/// </summary>
public class UsbTopologyTests
{
    private static readonly UsbNode Xhci = new(@"PCI\VEN_8086&DEV_7AE0\3&11583659&0&A0", "Intel(R) USB 3.20 eXtensible Host Controller");
    private static readonly UsbNode Ehci = new(@"PCI\VEN_8086&DEV_1C26\3&11583659&0&E8", "Intel(R) 6 Series USB Enhanced Host Controller");
    private static readonly UsbNode Root = new(@"USB\ROOT_HUB30\4&2C8E9C2&0&0", "USB Root Hub (USB 3.0)");
    private static readonly UsbNode Root2 = new(@"USB\ROOT_HUB20\4&1A2B3C&0", "USB Root Hub");
    private static readonly UsbNode Hub = new(@"USB\VID_05E3&PID_0610\5&1D1C2F&0&7", "Generic USB Hub");

    private static UsbRadio Radio(string id, UsbNode controller, double mbps, params UsbNode[] hubs) =>
        new(id, id, new UsbPath(controller, hubs, "port 2"), mbps);

    [Fact]
    public void RadiosOnSeparatePortsOfOneController_StillShareItsUsb2Bandwidth()
    {
        var warning = Assert.Single(UsbTopology.Assess(new[]
        {
            Radio("hackrf:a", Xhci, 40, Root),
            Radio("hackrf:b", Xhci, 40, Root),
        }));
        Assert.True(warning.Severe);
        Assert.Contains("eXtensible Host Controller", warning.Message);
    }

    [Fact]
    public void RadiosOnDifferentControllers_AreFine()
    {
        Assert.Empty(UsbTopology.Assess(new[]
        {
            Radio("hackrf:a", Xhci, 40, Root),
            Radio("hackrf:b", Ehci, 40, Root2),
        }));
    }

    [Fact]
    public void RadiosBehindOneHub_ShareItsLink_AndTwoFastOnesAreSevere()
    {
        var calm = UsbTopology.Assess(new[]
        {
            Radio("rtlsdr:1", Xhci, 4.8, Root, Hub),
            Radio("rtlsdr:2", Xhci, 4.8, Root, Hub),
        });
        var warning = Assert.Single(calm);
        Assert.False(warning.Severe);
        Assert.Contains("Generic USB Hub", warning.Message);
        Assert.Equal(new[] { "rtlsdr:1", "rtlsdr:2" }, warning.RadioIds);

        var busy = UsbTopology.Assess(new[]
        {
            Radio("hackrf:a", Xhci, 40, Root, Hub),
            Radio("hackrf:b", Xhci, 40, Root, Hub),
        });
        Assert.True(Assert.Single(busy).Severe);
    }

    [Fact]
    public void RadiosOnOneUsb2Controller_ShareItsBus()
    {
        var path = new UsbPath(Ehci, new[] { Root2 }, null);
        Assert.True(path.IsUsb2Controller);
        Assert.Equal("Intel(R) 6 Series USB Enhanced Host Controller › port ?", path.ToString());

        var warning = Assert.Single(UsbTopology.Assess(new[]
        {
            Radio("hackrf:a", Ehci, 16, Root2),
            Radio("rtlsdr:1", Ehci, 4.8, Root2),
        }));
        Assert.Contains("Enhanced Host Controller", warning.Message);
        Assert.False(warning.Severe);
    }

    [Fact]
    public void ThePathReads_ControllerHubsAndPort_LeavingOutTheRootHub()
    {
        var path = new UsbPath(Xhci, new[] { Root, Hub }, "port 3");
        Assert.Equal(new[] { Hub }, path.ExternalHubs.ToArray());
        Assert.Equal("Intel(R) USB 3.20 eXtensible Host Controller › Generic USB Hub › port 3", path.ToString());
    }
}
