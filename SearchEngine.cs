using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace RegTool;

public enum MatchMode { Contains, Whole, StartsWith, EndsWith, Wildcard, Regex }

public sealed class SearchOptions
{
    public string Text = "";
    public MatchMode Mode = MatchMode.Contains;
    public bool MatchCase;
    public bool InKeys = true, InValueNames = true, InData = true;
    public bool TypeString = true, TypeNumber = true, TypeBinary;
    public int ScopeKey = -1;          // -1 = whole index
    public string? PathFilter;         // key path must contain this (wildcards * ? allowed); can be used alone
    public bool PathFilterExclude;     // invert path filter
}

public readonly struct SearchHit(int key, int value, byte what)
{
    public readonly int Key = key;
    public readonly int Value = value;   // -1 = key match
    public readonly byte What = what;    // SearchEngine.What* bits
}

public static class SearchEngine
{
    public const byte WhatKey = 1, WhatName = 2, WhatData = 4, WhatPath = 8;

    public delegate bool SpanMatcher(ReadOnlySpan<char> s);

    /// <summary>Creates the text matcher; throws ArgumentException for an invalid regex.</summary>
    public static SpanMatcher CreateMatcher(SearchOptions o)
    {
        var cmp = o.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string t = o.Text;
        var ro = RegexOptions.CultureInvariant | RegexOptions.Compiled | (o.MatchCase ? 0 : RegexOptions.IgnoreCase);
        switch (o.Mode)
        {
            case MatchMode.Whole: return s => s.Equals(t, cmp);
            case MatchMode.StartsWith: return s => s.StartsWith(t, cmp);
            case MatchMode.EndsWith: return s => s.EndsWith(t, cmp);
            case MatchMode.Wildcard:
            {
                var rx = WildcardRegex(t, ro);
                return s => rx.IsMatch(s);
            }
            case MatchMode.Regex:
            {
                var rx = new Regex(t, ro);
                return s => rx.IsMatch(s);
            }
            default:
                return s => s.Contains(t, cmp);
        }
    }

