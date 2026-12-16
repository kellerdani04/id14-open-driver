using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ID14.Setup;

static class Shell
{
    /// <summary>Runs a console tool hidden and returns its exit code and combined output.</summary>
    public static (int code, string output) Run(string exe, string args, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new TimeoutException($"{Path.GetFileName(exe)} did not finish"); }
        return (p.ExitCode, output + err.Result);
    }

    public static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileExW(string from, string? to, int flags);
    /// <summary>Deletes a file at the next restart (for files that are in use now).</summary>
    public static void DeleteAtReboot(string path) => MoveFileExW(path, null, 4 /*MOVEFILE_DELAY_UNTIL_REBOOT*/);

    /// <summary>Starts a program as the signed-in user (not elevated), through Explorer.</summary>
    public static void OpenAsUser(string target)
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{target}\"") { UseShellExecute = false }); }
        catch { }
    }
}

/// <summary>The few Service Control Manager calls setup needs (no extra packages).</summary>
static class Services
{
    const uint SC_MANAGER_ALL_ACCESS = 0xF003F, SERVICE_ALL_ACCESS = 0xF01FF;
    const uint SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_AUTO_START = 2, SERVICE_ERROR_NORMAL = 1, SERVICE_NO_CHANGE = 0xFFFFFFFF;
    const uint SERVICE_CONTROL_STOP = 1, SERVICE_STOPPED = 1, SERVICE_RUNNING = 4;
    const int ERROR_SERVICE_DOES_NOT_EXIST = 1060, ERROR_SERVICE_NOT_ACTIVE = 1062, ERROR_SERVICE_ALREADY_RUNNING = 1056;

    public static bool Exists(string name)
    {
        using var scm = OpenScm();
        using var s = OpenService(scm, name, SERVICE_ALL_ACCESS);
        return !s.IsInvalid;
    }

    /// <summary>Creates the service, or points an existing one at <paramref name="binPath"/>. Runs as LocalSystem.</summary>
    public static void Install(string name, string display, string description, string binPath)
    {
        using var scm = OpenScm();
        using var existing = OpenService(scm, name, SERVICE_ALL_ACCESS);
        SafeSc s;
        if (!existing.IsInvalid)
        {
            if (!ChangeServiceConfigW(existing, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, binPath, null, IntPtr.Zero, null, "LocalSystem", null, display))
                throw new Win32Exception();
            s = existing;
        }
        else
        {
            s = CreateServiceW(scm, name, display, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START,
                SERVICE_ERROR_NORMAL, binPath, null, IntPtr.Zero, null, null, null);
            if (s.IsInvalid) throw new Win32Exception();
        }
        using (s)
        {
            var desc = new SERVICE_DESCRIPTION { lpDescription = description };
            ChangeServiceConfig2W(s, 1 /*SERVICE_CONFIG_DESCRIPTION*/, ref desc);
            // restart after 5 s, 5 s, 30 s; forget failures after a day
            var actions = new[] { new SC_ACTION { Type = 1, Delay = 5000 }, new SC_ACTION { Type = 1, Delay = 5000 }, new SC_ACTION { Type = 1, Delay = 30000 } };
            var h = GCHandle.Alloc(actions, GCHandleType.Pinned);
            try
            {
                var fa = new SERVICE_FAILURE_ACTIONS { dwResetPeriod = 86400, cActions = 3, lpsaActions = h.AddrOfPinnedObject() };
                ChangeServiceConfig2W(s, 2 /*SERVICE_CONFIG_FAILURE_ACTIONS*/, ref fa);
            }
            finally { h.Free(); }
        }
    }

    public static void Start(string name)
    {
        using var scm = OpenScm();
        using var s = OpenService(scm, name, SERVICE_ALL_ACCESS);
        if (s.IsInvalid) throw new Win32Exception();
        if (!StartServiceW(s, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != ERROR_SERVICE_ALREADY_RUNNING) throw new Win32Exception();
        WaitFor(s, SERVICE_RUNNING, 20000);
    }

    public static void Stop(string name)
    {
        using var scm = OpenScm();
        using var s = OpenService(scm, name, SERVICE_ALL_ACCESS);
        if (s.IsInvalid) return;
        if (!ControlService(s, SERVICE_CONTROL_STOP, out _) && Marshal.GetLastWin32Error() != ERROR_SERVICE_NOT_ACTIVE) throw new Win32Exception();
        WaitFor(s, SERVICE_STOPPED, 20000);
    }

    public static void Delete(string name)
    {
        using var scm = OpenScm();
        using var s = OpenService(scm, name, SERVICE_ALL_ACCESS);
        if (s.IsInvalid) return;
        DeleteService(s);
    }

    static void WaitFor(SafeSc s, uint state, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (QueryServiceStatus(s, out var st) && st.dwCurrentState != state)
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("the service did not change state in time");
            Thread.Sleep(250);
        }
    }

    static SafeSc OpenScm()
    {
        var h = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (h.IsInvalid) throw new Win32Exception();
        return h;
    }

    static SafeSc OpenService(SafeSc scm, string name, uint access) => OpenServiceW(scm, name, access);

    sealed class SafeSc : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeSc() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)] struct SERVICE_STATUS { public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SERVICE_DESCRIPTION { public string lpDescription; }
    [StructLayout(LayoutKind.Sequential)] struct SC_ACTION { public int Type; public uint Delay; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_FAILURE_ACTIONS { public uint dwResetPeriod; public string? lpRebootMsg; public string? lpCommand; public uint cActions; public IntPtr lpsaActions; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeSc OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeSc OpenServiceW(SafeSc scm, string name, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeSc CreateServiceW(SafeSc scm, string name, string display, uint access, uint type, uint start, uint error,
        string binPath, string? group, IntPtr tag, string? deps, string? account, string? password);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ChangeServiceConfigW(SafeSc s, uint type, uint start, uint error, string binPath, string? group, IntPtr tag,
        string? deps, string? account, string? password, string display);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ChangeServiceConfig2W(SafeSc s, uint level, ref SERVICE_DESCRIPTION info);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ChangeServiceConfig2W(SafeSc s, uint level, ref SERVICE_FAILURE_ACTIONS info);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool StartServiceW(SafeSc s, uint argc, IntPtr argv);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ControlService(SafeSc s, uint control, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatus(SafeSc s, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DeleteService(SafeSc s);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool CloseServiceHandle(IntPtr h);
}
