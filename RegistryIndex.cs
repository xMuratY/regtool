using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;

namespace RegTool;

public struct KeyRec
{
    public int Name;        // string id
    public int Parent;      // key id, -1 for hive roots
    public int FirstValue;  // index into Values
    public int ValueCount;
    public int End;         // keys are stored in DFS pre-order: subtree = [id, End)
}

public struct ValRec
{
    public int Name;  // string id
    public int Data;  // string id (formatted data)
    public uint Type;
}

/// <summary>In-memory snapshot of the registry, laid out for fast parallel scanning.</summary>
public sealed class RegistryIndex
{
    public required KeyRec[] Keys { get; init; }
    public required ValRec[] Values { get; init; }
    public required StringTable Strings { get; init; }
    public required DateTime BuiltAt { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required int Denied { get; init; }
    public required int Threads { get; init; }

    public string GetKeyPath(int key)
    {
        Span<int> chain = stackalloc int[600];
        int n = 0, len = 0;
        for (int k = key; k >= 0 && n < chain.Length; k = Keys[k].Parent)
        {
            chain[n++] = k;
            len += Strings.Offsets[Keys[k].Name + 1] - Strings.Offsets[Keys[k].Name] + 1;
        }
        return string.Create(Math.Max(0, len - 1), (this, chain[..n].ToArray()), static (dst, st) =>
        {
            var (idx, ch) = st;
            int p = 0;
            for (int i = ch.Length - 1; i >= 0; i--)
            {
                var s = idx.Strings.Span(idx.Keys[ch[i]].Name);
                s.CopyTo(dst[p..]);
                p += s.Length;
                if (i > 0) dst[p++] = '\\';
            }
        });
    }

    /// <summary>Finds a key by its full (normalized) path. Returns -1 if not present in the index.</summary>
    public int FindKey(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return -1;
        int k = -1;
        // roots: keys with Parent == -1, consecutive at top level
        for (int r = 0; r < Keys.Length; r = Keys[r].End)
        {
            if (Strings.Span(Keys[r].Name).Equals(parts[0], StringComparison.OrdinalIgnoreCase)) { k = r; break; }
        }
        if (k < 0) return -1;
        for (int i = 1; i < parts.Length; i++)
        {
            int found = -1;
            for (int c = k + 1; c < Keys[k].End; c = Keys[c].End)
            {
                if (Strings.Span(Keys[c].Name).Equals(parts[i], StringComparison.OrdinalIgnoreCase)) { found = c; break; }
            }
            if (found < 0) return -1;
            k = found;
        }
        return k;
    }
}

/// <summary>
/// Parallel registry scanner. Each worker thread owns a chunk (its own string pool + key/value lists),
/// subtrees are distributed with a work-sharing scheme (idle workers receive the oldest pending subtrees),
/// and at the end chunks are merged into a DFS-ordered index.
/// </summary>
public sealed class IndexBuilder
{
    private struct CKey { public int Name, ParentChunk, ParentLocal, Ordinal; }
    private struct CVal { public int Name, Data; public uint Type; }
    private struct CRange { public int KeyChunk, KeyLocal, First, Count; }
    private struct WorkItem { public nint Handle; public int KeyChunk, KeyLocal; public bool SkipSid; }

    private sealed class Chunk(int id)
    {
        public readonly int Id = id;
        public readonly StringPoolBuilder Pool = new();
        public readonly GrowList<CKey> Keys = new(1 << 12);
        public readonly GrowList<CVal> Vals = new(1 << 14);
        public readonly GrowList<CRange> Ranges = new(1 << 12);
        public int Denied;
        public char[] NameBuf = new char[512];
        public byte[] DataBuf = new byte[1 << 14];
        public char[] FmtBuf = new char[1 << 14];
        public readonly char[] KeyNameBuf = new char[1024];
    }

    private readonly ConcurrentQueue<WorkItem> _shared = new();
    private readonly List<Chunk> _chunks = new();
    private long _pending;
    private int _idle;
    private string _sid = "";

    public volatile bool Merging;
    public TimeSpan ScanTime;

    public long ScannedKeys
    {
        get { long n = 0; lock (_chunks) foreach (var c in _chunks) n += c.Keys.Count; return n; }
    }

    public long ScannedValues
    {
        get { long n = 0; lock (_chunks) foreach (var c in _chunks) n += c.Vals.Count; return n; }
    }

