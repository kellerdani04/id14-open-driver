# iD14 Open Driver

An open, user-mode Windows driver and mixer for the **Audient iD14 (first generation, "MkI")**
USB audio interface, for machines where the vendor driver and Windows' built-in USB audio driver
do not work reliably.

> **Unofficial.** Not made, endorsed or supported by Audient. "Audient" and "iD14" are trademarks
> of Audient Ltd. Use at your own risk.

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
```

* `driver/id14.inf` binds Microsoft's own **WinUSB** to the card's audio function
  (`USB\VID_2708&PID_0002&MI_00`). No custom kernel code.
* **ID14.Service** talks USB Audio Class 2 to the card from user mode: the 14×4 mixer, monitor
  section, sample rate and clock, metering, and continuous playback with the card's asynchronous
  feedback.
* **iD14 mixer** (the panel) is modelled on Audient's original iD app (manual v1.1): channel
  strips with cue sends, link, solo/cut, phase, tape labels, the monitor section, system settings,
  presets and keyboard shortcuts. It lives in the notification area.

## Status (0.1.0)

Tested on one machine: iD14 MkI firmware 1.11, Windows 11 (build 26100) with Memory Integrity on.

| Works | Not yet |
| --- | --- |
| Driver binding, card stays connected | Recording (card inputs into Windows) |
| Mixer: 4 DAW + 2 mic/line + 8 optical inputs into main and cue mixes | ASIO driver |
| Monitor: speaker level (follows the front knob), cut, dim, mono, mono + polarity, talkback | Headphone level, iD-button modes |
| Sample rate 44.1 / 48 / 88.2 / 96 kHz, clock source, phase per input | Output routing (code exists, unverified) |
| Meters | +10 dB boost (firmware 1.11 does not expose it) |
| Windows sound → iD14 (via VB-CABLE), clock drift corrected | Other models (MkII, iD4, iD24) |

The uninstaller's driver removal has not been exercised end to end yet.

## Install

1. Download `iD14-OpenDriver-Setup-<version>.exe` from
   [Releases](https://github.com/kellerdani04/id14-open-driver/releases) and run it (needs
   administrator rights). It is self-contained: no .NET install needed.
2. For Windows sound, install the free [VB-Audio Virtual Cable](https://vb-audio.com/Cable/)
   (not bundled; it has its own license), then pick **CABLE Input (VB-Audio Virtual Cable)** as the
   output device in Windows Sound settings.
3. Unplug and replug the iD14 once.

The driver catalog is signed **on your PC during setup** with a fresh certificate whose private
key is deleted immediately, so no shared certificate is ever trusted on your machine. Setup logs
to `%ProgramData%\iD14 Open Driver\setup.log`; the service logs to `service.log` next to it.

Quiet install: `Setup.exe /quiet [/dir=PATH] [/noautostart] [/desktop]`.

## Uninstall

Settings → Apps → *iD14 Open Driver* → Uninstall. **Unplug the iD14 first**: without this driver
Windows falls back to its built-in USB audio driver for the card. Mixer settings and presets are
kept.

## Build

Requirements: Windows 10/11 x64, .NET 10 SDK.

```powershell
dotnet build src\ID14.slnx          # everything
.\build-installer.ps1               # out\iD14-OpenDriver-Setup-<version>.exe
```

Projects: `ID14.Core` (USB, protocol, mixer model, streaming), `ID14.Service`, `ID14.Panel`,
`ID14.Setup` (wizard and uninstaller), `ID14.Probe` (developer tool), `tools/ToneTest`.

## Notes for developers

* **Be gentle with the control interface.** Bursts of thousands of requests lock up the card's
  control plane (every request stalls until a USB reset). The service polls lightly, detects the
  lock-up and resets the card itself. `ID14.Probe scan` only runs with `--unsafe`.
* The mixer unit (entity 0x3C) numbers its inputs **physical 1–10 first, then DAW 1–4**; the
  router uses the opposite order. See `Protocol.HwMixerInput`.
* Playback: interface 1 alt 1, isochronous OUT 0x01 (24-bit in 4-byte slots, 4 channels),
  feedback IN 0x81 (16.16 frames per microframe); one 1 ms transfer per frame, 16 in flight.

## Credits

Protocol knowledge was cross-checked against two MIT-licensed projects for other Audient models:
[BiD](https://github.com/baakhoff/BiD) and [monix](https://github.com/sKuhLight/monix).
The feature set follows Audient's public iD14 and iD software manuals.

## License

MIT, see [LICENSE](LICENSE).

---

## Magyarul

Nyílt, felhasználói módban futó Windows-illesztő és keverő az **Audient iD14 (első generáció, MkI)**
hangkártyához, azokra a gépekre, ahol a gyári és a Windows beépített illesztője nem működik
megbízhatóan. Nem hivatalos, az Audienthez nincs köze.

**Telepítés:** töltsd le a `iD14-OpenDriver-Setup-<verzió>.exe` fájlt a
[Releases](https://github.com/kellerdani04/id14-open-driver/releases) oldalról, és futtasd. A
Windows hangjához telepítsd az ingyenes [VB-Audio Virtual Cable](https://vb-audio.com/Cable/)
programot, és állítsd be kimenetnek a **CABLE Input (VB-Audio Virtual Cable)** eszközt. Utána húzd
ki és dugd vissza a kártyát.

**Ami működik:** a kártya stabilan csatlakozik, a teljes keverő, a monitor szekció, mintavételi
frekvencia, órajel, szintmérők, és a Windows hangja szól a kártyán. **Ami még nincs:** felvétel
(a kártya bemenetei a Windowsba), ASIO, fejhallgató-hangerő, iD gomb módok.

**Eltávolítás:** Beállítások → Alkalmazások → *iD14 Open Driver*. Előtte húzd ki a kártyát.
