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
            var selected = SelectMonitor(monitors, cfg.Monitor);
            Log(selected is null
                ? $"selector '{cfg.Monitor}' matches nothing"
                : $"selector '{cfg.Monitor}' -> {selected.MonitorName} ({selected.DeviceName})");
            return 0;
        }

        // Single instance: a second launch while the first is waiting on the game
        // must not switch monitors back from under it.
        using var mutex = new Mutex(true, @"Local\nfs-monitor-singleton", out bool createdNew);
        if (!createdNew)
        {
            Log("Another instance is already running - exiting.");
            MessageBox(IntPtr.Zero, "nfs-monitor is already running (waiting for the game to exit).", "nfs-monitor", 0x40 /* MB_ICONINFORMATION */);
            return 0;
        }

        // Crash recovery: if a previous run was killed mid-game, restore first.
        RestorePending(cfg);

        if (args.Contains("--restore"))
        {
            Log("--restore: pending state handled above.");
            return 0;
        }

        if (args.Contains("--selftest"))
        {
            Log("--- selftest: switching primary and back ---");
            var displays = EnumerateDisplays();
            var target = SelectMonitor(displays, cfg.Monitor) ?? throw new InvalidOperationException($"Monitor '{cfg.Monitor}' not found.");
            var original = displays.First(d => d.IsPrimary);
            Log($"selftest target: {target.MonitorName} ({target.MonitorId})");
            SetPrimary(cfg, target);
            Thread.Sleep(3000);
            SetPrimary(cfg, original);
            Log("--- selftest done ---");
            return 0;
        }

        if (!File.Exists(cfg.GamePath))
            throw new FileNotFoundException($"Game executable not found:\n{cfg.GamePath}\n\nEdit {ConfigPath}");

        var all = EnumerateDisplays();
        var gameMonitor = SelectMonitor(all, cfg.Monitor) ?? throw new InvalidOperationException($"Monitor '{cfg.Monitor}' not found. Run with --list to see monitors, edit {ConfigPath}.");
        var originalPrimary = all.First(d => d.IsPrimary);
        foreach (var d in all)
            Log($"display {d.DeviceName} primary={d.IsPrimary} pos=({d.X},{d.Y}) {d.Width}x{d.Height} [{d.MonitorName}]");
        Log($"target: {gameMonitor.MonitorName} ({gameMonitor.DeviceName}), game: {cfg.GamePath}");

        if (gameMonitor.MonitorId == originalPrimary.MonitorId)
        {
            Log("Target is already primary - no switch needed.");
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, originalPrimary.MonitorId);
            SetPrimary(cfg, gameMonitor);
            Log($"Primary switched to {gameMonitor.MonitorName}.");
        }

        try
        {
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
        }
        finally
        {
            RestorePending(cfg);
        }

        return 0;
    }

    private static string? ParseValueArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }

    /// <summary>Stable command-line selector for a display: EDID id without the volatile instance suffix.</summary>
    internal static string MonitorSelector(Display d)
    {
        // MONITOR\SAM75B3\{guid}\0004 -> MONITOR\SAM75B3 (the {guid}\instance part is not stable)
        var id = d.MonitorId;
        if (id.StartsWith("MONITOR\\", StringComparison.OrdinalIgnoreCase))
        {
            var cut = id.IndexOf('{');
            if (cut > "MONITOR\\".Length)
                return id[..(cut - 1)];
        }
        return id;
    }

    /// <summary>Short display label, e.g. "SAM75B3".</summary>
    internal static string MonitorTag(Display d)
    {
        var sel = MonitorSelector(d);
        return sel.StartsWith("MONITOR\\", StringComparison.OrdinalIgnoreCase) ? sel["MONITOR\\".Length..] : sel;
    }

    /// <summary>Creates a desktop shortcut that launches this exe with --game/--monitor arguments.</summary>
    internal static void CreateDesktopShortcut(string gamePath, string monitorSelector, string? shortcutName)
    {
        if (!File.Exists(gamePath))
            throw new FileNotFoundException($"Game executable not found:\n{gamePath}");
        var displays = EnumerateDisplays();
        var target = SelectMonitor(displays, monitorSelector)
            ?? throw new InvalidOperationException($"Monitor '{monitorSelector}' not found. Run with --list to see monitors.");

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

    /// <summary>If a previous run died before restoring, put the old primary back.</summary>
    private static void RestorePending(Config cfg)
    {
        if (!File.Exists(StatePath))
            return;
        var monitorId = File.ReadAllText(StatePath).Trim();
        try
        {
            var displays = EnumerateDisplays();
            var target = displays.FirstOrDefault(d => d.MonitorId == monitorId);
            if (target == null)
            {
                Log($"Pending restore: monitor {monitorId} no longer exists - nothing to do.");
            }
            else if (!target.IsPrimary)
            {
                SetPrimary(cfg, target);
                Log($"Restored primary to {target.MonitorName} (pending state).");
            }
            File.Delete(StatePath);
        }
        catch (Exception ex)
        {
            Log($"Pending restore failed for {monitorId}: {ex.Message}");
        }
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

        // Otherwise treat it as a monitor match: EDID id (e.g. "SAM75B3" from --list,
        // stable across topology changes) or model name, case-insensitive substring.
        return displays.FirstOrDefault(d =>
            d.MonitorId.Contains(s, StringComparison.OrdinalIgnoreCase) ||
            d.MonitorName.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Promote <paramref name="target"/> to primary via MultiMonitorTool, then wait until it
    /// took effect. The GDI device name passed to MMT is resolved fresh, because Windows
    /// reshuffles \\.\DISPLAYn numbers when the topology is rewritten.
    /// </summary>
    private static void SetPrimary(Config cfg, Display target)
    {
        var currentName = EnumerateDisplays().FirstOrDefault(d => d.MonitorId == target.MonitorId)?.DeviceName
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
            if (EnumerateDisplays().Any(d => d.MonitorId == target.MonitorId && d.IsPrimary))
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
