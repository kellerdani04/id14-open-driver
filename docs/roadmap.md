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
