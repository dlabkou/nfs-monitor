namespace NfsMonitor;

internal sealed class PrimarySession(string statePath, Func<List<Program.Display>> displays, Action<Program.Display> setPrimary)
{
    // The caller holds the launcher mutex throughout recovery and the game/selftest.
    internal void Run(Program.Display original, Program.Display target, Action action)
    {
        if (target.IsPrimary)
        {
            action();
            return;
        }
        if (original.DeviceName == original.MonitorId || target.DeviceName == target.MonitorId)
            throw new InvalidOperationException("Cannot switch safely: a monitor has only a temporary display number.");

        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        var temp = statePath + ".tmp";
        File.WriteAllText(temp, original.MonitorId);
        File.Move(temp, statePath, overwrite: false); // Publish a complete record; never replace a pending one.
        try
        {
            setPrimary(target);
            action();
        }
        finally
        {
            RestorePending();
        }
    }

    internal void RestorePending()
    {
        string id;
        try { id = File.ReadAllText(statePath).Trim(); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        Program.Display? FindOriginal() => displays().SingleOrDefault(d =>
            string.Equals(d.MonitorId, id, StringComparison.OrdinalIgnoreCase));
        var original = FindOriginal();
        if (original is null || original.MonitorId == original.DeviceName)
            throw new InvalidOperationException($"Cannot identify the original monitor '{id}'. Reconnect it and retry --restore. Restore record kept: {statePath}");
        if (!original.IsPrimary)
        {
            setPrimary(original);
            if (FindOriginal()?.IsPrimary != true)
                throw new InvalidOperationException($"Monitor '{id}' is not primary. Restore record kept: {statePath}");
        }
        File.Delete(statePath);
        Program.Log($"Confirmed original primary: {id}.");
    }
}
