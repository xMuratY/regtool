using System.Diagnostics;
using System.Runtime;
using System.Text;
using Microsoft.Win32;

namespace RegTool;

internal sealed class FastListView : ListView
{
    public FastListView()
    {
        DoubleBuffered = true;
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
        VirtualMode = true;
        VirtualListSize = 0;
    }
}

public sealed class MainForm : Form
{
    private static readonly object DummyTag = new();
    private const uint NotSetType = uint.MaxValue;

    // --- controls
    private readonly ComboBox _searchBox = new() { Width = 340, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly ComboBox _mode = new() { Width = 120, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _matchCase = Check("Match case", false);
    private readonly Button _findAll = new() { Text = "Find All", AutoSize = true };
    private readonly Button _stop = new() { Text = "Stop", AutoSize = true, Enabled = false };
    private readonly Button _rescan = new() { Text = "Rebuild Index", AutoSize = true };
    private readonly CheckBox _inKeys = Check("Keys", true);
    private readonly CheckBox _inNames = Check("Value names", true);
    private readonly CheckBox _inData = Check("Data", true);
    private readonly CheckBox _tStr = Check("String", true);
    private readonly CheckBox _tNum = Check("Number", true);
    private readonly CheckBox _tBin = Check("Binary", false);
    private readonly ComboBox _scope = new() { Width = 170, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _pathFilter = new() { Width = 340, PlaceholderText = "key path contains…  (e.g. Uninstall, HKLM\\SOFTWARE\\*\\Run)" };
    private readonly CheckBox _pathExclude = Check("Exclude", false);
    private readonly TextBox _address = new() { Dock = DockStyle.Fill };
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, PathSeparator = "\\" };
    private readonly FastListView _values = new() { Dock = DockStyle.Fill };
    private readonly FastListView _results = new() { Dock = DockStyle.Fill };
    private readonly Label _resultsHeader = new() { Dock = DockStyle.Top, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Text = "  Results", BackColor = SystemColors.ControlLight };
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly SplitContainer _topSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
    private readonly ToolStripStatusLabel _indexStatus = new() { TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, Visible = false, Width = 120 };
    private readonly ToolStripStatusLabel _searchStatus = new() { AutoSize = true };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 300 };

    // --- state
    private RegistryIndex? _index;
    private Task<RegistryIndex>? _indexTask;
    private IndexBuilder? _builder;
    private CancellationTokenSource? _indexCts, _searchCts;
    private readonly Stopwatch _indexWatch = new();
    private SearchHit[] _hits = [];
    private RegistryIndex? _hitsIndex;
    private readonly Dictionary<int, string> _pathCache = new();
    private List<ValueRow> _valueRows = new();
    private string? _currentPath;

    public MainForm()
    {
        // Sizes below are written for 96 DPI; WinForms scales them to the monitor's DPI.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "RegTool — Fast Registry Explorer";
        Size = new Size(1280, 840);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);
        KeyPreview = true;
        BuildLayout();
        WireEvents();
    }

    private static CheckBox Check(string text, bool on) =>
        new() { Text = text, Checked = on, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };

    private static Label L(string text) =>
        new() { Text = text, AutoSize = true, Margin = new Padding(6, 7, 2, 0) };

    // fixed-width label so the Find / Path boxes line up
    private static Label RowLabel(string text) =>
        new() { Text = text, AutoSize = true, MinimumSize = new Size(62, 0), Margin = new Padding(3, 7, 0, 0) };

