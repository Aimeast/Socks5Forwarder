using Microsoft.Extensions.Logging;
using Socks5Forwarder.Core;
using Socks5Forwarder.Models;
using System.Net.Sockets;

namespace Socks5Forwarder.Routing;

public class DirectConnector(ILogger<DirectConnector> logger)
{
    private readonly ILogger<DirectConnector> _logger = logger;

    // Remove CancellationToken parameter
    public async Task ConnectAndForwardAsync(Socket clientSocket, Socks5Request request)
    {
        if (request.Command == 0x01) // TCP CONNECT
        {
            Socket? targetSocket = null;
            try
            {
                if (request.IpAddress != null)
                {
                    // If the Host itself is an IP string, connect directly using the IP
                    targetSocket = new Socket(request.IpAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    _logger.LogDebug("Directly connecting to {IP}:{Port}...", request.IpAddress, request.Port);
                    await targetSocket.ConnectAsync(request.IpAddress, request.Port);
                }
                else if (!string.IsNullOrEmpty(request.DomainName))
                {
                    // Dual-stack IPv6 Socket allows the underlying layer to attempt both IPv4 and IPv6 addresses simultaneously.
                    // .NET 11 will natively support Happy Eyeballs.
                    targetSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                    targetSocket.DualMode = true;
                    _logger.LogDebug("Directly connecting to {Domain}:{Port}...", request.DomainName, request.Port);
                    await targetSocket.ConnectAsync(request.DomainName, request.Port);
                }
                else
                {
                    throw new Exception("No destination address specified");
                }

                // Reply success to client
                await Socks5Protocol.SendReplyAsync(clientSocket, 0x00);

                // Start bidirectional forwarding
                await TcpForwarder.ForwardAsync(clientSocket, targetSocket);
            }
            catch (SocketException ex)
            {
                _logger.LogDebug("Direct connection failed: {ErrorCode} {Message}", ex.SocketErrorCode, ex.Message);
                try
                {
                    await Socks5Protocol.SendReplyAsync(clientSocket, 0x05);
                }
                catch { }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected exception during direct connection");
                try
                {
                    await Socks5Protocol.SendReplyAsync(clientSocket, 0x05);
                }
                catch { }
            }
            finally
            {
                targetSocket?.Dispose();
                clientSocket.Dispose();
            }
        }
        else if (request.Command == 0x03) // UDP ASSOCIATE
        {
            // Note: UDP needs independent handling, ct can be passed separately if needed,
            // but to prevent exception storms, it is also recommended to remove it
            await UdpForwarder.AssociateAsync(clientSocket, request);
        }
    }
}
