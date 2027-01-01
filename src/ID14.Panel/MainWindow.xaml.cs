using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ID14.Core;

namespace ID14.Panel;

/// <summary>
/// The iD14 mixer window, laid out like Audient's iD mixer (manual v1.1): input strips colour-coded by
/// type (analogue blue, digital green, DAW purple) with tape label, cue send, polarity / +10 dB / link,
/// pan, fader, solo and cut; a master section with cue master, monitor level, outputs, dim / mono /
/// polarity / talkback; and a system panel with clock, digital input, talkback assign, mono mode,
/// routing and presets. Controls whose device function the connected firmware lacks are disabled.
/// </summary>
public partial class MainWindow : Window
{
    readonly PipeClient _pipe = new();
    MixerState _state = new();
    bool _haveState, _serviceUp, _deviceUp;
    string _deviceStatus = "";
    HashSet<string> _caps = new();
    DeviceInfo _info = new();
    readonly List<Action> _refresh = new();          // master section, header, system panel
    readonly List<Action> _stripRefresh = new();     // rebuilt with the strips
    readonly List<(FrameworkElement e, string cap)> _gates = new();
    readonly List<(Fader f, int a, int? b)> _meterFaders = new();
    string _layoutSig = "";

    StackPanel _strips = null!;
    ScrollViewer _stripScroll = null!;
    FrameworkElement _systemPanel = null!;
    TextBlock _infoText = null!, _statusText = null!, _deviceText = null!;
    Ellipse _statusDot = null!;
    Toggle _vAna = null!, _vOpt = null!, _vDaw = null!, _vSys = null!;
    TextBox _presetName = null!;
    StackPanel _presetList = null!;
    string? _selectedPreset;
    const string DefaultInfo = "Hover a control to see its value  ·  Alt+click resets  ·  Ctrl+click SOLO = exclusive  ·  Ctrl+1/2/3 views, Ctrl+4 system";

    public MainWindow()
    {
        InitializeComponent();
        BuildShell();
        RebuildStrips();
        Hover.Show += t => _infoText.Text = string.IsNullOrEmpty(t) ? DefaultInfo : t;
        _pipe.StateReceived += m => Dispatcher.BeginInvoke(() => OnState(m));
        _pipe.MetersReceived += m => Dispatcher.BeginInvoke(() => ShowMeters(m));
        _pipe.ServiceConnection += up => Dispatcher.BeginInvoke(() => { _serviceUp = up; if (!up) _deviceUp = false; UpdateStatus(); });
        PreviewKeyDown += OnKey;
        Closed += (_, _) => _pipe.Dispose();
        _pipe.Start();
    }

    // ------------------------------------------------------------------ state flow

    void OnState(PipeMessage m)
    {
        if (m.State == null) return;
        _state = m.State; _haveState = true;
        _deviceUp = m.Connected; _deviceStatus = m.Status ?? "";
        _caps = new HashSet<string>(m.Caps ?? Array.Empty<string>());
        _info = m.Info ?? new DeviceInfo();
        if (LayoutSig() != _layoutSig) RebuildStrips();
        RefreshAll();
        UpdateStatus();
    }

    string LayoutSig() => string.Join("|", string.Join(",", _state.Linked.OrderBy(x => x)),
        _state.View.Analogue, _state.View.Optical, _state.View.Daw, _state.Monitor.TalkbackInput,
        string.Join(",", _caps.OrderBy(x => x)));

    /// <summary>Sends the whole state; the service writes only what changed to the card.</summary>
    void Changed() { if (_haveState) _pipe.Send(_state); }

    void RefreshAll()
    {
        foreach (var r in _stripRefresh) r();
        foreach (var r in _refresh) r();
        foreach (var (e, cap) in _gates) Gate(e, cap);
    }

    public int CurrentRate => _info.SampleRate ?? _state.System.SampleRate;
    public void SetSampleRate(int hz)
    {
        if (!_haveState || !_caps.Contains(Cap.SampleRate)) return;
        _state.System.SampleRate = hz; Changed(); RefreshAll();
    }

    void Gate(FrameworkElement e, string cap)
    {
        bool ok = _caps.Contains(cap);
        e.IsEnabled = ok;
        ToolTipService.SetShowOnDisabled(e, true);
        if (!ok) e.ToolTip = Cap.WhyMissing(cap);
        else if (e.ToolTip is string t && t == Cap.WhyMissing(cap)) e.ToolTip = null;
    }
    T Gated<T>(T e, string cap) where T : FrameworkElement { _gates.Add((e, cap)); Gate(e, cap); return e; }

    // ------------------------------------------------------------------ helpers

    static TextBlock Label(string t, double size = 10, Brush? fg = null, FontWeight? w = null, HorizontalAlignment h = HorizontalAlignment.Center) => new()
    {
        Text = t, FontSize = size, Foreground = fg ?? Theme.Dim, FontWeight = w ?? FontWeights.SemiBold,
        HorizontalAlignment = h, Margin = new Thickness(0, 1, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis
    };

    static Border Card(string title, UIElement content, double width = 300)
    {
        var sp = new StackPanel();
        sp.Children.Add(Label(title, 11, Theme.Text, FontWeights.Bold, HorizontalAlignment.Left));
        sp.Children.Add(new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(0, 4, 0, 8) });
        sp.Children.Add(content);
        return new Border
        {
            Child = sp, Width = width, Background = Theme.Strip, BorderBrush = Theme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(6)
        };
    }

