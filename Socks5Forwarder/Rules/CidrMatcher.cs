using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Socks5Forwarder.Rules;

public class CidrMatcher
{
    private CidrV4[] _ipv4Cidrs = Array.Empty<CidrV4>();
    private CidrV6[] _ipv6Cidrs = Array.Empty<CidrV6>();

    public void Load(IEnumerable<string> cidrStrings)
    {
        var v4List = new List<CidrV4>();
        var v6List = new List<CidrV6>();

        foreach (var str in cidrStrings)
        {
            if (string.IsNullOrWhiteSpace(str)) continue;
            var trimmed = str.Trim();
            if (trimmed[0] == '#') continue;

            try
            {
                // Parse and classify
                if (trimmed.Contains(':'))
                    v6List.Add(CidrV6.Parse(trimmed));
                else
                    v4List.Add(CidrV4.Parse(trimmed));
            }
            catch { /* Ignore invalid rules */ }
        }

        _ipv4Cidrs = BuildAndMerge(v4List);
        _ipv6Cidrs = BuildAndMerge(v6List);
    }

    private T[] BuildAndMerge<T>(List<T> list) where T : struct, ICidr<T>
    {
        list.Sort();
        var merged = new List<T>(list.Count);

        foreach (var current in list)
        {
            var target = current;
            bool discarded = false;

            while (merged.Count > 0)
            {
                var top = merged[merged.Count - 1];

                if (top.ExistsIntersection(target)) { discarded = true; break; }
                if (top.IsPaired(target)) { merged.RemoveAt(merged.Count - 1); target = target.GetBiggerSubnet(); }
                else break;
            }
            if (!discarded) merged.Add(target);
        }
        return merged.ToArray();
    }

