using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ID14.Setup;

/// <summary>The setup / uninstall wizard. Built in code: a dark step list on the left, the page on the right.</summary>
public sealed class WizardWindow : Window
{
    static readonly Brush Side = Hex("#17181b"), Accent = Hex("#3d8fe0"), Muted = Hex("#8a8f98"), Warn = Hex("#b5651d"), Good = Hex("#2e8b57");
    static Brush Hex(string h) { var b = (Brush)new BrushConverter().ConvertFrom(h)!; b.Freeze(); return b; }

    readonly Installer _inst;
    readonly bool _uninstall;
    readonly List<(string title, Func<UIElement> build)> _pages = new();
    readonly StackPanel _stepList = new() { Margin = new Thickness(0, 18, 0, 0) };
    readonly ContentControl _content = new();
    readonly Button _back = Btn(L.T("< Back", "< Vissza")), _next = Btn(L.T("Next >", "Tovább >")), _cancel = Btn(L.T("Cancel", "Mégse"));
    int _page;
    bool _busy, _accepted, _launch = true, _preview;
    Exception? _error;
    ProgressBar? _bar; TextBlock? _barText; TextBox? _logBox;

    public WizardWindow(Installer inst, bool uninstall)
    {
        _inst = inst; _uninstall = uninstall;
        Title = uninstall ? L.T($"Uninstall {Installer.Product}", $"{Installer.Product} eltávolítása") : $"{Installer.Product} {Installer.Version} Setup";
        Width = 720; Height = 500; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        try { Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!.Handle, Int32Rect.Empty, null); } catch { }

        if (uninstall)
        {
            _pages.Add((L.T("Confirm", "Megerősítés"), ConfirmPage));
            _pages.Add((L.T("Removing", "Eltávolítás"), ProgressPage));
            _pages.Add((L.T("Finished", "Kész"), FinishPage));
        }
        else
        {
            _pages.Add((L.T("Welcome", "Üdvözlés"), WelcomePage));
            _pages.Add((L.T("License", "Licenc"), LicensePage));
            _pages.Add((L.T("Options", "Beállítások"), OptionsPage));
            _pages.Add((L.T("Installing", "Telepítés"), ProgressPage));
            _pages.Add((L.T("Finished", "Kész"), FinishPage));
        }

