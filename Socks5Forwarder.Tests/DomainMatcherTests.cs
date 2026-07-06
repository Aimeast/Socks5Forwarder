using Socks5Forwarder.Rules;
using System.Diagnostics;

namespace Socks5Forwarder.Tests;

[TestClass]
public class DomainMatcherTests
{
    public TestContext TestContext { get; set; }

    // Helper method: quickly create and load an instance
    private DomainMatcher CreateMatcher(string[] rules)
    {
        var matcher = new DomainMatcher();
        matcher.Load(rules);
        return matcher;
    }

    [TestMethod]
    [DataRow(new string[] { "google.com" }, "google.com", true, "Exact match")]
    [DataRow(new string[] { "google.com" }, "www.google.com", true, "Multi-level subdomain match")]
    [DataRow(new string[] { "google.com" }, "GoOgLe.CoM", true, "Case-insensitive test")]
    [DataRow(new string[] { "google.com" }, "google.com.", false, "Request domain with trailing dot (expected no match)")]
    public void TestBasicMatching(string[] rules, string domain, bool expected, string desc)
    {
        var matcher = CreateMatcher(rules);
        bool actual = matcher.IsMatch(domain);
        Assert.AreEqual(expected, actual, $"{desc} failed");
    }

    [TestMethod]
    [DataRow(new string[] { "com" }, "xcom", false, "Boundary guard: xcom should not match com")]
    [DataRow(new string[] { "com" }, "googleacom", false, "Boundary guard: googleacom should not match com")]
    [DataRow(new string[] { "com" }, "comx", false, "Boundary guard: comx should not match com")]
    [DataRow(new string[] { "com" }, "x.com", true, "Boundary guard: x.com should match com")]
    public void TestWeirdBoundaryCases(string[] rules, string domain, bool expected, string desc)
    {
        var matcher = CreateMatcher(rules);
        bool actual = matcher.IsMatch(domain);
        Assert.AreEqual(expected, actual, $"{desc} failed");
    }

    [TestMethod]
    [DataRow(new string[] { ".google.com" }, "www.google.com", true, "Rule with leading dot: should match subdomain")]
    [DataRow(new string[] { "*.google.com" }, "www.google.com", true, "Rule with wildcard: should be cleaned and match")]
    [DataRow(new string[] { "  GOOGLE.COM  " }, "google.com", true, "Rule with leading/trailing spaces: should be Trim'd")]
    [DataRow(new string[] { "192.168" }, "1.192.168", true, "Numeric suffix: 1.192.168 matches 192.168")]
    [DataRow(new string[] { "192.168" }, "192.168.1.1", false, "Numeric prefix: 192.168.1.1 does not match 192.168 (wrong direction)")]
    public void TestWeirdInputFormats(string[] rules, string domain, bool expected, string desc)
    {
        var matcher = CreateMatcher(rules);
        bool actual = matcher.IsMatch(domain);
        Assert.AreEqual(expected, actual, $"{desc} failed");
    }

    [TestMethod]
    [DataRow(new string[] { "google.com", "com" }, "x.com", true, "Coverage dedup: when com exists, google.com is discarded, x.com still matches")]
    [DataRow(new string[] { "a.b.com", "b.com", "com" }, "x.y.com", true, "Multi-level coverage dedup: when com exists, upper domains all discarded")]
    [DataRow(new string[] { "a.b.com", "b.com" }, "x.b.com", true, "Partial coverage dedup: b.com covers a.b.com, x.b.com matches b.com")]
    public void TestDeduplicationAndCoverage(string[] rules, string domain, bool expected, string desc)
    {
        var matcher = CreateMatcher(rules);
        bool actual = matcher.IsMatch(domain);
        Assert.AreEqual(expected, actual, $"{desc} failed");
    }

    [TestMethod]
    [DataRow(new string[] { "com" }, "COM", true, "All uppercase TLD request")]
    [DataRow(new string[] { "中文.com" }, "www.中文.com", true, "Unicode domain (not Punycode encoded)")]
    [DataRow(new string[] { "😀.com" }, "a.😀.com", true, "Emoji domain (test multi-byte character comparison)")]
    [DataRow(new string[] { "com" }, "comcom", false, "Boundary guard: comcom should not match com")]
    [DataRow(new string[] { "google.com" }, "google.com:8080", false, "Request with port (strictly isolated from port)")]
    [DataRow(new string[] { "com.google" }, "google.com", false, "Reverse match guard: com.google should not match google.com")]
    public void TestExtremeEdgeCases(string[] rules, string domain, bool expected, string desc)
    {
        var matcher = new DomainMatcher();
        matcher.Load(rules);
        bool actual = matcher.IsMatch(domain);
        Assert.AreEqual(expected, actual, $"{desc} failed");
    }

    [TestMethod]
    public void TestEmptyRulesAndInputs()
    {
        var matcher = CreateMatcher(new string[0]);
        Assert.IsFalse(matcher.IsMatch("google.com"), "Empty rule set should not match any domain");

        var matcher2 = CreateMatcher(new[] { "google.com" });
        Assert.IsFalse(matcher2.IsMatch(""), "Empty request domain should not match");
        Assert.IsFalse(matcher2.IsMatch(null), "Null request domain should not throw exception and return false");
    }

    [TestMethod]
    public void TestMultilineAndComments()
    {
        var rules = new[] { "# this is a comment", "", "  ", "google.com" };
        var matcher = CreateMatcher(rules);
        Assert.IsTrue(matcher.IsMatch("a.google.com"), "Rules with comments and blank lines: should be filtered and match normally");
    }