    private void BuildLayout()
    {
        _mode.Items.AddRange(["Contains", "Whole string", "Starts with", "Ends with", "Wildcard (* ?)", "Regex"]);
        _mode.SelectedIndex = 0;
        _scope.Items.AddRange(["Entire registry", "Selected key + subkeys"]);
        _scope.SelectedIndex = 0;

        var row1 = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4, 6, 4, 0) };
        row1.Controls.AddRange([RowLabel("Find:"), _searchBox, _mode, _matchCase, _findAll, _stop, _rescan]);

        // Path filter sits right under the search box; it also works on its own (empty "Find").
        var rowPath = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4, 0, 4, 0) };
        rowPath.Controls.AddRange([RowLabel("Path:"), _pathFilter, _pathExclude]);

        var row2 = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4, 0, 4, 4) };
        row2.Controls.AddRange([RowLabel("Look in:"), _inKeys, _inNames, _inData, L("  Types:"), _tStr, _tNum, _tBin,
            L("  Scope:"), _scope]);

        var addressPanel = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, Padding = new Padding(4, 0, 6, 4) };
        addressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        addressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _address.Dock = DockStyle.Fill;
        addressPanel.Controls.Add(new Label { Text = "Address:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(6, 3, 2, 0) }, 0, 0);
        addressPanel.Controls.Add(_address, 1, 0);

        _values.Columns.Add("Name", 260);
        _values.Columns.Add("Type", 150);
        _values.Columns.Add("Data", 700);
        _values.MultiSelect = true;

        _results.Columns.Add("Location", 560);
        _results.Columns.Add("Name", 200);
        _results.Columns.Add("Type", 130);
        _results.Columns.Add("Data", 420);
        _results.Columns.Add("Match", 110);
        _results.MultiSelect = true;

        _topSplit.Panel1.Controls.Add(_tree);
        _topSplit.Panel2.Controls.Add(_values);
        _mainSplit.Panel1.Controls.Add(_topSplit);
        _mainSplit.Panel2.Controls.Add(_results);
        _mainSplit.Panel2.Controls.Add(_resultsHeader);

        var status = new StatusStrip();
        status.Items.AddRange([_searchStatus, new ToolStripSeparator(), _progress, _indexStatus]);

        // Dock order: last added is docked first.
        Controls.Add(_mainSplit);
        Controls.Add(addressPanel);
        Controls.Add(row2);
        Controls.Add(rowPath);
        Controls.Add(row1);
        Controls.Add(status);

        // context menus
        var treeMenu = new ContextMenuStrip();
        treeMenu.Items.Add("Copy key path", null, (_, _) => CopyText(_tree.SelectedNode?.FullPath));
        treeMenu.Items.Add("Search under this key", null, (_, _) => { _scope.SelectedIndex = 1; _searchBox.Focus(); _searchBox.SelectAll(); });
        treeMenu.Items.Add("Refresh (F5)", null, (_, _) => RefreshSelected());
        treeMenu.Items.Add("Open in Regedit", null, (_, _) => OpenInRegedit(_tree.SelectedNode?.FullPath));
        _tree.ContextMenuStrip = treeMenu;

        var valMenu = new ContextMenuStrip();
        valMenu.Items.Add("Details (double-click)", null, (_, _) => ShowValueDetails());
        valMenu.Items.Add("Copy name", null, (_, _) => CopyText(string.Join(Environment.NewLine, SelectedValueRows().Select(r => r.Name))));
        valMenu.Items.Add("Copy data", null, (_, _) => CopyText(string.Join(Environment.NewLine, SelectedValueRows().Select(r => r.Data))));
        valMenu.Items.Add("Copy rows (Ctrl+C)", null, (_, _) => CopyValueRows());
        _values.ContextMenuStrip = valMenu;

        var resMenu = new ContextMenuStrip();
        resMenu.Items.Add("Go to key (Enter)", null, (_, _) => GoToSelectedHit());
        resMenu.Items.Add("Copy key path", null, (_, _) => CopyText(string.Join(Environment.NewLine, SelectedHitIndices().Select(i => KeyPath(_hits[i].Key)).Distinct())));
        resMenu.Items.Add("Copy rows (Ctrl+C)", null, (_, _) => CopyHitRows());
        resMenu.Items.Add("Open in Regedit", null, (_, _) => { var s = SelectedHitIndices().FirstOrDefault(-1); if (s >= 0) OpenInRegedit(KeyPath(_hits[s].Key)); });
        resMenu.Items.Add(new ToolStripSeparator());
        resMenu.Items.Add("Export all results...", null, (_, _) => ExportHits());
        _results.ContextMenuStrip = resMenu;
    }

    private void WireEvents()
    {
        _tree.BeforeExpand += (_, e) => { if (e.Node != null) EnsureChildren(e.Node); };
        _tree.AfterSelect += (_, e) => { if (e.Node != null) OnKeySelected(e.Node); };
        _tree.NodeMouseClick += (_, e) => { if (e.Button == MouseButtons.Right) _tree.SelectedNode = e.Node; };
        _tree.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C) { CopyText(_tree.SelectedNode?.FullPath); e.Handled = true; }
        };

        _values.RetrieveVirtualItem += Values_RetrieveVirtualItem;
        _values.DoubleClick += (_, _) => ShowValueDetails();
        _values.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C) { CopyValueRows(); e.Handled = true; }
            else if (e.KeyCode == Keys.Enter) { ShowValueDetails(); e.Handled = true; }
        };

        _results.RetrieveVirtualItem += Results_RetrieveVirtualItem;
        _results.DoubleClick += (_, _) => GoToSelectedHit();
        _results.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { GoToSelectedHit(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.C) { CopyHitRows(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.A) { SelectAllHits(); e.Handled = true; }
        };

        _searchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; FindAll(); }
        };
        _pathFilter.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; FindAll(); }
        };
        _address.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; NavigateTo(_address.Text, null); }
        };
        _findAll.Click += (_, _) => FindAll();
        _stop.Click += (_, _) => _searchCts?.Cancel();
        _rescan.Click += (_, _) => StartIndex();
        _inData.CheckedChanged += (_, _) => _tStr.Enabled = _tNum.Enabled = _tBin.Enabled = _inData.Checked;
        _timer.Tick += (_, _) => UpdateIndexStatus();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            _mainSplit.SplitterDistance = (int)(_mainSplit.Height * 0.56);
            _topSplit.SplitterDistance = (int)(_topSplit.Width * 0.36);
        }
        catch { /* sizes not ready */ }
        LoadRoots();
        StartIndex();
        _searchBox.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _indexCts?.Cancel();
        _searchCts?.Cancel();
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.F:
                _searchBox.Focus(); _searchBox.SelectAll(); return true;
            case Keys.F3:
                FindNext(+1); return true;
            case Keys.Shift | Keys.F3:
                FindNext(-1); return true;
            case Keys.Control | Keys.L:
            case Keys.Alt | Keys.D:
                _address.Focus(); _address.SelectAll(); return true;
            case Keys.F5:
                RefreshSelected(); return true;
            case Keys.Escape when _stop.Enabled:
                _searchCts?.Cancel(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ------------------------------------------------------------------ tree (live registry)

    private static TreeNode Dummy() => new("…") { Tag = DummyTag };

    private void LoadRoots()
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        foreach (var h in LiveRegistry.Hives)
        {
            var n = new TreeNode(h.Full);
            n.Nodes.Add(Dummy());
            _tree.Nodes.Add(n);
        }
        _tree.EndUpdate();
    }

    private void EnsureChildren(TreeNode node)
    {
        if (node.Nodes.Count != 1 || !ReferenceEquals(node.Nodes[0].Tag, DummyTag)) return;
        var old = Cursor.Current;
        Cursor.Current = Cursors.WaitCursor;
        try
        {
            var kids = LiveRegistry.GetChildren(node.FullPath);
            var arr = new TreeNode[kids.Count];
            for (int i = 0; i < kids.Count; i++)
            {
                var n = new TreeNode(kids[i].Name);
                if (kids[i].HasChildren) n.Nodes.Add(Dummy());
                arr[i] = n;
            }
            _tree.BeginUpdate();
            node.Nodes.Clear();
            node.Nodes.AddRange(arr);
            _tree.EndUpdate();
        }
        finally { Cursor.Current = old; }
    }

    private void OnKeySelected(TreeNode node)
    {
        _currentPath = node.FullPath;
        _address.Text = node.FullPath;
        LoadValues(node.FullPath);
    }

    private void LoadValues(string path)
    {
        _values.SelectedIndices.Clear();
        _values.VirtualListSize = 0;
        var rows = LiveRegistry.GetValues(path);
        if (rows == null)
        {
            _valueRows = new();
            _values.Invalidate();
            return;
        }
        rows.Sort((a, b) =>
        {
            if (a.Name.Length == 0) return b.Name.Length == 0 ? 0 : -1;
            if (b.Name.Length == 0) return 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        if (rows.Count == 0 || rows[0].Name.Length != 0)
            rows.Insert(0, new ValueRow("", NotSetType, ""));
        _valueRows = rows;
        _values.VirtualListSize = rows.Count;
        _values.Invalidate();
    }

    private void Values_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex >= _valueRows.Count) { e.Item = new ListViewItem(["", "", ""]); return; }
        var r = _valueRows[e.ItemIndex];
        string name = r.Name.Length == 0 ? "(Default)" : r.Name;
        string type = r.Type == NotSetType ? "REG_SZ" : RegFormat.TypeName(r.Type);
        string data = r.Type == NotSetType ? "(value not set)"
            : r.Data.Length == 0 && RegFormat.Category(r.Type) == RegFormat.FlagBinary ? "(zero-length binary value)"
            : Trunc(r.Data);
        e.Item = new ListViewItem([name, type, data]);
    }

    private IEnumerable<ValueRow> SelectedValueRows()
    {
        foreach (int i in _values.SelectedIndices)
            if (i < _valueRows.Count && _valueRows[i].Type != NotSetType) yield return _valueRows[i];
    }

    private void CopyValueRows()
    {
        var sb = new StringBuilder();
        foreach (var r in SelectedValueRows())
            sb.Append(r.Name.Length == 0 ? "(Default)" : r.Name).Append('\t').Append(RegFormat.TypeName(r.Type)).Append('\t').AppendLine(r.Data);
        CopyText(sb.ToString());
    }

    private void ShowValueDetails()
    {
        if (_currentPath == null || _values.SelectedIndices.Count == 0) return;
        int i = _values.SelectedIndices[0];
        if (i >= _valueRows.Count || _valueRows[i].Type == NotSetType) return;
        var row = _valueRows[i];
        var raw = LiveRegistry.GetRawValue(_currentPath, row.Name, out uint type);
        string text;
        if (raw == null) text = "(could not read value — it may have been deleted)";
        else if (type == 7)
            text = string.Join(Environment.NewLine, Encoding.Unicode.GetString(raw).TrimEnd('\0').Split('\0'));
        else if (RegFormat.Category(type) == RegFormat.FlagBinary)
            text = HexDump(raw);
        else
            text = RegFormat.FormatToString(type, raw, int.MaxValue);

        using var f = new Form
        {
            Text = $"{(row.Name.Length == 0 ? "(Default)" : row.Name)} — {RegFormat.TypeName(type)}",
            Size = new Size(820, 480),
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            KeyPreview = true,
        };
        var tb = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = type != 3,
            Dock = DockStyle.Fill, Font = new Font("Consolas", 10f), Text = text,
        };
        var info = new Label { Dock = DockStyle.Top, Height = 22, Text = "  " + _currentPath, TextAlign = ContentAlignment.MiddleLeft };
        f.Controls.Add(tb);
        f.Controls.Add(info);
        f.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) f.Close(); };
        tb.Select(0, 0);
        f.ShowDialog(this);
    }

    private static string HexDump(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 4);
        for (int off = 0; off < data.Length; off += 16)
        {
            sb.Append(off.ToString("x8")).Append("  ");
            for (int j = 0; j < 16; j++)
                sb.Append(off + j < data.Length ? data[off + j].ToString("x2") + " " : "   ");
            sb.Append(' ');
            for (int j = 0; j < 16 && off + j < data.Length; j++)
            {
                byte b = data[off + j];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private void RefreshSelected()
    {
        var node = _tree.SelectedNode;
        if (node == null) return;
        bool expanded = node.IsExpanded;
        _tree.BeginUpdate();
        node.Collapse();
        node.Nodes.Clear();
        node.Nodes.Add(Dummy());
        EnsureChildren(node);
        if (expanded) node.Expand();
        _tree.EndUpdate();
        LoadValues(node.FullPath);
        _searchStatus.Text = "Refreshed: " + node.FullPath;
    }

    /// <summary>Expands the tree down to <paramref name="path"/> and optionally selects a value.</summary>
    private bool NavigateTo(string path, string? valueName)
    {
        var norm = LiveRegistry.Normalize(path);
        if (norm == null) { _searchStatus.Text = "Invalid path: " + path; return false; }
        var parts = norm.Split('\\');
        TreeNode? node = null;
        foreach (TreeNode r in _tree.Nodes)
            if (r.Text.Equals(parts[0], StringComparison.OrdinalIgnoreCase)) { node = r; break; }
        if (node == null) return false;

        bool complete = true;
        _tree.BeginUpdate();
        try
        {
            for (int i = 1; i < parts.Length; i++)
            {
                EnsureChildren(node);
                TreeNode? next = null;
                foreach (TreeNode c in node.Nodes)
                    if (c.Text.Equals(parts[i], StringComparison.OrdinalIgnoreCase)) { next = c; break; }
                if (next == null) { complete = false; break; }
                node = next;
            }
            if (_tree.SelectedNode == node) OnKeySelected(node);
            else _tree.SelectedNode = node;
            node.EnsureVisible();
        }
        finally { _tree.EndUpdate(); }

        if (!complete)
        {
            _searchStatus.Text = "Key no longer exists (deleted/moved?); nearest parent selected: " + norm;
            return false;
        }
        if (valueName != null)
        {
            int idx = _valueRows.FindIndex(r => r.Type != NotSetType && r.Name.Equals(valueName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _values.SelectedIndices.Clear();
                _values.SelectedIndices.Add(idx);
                _values.EnsureVisible(idx);
                _values.FocusedItem = _values.Items[idx];
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ index

    private async void StartIndex()
    {
        _indexCts?.Cancel();
        var cts = _indexCts = new CancellationTokenSource();
        var builder = _builder = new IndexBuilder();
        _rescan.Enabled = false;
        _progress.Visible = true;
        _indexWatch.Restart();
        _timer.Start();
        UpdateIndexStatus();
        var task = _indexTask = Task.Run(() =>
        {
            var idx = builder.Build(cts.Token);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
            return idx;
        });
        try
        {
            _index = await task;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Indexing error: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (_builder == builder)
            {
                _builder = null;
                _progress.Visible = false;
                _rescan.Enabled = true;
                UpdateIndexStatus();
            }
        }
    }

    private void UpdateIndexStatus()
    {
        var b = _builder;
        if (b != null)
        {
            _indexStatus.Text = b.Merging
                ? $"Building index... ({_indexWatch.Elapsed.TotalSeconds:0.0} s)"
                : $"Indexing... {b.ScannedKeys:N0} keys, {b.ScannedValues:N0} values ({_indexWatch.Elapsed.TotalSeconds:0.0} s)";
            return;
        }
        var idx = _index;
        if (idx == null) { _indexStatus.Text = "No index"; return; }
        var age = DateTime.Now - idx.BuiltAt;
        string ageText = age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago" : $"{(int)age.TotalHours} h ago";
        _indexStatus.Text = $"Index: {idx.Keys.Length:N0} keys, {idx.Values.Length:N0} values · {idx.Elapsed.TotalSeconds:0.00} s ({idx.Threads} threads)" +
                            $" · inaccessible: {idx.Denied:N0} · built {ageText} · Memory: {Environment.WorkingSet / 1048576:N0} MB";
    }

    // ------------------------------------------------------------------ search

    private SearchOptions ReadOptions() => new()
    {
        Text = _searchBox.Text,
        Mode = (MatchMode)_mode.SelectedIndex,
        MatchCase = _matchCase.Checked,
        InKeys = _inKeys.Checked,
        InValueNames = _inNames.Checked,
        InData = _inData.Checked,
        TypeString = _tStr.Checked,
        TypeNumber = _tNum.Checked,
        TypeBinary = _tBin.Checked,
        PathFilter = string.IsNullOrWhiteSpace(_pathFilter.Text) ? null : _pathFilter.Text.Trim(),
        PathFilterExclude = _pathExclude.Checked,
    };

    private async void FindAll()
    {
        var opt = ReadOptions();
        bool hasText = opt.Text.Length > 0;
        // An empty "Find" with a Path filter lists the keys whose path matches.
        if (!hasText && opt.PathFilter == null) { _searchBox.Focus(); return; }
        if (hasText)
        {
            if (!opt.InKeys && !opt.InValueNames && !opt.InData)
            {
                MessageBox.Show(this, "Select at least one target to search (Keys / Value names / Data).", Text);
                return;
            }
            try { SearchEngine.CreateMatcher(opt); }
            catch (ArgumentException ex)
            {
                MessageBox.Show(this, "Invalid pattern:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            AddHistory(opt.Text);
        }
        string queryText = (hasText ? "'" + opt.Text + "'" : "") +
                           (opt.PathFilter != null ? (hasText ? " + " : "") + (opt.PathFilterExclude ? "path NOT '" : "path '") + opt.PathFilter + "'" : "");

        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _findAll.Enabled = false;
        _stop.Enabled = true;
        try
        {
            if (_index == null)
            {
                if (_indexTask == null) return;
                _searchStatus.Text = "Index is being built; the search will run when it is ready...";
                try { await _indexTask.WaitAsync(cts.Token); } catch (OperationCanceledException) { _searchStatus.Text = "Search cancelled"; return; } catch { }
                if (_index == null) return;
            }
            var index = _index;

            if (_scope.SelectedIndex == 1)
            {
                var sel = _tree.SelectedNode;
                if (sel == null) { MessageBox.Show(this, "Select a key in the tree to use as the search scope.", Text); return; }
                string ip = LiveRegistry.ToIndexPath(sel.FullPath);
                int k = index.FindKey(ip);
                if (k < 0)
                {
                    MessageBox.Show(this, $"The selected key was not found in the index:\n{ip}\n\nThe index may be outdated (Rebuild Index), or the key is inaccessible / a symbolic link.", Text);
                    return;
                }
                opt.ScopeKey = k;
            }

            _searchStatus.Text = "Searching...";
            var sw = Stopwatch.StartNew();
            var hits = await Task.Run(() => SearchEngine.Search(index, opt, cts.Token), cts.Token);
            sw.Stop();
            ShowHits(index, hits, queryText);
            _searchStatus.Text = $"{hits.Length:N0} results · {sw.Elapsed.TotalMilliseconds:N0} ms";
            if (hits.Length > 0)
            {
                SelectHit(0);
                GoToHit(0);
            }
        }
        catch (OperationCanceledException) { _searchStatus.Text = "Search stopped"; }
        catch (Exception ex) { MessageBox.Show(this, "Search error: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally
        {
            if (_searchCts == cts)
            {
                _findAll.Enabled = true;
                _stop.Enabled = false;
            }
        }
    }

    private void AddHistory(string text)
    {
        int i = _searchBox.Items.IndexOf(text);
        if (i == 0) return;
        if (i > 0) _searchBox.Items.RemoveAt(i);
        _searchBox.Items.Insert(0, text);
        while (_searchBox.Items.Count > 25) _searchBox.Items.RemoveAt(_searchBox.Items.Count - 1);
        _searchBox.Text = text;
    }

    private void ShowHits(RegistryIndex index, SearchHit[] hits, string query)
    {
        _results.SelectedIndices.Clear();
        _results.VirtualListSize = 0;
        _hits = hits;
        _hitsIndex = index;
        _pathCache.Clear();
        _results.VirtualListSize = hits.Length;
        _results.Invalidate();
        _resultsHeader.Text = $"  Results: {hits.Length:N0}   ({query})     Enter/double-click: go to · F3 / Shift+F3: next / previous · Ctrl+C: copy";
    }

    private string KeyPath(int key)
    {
        if (_pathCache.TryGetValue(key, out var p)) return p;
        if (_pathCache.Count > 20000) _pathCache.Clear();
        p = _hitsIndex!.GetKeyPath(key);
        _pathCache[key] = p;
        return p;
    }

    private void Results_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (_hitsIndex == null || e.ItemIndex >= _hits.Length) { e.Item = new ListViewItem(["", "", "", "", ""]); return; }
        var h = _hits[e.ItemIndex];
        var idx = _hitsIndex;
        string path = KeyPath(h.Key);
        if (h.Value < 0)
        {
            e.Item = new ListViewItem([path, "", "(key)", "", SearchEngine.DescribeWhat(h.What)]);
            return;
        }
        var v = idx.Values[h.Value];
        string name = idx.Strings.Get(v.Name);
        e.Item = new ListViewItem([
            path,
            name.Length == 0 ? "(Default)" : name,
            RegFormat.TypeName(v.Type),
            Trunc(idx.Strings.Span(v.Data)),
            SearchEngine.DescribeWhat(h.What),
        ]);
    }

    private static string Trunc(ReadOnlySpan<char> s) => s.Length > 1000 ? string.Concat(s[..1000], "…") : new string(s);

    private IEnumerable<int> SelectedHitIndices()
    {
        foreach (int i in _results.SelectedIndices)
            if (i < _hits.Length) yield return i;
    }

    private void SelectHit(int i)
    {
        _results.SelectedIndices.Clear();
        _results.SelectedIndices.Add(i);
        _results.EnsureVisible(i);
        _results.FocusedItem = _results.Items[i];
    }

    private void SelectAllHits()
    {
        if (_hits.Length > 200_000 &&
            MessageBox.Show(this, $"Select all {_hits.Length:N0} rows?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        _results.BeginUpdate();
        for (int i = 0; i < _hits.Length; i++) _results.SelectedIndices.Add(i);
        _results.EndUpdate();
    }

    private void GoToSelectedHit()
    {
        int i = SelectedHitIndices().FirstOrDefault(-1);
        if (_results.FocusedItem != null && _results.FocusedItem.Index < _hits.Length && _results.SelectedIndices.Contains(_results.FocusedItem.Index))
            i = _results.FocusedItem.Index;
        if (i >= 0) GoToHit(i);
    }

    private void GoToHit(int i)
    {
        if (_hitsIndex == null || i < 0 || i >= _hits.Length) return;
        var h = _hits[i];
        string? valueName = h.Value >= 0 ? _hitsIndex.Strings.Get(_hitsIndex.Values[h.Value].Name) : null;
        NavigateTo(KeyPath(h.Key), valueName);
        _searchStatus.Text = $"Result {i + 1:N0} / {_hits.Length:N0}";
    }

    private void FindNext(int dir)
    {
        if (_hits.Length == 0) { FindAll(); return; }
        int cur = _results.FocusedItem?.Index ?? (_results.SelectedIndices.Count > 0 ? _results.SelectedIndices[0] : -1);
        int next = cur + dir;
        if (next < 0 || next >= _hits.Length)
        {
            System.Media.SystemSounds.Beep.Play();
            _searchStatus.Text = dir > 0 ? "Reached the last result" : "Already at the first result";
            return;
        }
        SelectHit(next);
        GoToHit(next);
    }

    private string HitLine(int i, bool fullData)
    {
        var h = _hits[i];
        var idx = _hitsIndex!;
        string path = KeyPath(h.Key);
        if (h.Value < 0) return $"{path}\t\t(key)\t\t{SearchEngine.DescribeWhat(h.What)}";
        var v = idx.Values[h.Value];
        string name = idx.Strings.Get(v.Name);
        string data = fullData ? idx.Strings.Get(v.Data) : Trunc(idx.Strings.Span(v.Data));
        return $"{path}\t{(name.Length == 0 ? "(Default)" : name)}\t{RegFormat.TypeName(v.Type)}\t{data}\t{SearchEngine.DescribeWhat(h.What)}";
    }

    private void CopyHitRows()
    {
        var sel = SelectedHitIndices().Take(500_000).ToList();
        if (sel.Count == 0) return;
        var sb = new StringBuilder();
        foreach (int i in sel) sb.AppendLine(HitLine(i, true));
        CopyText(sb.ToString());
        _searchStatus.Text = $"{sel.Count:N0} rows copied";
    }

    private async void ExportHits()
    {
        if (_hits.Length == 0 || _hitsIndex == null) return;
        using var dlg = new SaveFileDialog { Filter = "Tab-separated (*.tsv)|*.tsv|Text (*.txt)|*.txt", FileName = "regtool-results.tsv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var hits = _hits;
        var idx = _hitsIndex;
        string file = dlg.FileName;
        _searchStatus.Text = "Exporting...";
        try
        {
            await Task.Run(() =>
            {
                using var w = new StreamWriter(file, false, new UTF8Encoding(true));
                w.WriteLine("Location\tName\tType\tData\tMatch");
                int lastKey = -1;
                string lastPath = "";
                foreach (var h in hits)
                {
                    if (h.Key != lastKey) { lastKey = h.Key; lastPath = idx.GetKeyPath(h.Key); }
                    if (h.Value < 0) { w.WriteLine($"{lastPath}\t\t(key)\t\t{SearchEngine.DescribeWhat(h.What)}"); continue; }
                    var v = idx.Values[h.Value];
                    string name = idx.Strings.Get(v.Name);
                    w.WriteLine($"{lastPath}\t{(name.Length == 0 ? "(Default)" : name)}\t{RegFormat.TypeName(v.Type)}\t{idx.Strings.Get(v.Data).Replace('\t', ' ')}\t{SearchEngine.DescribeWhat(h.What)}");
                }
            });
            _searchStatus.Text = $"{hits.Length:N0} results exported: {file}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Export error: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ------------------------------------------------------------------ misc

    private void CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch { /* clipboard busy */ }
    }

    /// <summary>Opens regedit at the given key (uses regedit's own LastKey setting).</summary>
    private void OpenInRegedit(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit"))
            {
                string prefix = "Computer";
                if (k.GetValue("LastKey") is string last && last.Length > 0)
                {
                    int i = last.IndexOf('\\');
                    string first = i > 0 ? last[..i] : last;
                    if (!first.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase)) prefix = first;
                }
                k.SetValue("LastKey", prefix + "\\" + path);
            }
            Process.Start(new ProcessStartInfo("regedit.exe", "-m") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception) { /* UAC cancelled */ }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not open Regedit: " + ex.Message, Text);
        }
    }
}
