# SMBRecycleBin

> A file-level recycle bin for Windows SMB shares — so files deleted over the network can still be recovered.

**English** | [简体中文](README.zh-CN.md)

Windows' Recycle Bin works for files deleted **locally**, but files deleted through an SMB share **never reach it** — that is by design, not a bug. On a file server it means every accidental delete is permanent.

SMBRecycleBin runs a Windows service that creates an **NTFS hard-link shadow** for every file under a shared folder. When the original is deleted, the data survives through the shadow; the service moves the shadow into a recycle-bin folder, and the GUI lists, searches and restores it.

```
Share (ShareRoot)                 Shadow (ShadowRoot)               Recycle (RecycleRoot)
├── Project/                      ├── Project/                      ├── Project/
│   ├── a.docx  ──hard link──▶    │   ├── a.docx  ──on delete──▶    │   ├── a.20261203_101010.docx
│   └── b.psd   ──hard link──▶    │   └── b.psd                     │   └── b.20261203_101020.psd
```

A hard link shares the same data as the original, so **the shadow costs no extra disk space** — only an MFT reference count and a directory entry.

---

## Screenshots

![SMBRecycleBin main window](docs/screenshot-main.png)

> Captured in a clean environment (no shares configured, service not installed), so both lists are empty. After deployment they show the configured shares and the recycle-bin entries.

---

## What it can and cannot do (read this first)

The most dangerous failure mode for a tool like this is *looking* like it protects you when it does not. So the boundaries come first:

| Scenario | Result |
|---|---|
| Single file accidentally deleted | ✅ Recoverable — the shadow is independent |
| Whole directory accidentally deleted | ✅ Recoverable — child shadows are filled in by periodic reconciliation (up to one interval) |
| File **overwritten**, want the old version | ❌ **No.** The hard link shares the data blocks, so the shadow becomes the new content too |
| Ransomware encrypting files in place | ❌ **No.** The shadow is encrypted along with the original |
| Same-named file re-created, then deleted | ✅ Correctly captures the **new** file (exact FileId check) |

**This tool protects against accidental deletion. It does not protect against ransomware, and it keeps no version history.** Your real defence should still be offline/immutable backups (rotated drives, VSS shadow copies, backup software).

---

## Three hard constraints

1. **NTFS only.** The shadow relies on `CreateHardLinkW`; Microsoft's documentation states the function *"is only supported on the NTFS file system"*, and the compatibility table marks ReFS as **No**. Hard-link creation fails outright on ReFS / FAT32 / exFAT.
2. **`ExcludeDirectories` matches directory segments relative to the share root.** It does not match file-name segments, does not match ancestor directories above the share root, and absolute paths have no effect. Example: `Temp` excludes `<share root>\...\Temp\`, but a share root that happens to be named `D:\Temp\Share` is **not** excluded as a whole.
3. **Changing exclusion rules does not clean up old shadows.** If the original file still exists, its shadow is left behind as an orphan (no data space, just an MFT entry); if the original is gone, it moves to the recycle bin as usual. Reclaiming the space means stopping the service and pruning `ShadowRoot` by hand, then running one reconciliation pass.

---

## How it works

Three layers:

| Layer | Component | Role |
|---|---|---|
| Real time | `FileSystemWatcher` | Watches create / delete / rename events and drains them from a queue |
| Safety net | `PeriodicSyncScanner` | Periodic full reconciliation; recovers events lost to buffer overflows. Compares **directory by directory, streaming**, and supports resumable scans |
| Recycle | `RecycleBinManager` | Retention and capacity cleanup, restore |

Design points worth knowing:

- **Exact FileId checks.** Whether a shadow *is* the current file is decided by comparing the NTFS file reference number, not size or timestamp. When a same-named file is re-created, its attributes can be identical while its FileId differs — attribute heuristics would recycle the wrong data.
- **FileIds come from directory enumeration.** Reconciliation uses `GetFileInformationByHandleEx(FileIdBothDirectoryInfo)`, which returns the FileId of every entry during a single directory walk: two handles per directory instead of two per file.
- **Long paths.** Every `CreateHardLinkW` call explicitly carries the `\\?\` prefix. Raw Win32 calls do not honour .NET's long-path support and fail silently past 260 characters.
- **A failed recycle never deletes a shadow.** On disk-full or permission errors the shadow stays where it is and is retried next pass. The only surviving copy is never destroyed because "the move failed".

---

## Getting started

### Requirements

- Windows 10 / Windows Server 2016 or later
- .NET 8 Desktop Runtime
- The volume holding the shared folder must be **NTFS**
- Administrator rights to install the service
- **UI language: Simplified Chinese only.** Interface strings are hard-coded in Chinese; there is no localization layer yet. Pull requests adding i18n are welcome — under GPL-3.0 your translation would come back upstream.

### Installation

```powershell
# 1. Download SMBRecycleBin.Gui.exe from Releases (or build it)
# 2. Run the GUI as administrator, click "+ Add share" and pick a directory
# 3. Click "Install service"; it will start with Windows
```

> **Expect a SmartScreen warning on first run.** The binary is not code-signed, so Windows shows *"Windows protected your PC"* — click **More info → Run anyway**. A signing certificate has to be bought separately; it does not affect functionality.

Configuration and data live in `%ProgramData%\SMBRecycleBin\`:

```
appsettings.json      share configuration (edited by the GUI, hot-reloaded by the service)
recycle_index.db      SQLite index (a cache — safe to delete and rebuild)
sync_cursor_*.json    resumable-scan cursors
sync_status.json      reconciliation progress (read by the GUI)
logs\                 daily rolling, 30 files kept
```

### Configuration example

```json
{
  "Shares": [
    {
      "Name": "Project share",
      "ShareRoot": "D:\\Share",
      "ShadowRoot": "D:\\ShadowIndex\\Project",
      "RecycleRoot": "D:\\RecycleBin\\Project",
      "ExcludePatterns": ["~$*", "*.tmp", "Thumbs.db", "desktop.ini"],
      "ExcludeDirectories": ["$RECYCLE.BIN", "System Volume Information"],
      "MaxFileSizeMB": 0,
      "RetentionDays": 0,
      "MaxCapacityGB": 0,
      "Enabled": true
    }
  ],
  "Monitor": {
    "BufferSizeKB": 65536,
    "SyncIntervalMinutes": 15
  }
}
```

`0` means "no limit": `RetentionDays=0` keeps files forever, `MaxCapacityGB=0` is unlimited capacity, `MaxFileSizeMB=0` has no size cap.

> `ShareRoot`, `ShadowRoot` and `RecycleRoot` must be on the **same volume** — that is a hard requirement of NTFS hard links.

---

## Building

```powershell
dotnet build SMBRecycleBin.sln -c Release

