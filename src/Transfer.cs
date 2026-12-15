using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class TransferPrompt
{
    internal readonly string Peer;
    internal readonly IPAddress Address;
    internal readonly string Check;
    internal TransferPrompt(string peer, IPAddress address, string check) { Peer = peer; Address = address; Check = check; }
}

internal static class Transfer
{
    // A fresh pair for each receive window and each outbound connection.
    private sealed class Keys : IDisposable
    {
        internal readonly byte[] Public = new byte[32];
        private readonly byte[] secret = new byte[32];
        internal readonly byte[] Read = new byte[32], Write = new byte[32];
        internal Keys() { Sodium.NewExchangeKeys(Public, secret); }
        internal void Connect(bool server, byte[] peer) { Sodium.Exchange(server, Public, secret, peer, Read, Write); }
        public void Dispose() { Sodium.Clear(secret); Sodium.Clear(Read); Sodium.Clear(Write); }
    }

    // The receiver public key is fixed by device selection. Commit to the
    // sender key before revealing the random receiver challenge.
    private static byte[] Hash(byte[] data)
    {
        using (var sha = SHA256.Create()) return sha.ComputeHash(data);
    }

    private static byte[] Tag(string purpose, byte[] challenge)
    {
        return VaultFormat.Join(Encoding.ASCII.GetBytes("KeyLib LAN v2 " + purpose), challenge);
    }

    private static void Write(Stream stream, byte[] key, byte[] challenge, string purpose, byte[] data)
    {
        byte[] nonce = Sodium.Random(Sodium.NonceBytes);
        Binary.WriteFrame(stream, VaultFormat.Join(nonce, Sodium.Encrypt(data, Tag(purpose, challenge), nonce, key)));
    }

    private static byte[] Read(Stream stream, byte[] key, byte[] challenge, string purpose, int max)
    {
        byte[] packet = Binary.ReadFrame(stream, max + Sodium.NonceBytes + Sodium.TagBytes);
        if (packet.Length < Sodium.NonceBytes + Sodium.TagBytes) throw new InvalidDataException();
        return Sodium.Decrypt(VaultFormat.Slice(packet, Sodium.NonceBytes, packet.Length - Sodium.NonceBytes),
            Tag(purpose, challenge), VaultFormat.Slice(packet, 0, Sodium.NonceBytes), key);
    }

