namespace Socks5Forwarder.Rules;

public class DomainMatcher
{
    private string[] _patterns = Array.Empty<string>();

    public void Load(IEnumerable<string>? domains)
    {
        if (domains == null)
        {
            _patterns = Array.Empty<string>();
            return;
        }

        var list = new List<string>();

        foreach (var domain in domains)
        {
            if (string.IsNullOrWhiteSpace(domain)) continue;

            var trimmed = domain.Trim();
            if (trimmed[0] == '#') continue;

            var cleanDomain = trimmed.Trim('.').Trim('*').Trim('.');
            if (cleanDomain.Length > 0) list.Add(cleanDomain);
        }

        list.Sort(RightToLeftComparer.Instance);

        var patternList = new List<string>();
        if (list.Count > 0)
        {
            var last = list[0];
            patternList.Add(last);

            foreach (var current in list.Skip(1))
            {
                bool isCovered = false;
                // Note: must use >= not just >
                if (current.Length >= last.Length &&
                    current.EndsWith(last, StringComparison.OrdinalIgnoreCase))
                {
                    if (current.Length == last.Length)
                    {
                        isCovered = true; // Same length and case-insensitive equal, complete dedup
                    }
                    else if (current[current.Length - last.Length - 1] == '.')
                    {
                        isCovered = true; // Parent domain covers, skip
                    }
                }

                if (!isCovered)
                {
                    patternList.Add(current);
                    last = current;
                }
            }
        }
        _patterns = patternList.ToArray();
    }

    public bool IsMatch(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return false;

        var cleanDomain = domain.TrimStart('.');
        if (cleanDomain.Length == 0) return false;

        int index = Array.BinarySearch(_patterns, cleanDomain, RightToLeftComparer.Instance);

        if (index >= 0) return true;

        int largerIndex = ~index;

        if (largerIndex > 0)
        {
            string candidate = _patterns[largerIndex - 1];

            if (cleanDomain.Length > candidate.Length &&
                cleanDomain.EndsWith(candidate, StringComparison.OrdinalIgnoreCase) &&
                cleanDomain[cleanDomain.Length - candidate.Length - 1] == '.')
            {
                return true;
            }
        }

        return false;
    }

    private class RightToLeftComparer : IComparer<string>
    {
        public static readonly RightToLeftComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            int xLen = x.Length;
            int yLen = y.Length;
            int minLen = Math.Min(xLen, yLen);

            for (int i = 1; i <= minLen; i++)
            {
                char a = x[xLen - i];
                char b = y[yLen - i];

                if (a != b)
                {
                    if (a >= 'A' && a <= 'Z') a = (char)(a | 0x20);
                    if (b >= 'A' && b <= 'Z') b = (char)(b | 0x20);

                    if (a != b) return a - b;
                }
            }

            return xLen.CompareTo(yLen);
        }
    }
}
