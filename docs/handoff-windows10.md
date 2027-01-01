# Handoff: observing the original iD14 MkI driver on a Windows 10 PC

Written 2026-12-30 for the Claude session that continues this work on another machine. The user
speaks Hungarian; answer in Hungarian.

## Goal

The user wants a full replacement for the original Audient iD14 (first generation) driver and
software: front knob as volume, working buttons, microphones as inputs, cue master, headphones,
ASIO. The step for this machine: install the **original** driver on a real Windows 10 PC, watch what
it sends to the card, and write that down as a protocol description.

## Rules

- **Nothing experimental on this PC.** Install only the original signed driver and the capture tool.
  Do not install iD14 Open Driver or bind WinUSB here: a test build crashed the user's other PC.
- **Install the original driver first, plug the card in afterwards.** On the Windows 11 PC,
  Microsoft's `usbaudio2.sys` hung while starting this card (bug check 0x9F at shutdown).
- The driver's licence forbids decompiling and disassembling it. Work from observed USB traffic and
  from how the app behaves, not from its code.
- The user approves UAC prompts, licence terms and downloads. Ask before publishing anything.
- Captures can contain microphone audio and other USB devices (keyboards). Capture only the iD14,
  keep raw captures off GitHub, and publish only the decoded control requests.
- Control requests: never sweep GETs. Thousands in a burst lock the card up until it is replugged.

## The card

USB `2708:0002`, firmware 1.11, USB Audio Class 2, high speed. Interfaces: MI_00 audio, MI_03 DFU,
MI_04 HID (appears as a mouse: the iD button's ScrollControl mode).

- Playback: interface 1 alt 1, isochronous OUT 0x01, 4 channels, 24-bit in 4 bytes; feedback IN 0x81.
- Recording: interface 2 alt 1, isochronous IN 0x82, 10 channels (Mic 1-2, optical 1-8), max packet 520.
- Control requests are UAC2 class requests (0x21 / 0xA1) to interface 0. The entity map and the known
  selectors are in `src/ID14.Core/Protocol.cs`.
- Signal path: inputs IT 0x01 go to the mixer 0x3c directly, but to USB through feature unit 0x0b.
  Mixer outputs (Main L/R, Cue L/R) -> 0x0c (masters) -> router 0x33 (4 outputs) -> 0x0a -> outputs.

| Known, confirmed | Unknown: look for these in the captures |
| --- | --- |
| Mixer cells 0x3c, meters (GET_MEM), input order: physical 0-9, then DAW 1-4 | Router 0x33 codes for headphones and speakers (GET stalls) |
| Monitor section 0x36: volume follows the front knob, cut, dim, mono, polarity | Headphone level (0x0a channels 3/4 read 0x8000 = off; a guess) |
| Sample rate on clock 0x29, clock selector 0x28 | How the iD button and other buttons report and are configured |
| Phase, 0x0b selector 0x0d | Input gain / +10 dB boost, 0x0b selector 0x0b (GET stalls, SET is accepted) |
| Cue master volume writes land in 0x0c channels 3/4 | Whether the cue mix is routed to the headphones |
| | Requests sent at app start and at stream start |

## Findings and open problems

- **Mic 2** was digitally silent on the recording endpoint while its mixer meter moved. It came back
  later and then worked for days. Most likely a power cycle cured it; not proven. Check whether the
  original driver sends an initialisation that would prevent it.
- **Superseded, see "The crash up to 0.3.0" in `roadmap.md`:** the crash below is in 0.2.2 and 0.3.0 as well.
- **Version 0.2.2 (current release)** ran for ten days with no unexpected restart in the event log.
- **Version 0.2.3 (never released)** was followed by four unexpected restarts within 90 minutes, two
  recorded as bug check 0x139 (first parameter 0xA). It changed two things: recording reads scheduled
  with `WinUsb_ReadIsochPipe` at explicit frames, and feeding VB-Audio Hi-Fi Cable in WASAPI exclusive
  mode. Which one is at fault is unknown. Do not reuse either before the crash dumps are analysed.
- Hi-Fi Cable crackles when its two ends run at different sample rates; 0.2.2 does not handle this.
- 0.2.2 loses short pieces of recording: one failed read with the ASAP scheduling takes others with it.

## Plan

1. Check that the PC is Windows 10 x64 and make a restore point.
2. Install the original driver: `Audient_iD_v4.0.3_setup.exe` (Thesycon, 2018-09-26, signed). It holds
   a Windows 10 x64 driver whose INF lists `USB\VID_2708&PID_0002`. Then connect the card.
3. Check that sound, both microphones, knob, buttons and headphones work with it. This is the
   reference for "working".
4. Install Wireshark with USBPcap (restart needed) and select only the hub port with the iD14.
5. Make one short capture per action and note the time of each: plugging in; starting the iD app;
   starting playback; starting a recording; each control in turn (cue master, cue sends, headphone and
   speaker level, routing, boost, phase, talkback, dim, mono, each iD button mode, sample rate, clock,
   ADAT/SPDIF); turning the knob; pressing each button.
6. Decode with a filter such as `usb.idVendor == 0x2708 || usb.setup.bRequest` and tabulate entity,
   selector, channel, data and meaning. Repeat every action once to confirm it.
7. Write the result to `docs/protocol.md`. Implementing it comes afterwards, step by step, tested on a
   machine the user agrees to use, not with the output path of 0.2.2: it crashes
   Windows at 48 kHz (see `roadmap.md`).

## Status on the Windows 10 PC, 2026-12-30

- The PC has `Audient Control Software V2.1.1.exe` (validly signed by Audient), not the v4.0.3 named above.
  It installs "Audient USB Audio Driver v5.5.3". Whether that version supports the MkI is not known yet.
- Its first run at 11:59 failed. The card was plugged in, `usbaudio2.sys` hung while starting it (device
  install timed out after 4 minutes), and the driver setup gave up with exit code 9, "PNP INSTALLATION IS
  PENDING". Nothing was installed. This is the hang known from the Windows 11 PC.
- Way out: close setup, unplug the card, restart Windows (updates are waiting for one too), run setup
  with the card unplugged, then plug it in.
- `tools/Capture/Decode-Capture.ps1` turns captures into a table; `docs/protocol.md` collects the results.

### Update, 2027-01-01

- **V2.1.1 is for MK3 devices only** and does not recognise the MkI. Use **iD v4.4.2** (driver 5.5.1), which does.
- Both Visual C++ runtimes are needed first: x64 for the launcher, x86 or setup ends with error 1603.
- Install with the card unplugged. Afterwards the card runs on `audientusbaudio` without hanging.
- The app starts in the notification area without a window; click its iD icon.
- `tools/Capture/Start-Capture.ps1` records the iD14 only and drops the audio. The software side is captured
  (`docs/protocol.md`); so are the knob and buttons on the card. DAW THRU, ScrollControl and plug-in are not.
