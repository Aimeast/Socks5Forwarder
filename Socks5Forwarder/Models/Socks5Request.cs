using System.Net;

namespace Socks5Forwarder.Models;

public class Socks5Request
{
    public byte Command { get; set; } // 0x01: CONNECT, 0x03: UDP ASSOCIATE
    public string? DomainName { get; set; }
    public IPAddress? IpAddress { get; set; }
    public int Port { get; set; }

    // Save the original SOCKS5 request header bytes for zero-copy passthrough during cascade forwarding
    public ReadOnlyMemory<byte> RawHeader { get; set; }
}