    public RegistryIndex Build(CancellationToken ct, int threads = 0)
    {
        var sw = Stopwatch.StartNew();
        // The kernel's registry locks limit scaling: measured ~1.8x at 4-6 threads, and slower again beyond ~8.
        if (threads <= 0) threads = Math.Clamp(Environment.ProcessorCount, 2, 6);
        try { _sid = WindowsIdentity.GetCurrent().User?.Value ?? ""; } catch { _sid = ""; }

        // Chunk 0 holds the hive roots.
        // HKCU is indexed directly; its copy under HKEY_USERS\<sid> is skipped to avoid duplicates.
        // HKCR and HKCC are merged/linked views of HKLM/HKU and are not indexed separately.
        var root = new Chunk(0);
        lock (_chunks) _chunks.Add(root);
        (string name, nint h)[] hives =
        [
            ("HKEY_LOCAL_MACHINE", Native.HKEY_LOCAL_MACHINE),
            ("HKEY_CURRENT_USER", Native.HKEY_CURRENT_USER),
            ("HKEY_USERS", Native.HKEY_USERS),
        ];
        for (int i = 0; i < hives.Length; i++)
        {
            int nameId = root.Pool.Add(hives[i].name);
            int local = root.Keys.Add(new CKey { Name = nameId, ParentChunk = -1, ParentLocal = 0, Ordinal = i });
            _shared.Enqueue(new WorkItem { Handle = hives[i].h, KeyChunk = 0, KeyLocal = local, SkipSid = hives[i].h == Native.HKEY_USERS });
        }
        _pending = hives.Length;

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            var chunk = new Chunk(t + 1);
            lock (_chunks) _chunks.Add(chunk);
            workers[t] = new Thread(() => Worker(chunk, ct)) { IsBackground = true, Name = "RegScan" + t };
        }
        foreach (var w in workers) w.Start();
        foreach (var w in workers) w.Join();

        while (_shared.TryDequeue(out var leftover)) Native.Close(leftover.Handle);
        ct.ThrowIfCancellationRequested();

        ScanTime = sw.Elapsed;
        Merging = true;
        var index = Merge(sw, threads);
        return index;
    }

    private void Worker(Chunk c, CancellationToken ct)
    {
        var local = new List<WorkItem>(256);
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested) return;
                WorkItem item;
                if (local.Count > 0)
                {
                    item = local[^1];
                    local.RemoveAt(local.Count - 1);
                }
                else if (!_shared.TryDequeue(out item))
                {
                    Interlocked.Increment(ref _idle);
                    bool got = false;
                    var spin = new SpinWait();
                    while (!ct.IsCancellationRequested)
                    {
                        if (_shared.TryDequeue(out item)) { got = true; break; }
                        if (Interlocked.Read(ref _pending) == 0) break;
                        spin.SpinOnce();
                    }
                    Interlocked.Decrement(ref _idle);
                    if (!got) return;
                }

                int pushed = ProcessKey(c, item, local);
                Interlocked.Add(ref _pending, pushed - 1);

