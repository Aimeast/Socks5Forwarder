namespace Socks5Forwarder.Models;

public class AppConfig
{
    public int ListenPort { get; set; } = 1080;
    public int MaxConnections { get; set; } = 1000;
    public int Timeout { get; set; } = 30000;
    public UpstreamConfig UpstreamSocks5 { get; set; } = new();
    public List<string> DomainRulesFiles { get; set; } = new();
    public List<string> CidrRulesFiles { get; set; } = new();
}

public class UpstreamConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 1081;
}
