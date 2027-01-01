# iD14 MkI USB protocol

Work in progress. Every statement carries its source:

- **[D]** read from the card's own USB descriptors (firmware 1.11, 2026-12-30, `tools/Capture/Read-UsbDescriptors.ps1`)
- **[H]** seen on the hardware with iD14 Open Driver
- **[C]** seen in a capture of the original software: iD 4.4.2, driver 5.5.1, firmware 1.11, 2027-01-01
- **[?]** assumption, or taken from projects for other Audient models

## Device [D]

`2708:0002`, bcdDevice 1.11, high speed, one configuration (532 bytes).

| Interface | Function |
| --- | --- |
| 0 | AudioControl (UAC2), no interrupt endpoint: the card does not announce changes, they must be polled |
| 1 alt 1 | OUT 0x01, 4 ch, 24 bit in 4 bytes, max 208 bytes; feedback IN 0x81 |
| 1 alt 2 | OUT 0x01, 4 ch, 16 bit in 2 bytes, max 104 bytes; feedback IN 0x81 |
| 2 alt 1 | IN 0x82, 10 ch, 24 bit in 4 bytes, max 520 bytes |
| 3 | DFU 1.1 (do not touch) |
| 4 | HID, IN 0x84, max 64 bytes, 52-byte report descriptor; Windows sees a mouse |

## Signal path [D]

```
USB OUT  IT 02 (4) --------------+--------------------> router 33
inputs   IT 01 (10) -+-----------|--------------------> router 33
                     |           +-> XU 32 (14) -> mixer 3c (14x4) -> FU 0c (4) -+-> router 33
                     +-----------^                                               +-> XU 36 (6) -> router 33
                     |                                                           +-> XU 37 (2) -> router 33
                     +-> FU 0b (10) -> OT 16 (USB IN)
router 33 (4) -> FU 0a (4) -> OT 14 (outputs)
```

Clock selector 0x28: pin 1 = 0x29 internal (rate and validity controls), 2 = 0x2a S/PDIF, 3 = 0x2b ADAT
(names from the string descriptors).

## Requests

SET `21 01`, GET `A1 01` (CUR), `A1 02` (RANGE), `A1 03` (MEM);
wValue = selector << 8 | channel, wIndex = entity << 8 | 0. Levels: int16, 1/256 dB, 0x8000 = off [H].

| Entity | Selector | Channel | Data | Meaning | Source |
| --- | --- | --- | --- | --- | --- |
| 0x01 | 0x00 | 0 | 4 bytes | optical format: 0 = ADAT, 1 = S/PDIF | C |
| 0x0a | 0x01 | 3, 4 | 1 byte | headphone mute | C |
| 0x0a | 0x02 | 3, 4 | int16 | headphone level, follows the knob on the card (0x8000 = off); the original only reads it, on channel 3, so writing it is an assumption | C, ? |
| 0x0b | 0x0b | 1-10 | int16 | +10 dB boost: `00 0a` = on, `00 00` = off; GET stalls | C |
| 0x0b | 0x0d | 1-10 | 1 byte | phase invert | D, H |
| 0x0c | 0x02 | 1-4 | int16 | bus masters Main L/R, Cue L/R | D, H |
| 0x28 | 0x01 | 0 | 1 byte | clock source pin | D, H |
| 0x29 | 0x01 | 0 | uint32 | sample rate in Hz | D, H |
| 0x29-0x2b | 0x02 | 0 | 1 byte | clock valid | ? for 0x2a/0x2b: no controls declared |
| 0x33 | 0x06 | 0-3 | 1 byte | router source for each output (see below) | C |
| 0x36 | 0x00, 0x03, 0x04, 0x05 | 0 | 1 byte | mono, polarity, cut, dim | H, C |
| 0x36 | 0x01 | 0 | 1 byte | mono mode: 0 = centre, 1 = left, 2 = right | C |
| 0x36 | 0x06 | 0 | int16 | dim level | C |
| 0x36 | 0x07 | 0 | 1 byte | talkback on | C |
| 0x36 | 0x08 | 0 | 1 byte | talkback source, a router code: 4 = Mic 1, 5 = Mic 2, 6 = Digi 1, 3 = DAW 4 (external microphone), 0xff = none | C |
| 0x36 | 0x10 | 0 | 2 bytes | iD button: number of the selector it toggles (0 mono, 3 mono + polarity, 5 dim, 7 talkback), `ff ff` = ScrollControl | C |
| 0x36 | 0x15 | 0 | 1 byte | cue solo on the speakers; the router is not touched | C |
| 0x36 | 0x12 | 0 | int16 | speaker volume, follows the front knob | H |
| 0x37 | ? | ? | ? | extension code 2: main mix path of the headphones (router 0x18/0x19); no request to it was seen | D, C |
| 0x3c | 0x01 | input*4+output | int16 | mixer cell; inputs Mic 1-2, Opt 1-8, DAW 1-4 | H |
| 0x3c | MEM | 0 | block | meters | H |

## Router source codes

The router has 26 input channels, in pin order [D]. The code is the index: all six codes captured fit it [C].

| Code | Source |
| --- | --- |
| 0x00-0x03 | DAW 1-4 (not captured as an output source: the original warns that DAW THRU has no volume control) |
| 0x04-0x0d | inputs 1-10 |
| 0x0e-0x11 | bus masters Main L/R, Cue L/R; **0x10/0x11 = cue mix**, on either output pair [C] |
| 0x12-0x17 | monitor section outputs 1-6; **0x14/0x15 = main mix on the speakers** [C] |
| 0x18-0x19 | unit 0x37 outputs 1-2 = **main mix on the headphones** [C] |

MixiD's iD14 table uses 0x19-0x1e. Most of that lies outside this range, so it probably belongs to the
MkII and **must not** be used here.

## Behaviour of the original [C]

- **Nothing is written at start-up or while idle.** It polls every control of 0x36 that it shows, the headphone
  mute and level, the clocks and the meters, about 100 times a second. There is no start-up write that would explain
  the silent Mic 2. (The capture began after the app had started; plug-in itself is not captured yet.)
- **Pan law:** linear, -6 dB each side in the centre. Fader at -1 dB, panned right: L -15.67, R -2.76 dB.
- **Talkback source:** the channel is taken out of the main mix and sent to both cue sides at -6 dB.
- **Sample rate:** both streaming interfaces to alt 0, the rate written twice 25 ms apart, then alt 1 again.
- **Optical clock without a signal:** the app shows it as chosen, but no selector write is sent.
- Muting a channel writes "off" to all four of its cells.

## Knob and buttons on the card [C]

The card acts on its own; the PC only sees the changed values when it polls. Nothing arrives on the HID endpoint
with the iD button set to Mono.

- The speaker and headphone buttons choose what the knob controls; the choice itself was not seen in any polled value.
- Turning the knob moves the selected output's level, from 0x8000 (off) upwards: speakers 0x36 / 0x12, headphones
  0x0a / 0x02 channel 3.
- The original's on-screen knob follows the speakers only; the headphone level is read but not shown (seen by the user).
- Pressing the knob mutes the selected output: speakers 0x36 / 0x04, headphones 0x0a / 0x01 channel 3.
- The iD button switches the selector it was given (0x36 / 0x10). Mono: 0x36 / 0x00 switches on each press.

## Still to be captured

The HID reports in ScrollControl mode, DAW THRU, the optical clock with a real signal, and plug-in.
