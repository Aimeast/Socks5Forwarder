using Socks5Forwarder.Rules;
using System.Net;
using System.Reflection;

namespace Socks5Forwarder.Tests;

[TestClass]
public class CidrMatcherTests
{
    public TestContext TestContext { get; set; }

    private CidrMatcher CreateMatcher(string[] rules)
    {
        var matcher = new CidrMatcher();
        matcher.Load(rules);
        return matcher;
    }

    // Helper method: get internal IPv4 array length via reflection
    private int GetInternalV4Count(CidrMatcher matcher)
    {
        var field = typeof(CidrMatcher).GetField("_ipv4Cidrs", BindingFlags.NonPublic | BindingFlags.Instance);
        var arr = field!.GetValue(matcher) as Array;
        return arr!.Length;
    }

    // Helper method: get internal IPv6 array length via reflection
    private int GetInternalV6Count(CidrMatcher matcher)
    {
        var field = typeof(CidrMatcher).GetField("_ipv6Cidrs", BindingFlags.NonPublic | BindingFlags.Instance);
        var arr = field!.GetValue(matcher) as Array;
        return arr!.Length;
    }

    #region Basic Matching and Boundary Guard

    [TestMethod]
    [DataRow("192.168.1.0/24", "192.168.1.1", true, "IPv4 subnet match")]
    [DataRow("192.168.1.0/24", "192.168.1.255", true, "IPv4 broadcast address match")]
    [DataRow("192.168.1.0/24", "192.168.2.1", false, "IPv4 cross-subnet no match")]
    [DataRow("10.0.0.0/8", "10.255.255.255", true, "IPv4 large subnet boundary match")]
    [DataRow("10.0.0.0/8", "11.0.0.1", false, "IPv4 outside boundary no match")]
    public void TestBasicIPv4Matching(string rule, string ipStr, bool expected, string desc)
    {
        var matcher = CreateMatcher(new[] { rule });
        var ip = IPAddress.Parse(ipStr);
        Assert.AreEqual(expected, matcher.IsMatch(ip), $"{desc} failed");
    }

    [TestMethod]
    [DataRow("2001:db8::/32", "2001:db8:1234:5678::1", true, "IPv6 subnet match")]
    [DataRow("2001:db8::/32", "2001:db9::1", false, "IPv6 cross-subnet no match")]
    [DataRow("2001:db8::/64", "2001:db8:0:0:ffff:ffff:ffff:ffff", true, "IPv6 64-bit prefix boundary match")]
    [DataRow("::1/128", "::1", true, "IPv6 loopback exact match")]
    public void TestBasicIPv6Matching(string rule, string ipStr, bool expected, string desc)
    {
        var matcher = CreateMatcher(new[] { rule });
        var ip = IPAddress.Parse(ipStr);
        Assert.AreEqual(expected, matcher.IsMatch(ip), $"{desc} failed");
    }

    [TestMethod]
    public void TestNullAndEmptyInputs()
    {
        var matcher = CreateMatcher(new string[0]);
        Assert.IsFalse(matcher.IsMatch(IPAddress.Parse("1.1.1.1")), "Empty rule set should not match any IP");
        Assert.IsFalse(matcher.IsMatch(null), "Null IP should not throw exception");
    }

    #endregion

    #region Malformed Rules and Cleaning

    [TestMethod]
    [DataRow("10.0.0.5", "10.0.0.5", true, "IPv4 without mask should be treated as /32")]
    [DataRow("10.0.0.5", "10.0.0.6", false, "IPv4 without mask should not match other IPs")]
    [DataRow("2001:db8::1", "2001:db8::1", true, "IPv6 without mask should be treated as /128")]
    public void TestSingleIpRule(string rule, string ipStr, bool expected, string desc)
    {
        var matcher = CreateMatcher(new[] { rule });
        Assert.AreEqual(expected, matcher.IsMatch(IPAddress.Parse(ipStr)), $"{desc} failed");
    }

    [TestMethod]
    public void TestMalformedRulesIgnored()
    {
        // Various invalid rules: host bits not zero, format error, out of range
        var rules = new[] { "192.168.1.1/24", "abc", "10.0.0.0/33", "# comment", "", "  ", "300.1.1.1/8" };
        var matcher = CreateMatcher(rules);

        // Only valid ones are loaded, no crash
        Assert.AreEqual(0, GetInternalV4Count(matcher), "All malformed rules should be ignored");
        Assert.IsFalse(matcher.IsMatch(IPAddress.Parse("192.168.1.1")), "Malformed rules should not take effect");
    }