    private static Regex WildcardRegex(string t, RegexOptions ro) =>
        new("^" + Regex.Escape(t).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", ro | RegexOptions.Singleline);

    /// <summary>
    /// Path matcher (always case-insensitive). Plain text = "path contains"; with * or ? = wildcard over the full path.
    /// Hive abbreviations (HKLM\, HKCU\ ...) are expanded.
    /// </summary>
    public static SpanMatcher CreatePathMatcher(string filter)
    {
        string p = filter.Trim().Replace('/', '\\');
        int slash = p.IndexOf('\\');
        string first = slash < 0 ? p : p[..slash];
        foreach (var h in LiveRegistry.Hives)
        {
            if (h.Short.Equals(first, StringComparison.OrdinalIgnoreCase))
            {
                p = h.Full + (slash < 0 ? "" : p[slash..]);
                break;
            }
        }
        if (p.AsSpan().IndexOfAny('*', '?') >= 0)
        {
            var rx = WildcardRegex(p, RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.IgnoreCase);
            return s => rx.IsMatch(s);
        }
        return s => s.Contains(p, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Search:
    ///  - optional path filter: full key paths are rebuilt on the fly in a reusable buffer (DFS order makes this cheap)
    ///  - text: every distinct string in the pool is tested once (in parallel) -> bit map,
    ///    then keys/values are scanned in parallel blocks using the bit map.
    /// With an empty text and a path filter, matching keys themselves are returned.
    /// Results come back in registry (DFS) order.
    /// </summary>
    public static SearchHit[] Search(RegistryIndex idx, SearchOptions o, CancellationToken ct)
    {
        bool hasText = o.Text.Length > 0;
        bool hasPath = !string.IsNullOrWhiteSpace(o.PathFilter);
        if (!hasText && !hasPath) return [];

        var po = new ParallelOptions { CancellationToken = ct };
        var keys = idx.Keys;
        var vals = idx.Values;
        int start = 0, end = keys.Length;
        if (o.ScopeKey >= 0 && o.ScopeKey < keys.Length) { start = o.ScopeKey; end = keys[o.ScopeKey].End; }

        bool[]? pathOk = hasPath ? MatchPaths(idx, start, end, CreatePathMatcher(o.PathFilter!), o.PathFilterExclude, po) : null;

        if (!hasText)
        {
            var list = new List<SearchHit>();
            for (int k = start; k < end; k++)
                if (pathOk![k - start]) list.Add(new SearchHit(k, -1, WhatPath));
            return list.ToArray();
        }

        var match = CreateMatcher(o);
        byte want = 0;
        if (o.InKeys) want |= RegFormat.FlagKeyName;
        if (o.InValueNames) want |= RegFormat.FlagValueName;
        byte dataTypes = 0;
        if (o.InData)
        {
            if (o.TypeString) dataTypes |= RegFormat.FlagString;
            if (o.TypeNumber) dataTypes |= RegFormat.FlagNumber;
            if (o.TypeBinary) dataTypes |= RegFormat.FlagBinary;
        }
        want |= dataTypes;
        if (want == 0) return [];

        // Phase 1: test unique strings.
        var st = idx.Strings;
        char[] chars = st.Chars;
        int[] offs = st.Offsets;
        byte[] flags = st.Flags;
        int ns = st.Count;
        var hit = new bool[ns];
        Parallel.ForEach(Partitioner.Create(0, ns, 8192), po, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
            {
                if ((flags[i] & want) != 0)
                    hit[i] = match(new ReadOnlySpan<char>(chars, offs[i], offs[i + 1] - offs[i]));
            }
        });

        // Phase 2: walk keys/values (contiguous range thanks to DFS layout).
        bool inKeys = o.InKeys, inNames = o.InValueNames;
        const int Block = 4096;
        int blocks = (end - start + Block - 1) / Block;
        var parts = new List<SearchHit>?[blocks];
        Parallel.For(0, blocks, po, b =>
        {
            List<SearchHit>? list = null;
            int kEnd = Math.Min(end, start + (b + 1) * Block);
            for (int k = start + b * Block; k < kEnd; k++)
            {
                if (pathOk != null && !pathOk[k - start]) continue;
                ref var kr = ref keys[k];
                if (inKeys && hit[kr.Name]) (list ??= new()).Add(new SearchHit(k, -1, WhatKey));
                int vEnd = kr.FirstValue + kr.ValueCount;
                for (int v = kr.FirstValue; v < vEnd; v++)
                {
                    ref var vr = ref vals[v];
                    byte w = 0;
                    if (inNames && hit[vr.Name]) w |= WhatName;
                    if ((RegFormat.Category(vr.Type) & dataTypes) != 0 && hit[vr.Data]) w |= WhatData;
                    if (w != 0) (list ??= new()).Add(new SearchHit(k, v, w));
                }
            }
            parts[b] = list;
        });

        int total = 0;
        foreach (var p in parts) total += p?.Count ?? 0;
        var result = new SearchHit[total];
        int pos = 0;
        foreach (var p in parts)
        {
            if (p == null) continue;
            p.CopyTo(result, pos);
            pos += p.Count;
        }
        return result;
    }

    /// <summary>
    /// Tests the full path of every key in [start, end). Paths are built incrementally in a char buffer:
    /// in DFS order each key's path = (path of the nearest stacked ancestor) + "\" + name, so no strings are allocated.
    /// </summary>
    private static bool[] MatchPaths(RegistryIndex idx, int start, int end, SpanMatcher pm, bool exclude, ParallelOptions po)
    {
        var keys = idx.Keys;
        var st = idx.Strings;
        var res = new bool[end - start];
        const int Block = 4096;
        int blocks = (end - start + Block - 1) / Block;
        Parallel.For(0, blocks, po, b =>
        {
            int kStart = start + b * Block, kEnd = Math.Min(end, kStart + Block);
            char[] buf = new char[4096];
            int[] stackK = new int[1024], stackL = new int[1024];
            int sp = 0;

            void Push(int k)
            {
                int parentLen = sp > 0 ? stackL[sp - 1] : 0;
                var name = st.Span(keys[k].Name);
                int need = parentLen + 1 + name.Length;
                if (need > buf.Length) Array.Resize(ref buf, Math.Max(need, buf.Length * 2));
                int len = parentLen;
                if (sp > 0) buf[len++] = '\\';
                name.CopyTo(buf.AsSpan(len));
                len += name.Length;
                if (sp == stackK.Length) { Array.Resize(ref stackK, sp * 2); Array.Resize(ref stackL, sp * 2); }
                stackK[sp] = k; stackL[sp] = len; sp++;
            }

            // seed the stack with the ancestors of the first key of the block
            var chain = new List<int>();
            for (int a = keys[kStart].Parent; a >= 0; a = keys[a].Parent) chain.Add(a);
            for (int i = chain.Count - 1; i >= 0; i--) Push(chain[i]);

            for (int k = kStart; k < kEnd; k++)
            {
                int p = keys[k].Parent;
                while (sp > 0 && stackK[sp - 1] != p) sp--;
                Push(k);
                res[k - start] = pm(buf.AsSpan(0, stackL[sp - 1])) != exclude;
            }
        });
        return res;
    }

    public static string DescribeWhat(byte what)
    {
        if (what == WhatKey) return "Key name";
        if (what == WhatPath) return "Path";
        var sb = new StringBuilder();
        if ((what & WhatName) != 0) sb.Append("Value name");
        if ((what & WhatData) != 0) { if (sb.Length > 0) sb.Append(" + "); sb.Append("Data"); }
        return sb.ToString();
    }
}
