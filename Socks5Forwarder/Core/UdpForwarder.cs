using Socks5Forwarder.Models;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Socks5Forwarder.Core;

/// <summary>
/// SOCKS5 UDP relay forwarder.
/// Supports two modes:
///   1. Direct mode -- decapsulates the client SOCKS5 UDP packet and forwards directly to the target address,
///      re-encapsulates the reply before returning to the client
///   2. Cascade mode -- forwards the client SOCKS5 UDP packet as-is to the upstream proxy's UDP relay,
///      and returns the reply as-is
/// Uses ArrayPool for buffer reuse throughout, zero business exception storms.
/// </summary>
public static class UdpForwarder
{
    /// <summary>Maximum UDP datagram length (including SOCKS5 header)</summary>
    private const int BufferSize = 65535;

    // ========================== Public Entry Points ==========================

    /// <summary>
    /// Direct mode UDP relay: creates a local UDP socket, receives client SOCKS5 UDP packets,
    /// parses the header and forwards the payload directly to the target address;
    /// adds SOCKS5 header to the target reply before returning to the client.
    /// </summary>
    public static async Task AssociateAsync(Socket clientTcpSocket, Socks5Request request)
    {
        using var udpSocket = CreateDualModeUdpSocket();
        var localEp = (IPEndPoint)udpSocket.LocalEndPoint!;

        // Reply to client UDP ASSOCIATE success, BND.ADDR=0.0.0.0 means "use the TCP connection's peer IP"
        if (!await SendAssociateReplyAsync(clientTcpSocket, localEp.Port))
            return;

        await RunDirectRelayAsync(udpSocket, clientTcpSocket);
    }

    /// <summary>
    /// Cascade mode UDP relay: creates a local UDP socket to receive client packets,
    /// forwards them as-is to the upstream proxy's UDP relay address;
    /// the upstream proxy's reply is also forwarded as-is to the client.
    /// The SOCKS5 UDP header remains unchanged throughout the entire chain (zero-modification passthrough).
    /// </summary>
    /// <param name="clientTcpSocket">TCP control connection with the local client</param>
    /// <param name="upstreamTcpSocket">TCP control connection with the upstream proxy</param>
    /// <param name="upstreamUdpEp">UDP relay address returned by the upstream proxy</param>
    public static async Task AssociateViaUpstreamAsync(
        Socket clientTcpSocket,
        Socket upstreamTcpSocket,
        IPEndPoint upstreamUdpEp)
    {
        using var clientUdpSocket = CreateDualModeUdpSocket();
        var localEp = (IPEndPoint)clientUdpSocket.LocalEndPoint!;

        if (!await SendAssociateReplyAsync(clientTcpSocket, localEp.Port))
            return;

        // The upstream proxy may return 0.0.0.0:port, replace with the TCP connection's peer IP
        var actualUpstreamEp = ResolveUpstreamEndpoint(upstreamTcpSocket, upstreamUdpEp);

        await RunUpstreamRelayAsync(clientUdpSocket, clientTcpSocket, upstreamTcpSocket, actualUpstreamEp);
    }

    // ========================== Basic Utility Methods ==========================

    /// <summary>
    /// Create a dual-stack UDP socket (bind IPv6Any + DualMode), accepting both IPv4 and IPv6 datagrams.
    /// </summary>
    private static Socket CreateDualModeUdpSocket()
    {
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        socket.DualMode = true;
        socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        return socket;
    }

