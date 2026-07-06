using Microsoft.Extensions.Logging;
using Socks5Forwarder.Core;
using Socks5Forwarder.Models;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Socks5Forwarder.Routing;

public class UpstreamForwarder(UpstreamConfig upstreamConfig, ILogger<UpstreamForwarder> logger)
{
    private readonly UpstreamConfig _upstreamConfig = upstreamConfig;
    private readonly ILogger<UpstreamForwarder> _logger = logger;

    private static readonly byte[] Socks5HandshakeInit = { 0x05, 0x01, 0x00 };

    public async Task ForwardToUpstreamAsync(Socket clientSocket, Socks5Request request)
    {
        // UDP ASSOCIATE -> cascade forwarding
        if (request.Command == 0x03)
        {
            await ForwardUdpToUpstreamAsync(clientSocket, request);
            return;
        }

        // Only support TCP CONNECT
        if (request.Command != 0x01)
        {
            await Socks5Protocol.SendReplyAsync(clientSocket, 0x07); // Unsupported command
            clientSocket.Dispose();
            return;
        }

        await ForwardTcpToUpstreamAsync(clientSocket, request);
    }

    private async Task ForwardTcpToUpstreamAsync(Socket clientSocket, Socks5Request request)
    {
        Socket? upstreamSocket = null;
        try
        {
            // 1. Connect to upstream proxy server
            //    If the Host itself is an IP string, connect directly using the IP
            if (IPAddress.TryParse(_upstreamConfig.Host, out var upstreamIp))
            {
                upstreamSocket = new Socket(upstreamIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await upstreamSocket.ConnectAsync(upstreamIp, _upstreamConfig.Port);
            }
            else
            {
                // Dual-stack IPv6 Socket allows the underlying layer to attempt both IPv4 and IPv6 addresses simultaneously.
                // .NET 11 will natively support Happy Eyeballs.
                upstreamSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                upstreamSocket.DualMode = true;
                await upstreamSocket.ConnectAsync(_upstreamConfig.Host, _upstreamConfig.Port);
            }

            _logger.LogDebug("Connected to upstream proxy {Host}:{Port}", _upstreamConfig.Host, _upstreamConfig.Port);

            // 2. SOCKS5 handshake with upstream proxy
            await upstreamSocket.SendAsync(Socks5HandshakeInit.AsMemory(), SocketFlags.None);
            var buffer = new byte[512];
            int received = await upstreamSocket.ReceiveAsync(buffer, SocketFlags.None);
            if (received < 2 || buffer[0] != 0x05 || buffer[1] != 0x00)
                throw new Exception("Upstream proxy handshake failed or requires authentication");

            // 3. Send CONNECT request to upstream proxy
            int idx = 0;
            buffer[idx++] = 0x05; // VER
            buffer[idx++] = 0x01; // CMD: CONNECT
            buffer[idx++] = 0x00; // RSV
            if (!string.IsNullOrEmpty(request.DomainName))
            {
                buffer[idx++] = 0x03; // ATYP: Domain
                byte[] domainBytes = Encoding.ASCII.GetBytes(request.DomainName);
                buffer[idx++] = (byte)domainBytes.Length;
                Array.Copy(domainBytes, 0, buffer, idx, domainBytes.Length);
                idx += domainBytes.Length;
            }
            else if (request.IpAddress != null)
            {
                if (request.IpAddress.AddressFamily == AddressFamily.InterNetwork)
                {
                    buffer[idx++] = 0x01; // ATYP: IPv4
                    byte[] ipBytes = request.IpAddress.GetAddressBytes();
                    buffer[idx++] = ipBytes[0];
                    buffer[idx++] = ipBytes[1];
                    buffer[idx++] = ipBytes[2];
                    buffer[idx++] = ipBytes[3];
                }
                else
                {
                    buffer[idx++] = 0x04; // ATYP: IPv6
                    byte[] ipv6Bytes = request.IpAddress.GetAddressBytes();
                    Array.Copy(ipv6Bytes, 0, buffer, idx, 16);
                    idx += 16;
                }
            }
            buffer[idx++] = (byte)(request.Port >> 8);
            buffer[idx++] = (byte)(request.Port & 0xFF);
            await upstreamSocket.SendAsync(new ArraySegment<byte>(buffer, 0, idx), SocketFlags.None);

            // 4. Receive response from upstream proxy
            received = await upstreamSocket.ReceiveAsync(buffer, SocketFlags.None);
            if (received < 2 || buffer[0] != 0x05)
                throw new Exception("Upstream proxy response format error");
            byte repCode = buffer[1];
            if (repCode != 0x00)
                throw new Exception($"Upstream proxy refused connection, error code: {repCode}");

            // 5. Reply success to local client, start bidirectional forwarding
            await Socks5Protocol.SendReplyAsync(clientSocket, 0x00);
            await TcpForwarder.ForwardAsync(clientSocket, upstreamSocket);
        }
        catch (SocketException ex)
        {
            _logger.LogDebug("TCP forwarding via upstream proxy failed: {ErrorCode} {Message}", ex.SocketErrorCode, ex.Message);
            try { await Socks5Protocol.SendReplyAsync(clientSocket, 0x04); } catch { }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected exception during TCP forwarding via upstream proxy");
            try { await Socks5Protocol.SendReplyAsync(clientSocket, 0x04); } catch { }
        }
        finally
        {
            upstreamSocket?.Dispose();
            clientSocket.Dispose();
        }
    }

    private async Task ForwardUdpToUpstreamAsync(Socket clientSocket, Socks5Request request)
    {
        Socket? upstreamSocket = null;
        try
        {
            // 1. Connect to upstream proxy server
            //    If the Host itself is an IP string, connect directly using the IP
            if (IPAddress.TryParse(_upstreamConfig.Host, out var upstreamIp))
            {
                upstreamSocket = new Socket(upstreamIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await upstreamSocket.ConnectAsync(upstreamIp, _upstreamConfig.Port);
            }
            else
            {
                // Dual-stack IPv6 Socket allows the underlying layer to attempt both IPv4 and IPv6 addresses simultaneously.
                // .NET 11 will natively support Happy Eyeballs.
                upstreamSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                upstreamSocket.DualMode = true;
                await upstreamSocket.ConnectAsync(_upstreamConfig.Host, _upstreamConfig.Port);
            }

            _logger.LogDebug("Connected to upstream proxy (UDP) {Host}:{Port}", _upstreamConfig.Host, _upstreamConfig.Port);

            // 2. SOCKS5 handshake
            await upstreamSocket.SendAsync(Socks5HandshakeInit.AsMemory(), SocketFlags.None);
            var buffer = new byte[512];
            int received = await upstreamSocket.ReceiveAsync(buffer, SocketFlags.None);
            if (received < 2 || buffer[0] != 0x05 || buffer[1] != 0x00)
                throw new Exception("Upstream proxy handshake failed or requires authentication");

            // 3. Send UDP ASSOCIATE request (CMD=0x03, DST=0.0.0.0:0)
            byte[] udpReq = { 0x05, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
            await upstreamSocket.SendAsync(udpReq, SocketFlags.None);

            // 4. Receive UDP ASSOCIATE response from upstream proxy
            received = await upstreamSocket.ReceiveAsync(buffer, SocketFlags.None);
            if (received < 2 || buffer[0] != 0x05)
                throw new Exception("Upstream proxy UDP response format error");
            byte repCode = buffer[1];
            if (repCode != 0x00)
                throw new Exception($"Upstream proxy refused UDP ASSOCIATE, error code: {repCode}");

            // 5. Parse upstream proxy's UDP relay address
            IPEndPoint upstreamUdpEp = await ParseUpstreamUdpEndpointAsync(buffer, received);
            _logger.LogDebug("Upstream proxy UDP relay address: {Ep}", upstreamUdpEp);

            // 6. Start cascade UDP relay (blocks until either TCP control connection disconnects)
            // UdpForwarder will reply UDP ASSOCIATE success to the client itself
            await UdpForwarder.AssociateViaUpstreamAsync(clientSocket, upstreamSocket, upstreamUdpEp);
        }
        catch (SocketException ex)
        {
            _logger.LogDebug("UDP forwarding via upstream proxy failed: {ErrorCode} {Message}", ex.SocketErrorCode, ex.Message);
            try { await Socks5Protocol.SendReplyAsync(clientSocket, 0x01); } catch { }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected exception during UDP forwarding via upstream proxy");
            try { await Socks5Protocol.SendReplyAsync(clientSocket, 0x01); } catch { }
        }
        finally
        {
            upstreamSocket?.Dispose();
            clientSocket.Dispose();
        }
    }

    /// <summary>
    /// Parse the BND.ADDR and BND.PORT from the upstream proxy UDP ASSOCIATE response.
    /// Response format: VER(1) REP(1) RSV(1) ATYP(1) BND.ADDR(variable) BND.PORT(2)
    /// </summary>
    private static async Task<IPEndPoint> ParseUpstreamUdpEndpointAsync(byte[] buffer, int length)
    {
        if (length < 4) throw new Exception("Upstream proxy UDP response too short");
        byte atyp = buffer[3];
        int idx = 4;
        IPAddress addr;
        if (atyp == 1) // IPv4
        {
            if (length < idx + 4) throw new Exception("Upstream proxy UDP response address incomplete");
            addr = new IPAddress(new ReadOnlySpan<byte>(buffer, idx, 4));
            idx += 4;
        }
        else if (atyp == 4) // IPv6
        {
            if (length < idx + 16) throw new Exception("Upstream proxy UDP response address incomplete");
            addr = new IPAddress(new ReadOnlySpan<byte>(buffer, idx, 16));
            idx += 16;
        }
        else if (atyp == 3) // Domain name (rare, but need compatibility)
        {
            if (length < idx + 1) throw new Exception("Upstream proxy UDP response address incomplete");
            int domainLen = buffer[idx++];
            if (length < idx + domainLen) throw new Exception("Upstream proxy UDP response address incomplete");
            string domain = Encoding.ASCII.GetString(buffer, idx, domainLen);
            idx += domainLen;
            var ips = await Dns.GetHostAddressesAsync(domain);
            addr = ips.FirstOrDefault() ?? throw new Exception($"Unable to resolve upstream proxy UDP domain: {domain}");
        }
        else
        {
            throw new Exception($"Upstream proxy UDP response unknown ATYP: {atyp}");
        }
        if (length < idx + 2) throw new Exception("Upstream proxy UDP response port incomplete");
        int port = (buffer[idx] << 8) | buffer[idx + 1];
        return new IPEndPoint(addr, port);
    }
}
