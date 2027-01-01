<#
Decodes the iD14's control requests and button/knob reports from a USBPcap capture (.pcap or .pcapng).

  .\Decode-Capture.ps1 capture.pcapng                    device found by its descriptor (2708:0002)
  .\Decode-Capture.ps1 capture.pcapng -Device 7          device address given by hand
  .\Decode-Capture.ps1 capture.pcapng -OutFile out.tsv
  .\Decode-Capture.ps1 capture.pcapng -WritesOnly -From 30    writes and button reports after second 30
  .\Decode-Capture.ps1 capture.pcapng -ChangesOnly            the same, plus every polled value that changed

Only packets of the iD14 are read; other devices are skipped. Audio is counted, never written out.
Runs on Windows PowerShell 5.1, nothing to install.
#>
param([Parameter(Mandatory)][string]$Path, [int]$Device = -1, [string]$OutFile, [switch]$IncludeMeters, [double]$From = 0, [switch]$WritesOnly, [switch]$ChangesOnly)
$ErrorActionPreference = 'Stop'
if (-not ('ID14Capture.Decoder' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
namespace ID14Capture {
public class Row { public double Time; public string Kind, Request, Entity, Selector, Channel, Length, Data, Meaning, Status; }
public class Decoder {
  class Pkt { public double T; public byte[] B; }
  class Pending { public Row Row; public byte[] Setup; }
  const ushort Vid = 0x2708, Pid = 0x0002;
  public bool IncludeMeters;
  public readonly List<Row> Rows = new List<Row>();
  public int Device = -1, OtherPackets, Meters; public double Start;
  public readonly SortedDictionary<int, long> IsoPackets = new SortedDictionary<int, long>();

  static ushort U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }
  static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }
  static string Hex(byte[] b, int o, int n) { return n <= 0 ? "" : BitConverter.ToString(b, o, n).Replace("-", " ").ToLowerInvariant(); }

  static byte[] Take(BinaryReader r, long n) {
    if (n < 0 || n > 64 * 1024 * 1024) throw new InvalidDataException("implausible block length " + n);
    byte[] b = r.ReadBytes((int)n); return b.Length == n ? b : null;   // null: truncated tail of a live capture
  }

  static IEnumerable<Pkt> Read(string path) {
    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
    using (var r = new BinaryReader(fs)) {
      byte[] m = Take(r, 4); if (m == null) yield break;
      uint magic = U32(m, 0);
      if (magic == 0xa1b2c3d4 || magic == 0xa1b23c4d) {
        byte[] h = Take(r, 20); if (h == null) yield break;
        if (U32(h, 16) != 249) throw new InvalidDataException("not a USBPcap capture (link type " + U32(h, 16) + ")");
        double unit = magic == 0xa1b2c3d4 ? 1e-6 : 1e-9;
        while (true) {
          byte[] p = Take(r, 16); if (p == null) yield break;
          byte[] d = Take(r, U32(p, 8)); if (d == null) yield break;
          yield return new Pkt { T = U32(p, 0) + U32(p, 4) * unit, B = d };
        }
      }
      if (magic != 0x0a0d0d0a) throw new InvalidDataException("not a pcap or pcapng file");
      fs.Position = 0;
      var units = new List<double>(); var links = new List<int>();
      while (true) {
        byte[] h = Take(r, 8); if (h == null) yield break;
        uint type = U32(h, 0), len = U32(h, 4);
        if (len < 12 || len % 4 != 0) throw new InvalidDataException("bad pcapng block (big-endian files are not supported)");
        byte[] b = Take(r, len - 8); if (b == null) yield break;
        int end = b.Length - 4;
        if (type == 0x0a0d0d0a) { units.Clear(); links.Clear(); }
        else if (type == 1) {
          double u = 1e-6;
          for (int o = 8; o + 4 <= end; ) {
            int code = U16(b, o), l = U16(b, o + 2); if (code == 0) break;
            if (code == 9 && l >= 1) u = (b[o + 4] & 0x80) != 0 ? Math.Pow(2, -(b[o + 4] & 0x7f)) : Math.Pow(10, -b[o + 4]);
            o += 4 + ((l + 3) & ~3);
          }
          links.Add(U16(b, 0)); units.Add(u);
        }
        else if (type == 6 && b.Length >= 24) {
          int i = (int)U32(b, 0), n = (int)U32(b, 12);
          if (i >= links.Count || links[i] != 249 || n < 0 || 20 + n > end) continue;
          byte[] d = new byte[n]; Array.Copy(b, 20, d, 0, n);
          yield return new Pkt { T = (((ulong)U32(b, 4) << 32) | U32(b, 8)) * units[i], B = d };
        }
      }
    }
  }

  // USBPcap packet header (packed): u16 length, u64 irp, u32 status, u16 function, u8 info, u16 bus,
  // u16 device, u8 endpoint, u8 transfer (0 iso, 1 interrupt, 2 control, 3 bulk), u32 data length, [u8 stage]
  static bool Valid(byte[] b) { return b.Length >= 27 && U16(b, 0) >= 27 && U16(b, 0) <= b.Length; }

  static int FindDevice(string path) {
    foreach (var p in Read(path)) {
      byte[] b = p.B; if (!Valid(b) || b[22] != 2) continue;
      int o = U16(b, 0);
      if (b.Length - o >= 18 && b[o] == 18 && b[o + 1] == 1 && U16(b, o + 8) == Vid && U16(b, o + 10) == Pid) return U16(b, 19);
    }
    return -1;
  }

  public void Run(string path, int device) {
    Device = device >= 0 ? device : FindDevice(path);
    if (Device < 0) throw new InvalidDataException("the capture holds no iD14 descriptor; replug the card while capturing, or pass -Device <address>");
    var pending = new Dictionary<ulong, Pending>(); var lastReport = new Dictionary<int, string>(); double t0 = -1;
    foreach (var p in Read(path)) {
      if (t0 < 0) Start = t0 = p.T;
      byte[] b = p.B; if (!Valid(b)) continue;
      if (U16(b, 19) != Device) { OtherPackets++; continue; }
      int o = U16(b, 0), n = b.Length - o, ep = b[21]; ulong irp = BitConverter.ToUInt64(b, 2);
      bool done = (b[16] & 1) != 0; uint status = U32(b, 10); double t = p.T - t0;
      if (b[22] == 0) { long c; IsoPackets.TryGetValue(ep, out c); IsoPackets[ep] = c + 1; continue; }
      if (b[22] == 1) {
        if (!done || n <= 0) continue;
        string d = Hex(b, o, n), old;
        if (lastReport.TryGetValue(ep, out old) && old == d && !AnyNonZero(b, o, n)) continue;
        lastReport[ep] = d;
        Rows.Add(new Row { Time = t, Kind = "REPORT", Request = "ep " + ep.ToString("x2"), Length = n.ToString(), Data = d, Status = St(status) });
        continue;
      }
      if (b[22] != 2) continue;
      int stage = o > 27 ? b[27] : -1;
      if (!done && stage == 0 && n >= 8) {
        byte[] s = new byte[8]; Array.Copy(b, o, s, 0, 8);
        Row row = Describe(s, b, o + 8, n - 8); row.Time = t; row.Status = "no reply seen";
        if (!(IsMeter(s) && !IncludeMeters)) Rows.Add(row); else Meters++;
        pending[irp] = new Pending { Row = row, Setup = s };
      } else if (done) {
        Pending q; if (!pending.TryGetValue(irp, out q)) continue;
        if ((q.Setup[0] & 0x80) != 0 && n > 0 && string.IsNullOrEmpty(q.Row.Data)) {
          q.Row.Data = Hex(b, o, n); q.Row.Meaning = Explain(q.Setup, b, o, n);
        }
        q.Row.Status = St(status);
        if (stage != 1) pending.Remove(irp);
      }
    }
  }
  // writes and reports; with changes also reads whose value differs from the previous read of the same control
  public List<Row> Pick(double from, bool writes, bool changes) {
    var res = new List<Row>(); var last = new Dictionary<string, string>();
    foreach (var r in Rows) {
      bool keep = (!writes && !changes) || r.Kind != "class" && (r.Kind != "standard" || (r.Meaning ?? "").StartsWith("SET")) || r.Request.StartsWith("SET");
      if (changes && r.Kind == "class" && r.Request == "GET_CUR" && !string.IsNullOrEmpty(r.Data)) {
        string k = r.Entity + r.Selector + r.Channel, old;
        if (last.TryGetValue(k, out old) && old != r.Data) keep = true;
        last[k] = r.Data;
      }
      if (keep && r.Time >= from) res.Add(r);
    }
    return res;
  }
  static bool AnyNonZero(byte[] b, int o, int n) { for (int i = 0; i < n; i++) if (b[o + i] != 0) return true; return false; }
  static bool IsMeter(byte[] s) { return s[0] == 0xa1 && s[1] == 3 && s[5] == 0x3c; }
  static string St(uint s) { return s == 0 ? "ok" : s == 0xc0000004 ? "STALL" : "error " + s.ToString("x8"); }

  static Row Describe(byte[] s, byte[] b, int o, int n) {
    bool isIn = (s[0] & 0x80) != 0; int type = (s[0] >> 5) & 3, rcpt = s[0] & 31;
    var r = new Row { Kind = type == 1 ? "class" : type == 2 ? "VENDOR" : "standard", Length = U16(s, 6).ToString(), Data = isIn ? "" : Hex(b, o, n) };
    if (type == 1 && rcpt == 1 && s[4] == 0) {
      r.Request = (isIn ? "GET_" : "SET_") + (s[1] == 1 ? "CUR" : s[1] == 2 ? "RANGE" : s[1] == 3 ? "MEM" : s[1].ToString("x2"));
      r.Entity = s[5].ToString("x2"); r.Selector = s[3].ToString("x2"); r.Channel = s[2].ToString("x2");
      r.Meaning = Explain(s, b, o, isIn ? 0 : n);
    } else {
      r.Request = Hex(s, 0, 2);
      r.Meaning = type == 0 && s[1] == 11 ? "SET_INTERFACE " + U16(s, 4) + " alt " + U16(s, 2)
        : type == 0 && s[1] == 9 ? "SET_CONFIGURATION " + s[2]
        : type == 0 && s[1] == 6 ? "GET_DESCRIPTOR type " + s[3].ToString("x2") + " index " + s[2]
        : "wValue " + U16(s, 2).ToString("x4") + " wIndex " + U16(s, 4).ToString("x4");
    }
    return r;
  }
  static string Db(byte[] b, int o, int n) {
    if (n != 2) return ""; short v = BitConverter.ToInt16(b, o);
    return v == short.MinValue ? " = off" : " = " + (v / 256.0).ToString("0.##", CultureInfo.InvariantCulture) + " dB";
  }
  static string Num(byte[] b, int o, int n) { return n == 1 ? " = " + b[o] : n == 4 ? " = " + U32(b, o) : ""; }

  // Names follow src/ID14.Core/Protocol.cs. A "?" marks what has not been confirmed on hardware.
  static string Explain(byte[] s, byte[] b, int o, int n) {
    if (((s[0] >> 5) & 3) != 1 || s[4] != 0) return "";
    int ent = s[5], sel = s[3], ch = s[2]; bool cur = s[1] == 1;
    string db = cur ? Db(b, o, n) : "", num = cur ? Num(b, o, n) : "";
    switch (ent) {
      case 0x0a: return (ch == 3 || ch == 4 ? "headphone " : "output unit ") + (sel == 1 ? "mute" : sel == 2 ? "level" : "UNKNOWN selector") + ", channel " + ch + db + num;
      case 0x0b: return (sel == 0x0d ? "phase" : sel == 0x0b ? "input gain?" : "input unit") + ", input " + ch + db + num;
      case 0x0c: return "bus master " + (ch >= 1 && ch <= 4 ? new[] { "Main L", "Main R", "Cue L", "Cue R" }[ch - 1] : ch.ToString()) + db;
      case 0x28: return "clock selector" + num;
      case 0x29: case 0x2a: case 0x2b: return "clock " + ent.ToString("x2") + (sel == 1 ? " rate" : sel == 2 ? " valid" : "") + num;
      case 0x33: return "router, output " + ch + "?" + (cur && n == 1 ? " <- source 0x" + b[o].ToString("x2") + " " + Source(b[o]) : "");
      case 0x36: string name;
        switch (sel) { case 0: name = "mono"; break; case 1: name = "mono mode"; break; case 3: name = "polarity"; break; case 4: name = "cut"; break;
          case 5: name = "dim"; break; case 6: name = "dim level"; break; case 7: name = "talkback"; break; case 8: name = "talkback source"; break;
          case 0x10: name = "iD button target"; db = ""; break; case 0x12: name = "speaker volume"; break; case 0x15: name = "cue solo"; break; default: name = "UNKNOWN selector"; break; }
        return "monitor " + name + db + num;
      case 0x3c:
        if (s[1] == 3) return "meters";
        if (sel != 1 || ch >= 56) return "mixer, UNKNOWN control";
        int i = ch / 4; string src = i < 2 ? "Mic " + (i + 1) : i < 10 ? "Opt " + (i - 1) : "DAW " + (i - 9);
        return "mixer " + src + " -> " + new[] { "Main L", "Main R", "Cue L", "Cue R" }[ch % 4] + db;
      default: return "UNKNOWN entity" + db + num;
    }
  }
  // The router's input pins in descriptor order; that the code is the pin's index is an assumption.
  static string Source(int c) {
    return "(" + (c < 4 ? "DAW " + (c + 1) : c < 14 ? "input " + (c - 3) : c < 18 ? "mixer bus " + (c - 13) : c < 24 ? "monitor unit out " + (c - 17)
      : c < 26 ? "unit 37 out " + (c - 23) : "outside the descriptor's range") + "?)";
  }
}
}
'@
}
$dec = New-Object ID14Capture.Decoder
$dec.IncludeMeters = [bool]$IncludeMeters
$dec.Run((Resolve-Path -LiteralPath $Path).ProviderPath, $Device)
$rows = $dec.Pick($From, $WritesOnly, $ChangesOnly) | Select-Object @{n='Time';e={$_.Time.ToString('0.000',[Globalization.CultureInfo]::InvariantCulture)}},Kind,Request,Entity,Selector,Channel,Length,Data,Meaning,Status
if ($OutFile) { $rows | ConvertTo-Csv -NoTypeInformation -Delimiter "`t" | Set-Content -Encoding utf8 -LiteralPath $OutFile } else { $rows }
$iso = ($dec.IsoPackets.GetEnumerator() | ForEach-Object { 'ep {0:x2}: {1}' -f $_.Key, $_.Value }) -join ', '
Write-Host "started $([DateTimeOffset]::FromUnixTimeMilliseconds([long]($dec.Start * 1000)).LocalDateTime.ToString('HH:mm:ss'))  device $($dec.Device): $($dec.Rows.Count) rows; $($dec.Meters) meter reads hidden; audio packets not decoded: $(if($iso){$iso}else{'none'}); $($dec.OtherPackets) packets of other devices skipped"