    [TestMethod]
    public void TestCommentAndWhitespaceTrim()
    {
        var rules = new[] { "  192.168.1.0/24  ", "#comment", "10.0.0.0/8" };
        var matcher = CreateMatcher(rules);
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("192.168.1.1")));
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("10.1.2.3")));
    }

    #endregion

    #region Merge and Dedup (Core Edge Cases)

    [TestMethod]
    public void TestBasicSubnetMerge()
    {
        // 192.168.0.0/24 and 192.168.1.0/24 merge into 192.168.0.0/23
        var rules = new[] { "192.168.0.0/24", "192.168.1.0/24" };
        var matcher = CreateMatcher(rules);

        Assert.AreEqual(1, GetInternalV4Count(matcher), "Two adjacent /24s should merge into 1 /23");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("192.168.1.255")), "After merge, should cover all IPs of original /24s");
    }

    [TestMethod]
    public void TestMultiLevelSubnetMerge()
    {
        // 4 consecutive /24s should merge into 1 /22
        var rules = new[] { "192.168.0.0/24", "192.168.1.0/24", "192.168.2.0/24", "192.168.3.0/24" };
        var matcher = CreateMatcher(rules);

        Assert.AreEqual(1, GetInternalV4Count(matcher), "4 adjacent /24s should multi-level merge into 1 /22");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("192.168.3.100")), "After multi-level merge, boundary IP should match");
    }

    [TestMethod]
    public void TestNonAdjacentNoMerge()
    {
        // Non-adjacent subnets should not merge
        var rules = new[] { "192.168.0.0/24", "192.168.2.0/24" };
        var matcher = CreateMatcher(rules);
        Assert.AreEqual(2, GetInternalV4Count(matcher), "Non-adjacent /24s should not merge");
    }

    [TestMethod]
    public void TestLargeSubnetCoversSmall()
    {
        // Large subnet contains small subnet, small subnet should be discarded
        var rules = new[] { "10.0.0.0/8", "10.1.0.0/16", "10.1.1.0/24" };
        var matcher = CreateMatcher(rules);

        Assert.AreEqual(1, GetInternalV4Count(matcher), "Small subnets contained by large subnet should be eliminated");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("10.1.1.1")), "IP should be matched by large subnet");
    }

    [TestMethod]
    public void TestIPv6SubnetMerge()
    {
        // 2001:db8::/64 and 2001:db8:0:1::/64 merge into 2001:db8::/63
        var rules = new[] { "2001:db8::/64", "2001:db8:0:1::/64" };
        var matcher = CreateMatcher(rules);

        Assert.AreEqual(1, GetInternalV6Count(matcher), "Two adjacent IPv6 /64s should merge into 1 /63");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("2001:db8:0:1:ffff::1")), "After merge, boundary IPv6 should match");
    }

    [TestMethod]
    public void TestDuplicateRulesDeduplication()
    {
        var rules = new[] { "10.0.0.0/8", "10.0.0.0/8", "10.0.0.0/8" };
        var matcher = CreateMatcher(rules);
        Assert.AreEqual(1, GetInternalV4Count(matcher), "Identical rules should be deduplicated");
    }

    #endregion

    #region IPv6 Special Formats and Mixed Tests

    [TestMethod]
    public void TestIPv6CompressedFormatMatching()
    {
        // Test various IPv6 compressed formats can correctly extract bytes and match
        var rules = new[] { "2001:0db8:0000:0000:0000:0000:0000:0000/48" };
        var matcher = CreateMatcher(rules);

        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("2001:db8::1")), "Full format rule should match compressed format IP");
    }

    [TestMethod]
    public void TestIPv4AndIPv6MixedRules()
    {
        var rules = new[] { "192.168.0.0/16", "2001:db8::/32" };
        var matcher = CreateMatcher(rules);

        Assert.AreEqual(1, GetInternalV4Count(matcher), "IPv4 rule count should be 1");
        Assert.AreEqual(1, GetInternalV6Count(matcher), "IPv6 rule count should be 1");

        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("192.168.1.1")), "Should match IPv4");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("2001:db8::1")), "Should match IPv6");
        Assert.IsFalse(matcher.IsMatch(IPAddress.Parse("10.0.0.1")), "Should not match unlisted IPv4");
    }

    #endregion

    #region Reload and Concurrency Tests

    [TestMethod]
    public void TestReloadRules()
    {
        var matcher = CreateMatcher(new[] { "10.0.0.0/8" });
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("10.1.1.1")), "Initial rules should match");

        matcher.Load(new[] { "192.168.0.0/16" });
        Assert.IsFalse(matcher.IsMatch(IPAddress.Parse("10.1.1.1")), "After reload, old rules should be invalid");
        Assert.IsTrue(matcher.IsMatch(IPAddress.Parse("192.168.1.1")), "After reload, new rules should take effect");
    }

    [TestMethod]
    public void TestConcurrentMatchSafety()
    {
        // Simple concurrency safety test, verify stackalloc does not crash or mix data under multi-threading
        var rules = new List<string>();
        for (int i = 0; i < 100; i++)
        {
            rules.Add($"10.{i}.0.0/16");
        }
        var matcher = CreateMatcher(rules.ToArray());

        var ip4 = IPAddress.Parse("10.50.1.1");
        var ip6 = IPAddress.Parse("::1");

        Parallel.For(0, 10000, i =>
        {
            // Concurrent IPv4 match
            Assert.IsTrue(matcher.IsMatch(ip4), "Concurrent IPv4 match failed");
            // Concurrent IPv6 no-match
            Assert.IsFalse(matcher.IsMatch(ip6), "Concurrent IPv6 match failed");
        });
    }

    #endregion

    #region Performance Benchmarks

    [TestMethod]
    [DoNotParallelize]
    public void PerformanceBenchmark_MassiveRulesAndConcurrentMatch()
    {
        // ================= 1. Prepare massive rules (generate 50,000 random CIDRs) =================
        var random = new Random(42); // Fixed seed for reproducible test data
        var rules = new List<string>(50000);

        for (int i = 0; i < 50000; i++)
        {
            // Generate random IPv4 prefix, subnet between /16 and /24
            int a = random.Next(1, 223);
            int b = random.Next(0, 256);
            int c = random.Next(0, 256);
            int subnet = random.Next(16, 25);

            // Ensure network address is valid (host bits zero)
            uint mask = subnet == 0 ? 0 : 0xFFFFFFFF << (32 - subnet);
            uint ipAddr = (uint)((a << 24) | (b << 16) | (c << 8));
            ipAddr = ipAddr & mask;

            // Convert back to standard string
            var ip = IPAddress.Parse(ipAddr.ToString());
            rules.Add($"{ip}/{subnet}");
        }

        var matcher = new CidrMatcher();

        // Test Load performance (50,000 rules cleaning, sorting, merging, deduplication)
        var loadSw = System.Diagnostics.Stopwatch.StartNew();
        matcher.Load(rules);
        loadSw.Stop();

        int v4Count = GetInternalV4Count(matcher);
        TestContext.WriteLine($"[Load Time] Loading {rules.Count} rules took: {loadSw.Elapsed.TotalMilliseconds:F2} ms");
        TestContext.WriteLine($"[Rule Compression] After merge & dedup remaining: {v4Count} (compression ratio: {(1.0 - (double)v4Count / rules.Count) * 100:F1}%)");

        // ================= 2. Prepare test IPs =================
        IPAddress hitIp = IPAddress.Parse("10.0.0.1"); // Definitely non-matching IP
        IPAddress missIp = IPAddress.Parse("192.168.1.1"); // Definitely non-matching IP

        // Warm up JIT (avoid compilation overhead from first execution affecting results)
        matcher.IsMatch(hitIp);
        matcher.IsMatch(missIp);

        // ================= 3. Single-thread benchmark (1 million iterations) =================
        int singleThreadIterations = 1_000_000;
        var singleSw = System.Diagnostics.Stopwatch.StartNew();

        for (int i = 0; i < singleThreadIterations; i++)
        {
            // Alternate between hit and miss IPs
            var ip = (i % 2 == 0) ? hitIp : missIp;
            matcher.IsMatch(ip);
        }
        singleSw.Stop();

        double singleOpsPerSec = singleThreadIterations / singleSw.Elapsed.TotalSeconds;
        TestContext.WriteLine($"[Single-thread Throughput] 1M matches took: {singleSw.Elapsed.TotalMilliseconds:F2} ms");
        TestContext.WriteLine($"[Single-thread Throughput] Throughput: {singleOpsPerSec / 10000:F2} ten-thousand Ops/sec");

        // ================= 4. Multi-threaded concurrent benchmark (5 million iterations) =================
        int parallelIterations = 5_000_000;
        var parallelSw = System.Diagnostics.Stopwatch.StartNew();

        // Record GC state before test
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        Parallel.For(0, parallelIterations, i =>
        {
            var ip = (i % 2 == 0) ? hitIp : missIp;
            matcher.IsMatch(ip);
        });
        parallelSw.Stop();

        // Record GC state after test
        int gen0After = GC.CollectionCount(0);
        int gen1After = GC.CollectionCount(1);
        int gen2After = GC.CollectionCount(2);

        double parallelOpsPerSec = parallelIterations / parallelSw.Elapsed.TotalSeconds;
        TestContext.WriteLine($"[Multi-threaded] 5M concurrent matches took: {parallelSw.Elapsed.TotalMilliseconds:F2} ms");
        TestContext.WriteLine($"[Multi-threaded] Throughput: {parallelOpsPerSec / 10000:F2} ten-thousand Ops/sec");
        TestContext.WriteLine($"[GC Memory Pressure] Gen0: {gen0After - gen0Before}, Gen1: {gen1After - gen1Before}, Gen2: {gen2After - gen2Before}");

        // Assert: 5M concurrent matches should not exceed 500ms (i.e., at least 10M Ops/sec)
        Assert.IsLessThan(500, parallelSw.Elapsed.TotalMilliseconds, "Concurrent match performance did not meet target!");
        // Assert: no GC collections should occur during matching (proves stackalloc zero-allocation works)
        Assert.AreEqual(0, gen0After - gen0Before, "No Gen0 GC should occur during matching!");
    }

    #endregion

}
