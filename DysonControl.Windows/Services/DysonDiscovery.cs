using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DysonControl.Windows.Services.Mqtt;

namespace DysonControl.Windows.Services;

/// <summary>
/// Finds a device's address on the local network. Dyson devices announce
/// "_dyson_mqtt._tcp.local" over mDNS with the serial in the instance name;
/// when mDNS is blocked, a sweep of port 1883 with the device's own
/// credentials finds it instead.
/// </summary>
public static class DysonDiscovery
{
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    public static async Task<string?> FindAsync(string serial, string productType, string password, CancellationToken ct)
    {
        var viaMdns = await FindByMdnsAsync(serial, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (viaMdns is not null)
            return viaMdns;
        return await FindByScanAsync(serial, password, ct).ConfigureAwait(false);
    }

    /// <summary>Asks for the Dyson service and returns the address whose answer names this serial.</summary>
    public static async Task<string?> FindByMdnsAsync(string serial, TimeSpan wait, CancellationToken ct)
    {
        var needle = Encoding.ASCII.GetBytes(serial.ToUpperInvariant());
        var query = BuildPtrQuery("_dyson_mqtt._tcp.local");

        var sockets = new List<UdpClient>();
        try
        {
            foreach (var local in LocalIPv4Addresses())
            {
                try
                {
                    var udp = new UdpClient(new IPEndPoint(local.Address, 0));
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.Address.GetAddressBytes());
                    sockets.Add(udp);
                }
                catch (SocketException)
                {
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(wait);
            var found = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var listeners = sockets.Select(async udp =>
            {
                try
                {
                    // Sent twice: the first datagram on a cold Wi-Fi link is often lost.
                    await udp.SendAsync(query, MdnsGroup, timeout.Token).ConfigureAwait(false);
                    await Task.Delay(250, timeout.Token).ConfigureAwait(false);
                    await udp.SendAsync(query, MdnsGroup, timeout.Token).ConfigureAwait(false);
                    while (!timeout.IsCancellationRequested)
                    {
                        var result = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                        if (ContainsIgnoreCase(result.Buffer, needle))
                            found.TrySetResult(result.RemoteEndPoint.Address.ToString());
                    }
                }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
            }).ToList();

            var all = Task.WhenAll(listeners);
            var winner = await Task.WhenAny(found.Task, all).ConfigureAwait(false);
            timeout.Cancel();
            return winner == found.Task ? await found.Task.ConfigureAwait(false) : null;
        }
        finally
        {
            foreach (var udp in sockets)
                udp.Dispose();
        }
    }

    /// <summary>
    /// Tries every address on each local /24 that has port 1883 open, and
    /// keeps the one that accepts this device's credentials. Another MQTT
    /// broker (Home Assistant, say) refuses them, so it is not mistaken for the fan.
    /// </summary>
    public static async Task<string?> FindByScanAsync(string serial, string password, CancellationToken ct)
    {
        var candidates = new List<IPAddress>();
        foreach (var local in LocalIPv4Addresses())
        {
            if (local.PrefixLength < 16)
                continue;           // never sweep a huge network
            var bytes = local.Address.GetAddressBytes();
            for (int host = 1; host < 255; host++)
            {
                if (host == bytes[3]) continue;
                candidates.Add(new IPAddress([bytes[0], bytes[1], bytes[2], (byte)host]));
            }
        }

        using var throttle = new SemaphoreSlim(64);
        var open = new System.Collections.Concurrent.ConcurrentBag<IPAddress>();
        await Task.WhenAll(candidates.Select(async address =>
        {
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var tcp = new TcpClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(600));
                await tcp.ConnectAsync(address, 1883, timeout.Token).ConfigureAwait(false);
                open.Add(address);
            }
            catch { }
            finally
            {
                throttle.Release();
            }
        })).ConfigureAwait(false);

        foreach (var address in open)
        {
            ct.ThrowIfCancellationRequested();
            await using var client = new MiniMqttClient();
            try
            {
                await client.ConnectAsync(address.ToString(), 1883, $"dc-probe-{Guid.NewGuid():N}"[..20], serial, password,
                    TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                return address.ToString();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        return null;
    }

    private static IEnumerable<UnicastIPAddressInformation> LocalIPv4Addresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || !nic.SupportsMulticast)
                continue;

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork
                    && !address.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    yield return address;
            }
        }
    }

    private static byte[] BuildPtrQuery(string name)
    {
        var packet = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };   // one question
        foreach (var label in name.Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(Encoding.ASCII.GetBytes(label));
        }
        packet.Add(0);
        packet.AddRange([0x00, 0x0C]);          // PTR
        packet.AddRange([0x80, 0x01]);          // IN, unicast response wanted
        return packet.ToArray();
    }

    private static bool ContainsIgnoreCase(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && char.ToUpperInvariant((char)haystack[i + j]) == needle[j])
                j++;
            if (j == needle.Length)
                return true;
        }
        return false;
    }
}
