using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace ID14.Panel;

/// <summary>Single instance, lives in the notification area; "-hide" starts it minimised there.</summary>
public partial class App : Application
{
    Mutex? _single;
    Forms.NotifyIcon? _tray;
    MainWindow? _win;
    EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        _single = new Mutex(true, @"Local\ID14OpenDriverPanel", out bool first);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ID14OpenDriverPanelShow");
        if (!first) { _showSignal.Set(); Shutdown(); return; }
        new Thread(() => { while (_showSignal.WaitOne()) Dispatcher.BeginInvoke(ShowWindow); }) { IsBackground = true }.Start();

        _win = new MainWindow();
        _win.Closing += (_, ce) => { ce.Cancel = true; _win.Hide(); };
        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "iD14", Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("Show mixer", null, (_, _) => ShowWindow());
        // sample rate, as in the original iD tray menu
        var rate = new Forms.ToolStripMenuItem("Sample rate");
        foreach (var hz in ID14.Core.SystemSettings.Rates)
        {
            var item = new Forms.ToolStripMenuItem($"{hz / 1000.0:0.#} kHz") { Tag = hz };
            item.Click += (_, _) => _win?.SetSampleRate(hz);
            rate.DropDownItems.Add(item);
        }
        _tray.ContextMenuStrip.Items.Add(rate);
        _tray.ContextMenuStrip.Opening += (_, _) =>
        {
            foreach (Forms.ToolStripMenuItem i in rate.DropDownItems) i.Checked = _win != null && (int)i.Tag! == _win.CurrentRate;
        };
        _tray.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => { _tray.Visible = false; _tray.Dispose(); Shutdown(); });
        _tray.MouseClick += (_, me) => { if (me.Button == Forms.MouseButtons.Left) ShowWindow(); };
        _tray.MouseDoubleClick += (_, _) => ShowWindow();
        if (!e.Args.Contains("-hide")) ShowWindow();
    }

    void ShowWindow()
    {
        if (_win == null) return;
        _win.Show();
        if (_win.WindowState == WindowState.Minimized) _win.WindowState = WindowState.Normal;
        _win.Activate();
    }

    protected override void OnExit(ExitEventArgs e) { _tray?.Dispose(); base.OnExit(e); }
}