    static Button FlatButton(string text, double width = 90)
    {
        var b = new Button
        {
            Content = text, Width = width, Height = 24, Margin = new Thickness(2), FontSize = 10, FontWeight = FontWeights.Bold,
            Foreground = Theme.Text, Background = Theme.Hex("#1d1e21"), BorderBrush = Theme.Line, Cursor = Cursors.Hand,
        };
        b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
            "<Border x:Name='b' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='1' CornerRadius='3'>" +
            "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#33363c'/></Trigger>" +
            "<Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.5'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");
        return b;
    }

    static Brush TypeColor(int input) => MixerState.IsAnalogue(input) ? Theme.Analogue : MixerState.IsOptical(input) ? Theme.Digital : Theme.Daw;

    // ------------------------------------------------------------------ shell

    void BuildShell()
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition());
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.ColumnDefinitions.Add(new ColumnDefinition());
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // header
        var head = new DockPanel { Background = Theme.Hex("#121315"), Height = 50, LastChildFill = false };
        var logo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 18, 0) };
        logo.Children.Add(new TextBlock { Text = "iD14", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Theme.Text, VerticalAlignment = VerticalAlignment.Center });
        _deviceText = new TextBlock { FontSize = 10, Foreground = Theme.Dim, Margin = new Thickness(10, 6, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        logo.Children.Add(_deviceText);
        head.Children.Add(logo);

        var views = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _vAna = new Toggle("MIC / LINE", Theme.Analogue, 86, 24) { ToolTip = "Show the analogue inputs (Ctrl+1)" };
        _vOpt = new Toggle("OPTICAL", Theme.Digital, 76, 24) { ToolTip = "Show the optical (digital) inputs (Ctrl+2)" };
        _vDaw = new Toggle("DAW", Theme.Daw, 60, 24) { ToolTip = "Show the DAW playback channels (Ctrl+3)" };
        _vSys = new Toggle("SYSTEM", Theme.Accent, 72, 24) { ToolTip = "Clock, digital input, talkback, routing and presets (Ctrl+4)", Margin = new Thickness(14, 2, 2, 2) };
        _vAna.Changed += on => { _state.View.Analogue = on; Changed(); RebuildStrips(); };
        _vOpt.Changed += on => { _state.View.Optical = on; Changed(); RebuildStrips(); };
        _vDaw.Changed += on => { _state.View.Daw = on; Changed(); RebuildStrips(); };
        _vSys.Changed += ShowSystem;
        foreach (var v in new[] { _vAna, _vOpt, _vDaw, _vSys }) views.Children.Add(v);
        head.Children.Add(views);
        _refresh.Add(() => { _vAna.IsOn = _state.View.Analogue; _vOpt.IsOn = _state.View.Optical; _vDaw.IsOn = _state.View.Daw; });

        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        _statusDot = new Ellipse { Width = 9, Height = 9, Fill = Theme.Mute, Margin = new Thickness(0, 0, 7, 0) };
        _statusText = new TextBlock { Foreground = Theme.Dim, FontSize = 12, Text = "connecting to the iD14 service..." };
        status.Children.Add(_statusDot); status.Children.Add(_statusText);
        DockPanel.SetDock(status, Dock.Right);
        head.Children.Add(status);
        Grid.SetColumnSpan(head, 2);
        Root.Children.Add(head);

        // strips (and the system panel over them)
        _strips = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        _stripScroll = new ScrollViewer { Content = _strips, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(_stripScroll, 1);
        Root.Children.Add(_stripScroll);
        _systemPanel = BuildSystemPanel();
        _systemPanel.Visibility = Visibility.Collapsed;
        Grid.SetRow(_systemPanel, 1);
        Root.Children.Add(_systemPanel);

        var master = BuildMaster();
        Grid.SetRow(master, 1); Grid.SetColumn(master, 1);
        Root.Children.Add(master);

        // parameter info line
        _infoText = new TextBlock { Text = DefaultInfo, Foreground = Theme.Dim, FontSize = 11, Margin = new Thickness(14, 5, 14, 6) };
        var info = new Border { Background = Theme.Hex("#121315"), Child = _infoText };
        Grid.SetRow(info, 2); Grid.SetColumnSpan(info, 2);
        Root.Children.Add(info);
    }

    void ShowSystem(bool on)
    {
        _vSys.IsOn = on;
        _systemPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _stripScroll.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) RefreshPresets();
    }

    void UpdateStatus()
    {
        (_statusDot.Fill, _statusText.Text) = !_serviceUp
            ? (Theme.Mute, "iD14 service not running")
            : _deviceUp ? (Theme.Green, "iD14 connected") : (Theme.Solo, string.IsNullOrEmpty(_deviceStatus) ? "waiting for iD14" : _deviceStatus);
        var parts = new List<string>();
        if (_deviceUp && _info.Firmware != null) parts.Add($"firmware {_info.Firmware}");
        if (_deviceUp && _info.SampleRate is int r) parts.Add($"{r / 1000.0:0.#} kHz");
        if (_deviceUp) parts.Add(_state.System.Clock == ClockSource.Internal ? "internal clock" : "optical clock");
        _deviceText.Text = string.Join("  ·  ", parts);
    }

    // ------------------------------------------------------------------ strips

    void RebuildStrips()
    {
        _stripRefresh.Clear();
        _meterFaders.Clear();
        _strips.Children.Clear();
        _layoutSig = LayoutSig();
        var order = new List<int>();
        if (_state.View.Analogue) order.AddRange(new[] { 4, 5 });
        if (_state.View.Optical) order.AddRange(Enumerable.Range(6, 8));
        if (_state.View.Daw) order.AddRange(new[] { 0, 1, 2, 3 });
        foreach (int i in order)
        {
            int? pair = _state.PairOf(i);
            if (pair is int p && p != i) continue; // right half of a linked pair
            _strips.Children.Add(BuildStrip(i, pair != null));
        }
        if (order.Count == 0)
            _strips.Children.Add(new TextBlock { Text = "All channel views are off - turn on MIC / LINE, OPTICAL or DAW above.", Foreground = Theme.Dim, Margin = new Thickness(20), FontSize = 12 });
        foreach (var r in _stripRefresh) r();
    }

    string NameOf(int i) => string.IsNullOrWhiteSpace(_state.Inputs[i].Name) ? $"CH {i}" : _state.Inputs[i].Name;
    string StripName(int input, bool stereo) => stereo ? $"{NameOf(input)} / {NameOf(input + 1)}" : NameOf(input);

    FrameworkElement BuildStrip(int input, bool stereo)
    {
        bool physical = MixerState.IsPhysical(input), analogue = MixerState.IsAnalogue(input);
        bool talkback = _state.IsTalkback(input);
        int[] sides = stereo ? new[] { input, input + 1 } : new[] { input };
        InputChannel Ctl() => _state.Owner(input);
        bool meters = _caps.Contains(Cap.Meters);

        var box = new Border
        {
            Background = stereo ? Theme.StripAlt : Theme.Strip, CornerRadius = new CornerRadius(4), Margin = new Thickness(3, 0, 3, 0),
            Padding = new Thickness(6, 0, 6, 6), Width = stereo ? 148 : 84, BorderBrush = Theme.Line, BorderThickness = new Thickness(1)
        };
        var col = new StackPanel();
        box.Child = col;
        col.Children.Add(new Border { Height = 4, Background = TypeColor(input), Margin = new Thickness(-6, 0, -6, 4), CornerRadius = new CornerRadius(3, 3, 0, 0) });

        // tape labels
        var tapes = new UniformGrid { Columns = sides.Length };
        foreach (int s in sides)
        {
            var tape = new TapeLabel { Margin = new Thickness(1, 2, 1, 4) };
            tape.Renamed += n => { _state.Inputs[s].Name = MixerState.Clip(n); Changed(); };
            _stripRefresh.Add(() => tape.Text = NameOf(s));
            tapes.Children.Add(tape);
        }
        col.Children.Add(tapes);

        // cue send: level (combined) and pan (per side)
        col.Children.Add(Label("CUE", 9, Theme.Link));
        var cueRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 40 };
        var cueLevel = new Knob(34) { Min = -96, Max = 0, Default = 0, Bipolar = false, Tapered = true, Arc = Theme.Link, Margin = new Thickness(1, 0, 1, 0), IsEnabled = !(talkback && input == Protocol.ExternalTalkback) };
        cueLevel.Changed += v => { Ctl().Cue.FaderDb = Math.Round(v, 1); Changed(); };
        Hover.Attach(cueLevel, () => $"{StripName(input, stereo)}  ·  cue send {Taper.Label(Ctl().Cue.FaderDb)} dB");
        cueRow.Children.Add(cueLevel);
        foreach (int s in sides)
        {
            var cp = new Knob(26) { Min = -1, Max = 1, Default = stereo ? (s == input ? -1 : 1) : 0, Arc = Theme.Link, Margin = new Thickness(1, 4, 1, 4), IsEnabled = !(talkback && input == Protocol.ExternalTalkback) };
            cp.Changed += v => { _state.Inputs[s].Cue.Pan = Math.Round(v, 2); Changed(); };
            Hover.Attach(cp, () => $"{NameOf(s)}  ·  cue pan {Taper.Pan(_state.Inputs[s].Cue.Pan)}");
            _stripRefresh.Add(() => { if (!cp.Dragging) cp.Value = _state.Inputs[s].Cue.Pan; });
            cueRow.Children.Add(cp);
        }
        _stripRefresh.Add(() => { if (!cueLevel.Dragging) cueLevel.Value = Ctl().Cue.FaderDb; });
        col.Children.Add(cueRow);

        // polarity, +10 dB boost, link: fixed rows so all strips line up
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 24, Margin = new Thickness(0, 4, 0, 0) };
        if (physical)
        {
            var phase = new Toggle("Ø", Theme.Link, 26) { ToolTip = "Polarity invert" };
            phase.Changed += on => { Ctl().Phase = on; Changed(); };
            _stripRefresh.Add(() => phase.IsOn = Ctl().Phase);
            Gate(phase, $"phase{MixerState.PhysicalChannel(input)}");
            if (phase.IsEnabled) phase.ToolTip = "Polarity invert";
            row1.Children.Add(phase);
        }
        if (analogue)
        {
            var boost = new Toggle("+10", Theme.Accent, 32) { ToolTip = "+10 dB gain boost for low-level sources" };
            boost.Changed += on => { Ctl().Boost = on; Changed(); };
            _stripRefresh.Add(() => boost.IsOn = Ctl().Boost);
            Gate(boost, Cap.Boost);
            if (boost.IsEnabled) boost.ToolTip = "+10 dB gain boost for low-level sources";
            row1.Children.Add(boost);
        }
        col.Children.Add(row1);
        var row2 = new Border { Height = 24 };
        if (input % 2 == 0)
        {
            var link = new Toggle("LINK", Theme.Link, 44) { IsOn = stereo, ToolTip = "Stereo link with the next channel: one level, one cut and solo, separate pans" };
            link.Changed += on => { SetLinked(input, on); };
            row2.Child = link;
        }
        col.Children.Add(row2);

        // main mix pan (per side)
        col.Children.Add(Label("PAN", 9));
        var panRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 38 };
        foreach (int s in sides)
        {
            var pan = new Knob(34) { Min = -1, Max = 1, Default = stereo ? (s == input ? -1 : 1) : 0, Margin = new Thickness(2, 0, 2, 0), IsEnabled = !talkback };
            pan.Changed += v => { _state.Inputs[s].Main.Pan = Math.Round(v, 2); Changed(); };
            Hover.Attach(pan, () => $"{NameOf(s)}  ·  pan {Taper.Pan(_state.Inputs[s].Main.Pan)}");
            _stripRefresh.Add(() => { if (!pan.Dragging) pan.Value = _state.Inputs[s].Main.Pan; });
            panRow.Children.Add(pan);
        }
        col.Children.Add(panRow);

        if (talkback)
        {
            // a talkback channel never feeds the main mix (no feedback path); it speaks to the cue while TALK is held on
            var tb = new StackPanel { Height = 300, Margin = new Thickness(0, 8, 0, 0) };
            tb.Children.Add(Label("TALKBACK", 11, Theme.Green, FontWeights.Bold));
            tb.Children.Add(Label("source", 9));
            var talk = new Toggle("TALK", Theme.Green, 58, 58) { Margin = new Thickness(0, 30, 0, 0), ToolTip = "Talk to the cue mix (and the DAW input)" };
            talk.Changed += on => { _state.Monitor.Talkback = on; Changed(); RefreshAll(); };
            _stripRefresh.Add(() => talk.IsOn = _state.Monitor.Talkback);
            tb.Children.Add(talk);
            tb.Children.Add(new TextBlock { Text = "Feeds the cue only - its main mix send is off.", TextWrapping = TextWrapping.Wrap, Foreground = Theme.Dim, FontSize = 9, Margin = new Thickness(0, 16, 0, 0), TextAlignment = TextAlignment.Center });
            col.Children.Add(tb);
            return box;
        }

        // main fader + meter
        var fader = new Fader { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), Height = 236, ShowMeter = meters };
        var dbl = Label("", 11, Theme.Text, FontWeights.Bold);
        fader.Changed += db => { Ctl().Main.FaderDb = Math.Round(db, 1); dbl.Text = Taper.Label(db); Changed(); };
        fader.PeakClearRequested += () => { foreach (var (f, _, _) in _meterFaders) f.ClearPeak(); };
        Hover.Attach(fader, () => $"{StripName(input, stereo)}  ·  main mix {Taper.Label(Ctl().Main.FaderDb)} dB");
        col.Children.Add(fader);
        col.Children.Add(dbl);
        _meterFaders.Add((fader, input, stereo ? input + 1 : null));

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var solo = new Toggle("SOLO", Theme.Solo, 34) { ToolTip = "Solo (Ctrl+click: exclusive, or clear all solos)" };
        var cut = new Toggle("CUT", Theme.Mute, 34) { ToolTip = "Cut this channel from the main mix" };
        solo.Intercept = mods =>
        {
            if (!mods.HasFlag(ModifierKeys.Control)) return false;
            bool wasOn = Ctl().Main.Solo;
            foreach (var c in _state.Inputs) c.Main.Solo = false;
            if (!wasOn) Ctl().Main.Solo = true;
            Changed(); RefreshAll(); return true;
        };
        solo.Changed += on => { Ctl().Main.Solo = on; Changed(); };
        cut.Changed += on => { Ctl().Main.Mute = on; Changed(); };
        btns.Children.Add(solo); btns.Children.Add(cut);
        col.Children.Add(btns);

        _stripRefresh.Add(() =>
        {
            var c = Ctl();
            if (!fader.Dragging) { fader.Db = c.Main.FaderDb; dbl.Text = Taper.Label(c.Main.FaderDb); }
            solo.IsOn = c.Main.Solo; cut.IsOn = c.Main.Mute;
        });
        return box;
    }

    void SetLinked(int left, bool on)
    {
        var a = _state.Inputs[left]; var b = _state.Inputs[left + 1];
        if (on)
        {
            _state.Linked.Add(left);
            // stereo: hard left / hard right, the pair follows the left channel's level
            a.Main.Pan = a.Cue.Pan = -1; b.Main.Pan = b.Cue.Pan = 1;
        }
        else
        {
            _state.Linked.Remove(left);
            // the right channel keeps sounding the same on its own
            foreach (var (x, y) in new[] { (a.Main, b.Main), (a.Cue, b.Cue) }) { y.FaderDb = x.FaderDb; y.Mute = x.Mute; y.Solo = x.Solo; }
            b.Phase = a.Phase; b.Boost = a.Boost;
        }
        Changed(); RebuildStrips(); RefreshAll();
    }

    // ------------------------------------------------------------------ master section

    FrameworkElement BuildMaster()
    {
        var box = new Border { Background = Theme.Panel, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 8, 8, 8), Padding = new Thickness(10, 8, 12, 10), BorderBrush = Theme.Line, BorderThickness = new Thickness(1) };
        var grid = new StackPanel { Orientation = Orientation.Horizontal };
        box.Child = grid;

        // cue master
        var cue = new StackPanel { Width = 70, Margin = new Thickness(0, 0, 10, 0) };
        cue.Children.Add(new Border { Height = 4, Background = Theme.Link, Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(2) });
        cue.Children.Add(Label("CUE", 12, Theme.Text, FontWeights.Bold));
        cue.Children.Add(Label("MASTER", 9));
        var cueFader = new Fader { ShowMeter = false, MaxDb = 0, Width = 44, Height = 330, HorizontalAlignment = HorizontalAlignment.Center };
        var cueDb = Label("", 11, Theme.Text, FontWeights.Bold);
        cueFader.Changed += db => { _state.CueMasterDb = Math.Round(db, 1); cueDb.Text = Taper.Label(db); Changed(); };
        Hover.Attach(cueFader, () => $"Cue master {Taper.Label(_state.CueMasterDb)} dB");
        cue.Children.Add(cueFader); cue.Children.Add(cueDb);
        var cueSolo = Gated(new Toggle("SOLO", Theme.Solo, 50) { HorizontalAlignment = HorizontalAlignment.Center, ToolTip = "Audition the cue mix on the speakers" }, Cap.Routing);
        cueSolo.Changed += on => { _state.CueSolo = on; Changed(); };
        cue.Children.Add(cueSolo);
        _refresh.Add(() => { if (!cueFader.Dragging) { cueFader.Db = _state.CueMasterDb; cueDb.Text = Taper.Label(_state.CueMasterDb); } cueSolo.IsOn = _state.CueSolo; });
        grid.Children.Add(cue);

        // monitor
        var mon = new StackPanel { Width = 200 };
        mon.Children.Add(new Border { Height = 4, Background = Theme.Accent, Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(2) });
        mon.Children.Add(Label("MONITOR", 12, Theme.Text, FontWeights.Bold));
        var vol = new Knob(118) { Min = -96, Max = 0, Default = -20, Bipolar = false, Tapered = true, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        var volLabel = Label("", 15, Theme.Text, FontWeights.Bold);
        vol.Changed += v => { _state.Monitor.SpeakerDb = Math.Round(v, 1); volLabel.Text = Taper.Label(v) + " dB"; Changed(); };
        Hover.Attach(vol, () => $"Speaker level {Taper.Label(_state.Monitor.SpeakerDb)} dB  (the card's encoder moves it too)");
        mon.Children.Add(vol); mon.Children.Add(volLabel);

        // outputs: speaker and headphone icons mute their output; the phones level has its own knob
        var outs = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        outs.ColumnDefinitions.Add(new ColumnDefinition()); outs.ColumnDefinitions.Add(new ColumnDefinition());
        var spk = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var spkIcon = new OutputIcon(false) { ToolTip = "Mute the speakers" };
        spkIcon.MuteChanged += m => { _state.Monitor.SpeakerMute = m; Changed(); };
        spk.Children.Add(spkIcon); spk.Children.Add(Label("SPEAKERS", 9));
        var ph = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var phRow = new StackPanel { Orientation = Orientation.Horizontal };
        var phIcon = Gated(new OutputIcon(true), Cap.Phones);
        phIcon.MuteChanged += m => { _state.Monitor.PhonesMute = m; Changed(); };
        var phKnob = Gated(new Knob(30) { Min = -96, Max = 0, Default = -20, Bipolar = false, Tapered = true, Margin = new Thickness(4, 0, 0, 0) }, Cap.Phones);
        phKnob.Changed += v => { _state.Monitor.PhonesDb = Math.Round(v, 1); Changed(); };
        Hover.Attach(phKnob, () => $"Headphone level {Taper.Label(_state.Monitor.PhonesDb)} dB");
        phRow.Children.Add(phIcon); phRow.Children.Add(phKnob);
        ph.Children.Add(phRow); ph.Children.Add(Label("PHONES", 9));
        Grid.SetColumn(ph, 1);
        outs.Children.Add(spk); outs.Children.Add(ph);
        mon.Children.Add(outs);

        var sw = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var dim = new Toggle("DIM", Theme.Solo, 60, 24) { ToolTip = "Dim the speakers by the dim level (System panel)" };
        var mono = new Toggle("MONO", Theme.Link, 60, 24) { ToolTip = "Sum the monitor to mono" };
        var pol = new Toggle("MONO Ø", Theme.Link, 60, 24) { ToolTip = "Mono + polarity: hear the stereo difference (L-R); turns mono on" };
        var talk = new Toggle("TALKBACK", Theme.Green, 186, 26);
        dim.Changed += on => { _state.Monitor.Dim = on; Changed(); };
        mono.Changed += on => { _state.Monitor.Mono = on; if (!on) _state.Monitor.Polarity = false; Changed(); RefreshAll(); };
        pol.Changed += on => { _state.Monitor.Polarity = on; if (on) _state.Monitor.Mono = true; Changed(); RefreshAll(); };
        talk.Changed += on => { _state.Monitor.Talkback = on; Changed(); RefreshAll(); };
        foreach (var t in new[] { dim, mono, pol, talk }) sw.Children.Add(t);
        mon.Children.Add(sw);

        // iD button function
        var idRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        idRow.Children.Add(new TextBlock { Text = "iD", FontSize = 16, FontWeight = FontWeights.Bold, Foreground = Theme.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var idBtn = Gated(FlatButton("", 140), Cap.IdButton);
        var idMenu = new ContextMenu();
        foreach (var (mode, text) in IdModes)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => { _state.Monitor.IdButton = mode; Changed(); RefreshAll(); };
            idMenu.Items.Add(mi);
        }
        idBtn.Click += (_, _) => { idMenu.PlacementTarget = idBtn; idMenu.IsOpen = true; };
        idRow.Children.Add(idBtn);
        mon.Children.Add(idRow);

        _refresh.Add(() =>
        {
            var m = _state.Monitor;
            if (!vol.Dragging) { vol.Value = m.SpeakerDb; volLabel.Text = Taper.Label(m.SpeakerDb) + " dB"; }
            if (!phKnob.Dragging) phKnob.Value = m.PhonesDb;
            spkIcon.Muted = m.SpeakerMute; phIcon.Muted = m.PhonesMute;
            dim.IsOn = m.Dim; mono.IsOn = m.Mono || m.Polarity; pol.IsOn = m.Polarity; talk.IsOn = m.Talkback;
            talk.IsEnabled = m.TalkbackInput is int;
            talk.Text = m.TalkbackInput is int ti ? $"TALKBACK  ({(ti == Protocol.ExternalTalkback ? "EXTERNAL" : NameOf(ti))})" : "TALKBACK";
            talk.ToolTip = m.TalkbackInput is int ? "Talk to the cue mix (and the DAW input)" : "Assign a talkback input in the System panel first";
            ToolTipService.SetShowOnDisabled(talk, true);
            idBtn.Content = "Button: " + IdModes.First(x => x.mode == m.IdButton).text;
        });
        grid.Children.Add(mon);
        return box;
    }

    static readonly (IdButtonMode mode, string text)[] IdModes =
    {
        (IdButtonMode.ScrollControl, "ScrollControl"), (IdButtonMode.Mono, "Mono"), (IdButtonMode.MonoPolarity, "Mono + Polarity"),
        (IdButtonMode.Dim, "Dim"), (IdButtonMode.Talkback, "Talkback"),
    };

    // ------------------------------------------------------------------ system panel

    FrameworkElement BuildSystemPanel()
    {
        var wrap = new WrapPanel { Margin = new Thickness(8) };
        var scroll = new ScrollViewer { Content = wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.Bg };

        // device / sample rate
        var dev = new StackPanel();
        var devInfo = new TextBlock { Foreground = Theme.Text, FontSize = 11, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        dev.Children.Add(devInfo);
        dev.Children.Add(Label("SAMPLE RATE", 9, h: HorizontalAlignment.Left));
        var rates = Gated(new Segments<int>(SystemSettings.Rates.Select(r => (r, $"{r / 1000.0:0.#}k")), Theme.Accent, 58), Cap.SampleRate);
        rates.Selected += r => SetSampleRate(r);
        dev.Children.Add(rates);
        dev.Children.Add(new TextBlock { Text = "Changing the rate briefly re-clocks the card. At 88.2 / 96 kHz ADAT carries 4 channels.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        _refresh.Add(() =>
        {
            devInfo.Text = _deviceUp
                ? $"{_info.Product ?? "Audient iD14"}\nFirmware {_info.Firmware ?? "?"}  ·  running at {(_info.SampleRate is int r ? $"{r / 1000.0:0.#} kHz" : "?")}"
                : (_serviceUp ? "No iD14 connected." : "The iD14 service is not running.");
            rates.Select(_state.System.SampleRate);
        });
        wrap.Children.Add(Card("DEVICE", dev));

        // clock
        var clock = new StackPanel();
        var clockSeg = Gated(new Segments<ClockSource>(new[] { (ClockSource.Internal, "INTERNAL"), (ClockSource.Optical, "OPTICAL") }, Theme.Accent, 90), Cap.Clock);
        clockSeg.Selected += c =>
        {
            if (c == ClockSource.Optical && MessageBox.Show(this, "Clock the iD14 from the optical input?\n\nThe device connected to the optical input must be the clock master and run at the same sample rate. Without a valid optical clock the iD14 will not play audio.",
                "iD14", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) { RefreshAll(); return; }
            _state.System.Clock = c; Changed(); RefreshAll();
        };
        clock.Children.Add(clockSeg);
        var lockRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 8, 0, 0) };
        var led = new Led(11);
        var lockText = new TextBlock { Foreground = Theme.Text, FontSize = 11, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        lockRow.Children.Add(led); lockRow.Children.Add(lockText);
        clock.Children.Add(lockRow);
        _refresh.Add(() =>
        {
            clockSeg.Select(_state.System.Clock);
            (led.Color, lockText.Text) = !_deviceUp ? (Theme.Faint, "no device")
                : _info.ClockValid == true ? (Theme.Green, "valid clock - locked")
                : _info.ClockValid == false ? (Theme.Mute, "no valid clock signal")
                : (Theme.Faint, "lock state not reported");
        });
        wrap.Children.Add(Card("CLOCK SOURCE", clock));

        // digital input format
        var opt = new StackPanel();
        var optSeg = Gated(new Segments<OpticalFormat>(new[] { (OpticalFormat.Adat, "ADAT 8-CH"), (OpticalFormat.Spdif, "S/PDIF 2-CH") }, Theme.Digital, 100), Cap.OpticalFormat);
        optSeg.Selected += f => { _state.System.Optical = f; Changed(); RefreshAll(); };
        opt.Children.Add(optSeg);
        opt.Children.Add(new TextBlock { Text = "ADAT: 8 channels at 44.1/48 kHz, 4 at 88.2/96 kHz (SMUX). S/PDIF: 2 channels at all rates.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        _refresh.Add(() => optSeg.Select(_state.System.Optical));
        wrap.Children.Add(Card("DIGITAL INPUT", opt));

        // what ordinary Windows apps record
        var rec = new StackPanel();
        var recSeg = new Segments<RecordMode>(new[] { (RecordMode.Stereo, "STEREO"), (RecordMode.Mono, "MONO MIX") }, Theme.Analogue, 100);
        recSeg.Selected += v => { _state.System.Record = v; Changed(); RefreshAll(); };
        rec.Children.Add(recSeg);
        rec.Children.Add(new TextBlock { Text = "Stereo: Mic 1 left, Mic 2 right. Mono mix: both mics on both sides, for apps that hear only the left channel. ASIO programs always get every input separately.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        _refresh.Add(() => recSeg.Select(_state.System.Record));
        wrap.Children.Add(Card("RECORDING INTO WINDOWS", rec));

        // talkback assign
        var tb = new StackPanel();
        var tbOptions = new List<(int value, string text)> { (-1, "NONE") };
        for (int i = 4; i < Protocol.MixerInputs; i++) tbOptions.Add((i, ""));
        tbOptions.Add((Protocol.ExternalTalkback, "EXTERNAL"));
        var tbSeg = new Segments<int>(tbOptions, Theme.Green, 60);
        var micBtn = FlatButton("", 250);
        void PickMic()
        {
            var menu = new ContextMenu { PlacementTarget = micBtn };
            foreach (var (id, name) in RecordingDevices())
            {
                var mi = new MenuItem { Header = name.Replace("_", "__"), IsChecked = id == _state.System.TalkbackMicId };
                mi.Click += (_, _) =>
                {
                    _state.System.TalkbackMicId = id; _state.System.TalkbackMicName = name;
                    _state.Monitor.TalkbackInput = Protocol.ExternalTalkback;
                    Changed(); RebuildStrips(); RefreshAll();
                };
                menu.Items.Add(mi);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No microphone found in Windows", IsEnabled = false });
            menu.IsOpen = true;
        }
        micBtn.Click += (_, _) => PickMic();
        tbSeg.Selected += v =>
        {
            // external needs a microphone first: picking one in the menu switches it on
            if (v == Protocol.ExternalTalkback && _state.System.TalkbackMicId == null) { RefreshAll(); PickMic(); return; }
            _state.Monitor.TalkbackInput = v < 0 ? null : v;
            if (v < 0) _state.Monitor.Talkback = false;
            Changed(); RebuildStrips(); RefreshAll();
        };
        tb.Children.Add(tbSeg);
        tb.Children.Add(micBtn);
        tb.Children.Add(new TextBlock { Text = "The talkback channel feeds the cue mix only (never the main mix, so no feedback). Mic 2 with a gooseneck mic is a good choice. External: a Windows microphone, e.g. a webcam, takes the place of DAW 4; set its level in Windows.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        _refresh.Add(() =>
        {
            for (int i = 4; i < Protocol.MixerInputs; i++) tbSeg[i].Text = NameOf(i);
            tbSeg.Select(_state.Monitor.TalkbackInput ?? -1);
            micBtn.Content = "External mic: " + (_state.System.TalkbackMicName ?? "not chosen");
        });
        wrap.Children.Add(Card("TALKBACK ASSIGN", tb, 300));

        // monitoring: mono mode and dim level
        var mm = new StackPanel();
        mm.Children.Add(Label("MONO MODE", 9, h: HorizontalAlignment.Left));
        var monoSeg = Gated(new Segments<MonoMode>(new[] { (MonoMode.PhantomCentre, "PHANTOM C"), (MonoMode.LeftSpeaker, "LEFT SPK"), (MonoMode.RightSpeaker, "RIGHT SPK") }, Theme.Link, 82), Cap.MonoMode);
        monoSeg.Selected += v => { _state.Monitor.MonoMode = v; Changed(); RefreshAll(); };
        mm.Children.Add(monoSeg);
        mm.Children.Add(new TextBlock { Text = "Phantom centre: the mono sum from both speakers. One speaker: a single acoustic source - they sound different.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        var dimRow = new StackPanel { Orientation = Orientation.Horizontal };
        var dimKnob = Gated(new Knob(34) { Min = -40, Max = 0, Default = -15, Bipolar = false, Arc = Theme.Solo }, Cap.DimLevel);
        var dimLabel = new TextBlock { Foreground = Theme.Text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        dimKnob.Changed += v => { _state.Monitor.DimLevelDb = Math.Round(v); dimLabel.Text = $"DIM LEVEL {Math.Round(v)} dB"; Changed(); };
        dimRow.Children.Add(dimKnob); dimRow.Children.Add(dimLabel);
        mm.Children.Add(dimRow);
        _refresh.Add(() =>
        {
            monoSeg.Select(_state.Monitor.MonoMode);
            if (!dimKnob.Dragging) { dimKnob.Value = _state.Monitor.DimLevelDb; dimLabel.Text = $"DIM LEVEL {Math.Round(_state.Monitor.DimLevelDb)} dB"; }
        });
        wrap.Children.Add(Card("MONITORING", mm));

        // routing matrix
        var rt = new StackPanel();
        Segments<OutputSource> RouteRow(string title, Func<OutputSource> get, Action<OutputSource> set)
        {
            rt.Children.Add(Label(title, 9, h: HorizontalAlignment.Left));
            var seg = Gated(new Segments<OutputSource>(new[] { (OutputSource.MainMix, "MAIN MIX"), (OutputSource.CueMix, "CUE MIX"), (OutputSource.DawThru, "DAW MIX") }, Theme.Accent, 82), Cap.Routing);
            seg.Selected += v =>
            {
                if (v != OutputSource.MainMix && MessageBox.Show(this, "Cue and DAW mix bypass the monitor level - this output can get very loud.\nTurn the source down first. Continue?",
                    "iD14", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) { RefreshAll(); return; }
                set(v); Changed(); RefreshAll();
            };
            rt.Children.Add(seg);
            _refresh.Add(() => seg.Select(get()));
            return seg;
        }
        RouteRow("SPEAKERS  (OUTPUTS 1 + 2)", () => _state.Speakers, v => _state.Speakers = v);
        RouteRow("HEADPHONES  (OUTPUTS 3 + 4)", () => _state.Headphones, v => _state.Headphones = v);
        rt.Children.Add(new TextBlock { Text = "Main mix: through the monitor section (level, dim, cut). Cue mix: the cue sends via the cue master. DAW mix: DAW outputs straight to the jacks at full level.", Foreground = Theme.Dim, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        wrap.Children.Add(Card("OUTPUT ROUTING", rt));

        // presets
        var pr = new StackPanel();
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        _presetName = new TextBox { Width = 170, Height = 24, Background = Theme.Well, Foreground = Theme.Text, BorderBrush = Theme.Line, CaretBrush = Theme.Text, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(4, 0, 4, 0) };
        _presetName.KeyDown += (_, k) => { if (k.Key == Key.Enter) SavePreset(); };
        var save = FlatButton("SAVE", 80);
        save.Click += (_, _) => SavePreset();
        nameRow.Children.Add(_presetName); nameRow.Children.Add(save);
        pr.Children.Add(nameRow);
        _presetList = new StackPanel();
        pr.Children.Add(new Border { Child = new ScrollViewer { Content = _presetList, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Background = Theme.Well, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), Margin = new Thickness(0, 6, 0, 6), MinHeight = 60 });
        var prBtns = new WrapPanel();
        var load = FlatButton("LOAD", 60); load.Click += (_, _) => { if (_selectedPreset != null) LoadPreset(Presets.PathOf(_selectedPreset)); };
        var del = FlatButton("DELETE", 60);
        del.Click += (_, _) =>
        {
            if (_selectedPreset == null) return;
            if (MessageBox.Show(this, $"Delete the preset \"{_selectedPreset}\"?", "iD14", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            Presets.Delete(_selectedPreset); _selectedPreset = null; RefreshPresets();
        };
        var toFile = FlatButton("SAVE TO FILE...", 100); toFile.Click += (_, _) => SavePresetToFile();
        var fromFile = FlatButton("LOAD FILE...", 84); fromFile.Click += (_, _) => LoadPresetFromFile();
        foreach (var b in new[] { load, del, toFile, fromFile }) prBtns.Children.Add(b);
        pr.Children.Add(prBtns);
        var reset = FlatButton("RESET MIXER", 110);
        reset.Margin = new Thickness(2, 10, 2, 2);
        reset.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Reset every mixer setting to its default? (Sample rate and clock stay as they are.)", "iD14", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            _state = new MixerState().WithSystem(_state.System); Changed(); RebuildStrips(); RefreshAll();
        };
        pr.Children.Add(reset);
        wrap.Children.Add(Card("PRESETS", pr, 360));

        // shortcuts
        var keys = new TextBlock
        {
            Foreground = Theme.Dim, FontSize = 10, LineHeight = 16,
            Text = "Ctrl+1 / 2 / 3   mic-line / optical / DAW channels\nCtrl+4   this system panel\nCtrl+S   save preset    Ctrl+O   load preset file\n" +
                   "Alt+click   fader to 0 dB, pan to centre\nCtrl+click SOLO   exclusive solo / clear all\nClick a meter   clear its peak (Alt: all)\n" +
                   "Shift+drag or wheel   fine adjust\nDouble-click a tape   rename the channel"
        };
        wrap.Children.Add(Card("KEYBOARD AND MOUSE", keys));
        return scroll;
    }

    /// <summary>Windows microphones, without the cables that carry this program's own sound.</summary>
    static List<(string id, string name)> RecordingDevices()
    {
        var l = new List<(string, string)>();
        try
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
                if (!d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)) l.Add((d.ID, d.FriendlyName));
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        return l;
    }

    void RefreshPresets()
    {
        _presetList.Children.Clear();
        foreach (var (name, time) in Presets.List())
        {
            var row = new Border { Padding = new Thickness(6, 3, 6, 3), Cursor = Cursors.Hand, Background = name == _selectedPreset ? Theme.Hex("#2f4a63") : Brushes.Transparent };
            var g = new DockPanel();
            var t = new TextBlock { Text = time.ToString("yyyy-MM-dd HH:mm"), Foreground = Theme.Faint, FontSize = 10 };
            DockPanel.SetDock(t, Dock.Right);
            g.Children.Add(t);
            g.Children.Add(new TextBlock { Text = name, Foreground = Theme.Text, FontSize = 11 });
            row.Child = g;
            row.MouseLeftButtonDown += (_, e) =>
            {
                _selectedPreset = name; _presetName.Text = name;
                if (e.ClickCount == 2) LoadPreset(Presets.PathOf(name)); else RefreshPresets();
            };
            _presetList.Children.Add(row);
        }
        if (_presetList.Children.Count == 0)
            _presetList.Children.Add(new TextBlock { Text = "No presets yet - type a name and press SAVE.", Foreground = Theme.Faint, FontSize = 10, Margin = new Thickness(6) });
    }

    void SavePreset()
    {
        var name = Presets.Clean(_presetName.Text);
        if (string.IsNullOrWhiteSpace(_presetName.Text)) { _presetName.Focus(); return; }
        var path = Presets.PathOf(name);
        if (File.Exists(path) && MessageBox.Show(this, $"Overwrite the preset \"{name}\"?", "iD14", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Presets.Save(path, _state);
        _selectedPreset = name; RefreshPresets();
        Hover.Say($"Saved preset \"{name}\"");
    }

    void SavePresetToFile()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = $"iD14 preset (*{Presets.Extension})|*{Presets.Extension}", FileName = Presets.Clean(_presetName.Text) };
        if (dlg.ShowDialog(this) == true) { Presets.Save(dlg.FileName, _state); Hover.Say($"Saved {dlg.FileName}"); }
    }

    void LoadPresetFromFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = $"iD14 preset (*{Presets.Extension})|*{Presets.Extension}|All files|*.*" };
        if (dlg.ShowDialog(this) == true) LoadPreset(dlg.FileName);
    }

    void LoadPreset(string path)
    {
        if (!_haveState) return;
        var p = Presets.Load(path);
        if (p == null) { MessageBox.Show(this, "That file is not an iD14 preset.", "iD14", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        // presets carry the mixer, not the device-wide settings
        _state = p.WithSystem(_state.System);
        Changed(); RebuildStrips(); RefreshAll();
        Hover.Say($"Loaded preset \"{System.IO.Path.GetFileNameWithoutExtension(path)}\"");
    }

    // ------------------------------------------------------------------ keyboard, meters

    void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.OriginalSource is TextBox) return;
        switch (e.Key)
        {
            case Key.D1: case Key.NumPad1: _state.View.Analogue = !_state.View.Analogue; break;
            case Key.D2: case Key.NumPad2: _state.View.Optical = !_state.View.Optical; break;
            case Key.D3: case Key.NumPad3: _state.View.Daw = !_state.View.Daw; break;
            case Key.D4: case Key.NumPad4: ShowSystem(_systemPanel.Visibility != Visibility.Visible); e.Handled = true; return;
            case Key.S: ShowSystem(true); _presetName.Focus(); _presetName.SelectAll(); e.Handled = true; return;
            case Key.O: LoadPresetFromFile(); e.Handled = true; return;
            default: return;
        }
        if (_systemPanel.Visibility == Visibility.Visible) ShowSystem(false);
        Changed(); RebuildStrips(); RefreshAll();
        e.Handled = true;
    }

    void ShowMeters(int[] m)
    {
        // meter block order follows the mixer inputs (0..3 DAW, 4..5 mic, 6..13 optical); 66 dB range
        static double Norm(int v) => Math.Clamp(v / 255.0, 0, 1);
        foreach (var (f, a, b) in _meterFaders)
        {
            double v = a < m.Length ? Norm(m[a]) : 0;
            if (b is int bb && bb < m.Length) v = Math.Max(v, Norm(m[bb]));
            f.Meter = v;
        }
    }
}