    [TestMethod]
    public void TestDuplicateCaseInsensitiveRules()
    {
        var rules = new[] { "google.com", "GOOGLE.COM", "Google.Com" };
        var matcher = CreateMatcher(rules);
        Assert.IsTrue(matcher.IsMatch("www.google.com"), "Duplicate rules with different case: merged into one and successfully matched");
    }

    [TestMethod]
    public void TestUltraLongDomain()
    {
        var matcher = CreateMatcher(new[] { "com" });
        Assert.IsTrue(matcher.IsMatch("a.b.c.d.e.f.g.h.i.j.k.com"), "Very long domain: still matches quickly");
    }

    [TestMethod]
    public void TestReloadRules()
    {
        var matcher = CreateMatcher(new[] { "google.com" });
        Assert.IsTrue(matcher.IsMatch("www.google.com"), "Initial load should match");

        // Reload with new rules, verify old rules are completely replaced
        matcher.Load(new[] { "facebook.com" });
        Assert.IsFalse(matcher.IsMatch("www.google.com"), "After reload, old rules should be invalid");
        Assert.IsTrue(matcher.IsMatch("www.facebook.com"), "After reload, new rules should take effect");
    }

    [TestMethod]
    public void TestCaseInsensitiveDeduplicationLeak()
    {
        // Input three domains that are case-different but essentially the same
        var rules = new[] { "com", "COM", "Com" };
        var matcher = new DomainMatcher();
        matcher.Load(rules);

        // 1. Behavior test: should still match correctly
        Assert.IsTrue(matcher.IsMatch("google.com"), "Should match");


        // Core assertion: 3 case-different identical domains, dedup should leave only 1
        Assert.AreEqual(1, GetInternalPatternsCount(matcher), "Case-different duplicate domains not fully deduplicated, internal array length should be 1");
    }


    [TestMethod]
    public void TestMalformedRules()
    {
        // Various invalid rules
        var rules = new[] { ".", "..", "...", "*", ".*", "*.", " * . ", "com..", ".com" };
        var matcher = new DomainMatcher();
        matcher.Load(rules); // Should not throw exception

        // Only com is valid (from .com)
        Assert.IsTrue(matcher.IsMatch("google.com"), "After cleaning, com should be retained");
        Assert.IsFalse(matcher.IsMatch("google.org"), "Should not match org");
    }

    [TestMethod]
    [DoNotParallelize]
    public void PerformanceBenchmark_MassiveRulesAndConcurrentMatch()
    {
        // ================= 1. Prepare massive rules (generate 50,000 random domains) =================
        var random = new Random(42);
        var rules = new HashSet<string>(50000); // Use HashSet to auto-deduplicate identical domains

        var tlds = new[] { "com", "net", "org", "io", "cn", "dev", "app" };

        for (int i = 0; i < 50000; i++)
        {
            // Randomly generate 3-10 character lowercase subdomains
            int len1 = random.Next(3, 11);
            int len2 = random.Next(3, 11);

            string part1 = new string(Enumerable.Range(0, len1).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray());
            string part2 = new string(Enumerable.Range(0, len2).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray());
            string tld = tlds[random.Next(tlds.Length)];

            // Mix generation of second-level (xxx.com) and third-level (xxx.yyy.net) domains
            if (random.Next(2) == 0)
                rules.Add($"{part1}.{tld}");
            else
                rules.Add($"{part1}.{part2}.{tld}");
        }

        // Pick a random one from generated rules as a guaranteed hit target
        string hitDomain = rules.ElementAt(random.Next(rules.Count));
        // Construct a miss target that is definitely not in the rules
        string missDomain = "zzz.nonexistent.invalid";

        var matcher = new DomainMatcher();

        // Test Load performance (tens of thousands of rules cleaning, sorting, deduplication)
        var loadSw = System.Diagnostics.Stopwatch.StartNew();
        matcher.Load(rules);
        loadSw.Stop();

        int patternCount = GetInternalPatternsCount(matcher);
        TestContext.WriteLine($"[Load Time] Loading {rules.Count} rules took: {loadSw.Elapsed.TotalMilliseconds:F2} ms");
        TestContext.WriteLine($"[Rule Compression] After dedup and parent domain coverage remaining: {patternCount} (compression ratio: {(1.0 - (double)patternCount / rules.Count) * 100:F1}%)");

        // ================= 2. Warm up JIT =================
        matcher.IsMatch(hitDomain);
        matcher.IsMatch(missDomain);

        // ================= 3. Single-thread benchmark (1 million iterations) =================
        int singleThreadIterations = 1_000_000;
        var singleSw = System.Diagnostics.Stopwatch.StartNew();

        for (int i = 0; i < singleThreadIterations; i++)
        {
            var domain = (i % 2 == 0) ? hitDomain : missDomain;
            matcher.IsMatch(domain);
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
            var domain = (i % 2 == 0) ? hitDomain : missDomain;
            matcher.IsMatch(domain);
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

        // Assert: 5M concurrent matches should not exceed 1000ms
        Assert.IsLessThan(1000, parallelSw.Elapsed.TotalMilliseconds, "Concurrent match performance did not meet target!");
        // Assert: no GC collections should occur during matching
        Assert.AreEqual(0, gen0After - gen0Before, "No Gen0 GC should occur during matching!");
    }


    // Helper method: get internal _patterns array length via reflection
    private int GetInternalPatternsCount(DomainMatcher matcher)
    {
        var patternsField = typeof(DomainMatcher).GetField("_patterns", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(patternsField, "Could not find internal field _patterns");
        var patternsArray = patternsField!.GetValue(matcher) as string[];
        Assert.IsNotNull(patternsArray, "Internal field _patterns is not string[]");
        return patternsArray!.Length;
    }
}