    public bool IsMatch(IPAddress ip)
    {
        if (ip == null) return false;

        Span<byte> bytes = stackalloc byte[16];
        if (!ip.TryWriteBytes(bytes, out int bytesWritten)) return false;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (_ipv6Cidrs.Length == 0) return false;
            ulong high = BinaryPrimitives.ReadUInt64BigEndian(bytes);
            ulong low = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(8));
            return BinarySearchV6(_ipv6Cidrs, high, low);
        }
        else if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (_ipv4Cidrs.Length == 0) return false;
            uint addr = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            return BinarySearchV4(_ipv4Cidrs, addr);
        }
        return false;
    }

    private bool BinarySearchV4(CidrV4[] array, uint ip)
    {
        int left = 0, right = array.Length - 1;
        while (left <= right)
        {
            int mid = left + (right - left) / 2;
            int cmp = array[mid].Address.CompareTo(ip);
            if (cmp == 0) return true;
            if (cmp < 0) left = mid + 1;
            else right = mid - 1;
        }
        return left > 0 && array[left - 1].Contains(ip);
    }

    private bool BinarySearchV6(CidrV6[] array, ulong high, ulong low)
    {
        int left = 0, right = array.Length - 1;
        while (left <= right)
        {
            int mid = left + (right - left) / 2;
            int cmp = array[mid].CompareTo(high, low);
            if (cmp == 0) return true;
            if (cmp < 0) left = mid + 1;
            else right = mid - 1;
        }
        return left > 0 && array[left - 1].Contains(high, low);
    }

    // --- Interface and struct implementations ---
    private interface ICidr<T> where T : struct
    {
        bool ExistsIntersection(T other);
        bool IsPaired(T other);
        T GetBiggerSubnet();
    }

    private readonly struct CidrV4(uint address, byte subnet) : IComparable<CidrV4>, ICidr<CidrV4>
    {
        public readonly uint Address = address;
        public readonly byte Subnet = subnet;

        public static CidrV4 Parse(string str)
        {
            int slash = str.IndexOf('/');
            if (slash < 0) return new CidrV4(ParseIp(str), 32);

            uint addr = ParseIp(str.Substring(0, slash));
            int subnet = int.Parse(str.Substring(slash + 1));
            if (subnet < 0 || subnet > 32) throw new ArgumentException("Subnet out of range");

            // Fix: use left shift to calculate mask
            uint mask = subnet == 0 ? 0 : 0xFFFFFFFF << (32 - subnet);
            if ((addr & mask) != addr) throw new ArgumentException("Host bits are not zero");
            return new CidrV4(addr, (byte)subnet);
        }

        private static uint ParseIp(string ipStr)
        {
            var ip = IPAddress.Parse(ipStr);
            Span<byte> b = stackalloc byte[4];
            ip.TryWriteBytes(b, out _);
            return BinaryPrimitives.ReadUInt32BigEndian(b);
        }

        public bool Contains(uint ip) => Subnet == 0 || (Address & GetMask()) == (ip & GetMask());

        private uint GetMask() => Subnet == 0 ? 0 : 0xFFFFFFFF << (32 - Subnet);

        public bool ExistsIntersection(CidrV4 other)
        {
            int min = Math.Min(Subnet, other.Subnet);
            // Fix: use left shift to calculate mask
            uint mask = min == 0 ? 0 : 0xFFFFFFFF << (32 - min);
            return (Address & mask) == (other.Address & mask);
        }

        public bool IsPaired(CidrV4 other)
        {
            if (Subnet == 0 || Subnet != other.Subnet) return false;
            uint diffBits = Address ^ other.Address;
            // Must differ by exactly 1 << (32 - Subnet) with all preceding bits the same
            uint expectedDiff = 1u << (32 - Subnet);
            return diffBits == expectedDiff;
        }

        public CidrV4 GetBiggerSubnet()
        {
            uint mask = 1u << (32 - Subnet);
            return new CidrV4(Address & ~mask, (byte)(Subnet - 1));
        }

        public int CompareTo(CidrV4 other) => Address.CompareTo(other.Address);
        public int CompareTo(uint ip) => Address.CompareTo(ip);
    }

    private readonly struct CidrV6(ulong high, ulong low, byte subnet) : IComparable<CidrV6>, ICidr<CidrV6>
    {
        public readonly ulong High = high;
        public readonly ulong Low = low;
        public readonly byte Subnet = subnet;

        public static CidrV6 Parse(string str)
        {
            int slash = str.IndexOf('/');
            if (slash < 0) slash = str.Length;

            var ip = IPAddress.Parse(str.Substring(0, slash));
            Span<byte> b = stackalloc byte[16];
            ip.TryWriteBytes(b, out _);
            ulong high = BinaryPrimitives.ReadUInt64BigEndian(b);
            ulong low = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(8));

            int subnet = slash < str.Length ? int.Parse(str.Substring(slash + 1)) : 128;
            if (subnet < 0 || subnet > 128) throw new ArgumentException("Subnet out of range");

            (ulong hMask, ulong lMask) = GetMask(subnet);
            if ((high & hMask) != high || (low & lMask) != low) throw new ArgumentException("Host bits are not zero");
            return new CidrV6(high, low, (byte)subnet);
        }

        private static (ulong, ulong) GetMask(int subnet)
        {
            if (subnet == 0) return (0, 0);
            if (subnet >= 64) return (~0UL, subnet == 128 ? ~0UL : ~(~0UL >> subnet));
            return (~(~0UL >> subnet), 0UL);
        }

        public bool Contains(ulong high, ulong low)
        {
            var (hMask, lMask) = GetMask(Subnet);
            return (High & hMask) == (high & hMask) && (Low & lMask) == (low & lMask);
        }

        public bool ExistsIntersection(CidrV6 other)
        {
            int min = Math.Min(Subnet, other.Subnet);
            var (hMask, lMask) = GetMask(min);
            return (High & hMask) == (other.High & hMask) && (Low & lMask) == (other.Low & lMask);
        }

        public bool IsPaired(CidrV6 other)
        {
            if (Subnet == 0 || Subnet != other.Subnet) return false;
            // Determine if high and low bits differ by exactly the paired bit
            if (Subnet > 64)
            {
                return High == other.High && (Low ^ other.Low) == (1UL << (128 - Subnet));
            }
            else
            {
                return Low == other.Low && (High ^ other.High) == (1UL << (64 - Subnet));
            }
        }

        public CidrV6 GetBiggerSubnet()
        {
            if (Subnet > 64)
            {
                ulong mask = 1UL << (128 - Subnet);
                return new CidrV6(High, Low & ~mask, (byte)(Subnet - 1));
            }
            else
            {
                ulong mask = 1UL << (64 - Subnet);
                return new CidrV6(High & ~mask, 0, (byte)(Subnet - 1));
            }
        }

        public int CompareTo(CidrV6 other)
        {
            int cmp = High.CompareTo(other.High);
            return cmp != 0 ? cmp : Low.CompareTo(other.Low);
        }

        public int CompareTo(ulong high, ulong low)
        {
            int cmp = High.CompareTo(high);
            return cmp != 0 ? cmp : Low.CompareTo(low);
        }
    }
}
