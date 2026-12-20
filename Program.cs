using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NfsMonitor;

/// <summary>
/// Launcher for NFS Underground on a multi-monitor setup.
/// Old DX8/9 exclusive-fullscreen games always render on the *primary* monitor,
/// so this tool temporarily promotes the chosen monitor to primary (via
/// MultiMonitorTool.exe), runs the game, and restores the original primary
/// when the game exits.
/// </summary>
internal static class Program
{
    private const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;
    private const int ATTACHED_TO_DESKTOP = 0x01;
    private const int PRIMARY_DEVICE = 0x04;

    private static readonly string ConfigPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "nfs-monitor.log");
    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nfs-monitor", "pending-restore.txt");

    internal sealed class Config
    {
        public string GamePath { get; set; } = @"F:\soft\games\NFS\Need For Speed - Underground_RTX\Need For Speed Underground\speed.exe";
        // left | middle | right | primary | 1-based index (by X position) | EDID id or model substring (e.g. "SAM75B3")
        public string Monitor { get; set; } = "left";
        public string MultiMonitorTool { get; set; } = "MultiMonitorTool.exe"; // resolved via PATH, or a full path
    }

    internal sealed record Display(string DeviceName, string MonitorId, string MonitorName, bool IsPrimary, int X, int Y, int Width, int Height);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplaySettingsEx(string lpszDeviceName, uint iModeNum, ref DEVMODE lpDevMode, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    // Only the geometry fields are read; the rest is needed so the struct size matches.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    // STA is required by OpenFileDialog (hangs on MTA threads) and by the
    // WScript.Shell COM shortcut creation.
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // No arguments (double-click) or explicit --gui opens the configurator;
            // actual game launching always happens through shortcuts with arguments.
            if (args.Length == 0 || args.Contains("--gui"))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
                return 0;
            }
            return Run(args);
        }
        catch (Exception ex)
        {
            Log($"FATAL: {ex}");
            MessageBox(IntPtr.Zero, ex.Message, "nfs-monitor", 0x10 /* MB_ICONERROR */);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        // --game <path> / --monitor <selector> override the config file
        var gameOverride = ParseValueArg(args, "--game");
        var monitorOverride = ParseValueArg(args, "--monitor");
        var cfg = LoadConfig();
        if (gameOverride != null)
            cfg.GamePath = gameOverride;
        if (monitorOverride != null)
            cfg.Monitor = monitorOverride;

        // --mklnk <gamePath> <monitor> [shortcutName]: non-interactive shortcut creation
        // (read-only regarding displays; must not be blocked by the single-instance mutex).
        if (args.Contains("--mklnk"))
        {
            var rest = args.SkipWhile(a => a != "--mklnk").Skip(1).Take(3).ToArray();
            if (rest.Length < 2)
                throw new ArgumentException("Usage: --mklnk <gamePath> <monitor> [shortcutName]");
            CreateDesktopShortcut(rest[0], rest[1], rest.Length > 2 ? rest[2] : null);
            return 0;
        }

        // --list is read-only: it must work even while a game session holds the mutex.
        if (args.Contains("--list"))
        {
            var monitors = EnumerateDisplays();
            foreach (var d in monitors)
                Log($"{d.DeviceName}  primary={d.IsPrimary}  pos=({d.X},{d.Y})  {d.Width}x{d.Height}  [{d.MonitorName}]  id={d.MonitorId}");
            try
            {
                var selected = SelectMonitor(monitors, cfg.Monitor);
                Log(selected is null
                    ? $"selector '{cfg.Monitor}' matches nothing"
                    : $"selector '{cfg.Monitor}' -> {selected.MonitorName} ({selected.DeviceName})");
            }
            catch (InvalidOperationException ex)
            {
                // Ambiguous selector: report it, --list itself stays read-only and safe.
                Log($"selector '{cfg.Monitor}': {ex.Message}");
            }
            return 0;
        }

        // Single instance: a second launch while the first is waiting on the game
        // must not switch monitors back from under it.
        using var mutex = new Mutex(true, @"Local\nfs-monitor-singleton", out bool createdNew);
        if (!createdNew)
        {
            Log("Another instance is already running - exiting.");
            MessageBox(IntPtr.Zero, "nfs-monitor is already running (waiting for the game to exit).", "nfs-monitor", 0x40 /* MB_ICONINFORMATION */);
            return args.Contains("--restore") ? 1 : 0;
        }

        // Crash recovery: if a previous run was killed mid-game, restore first.
        var session = new PrimarySession(StatePath, EnumerateDisplays, d => SetPrimary(cfg, d));
        session.RestorePending();

        if (args.Contains("--restore"))
        {
            Log("--restore: pending state handled above.");
            return 0;
        }

        bool selfTest = args.Contains("--selftest");
        if (!selfTest && !File.Exists(cfg.GamePath))
            throw new FileNotFoundException($"Game executable not found:\n{cfg.GamePath}\n\nEdit {ConfigPath}");

        var all = EnumerateDisplays();
        var gameMonitor = SelectMonitor(all, cfg.Monitor) ?? throw new InvalidOperationException($"Monitor '{cfg.Monitor}' not found. Run with --list to see monitors, edit {ConfigPath}.");
        var originalPrimary = all.Single(d => d.IsPrimary);
        if (!gameMonitor.IsPrimary && all.Count(d => string.Equals(d.MonitorId, originalPrimary.MonitorId, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidOperationException("Cannot switch safely: the original primary monitor has no unique ID.");
        foreach (var d in all)
            Log($"display {d.DeviceName} primary={d.IsPrimary} pos=({d.X},{d.Y}) {d.Width}x{d.Height} [{d.MonitorName}]");
        Log($"target: {gameMonitor.MonitorName} ({gameMonitor.DeviceName}), game: {cfg.GamePath}");

        session.Run(originalPrimary, gameMonitor, () =>
        {
            if (selfTest)
            {
                Log("Selftest: waiting 3 s before restoring.");
                Thread.Sleep(3000);
                return;
            }
            var psi = new ProcessStartInfo
            {
                FileName = cfg.GamePath,
                WorkingDirectory = Path.GetDirectoryName(cfg.GamePath)!,
                UseShellExecute = true,
            };
            using var game = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the game process.");
            Log($"Game started (pid {game.Id}). Waiting for exit...");
            game.WaitForExit();
            Log("Game exited.");
        });

        return 0;
    }

    private static string? ParseValueArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }

    /// <summary>Prefix marking the exact, unambiguous selector form: id:&lt;full MonitorId&gt;.</summary>
    internal const string IdSelectorPrefix = "id:";

    /// <summary>
    /// Stable, unambiguous command-line selector for a display: "id:" plus the full
    /// EDID hardware id. Two identical monitors share the short form (MONITOR\SAM75B3),
    /// so only the full id — which includes the per-port instance suffix — pinpoints
    /// one specific physical display.
    /// </summary>
    internal static string MonitorSelector(Display d) => IdSelectorPrefix + d.MonitorId;

    /// <summary>Short display label, e.g. "SAM75B3" (independent of the saved selector).</summary>
    internal static string MonitorTag(Display d)
    {
        var id = d.MonitorId;
        if (id.StartsWith("MONITOR\\", StringComparison.OrdinalIgnoreCase))
        {
            var rest = id["MONITOR\\".Length..];
            var cut = rest.IndexOf('\\');
            if (cut > 0)
                return rest[..cut];
        }
        return d.MonitorName;
    }

    /// <summary>Creates a desktop shortcut that launches this exe with --game/--monitor arguments.</summary>
    internal static void CreateDesktopShortcut(string gamePath, string monitorSelector, string? shortcutName)
    {
        if (!File.Exists(gamePath))
            throw new FileNotFoundException($"Game executable not found:\n{gamePath}");
        var displays = EnumerateDisplays();
        // SelectMonitor throws InvalidOperationException itself when the selector is
        // ambiguous; a null result here means it matched nothing at all.
        var target = SelectMonitor(displays, monitorSelector)
            ?? throw new InvalidOperationException(
                $"Monitor '{monitorSelector}' not found among the attached displays. " +
                $"Run with --list to see the exact ids, or pick the monitor in the GUI.");

        var name = string.IsNullOrWhiteSpace(shortcutName)
            ? $"{Path.GetFileNameWithoutExtension(gamePath)} — {MonitorTag(target)}"
            : shortcutName;
        var lnkPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name + ".lnk");
        var selector = MonitorSelector(target);
        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine the launcher executable path.");

        ShortcutFactory.Create(lnkPath, exePath, $"--game \"{gamePath}\" --monitor {selector}",
            AppContext.BaseDirectory, iconPath: gamePath);
        Log($"Shortcut created: {lnkPath} (game \"{gamePath}\", monitor {selector})");
    }

    internal static Config LoadConfig()
    {
        if (!File.Exists(ConfigPath))
        {
            var def = new Config();
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true }));
            return def;
        }
        return JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath)) ?? new Config();
    }

    internal static List<Display> EnumerateDisplays()
    {
        var result = new List<Display>();
        for (uint i = 0; ; i++)
        {
            var dev = NewDisplayDevice();
            if (!EnumDisplayDevices(null, i, ref dev, 0))
                break;
            if ((dev.StateFlags & ATTACHED_TO_DESKTOP) == 0)
                continue;

            var dm = new DEVMODE { dmDeviceName = new string('\0', 32), dmFormName = new string('\0', 32), dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettingsEx(dev.DeviceName, ENUM_CURRENT_SETTINGS, ref dm, 0))
                throw new InvalidOperationException($"EnumDisplaySettingsEx failed for {dev.DeviceName}");

            // The GDI number (\\.\DISPLAYn) gets reshuffled when the primary changes,
            // so identify the physical monitor by its EDID hardware id instead.
            var mon = NewDisplayDevice();
            string monitorId = dev.DeviceName, monitorName = dev.DeviceString;
            if (EnumDisplayDevices(dev.DeviceName, 0, ref mon, 0))
            {
                var id = mon.DeviceID.TrimEnd('\0');
                var name = mon.DeviceString.TrimEnd('\0');
                if (id.Length > 0) monitorId = id;
                if (name.Length > 0) monitorName = name;
            }

            result.Add(new Display(
                dev.DeviceName, monitorId, monitorName,
                (dev.StateFlags & PRIMARY_DEVICE) != 0,
                dm.dmPositionX, dm.dmPositionY, dm.dmPelsWidth, dm.dmPelsHeight));
        }
        return result;
    }

    private static DISPLAY_DEVICE NewDisplayDevice() => new()
    {
        cb = Marshal.SizeOf<DISPLAY_DEVICE>(),
        DeviceName = new string('\0', 32),
        DeviceString = new string('\0', 128),
        DeviceID = new string('\0', 128),
        DeviceKey = new string('\0', 128),
    };

    internal static Display? SelectMonitor(List<Display> displays, string selector)
    {
        var s = selector.Trim();

        // Ambiguity is a distinct, actionable failure: never fall back to the first
        // match. The GUI stays available for picking the exact display manually.
        Display? Unambiguous(List<Display> matches)
        {
            if (matches.Count > 1)
                throw new InvalidOperationException(
                    $"Monitor selector '{s}' is ambiguous: it matches {matches.Count} attached displays " +
                    $"({string.Join(", ", matches.Select(d => $"{d.MonitorName} at ({d.X},{d.Y})"))}). " +
                    $"Use the exact 'id:<MonitorId>' selector from --list, or pick the monitor in the GUI.");
            return matches.SingleOrDefault();
        }

        // Exact form saved by the GUI/shortcuts: "id:<full MonitorId>" - strict match.
        // Even here several displays could share the same full id, so ambiguity throws.
        if (s.StartsWith(IdSelectorPrefix, StringComparison.OrdinalIgnoreCase))
            return Unambiguous(displays
                .Where(d => string.Equals(d.MonitorId, s[IdSelectorPrefix.Length..], StringComparison.OrdinalIgnoreCase))
                .ToList());

        switch (s.ToLowerInvariant())
        {
            case "left":
                return displays.MinBy(d => d.X);
            case "right":
                return displays.MaxBy(d => d.X);
            case "middle" or "center":
                return displays.Count == 3 ? displays.OrderBy(d => d.X).Skip(1).First() : null;
            case "primary":
                return displays.FirstOrDefault(d => d.IsPrimary);
        }
        if (int.TryParse(s, out int idx) && idx >= 1 && idx <= displays.Count)
            return displays.OrderBy(d => d.X).ElementAt(idx - 1);

        // Legacy free-form selector: case-insensitive substring against the EDID id
        // or model name (covers old shortcuts like "MONITOR\SAM75B3" too). Identical
        // monitors share those strings, so it is accepted only when it resolves to
        // exactly one display; an ambiguous selector throws instead of silently
        // picking the first one.
        return Unambiguous(displays
            .Where(d =>
                d.MonitorId.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                d.MonitorName.Contains(s, StringComparison.OrdinalIgnoreCase))
            .ToList());
    }

    /// <summary>
    /// Promote <paramref name="target"/> to primary via MultiMonitorTool, then wait until it
    /// took effect. The GDI device name passed to MMT is resolved fresh, because Windows
    /// reshuffles \\.\DISPLAYn numbers when the topology is rewritten.
    /// </summary>
    private static void SetPrimary(Config cfg, Display target)
    {
        var currentName = EnumerateDisplays().SingleOrDefault(d => string.Equals(d.MonitorId, target.MonitorId, StringComparison.OrdinalIgnoreCase))?.DeviceName
            ?? throw new InvalidOperationException($"Monitor {target.MonitorName} ({target.MonitorId}) is no longer attached.");

        var psi = new ProcessStartInfo
        {
            FileName = cfg.MultiMonitorTool,
            Arguments = $"/SetPrimary {currentName}",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var tool = Process.Start(psi) ?? throw new InvalidOperationException(
            $"Failed to start '{cfg.MultiMonitorTool}'. Make sure it is on PATH or set the full path in {ConfigPath}.");
        if (!tool.WaitForExit(15000))
        {
            tool.Kill();
            throw new InvalidOperationException("MultiMonitorTool did not exit within 15 s.");
        }

        // The switch is asynchronous - wait until it actually took effect.
        for (int i = 0; i < 100; i++)
        {
            if (EnumerateDisplays().SingleOrDefault(d => string.Equals(d.MonitorId, target.MonitorId, StringComparison.OrdinalIgnoreCase))?.IsPrimary == true)
                return;
            Thread.Sleep(100);
        }
        throw new InvalidOperationException($"Timed out waiting for {target.MonitorName} to become primary.");
    }

    internal static void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        try
        {
            File.AppendAllText(LogPath, line + Environment.NewLine);
        }
        catch
        {
            // logging must never take the launcher down
        }
        Console.WriteLine(line);
    }
}
