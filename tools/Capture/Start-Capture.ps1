<#
Records the iD14's USB traffic with USBPcap (https://desowin.org/usbpcap/), and nothing else's.

  .\Start-Capture.ps1 -Name cue-master              asks for administrator rights once, returns at once
  .\Decode-Capture.ps1 captures\cue-master.pcap     works while the recording still runs
  New-Item captures\cue-master.stop                 ends the recording (it also ends by itself)

Only the iD14's own device address is captured, and its audio packets are dropped before anything is written:
the file holds control requests and button reports. The captures folder is ignored by git all the same.
#>
param([Parameter(Mandatory)][ValidatePattern('^[\w-]+$')][string]$Name, [ValidateRange(1, 120)][int]$Minutes = 45,
      [ValidateRange(1, 16)][int]$Hub = 1, [int]$Address = 0, [switch]$Elevated)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $env:ProgramFiles 'USBPcap\USBPcapCMD.exe'
$dir = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'captures'
$file = Join-Path $dir "$Name.pcap"; $stop = Join-Path $dir "$Name.stop"; $log = Join-Path $dir "$Name.log"

if (-not $Elevated) {
    if (-not (Test-Path $exe)) { throw 'USBPcap is not installed' }
    [void](New-Item -ItemType Directory -Force $dir)
    if (Test-Path $file) { throw "$file exists already; choose another name" }
    $tmp = [IO.Path]::GetTempFileName()
    try { $lines = & "$PSScriptRoot\Read-UsbDescriptors.ps1" -OutFile $tmp } finally { Remove-Item $tmp -Confirm:$false }
    $m = [regex]::Match(($lines -join "`n"), 'address (\d+)')
    if (-not $m.Success) { throw 'no iD14 found on USB' }
    $a = [int]$m.Groups[1].Value
    Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -ArgumentList ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -Name {1} -Minutes {2} -Hub {3} -Address {4} -Elevated' -f $PSCommandPath, $Name, $Minutes, $Hub, $a)
    "recording iD14 (address $a, hub $Hub) to $file for at most $Minutes minutes"
    return
}

if ($Address -lt 1) { throw 'no device address' }   # never record without the filter
Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Threading;
public static class PcapFilter {
  public static long Kept, Dropped; public static string Error = "";
  static bool Fill(Stream s, byte[] b, int n) { int o = 0; while (o < n) { int r = s.Read(b, o, n - o); if (r <= 0) return false; o += r; } return true; }
  // copies a USBPcap stream without its isochronous (audio) packets; byte 22 of a packet is the transfer type, 0 = isochronous
  public static Thread Start(Stream src, string path) {
    var t = new Thread(() => {
      try {
        using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) {
          byte[] h = new byte[24], p = new byte[16], d = new byte[1 << 20];
          if (!Fill(src, h, 24)) return; f.Write(h, 0, 24); f.Flush();
          while (Fill(src, p, 16)) {
            int n = BitConverter.ToInt32(p, 8); if (n < 0) throw new InvalidDataException("bad length");
            if (n > d.Length) d = new byte[n];
            if (!Fill(src, d, n)) break;
            if (n > 22 && d[22] == 0) { Dropped++; continue; }
            f.Write(p, 0, 16); f.Write(d, 0, n); f.Flush(); Kept++;
          }
        }
      } catch (Exception e) { Error = e.Message; }
    }); t.IsBackground = true; t.Start(); return t;
  }
}
"@
$si = New-Object Diagnostics.ProcessStartInfo $exe, ('-d \\.\USBPcap{0} --devices {1} --inject-descriptors -b 8388608 -o -' -f $Hub, $Address)
$si.UseShellExecute = $false; $si.RedirectStandardOutput = $true; $si.CreateNoWindow = $true
$p = [Diagnostics.Process]::Start($si)
$copy = [PcapFilter]::Start($p.StandardOutput.BaseStream, $file)
"$(Get-Date -Format o) started pid $($p.Id)" | Set-Content $log
$end = (Get-Date).AddMinutes($Minutes)
while (-not $p.HasExited -and (Get-Date) -lt $end -and -not (Test-Path $stop)) { Start-Sleep -Milliseconds 500 }
if ($p.HasExited) { "$(Get-Date -Format o) ended by itself, exit code $($p.ExitCode)" | Add-Content $log } else { $p.Kill() }
[void]$copy.Join(3000)
"$(Get-Date -Format o) stopped; kept $([PcapFilter]::Kept), dropped $([PcapFilter]::Dropped) audio packets $([PcapFilter]::Error)" | Add-Content $log
if (Test-Path $stop) { Remove-Item $stop -Confirm:$false }
