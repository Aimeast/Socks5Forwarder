using Microsoft.Extensions.Logging;
using Socks5Forwarder.Models;
using Socks5Forwarder.Rules;
using System.Net.Sockets;

namespace Socks5Forwarder.Routing;

public class Router(RuleEngine ruleEngine, DirectConnector directConnector, UpstreamForwarder upstreamForwarder, ILogger<Router> logger)
{
    private readonly RuleEngine _ruleEngine = ruleEngine;
    private readonly DirectConnector _directConnector = directConnector;
    private readonly UpstreamForwarder _upstreamForwarder = upstreamForwarder;
    private readonly ILogger<Router> _logger = logger;

    // Remove CancellationToken parameter
    public async Task RouteAsync(Socks5Request request, Socket clientSocket)
    {
        var sourceEp = clientSocket.RemoteEndPoint?.ToString() ?? "Unknown";
        string protocol = request.Command switch
        {
            0x01 => "TCP",
            0x03 => "UDP",
            _ => "Unknown"
        };
        string destination = !string.IsNullOrEmpty(request.DomainName) ? $"{request.DomainName}:{request.Port}" : $"{request.IpAddress}:{request.Port}";

        bool isMatched = !string.IsNullOrEmpty(request.DomainName) ? await _ruleEngine.IsMatchAsync(request.DomainName!) : (request.IpAddress != null && _ruleEngine.MatchIp(request.IpAddress));

        if (isMatched)
        {
            _logger.LogInformation($"[{protocol}]{sourceEp} -> {destination} | Direct");
            await _directConnector.ConnectAndForwardAsync(clientSocket, request);
        }
        else
        {
            _logger.LogInformation($"[{protocol}]{sourceEp} -> {destination} | Upstream proxy");
            await _upstreamForwarder.ForwardToUpstreamAsync(clientSocket, request);
        }
    }
}
