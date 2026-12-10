# RegTool — Fast Registry Explorer

Regedit-style tree view + an in-memory index for very fast searching.

## Build / run

```powershell
dotnet build -c Release
.\bin\Release\net10.0-windows\RegTool.exe
```

Run as administrator to index more keys (keys the current user cannot open are skipped).

## How it works

- **Background indexing at startup**: HKLM, HKCU and HKU are scanned in parallel (6 threads; idle threads
  get handed whole subtrees). All text lives in one deduplicated `char[]` pool. The tree and the value list
  always read the **live** registry; searches run against the index.
- **Two-phase search**: every distinct string is tested once (in parallel), then key/value records are
  scanned in parallel. Results come back in registry order. A typical search takes ~10-30 ms.
- **Path filter**: full key paths are rebuilt on the fly in a reusable buffer (keys are stored in DFS order),
  so no path strings are allocated.
- HKCR and HKCC are not indexed separately (they are merged views of HKLM\SOFTWARE\Classes and HKU\<SID>_Classes).
  Symbolic links are not followed (CurrentControlSet results appear under ControlSet00X).

## Search

| Option | Description |
|---|---|
| Find | Text to search; modes: Contains, Whole string, Starts with, Ends with, Wildcard (`*` `?`), Regex |
| Path | Key path filter (case-insensitive). Plain text = path contains; with `*`/`?` = wildcard over the full path (e.g. `HKLM\SOFTWARE\*\Run`). **Works on its own with an empty Find** → lists the matching keys. Exclude = invert. |
| Look in | Key names, value names, data |
| Types | String (SZ/EXPAND/MULTI), Number (DWORD/QWORD), Binary (hex, first 1 KB) |
| Scope | Entire registry, or the key selected in the tree and its subkeys |

**Find All** lists every result; right-click → export (TSV).

## Shortcuts

| Key | Action |
|---|---|
| Ctrl+F | Focus the Find box |
| Enter | Search / go to result / value details |
| F3 / Shift+F3 | Next / previous result |
| Ctrl+L | Address bar (HKLM\... abbreviations supported) |
| F5 | Refresh selected key |
| Ctrl+C | Copy selected rows / path |
| Esc | Stop search |

The tool is read-only; to edit, right-click → **Open in Regedit** (opens Regedit at that key).

Test mode: `RegTool.exe --bench text1 "path=Uninstall" "text|pathfilter"` prints index/search timings to the console.
