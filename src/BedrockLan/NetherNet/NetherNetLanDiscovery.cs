// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using BedrockLan.Internal;

namespace BedrockLan.NetherNet;

/// <summary>A signaling message a LAN client sent to one of our advertisements.</summary>
public sealed record NetherNetClientMessage(
    NetherNetLanDiscovery Hub,
    ulong AdvertisementId,
    ulong ClientId,
    IPEndPoint ClientEndPoint,
    string Data);

/// <summary>A message received for a relay id registered with <see cref="NetherNetLanDiscovery.RegisterRelay"/>.</summary>
public readonly record struct NetherNetRelayMessage(ulong RelayId, ulong SenderId, IPEndPoint From, string Data);

/// <summary>Handles signaling for one advertised NetherNet entry.</summary>
public interface INetherNetSignalHandler
{
    /// <summary>Called on the discovery receive loop; implementations must not block.</summary>
    void OnClientMessage(NetherNetClientMessage message);
}

/// <summary>
/// The NetherNet LAN discovery socket (UDP 7551). Answers client discovery requests with one response
/// per advertisement (each under its own network id) and routes signaling messages to handlers.
/// </summary>
public sealed class NetherNetLanDiscovery : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly LanLogger? _log;
    private readonly ConcurrentDictionary<ulong, Advertisement> _advertisements = new();
    private readonly ConcurrentDictionary<ulong, Action<NetherNetRelayMessage>> _relays = new();

    /// <summary>Clients whose discovery requests have been logged (once each, at debug level).</summary>
    private readonly ConcurrentDictionary<ulong, byte> _loggedRequesters = new();

    /// <summary>Wrapped messages already delivered, so retransmissions aren't handled twice.</summary>
    private readonly ConcurrentDictionary<(ulong Sender, ulong Session, ulong Sequence), DateTime> _seenWrapped = new();

    private int _wrappedDumps;
    private CancellationTokenSource? _cts;
    private Task? _task;

    public NetherNetLanDiscovery(IPEndPoint bind, LanLogger? log)
    {
        _socket = UdpSockets.Create(bind, reuseAddress: true, broadcast: true);
        _log = log;
    }

    public void AddAdvertisement(ulong networkId, string name, Func<byte[]?> serverData, INetherNetSignalHandler handler)
    {
        if (!_advertisements.TryAdd(networkId, new Advertisement(name, serverData, handler)))
        {
            throw new InvalidOperationException($"Network id {networkId} is already advertised.");
        }
    }

    public void RemoveAdvertisement(ulong networkId) => _advertisements.TryRemove(networkId, out _);

    /// <summary>Allocates a fresh network id whose incoming messages are delivered to <paramref name="handler"/>.</summary>
    public ulong RegisterRelay(Action<NetherNetRelayMessage> handler)
    {
        while (true)
        {
            var id = UdpSockets.RandomId();
            if (!_advertisements.ContainsKey(id) && _relays.TryAdd(id, handler))
            {
                return id;
            }
        }
    }

    public void UnregisterRelay(ulong relayId) => _relays.TryRemove(relayId, out _);

    public void SendMessage(ulong senderId, ulong recipientId, string data, IPEndPoint to) =>
        UdpSockets.TrySend(_socket, DiscoveryPacketCodec.EncodeMessage(senderId, recipientId, data), to, _log);

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => LoopAsync(token));
    }

    private async Task LoopAsync(CancellationToken token)
    {
        var buffer = new byte[65536];
        var any = UdpSockets.AnyEndPoint(_socket.AddressFamily);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;
            try
            {
                Handle(buffer.AsSpan(0, result.ReceivedBytes), remote);
            }
            catch (Exception ex)
            {
                _log.Debug($"NetherNet discovery: bad packet from {remote}: {ex.Message}");
            }
        }
    }

    private void Handle(ReadOnlySpan<byte> data, IPEndPoint remote)
    {
        if (!DiscoveryPacketCodec.TryDecode(data, out var packet) || packet is null)
        {
            _log.Debug($"NetherNet discovery: undecodable {data.Length}-byte packet from {remote}.");
            return;
        }

        // Ignore our own broadcasts/echoes.
        if (_advertisements.ContainsKey(packet.SenderId) || _relays.ContainsKey(packet.SenderId))
        {
            return;
        }

        switch (packet.Type)
        {
            case DiscoveryPacketType.Request:
                if (_loggedRequesters.TryAdd(packet.SenderId, 0))
                {
                    _log.Debug($"NetherNet discovery: client {packet.SenderId}@{remote} is looking for LAN games; answering for {_advertisements.Count} server(s).");
                }

                foreach (var (id, advertisement) in _advertisements)
                {
                    var serverData = advertisement.ServerData();
                    if (serverData is not null)
                    {
                        UdpSockets.TrySend(_socket, DiscoveryPacketCodec.EncodeResponse(id, serverData), remote, _log);
                    }
                }

                break;

            case DiscoveryPacketType.Message:
            {
                var (recipient, text) = DiscoveryPacketCodec.DecodeMessageBody(packet.Body);
                Deliver(recipient, packet.SenderId, remote, text);
                break;
            }

            case DiscoveryPacketType.Wrapped:
                HandleWrapped(packet, remote);
                break;

            case DiscoveryPacketType.Acknowledgement:
                break; // our messages go out as type 2, which isn't acknowledged

            case DiscoveryPacketType.Response:
                break; // another LAN host answering a client: not for us

            default:
                _log.Debug($"NetherNet discovery: packet type {(ushort)packet.Type} from {packet.SenderId}@{remote} ignored.");
                break;
        }
    }

    private void Deliver(ulong recipient, ulong sender, IPEndPoint remote, string text)
    {
        if (_advertisements.TryGetValue(recipient, out var advertisement))
        {
            if (text.Length > 0 && text != "Ping")
            {
                _log.Debug($"NetherNet [{advertisement.Name}] <- {sender}@{remote}: {Summarize(text)}");
            }

            advertisement.Handler.OnClientMessage(new NetherNetClientMessage(this, recipient, sender, remote, text));
        }
        else if (_relays.TryGetValue(recipient, out var relay))
        {
            relay(new NetherNetRelayMessage(recipient, sender, remote, text));
        }
        else
        {
            _log.Debug($"NetherNet discovery: message from {sender}@{remote} for unknown id {recipient} ({Summarize(text)}); ignored.");
        }
    }

    /// <summary>
    /// 1.26.70+ clients wrap their signaling in type-3 packets and retransmit each one until it's acknowledged (giving
    /// up, and dropping the connection, after about 3 seconds). Acknowledge every copy and deliver each message once.
    /// </summary>
    private void HandleWrapped(DiscoveryPacket packet, IPEndPoint remote)
    {
        if (!DiscoveryPacketCodec.TryDecodeWrapped(packet, out var message) || message is null)
        {
            // Unexpected layout: dump the first few so the format can be worked out from the log.
            if (Interlocked.Increment(ref _wrappedDumps) <= 5)
            {
                _log.Debug($"NetherNet discovery: wrapped packet from {packet.SenderId}@{remote} not understood ({packet.Body.Length} bytes, reserved {packet.Reserved}): {DiscoveryPacketCodec.Hex(packet.Body, 120)}");
            }

            return;
        }

        var ours = _advertisements.ContainsKey(message.RecipientId) || _relays.ContainsKey(message.RecipientId);
        if (ours)
        {
            // Every copy: a retransmission means the client missed the previous acknowledgement.
            UdpSockets.TrySend(_socket, DiscoveryPacketCodec.EncodeAcknowledgement(message.RecipientId, packet.SenderId, message.SessionId, message.Sequence), remote, _log);
        }

        if (!_seenWrapped.TryAdd((packet.SenderId, message.SessionId, message.Sequence), DateTime.UtcNow))
        {
            return; // a retransmission
        }

        _log.Debug($"NetherNet discovery: wrapped message {message.Sequence} from {packet.SenderId}@{remote}: {Summarize(message.Data)} ({message.Data.Length} chars, {message.Layout}){(ours ? "; acknowledged" : "")}.");

        if (_seenWrapped.Count > 512)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-2);
            foreach (var (key, seen) in _seenWrapped)
            {
                if (seen < cutoff)
                {
                    _seenWrapped.TryRemove(key, out _);
                }
            }
        }

        Deliver(message.RecipientId, packet.SenderId, remote, message.Data);
    }

    private static string Summarize(string text)
    {
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _socket.Dispose();
        if (_task is not null)
        {
            try
            {
                await _task.ConfigureAwait(false);
            }
            catch
            {
                // Shutting down.
            }
        }

        _cts?.Dispose();
    }

    private sealed record Advertisement(string Name, Func<byte[]?> ServerData, INetherNetSignalHandler Handler);
}
