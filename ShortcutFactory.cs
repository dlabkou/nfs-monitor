using System.Runtime.InteropServices;

namespace NfsMonitor;

/// <summary>Creates Windows .lnk shortcuts via the built-in WScript.Shell COM object.</summary>
internal static class ShortcutFactory
{
    public static void Create(string lnkPath, string targetPath, string arguments, string workingDirectory, string iconPath)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM object is not available.");
        dynamic shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("Failed to instantiate WScript.Shell.");
        try
        {
            dynamic link = shell.CreateShortcut(lnkPath);
            try
            {
                link.TargetPath = targetPath;
                link.Arguments = arguments;
                link.WorkingDirectory = workingDirectory;
                link.IconLocation = $"{iconPath},0";
                link.Save();
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }
}
