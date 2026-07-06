using System.Net;

namespace Socks5Forwarder.Rules;

public class DnsResolver
{
    public async Task<IPAddress[]> ResolveAsync(string domain)
    {
        try
        {
            // .NET 10 uses system DNS cache and async Socket resolution under the hood
            return await Dns.GetHostAddressesAsync(domain);
        }
        catch
        {
            return Array.Empty<IPAddress>();
        }
    }
}
