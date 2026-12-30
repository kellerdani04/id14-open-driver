# Goal and missing features

**Goal:** everything the original iD14 MkI software does, on Windows 11 with **Memory Integrity (HVCI)
switched on**. The user must never have to turn it off.

## Memory Integrity rules

- No kernel code of our own. The card is bound to Microsoft's `winusb.sys`; everything else is user mode.
  0.2.x already works this way and was tested with Memory Integrity on (see the README).
- No test signing, and no instruction that asks the user to weaken a Windows protection.
- Windows sound and recording go through VB-Audio cables. They are third-party kernel drivers, so check
  them with Memory Integrity on whenever a new version is recommended. ASIO does not need them.

## Missing compared with the original

| Feature | In the code today | What the original's USB traffic must show |
| --- | --- | --- |
| Output routing (speakers, headphones: main / cue / DAW) | panel and `StateCompiler` ready, switched off by `RouterCodes.Verified` | source code per output for each choice |
| Cue solo on the speakers | ready, needs routing | same as above |
| Headphone level and mute | panel controls disabled (`Cap.Phones`), no request written | entity, selector, channel |
| +10 dB boost | written only if GET_RANGE answers, which it does not on 1.11 | the values written for on and off |
| Optical format ADAT / S/PDIF | panel control disabled (`Cap.OpticalFormat`) | whether it is the clock selector pin (2 = S/PDIF, 3 = ADAT) or another request |
| iD button modes | panel control disabled (`Cap.IdButton`) | request per mode, and the HID reports |
| Cue master | written to 0x0c channels 3/4 | confirmation that the headphones follow it |
| Start-up sequence | none | requests at plug-in, app start, stream start (possible cure for the silent Mic 2) |

`StateCompiler` always selects clock pin 2 for the optical clock. By the card's own descriptors pin 2 is
S/PDIF and pin 3 is ADAT, so an ADAT clock probably cannot be selected today.

Each item is switched on only after its request was seen in a capture and repeated once.

## Known problems, from the earlier sessions

- **Mic 2 silent when recording.** Capture slot 1 was exactly zero (-180 dB) until input gain 0 was written
  to channel 2 (SET 0x0b, selector 0x0b, data `00 00`); then a -95 dB noise floor appeared. Not checked
  with real sound, and the handoff suspects a power cycle instead. The program never writes this value on
  firmware 1.11, because it only does so when GET_RANGE answers and there the GET stalls. If the original
  driver writes the input gain at start-up, that is the fix.
- **Recording in ordinary apps can be silent.** `RecordBridge` puts Mic 1 on the left and Mic 2 on the
  right of the cable, so an app that reads only the left channel never hears Mic 2: a mono-mix option is
  needed. The two ends of Hi-Fi Cable at different rates (seen: 48000 / 44100) is the other suspect.
- **Do not go back to:** matching the system cable by `Contains("CABLE Output")` (it caught Hi-Fi Cable and
  shifted the pitch), or capturing only while an ASIO client is open (tried and dropped).