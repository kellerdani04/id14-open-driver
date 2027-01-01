# Read-only: fetches device/configuration/string descriptors through the parent hub.
param([int]$VendorId = 0x2708, [int]$ProductId = 0x0002, [Parameter(Mandatory)][string]$OutFile)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class UsbDesc {
  static Guid HubGuid = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
  [StructLayout(LayoutKind.Sequential)] struct IFD { public int cb; public Guid g; public int flags; public IntPtr r; }
  [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr e, IntPtr w, int f);
  [DllImport("setupapi.dll", SetLastError=true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr d, ref Guid g, int i, ref IFD o);
  [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr h, ref IFD i, IntPtr d, int s, out int need, IntPtr x);
  [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr h);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr p, uint c, uint f, IntPtr t);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool DeviceIoControl(SafeFileHandle h, uint c, byte[] i, int il, byte[] o, int ol, out int r, IntPtr v);
  public static List<string> Hubs() {
    var l = new List<string>(); IntPtr h = SetupDiGetClassDevsW(ref HubGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
    for (int i = 0; ; i++) {
      IFD d = new IFD(); d.cb = Marshal.SizeOf(typeof(IFD));
      if (!SetupDiEnumDeviceInterfaces(h, IntPtr.Zero, ref HubGuid, i, ref d)) break;
      int need; SetupDiGetDeviceInterfaceDetailW(h, ref d, IntPtr.Zero, 0, out need, IntPtr.Zero);
      IntPtr b = Marshal.AllocHGlobal(need); Marshal.WriteInt32(b, IntPtr.Size == 8 ? 8 : 6);
      if (SetupDiGetDeviceInterfaceDetailW(h, ref d, b, need, out need, IntPtr.Zero)) l.Add(Marshal.PtrToStringUni(b + 4));
      Marshal.FreeHGlobal(b);
    }
    SetupDiDestroyDeviceInfoList(h); return l;
  }
  public static SafeFileHandle Open(string p) { return CreateFileW(p, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
  public static byte[] Conn(SafeFileHandle h, int port) {
    byte[] b = new byte[35 + 30 * 11]; BitConverter.GetBytes(port).CopyTo(b, 0); int r;
    return DeviceIoControl(h, 0x220448, b, b.Length, b, b.Length, out r, IntPtr.Zero) ? b : null; // ..._INFORMATION_EX
  }
  public static byte[] Desc(SafeFileHandle h, int port, int type, int idx, int lang, int len) {
    byte[] b = new byte[12 + len]; BitConverter.GetBytes(port).CopyTo(b, 0);
    b[4] = 0x80; b[5] = 6; b[6] = (byte)idx; b[7] = (byte)type;
    BitConverter.GetBytes((ushort)lang).CopyTo(b, 8); BitConverter.GetBytes((ushort)len).CopyTo(b, 10); int r;
    if (!DeviceIoControl(h, 0x220410, b, b.Length, b, b.Length, out r, IntPtr.Zero) || r <= 12) return null;
    byte[] o = new byte[r - 12]; Array.Copy(b, 12, o, 0, o.Length); return o;
  }
}
'@
$hex = { param($b) ($b | ForEach-Object { $_.ToString('x2') }) -join ' ' }
$lines = New-Object Collections.Generic.List[string]
foreach ($hub in [UsbDesc]::Hubs()) {
  $h = [UsbDesc]::Open($hub); if ($h.IsInvalid) { continue }
  foreach ($port in 1..30) {
    $c = [UsbDesc]::Conn($h, $port); if ($null -eq $c) { continue }
    if ([BitConverter]::ToUInt16($c, 12) -ne $VendorId -or [BitConverter]::ToUInt16($c, 14) -ne $ProductId) { continue }
    $lines.Add("port $port  address $([BitConverter]::ToUInt16($c, 25))  speed $($c[23]) (1=full 2=high)")
    $lines.Add("DEVICE $(& $hex $c[4..21])")
    $head = [UsbDesc]::Desc($h, $port, 2, 0, 0, 9)
    $cfg = [UsbDesc]::Desc($h, $port, 2, 0, 0, [BitConverter]::ToUInt16($head, 2))
    $lines.Add("CONFIG total=$($cfg.Length)")
    for ($i = 0; $i -lt $cfg.Length -and $cfg[$i] -gt 0; $i += $cfg[$i]) {
      $d = $cfg[$i..($i + $cfg[$i] - 1)]
      $lines.Add(('{0:x4} type={1:x2} sub={2:x2} : {3}' -f $i, $d[1], $d[2], (& $hex $d)))
    }
    foreach ($n in 1..60) {
      $s = [UsbDesc]::Desc($h, $port, 3, $n, 0x409, 255)
      if ($s -and $s.Length -gt 2) { $lines.Add("STRING $n '" + [Text.Encoding]::Unicode.GetString($s, 2, $s.Length - 2) + "'") }
    }
  }
  $h.Close()
}
$lines | Set-Content -Encoding utf8 $OutFile
$lines
