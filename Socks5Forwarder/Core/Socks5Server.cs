using Microsoft.Extensions.Logging;
using Socks5Forwarder.Models;
using Socks5Forwarder.Routing;
using System.Net;
using System.Net.Sockets;
using System.Runtime;

namespace Socks5Forwarder.Core;

public class Socks5Server(Router router, ILogger<Socks5Server> logger, AppConfig appConfig)
{
    private readonly Router _router = router;
    private readonly ILogger<Socks5Server> _logger = logger;
    private readonly AppConfig _appConfig = appConfig;

    // Memory reclamation related state
    private int _activeConnections = 0;
    private DateTime _lastActiveTime = DateTime.UtcNow;
    private readonly TimeSpan _idleThreshold = TimeSpan.FromMinutes(2); // Trigger reclamation after 2 minutes idle

    // High/low water mark control
    private volatile bool _canReclaim = true; // Initially allow cleanup
    private const int ReclaimTriggerThreshold = 10;   // Low water mark: can clean when below this and idle
    private const int ReclaimUnlockThreshold = 40;    // High water mark: unlock next cleanup only when exceeding this

    public async Task StartAsync(CancellationToken stoppingToken)
    {
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.IPv6Any, _appConfig.ListenPort));
        listener.Listen();

        var upstream = _appConfig.UpstreamSocks5;
        _logger.LogInformation($"Listening on port: {_appConfig.ListenPort}, Upstream proxy: {upstream.Host}:{upstream.Port}");

        // Start background idle memory monitoring task
        _ = Task.Run(() => MemoryReclaimLoop(stoppingToken));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var clientSocket = await listener.AcceptAsync(stoppingToken);
                _ = HandleClientAsync(clientSocket);
            }
            catch (OperationCanceledException) { }
            catch (SocketException ex)
            {
                _logger.LogWarning("Accept failed: {Message}", ex.Message);
            }
        }
    }

    private async Task HandleClientAsync(Socket clientSocket)
    {
        // Atomically increment and get the incremented value
        int currentCount = Interlocked.Increment(ref _activeConnections);
        _lastActiveTime = DateTime.UtcNow;

        // High water mark unlock: if current connections exceed 40, real traffic has occurred, allow next idle cleanup
        if (currentCount >= ReclaimUnlockThreshold)
        {
            _canReclaim = true;
        }

        try
        {
            var request = await Socks5Protocol.ParseRequestAsync(clientSocket);
            if (request == null) return;

            await _router.RouteAsync(request, clientSocket);
        }
        catch (SocketException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while processing client request");
        }
        finally
        {
            clientSocket.Dispose();

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>
    /// Background loop monitoring idle state and reclaiming memory
    /// </summary>
    private async Task MemoryReclaimLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_idleThreshold, ct);

            // Thread-safe read of current connection count
            int currentCount = Interlocked.CompareExchange(ref _activeConnections, 0, 0);

            // Condition 1: cleanup allowed (previously reached high water mark)
            // Condition 2: current connections below low water mark (10)
            // Condition 3: idle time exceeds threshold (2 minutes)
            if (_canReclaim &&
                currentCount < ReclaimTriggerThreshold &&
                DateTime.UtcNow - _lastActiveTime > _idleThreshold)
            {
                // Immediately lock to prevent repeated triggering during cleanup or next cycle
                _canReclaim = false;

                _logger.LogInformation("System idle for more than {Threshold} minutes, starting memory cleanup...", _idleThreshold.TotalMinutes);
                ForceMemoryRelease();
                _logger.LogInformation("Memory cleanup completed. Current working set: {Memory} MB", Environment.WorkingSet / 1024.0 / 1024.0);
            }
        }
    }

    /// <summary>
    /// Force memory reclamation, compact heap and attempt to return memory to the operating system
    /// </summary>
    private void ForceMemoryRelease()
    {
        // 1. Enable large object heap (LOH) compaction (one-time)
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;

        // 2. Force a full GC (Gen 2 collection, blocking)
        GC.Collect();

        // 3. Wait for all pending finalizers to complete
        GC.WaitForPendingFinalizers();

        // 4. Run GC again to clean up objects released by finalizers
        GC.Collect();
    }
}
