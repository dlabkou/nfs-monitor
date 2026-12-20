# nfs-monitor

**English** · [Русский](./README.ru.md)

**[Download for Windows (64-bit) — ZIP, v1.0.0](https://github.com/dlabkou/nfs-monitor/releases/download/v1.0.0/nfs-monitor-v1.0.0-win-x64.zip)** · [All releases](https://github.com/dlabkou/nfs-monitor/releases)

Right-click the downloaded ZIP, choose **Extract All**, then open the extracted folder and double-click `nfs-monitor.exe`. No installer or separate .NET download is needed.

Launcher for old exclusive-fullscreen games (built for Need For Speed
Underground) on a multi-monitor setup. Such games always render on the
**primary** monitor and ignore `Win+Shift+Arrows`, so nfs-monitor temporarily
promotes the monitor you choose to primary, runs the game, and restores the
original primary when the game exits.

![The nfs-monitor game launcher](./UI.png)

## How you use it

1. Download the Windows x64 ZIP from [GitHub Releases](https://github.com/dlabkou/nfs-monitor/releases), extract **all files** to a permanent, writable folder, then double-click `nfs-monitor.exe`. The ZIP includes the .NET runtime and the original NirSoft MultiMonitorTool distribution.
2. Pick a **game executable** (Browse…) and the **monitor** it should run on.
3. Click **Create shortcut on desktop**. The shortcut carries the game and
   monitor in its arguments, so you can create one per game/monitor
   combination ("speed — SAM75B3", "speed — MSIBCC2", another game, …).
4. Launch games through the shortcuts. That's the whole flow.

The shortcut looks like this internally:

```
Target   : ...\nfs-monitor.exe
Arguments: --game "F:\...\speed.exe" --monitor id:MONITOR\SAM75B3\{guid}\instance
Icon     : the game's own exe icon
```

Moving `nfs-monitor.exe` after creating shortcuts breaks them — delete and
recreate the shortcuts from the GUI.

## GUI fields

| Field | Meaning |
|---|---|
| Game executable | path to the game's `.exe` |
| Monitor | one entry per attached display: EDID tag, resolution, position, current primary. Identical monitors are told apart by position; if the saved selector is ambiguous or stale, an error is shown and nothing is preselected — pick the monitor manually |
| Shortcut name | pre-filled `<game> — <monitor tag>`, editable; overwrite is confirmed |

## Command line

| Flag | Effect |
|---|---|
| (none) | open the GUI |
| `--game <path>` | launch this game executable (overrides config) |
| `--monitor <x>` | target monitor (overrides config) |
| `--gui` | open the GUI (same as no arguments) |
| `--mklnk <game> <monitor> [name]` | create the desktop shortcut non-interactively |
| `--list` | log all monitors and what the configured `Monitor` selector resolves to |
| `--selftest` | switch primary and back after 3 s, without launching a game |
| `--restore` | restore the pending primary from a crashed/killed run, then exit |

A bare `nfs-monitor.exe --monitor right` (no `--game`) uses `GamePath` from
`appsettings.json` — the config remains the fallback for manual runs.

### Monitor selector values

Nothing about your displays is hardcoded; the target is resolved at launch
against the live topology. `Monitor` (and `--monitor`) accept:

| Value | Meaning |
|---|---|
| `left` / `right` | Leftmost / rightmost by desktop position |
| `middle` | The middle one of exactly three monitors |
| `primary` | Whatever is primary right now (no switch happens) |
| `1`, `2`, `3`… | 1-based index ordered by X position |
| `id:<full MonitorId>` | Strict exact match against a full EDID hardware id — the form the GUI and shortcuts save |
| anything else | Case-insensitive substring match against the EDID id or model name; accepted only if it matches exactly one display |

A selector that matches more than one attached display is an explicit error
(distinct from "not found") and never falls back to the first match — two
identical monitors share the same EDID model string, so guessing would pick
the wrong physical screen. In the GUI the error is shown and the monitor list
stays unselected for a manual pick; `--list` logs the diagnostic. The GUI
always writes the exact form — `id:` plus the full id from `--list` — which
pinpoints one display even among identical monitors, and keeps working when
you rearrange the desktop or GDI numbers get reshuffled. Old shortcuts with
the short form (e.g. `MONITOR\SAM75B3`) still work while exactly one display
matches them; recreate them from the GUI otherwise.

## Config (`appsettings.json`, next to the exe)

```json
{
  "GamePath": "F:\\soft\\games\\NFS\\Need For Speed - Underground_RTX\\Need For Speed Underground\\speed.exe",
  "Monitor": "left",
  "MultiMonitorTool": "MultiMonitorTool.exe"
}
```

| Field | Meaning |
|---|---|
| `GamePath` | default game for runs without `--game` |
| `Monitor` | default monitor selector (see above) |
| `MultiMonitorTool` | NirSoft MultiMonitorTool — resolved via PATH, or put a full path here |

Requires [MultiMonitorTool](https://www.nirsoft.net/utils/multi_monitor_tool.html)
next to the launcher (as in the release ZIP), on PATH, or at a configured full path. Monitor switching is delegated to it; the legacy
`ChangeDisplaySettingsEx` API is unreliable for this on Windows 11.

## Safety net

- A second launch while a game session is active just shows a message and exits
  (single-instance mutex), so it can't switch monitors back from under the game.
  The GUI and `--list`/`--mklnk` are read-only and always available.
- Before switching, the original primary's full EDID hardware id is written to
  the recovery journal `%LOCALAPPDATA%\nfs-monitor\pending-restore.txt`. The
  journal is kept until the restore has actually succeeded and been confirmed —
  only then is it deleted. If the launcher itself dies (kill, logoff, crash),
  the next start restores that monitor first.
- While the journal exists and cannot be restored (e.g. the monitor is gone and
  cannot be identified), new launches are blocked: the game or `--selftest` is
  not started and the record is kept for manual recovery. The same journal is
  used by game launches and `--selftest` alike, and a new session never
  overwrites an existing pending record.
- Monitors are tracked by EDID id, not `\\.\DISPLAYn` — Windows reshuffles GDI
  numbers whenever the primary changes.
- If the target is already primary, no switch happens at all.

Everything is logged to `nfs-monitor.log` next to the exe.

## License

The nfs-monitor source code is released under the [MIT License](./LICENSE). The release ZIP additionally bundles NirSoft MultiMonitorTool, which is **not** covered by this license and remains freeware under NirSoft's own terms (https://www.nirsoft.net/utils/multi_monitor_tool.html).
