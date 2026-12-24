using System.Diagnostics;

namespace DysonControl.Windows.Services;

public sealed partial class AutomationService
{
    /// <summary>The one the app uses, on its own fans, settings and processes.</summary>
    public static AutomationService Instance { get; } = new(
        () => DeviceManager.Instance.Connections,
        () => SettingsService.Instance.Settings.Automation,
        () => SettingsService.Instance.Save(),
        RunningProcessNames,
        TimeProvider.System);

    private static HashSet<string> RunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try { names.Add(process.ProcessName); } catch { }
            finally { process.Dispose(); }
        }
        return names;
    }
}
