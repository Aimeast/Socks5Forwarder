using Socks5Forwarder.Rules;
using System.Net;
using System.Reflection;

namespace Socks5Forwarder.Tests;

[TestClass]
public class RuleEngineMemoryTests
{
    [TestMethod]
    [DoNotParallelize]
    public void RuleEngine_ReloadRules_ReleasesOldReferences()
    {
        var engine = new RuleEngine();

        // 1. Load initial massive rules
        var initialDomains = GenerateRandomDomains(10000);
        var initialCidrs = GenerateRandomCidrs(10000);
        engine.LoadDomainRules(initialDomains);
        engine.LoadCidrRules(initialCidrs);

        // 2. Verify internal array length
        Assert.IsGreaterThan(0, GetInternalArrayLength(engine, "_domainMatcher._patterns"));
        Assert.IsGreaterThan(0, GetInternalArrayLength(engine, "_cidrMatcher._ipv4Cidrs"));

        // 3. Load new small set of rules (triggers internal array rebuild)
        engine.LoadDomainRules(new[] { "new.com" });
        engine.LoadCidrRules(new[] { "10.0.0.0/8" });

        // 4. Assert old arrays have been replaced, no memory leak from dangling references to old data
        // (Indirectly tested via WeakReference or by checking length decreased)
        Assert.AreEqual(1, GetInternalArrayLength(engine, "_domainMatcher._patterns"));
        Assert.AreEqual(1, GetInternalArrayLength(engine, "_cidrMatcher._ipv4Cidrs"));

        // 5. Verify matching still works correctly
        Assert.IsTrue(engine.MatchIp(IPAddress.Parse("10.1.1.1")));
        Assert.IsFalse(engine.MatchIp(IPAddress.Parse("11.1.1.1")));
    }

    private static List<string> GenerateRandomDomains(int count)
    {
        var random = new Random(42);
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int len = random.Next(3, 10);
            string part = new string(Enumerable.Range(0, len).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray());
            list.Add($"{part}.com");
        }
        return list;
    }

    private static List<string> GenerateRandomCidrs(int count)
    {
        var random = new Random(42);
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int a = random.Next(1, 223);
            int b = random.Next(0, 256);
            int subnet = random.Next(16, 25);
            uint mask = 0xFFFFFFFF << (32 - subnet);
            uint ipAddr = (uint)((a << 24) | (b << 16)) & mask;
            var ip = System.Net.IPAddress.Parse(ipAddr.ToString());
            list.Add($"{ip}/{subnet}");
        }
        return list;
    }

    private static int GetInternalArrayLength(object obj, string fieldPath)
    {
        var type = obj.GetType();
        string[] parts = fieldPath.Split('.');
        object? current = obj;

        foreach (var part in parts)
        {
            var field = type.GetField(part, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field == null) return -1;
            current = field.GetValue(current);
            if (current == null) return 0;
            type = current.GetType();
        }

        if (current is Array arr)
        {
            return arr.Length;
        }
        return -1;
    }
}
