using System.Buffers;
using System.Net.Sockets;

namespace Socks5Forwarder.Core;

public static class TcpForwarder
{
    private const int BufferSize = 8192; // 8KB buffer

    public static async Task ForwardAsync(Socket socket1, Socket socket2)
    {
        Task t1 = PumpAsync(socket1, socket2);
        Task t2 = PumpAsync(socket2, socket1);
        await Task.WhenAll(t1, t2).ConfigureAwait(false);
    }

    private static async Task PumpAsync(Socket source, Socket destination)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                int bytesRead;

                // ---- Read ----
                try
                {
                    bytesRead = await source
                        .ReceiveAsync(buffer.AsMemory(), SocketFlags.None)
                        .ConfigureAwait(false);
                }
                catch (SocketException ex) when (IsExpectedDisconnect(ex))
                {
                    break; // Peer disconnected / connection reset -- normal exit
                }
                catch (ObjectDisposedException)
                {
                    break; // Socket forcefully closed by the other pump, exit immediately
                }

                if (bytesRead == 0)
                    break; // Peer normal close (FIN)

                // ---- Write ----
                try
                {
                    await destination
                        .SendAsync(buffer.AsMemory(0, bytesRead), SocketFlags.None)
                        .ConfigureAwait(false);
                }
                catch (SocketException ex) when (IsExpectedDisconnect(ex))
                {
                    break; // Peer disconnected / connection reset -- normal exit
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        finally
        {
            // Must return the buffer
            ArrayPool<byte>.Shared.Return(buffer);

            // Critical fix: must use Close/Dispose instead of Shutdown!
            // Only Dispose can forcefully interrupt the other pump's pending ReceiveAsync,
            // preventing permanent task hang and memory leak
            CloseSocket(source);
            CloseSocket(destination);
        }
    }

    private static bool IsExpectedDisconnect(SocketException ex)
    {
        return ex.SocketErrorCode == SocketError.Shutdown ||
               ex.SocketErrorCode == SocketError.ConnectionReset ||
               ex.SocketErrorCode == SocketError.ConnectionAborted ||
               ex.SocketErrorCode == SocketError.Interrupted ||
               ex.SocketErrorCode == SocketError.OperationAborted ||
               ex.SocketErrorCode == SocketError.NetworkReset ||
               ex.SocketErrorCode == SocketError.HostUnreachable ||
               ex.SocketErrorCode == SocketError.NetworkUnreachable ||
               ex.SocketErrorCode == SocketError.TimedOut ||
               ex.SocketErrorCode == SocketError.ConnectionRefused;
    }

    /// <summary>
    /// Safely close and dispose the socket, forcefully interrupting all pending I/O.
    /// </summary>
    private static void CloseSocket(Socket socket)
    {
        try { socket.Close(); }
        catch { /* Ignore double dispose errors */ }
    }
}
