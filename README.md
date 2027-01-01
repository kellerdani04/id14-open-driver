# iD14 Open Driver

An open, user-mode Windows driver and mixer for the **Audient iD14 (first generation, "MkI")**
USB audio interface, for machines where the vendor driver and Windows' built-in USB audio driver
do not work reliably.

> **Unofficial.** Not made, endorsed or supported by Audient. "Audient" and "iD14" are trademarks
> of Audient Ltd. Use at your own risk.

> [!CAUTION]
> **Do not install any released version, or 0.3.0 built from this branch: they can crash Windows** (blue screen, bug
> check 0x139 in `USBXHCI.SYS`) while the iD14 is connected. If one is installed, unplug the iD14, uninstall
> *iD14 Open Driver* in Settings → Apps, and use Audient's original software. A fix is on the branch
> [`fix/winusb-isoch-crash`](https://github.com/kellerdani04/id14-open-driver/tree/fix/winusb-isoch-crash) but has not
> been tested on a card yet: [cause and status](https://github.com/kellerdani04/id14-open-driver/blob/fix/winusb-isoch-crash/docs/roadmap.md#the-crash-up-to-030).

*Magyar összefoglaló lent: [Magyarul](#magyarul).*

![Setup wizard](docs/setup-1.png)

## Why

On some Windows 11 machines the iD14 MkI keeps disappearing, and Windows' in-box `usbaudio2.sys`
hangs while starting the card (bug check 0x9F on shutdown). This project avoids kernel audio
drivers entirely:

```
 Windows apps ──► "CABLE Input" (VB-Audio Virtual Cable) ──► CABLE Output
                                                                │ WASAPI capture
 ┌──────────────────────── ID14.Service (runs as LocalSystem) ──▼──────────────┐
 │  async resampler (32-tap sinc, PI clock tracking) ──► USB isochronous OUT    │
 │  mixer / monitor / clock control ──► USB class requests                      │
 └──────────────────────────────┬──────────────────────────────────────────────┘
                                │ WinUSB (Microsoft's signed winusb.sys)
                          Audient iD14 MkI  ◄── named pipe ──  iD14 mixer panel

 iD14 inputs ──► USB isochronous IN ──► ID14.Service ──► "Hi-Fi Cable Input" ──► recording apps
 DAW (ASIO) ◄──► iD14Asio64/32.dll ◄── shared memory, card clock ──► ID14.Service
```

* `driver/id14.inf` binds Microsoft's own **WinUSB** to the card's audio function
  (`USB\VID_2708&PID_0002&MI_00`). No custom kernel code.
* **ID14.Service** talks USB Audio Class 2 to the card from user mode: the 14×4 mixer, monitor
  section, sample rate and clock, metering, and continuous playback with the card's asynchronous
  feedback.
* **ASIO driver** (`src/ID14.Asio`, native C++, 64- and 32-bit): "iD14 Open Driver" in any ASIO
  host. 10 inputs (Mic 1–2, Optical 1–8), 4 outputs (DAW 1–4, mixed with Windows sound), buffers
  32–2048, 44.1–96 kHz. It runs on the card's own clock through the service, so no resampling.
  Written from public descriptions of the ASIO interface; no Steinberg SDK code is included.
* **Recording into Windows:** the card's inputs are played into a VB-Audio virtual cable
  (Hi-Fi Cable, or CABLE-A…D), whose output apps then record from.
* **iD14 mixer** (the panel) is modelled on Audient's original iD app (manual v1.1): channel
  strips with cue sends, link, solo/cut, phase, tape labels, the monitor section, system settings,
  presets and keyboard shortcuts. It lives in the notification area.

## Status (0.3.0, test version)

**New in 0.3.0 and not tried on a card yet:** headphone level and mute, output routing, cue solo, iD button modes,
+10 dB boost, ADAT / S/PDIF, external talkback microphone, and a mono mix of both mics for recording apps. The card's
requests were captured from the original software ([docs/protocol.md](docs/protocol.md)); `tools/ProtocolTest` checks
that the program writes the same bytes. Do not go back to 0.2.2
if this one fails: it has the same crash. Use the original software instead.

0.2.2 was tested on one machine: iD14 MkI firmware 1.11, Windows 11 (build 26100) with Memory Integrity on.

| Works in 0.2.2 | Not yet |
| --- | --- |
| Driver binding, card stays connected | Mic 2 was silent on the recording path in 0.2.2 (fine in the mixer); 0.3.0 may cure it |
| Mixer: 4 DAW + 2 mic/line + 8 optical inputs into main and cue mixes | ScrollControl mode of the iD button: the card's reports are not read |
| ASIO: 10 in / 4 out, tested with the included test host | Testing in real DAWs |
| Recording into Windows via a VB-Audio cable | Optical clock with a real signal |
| Monitor: speaker level (follows the front knob), cut, dim, mono, mono + polarity, talkback | |
| Sample rate 44.1 / 48 / 88.2 / 96 kHz, clock source, phase per input | |
| Meters | |
| Windows sound → iD14 (via VB-CABLE), Windows volume and mute | Other models (MkII, iD4, iD24) |

The uninstaller's driver removal has not been exercised end to end yet.

## Install

**Not recommended at the moment, see the warning at the top.** The steps are kept for a fixed version.

1. Download `iD14-OpenDriver-Setup-<version>.exe` from
   [Releases](https://github.com/kellerdani04/id14-open-driver/releases) and run it (needs
   administrator rights). It is self-contained: no .NET install needed.
2. For Windows sound, install the free [VB-Audio Virtual Cable](https://vb-audio.com/Cable/)
   (not bundled; it has its own license), then pick **CABLE Input (VB-Audio Virtual Cable)** as the
   output device in Windows Sound settings.
3. Optional, for recording in non-ASIO apps: install
   [VB-Audio Hi-Fi Cable](https://vb-audio.com/Cable/) and record from **Hi-Fi Cable Output**.
   ASIO programs need nothing extra: pick **iD14 Open Driver**.
   Keep **CABLE Input** as the Windows output: the Hi-Fi Cable carries the iD14's inputs, and
   choosing it as the output makes music play at the wrong pitch and stutter.
4. Unplug and replug the iD14 once.

The driver catalog is signed **on your PC during setup** with a fresh certificate whose private
key is deleted immediately, so no shared certificate is ever trusted on your machine. Setup logs
to `%ProgramData%\iD14 Open Driver\setup.log`; the service logs to `service.log` next to it.

Quiet install: `Setup.exe /quiet [/dir=PATH] [/noautostart] [/desktop]`.

## Uninstall

Settings → Apps → *iD14 Open Driver* → Uninstall. **Unplug the iD14 first**: without this driver
Windows falls back to its built-in USB audio driver for the card. Mixer settings and presets are
kept.

## Build

Requirements: Windows 10/11 x64, .NET 10 SDK, Visual Studio (C++ desktop workload) for the ASIO
DLLs.

```powershell
dotnet build src\ID14.slnx          # everything
.\build-installer.ps1               # out\iD14-OpenDriver-Setup-<version>.exe
.\build-installer.ps1 -AsioFrom DIR # the same without Visual Studio, with ready-made ASIO DLLs
```

Projects: `ID14.Core` (USB, protocol, mixer model, streaming), `ID14.Service`, `ID14.Panel`,
`ID14.Setup` (wizard and uninstaller), `ID14.Asio` (ASIO driver), `ID14.Probe` (developer tool),
`tools/ProtocolTest` (compares the writes with the original's, no card needed), `tools/ToneTest`, `tools/AsioTest` (loads the ASIO driver like a DAW and checks the stream).

## Notes for developers

* **Be gentle with the control interface.** Bursts of thousands of requests lock up the card's
  control plane (every request stalls until a USB reset). The service polls lightly, detects the
  lock-up and resets the card itself. `ID14.Probe scan` only runs with `--unsafe`.
* The mixer unit (entity 0x3C) numbers its inputs **physical 1–10 first, then DAW 1–4**; the
  router uses the opposite order. See `Protocol.HwMixerInput`.
* Playback: interface 1 alt 1, isochronous OUT 0x01 (24-bit in 4-byte slots, 4 channels),
  feedback IN 0x81 (16.16 frames per microframe); one 1 ms transfer per frame, 16 in flight.
* Capture: interface 2 alt 1, isochronous IN 0x82 (10 channels, 24-bit in 4-byte slots).
  WinUSB refuses to change an alternate setting while any isochronous transfer of the function is
  in flight (ERROR_BUSY), so both are selected before either stream starts.

## Credits

Protocol knowledge was cross-checked against two MIT-licensed projects for other Audient models:
[BiD](https://github.com/baakhoff/BiD) and [monix](https://github.com/sKuhLight/monix).
The feature set follows Audient's public iD14 and iD software manuals. Virtual audio devices by
[VB-Audio](https://vb-audio.com/) (donationware, installed separately). ASIO is a trademark of
Steinberg Media Technologies GmbH.

## License

MIT, see [LICENSE](LICENSE).

---

## Magyarul

Nyílt, felhasználói módban futó Windows-illesztő és keverő az **Audient iD14 (első generáció, MkI)**
hangkártyához, azokra a gépekre, ahol a gyári és a Windows beépített illesztője nem működik
megbízhatóan. Nem hivatalos, az Audienthez nincs köze.

> **Figyelem: egyik kiadott verziót se telepítsd, és a 0.3.0-t se, mert összeomlaszthatják a Windowst** (kék halál,
> 0x139), amíg az iD14 csatlakoztatva van. Ha már telepítetted, húzd ki a kártyát, távolítsd el az *iD14 Open Driver*
> programot (Beállítások → Alkalmazások), és használd az Audient eredeti szoftverét. A javítás a
> `fix/winusb-isoch-crash` ágon van, de kártyával még nincs kipróbálva.

**Telepítés (majd a javított verzióhoz):** töltsd le a `iD14-OpenDriver-Setup-<verzió>.exe` fájlt a
[Releases](https://github.com/kellerdani04/id14-open-driver/releases) oldalról, és futtasd. A
Windows hangjához telepítsd az ingyenes [VB-Audio Virtual Cable](https://vb-audio.com/Cable/)
programot, és állítsd be kimenetnek a **CABLE Input (VB-Audio Virtual Cable)** eszközt. Utána húzd
ki és dugd vissza a kártyát. A Windows kimenete mindig a **CABLE Input** legyen, ne a Hi-Fi Cable
(azon a kártya bemenetei mennek; kimenetnek választva elhangolódik és szaggat a zene).

**Ami működik:** a kártya stabilan csatlakozik, a teljes keverő, a monitor szekció, mintavételi
frekvencia, órajel, szintmérők, a Windows hangja és hangereje, **ASIO** (a DAW-ban válaszd az
„iD14 Open Driver” eszközt: 10 bemenet, 4 kimenet), és felvétel a Windowsba a VB-Audio Hi-Fi Cable
eszközön keresztül. **Új a 0.3.0 tesztverzióban, kártyán még nincs kipróbálva:** fejhallgató hangereje és
némítása, kimenetek útválasztása, cue solo, iD gomb módok, +10 dB, ADAT / S/PDIF, külső talkback
mikrofon, és a két mikrofon monó felvétele. A 0.2.2-re se térj vissza: abban is benne van az
összeomlás, és a Mic 2 felvételi
csatornája néma volt.

**Eltávolítás:** Beállítások → Alkalmazások → *iD14 Open Driver*. Előtte húzd ki a kártyát.
