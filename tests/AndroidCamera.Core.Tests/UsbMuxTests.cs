using System.Net;
using System.Net.Sockets;
using AndroidCamera.Core;
using AndroidCamera.Core.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

public class UsbMuxTests
{
    [Fact]
    public void PlistRoundTrip()
    {
        var input = new Dictionary<string, object?>
        {
            ["MessageType"] = "Connect",
            ["DeviceID"] = 7L,
            ["Flag"] = true,
            ["List"] = new List<object?> { "a<b", -3L, new Dictionary<string, object?> { ["k"] = "v" } },
        };
        var output = Assert.IsType<Dictionary<string, object?>>(Plist.Decode(Plist.Encode(input)));
        Assert.Equal(input.Keys.Order(), output.Keys.Order());
        Assert.Equal("Connect", output["MessageType"]);
        Assert.Equal(7L, output["DeviceID"]);
        Assert.Equal(true, output["Flag"]);
        var list = Assert.IsType<List<object?>>(output["List"]);
        Assert.Equal("a<b", list[0]);
        Assert.Equal(-3L, list[1]);
        Assert.Equal("v", ((Dictionary<string, object?>)list[2]!)["k"]);
    }

    [Fact]
    public void PlistDecodesAnAppleReply()
    {
        const string doc = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            	<key>DeviceList</key>
            	<array>
            		<dict>
            			<key>DeviceID</key><integer>3</integer>
            			<key>Properties</key>
            			<dict>
            				<key>ConnectionType</key><string>USB</string>
            				<key>DeviceID</key><integer>3</integer>
            				<key>SerialNumber</key><string>00008030-001</string>
            				<key>Blob</key><data>
            				AAEC
            				</data>
            				<key>Speed</key><real>480.0</real>
            			</dict>
            		</dict>
            	</array>
            </dict>
            </plist>
            """;
        var v = (Dictionary<string, object?>)Plist.Decode(System.Text.Encoding.UTF8.GetBytes(doc))!;
        var props = (Dictionary<string, object?>)((Dictionary<string, object?>)((List<object?>)v["DeviceList"]!)[0]!)["Properties"]!;
        Assert.Equal(3L, props["DeviceID"]);
        Assert.Equal(new byte[] { 0, 1, 2 }, props["Blob"]);
        Assert.Equal("480.0", props["Speed"]);
    }

    [Fact]
    public void PlistRejectsGarbage()
    {
        Assert.Throws<FormatException>(() => Plist.Decode("<nope/>"u8.ToArray()));
        Assert.Throws<FormatException>(() => Plist.Decode("not xml"u8.ToArray()));
    }

    /// <summary>Emulates usbmuxd with one USB iPhone whose port 8080 echoes data.</summary>
    private static string StartFakeMuxd(CancellationToken stop)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        stop.Register(listener.Stop);
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(stop); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using var _ = c;
                    var s = c.GetStream();
                    var req = await UsbMuxTunnel.ReceiveAsync(s, stop);
                    switch (req["MessageType"])
                    {
                        case "ListDevices":
                            await UsbMuxTunnel.SendAsync(s, 1, Plist.Encode(new Dictionary<string, object?>
                            {
                                ["DeviceList"] = new List<object?>
                                {
                                    new Dictionary<string, object?> { ["DeviceID"] = 1L, ["Properties"] = new Dictionary<string, object?> { ["ConnectionType"] = "Network", ["DeviceID"] = 1L } },
                                    new Dictionary<string, object?> { ["DeviceID"] = 5L, ["Properties"] = new Dictionary<string, object?> { ["ConnectionType"] = "USB", ["DeviceID"] = 5L } },
                                },
                            }), stop);
                            break;
                        case "Connect":
                            var ok = Equals(req["DeviceID"], 5L) && Equals(req["PortNumber"], 0x901fL); // 8080 big-endian
                            await UsbMuxTunnel.SendAsync(s, 1, Plist.Encode(new Dictionary<string, object?> { ["MessageType"] = "Result", ["Number"] = ok ? 0L : 3L }), stop);
                            if (ok) await s.CopyToAsync(s, stop);
                            break;
                    }
                });
            }
        });
        return listener.LocalEndpoint.ToString()!;
    }

    [Fact]
    public async Task IPhoneUsbTunnelEchoes()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var muxd = StartFakeMuxd(stop.Token);
        var url = StreamUrl.Parse("http://user:pw@172.20.10.1:8080/video");
        await using var tunnel = await UsbMuxTunnel.OpenAsync(url, muxd, NullLogger.Instance, stop.Token);
        var local = url.WithAuthority(tunnel.LocalEndPoint.Address.ToString(), tunnel.LocalEndPoint.Port);
        Assert.Equal("127.0.0.1", local.Host);
        Assert.Equal("/video", local.PathAndQuery);
        Assert.Equal("user", local.User);

        using var client = new TcpClient();
        await client.ConnectAsync(tunnel.LocalEndPoint, stop.Token);
        var s = client.GetStream();
        await s.WriteAsync("ping"u8.ToArray(), stop.Token);
        var buf = new byte[4];
        await s.ReadExactlyAsync(buf, stop.Token);
        Assert.Equal("ping", System.Text.Encoding.ASCII.GetString(buf));
    }

    [Fact]
    public async Task IPhoneUsbWithoutServiceReportsNoIPhone()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var addr = l.LocalEndpoint.ToString()!;
        l.Stop();
        var ex = await Assert.ThrowsAsync<CameraException>(() =>
            UsbMuxTunnel.OpenAsync(StreamUrl.Parse("http://h/"), addr, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(CameraError.NoIPhone, ex.Kind);
        Assert.StartsWith(Messages.NoIPhone, ex.Message);
    }
}
