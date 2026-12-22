using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PcAgent;

public static class PowerService
{
    public static bool Execute(string cmd, bool confirm)
    {
        if (!confirm) return false;

        switch (cmd)
        {
            case "lock":
                return LockWorkStation();
            case "sleep":
                return SetSuspendState(false, false, false);
            case "restart":
                return StartShutdownProcess("/r /t 2");
            case "shutdown":
                return StartShutdownProcess("/s /t 2");
            default:
                return false;
        }
    }

    private static bool StartShutdownProcess(string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
}