    private static void Approve(TcpClient client, Keys keys, byte[] challenge, bool receiving, string expectedName,
        Func<TransferPrompt, Task<bool>> confirm, CancellationToken cancel)
    {
        var stream = client.GetStream();
        Write(stream, keys.Write, challenge, "name", Encoding.UTF8.GetBytes(Environment.MachineName));
        string peer = LanDevice.NameOf(Read(stream, keys.Read, challenge, "name", 128));
        if (peer == null || (!receiving && peer != expectedName)) throw new InvalidDataException("设备身份已变化。");
        string number;
        using (var hmac = new HMACSHA256(receiving ? keys.Read : keys.Write))
        {
            byte[] digest = hmac.ComputeHash(Tag("compare", challenge));
            number = (BitConverter.ToUInt32(digest, 0) % 1000000).ToString("D6");
        }
        cancel.ThrowIfCancellationRequested();
        var prompt = new TransferPrompt(peer, ((IPEndPoint)client.Client.RemoteEndPoint).Address, number);
        Task<bool> choice = confirm(prompt);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!choice.Wait(100, cancel))
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException();
            if (client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0) throw new EndOfStreamException();
        }
        if (!choice.Result) throw new OperationCanceledException();
        cancel.ThrowIfCancellationRequested();
        Write(stream, keys.Write, challenge, "accept", new byte[] { 1 });
        stream.ReadTimeout = 120000;
        var answer = Read(stream, keys.Read, challenge, "accept", 1);
        if (answer.Length != 1 || answer[0] != 1) throw new InvalidDataException();
        stream.ReadTimeout = 15000;
        cancel.ThrowIfCancellationRequested();
    }

    internal static async Task Send(LanDiscovery lan, LanDevice device, byte[] snapshot,
        Func<TransferPrompt, Task<bool>> confirm, CancellationToken cancel, Action approved = null)
    {
        cancel.ThrowIfCancellationRequested();
        if (!lan.Allows(device.EndPoint.Address)) throw new InvalidDataException("设备不在当前局域网。");
        using (var client = new TcpClient(AddressFamily.InterNetwork))
        using (cancel.Register(client.Close))
        {
            var connect = client.ConnectAsync(device.EndPoint.Address, device.EndPoint.Port);
            if (await Task.WhenAny(connect, Task.Delay(6000, cancel)).ConfigureAwait(false) != connect)
            {
                client.Close();
                cancel.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }
            await connect.ConfigureAwait(false);
            await Task.Run(() =>
            {
                using (var keys = new Keys())
                using (var stream = client.GetStream())
                using (var deadline = new Timer(_ => client.Close(), null, 150000, -1))
                {
                    stream.ReadTimeout = stream.WriteTimeout = 10000;
                    keys.Connect(false, device.PublicKey);
                    Binary.WriteFrame(stream, Hash(keys.Public));
                    byte[] challenge = Binary.ReadFrame(stream, 32);
                    if (challenge.Length != 32) throw new InvalidDataException();
                    Binary.WriteFrame(stream, keys.Public);
                    Approve(client, keys, challenge, false, device.Name, confirm, cancel);
                    if (approved != null) approved();
                    Write(stream, keys.Write, challenge, "backup", snapshot);
                    var receipt = Read(stream, keys.Read, challenge, "receipt", 32);
                    if (!Sodium.Equal(Hash(snapshot), receipt)) throw new CryptographicException("备份回执无效。");
                }
            }, cancel).ConfigureAwait(false);
        }
    }

    private static void ObserveShutdown(Task responder)
    {
        responder.ContinueWith(task => task.Exception.Handle(error => true),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    internal static async Task Receive(LanDiscovery lan, string path, Func<TransferPrompt, Task<bool>> confirm,
        CancellationToken cancel, bool replace = false, Action approved = null)
    {
        cancel.ThrowIfCancellationRequested();
        var listener = new TcpListener(lan.BindAddress, 0) { ExclusiveAddressUse = true };
        using (var keys = new Keys())
        using (var discovery = lan.OpenResponder())
        {
            listener.Start(1);
            try
            {
                using (cancel.Register(listener.Stop))
                using (cancel.Register(discovery.Close))
                {
                    var replies = lan.Respond(discovery, ((IPEndPoint)listener.LocalEndpoint).Port, keys.Public);
                    TcpClient client;
                    try
                    {
                        while (true)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var accept = listener.AcceptTcpClientAsync();
                            if (await Task.WhenAny(accept, replies).ConfigureAwait(false) == replies)
                                await replies.ConfigureAwait(false);
                            client = await accept.ConfigureAwait(false);
                            if (lan.Allows(((IPEndPoint)client.Client.RemoteEndPoint).Address)) break;
                            client.Close();
                        }
                    }
                    finally
                    {
                        listener.Stop();
                        discovery.Close();
                        // Closing a pending UDP read faults its task after TCP takes over.
                        ObserveShutdown(replies);
                    }
                    using (client)
                    using (cancel.Register(client.Close))
                    {
                        await Task.Run(() =>
                        {
                            using (var stream = client.GetStream())
                            using (var deadline = new Timer(_ => client.Close(), null, 150000, -1))
                            {
                                stream.ReadTimeout = stream.WriteTimeout = 10000;
                                byte[] commitment = Binary.ReadFrame(stream, 32);
                                byte[] challenge = Sodium.Random(32);
                                Binary.WriteFrame(stream, challenge);
                                byte[] sender = Binary.ReadFrame(stream, 32);
                                if (!Sodium.Equal(commitment, Hash(sender))) throw new InvalidDataException();
                                keys.Connect(true, sender);
                                Approve(client, keys, challenge, true, null, confirm, cancel);
                                if (approved != null) approved();
                                byte[] snapshot = Read(stream, keys.Read, challenge, "backup", VaultFormat.Limit);
                                VaultFormat.Salt(snapshot);
                                cancel.ThrowIfCancellationRequested();
                                VaultFormat.WriteAtomic(path, snapshot, replace);
                                // The file exists even if the sender disconnects during the acknowledgement.
                                try { Write(stream, keys.Write, challenge, "receipt", Hash(snapshot)); }
                                catch (IOException) { }
                                catch (ObjectDisposedException) { }
                            }
                        }, cancel).ConfigureAwait(false);
                    }
                }
            }
            finally { listener.Stop(); }
        }
    }
}
