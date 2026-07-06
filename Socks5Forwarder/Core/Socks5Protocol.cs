using Socks5Forwarder.Models;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Socks5Forwarder.Core;

public static class Socks5Protocol
{
    // Reuse byte array to avoid allocation on each handshake
    private static readonly byte[] NoAuthReply = { 0x05, 0x00 };

    public static async Task<Socks5Request?> ParseRequestAsync(Socket socket)
    {
        var buffer = new byte[512];

        // 1. Handshake phase: client sends supported authentication methods
        int received;
        try
        {
            // Remove CancellationToken: prevent OperationCanceledException when browser forcibly disconnects
            received = await socket.ReceiveAsync(buffer, SocketFlags.None);
        }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }

        if (received < 2 || buffer[0] != 0x05)
            return null;

        // Reply to client: select no authentication (0x00)
        try
        {
            await socket.SendAsync(NoAuthReply.AsMemory(), SocketFlags.None);
        }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }

        // 2. Request phase: client sends the specific connection request
        try
        {
            received = await socket.ReceiveAsync(buffer, SocketFlags.None);
        }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }

        if (received < 7 || buffer[0] != 0x05)
            return null;

        var request = new Socks5Request
        {
            Command = buffer[1] // Keep only the needed Command (0x01=TCP, 0x03=UDP)
        };

        byte addressType = buffer[3]; // Use local variable to store address type
        int idx = 4;

        // Parse the destination address based on address type
        if (addressType == 0x01) // IPv4
        {
            if (received < idx + 4) return null;
            request.IpAddress = new IPAddress(new byte[] { buffer[idx], buffer[idx + 1], buffer[idx + 2], buffer[idx + 3] });
            idx += 4;
        }
        else if (addressType == 0x03) // Domain name
        {
            if (received < idx + 1) return null;
            int domainLen = buffer[idx]; // Get domain name length
            idx++;
            if (received < idx + domainLen) return null;
            request.DomainName = Encoding.ASCII.GetString(buffer, idx, domainLen);
            idx += domainLen; // Move pointer to end of domain name
        }
        else if (addressType == 0x04) // IPv6
        {
            if (received < idx + 16) return null;
            var bytes = new byte[16];
            Array.Copy(buffer, idx, bytes, 0, 16);
            request.IpAddress = new IPAddress(bytes);
            idx += 16;
        }
        else
        {
            return null;
        }

        // Parse destination port (network byte order, big-endian)
        if (received < idx + 2) return null;
        request.Port = (buffer[idx] << 8) | buffer[idx + 1];
        return request;
    }

    /// <summary>
    /// Send SOCKS5 response to client. This method does not throw exceptions (swallows all socket disconnect exceptions).
    /// </summary>
    public static async ValueTask SendReplyAsync(Socket socket, byte repCode)
    {
        var response = new byte[10];
        response[0] = 0x05; // VER
        response[1] = repCode; // REP
        response[2] = 0x00; // RSV
        response[3] = 0x01; // ATYP: IPv4

        try
        {
            await socket.SendAsync(response.AsMemory(), SocketFlags.None);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }
}
