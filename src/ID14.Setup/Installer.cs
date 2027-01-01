using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace ID14.Setup;

/// <summary>Everything setup does to the machine, and its exact reverse.</summary>
public sealed class Installer
{
    public const string Product = "iD14 Open Driver", ServiceName = "ID14OpenDriver", PanelExe = "iD14.exe",
        ServiceExe = "ID14.Service.exe", UninstallExe = "Uninstall.exe", RunValue = "iD14 Mixer";
    const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ID14OpenDriver";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    const string HardwareId = "VID_2708&PID_0002&MI_00";

    public static string Version => typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public static string DefaultDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Product);

    /// <summary>Where an earlier version is installed, if any.</summary>
    public static string? InstalledDir()
    {
        using var k = Registry.LocalMachine.OpenSubKey(UninstallKey);
        return k?.GetValue("InstallLocation") as string;
    }

    public string Dir { get; set; } = InstalledDir() ?? DefaultDir;
    public bool Autostart { get; set; } = true;
    public bool DesktopShortcut { get; set; }
    public event Action<string>? Log;
    public event Action<double, string>? Progress;

    void Say(string s) => Log?.Invoke(s);
    void Step(double at, string what, Action a) { Progress?.Invoke(at, what); Say("- " + what); a(); }

    // ------------------------------------------------------------------ install
    public void Install()
    {
        Step(0.02, L.T("Stopping running components", "Futó részek leállítása"), StopEverything);
        Step(0.10, L.T("Copying program files", "Programfájlok másolása"), ExtractPayload);
        Step(0.55, L.T("Copying the uninstaller", "Eltávolító másolása"), CopySelf);
        Step(0.57, L.T("Registering the ASIO driver", "Az ASIO-illesztő regisztrálása"), () => Asio(true));
        Step(0.60, L.T("Signing the driver package for this PC", "Illesztőcsomag aláírása ehhez a géphez"), SignDriver);
        Step(0.70, L.T("Installing the driver", "Illesztőprogram telepítése"), AddDriver);
        Step(0.80, L.T("Registering the background service", "Háttérszolgáltatás regisztrálása"), () =>
            Services.Install(ServiceName, Product,
                "Talks to the Audient iD14 over WinUSB: mixer control, metering and audio streaming for Windows sound.",
                $"\"{Path.Combine(Dir, ServiceExe)}\""));
        Step(0.88, L.T("Starting the service", "Szolgáltatás indítása"), () => Services.Start(ServiceName));
        Step(0.93, L.T("Creating shortcuts", "Parancsikonok létrehozása"), Shortcuts);
        Step(0.97, L.T("Registering in Installed apps", "Bejegyzés a telepített alkalmazások közé"), RegisterUninstall);
        if (_panelWasRunning) LaunchPanel();   // it was open before the update: bring it back
        Progress?.Invoke(1, L.T("Done", "Kész"));
        Say(L.T("Installation finished.", "A telepítés befejeződött."));
    }

    bool _panelWasRunning;

    void StopEverything()
    {
        _panelWasRunning = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(PanelExe)).Length > 0;
        KillAll(PanelExe);
        if (Services.Exists(ServiceName)) { Say("stopping service"); Services.Stop(ServiceName); }
        KillAll(ServiceExe);   // e.g. a copy started by hand in console mode: it would hold the card
    }

    void KillAll(string exe)
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try { Say($"closing {exe} (pid {p.Id})"); p.Kill(true); p.WaitForExit(5000); } catch (Exception e) { Say("  " + e.Message); }
        }
    }

    void ExtractPayload()
    {
        using var s = typeof(Installer).Assembly.GetManifestResourceStream("payload.zip")
            ?? throw new InvalidOperationException("this setup has no payload (build it with build-installer.ps1)");
        using var zip = new ZipArchive(s, ZipArchiveMode.Read);
        Directory.CreateDirectory(Dir);
        int n = 0, total = zip.Entries.Count;
        foreach (var e in zip.Entries)
        {
            string dest = Path.GetFullPath(Path.Combine(Dir, e.FullName));
            if (!dest.StartsWith(Path.GetFullPath(Dir), StringComparison.OrdinalIgnoreCase)) continue;
            if (e.FullName.EndsWith('/')) { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try { e.ExtractToFile(dest, true); }
            catch (IOException) when (File.Exists(dest))
            {
                // in use, e.g. the ASIO driver loaded by a running DAW: a loaded file can still be renamed
                string old = dest + ".old-" + DateTime.Now.Ticks;
                File.Move(dest, old);
                Shell.DeleteAtReboot(old);
                Say($"{e.FullName} was in use; the old copy is removed at the next restart");
                e.ExtractToFile(dest, true);
            }
            if (++n % 25 == 0) Progress?.Invoke(0.10 + 0.45 * n / total, L.T($"Copying program files ({n}/{total})", $"Programfájlok másolása ({n}/{total})"));
        }
        Say($"{n} files in {Dir}");
    }

    /// <summary>The 64-bit and 32-bit ASIO DLLs, each registered by the matching regsvr32.</summary>
    void Asio(bool register)
    {
        foreach (var (dll, sysDir) in new[] { ("iD14Asio64.dll", Environment.SystemDirectory),
                                              ("iD14Asio32.dll", Environment.GetFolderPath(Environment.SpecialFolder.SystemX86)) })
        {
            string path = Path.Combine(Dir, "asio", dll);
            if (!File.Exists(path)) { Say($"  {dll} not found"); continue; }
            var (code, output) = Shell.Run(Path.Combine(sysDir, "regsvr32.exe"), $"/s {(register ? "" : "/u ")}\"{path}\"");
            Say($"  regsvr32 {(register ? "" : "/u ")}{dll}: exit {code} {output}".TrimEnd());
            // not fatal: the driver, service and mixer must still be installed (and started again)
            if (code != 0 && register) Say($"WARNING: registering {dll} failed (regsvr32 exit {code}); ASIO programs will not see the iD14");
        }
    }

    void CopySelf()
    {
        string self = Environment.ProcessPath!, dest = Path.Combine(Dir, UninstallExe);
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) File.Copy(self, dest, true);
    }

    void SignDriver()
    {
        string drv = Path.Combine(Dir, "driver");
        var cert = DriverCatalog.CreateAndSign(drv, "id14.inf", "id14.cat", Say);
        foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var st = new X509Store(name, StoreLocation.LocalMachine);
            st.Open(OpenFlags.ReadWrite);
            st.Add(cert);
        }
        Say("certificate trusted for this driver package");
    }

    void AddDriver()
    {
        var (code, output) = Shell.Run(Shell.System32("pnputil.exe"), $"/add-driver \"{Path.Combine(Dir, "driver", "id14.inf")}\" /install");
        Say(output.Trim());
        // 0 = installed, 259 = nothing to update (card not plugged in, or already on this driver), 3010 = reboot needed
        if (code is not (0 or 259 or 3010)) throw new InvalidOperationException($"pnputil failed ({code})");
        if (code == 3010) Say(L.T("Windows asks for a restart to finish the driver update.", "A Windows újraindítást kér az illesztő frissítéséhez."));
        // drop older copies of this package that no device uses any more (in-use ones are refused, which is fine)
        string? added = PublishedDriver.NameFrom(output);
        foreach (var old in PublishedDriver.Outdated(OurDriverPackages().Select(f => Path.GetFileName(f)).ToList(), added))
            Shell.Run(Shell.System32("pnputil.exe"), $"/delete-driver {old}");
        // without the package Windows would give the card to its own driver, which hangs with it
        if (!OurDriverPackages().Any(f => added == null || Path.GetFileName(f).Equals(added, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(L.T("the driver is missing from the Windows driver store after installing it", "az illesztő a telepítés után hiányzik a Windows illesztőtárából"));
    }

    /// <summary>Published copies (oemNN.inf) of this project's INF in the driver store. Text match, so it works in any Windows language.</summary>
    static IEnumerable<string> OurDriverPackages()
    {
        string inf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        foreach (var f in Directory.EnumerateFiles(inf, "oem*.inf"))
        {
            string text;
            try { text = File.ReadAllText(f); } catch { continue; }
            if (text.Contains(HardwareId, StringComparison.OrdinalIgnoreCase) && text.Contains("iD14 Open Driver", StringComparison.Ordinal))
                yield return f;
        }
    }

    void Shortcuts()
    {
        string panel = Path.Combine(Dir, PanelExe);
        string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "iD14 Mixer.lnk");
        MakeShortcut(menu, panel, "", "Audient iD14 mixer");
        string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "iD14 Mixer.lnk");
        if (DesktopShortcut) MakeShortcut(desk, panel, "", "Audient iD14 mixer");
        else File.Delete(desk);
        using var run = Registry.LocalMachine.CreateSubKey(RunKey);
        if (Autostart) run.SetValue(RunValue, $"\"{panel}\" -hide");
        else run.DeleteValue(RunValue, false);
    }

    static void MakeShortcut(string lnk, string target, string args, string description)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell is not available");
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic sc = shell.CreateShortcut(lnk);
        sc.TargetPath = target;
        sc.Arguments = args;
        sc.WorkingDirectory = Path.GetDirectoryName(target);
        sc.Description = description;
        sc.IconLocation = target + ",0";
        sc.Save();
    }

    void RegisterUninstall()
    {
        using var k = Registry.LocalMachine.CreateSubKey(UninstallKey);
        string un = Path.Combine(Dir, UninstallExe);
        k.SetValue("DisplayName", Product);
        k.SetValue("DisplayVersion", Version);
        k.SetValue("Publisher", "iD14 Open Driver project (unofficial, not Audient)");
        k.SetValue("InstallLocation", Dir);
        k.SetValue("DisplayIcon", Path.Combine(Dir, PanelExe));
        k.SetValue("UninstallString", $"\"{un}\" /uninstall");
        k.SetValue("QuietUninstallString", $"\"{un}\" /uninstall /quiet");
        k.SetValue("URLInfoAbout", "https://github.com/kellerdani04/id14-open-driver");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        long bytes = new DirectoryInfo(Dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
    }

    public void LaunchPanel() => Shell.OpenAsUser(Path.Combine(Dir, PanelExe));

    // ------------------------------------------------------------------ uninstall
    public void Uninstall()
    {
        Step(0.05, L.T("Closing the mixer and stopping the service", "A keverő bezárása, a szolgáltatás leállítása"), () =>
        {
            KillAll(PanelExe);
            try { Services.Stop(ServiceName); } catch (Exception e) { Say(e.Message); }
            KillAll(ServiceExe);
        });
        Step(0.20, L.T("Removing the service", "A szolgáltatás eltávolítása"), () => Services.Delete(ServiceName));
        Step(0.30, L.T("Removing the ASIO driver", "Az ASIO-illesztő eltávolítása"), () => Asio(false));
        Step(0.35, L.T("Removing the driver", "Az illesztőprogram eltávolítása"), () =>
        {
            foreach (var oem in OurDriverPackages().ToList())
            {
                var (code, output) = Shell.Run(Shell.System32("pnputil.exe"), $"/delete-driver {Path.GetFileName(oem)} /uninstall /force");
                Say($"{Path.GetFileName(oem)}: {code} {output.Trim()}");
            }
        });
        Step(0.60, L.T("Removing the driver certificates", "Az illesztő tanúsítványainak eltávolítása"), () =>
        {
            foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher })
            {
                using var st = new X509Store(name, StoreLocation.LocalMachine);
                st.Open(OpenFlags.ReadWrite);
                foreach (var c in st.Certificates.Where(c => c.Subject.StartsWith("CN=iD14 Open Driver", StringComparison.Ordinal)).ToList())
                {
                    st.Remove(c);
                    Say($"removed certificate {c.Thumbprint} from {name}");
                }
            }
        });
        Step(0.75, L.T("Removing shortcuts and settings entries", "Parancsikonok és bejegyzések törlése"), () =>
        {
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "iD14 Mixer.lnk"));
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "iD14 Mixer.lnk"));
            using (var run = Registry.LocalMachine.OpenSubKey(RunKey, true)) run?.DeleteValue(RunValue, false);
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
        });
        Step(0.90, L.T("Deleting program files", "Programfájlok törlése"), () =>
        {
            // the ASIO DLL may be loaded by a running DAW: then it goes at the next restart
            string asioDir = Path.Combine(Dir, "asio");
            if (Directory.Exists(asioDir))
            {
                foreach (var f in Directory.GetFiles(asioDir))
                    try { File.Delete(f); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Shell.DeleteAtReboot(f);
                        Say($"{Path.GetFileName(f)} is in use by an ASIO program; it is removed at the next restart");
                    }
                try { Directory.Delete(asioDir); } catch (IOException) { Shell.DeleteAtReboot(asioDir); }
            }
            // this program runs from the folder: delete it once we have exited
            string dir = Dir;
            Process.Start(new ProcessStartInfo(Shell.System32("cmd.exe"),
                $"/d /c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{dir}\"") { CreateNoWindow = true, UseShellExecute = false });
        });
        Progress?.Invoke(1, L.T("Done", "Kész"));
        Say(L.T("Uninstalled. Your mixer settings and presets were kept.", "Eltávolítva. A keverő beállításai és presetjei megmaradtak."));
    }

    // ------------------------------------------------------------------ prerequisites
    /// <summary>True when the VB-Audio Virtual Cable (used for Windows sound) is installed.</summary>
    public static bool VirtualCablePresent()
    {
        using var render = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render");
        if (render == null) return false;
        foreach (var id in render.GetSubKeyNames())
        {
            using var props = render.OpenSubKey(id + @"\Properties");
            if (props?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") is string name &&
                name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) && (props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string ?? "").Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