    /// <summary>
    /// Send UDP ASSOCIATE success reply to the client.
    /// ATYP=1 (IPv4), BND.ADDR=0.0.0.0, BND.PORT=local UDP port.
    /// </summary>
    private static async Task<bool> SendAssociateReplyAsync(Socket tcpSocket, int udpPort)
    {
        // VER=5, REP=0(Success), RSV=0, ATYP=1(IPv4), BND.ADDR=0.0.0.0, BND.PORT
        byte[] response = { 5, 0, 0, 1, 0, 0, 0, 0,
                            (byte)(udpPort >> 8), (byte)(udpPort & 0xFF) };
        try
        {
            await tcpSocket.SendAsync(response, SocketFlags.None);
            return true;
        }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// When the upstream proxy returns 0.0.0.0:port, replace with the TCP connection's peer IP.
    /// </summary>
    private static IPEndPoint ResolveUpstreamEndpoint(Socket upstreamTcp, IPEndPoint upstreamUdp)
    {
        if (upstreamUdp.Address.Equals(IPAddress.Any) ||
            upstreamUdp.Address.Equals(IPAddress.IPv6Any))
        {
            if (upstreamTcp.RemoteEndPoint is IPEndPoint tcpEp)
                return new IPEndPoint(tcpEp.Address, upstreamUdp.Port);
        }
        return upstreamUdp;
    }

    /// <summary>
    /// Thread-safe comparison of two IPEndPoints pointing to the same address.
    /// Handles normalization of IPv4-mapped IPv6 addresses.
    /// </summary>
    private static bool SameEndpoint(IPEndPoint a, IPEndPoint b)
    {
        if (a.Port != b.Port) return false;
        // Normalize IPv4-mapped IPv6 -> plain IPv4 before comparing
        var addrA = a.Address.IsIPv4MappedToIPv6 ? a.Address.MapToIPv4() : a.Address;
        var addrB = b.Address.IsIPv4MappedToIPv6 ? b.Address.MapToIPv4() : b.Address;
        return addrA.Equals(addrB);
    }

    // ========================== TCP Control Connection Monitoring ==========================

    /// <summary>
    /// Monitor the TCP control connection. RFC 1928 specifies: during UDP ASSOCIATE, TCP should remain open,
    /// once TCP is closed or data is received, immediately cancel the UDP relay.
    /// This method calls cts.Cancel() to terminate all async receives when TCP disconnects.
    /// </summary>
    private static async Task MonitorTcpControlAsync(Socket tcpSocket, CancellationTokenSource cts)
    {
        var buffer = new byte[16]; // Small buffer, only used to detect connection state
        try
        {
            // Block until: TCP closes (returns 0) / data received / cts cancelled (throws exception)
            await tcpSocket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            // Normal return -> TCP disconnected or client sent data, terminate relay
            cts.Cancel();
        }
        catch (OperationCanceledException)
        {
            // Relay side actively cancelled, no additional action needed
        }
        catch
        {
            // Socket exception -> TCP disconnected
            cts.Cancel();
        }
    }

    // ========================== Direct Relay ==========================

    /// <summary>
    /// Direct mode core loop: single socket simultaneously handles client->target and target->client bidirectional datagrams.
    /// Distinguishes datagram source by source address: matching clientEp is a client packet (with SOCKS5 header),
    /// non-matching is a target reply (raw data, needs SOCKS5 header added before returning to client).
    /// </summary>
    private static async Task RunDirectRelayAsync(Socket udpSocket, Socket clientTcpSocket)
    {
        using var cts = new CancellationTokenSource();
        var monitorTask = MonitorTcpControlAsync(clientTcpSocket, cts);

        IPEndPoint? clientEp = null;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                bool shouldBreak = false;
                try
                {
                    // Receive datagram (also get source address)
                    var recvEp = new IPEndPoint(IPAddress.IPv6Any, 0);
                    var result = await udpSocket.ReceiveFromAsync(
                        buffer.AsMemory(), SocketFlags.None, recvEp, cts.Token);

                    int received = result.ReceivedBytes;
                    if (result.RemoteEndPoint is not IPEndPoint sourceEp)
                        continue;

                    // Routing decision: determine datagram direction based on source address
                    bool fromClient = clientEp == null || SameEndpoint(sourceEp, clientEp);

                    if (fromClient)
                    {
                        // === Client -> Target ===
                        // First valid packet learns client address (must be a valid SOCKS5 UDP packet)
                        if (clientEp == null)
                        {
                            if (received < 4 || buffer[0] != 0 || buffer[1] != 0 || buffer[2] != 0)
                                continue; // Invalid packet, discard, don't learn address
                            clientEp = sourceEp;
                        }

                        await ProcessClientPacketDirectAsync(udpSocket, buffer, received, cts.Token);
                    }
                    else
                    {
                        // === Target -> Client ===
                        if (clientEp == null)
                            continue; // Haven't learned client address yet, can't relay back

                        await ProcessDestinationPacketDirectAsync(
                            udpSocket, buffer, received, sourceEp, clientEp);
                    }
                }
                catch (OperationCanceledException) { shouldBreak = true; }
                catch (SocketException) { /* Transient error, continue next round */ }
                catch (ObjectDisposedException) { shouldBreak = true; }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                if (shouldBreak) break;
            }
        }
        finally
        {
            cts.Cancel();
            try { await monitorTask; } catch { }
        }
    }

    /// <summary>
    /// Process client->target UDP packet: parse SOCKS5 UDP header, extract target address, forward raw payload.
    /// Supports ATYP=1(IPv4) / ATYP=3(Domain) / ATYP=4(IPv6).
    /// </summary>
    private static async Task ProcessClientPacketDirectAsync(
        Socket udpSocket, byte[] data, int length, CancellationToken ct)
    {
        // SOCKS5 UDP header: RSV(2) FRAG(1) ATYP(1) DST.ADDR(variable) DST.PORT(2) DATA(...)
        if (length < 4 || data[0] != 0 || data[1] != 0 || data[2] != 0)
            return; // RSV non-zero or FRAG non-zero -> discard (fragmentation not supported)

        byte atyp = data[3];
        IPEndPoint? dstEp = null;
        int headerLen;

        if (atyp == 1) // IPv4
        {
            if (length < 10) return;
            dstEp = new IPEndPoint(
                new IPAddress(new ReadOnlySpan<byte>(data, 4, 4)),
                (data[8] << 8) | data[9]);
            headerLen = 10;
        }
        else if (atyp == 4) // IPv6
        {
            if (length < 22) return;
            dstEp = new IPEndPoint(
                new IPAddress(new ReadOnlySpan<byte>(data, 4, 16)),
                (data[20] << 8) | data[21]);
            headerLen = 22;
        }
        else if (atyp == 3) // Domain name
        {
            if (length < 5) return;
            int domainLen = data[4];
            if (length < 5 + domainLen + 2) return;
            string domain = Encoding.ASCII.GetString(data, 5, domainLen);
            int port = (data[5 + domainLen] << 8) | data[6 + domainLen];

            // DNS resolution (prefer IPv4)
            IPAddress? ip = null;
            try
            {
                var ips = await Dns.GetHostAddressesAsync(domain, ct);
                ip = ips.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                   ?? ips.FirstOrDefault();
            }
            catch { }

            if (ip == null) return;
            dstEp = new IPEndPoint(ip, port);
            headerLen = 5 + domainLen + 2;
        }
        else return; // Unknown ATYP

        int payloadLen = length - headerLen;
        if (payloadLen <= 0) return;

        // Forward raw payload directly to target address
        try
        {
            await udpSocket.SendToAsync(
                new ReadOnlyMemory<byte>(data, headerLen, payloadLen),
                SocketFlags.None, dstEp);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Process target->client UDP packet: add SOCKS5 UDP header then forward to client.
    /// The address in the header is the target address (so the client knows the reply source).
    /// </summary>
    private static async Task ProcessDestinationPacketDirectAsync(
        Socket udpSocket, byte[] data, int length,
        IPEndPoint dstEp, IPEndPoint clientEp)
    {
        // Construct SOCKS5 UDP header: RSV(2) FRAG(1) ATYP(1) ADDR PORT
        byte[] addrBytes = dstEp.Address.GetAddressBytes();
        int headerLen = 4 + addrBytes.Length + 2;
        int totalLen = headerLen + length;

        byte[] sendBuf = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            sendBuf[0] = 0; // RSV
            sendBuf[1] = 0; // RSV
            sendBuf[2] = 0; // FRAG = 0 (no fragmentation)
            sendBuf[3] = dstEp.AddressFamily == AddressFamily.InterNetwork
                ? (byte)1   // ATYP: IPv4
                : (byte)4;  // ATYP: IPv6
            Buffer.BlockCopy(addrBytes, 0, sendBuf, 4, addrBytes.Length);
            sendBuf[4 + addrBytes.Length] = (byte)(dstEp.Port >> 8);
            sendBuf[5 + addrBytes.Length] = (byte)(dstEp.Port & 0xFF);
            Buffer.BlockCopy(data, 0, sendBuf, headerLen, length);

            await udpSocket.SendToAsync(
                new ReadOnlyMemory<byte>(sendBuf, 0, totalLen),
                SocketFlags.None, clientEp);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }

    // ========================== Cascade Relay ==========================

    /// <summary>
    /// Thread-safe reference holder (for sharing clientEp across Tasks).
    /// </summary>
    private sealed class RefHolder
    {
        public IPEndPoint? ClientEp;
    }

    /// <summary>
    /// Cascade mode core: uses two separate UDP sockets for client and upstream proxy respectively.
    /// Two concurrent receive loops: client->upstream proxy / upstream proxy->client, packets passed through as-is (SOCKS5 header unchanged).
    /// Simultaneously monitors TCP control connections on both ends, terminates relay when either disconnects.
    /// </summary>
    private static async Task RunUpstreamRelayAsync(
        Socket clientUdpSocket,
        Socket clientTcpSocket,
        Socket upstreamTcpSocket,
        IPEndPoint upstreamUdpEp)
    {
        // Create a separate UDP socket for the upstream proxy
        using var upstreamUdpSocket = CreateDualModeUdpSocket();
        using var cts = new CancellationTokenSource();

        // Monitor TCP control connections on both ends
        var clientMonitorTask = MonitorTcpControlAsync(clientTcpSocket, cts);
        var upstreamMonitorTask = MonitorTcpControlAsync(upstreamTcpSocket, cts);

        // Client address shared across Tasks
        var holder = new RefHolder();

        // === Task 1: Client -> Upstream Proxy ===
        var c2uTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    var recvEp = new IPEndPoint(IPAddress.IPv6Any, 0);
                    var result = await clientUdpSocket.ReceiveFromAsync(
                        buffer.AsMemory(), SocketFlags.None, recvEp, cts.Token);
                    int received = result.ReceivedBytes;
                    if (result.RemoteEndPoint is not IPEndPoint sourceEp)
                        continue;

                    // Validate SOCKS5 UDP header
                    if (received < 4 || buffer[0] != 0 || buffer[1] != 0 || buffer[2] != 0)
                        continue;

                    // First valid packet -> learn client address
                    if (Volatile.Read(ref holder.ClientEp) == null)
                        Volatile.Write(ref holder.ClientEp, sourceEp);
                    else if (!SameEndpoint(sourceEp, holder.ClientEp!))
                        continue; // Not a known client, discard

                    // Forward as-is to upstream proxy (SOCKS5 header preserved, upstream proxy parses it)
                    await upstreamUdpSocket.SendToAsync(
                        new ReadOnlyMemory<byte>(buffer, 0, received),
                        SocketFlags.None, upstreamUdpEp);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch { break; }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }, cts.Token);

        // === Task 2: Upstream Proxy -> Client ===
        var u2cTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    var recvEp = new IPEndPoint(IPAddress.IPv6Any, 0);
                    var result = await upstreamUdpSocket.ReceiveFromAsync(
                        buffer.AsMemory(), SocketFlags.None, recvEp, cts.Token);
                    int received = result.ReceivedBytes;

                    // Wait for client address to be ready
                    var ep = Volatile.Read(ref holder.ClientEp);
                    if (ep == null)
                        continue;

                    // Forward as-is to client (SOCKS5 header preserved, client parses it)
                    await clientUdpSocket.SendToAsync(
                        new ReadOnlyMemory<byte>(buffer, 0, received),
                        SocketFlags.None, ep);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch { break; }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }, cts.Token);

        // Wait for all tasks to complete (TCP disconnect -> cts.Cancel -> tasks exit)
        try
        {
            await Task.WhenAll(c2uTask, u2cTask, clientMonitorTask, upstreamMonitorTask);
        }
        finally
        {
            cts.Cancel();
        }
    }
}
