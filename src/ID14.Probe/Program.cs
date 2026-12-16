using System.Globalization;
using ID14.Core;

// Protocol exploration tool. Read-only unless "set" is used.
//   probe list
//   probe get <entity> <selector> <channel> <len> [req]
//   probe set <entity> <selector> <channel> <hexbytes>
//   probe scan              (GET_CUR over the known entities, read-only)
//   probe watch             (print entity 0x36 / 0x0c changes; turn knobs, press buttons)
//   probe meters
static int H(string s) => s.StartsWith("0x") ? int.Parse(s[2..], NumberStyles.HexNumber) : int.Parse(s);

//   probe svc get <entity> <selector> <channel> <len> [req]   through the running service
//   probe svc set <entity> <selector> <channel> <hexbytes>
if (args.Length > 0 && args[0] == "svc")
{
    using var pc = new System.IO.Pipes.NamedPipeClientStream(".", PipeMessage.PipeName, System.IO.Pipes.PipeDirection.InOut);
    pc.Connect(3000);
    var rd = new StreamReader(pc); var wr = new StreamWriter(pc) { AutoFlush = true, NewLine = "\n" };
    bool set = args[1] == "set";
    var q = new RawRequest { Set = set, Entity = H(args[2]), Selector = H(args[3]), Channel = H(args[4]) };
    if (set) q.Data = args[5]; else { q.Len = H(args[5]); if (args.Length > 6) q.Request = H(args[6]); }
    // the service's pipe has no buffer: read (its greeting) while writing, or both sides block
    var readTask = Task.Run(() =>
    {
        while (rd.ReadLine() is string line)
        {
            var m = PipeMessage.Parse(line);
            if (m is { Op: "raw" }) return m.Status;
            if (Environment.GetEnvironmentVariable("PROBE_VERBOSE") != null) Console.Error.WriteLine("<< " + (m?.Op ?? "?") + " " + line.Length);
        }
        return null;
    });
    wr.WriteLine(new PipeMessage { Op = "raw", Raw = q }.Serialize());
    if (!readTask.Wait(8000)) { Console.WriteLine("TIMEOUT"); return 1; }
    Console.WriteLine(readTask.Result ?? "CLOSED");
    return 0;
}

var paths = WinUsbDevice.Enumerate();
if (args.Length > 0 && args[0] == "list") { foreach (var p in paths) Console.WriteLine(p); Console.WriteLine($"{paths.Count} device(s)"); return 0; }
if (paths.Count == 0) { Console.Error.WriteLine("no iD14 control interface found"); return 1; }
using var dev = WinUsbDevice.Open(paths[0]);
Console.WriteLine($"opened, interface {dev.InterfaceNumber}");
byte If = dev.InterfaceNumber;

string? Get(int ent, int sel, int ch, int len, byte req = 1)
{
    var b = new byte[len];
    try { int n = dev.Control(0xA1, req, (ushort)((sel << 8) | ch), (ushort)((ent << 8) | If), b, len); return Convert.ToHexString(b, 0, n); }
    catch (UsbTransferException e) { return e.DeviceGone ? "GONE" : e.Win32Error == 31 ? null : $"ERR{e.Win32Error}"; }
}

switch (args.Length > 0 ? args[0] : "list")
{
    case "capture": StreamTest.Capture(dev, args.Length > 1 ? H(args[1]) : 3); break;
    case "play": StreamTest.Play(dev, args.Length > 1 ? H(args[1]) : 3, 440); break;
    case "get":
        Console.WriteLine(Get(H(args[1]), H(args[2]), H(args[3]), H(args[4]), args.Length > 5 ? (byte)H(args[5]) : (byte)1) ?? "STALL");
        break;
    case "set":
    {
        var data = Convert.FromHexString(args[4]);
        int n = dev.Control(0x21, 1, (ushort)((H(args[2]) << 8) | H(args[3])), (ushort)((H(args[1]) << 8) | If), data, data.Length);
        Console.WriteLine($"wrote {n}");
        break;
    }
    case "scan":
    {
        // a sweep of thousands of requests locked the iD14 MkI's control plane until replug
        if (!args.Contains("--unsafe")) { Console.Error.WriteLine("scan can lock up the card's control interface (replug needed); add --unsafe to run it anyway"); return 1; }
        int[] ents = { 0x28, 0x29, 0x0a, 0x0b, 0x0c, 0x32, 0x33, 0x36, 0x37, 0x3c };
        foreach (var e in ents)
        {
            Console.WriteLine($"== entity {e:X2}");
            for (int sel = 0; sel <= 0x20; sel++)
                for (int ch = 0; ch <= (e == 0x3c ? 0 : 10); ch++)
                {
                    var cur = Get(e, sel, ch, 4);
                    if (cur == "GONE") { Console.WriteLine("device gone"); return 2; }
                    if (cur is null) continue;
                    var rng = Get(e, sel, ch, 14, 2);
                    Console.WriteLine($"  sel {sel:X2} ch {ch:X2}: cur={cur}{(rng != null ? " range=" + rng : "")}");
                }
        }
        Console.WriteLine("== routing 0x33 sel 06 per output (1 byte)");
        for (int o = 0; o < 8; o++) Console.WriteLine($"  out {o}: {Get(0x33, 6, o, 1) ?? "STALL"}");
        Console.WriteLine("== mixer 0x3c sel 01 cells 0..63 (2 bytes)");
        for (int c = 0; c < 64; c++) Console.Write($"{c}:{Get(0x3c, 1, c, 2) ?? "--"} ");
        Console.WriteLine();
        Console.WriteLine("== GET_MEM 0x3c off 0: " + (Get(0x3c, 0, 0, 64, 3) ?? "STALL"));
        break;
    }
    case "watch":
    {
        var last = new Dictionary<string, string>();
        Console.WriteLine("watching... Ctrl+C to stop");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            void Poll(int e, int sel, int ch, int len)
            {
                var v = Get(e, sel, ch, len) ?? "STALL";
                var k = $"{e:X2}/{sel:X2}/{ch:X2}";
                if (last.TryGetValue(k, out var o) && o != v) Console.WriteLine($"{sw.Elapsed.TotalSeconds,7:F1}s {k}: {o} -> {v}");
                last[k] = v;
            }
            for (int s = 0; s <= 0x20; s++) Poll(0x36, s, 0, 2);
            for (int c = 1; c <= 4; c++) Poll(0x0c, 2, c, 2);
            for (int c = 0; c <= 2; c++) Poll(0x37, c, 0, 2);
            Thread.Sleep(150);
        }
    }
    case "meters":
        for (int i = 0; i < 50; i++) { Console.WriteLine(Get(0x3c, 0, 0, 64, 3) ?? "STALL"); Thread.Sleep(100); }
        break;
}
return 0;
