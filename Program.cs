using System.Diagnostics;

namespace RegTool;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--bench")
            return Bench(args.Skip(1).ToArray());

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    /// <summary>Headless test: RegTool.exe --bench [text...]  (indexes, then runs each search).</summary>
    private static int Bench(string[] queries)
    {
        var sw = Stopwatch.StartNew();
        var builder = new IndexBuilder();
        int threads = int.TryParse(Environment.GetEnvironmentVariable("REGTOOL_THREADS"), out var tt) ? tt : 0;
        var idx = builder.Build(CancellationToken.None, threads);
        Console.WriteLine($"Index: {idx.Keys.Length:N0} keys, {idx.Values.Length:N0} values, {idx.Strings.Count:N0} strings, " +
                          $"{idx.Strings.Chars.Length:N0} chars, denied {idx.Denied:N0}, {idx.Threads} threads, {idx.Elapsed.TotalMilliseconds:N0} ms (scan {builder.ScanTime.TotalMilliseconds:N0} ms)");
        GC.Collect();
        Console.WriteLine($"Managed heap: {GC.GetTotalMemory(true) / 1048576.0:N0} MB, working set {Environment.WorkingSet / 1048576.0:N0} MB");

        // sanity: path round-trip
        foreach (var p in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion", @"HKEY_CURRENT_USER\Software" })
        {
            int k = idx.FindKey(p);
            Console.WriteLine($"FindKey {p} -> {k} -> {(k >= 0 ? idx.GetKeyPath(k) : "-")}");
        }

        // verify: compare an indexed subtree with the live registry (Microsoft.Win32 API)
        foreach (var root in new[] { @"HKEY_CURRENT_USER\Software", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion" })
        {
            int k = idx.FindKey(root);
            int mism = 0, checkedKeys = 0;
            for (int i = k; i < idx.Keys[k].End; i++)
            {
                string path = idx.GetKeyPath(i);
                var rk = path.StartsWith("HKEY_CURRENT_USER") ? Microsoft.Win32.Registry.CurrentUser : Microsoft.Win32.Registry.LocalMachine;
                string sub = path[(path.IndexOf('\\') + 1)..];
                Microsoft.Win32.RegistryKey? key; try { key = rk.OpenSubKey(sub); } catch { continue; }
                using var _k = key;
                if (key == null) continue;
                checkedKeys++;
                int idxChildren = 0;
                for (int c = i + 1; c < idx.Keys[i].End; c = idx.Keys[c].End) idxChildren++;
                if (key.SubKeyCount != idxChildren || key.ValueCount != idx.Keys[i].ValueCount)
                {
                    if (mism++ < 5) Console.WriteLine($"  mismatch {path}: live {key.SubKeyCount}/{key.ValueCount} index {idxChildren}/{idx.Keys[i].ValueCount}");
                }
            }
            Console.WriteLine($"Verify {root}: {checkedKeys:N0} keys checked, {mism} mismatches");
        }

        foreach (var q in queries)
        {
            // "path=xxx" runs a path-only search, "text|path" combines both
            var opt = new SearchOptions { Text = q, TypeBinary = false };
            if (q.StartsWith("path=")) { opt.Text = ""; opt.PathFilter = q[5..]; }
            else if (q.Contains('|')) { opt.Text = q[..q.IndexOf('|')]; opt.PathFilter = q[(q.IndexOf('|') + 1)..]; }
            for (int run = 0; run < 3; run++)
            {
                sw.Restart();
                var hits = SearchEngine.Search(idx, opt, CancellationToken.None);
                Console.WriteLine($"Search '{q}' run {run}: {hits.Length:N0} hits in {sw.Elapsed.TotalMilliseconds:N1} ms");
                if (run == 0)
                    foreach (var h in hits.Take(5))
                        Console.WriteLine($"   {idx.GetKeyPath(h.Key)} | {(h.Value >= 0 ? idx.Strings.Get(idx.Values[h.Value].Name) : "")} | {SearchEngine.DescribeWhat(h.What)}");
            }
        }
        return 0;
    }
}
