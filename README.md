# nfs-monitor

Launcher for old exclusive-fullscreen games (built for Need For Speed
Underground) on a multi-monitor setup. Such games always render on the
**primary** monitor and ignore `Win+Shift+Arrows`, so nfs-monitor temporarily
promotes the monitor you choose to primary, runs the game, and restores the
original primary when the game exits.

## How you use it

1. Double-click `publish\nfs-monitor.exe` — the GUI opens.
2. Pick a **game executable** (Browse…) and the **monitor** it should run on.
3. Click **Create shortcut on desktop**. The shortcut carries the game and
   monitor in its arguments, so you can create one per game/monitor
   combination ("speed — SAM75B3", "speed — MSIBCC2", another game, …).
4. Launch games through the shortcuts. That's the whole flow.

The shortcut looks like this internally:

```
Target   : ...\nfs-monitor.exe
Arguments: --game "F:\...\speed.exe" --monitor MONITOR\SAM75B3
Icon     : the game's own exe icon
```

Moving `nfs-monitor.exe` after creating shortcuts breaks them — delete and
recreate the shortcuts from the GUI.

## GUI fields

| Field | Meaning |
|---|---|
| Game executable | path to the game's `.exe` |
| Monitor | one entry per attached display: EDID tag, resolution, position, current primary |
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
| anything else | Case-insensitive substring match against the EDID id or model name |

The GUI always writes the stable EDID form (e.g. `MONITOR\SAM75B3`), which
keeps working even if you rearrange the desktop or GDI numbers get reshuffled.
`--list` shows the ids.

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
on PATH. Monitor switching is delegated to it; the legacy
`ChangeDisplaySettingsEx` API is unreliable for this on Windows 11.

## Safety net

- A second launch while a game session is active just shows a message and exits
  (single-instance mutex), so it can't switch monitors back from under the game.
  The GUI and `--list`/`--mklnk` are read-only and always available.
- Before switching, the original primary's EDID hardware id is written to
  `%LOCALAPPDATA%\nfs-monitor\pending-restore.txt`. If the launcher itself dies
  (kill, logoff, crash), the next start restores that monitor automatically.
- Monitors are tracked by EDID id, not `\\.\DISPLAYn` — Windows reshuffles GDI
  numbers whenever the primary changes.
- If the target is already primary, no switch happens at all.

Everything is logged to `nfs-monitor.log` next to the exe.