        // layout
        var side = new StackPanel { Background = Side, Width = 200 };
        side.Children.Add(new TextBlock { Text = "iD14", Foreground = Brushes.White, FontSize = 30, FontWeight = FontWeights.Light, Margin = new Thickness(22, 26, 0, 0) });
        side.Children.Add(new TextBlock { Text = $"Open Driver {Installer.Version}", Foreground = Muted, Margin = new Thickness(24, 0, 0, 0) });
        side.Children.Add(_stepList);
        var sideDock = new DockPanel { Background = Side, Width = 200 };
        var note = new TextBlock
        {
            Text = L.T("Unofficial. Not made or supported by Audient.", "Nem hivatalos. Nem az Audient készítette és nem is támogatja."),
            Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 16, 18),
        };
        DockPanel.SetDock(note, Dock.Bottom);
        sideDock.Children.Add(note);
        sideDock.Children.Add(side);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 16, 14) };
        buttons.Children.Add(_back); buttons.Children.Add(_next); buttons.Children.Add(_cancel);
        _cancel.Margin = new Thickness(16, 0, 0, 0);
        var right = new DockPanel();
        var sep = new Border { Height = 1, Background = Hex("#e3e5e8") };
        DockPanel.SetDock(buttons, Dock.Bottom); DockPanel.SetDock(sep, Dock.Bottom);
        right.Children.Add(buttons); right.Children.Add(sep);
        _content.Margin = new Thickness(28, 24, 28, 8);
        right.Children.Add(_content);

        var root = new DockPanel();
        DockPanel.SetDock(sideDock, Dock.Left);
        root.Children.Add(sideDock); root.Children.Add(right);
        Content = root;

        _back.Click += (_, _) => Go(_page - 1);
        _next.Click += (_, _) => Next();
        _cancel.Click += (_, _) => Close();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        Go(0);
    }

    static Button Btn(string text) => new() { Content = text, MinWidth = 92, Height = 28, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 0, 10, 0) };

    void Go(int page)
    {
        _page = Math.Clamp(page, 0, _pages.Count - 1);
        _stepList.Children.Clear();
        for (int i = 0; i < _pages.Count; i++)
            _stepList.Children.Add(new TextBlock
            {
                Text = _pages[i].title, Margin = new Thickness(24, 5, 0, 5),
                Foreground = i == _page ? Brushes.White : Muted,
                FontWeight = i == _page ? FontWeights.SemiBold : FontWeights.Normal,
            });
        _content.Content = _pages[_page].build();
        string title = _pages[_page].title;
        bool last = _page == _pages.Count - 1, progress = title is "Installing" or "Telepítés" or "Removing" or "Eltávolítás";
        _back.Visibility = _page > 0 && !last && !progress ? Visibility.Visible : Visibility.Hidden;
        _cancel.Visibility = last ? Visibility.Collapsed : Visibility.Visible;
        _next.Content = last ? L.T("Finish", "Befejezés")
            : (!_uninstall && _page == 2) ? L.T("Install", "Telepítés")
            : (_uninstall && _page == 0) ? L.T("Uninstall", "Eltávolítás")
            : L.T("Next >", "Tovább >");
        _next.IsEnabled = !progress && (_uninstall || _page != 1 || _accepted);
        _cancel.IsEnabled = !progress;
        if (progress && !_preview) Run();
    }

    /// <summary>Renders every page to PNG files (for the README / checking the layout). Installs nothing.</summary>
    public void SaveScreenshots(string dir)
    {
        _preview = true; _accepted = true;
        Directory.CreateDirectory(dir);
        for (int i = 0; i < _pages.Count; i++)
        {
            Go(i);
            if (_logBox != null) { _bar!.Value = 62; _barText!.Text = L.T("Installing the driver", "Illesztőprogram telepítése"); _logBox.Text = string.Join(Environment.NewLine, "- Stopping running components", "- Copying program files", "512 files", "- Signing the driver package for this PC", "- Installing the driver"); }
            UpdateLayout();
            var root = (FrameworkElement)Content;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth * 2, (int)root.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bmp.Render(bg); bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(dir, $"{(_uninstall ? "uninstall" : "setup")}-{i + 1}.png"));
            enc.Save(f);
        }
    }

    void Next()
    {
        if (_page == _pages.Count - 1)
        {
            if (!_uninstall && _error == null && _launch) _inst.LaunchPanel();
            Close();
            return;
        }
        if (!_uninstall && _page == 2 && !ValidateDir()) return;
        Go(_page + 1);
    }

    bool ValidateDir()
    {
        try
        {
            _inst.Dir = Path.GetFullPath(_inst.Dir.Trim());
            if (!Path.IsPathRooted(_inst.Dir)) throw new ArgumentException();
            return true;
        }
        catch
        {
            MessageBox.Show(this, L.T("Please choose a valid installation folder.", "Adj meg érvényes telepítési mappát."), Title);
            return false;
        }
    }

    async void Run()
    {
        _busy = true;
        _inst.Progress += OnProgress;
        _inst.Log += OnLog;
        try { await Task.Run(() => { if (_uninstall) _inst.Uninstall(); else _inst.Install(); }); }
        catch (Exception e) { _error = e; OnLog("FAILED: " + e.Message); }
        finally
        {
            _inst.Progress -= OnProgress; _inst.Log -= OnLog;
            _busy = false;
        }
        Go(_page + 1);
    }

    void OnProgress(double at, string what) => Dispatcher.BeginInvoke(() =>
    {
        if (_bar != null) _bar.Value = at * 100;
        if (_barText != null) _barText.Text = what;
    });

    void OnLog(string line) => Dispatcher.BeginInvoke(() => { _logBox?.AppendText(line + Environment.NewLine); _logBox?.ScrollToEnd(); });

    // ------------------------------------------------------------------ pages
    static TextBlock H(string s) => new() { Text = s, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) };
    static TextBlock P(string s, Brush? color = null) => new() { Text = s, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Foreground = color ?? Brushes.Black };

    UIElement WelcomePage()
    {
        var s = new StackPanel();
        s.Children.Add(H(L.T("Welcome", "Üdvözöl a telepítő")));
        s.Children.Add(P(L.T(
            "This installs an open driver for the Audient iD14 (first generation, MkI) on this computer:",
            "Ez a telepítő egy nyílt illesztőprogramot tesz fel az Audient iD14 (első generációs, MkI) hangkártyához:")));
        foreach (var line in new[]
        {
            L.T("• a driver package that binds Microsoft's WinUSB to the card (no custom kernel code)", "• illesztőcsomag, ami a Microsoft saját WinUSB illesztőjét rendeli a kártyához (nincs saját kernelkód)"),
            L.T("• a background service: mixer control, metering, and Windows sound to the card", "• háttérszolgáltatás: keverővezérlés, szintmérés és a Windows hangja a kártyára"),
            L.T("• the iD14 mixer panel, modelled on the original iD app", "• az iD14 keverőpanel, az eredeti iD alkalmazás mintájára"),
        }) s.Children.Add(P(line));
        s.Children.Add(P(L.T(
            "For this card, Windows' built-in USB audio driver is replaced. Use it only with the iD14 MkI (USB ID 2708:0002).",
            "A kártyánál a Windows beépített USB-hang illesztője helyett ez fog futni. Csak iD14 MkI-hez használd (USB-azonosító 2708:0002)."), Warn));
        s.Children.Add(P(L.T("Close the Audient iD app if it is running, then click Next.", "Ha fut az Audient iD alkalmazás, zárd be, majd kattints a Tovább gombra."), Muted));
        return s;
    }

    UIElement LicensePage()
    {
        var d = new DockPanel();
        var h = H(L.T("License", "Licencszerződés"));
        DockPanel.SetDock(h, Dock.Top);
        var cb = new CheckBox { Content = L.T("I accept the license", "Elfogadom a licencet"), IsChecked = _accepted, Margin = new Thickness(0, 10, 0, 0) };
        cb.Checked += (_, _) => { _accepted = true; _next.IsEnabled = true; };
        cb.Unchecked += (_, _) => { _accepted = false; _next.IsEnabled = false; };
        DockPanel.SetDock(cb, Dock.Bottom);
        string text;
        using (var st = typeof(WizardWindow).Assembly.GetManifestResourceStream("LICENSE.txt"))
            text = st == null ? "MIT License" : new StreamReader(st).ReadToEnd();
        var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        d.Children.Add(h); d.Children.Add(cb); d.Children.Add(box);
        return d;
    }

    UIElement OptionsPage()
    {
        var s = new StackPanel();
        s.Children.Add(H(L.T("Options", "Beállítások")));
        s.Children.Add(P(L.T("Install to:", "Telepítés helye:")));
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var browse = Btn(L.T("Browse...", "Tallózás..."));
        DockPanel.SetDock(browse, Dock.Right);
        var dir = new TextBox { Text = _inst.Dir, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
        dir.TextChanged += (_, _) => _inst.Dir = dir.Text;
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = Directory.Exists(dir.Text) ? dir.Text : Installer.DefaultDir };
            if (dlg.ShowDialog(this) == true) dir.Text = Path.Combine(dlg.FolderName, Installer.Product);
        };
        row.Children.Add(browse); row.Children.Add(dir);
        s.Children.Add(row);

        var auto = new CheckBox { Content = L.T("Start the mixer in the notification area when I sign in", "A keverő induljon el bejelentkezéskor (a tálca értesítési területén)"), IsChecked = _inst.Autostart, Margin = new Thickness(0, 0, 0, 8) };
        auto.Checked += (_, _) => _inst.Autostart = true; auto.Unchecked += (_, _) => _inst.Autostart = false;
        var desk = new CheckBox { Content = L.T("Desktop shortcut", "Asztali parancsikon"), IsChecked = _inst.DesktopShortcut, Margin = new Thickness(0, 0, 0, 18) };
        desk.Checked += (_, _) => _inst.DesktopShortcut = true; desk.Unchecked += (_, _) => _inst.DesktopShortcut = false;
        s.Children.Add(auto); s.Children.Add(desk);

        s.Children.Add(new TextBlock { Text = L.T("Windows sound", "Windows hang"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        if (Installer.VirtualCablePresent())
            s.Children.Add(P(L.T("✓ VB-Audio Virtual Cable found: Windows sound will play through the iD14.",
                                 "✓ A VB-Audio Virtual Cable telepítve van: a Windows hangja az iD14-en fog szólni."), Good));
        else
        {
            var t = P(L.T("VB-Audio Virtual Cable is not installed. The mixer works without it, but to hear Windows sound through the iD14, install it (free); the service picks it up by itself within a few seconds. ",
                          "A VB-Audio Virtual Cable nincs telepítve. A keverő enélkül is működik, de ahhoz, hogy a Windows hangja az iD14-en szóljon, telepítsd (ingyenes); a szolgáltatás pár másodpercen belül magától megtalálja. "), Warn);
            var link = new Hyperlink(new Run(L.T("Open the download page", "Letöltési oldal megnyitása")));
            link.Click += (_, _) => Shell.OpenAsUser("https://vb-audio.com/Cable/");
            t.Inlines.Add(link);
            s.Children.Add(t);
        }
        return s;
    }

    UIElement ConfirmPage()
    {
        var s = new StackPanel();
        s.Children.Add(H(L.T("Remove iD14 Open Driver?", "Eltávolítod az iD14 Open Drivert?")));
        s.Children.Add(P(L.T("This removes the mixer, the background service, the driver package and its certificate. Your mixer settings and presets stay.",
                             "Ez eltávolítja a keverőt, a háttérszolgáltatást, az illesztőcsomagot és a tanúsítványát. A keverő beállításai és a presetek megmaradnak.")));
        s.Children.Add(P(L.T("Unplug the iD14 first. Without this driver Windows falls back to its built-in USB audio driver, which does not work reliably with this card.",
                             "Előtte húzd ki az iD14-et. Ezen illesztő nélkül a Windows a beépített USB-hang illesztőjét használja, ami ezzel a kártyával nem működik megbízhatóan."), Warn));
        return s;
    }

    UIElement ProgressPage()
    {
        var s = new DockPanel();
        var h = H(_uninstall ? L.T("Removing...", "Eltávolítás...") : L.T("Installing...", "Telepítés..."));
        DockPanel.SetDock(h, Dock.Top);
        _barText = new TextBlock { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(_barText, Dock.Top);
        _bar = new ProgressBar { Height = 18, Maximum = 100, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(_bar, Dock.Top);
        _logBox = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        s.Children.Add(h); s.Children.Add(_barText); s.Children.Add(_bar); s.Children.Add(_logBox);
        return s;
    }

    UIElement FinishPage()
    {
        var s = new StackPanel();
        if (_error != null)
        {
            s.Children.Add(H(L.T("Something went wrong", "Hiba történt")));
            s.Children.Add(P(_error.Message, Warn));
            s.Children.Add(P(L.T($"The full log is in {Program.LogPath}", $"A teljes napló itt található: {Program.LogPath}"), Muted));
            return s;
        }
        if (_uninstall)
        {
            s.Children.Add(H(L.T("Removed", "Eltávolítva")));
            s.Children.Add(P(L.T("iD14 Open Driver has been removed from this computer.", "Az iD14 Open Driver el lett távolítva erről a gépről.")));
            return s;
        }
        s.Children.Add(H(L.T("Installed", "Kész a telepítés")));
        s.Children.Add(P(L.T("If the iD14 is plugged in, unplug it and plug it back in once.", "Ha az iD14 be van dugva, húzd ki és dugd vissza egyszer.")));
        if (Installer.VirtualCablePresent())
        {
            var t = P(L.T("For Windows sound, choose \"CABLE Input (VB-Audio Virtual Cable)\" as the output device. ",
                          "A Windows hangjához válaszd ki kimeneti eszköznek a „CABLE Input (VB-Audio Virtual Cable)” eszközt. "));
            var link = new Hyperlink(new Run(L.T("Open Sound settings", "Hangbeállítások megnyitása")));
            link.Click += (_, _) => Shell.OpenAsUser("ms-settings:sound");
            t.Inlines.Add(link);
            s.Children.Add(t);
        }
        var launch = new CheckBox { Content = L.T("Open the iD14 mixer now", "Az iD14 keverő megnyitása most"), IsChecked = _launch, Margin = new Thickness(0, 10, 0, 0) };
        launch.Checked += (_, _) => _launch = true; launch.Unchecked += (_, _) => _launch = false;
        s.Children.Add(launch);
        return s;
    }
}
