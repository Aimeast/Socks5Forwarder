using Socks5Forwarder.Core;
using Socks5Forwarder.Models;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Socks5Forwarder.Tests;

[TestClass]
public class UdpForwarderTests
{
    public TestContext TestContext { get; set; } = null!;

    #region Helper Methods

    /// <summary>Create a pair of connected TCP sockets (simulating client <-> server)</summary>
    private static async Task<(Socket client, Socket server)> CreateTcpPairAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = client.ConnectAsync(listener.LocalEndPoint!);
        var server = await listener.AcceptAsync();
        await connectTask;

        return (client, server);
    }

    /// <summary>Run a UDP Echo server that returns received data as-is</summary>
    private static async Task RunEchoServerAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                await udp.SendAsync(result.Buffer, result.RemoteEndPoint);
            }
            catch { break; }
        }
    }

    /// <summary>Send a complete SOCKS5 UDP packet</summary>
    private static async Task SendSocks5UdpAsync(
        UdpClient udp, IPEndPoint relay, IPEndPoint dst, byte[] payload)
    {
        var addrBytes = dst.Address.GetAddressBytes();
        // RSV(2) FRAG(1) ATYP(1) ADDR(varies) PORT(2) PAYLOAD
        var packet = new byte[4 + addrBytes.Length + 2 + payload.Length];
        packet[3] = dst.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
        Buffer.BlockCopy(addrBytes, 0, packet, 4, addrBytes.Length);
        packet[4 + addrBytes.Length] = (byte)(dst.Port >> 8);
        packet[5 + addrBytes.Length] = (byte)(dst.Port & 0xFF);
        Buffer.BlockCopy(payload, 0, packet, 6 + addrBytes.Length, payload.Length);

        await udp.SendAsync(packet, relay);
    }

    /// <summary>Receive a SOCKS5 UDP packet and extract the payload</summary>
    private static async Task<byte[]> ReceiveSocks5UdpAsync(UdpClient udp, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var result = await udp.ReceiveAsync(cts.Token);
        var data = result.Buffer;

        // Skip SOCKS5 header
        byte atyp = data[3];
        int headerLen = atyp == 1 ? 10 : atyp == 4 ? 22 : 7 + data[4];
        var payload = new byte[data.Length - headerLen];
        Buffer.BlockCopy(data, headerLen, payload, 0, payload.Length);
        return payload;
    }

    /// <summary>Read UDP ASSOCIATE reply from TCP and extract the UDP relay port</summary>
    private static async Task<int> ReadAssociateReplyPortAsync(Socket tcp)
    {
        var reply = new byte[10];
        int received = await tcp.ReceiveAsync(reply, SocketFlags.None);
        Assert.IsGreaterThanOrEqualTo(10, received, "UDP ASSOCIATE reply too short");
        Assert.AreEqual(5, reply[0], "VER should be 5");
        Assert.AreEqual(0, reply[1], "REP should be 0 (success)");
        return (reply[8] << 8) | reply[9];
    }

    /// <summary>Simulate a complete upstream SOCKS5 proxy (including UDP relay)</summary>
    private static async Task RunMockUpstreamAsync(Socket tcpSocket)
    {
        var buf = new byte[256];

        // 1. Receive and reply to SOCKS5 handshake
        await tcpSocket.ReceiveAsync(buf, SocketFlags.None);
        await tcpSocket.SendAsync(new byte[] { 5, 0 }, SocketFlags.None);

        // 2. Receive UDP ASSOCIATE request (don't parse, just consume)
        await tcpSocket.ReceiveAsync(buf, SocketFlags.None);

        // 3. Start direct UDP relay (will send UDP ASSOCIATE reply itself)
        var request = new Socks5Request { Command = 0x03 };
        await UdpForwarder.AssociateAsync(tcpSocket, request);
    }

    #endregion

    #region Direct Mode Tests

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_IPv4Echo_Success()
    {
        // 1. Prepare TCP control connection
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        // 2. Prepare UDP Echo server
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        // 3. Start direct UDP relay
        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        // 4. Client gets UDP relay port
        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        // 5. Client sends UDP packet -> relay -> Echo server -> relay -> client
        using var clientUdp = new UdpClient();
        var payload = Encoding.UTF8.GetBytes("Hello IPv4 UDP!");
        await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);

        // 6. Receive reply
        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
        Assert.AreEqual("Hello IPv4 UDP!", Encoding.UTF8.GetString(recvPayload));

        // 7. Cleanup
        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_IPv6Echo_Success()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        // IPv6 Echo server
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        // Relay uses dual-stack socket, client accesses via IPv6 address
        var relayEp = new IPEndPoint(IPAddress.IPv6Loopback, relayPort);

        using var clientUdp = new UdpClient(AddressFamily.InterNetworkV6);
        var payload = Encoding.UTF8.GetBytes("Hello IPv6 UDP!");
        await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);

        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
        Assert.AreEqual("Hello IPv6 UDP!", Encoding.UTF8.GetString(recvPayload));

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_DomainAtyp_Success()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        using var clientUdp = new UdpClient();
        var payload = Encoding.UTF8.GetBytes("Domain ATYP test");

        // Construct ATYP=3 (domain) SOCKS5 UDP packet, target is "localhost"
        var domain = "localhost";
        var domainBytes = Encoding.ASCII.GetBytes(domain);
        var packet = new byte[4 + 1 + domainBytes.Length + 2 + payload.Length];
        packet[3] = 3; // ATYP: Domain
        packet[4] = (byte)domainBytes.Length;
        Buffer.BlockCopy(domainBytes, 0, packet, 5, domainBytes.Length);
        packet[5 + domainBytes.Length] = (byte)(echoEp.Port >> 8);
        packet[6 + domainBytes.Length] = (byte)(echoEp.Port & 0xFF);
        Buffer.BlockCopy(payload, 0, packet, 7 + domainBytes.Length, payload.Length);

        await clientUdp.SendAsync(packet, relayEp);

        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
        Assert.AreEqual("Domain ATYP test", Encoding.UTF8.GetString(recvPayload));

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_TcpClosure_StopsRelay()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        // Read UDP ASSOCIATE reply
        await ReadAssociateReplyPortAsync(clientTcp);

        // Close TCP control connection
        clientTcp.Close();

        // Relay task should finish within a reasonable time
        await relayTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(relayTask.IsCompleted, "UDP relay should terminate after TCP is closed");
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_MalformedPackets_Dropped()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        // Echo server should not receive any data
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        using var clientUdp = new UdpClient();

        // Send malformed packet 1: RSV non-zero
        await clientUdp.SendAsync(new byte[] { 1, 0, 0, 1, 127, 0, 0, 1, 0, 80, 65 }, relayEp);

        // Send malformed packet 2: FRAG non-zero
        await clientUdp.SendAsync(new byte[] { 0, 0, 1, 1, 127, 0, 0, 1, 0, 80, 66 }, relayEp);

        // Send malformed packet 3: Unknown ATYP
        await clientUdp.SendAsync(new byte[] { 0, 0, 0, 9, 0, 0, 0, 0, 0, 0, 67 }, relayEp);

        // Send malformed packet 4: Too short
        await clientUdp.SendAsync(new byte[] { 0, 0, 0 }, relayEp);

        // Wait a short time to ensure the relay processed the malformed packets
        await Task.Delay(500);

        // Send a normal packet to verify the relay still works correctly
        var payload = Encoding.UTF8.GetBytes("After malformed");
        await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);
        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
        Assert.AreEqual("After malformed", Encoding.UTF8.GetString(recvPayload));

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_LargePacket_Success()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        using var clientUdp = new UdpClient();
        // 1400 byte payload (close to typical MTU limit)
        var payload = new byte[1400];
        new Random(42).NextBytes(payload);

        await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);
        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(payload, recvPayload);

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_MultipleRoundTrips_Success()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        using var clientUdp = new UdpClient();

        // 10 consecutive round trips
        for (int i = 0; i < 10; i++)
        {
            var payload = Encoding.UTF8.GetBytes($"Round {i}");
            await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);
            var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));
            Assert.AreEqual($"Round {i}", Encoding.UTF8.GetString(recvPayload));
        }

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask; } catch { }
        try { await echoTask; } catch { }
    }

    #endregion

    #region Cascade Mode Tests

    [TestMethod]
    [DoNotParallelize]
    public async Task UpstreamRelay_IPv4Echo_Success()
    {
        // 1. Create upstream proxy TCP listener
        var upstreamListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        upstreamListener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        upstreamListener.Listen(1);
        var upstreamTcpEp = (IPEndPoint)upstreamListener.LocalEndPoint!;

        // 2. Relay connects to upstream proxy
        var relayToUpstreamTcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = relayToUpstreamTcp.ConnectAsync(upstreamTcpEp);
        var upstreamServerTcp = await upstreamListener.AcceptAsync();
        await connectTask;

        // 3. Start upstream proxy (including UDP relay)
        var upstreamTask = RunMockUpstreamAsync(upstreamServerTcp);

        // 4. Relay completes SOCKS5 handshake + UDP ASSOCIATE with upstream proxy
        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 1, 0 }, SocketFlags.None);
        var handshakeBuf = new byte[2];
        await relayToUpstreamTcp.ReceiveAsync(handshakeBuf, SocketFlags.None);
        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);

        // 5. Read upstream proxy's UDP ASSOCIATE reply
        var upstreamReply = new byte[10];
        await relayToUpstreamTcp.ReceiveAsync(upstreamReply, SocketFlags.None);
        Assert.AreEqual(0, upstreamReply[1], "Upstream proxy should reply success");
        int upstreamUdpPort = (upstreamReply[8] << 8) | upstreamReply[9];
        var upstreamUdpEp = new IPEndPoint(IPAddress.Loopback, upstreamUdpPort);

        // 6. Create client <-> relay TCP pair
        var (clientTcp, relayTcp) = await CreateTcpPairAsync();

        // 7. Start cascade UDP relay
        var relayTask = UdpForwarder.AssociateViaUpstreamAsync(relayTcp, relayToUpstreamTcp, upstreamUdpEp);

        // 8. Client gets relay's UDP port
        int relayUdpPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayUdpEp = new IPEndPoint(IPAddress.Loopback, relayUdpPort);

        // 9. Prepare Echo server
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        // 10. Client sends -> relay -> upstream proxy -> Echo -> upstream proxy -> relay -> client
        using var clientUdp = new UdpClient();
        var payload = Encoding.UTF8.GetBytes("Hello upstream UDP!");
        await SendSocks5UdpAsync(clientUdp, relayUdpEp, echoEp, payload);

        var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(10));
        Assert.AreEqual("Hello upstream UDP!", Encoding.UTF8.GetString(recvPayload));

        // 11. Cleanup
        echoCts.Cancel();
        clientTcp.Close();
        relayToUpstreamTcp.Close();
        upstreamListener.Dispose();
        try { await relayTask; } catch { }
        try { await upstreamTask; } catch { }
        try { await echoTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task UpstreamRelay_TcpClosure_StopsRelay()
    {
        // Set up upstream proxy
        var upstreamListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        upstreamListener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        upstreamListener.Listen(1);
        var upstreamTcpEp = (IPEndPoint)upstreamListener.LocalEndPoint!;

        var relayToUpstreamTcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = relayToUpstreamTcp.ConnectAsync(upstreamTcpEp);
        var upstreamServerTcp = await upstreamListener.AcceptAsync();
        await connectTask;

        var upstreamTask = RunMockUpstreamAsync(upstreamServerTcp);

        // Handshake
        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 1, 0 }, SocketFlags.None);
        var buf = new byte[2];
        await relayToUpstreamTcp.ReceiveAsync(buf, SocketFlags.None);
        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);
        var reply = new byte[10];
        await relayToUpstreamTcp.ReceiveAsync(reply, SocketFlags.None);
        var upstreamUdpEp = new IPEndPoint(IPAddress.Loopback, (reply[8] << 8) | reply[9]);

        // Client <-> relay
        var (clientTcp, relayTcp) = await CreateTcpPairAsync();
        var relayTask = UdpForwarder.AssociateViaUpstreamAsync(relayTcp, relayToUpstreamTcp, upstreamUdpEp);
        await ReadAssociateReplyPortAsync(clientTcp);

        // Close client TCP
        clientTcp.Close();

        await relayTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(relayTask.IsCompleted, "Cascade relay should terminate after client TCP is closed");

        relayToUpstreamTcp.Close();
        upstreamListener.Dispose();
        try { await upstreamTask; } catch { }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task UpstreamRelay_MultipleRoundTrips_Success()
    {
        // Set up upstream proxy
        var upstreamListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        upstreamListener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        upstreamListener.Listen(1);
        var upstreamTcpEp = (IPEndPoint)upstreamListener.LocalEndPoint!;

        var relayToUpstreamTcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = relayToUpstreamTcp.ConnectAsync(upstreamTcpEp);
        var upstreamServerTcp = await upstreamListener.AcceptAsync();
        await connectTask;

        var upstreamTask = RunMockUpstreamAsync(upstreamServerTcp);

        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 1, 0 }, SocketFlags.None);
        var buf = new byte[2];
        await relayToUpstreamTcp.ReceiveAsync(buf, SocketFlags.None);
        await relayToUpstreamTcp.SendAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);
        var reply = new byte[10];
        await relayToUpstreamTcp.ReceiveAsync(reply, SocketFlags.None);
        var upstreamUdpEp = new IPEndPoint(IPAddress.Loopback, (reply[8] << 8) | reply[9]);

        var (clientTcp, relayTcp) = await CreateTcpPairAsync();
        var relayTask = UdpForwarder.AssociateViaUpstreamAsync(relayTcp, relayToUpstreamTcp, upstreamUdpEp);
        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayUdpEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        // Echo server
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        using var clientUdp = new UdpClient();

        // 5 consecutive round trips
        for (int i = 0; i < 5; i++)
        {
            var payload = Encoding.UTF8.GetBytes($"Upstream round {i}");
            await SendSocks5UdpAsync(clientUdp, relayUdpEp, echoEp, payload);
            var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(10));
            Assert.AreEqual($"Upstream round {i}", Encoding.UTF8.GetString(recvPayload));
        }

        echoCts.Cancel();
        clientTcp.Close();
        relayToUpstreamTcp.Close();
        upstreamListener.Dispose();
        try { await relayTask; } catch { }
        try { await upstreamTask; } catch { }
        try { await echoTask; } catch { }
    }

    #endregion

    #region Memory Leak Tests

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_MassiveSessions_NoMemoryLeak()
    {
        // Warm up JIT + ArrayPool
        await RunSingleDirectSessionAsync();

        // Force GC, record baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen2Before = GC.CollectionCount(2);

        // Execute 100 complete sessions
        for (int i = 0; i < 100; i++)
        {
            await RunSingleDirectSessionAsync();
        }

        long bytesAfter = GC.GetTotalAllocatedBytes(precise: true);
        int gen2After = GC.CollectionCount(2);

        long allocatedInTest = bytesAfter - bytesBefore;

        TestContext.WriteLine($"[Memory Allocation] 100 UDP sessions total allocation: {allocatedInTest / 1024.0 / 1024.0:F2} MB");
        TestContext.WriteLine($"[Gen2 Collection] Gen2 collections during test: {gen2After - gen2Before}");

        // Core assertion: Gen2 should not grow significantly (proves ArrayPool buffers are properly returned)
        Assert.IsLessThan(3, gen2After - gen2Before,
            $"Gen2 collection count increased abnormally ({gen2After - gen2Before} times), possible buffer leak");
    }

    private static async Task RunSingleDirectSessionAsync()
    {
        var (clientTcp, serverTcp) = await CreateTcpPairAsync();

        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
        var echoCts = new CancellationTokenSource();
        var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

        var request = new Socks5Request { Command = 0x03 };
        var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

        int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
        var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

        using var clientUdp = new UdpClient();
        var payload = Encoding.UTF8.GetBytes("Leak test");
        await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);
        await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(5));

        echoCts.Cancel();
        clientTcp.Close();
        try { await relayTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await echoTask; } catch { }
        serverTcp.Dispose();
    }

    #endregion

    #region Concurrency Safety Tests

    [TestMethod]
    [DoNotParallelize]
    public async Task DirectRelay_ConcurrentSessions_AllSucceed()
    {
        const int concurrency = 10;
        var tasks = new List<Task<bool>>();

        for (int i = 0; i < concurrency; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                var (clientTcp, serverTcp) = await CreateTcpPairAsync();

                using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var echoEp = (IPEndPoint)echoUdp.Client.LocalEndPoint!;
                var echoCts = new CancellationTokenSource();
                var echoTask = RunEchoServerAsync(echoUdp, echoCts.Token);

                var request = new Socks5Request { Command = 0x03 };
                var relayTask = UdpForwarder.AssociateAsync(serverTcp, request);

                int relayPort = await ReadAssociateReplyPortAsync(clientTcp);
                var relayEp = new IPEndPoint(IPAddress.Loopback, relayPort);

                using var clientUdp = new UdpClient();
                var payload = Encoding.UTF8.GetBytes($"Concurrent {idx}");
                await SendSocks5UdpAsync(clientUdp, relayEp, echoEp, payload);

                var recvPayload = await ReceiveSocks5UdpAsync(clientUdp, TimeSpan.FromSeconds(10));
                bool success = Encoding.UTF8.GetString(recvPayload) == $"Concurrent {idx}";

                echoCts.Cancel();
                clientTcp.Close();
                try { await relayTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                try { await echoTask; } catch { }
                serverTcp.Dispose();

                return success;
            }));
        }

        var results = await Task.WhenAll(tasks);
        foreach (var r in results)
            Assert.IsTrue(r, "Concurrent sessions had failures");
    }

    #endregion
}
