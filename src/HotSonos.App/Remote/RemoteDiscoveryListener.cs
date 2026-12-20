using System.Net;
using System.Net.Sockets;
using System.Text;
using HotSonos.App.Infrastructure;
using HotSonos.Remote.Protocol;

namespace HotSonos.App.Remote;

/// <summary>
/// Answers phone probes on the same LAN address as the HTTP listener.
/// A reply is the address and the HTTP port. The PIN stays on the Phone window.
/// Nothing is sent until a phone probes, so the LAN sees no idle discovery traffic.
/// </summary>
sealed class RemoteDiscoveryListener : IAsyncDisposable
{
    readonly CancellationTokenSource _cts = new();
    readonly Task _loop;

    public RemoteDiscoveryListener(string ip, int httpPort)
        : this(ip, httpPort, RemoteDiscovery.Port)
    {
    }

    internal RemoteDiscoveryListener(string ip, int httpPort, int udpPort)
    {
        _loop = Task.Run(() => LoopAsync(ip, httpPort, udpPort, _cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { await _loop.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("Phone discovery loop ended", ex); }
        _cts.Dispose();
    }

    static async Task LoopAsync(string ip, int httpPort, int udpPort, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.EnableBroadcast = true;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Parse(ip), udpPort));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Phone discovery could not bind {ip}:{udpPort}", ex);
            return;
        }

        AppLog.Info($"Phone discovery listening on {ip}:{udpPort} (replies to probes only)");
        var reply = Encoding.ASCII.GetBytes(RemoteDiscovery.BuildReply(ip, httpPort));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(result.Buffer);
                if (!RemoteDiscovery.IsProbe(text))
                    continue;
                await udp.SendAsync(reply, result.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                // Windows reports ICMP port-unreachable from an earlier reply as a
                // connection reset on the next receive. Keep listening.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                AppLog.Warn("Phone discovery packet failed", ex);
                try { await Task.Delay(500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
