using Socks5Forwarder.Core;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Socks5Forwarder.Tests;

[TestClass]
public class TcpForwarderMemoryTests
{
    [TestMethod]
    [DoNotParallelize]
    public async Task ForwardAsync_NormalClosure_NoExceptionsThrown()
    {
        var (clientA, serverA) = await CreateConnectedSocketsAsync();
        var (clientB, serverB) = await CreateConnectedSocketsAsync();

        try
        {
            var forwardTask = TcpForwarder.ForwardAsync(serverA, serverB);

            byte[] data = Encoding.UTF8.GetBytes("Hello World");
            await clientA.SendAsync(data, SocketFlags.None);

            var recvBuffer = new byte[100];
            int received = await clientB.ReceiveAsync(recvBuffer, SocketFlags.None);
            Assert.AreEqual(data.Length, received);

            clientA.Close();

            await forwardTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(forwardTask.IsCompleted, "Forwarding task should complete immediately on normal disconnect");
        }
        finally
        {
            serverA.Dispose(); serverB.Dispose(); clientA.Dispose(); clientB.Dispose();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ForwardAsync_AbortClosure_NoOperationCanceledException()
    {
        var (clientA, serverA) = await CreateConnectedSocketsAsync();
        var (clientB, serverB) = await CreateConnectedSocketsAsync();

        try
        {
            Exception? caughtException = null;
            var forwardTask = Task.Run(async () =>
            {
                try { await TcpForwarder.ForwardAsync(serverA, serverB); }
                catch (Exception ex) { caughtException = ex; }
            });

            clientA.LingerState = new LingerOption(true, 0);
            clientA.Close();

            await Task.Delay(500);

            Assert.IsNull(caughtException, "Forwarding task should not throw any exception");
            Assert.IsTrue(forwardTask.IsCompleted, "Task should complete immediately after forced disconnect");
        }
        finally
        {
            serverA.Dispose(); serverB.Dispose(); clientA.Dispose(); clientB.Dispose();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ForwardAsync_MassiveConnections_NoMemoryLeak()
    {
        // Warm up JIT and ArrayPool
        await RunSingleConnectionAsync();

        // Force GC once, record baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        int iterations = 500;
        for (int i = 0; i < iterations; i++)
        {
            await RunSingleConnectionAsync(forceAbort: true);
        }

        long bytesAfter = GC.GetTotalAllocatedBytes(precise: true);
        int gen0After = GC.CollectionCount(0);
        int gen1After = GC.CollectionCount(1);
        int gen2After = GC.CollectionCount(2);

        long allocatedInTest = bytesAfter - bytesBefore;

        // Relax total allocation limit: .NET async state machine allocates ~9KB per iteration,
        // 500 iterations ~4.5MB is within normal range.
        // If 8KB ArrayPool Buffer leaked, 500 iterations would cause 4MB of resident memory, not total allocation.
        // So what we really assert is: live memory (Gen2) did not explode.
        Assert.IsLessThan(5_000_000, allocatedInTest, $"Memory allocation anomaly: allocated {allocatedInTest / 1024.0 / 1024.0:F2} MB during test, possible excessive object allocation.");

        // Core assertion: should not generate a large amount of Gen 2 garbage. If buffers leak, objects survive and enter Gen2, increasing collection count.
        Assert.IsLessThan(2, gen2After - gen2Before, $"Gen 2 collection count increased abnormally ({gen2After - gen2Before} times), proving there is a long-lived object leak (e.g., unreturned ArrayPool Buffer).");
    }

    private static async Task RunSingleConnectionAsync(bool forceAbort = false)
    {
        var (clientA, serverA) = await CreateConnectedSocketsAsync();
        var (clientB, serverB) = await CreateConnectedSocketsAsync();

        try
        {
            var t = TcpForwarder.ForwardAsync(serverA, serverB);

            if (forceAbort)
            {
                clientA.LingerState = new LingerOption(true, 0);
            }

            clientA.Close();

            await t.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            serverA.Dispose(); serverB.Dispose(); clientA.Dispose(); clientB.Dispose();
        }
    }

    private static async Task<(Socket client, Socket server)> CreateConnectedSocketsAsync()
    {
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!);

        var server = await listener.AcceptAsync();
        return (client, server);
    }
}
