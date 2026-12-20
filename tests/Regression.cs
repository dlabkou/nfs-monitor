using Launcher = NfsMonitor.Program;
using NfsMonitor;

internal static class Regression
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception(what);
    }

    static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    static void Main()
    {
        var a = new Launcher.Display("DISPLAY1", @"MONITOR\SAM1\{guid}\0001", "Samsung", true, 0, 0, 100, 100);
        var b = a with { DeviceName = "DISPLAY2", MonitorId = @"MONITOR\SAM1\{guid}\0002", IsPrimary = false, X = 100 };
        Check(Launcher.SelectMonitor([a, b], Launcher.MonitorSelector(b)) == b, "Wrong instance selected");
        Check(Launcher.SelectMonitor([a], Launcher.MonitorSelector(b)) == null, "Missing instance matched its twin");
        Check(Launcher.SelectMonitor([a], "SAM1") == a, "Unambiguous legacy selector broken");
        Throws<InvalidOperationException>(() => Launcher.SelectMonitor([a, b], "SAM1"));

        var dir = Directory.CreateTempSubdirectory("nfs-monitor-tests-");
        try
        {
            var file = Path.Combine(dir.FullName, "pending.txt");
            var primary = a.MonitorId;
            bool attached = true, failSwitch = false, ignoreRestore = false;
            List<Launcher.Display> Displays() => (attached ? new[] { a, b } : [b])
                .Select(d => d with { IsPrimary = primary == d.MonitorId }).ToList();
            var session = new PrimarySession(file, Displays, d =>
            {
                Check(File.ReadAllText(file) == a.MonitorId, "Switched without original journal");
                if (!ignoreRestore || d.MonitorId != a.MonitorId) primary = d.MonitorId;
                if (failSwitch && d.MonitorId == b.MonitorId) throw new IOException("Switch verification failed");
            });
            session.RestorePending(); // No record is a normal first run.
            session.Run(a, b, () => Check(primary == b.MonitorId, "Did not switch before action"));
            Check(!File.Exists(file) && primary == a.MonitorId, "Successful session did not restore");
            failSwitch = true;
            Throws<IOException>(() => session.Run(a, b, () => throw new Exception("Action ran after failed switch")));
            Check(!File.Exists(file) && primary == a.MonitorId, "Partial switch not rolled back");
            failSwitch = false;
            Throws<IOException>(() => session.Run(a, b, () => throw new IOException("Game failed")));
            Check(!File.Exists(file) && primary == a.MonitorId, "Action failure not rolled back");
            Throws<InvalidOperationException>(() => session.Run(a, b, () => attached = false));
            Check(File.ReadAllText(file) == a.MonitorId, "Disconnected original lost");
            Throws<IOException>(() => session.Run(b with { IsPrimary = true }, a with { IsPrimary = false }, () => {}));
            Check(File.ReadAllText(file) == a.MonitorId, "Pending record overwritten");
            attached = true;
            ignoreRestore = true;
            Throws<InvalidOperationException>(session.RestorePending);
            Check(File.Exists(file), "Unconfirmed restoration discarded");
            var brokenTool = new PrimarySession(file, Displays, _ => throw new IOException("Tool unavailable"));
            Throws<IOException>(brokenTool.RestorePending);
            Check(File.ReadAllText(file) == a.MonitorId, "Tool failure lost recovery record");
            var restarted = new PrimarySession(file, Displays, d => primary = d.MonitorId);
            restarted.RestorePending();
            Check(!File.Exists(file) && primary == a.MonitorId, "Restart did not recover");
            session.Run(a, a, () => Check(!File.Exists(file), "Unnecessary switch"));
            Console.WriteLine("OK: monitor selection, rollback and recovery.");
        }
        finally { dir.Delete(recursive: true); }
    }
}