# Single-file publish (framework-dependent, ~4 MB)
dotnet publish src\SMBRecycleBin.Gui -c Release -r win-x64 -o publish
```

---

## Verification

`audit/` contains runnable test suites covering the core invariants and regressions for known defects:

```powershell
cd audit\shadowtest      && dotnet run -c Release   # core invariants
cd audit\v250-verify     && dotnet run -c Release   # reconciliation / cursors / config / restore protocol
cd audit\v251-verify     && dotnet run -c Release   # exactness (same-name re-creation)
cd audit\v252-verify     && dotnet run -c Release   # FileId parsing + exclusion boundaries
cd audit\exclude-verify  && dotnet run -c Release   # exclusion across three path positions
```

All suites passing means PASS. Each of them caught a real defect during development; see `audit/README.md`.

---

## Project layout

```
src/
  SMBRecycleBin.Service/     Windows service: watching, shadowing, reconciliation, recycling
  SMBRecycleBin.Gui/         WinForms UI + SQLite index
audit/                       runnable verification programs
docs/                        screenshots and design notes
```

---

## Known limitations

- No version history (structural to the hard-link approach, not a pending fix)
- No ReFS / FAT32 / exFAT support
- 1023 hard links per file is the NTFS limit; this tool uses 2
- "Empty recycle bin" in the GUI sends files to the Windows Recycle Bin, so a large recycle bin briefly occupies twice the space
- A reconciliation pass scales with the number of directories; on volumes with tens of millions of files, raise `SyncIntervalMinutes`

---

## License

**GNU General Public License v3.0 or later (GPL-3.0-or-later)**

```
Copyright (C) 2026 tang

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
```

Full terms in [LICENSE](LICENSE).

**What that means in practice** (not legal advice):

| You may | You must |
|---|---|
| Use, modify and redistribute freely | Release any modified version **under GPL-3.0 as well**, keeping the copyright notice |
| Deploy it internally in a company (without distributing) | Internal use carries no further obligation |
| Charge money for distribution (GPL never forbids selling) | Ship the complete corresponding source along with the binaries (this repository is it) |
| Use it commercially | Not ship derivatives as closed source |

In one line: **commercial use is fine; taking it, closing the source and selling it is not.** That is exactly why GPL was chosen over MIT.

Dependency licenses: Serilog (Apache-2.0), Microsoft.Data.Sqlite and Microsoft.Extensions.* (MIT) — all compatible with GPL-3.0.

---

## Credits

The implementation was produced collaboratively by **DeepSeek-V4.1-Flash** and **Hy4**;
requirements, architecture trade-offs, capability boundaries and multi-round acceptance testing were done by the project maintainer.

> On copyright: the copyright line names the project maintainer (a natural person or their account). Large language models are not legal persons and cannot hold copyright, so the models are credited here rather than in the copyright line — which acknowledges their contribution while keeping the rights claim sound.
