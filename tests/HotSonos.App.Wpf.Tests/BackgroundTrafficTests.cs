using System.Net;
using System.Net.Sockets;
using System.Text;
using HotSonos.App.Remote;
using HotSonos.App.Services;
using HotSonos.Core.Models;
using HotSonos.Remote.Protocol;

namespace HotSonos.App.Wpf.Tests;

public class BackgroundPollCadenceTests
{
    [Theory]
    [InlineData(SonosTransportState.Playing)]
    [InlineData(SonosTransportState.Transitioning)]
    public void Gena_healthy_and_playing_polls_every_15s(SonosTransportState state) =>
        Assert.Equal(TimeSpan.FromSeconds(15), BackgroundPollCadence.NowPlayingPollInterval(true, state));

    [Theory]
    [InlineData(SonosTransportState.PausedPlayback)]
    [InlineData(SonosTransportState.Stopped)]
    [InlineData(SonosTransportState.Unknown)]
    [InlineData(null)]
    public void Gena_healthy_and_idle_polls_every_30s(SonosTransportState? state) =>
        Assert.Equal(TimeSpan.FromSeconds(30), BackgroundPollCadence.NowPlayingPollInterval(true, state));

    [Theory]
    [InlineData(SonosTransportState.Playing)]
    [InlineData(SonosTransportState.Stopped)]
    [InlineData(null)]
    public void Without_healthy_gena_polls_every_5s(SonosTransportState? state) =>
        Assert.Equal(TimeSpan.FromSeconds(5), BackgroundPollCadence.NowPlayingPollInterval(false, state));

    [Fact]
    public void Grouping_refresh_is_60s_with_gena_topology_and_15s_without()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), BackgroundPollCadence.GroupingRefreshInterval(true));
        Assert.Equal(TimeSpan.FromSeconds(15), BackgroundPollCadence.GroupingRefreshInterval(false));
    }

    [Fact]
    public void Grouping_refresh_runs_on_first_tick_then_waits_for_the_interval()
    {
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(BackgroundPollCadence.ShouldRefreshGrouping(t0, DateTime.MinValue, true));

        // 15s heartbeat ticks after a pull.
        Assert.False(BackgroundPollCadence.ShouldRefreshGrouping(t0.AddSeconds(15), t0, true));
        Assert.False(BackgroundPollCadence.ShouldRefreshGrouping(t0.AddSeconds(30), t0, true));
        Assert.False(BackgroundPollCadence.ShouldRefreshGrouping(t0.AddSeconds(45), t0, true));
        Assert.True(BackgroundPollCadence.ShouldRefreshGrouping(t0.AddSeconds(60), t0, true));

        // GENA topology off: every heartbeat tick, as before.
        Assert.True(BackgroundPollCadence.ShouldRefreshGrouping(t0.AddSeconds(15), t0, false));
    }
}

public class RemoteDiscoveryListenerTests
{
    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>A real LAN IPv4, so the listener has a /24 directed broadcast address to announce on.</summary>
    private static string? LanIpv4()
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                continue;
            if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                var b = a.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254)
                    continue;
                if (RemoteDiscovery.DirectedBroadcast(a.Address.ToString()) is not null)
                    return a.Address.ToString();
            }
        }

        return null;
    }

    private static UdpClient BindSniffer(int port)
    {
        var s = new UdpClient(AddressFamily.InterNetwork);
        s.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.EnableBroadcast = true;
        s.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        return s;
    }

    private static async Task<string?> ReceiveAsync(UdpClient udp, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            var result = await udp.ReceiveAsync(cts.Token);
            return Encoding.ASCII.GetString(result.Buffer);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (SocketException)
        {
            // ICMP port unreachable from an earlier send.
            return null;
        }
    }

    [Fact]
    public async Task Does_not_broadcast_on_its_own_and_still_answers_a_probe()
    {
        var ip = LanIpv4();
        Assert.NotNull(ip);
        var port = FreeUdpPort();

        // Shares the listener's port, so it hears anything the listener broadcasts to the /24.
        using var sniffer = BindSniffer(port);
        // Separate socket on its own port, like the phone's Find PC.
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        phone.EnableBroadcast = true;

        var listener = new RemoteDiscoveryListener(ip!, 42342, port);
        try
        {
            // The old loop announced every 2s. Nothing should arrive unsolicited.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var unsolicited = await ReceiveAsync(sniffer, deadline - DateTime.UtcNow);
                if (unsolicited is null)
                    break;
                Assert.Fail($"Unsolicited discovery packet: {unsolicited}");
            }

            var probe = Encoding.ASCII.GetBytes(RemoteDiscovery.Probe);
            string? reply = null;
            for (var attempt = 0; attempt < 5 && reply is null; attempt++)
            {
                await phone.SendAsync(probe, new IPEndPoint(IPAddress.Parse(ip!), port));
                reply = await ReceiveAsync(phone, TimeSpan.FromSeconds(1));
            }

            Assert.NotNull(reply);
            Assert.True(RemoteDiscovery.TryParseReply(reply, out var host, out var httpPort));
            Assert.Equal(ip, host);
            Assert.Equal(42342, httpPort);
        }
        finally
        {
            await listener.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ignores_packets_that_are_not_probes()
    {
        var port = FreeUdpPort();
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var listener = new RemoteDiscoveryListener("127.0.0.1", 42342, port);
        try
        {
            await Task.Delay(300);
            await phone.SendAsync(Encoding.ASCII.GetBytes("HS1 10.0.0.1 42342"), new IPEndPoint(IPAddress.Loopback, port));
            var noiseReply = await ReceiveAsync(phone, TimeSpan.FromMilliseconds(700));
            Assert.Null(noiseReply);

            // A real probe afterwards; its reply proves the listener is still up.
            string? reply = null;
            for (var attempt = 0; attempt < 5 && reply is null; attempt++)
            {
                await phone.SendAsync(Encoding.ASCII.GetBytes(RemoteDiscovery.Probe), new IPEndPoint(IPAddress.Loopback, port));
                reply = await ReceiveAsync(phone, TimeSpan.FromSeconds(1));
            }

            Assert.NotNull(reply);
            Assert.Equal(RemoteDiscovery.BuildReply("127.0.0.1", 42342), reply);
        }
        finally
        {
            await listener.DisposeAsync();
        }
    }
}
