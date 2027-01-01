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