using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ID14.Service;

/// <summary>
/// Keeps the iD14's USB functions healthy:
///  * turns off USB selective suspend / enhanced power management for the card itself
///  * if a function of the card ends up in a failed state (code 10, 43, ...), restarts it
///  * if the audio function came up without its WinUSB driver, (re)installs the package
/// Runs as LocalSystem, checks every few seconds; actions are rate limited.
/// </summary>
public sealed class PnpWatchdog(ILogger<PnpWatchdog> log) : BackgroundService
{
    const string HwPrefix = @"USB\VID_2708&PID_0002";
    readonly Dictionary<string, (int count, DateTime last)> _restarts = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _powerFixed = new(StringComparer.OrdinalIgnoreCase);
    DateTime _lastDriverInstall = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { Check(); } catch (Exception e) { log.LogWarning("watchdog: {e}", e.Message); }
            await Task.Delay(TimeSpan.FromSeconds(3), stop).ContinueWith(_ => { });
        }
    }

    void Check()
    {
        foreach (var id in PresentInstances())
        {
            if (Cm.CM_Locate_DevNodeW(out uint dn, id, 0) != 0) continue;
            Cm.CM_Get_DevNode_Status(out _, out uint problem, dn, 0);
            bool isParent = !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);
            bool isAudio = id.Contains("&MI_00", StringComparison.OrdinalIgnoreCase);

            if (isParent && _powerFixed.Add(id)) FixPower(id);

            if (problem == 0) { _restarts.Remove(id); continue; }
            if (isAudio && problem is 28 or 1 or 18)      // no / failed / reinstall-needed driver
            {
                InstallDriver(id);
                continue;
            }
            if (problem is 10 or 43 or 31 or 24 or 21 or 47)
                Restart(isParent ? id : ParentOf(dn) ?? id, problem);
        }
    }

    static List<string> PresentInstances()
    {
        var list = new List<string>();
        Cm.CM_Get_Device_ID_List_SizeW(out uint len, "USB", Cm.CM_GETIDLIST_FILTER_ENUMERATOR | Cm.CM_GETIDLIST_FILTER_PRESENT);
        var buf = new char[len];
        if (Cm.CM_Get_Device_ID_ListW("USB", buf, len, Cm.CM_GETIDLIST_FILTER_ENUMERATOR | Cm.CM_GETIDLIST_FILTER_PRESENT) != 0) return list;
        foreach (var s in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (s.StartsWith(HwPrefix, StringComparison.OrdinalIgnoreCase)) list.Add(s);
        return list;
    }

    static string? ParentOf(uint dn)
    {
        if (Cm.CM_Get_Parent(out uint p, dn, 0) != 0) return null;
        var sb = new StringBuilder(512);
        return Cm.CM_Get_Device_IDW(p, sb, sb.Capacity, 0) == 0 ? sb.ToString() : null;
    }

    /// <summary>
    /// USB-resets the whole card (its composite parent), e.g. when its control interface locked up.
    /// Same rate limit as the automatic restarts.
    /// </summary>
    public void ResetCard()
    {
        var parent = PresentInstances().FirstOrDefault(i => !i.Contains("&MI_", StringComparison.OrdinalIgnoreCase));
        if (parent == null) { log.LogWarning("reset requested, but the iD14 is not present"); return; }
        lock (_resetLock)
        {
            // at most one reset per 30 s and 5 per 10 minutes, so a card that keeps locking up is not hammered
            var now = DateTime.UtcNow;
            _resets.RemoveAll(t => now - t > TimeSpan.FromMinutes(10));
            if (_resets.Count > 0 && now - _resets[^1] < TimeSpan.FromSeconds(30)) return;
            if (_resets.Count >= 5) { log.LogWarning("the iD14 keeps locking up; not resetting it again for a while - unplug and replug it"); return; }
            _resets.Add(now);
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            log.LogWarning("USB-resetting the iD14 ({id}) because its control interface stopped answering", parent);
            Run("pnputil.exe", $"/restart-device \"{parent}\"");
        });
    }
    readonly object _resetLock = new();
    readonly List<DateTime> _resets = new();

    void Restart(string id, uint problem)
    {
        _restarts.TryGetValue(id, out var r);
        if (DateTime.UtcNow - r.last < TimeSpan.FromSeconds(20)) return;
        if (r.count >= 5 && DateTime.UtcNow - r.last < TimeSpan.FromMinutes(10)) return; // give up for a while
        if (r.count >= 5) r.count = 0;
        _restarts[id] = (r.count + 1, DateTime.UtcNow);
        log.LogWarning("restarting iD14 device {id} (problem code {p}, attempt {n})", id, problem, r.count + 1);
        Run("pnputil.exe", $"/restart-device \"{id}\"");
    }

    void InstallDriver(string id)
    {
        if (DateTime.UtcNow - _lastDriverInstall < TimeSpan.FromMinutes(2)) return;
        _lastDriverInstall = DateTime.UtcNow;
        var inf = Path.Combine(AppContext.BaseDirectory, "driver", "id14.inf");
        if (!File.Exists(inf)) { log.LogWarning("control driver package missing: {inf}", inf); return; }
        log.LogInformation("installing the iD14 driver on {id}", id);
        Run("pnputil.exe", $"/add-driver \"{inf}\" /install");
    }

    void FixPower(string id)
    {
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}\Device Parameters", true);
            bool changed = false;
            foreach (var name in new[] { "EnhancedPowerManagementEnabled", "AllowIdleIrpInD3", "SelectiveSuspendEnabled", "DeviceSelectiveSuspended" })
            {
                if (k.GetValue(name) is int v && v == 0) continue;
                k.SetValue(name, 0, RegistryValueKind.DWord);
                changed = true;
            }
            if (changed) log.LogInformation("disabled USB power saving for {id} (takes effect at next connect)", id);
        }
        catch (Exception e) { log.LogWarning("power settings for {id}: {e}", id, e.Message); }
    }

    void Run(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(120_000)) { p.Kill(); log.LogWarning("{exe} timed out", exe); return; }
            log.LogInformation("{exe} {args} -> {code}: {out}", exe, args, p.ExitCode, output.Trim());
        }
        catch (Exception e) { log.LogWarning("{exe} failed: {e}", exe, e.Message); }
    }

    static class Cm
    {
        public const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x1, CM_GETIDLIST_FILTER_PRESENT = 0x100;
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern uint CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern uint CM_Get_Device_ID_ListW(string filter, char[] buf, uint len, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern uint CM_Locate_DevNodeW(out uint dn, string id, uint flags);
        [DllImport("cfgmgr32.dll")] public static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint dn, uint flags);
        [DllImport("cfgmgr32.dll")] public static extern uint CM_Get_Parent(out uint parent, uint dn, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern uint CM_Get_Device_IDW(uint dn, StringBuilder buf, int len, uint flags);
    }
}
