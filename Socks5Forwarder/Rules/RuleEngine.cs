using System.Net;

namespace Socks5Forwarder.Rules;

public class RuleEngine
{
    private readonly DomainMatcher _domainMatcher = new();
    private readonly CidrMatcher _cidrMatcher = new();
    private readonly DnsResolver _dnsResolver = new();

    // Supplementary load methods
    public void LoadDomainRules(IEnumerable<string> domains) => _domainMatcher.Load(domains);
    public void LoadCidrRules(IEnumerable<string> cidrs) => _cidrMatcher.Load(cidrs);

    public bool MatchIp(IPAddress ip) => _cidrMatcher.IsMatch(ip);

    public async Task<bool> IsMatchAsync(string domain)
    {
        if (_domainMatcher.IsMatch(domain)) return true;

        var ips = await _dnsResolver.ResolveAsync(domain);
        foreach (var ip in ips)
        {
            if (_cidrMatcher.IsMatch(ip)) return true;
        }

        return false;
    }
}
