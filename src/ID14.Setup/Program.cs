using System.Globalization;
using System.Windows;

namespace ID14.Setup;

/// <summary>Hungarian when Windows is Hungarian, English otherwise.</summary>
static class L
{
    public static bool Hu => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "hu";
    public static string T(string en, string hu) => Hu ? hu : en;
}

static class Program
{
    public static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Installer.Product, "setup.log");

    /// <summary>
    /// Setup.exe            the wizard
    /// Setup.exe /quiet     install without questions (defaults; /noautostart, /desktop, /dir=PATH)
    /// Uninstall.exe /uninstall [/quiet]
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        bool Has(string a) => args.Any(x => x.Equals(a, StringComparison.OrdinalIgnoreCase));
        if (args.FirstOrDefault(a => a.StartsWith("/lang=", StringComparison.OrdinalIgnoreCase)) is string lang)
            CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo(lang[6..]);
        bool uninstall = Has("/uninstall") || Path.GetFileName(Environment.ProcessPath ?? "").Equals(Installer.UninstallExe, StringComparison.OrdinalIgnoreCase);
        TextWriter log;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            log = new StreamWriter(LogPath, true, new System.Text.UTF8Encoding(true)) { AutoFlush = true };
        }
        catch { log = TextWriter.Null; }   // not elevated (preview) or a locked file: setup works without its log
        log.WriteLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {(uninstall ? "uninstall" : "install")} {Installer.Version}");

        var inst = new Installer();
        inst.Log += s => { lock (log) log.WriteLine(s); };
        if (uninstall && Installer.InstalledDir() is null && Path.GetFileName(Environment.ProcessPath ?? "") == Installer.UninstallExe)
            inst.Dir = Path.GetDirectoryName(Environment.ProcessPath)!;

        if (Has("/quiet"))
        {
            if (args.FirstOrDefault(a => a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase)) is string d) inst.Dir = d[5..].Trim('"');
            inst.Autostart = !Has("/noautostart");
            inst.DesktopShortcut = Has("/desktop");
            try { if (uninstall) inst.Uninstall(); else inst.Install(); return 0; }
            catch (Exception e) { log.WriteLine("FAILED: " + e); return 1; }
        }

        if (args.FirstOrDefault(a => a.StartsWith("/screenshots=", StringComparison.OrdinalIgnoreCase)) is string shots)
        {
            var w = new WizardWindow(inst, uninstall) { ShowActivated = false, Left = -10000, WindowStartupLocation = WindowStartupLocation.Manual };
            w.Show();
            w.SaveScreenshots(shots[13..].Trim('"'));
            w.Close();
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        return app.Run(new WizardWindow(inst, uninstall));
    }
}
