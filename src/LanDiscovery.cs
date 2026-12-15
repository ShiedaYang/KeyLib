using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class LanDevice
{
    internal readonly string Name;
    internal readonly IPEndPoint EndPoint;
    internal readonly byte[] PublicKey;

    internal LanDevice(string name, IPEndPoint endpoint, byte[] publicKey)
    {
        Name = name;
        EndPoint = endpoint;
        PublicKey = publicKey;
    }

    internal static string NameOf(byte[] bytes)
    {
        if (bytes.Length < 1 || bytes.Length > 128) return null;
        string name = Encoding.UTF8.GetString(bytes);
        if (name.Length > 63 || !name.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')) return null;
        return name;
    }

    public override string ToString() { return Name + "      " + EndPoint.Address; }
}

// Only receivers currently open in KeyLib answer a versioned, nonce-bound query.
// Each reply is sent directly to the requesting socket. No address sweep or remote service.
internal sealed class LanDiscovery
{
    private const int Port = 42763;
    private static readonly byte[] Query = Encoding.ASCII.GetBytes("KeyLib/2 find ");
    private static readonly byte[] Reply = Encoding.ASCII.GetBytes("KeyLib/2 here ");
    private readonly Link[] links;
    private readonly bool test;
    internal readonly IPAddress BindAddress;
    internal int DiscoveryPort { get; private set; }

    private sealed class Link
    {
        internal IPAddress Address, Broadcast;
        internal byte[] Mask;
        internal bool Local(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] a = Address.GetAddressBytes(), b = address.GetAddressBytes();
            for (int i = 0; i < 4; i++) if ((a[i] & Mask[i]) != (b[i] & Mask[i])) return false;
            return true;
        }
    }

    internal LanDiscovery(bool loopbackTest = false)
    {
        test = loopbackTest;
        BindAddress = test ? IPAddress.Loopback : IPAddress.Any;
        DiscoveryPort = test ? 0 : Port;
        if (test)
        {
            links = new[] { new Link { Address = IPAddress.Loopback, Broadcast = IPAddress.Loopback,
                Mask = new byte[] {255, 255, 255, 255} } };
            return;
        }
        var active = new List<Link>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                (adapter.NetworkInterfaceType != NetworkInterfaceType.Ethernet &&
                 adapter.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 &&
                 adapter.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet)) continue;
            foreach (var item in adapter.GetIPProperties().UnicastAddresses)
            {
                if (!Private(item.Address) || item.IPv4Mask == null) continue;
                byte[] mask = item.IPv4Mask.GetAddressBytes(), broadcast = item.Address.GetAddressBytes();
                if (mask.All(b => b == 255) || mask[0] != 255) continue;
                for (int i = 0; i < 4; i++) broadcast[i] = (byte)(broadcast[i] | (255 - mask[i]));
                var endpoint = new IPAddress(broadcast);
                if (Private(endpoint)) active.Add(new Link {Address = item.Address, Mask = mask, Broadcast = endpoint});
            }
        }
        links = active.ToArray();
        if (links.Length == 0) throw new InvalidOperationException("未连接可用的局域网。");
    }

    private static bool Private(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] a = address.GetAddressBytes();
        return a[0] == 10 || (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 192 && a[1] == 168);
    }

    internal bool Allows(IPAddress address)
    {
        if (test) return address.Equals(IPAddress.Loopback);
        return Private(address) && !links.Any(link => link.Address.Equals(address) || link.Broadcast.Equals(address))
            && links.Any(link => link.Local(address));
    }

    internal UdpClient OpenResponder()
    {
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Client.Bind(new IPEndPoint(BindAddress, DiscoveryPort));
            DiscoveryPort = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
            return socket;
        }
        catch { socket.Close(); throw; }
    }

    internal async Task Respond(UdpClient socket, int port, byte[] publicKey)
    {
        byte[] identity = VaultFormat.Join(new[] { (byte)(port >> 8), (byte)port }, publicKey, Encoding.UTF8.GetBytes(Environment.MachineName));
        while (true)
        {
            UdpReceiveResult request = await socket.ReceiveAsync().ConfigureAwait(false);
            if (!Allows(request.RemoteEndPoint.Address) || request.Buffer.Length != Query.Length + 16 ||
                !request.Buffer.Take(Query.Length).SequenceEqual(Query)) continue;
            byte[] answer = VaultFormat.Join(Reply, VaultFormat.Slice(request.Buffer, Query.Length, 16), identity);
            await socket.SendAsync(answer, answer.Length, request.RemoteEndPoint).ConfigureAwait(false);
        }
    }

    internal async Task<LanDevice[]> Find(CancellationToken cancel)
    {
        var batches = await Task.WhenAll(links.Select(link => Task.Run(() => FindOn(link, cancel), cancel))).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return batches.SelectMany(list => list).GroupBy(item => Convert.ToBase64String(item.PublicKey))
            .Select(group => group.First()).OrderBy(item => item.Name).ToArray();
    }

    private List<LanDevice> FindOn(Link link, CancellationToken cancel)
    {
        var found = new List<LanDevice>();
        var nonce = Sodium.Random(16);
        var request = VaultFormat.Join(Query, nonce);
        var expected = VaultFormat.Join(Reply, nonce);
        try
        {
            using (var socket = new UdpClient(new IPEndPoint(link.Address, 0)))
            using (cancel.Register(socket.Close))
            {
                socket.EnableBroadcast = true;
                socket.Send(request, request.Length, new IPEndPoint(link.Broadcast, DiscoveryPort));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (found.Count < 64 && clock.ElapsedMilliseconds < 750 && !cancel.IsCancellationRequested)
                {
                    socket.Client.ReceiveTimeout = Math.Max(1, 750 - (int)clock.ElapsedMilliseconds);
                    IPEndPoint source = null;
                    var data = socket.Receive(ref source);
                    int start = expected.Length;
                    if (data.Length <= start + 34 || data.Length > start + 162 ||
                        !link.Local(source.Address) || !Allows(source.Address) || !data.Take(start).SequenceEqual(expected)) continue;
                    int port = data[start] * 256 + data[start + 1];
                    var name = LanDevice.NameOf(data.Skip(start + 34).ToArray());
                    if (port < 1024 || name == null) continue;
                    found.Add(new LanDevice(name, new IPEndPoint(source.Address, port), VaultFormat.Slice(data, start + 2, 32)));
                    if (test) break;
                }
            }
        }
        catch (SocketException) { /* Timeout or disconnected interface. Other interfaces may still reply. */ }
        catch (ObjectDisposedException) { if (!cancel.IsCancellationRequested) throw; }
        return found;
    }
}
