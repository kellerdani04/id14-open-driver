# Goal and missing features

**Goal:** everything the original iD14 MkI software does, on Windows 11 with **Memory Integrity (HVCI)
switched on**. The user must never have to turn it off.

## Memory Integrity rules

- No kernel code of our own. The card is bound to Microsoft's `winusb.sys`; everything else is user mode.
  0.2.x already works this way and was tested with Memory Integrity on (see the README).
- No test signing, and no instruction that asks the user to weaken a Windows protection.
- Windows sound and recording go through VB-Audio cables. They are third-party kernel drivers, so check
  them with Memory Integrity on whenever a new version is recommended. ASIO does not need them.

## Compared with the original

Captured on 2027-01-01 and written into the code the same day. **None of it has run on a card yet**: it has to be
tried on a PC the user agrees to use.

| Feature | In the code | Still open |
| --- | --- | --- |
| Output routing (main / cue / DAW) | yes; the headphones take the main mix from 0x18/0x19, not from the speakers' 0x14/0x15 | DAW THRU codes follow from the descriptor, not captured |
| Cue solo | yes, its own switch (0x36 / 0x15) | |
| Headphone level and mute | yes | the original never writes the level, so writing it has to be tried on a card |
| +10 dB boost | yes, no longer depends on GET_RANGE | |
| Optical format | yes | |
| Optical clock | pin 3 for ADAT, pin 2 for S/PDIF (from the descriptor) | needs a real optical signal |
| iD button modes | yes; the card switches by itself, the program follows by polling | ScrollControl not captured |
| Pan law | now linear like the original (-6 dB in the centre, was -3 dB) | |
| External talkback microphone | yes: `TalkbackBridge` plays a Windows input into DAW 4, as the original does; cue at -6 dB | |
| Requests at plug-in | the original writes nothing while it runs | capture of a plug-in |
## Known problems, from the earlier sessions

- **Mic 2 silent when recording.** Capture slot 1 was exactly zero (-180 dB) until input gain 0 was written
  to channel 2 (SET 0x0b, selector 0x0b, data `00 00`); then a -95 dB noise floor appeared. Not checked
  with real sound, and the handoff suspects a power cycle instead. The original was not seen to write anything at
  start-up. The program now writes the boost value (0 or +10 dB) on every connect, which may cure this as well.
- **Recording in ordinary apps can be silent.** `RecordBridge` puts Mic 1 on the left and Mic 2 on the
  right of the cable, so an app that reads only the left channel never hears Mic 2. Since 0.3.0 the System panel
  can put both mics on both sides (MONO MIX). The two ends of Hi-Fi Cable at different rates (seen: 48000 / 44100) is the other suspect.
- **Do not go back to:** matching the system cable by `Contains("CABLE Output")` (it caught Hi-Fi Cable and
  shifted the pitch), or capturing only while an ASIO client is open (tried and dropped).

- **ASIO output latency is not always what the DAW is told** (found by reading and simulation, older than 0.3.1).
  After a start the cushion can settle up to two buffers shorter than `getLatencies` says, and after a playback
  stall it stays longer until the DAW restarts the driver. Overdubs can land a few ms off. Idea: `Reprime()` at the
  first commit after `Resync()`, and again when the cushion has grown well past its target.

## The crash up to 0.3.0

Windows stopped with bug check 0x139, parameter 1 = 0xA, in `USBXHCI.SYS`.

**Cause.** Playback sent one millisecond of audio per USB frame. At 48 kHz that is 768 bytes, which WinUSB cuts into 4
of the frame's 8 packets and leaves the rest out. When such a frame reached `USBXHCI.SYS` too late, it wrote a "late"
status for packets that did not exist, past the end of the request.

**Evidence.**
- In all six crash dumps the processor was about to call a function whose address read `0xC0050000`. That is the
  status code `USBD_STATUS_ISO_NOT_ACCESSED_LATE`, written over the pointer.
- At 96 kHz the audio happens to need all 8 packets. The logs hold more than 7.7 hours at 96 kHz, with late transfers and
  no crash, and about five and a half minutes at 48 kHz, ending in the crashes. 0.2.3 was blamed first because the rate
  was switched to 48 kHz 38 seconds after it was installed.
- Another WinUSB project describes the same overrun:
  [thufur 84e16c9](https://github.com/zhs852/thufur/commit/84e16c948715e714387f5414c7b25227390e9850).
  Microsoft does not document it.

**Change in 0.3.1.** Every transfer fills all 8 packets (104 audio frames); the rate is met by the distance between
transfers (`FullFramePacer`). `IsochPipe` no longer accepts a length, so a partly filled frame cannot be sent.
`tools/StreamSafetyTest` checks the schedule without a card.

**Still open: nothing of this has run on a card.** Audio now arrives in bursts of 104 frames every 2 to 3 ms at
44.1 and 48 kHz. If the card's own buffer is too small for that, the sound will crackle; 96 kHz is closest to the old
pattern, so try it first. Use a PC where a crash does no harm.

**Setup.** 0.3.0 deleted the driver package it had just added when the card was unplugged. 0.3.1 removes only the other
copies and reports an error if the package is missing afterwards.
