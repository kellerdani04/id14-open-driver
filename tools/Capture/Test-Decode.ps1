# Checks Decode-Capture.ps1 against small made-up captures (pcap and pcapng). No hardware needed.
$ErrorActionPreference = 'Stop'
$dir = Join-Path ([IO.Path]::GetTempPath()) ('id14dec-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory $dir)
$script:failed = 0
function Assert-That($what, $cond) { if ($cond) { "ok    $what" } else { $script:failed++; "FAIL  $what" } }
function ConvertFrom-Hex([string]$h) { $h = $h -replace '\s', ''; $b = New-Object byte[] ($h.Length / 2); for ($i = 0; $i -lt $b.Length; $i++) { $b[$i] = [Convert]::ToByte($h.Substring(2 * $i, 2), 16) }; , $b }
function New-Packet([int]$Dev, [int]$Irp, [int]$Transfer, [int]$Ep, [bool]$Done, [int]$Stage, [string]$Data, [string]$Status = '00000000') {
    $d = if ($Data) { ConvertFrom-Hex $Data } else { New-Object byte[] 0 }
    $ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
    $w.Write([uint16]$(if ($Transfer -eq 2) { 28 } else { 27 })); $w.Write([uint64]$Irp); $w.Write([Convert]::ToUInt32($Status, 16)); $w.Write([uint16]8)
    $w.Write([byte][int]$Done); $w.Write([uint16]1); $w.Write([uint16]$Dev); $w.Write([byte]$Ep); $w.Write([byte]$Transfer); $w.Write([uint32]$d.Length)
    if ($Transfer -eq 2) { $w.Write([byte]$Stage) }
    $w.Write([byte[]]$d); $w.Flush(); , $ms.ToArray()
}
$desc = '12 01 00 02 ef 02 01 40 08 27 02 00 11 01 01 03 00 02'
$packets = @(
    (New-Packet 9 1 1 0x81 $true 0 '00 00 04 00 00 00 00 00'),            # another device: a keyboard
    (New-Packet 7 2 2 0x80 $false 0 '80 06 00 01 00 00 12 00'), (New-Packet 7 2 2 0x80 $true 3 $desc),
    (New-Packet 7 3 2 0 $false 0 '21 01 00 12 00 36 02 00 00 ec'), (New-Packet 7 3 2 0 $true 3 ''),          # speaker -20 dB
    (New-Packet 7 4 2 0 $false 0 '21 01 02 06 00 33 01 00 10'), (New-Packet 7 4 2 0 $true 3 ''),             # router out 2 <- 0x10
    (New-Packet 7 5 2 0x80 $false 0 'a1 01 02 06 00 33 01 00'), (New-Packet 7 5 2 0x80 $true 3 '' 'c0000004'), # GET stalls
    (New-Packet 7 6 2 0x80 $false 0 'a1 01 00 01 00 29 04 00'), (New-Packet 7 6 2 0x80 $true 3 '80 bb 00 00'), # 48000 Hz
    (New-Packet 7 7 2 0x80 $false 0 'a1 03 00 00 00 3c 1c 00'), (New-Packet 7 7 2 0x80 $true 3 '01 02'),       # meters
    (New-Packet 7 8 2 0 $false 0 '21 01 28 01 00 3c 02 00 00 80'), (New-Packet 7 8 2 0 $true 3 ''),          # DAW 1 -> Main L off
    (New-Packet 7 9 2 0 $false 0 '01 0b 01 00 01 00 00 00'), (New-Packet 7 9 2 0 $true 3 ''),
    (New-Packet 7 10 1 0x84 $true 0 '01 00 00 01'), (New-Packet 7 11 1 0x84 $true 0 '01 00 00 01'),
    (New-Packet 7 12 0 0x82 $true 0 'de ad be ef')                         # audio
)
function Write-Pcap($file) {
    $fs = [IO.File]::Create($file); $w = New-Object IO.BinaryWriter $fs
    $w.Write((ConvertFrom-Hex 'd4c3b2a1 0200 0400 00000000 00000000 ffff0000 f9000000')); $i = 0
    foreach ($p in $packets) { $w.Write([uint32]100); $w.Write([uint32](1000 * $i++)); $w.Write([uint32]$p.Length); $w.Write([uint32]$p.Length); $w.Write([byte[]]$p) }
    $w.Close()
}
function Write-Pcapng($file) {
    $fs = [IO.File]::Create($file); $w = New-Object IO.BinaryWriter $fs
    $w.Write((ConvertFrom-Hex '0a0d0d0a 1c000000 4d3c2b1a 0100 0000 ffffffffffffffff 1c000000'))
    $w.Write((ConvertFrom-Hex '01000000 20000000 f900 0000 ffff0000 0900 0100 07000000 0000 0000 20000000')); $i = 0   # 100 ns clock
    foreach ($p in $packets) {
        $pad = (4 - $p.Length % 4) % 4; $len = 32 + $p.Length + $pad
        $w.Write([uint32]6); $w.Write([uint32]$len); $w.Write([uint32]0); $w.Write([uint32]0); $w.Write([uint32](10000 * $i++)); $w.Write([uint32]$p.Length); $w.Write([uint32]$p.Length)
        $w.Write([byte[]]$p); if ($pad) { $w.Write((New-Object byte[] $pad)) }; $w.Write([uint32]$len)
    }
    $w.Close()
}
try {
    Write-Pcap "$dir\a.pcap"; Write-Pcapng "$dir\a.pcapng"
    foreach ($f in 'a.pcap', 'a.pcapng') {
        $r = @(& "$PSScriptRoot\Decode-Capture.ps1" "$dir\$f" 6>$null)
        $m = $r | ForEach-Object { $_.Meaning }
        Assert-That "$f row count" ($r.Count -eq 9)
        Assert-That "$f time of the volume write" ($r[1].Time -eq '0.003')
        Assert-That "$f speaker volume" ($m -contains 'monitor speaker volume = -20 dB')
        Assert-That "$f router" ($m -contains 'router, output 2? <- source 0x10 (mixer bus 3?)')
        Assert-That "$f stalled GET" (@($r | Where-Object { $_.Status -eq 'STALL' -and $_.Entity -eq '33' }).Count -eq 1)
        Assert-That "$f sample rate reply" ($m -contains 'clock 29 rate = 48000')
        Assert-That "$f mixer cell" ($m -contains 'mixer DAW 1 -> Main L = off')
        Assert-That "$f set interface" ($m -contains 'SET_INTERFACE 1 alt 1')
        Assert-That "$f button reports" (@($r | Where-Object Kind -eq 'REPORT').Count -eq 2)
        Assert-That "$f nothing of the other device or the audio" (-not ($r | Where-Object { $_.Data -match '^00 00 04|de ad' }))
        Assert-That "$f meters on request" (@(& "$PSScriptRoot\Decode-Capture.ps1" "$dir\$f" -IncludeMeters 6>$null | Where-Object Meaning -eq 'meters').Count -eq 1)
    }
    $packets = @($packets[0]); Write-Pcap "$dir\other.pcap"
    $refused = $false; try { & "$PSScriptRoot\Decode-Capture.ps1" "$dir\other.pcap" 6>$null } catch { $refused = $true }
    Assert-That 'capture without an iD14 is refused' $refused
} finally { Remove-Item -Recurse -Force $dir }
if ($script:failed) { "$script:failed failed"; exit 1 } else { 'all passed' }