                // Share work: when someone is idle and nothing is queued, hand over the oldest
                // (usually largest) half of our pending subtrees.
                if (local.Count > 1 && Volatile.Read(ref _idle) > 0 && _shared.IsEmpty)
                {
                    int give = local.Count / 2;
                    for (int i = 0; i < give; i++) _shared.Enqueue(local[i]);
                    local.RemoveRange(0, give);
                }
            }
        }
        finally
        {
            foreach (var w in local) Native.Close(w.Handle);
        }
    }

    private unsafe int ProcessKey(Chunk c, in WorkItem item, List<WorkItem> local)
    {
        nint h = item.Handle;
        uint subCount = 0, maxSub = 0, valCount = 0, maxValName = 0, maxValData = 0;
        int rc = Native.RegQueryInfoKeyW(h, null, null, 0, &subCount, &maxSub, null, &valCount, &maxValName, &maxValData, null, null);
        if (rc != 0)
        {
            // No query right: we can still try to enumerate subkeys.
            subCount = uint.MaxValue;
            valCount = 0;
        }

        if (valCount > 0)
        {
            if (c.NameBuf.Length < maxValName + 2) c.NameBuf = new char[maxValName + 2];
            if (c.DataBuf.Length < maxValData) c.DataBuf = new byte[Math.Max(maxValData, (uint)c.DataBuf.Length * 2)];
            int first = c.Vals.Count;
            // IMPORTANT: pass buffer sizes that match this key's maxima, not the (possibly huge) buffer capacity.
            // RegEnumValueW allocates an internal temp buffer sized from *lpcbData on every call; passing a
            // large size made enumeration ~10x slower and serialized threads on the process heap.
            uint nameCap = maxValName + 2, dataCap = maxValData;
            for (uint i = 0; i < valCount; i++)
            {
                uint type = 0, nl, dl;
                int r;
                while (true)
                {
                    fixed (char* pn = c.NameBuf)
                    fixed (byte* pd = c.DataBuf)
                    {
                        nl = nameCap;
                        dl = dataCap;
                        r = Native.RegEnumValueW(h, i, pn, &nl, 0, &type, pd, &dl);
                    }
                    if (r != Native.ERROR_MORE_DATA) break;
                    // Data or name grew since RegQueryInfoKey (volatile keys) -> grow and retry.
                    if (dl > dataCap)
                    {
                        dataCap = dl + 1024;
                        if (c.DataBuf.Length < dataCap) c.DataBuf = new byte[dataCap];
                    }
                    else if (nameCap < 32770)
                    {
                        nameCap = 32770;
                        if (c.NameBuf.Length < nameCap) c.NameBuf = new char[nameCap];
                    }
                    else break;
                }
                if (r == Native.ERROR_NO_MORE_ITEMS) break;
                if (r != 0) continue;
                int nameId = c.Pool.Add(c.NameBuf.AsSpan(0, (int)nl));
                int len = RegFormat.Format(type, c.DataBuf.AsSpan(0, (int)Math.Min(dl, (uint)c.DataBuf.Length)), ref c.FmtBuf);
                int dataId = c.Pool.Add(c.FmtBuf.AsSpan(0, len));
                c.Vals.Add(new CVal { Name = nameId, Data = dataId, Type = type });
            }
            if (c.Vals.Count > first)
                c.Ranges.Add(new CRange { KeyChunk = item.KeyChunk, KeyLocal = item.KeyLocal, First = first, Count = c.Vals.Count - first });
        }

        int pushed = 0;
        if (subCount > 0)
        {
            int ord = 0;
            fixed (char* pk = c.KeyNameBuf)
            {
                for (uint i = 0; i < subCount; i++)
                {
                    uint nl = (uint)c.KeyNameBuf.Length;
                    int r = Native.RegEnumKeyExW(h, i, pk, &nl, 0, null, null, null);
                    if (r == Native.ERROR_NO_MORE_ITEMS) break;
                    if (r != 0) continue;
                    var name = new ReadOnlySpan<char>(pk, (int)nl);
                    if (item.SkipSid && _sid.Length > 0 && name.Equals(_sid, StringComparison.OrdinalIgnoreCase)) continue;

                    int nameId = c.Pool.Add(name);
                    int localIdx = c.Keys.Add(new CKey { Name = nameId, ParentChunk = item.KeyChunk, ParentLocal = item.KeyLocal, Ordinal = ord++ });

                    // Open symbolic links as links (not followed): avoids CurrentControlSet duplicates and cycles.
                    nint ch = 0;
                    r = Native.RegOpenKeyExW(h, pk, Native.REG_OPTION_OPEN_LINK, Native.KEY_QUERY_VALUE | Native.KEY_ENUMERATE_SUB_KEYS, &ch);
                    if (r != 0)
                        r = Native.RegOpenKeyExW(h, pk, Native.REG_OPTION_OPEN_LINK, Native.KEY_ENUMERATE_SUB_KEYS, &ch);
                    if (r == 0)
                    {
                        local.Add(new WorkItem { Handle = ch, KeyChunk = c.Id, KeyLocal = localIdx });
                        pushed++;
                    }
                    else c.Denied++;
                }
            }
        }

        Native.Close(h);
        return pushed;
    }

    private RegistryIndex Merge(Stopwatch sw, int threads)
    {
        Chunk[] chunks;
        lock (_chunks) chunks = _chunks.ToArray();
        int nc = chunks.Length;
        int[] keyBase = new int[nc], valBase = new int[nc], strBase = new int[nc], charBase = new int[nc];
        long tk = 0, tv = 0, ts = 0, tch = 0;
        int denied = 0;
        for (int i = 0; i < nc; i++)
        {
            var c = chunks[i];
            keyBase[i] = (int)tk; valBase[i] = (int)tv; strBase[i] = (int)ts; charBase[i] = (int)tch;
            tk += c.Keys.Count; tv += c.Vals.Count; ts += c.Pool.Count; tch += c.Pool.CharCount;
            denied += c.Denied;
        }
        if (tch > Array.MaxLength || tk > int.MaxValue || tv > int.MaxValue)
            throw new InvalidOperationException("Registry is too large to index.");
        int totalK = (int)tk, totalV = (int)tv, totalS = (int)ts;

        // --- strings: concatenate chunk pools
        var chars = new char[tch];
        var offsets = new int[totalS + 1];
        for (int i = 0; i < nc; i++)
        {
            chunks[i].Pool.CopyTo(chars, charBase[i], offsets, strBase[i]);
            chunks[i].Pool.Clear();
        }
        offsets[totalS] = (int)tch;

        // --- keys/values in scan order
        var oName = new int[totalK];
        var oParent = new int[totalK];
        var oOrd = new int[totalK];
        var oVFirst = new int[totalK];
        var oVCount = new int[totalK];
        var oVals = new ValRec[totalV];
        for (int ci = 0; ci < nc; ci++)
        {
            var c = chunks[ci];
            int kb = keyBase[ci], sb = strBase[ci], vb = valBase[ci];
            var ks = c.Keys.Items;
            for (int i = 0; i < c.Keys.Count; i++)
            {
                ref var ck = ref ks[i];
                oName[kb + i] = sb + ck.Name;
                oParent[kb + i] = ck.ParentChunk < 0 ? -1 : keyBase[ck.ParentChunk] + ck.ParentLocal;
                oOrd[kb + i] = ck.Ordinal;
            }
            var vs = c.Vals.Items;
            for (int i = 0; i < c.Vals.Count; i++)
                oVals[vb + i] = new ValRec { Name = sb + vs[i].Name, Data = sb + vs[i].Data, Type = vs[i].Type };
            var rs = c.Ranges.Items;
            for (int i = 0; i < c.Ranges.Count; i++)
            {
                int k = keyBase[rs[i].KeyChunk] + rs[i].KeyLocal;
                oVFirst[k] = vb + rs[i].First;
                oVCount[k] = rs[i].Count;
            }
        }
        lock (_chunks) _chunks.Clear(); // drop chunk memory

        // --- children (CSR), siblings placed by enumeration ordinal
        var childCount = new int[totalK];
        var roots = new List<int>();
        for (int k = 0; k < totalK; k++)
        {
            int p = oParent[k];
            if (p >= 0) childCount[p]++; else roots.Add(k);
        }
        roots.Sort((a, b) => oOrd[a].CompareTo(oOrd[b]));
        var childStart = new int[totalK + 1];
        for (int k = 0; k < totalK; k++) childStart[k + 1] = childStart[k] + childCount[k];
        var children = new int[childStart[totalK]];
        for (int k = 0; k < totalK; k++)
        {
            int p = oParent[k];
            if (p >= 0) children[childStart[p] + oOrd[k]] = k;
        }

        // --- DFS pre-order layout
        var keys = new KeyRec[totalK];
        var newId = new int[totalK];
        var stackK = new int[1024];
        var stackI = new int[1024];
        int pos = 0;
        foreach (int r in roots)
        {
            int sp = 0;
            Enter(r);
            while (sp > 0)
            {
                int top = stackK[sp - 1];
                int it = stackI[sp - 1];
                if (it < childCount[top])
                {
                    stackI[sp - 1] = it + 1;
                    Enter(children[childStart[top] + it]);
                }
                else
                {
                    keys[newId[top]].End = pos;
                    sp--;
                }
            }

            void Enter(int k)
            {
                int nid = pos++;
                newId[k] = nid;
                keys[nid] = new KeyRec
                {
                    Name = oName[k],
                    Parent = oParent[k] < 0 ? -1 : newId[oParent[k]],
                    FirstValue = oVFirst[k],
                    ValueCount = oVCount[k],
                };
                if (sp == stackK.Length)
                {
                    Array.Resize(ref stackK, sp * 2);
                    Array.Resize(ref stackI, sp * 2);
                }
                stackK[sp] = k; stackI[sp] = 0; sp++;
            }
        }

        // --- values in key order (contiguous per key)
        var vals = new ValRec[totalV];
        int vp = 0;
        for (int k = 0; k < pos; k++)
        {
            ref var kr = ref keys[k];
            Array.Copy(oVals, kr.FirstValue, vals, vp, kr.ValueCount);
            kr.FirstValue = vp;
            vp += kr.ValueCount;
        }
        if (pos != totalK) Array.Resize(ref keys, pos);
        if (vp != totalV) Array.Resize(ref vals, vp);

        // --- usage flags: lets the search skip strings that cannot match the selected targets
        var flags = new byte[totalS];
        for (int k = 0; k < keys.Length; k++) flags[keys[k].Name] |= RegFormat.FlagKeyName;
        for (int v = 0; v < vals.Length; v++)
        {
            flags[vals[v].Name] |= RegFormat.FlagValueName;
            flags[vals[v].Data] |= RegFormat.Category(vals[v].Type);
        }

        return new RegistryIndex
        {
            Keys = keys,
            Values = vals,
            Strings = new StringTable(chars, offsets, flags),
            BuiltAt = DateTime.Now,
            Elapsed = sw.Elapsed,
            Denied = denied,
            Threads = threads,
        };
    }
}
