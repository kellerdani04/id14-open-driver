# iD14 MkI USB protocol

Work in progress. Every statement carries its source:

- **[D]** read from the card's own USB descriptors (firmware 1.11, 2026-12-30, `tools/Capture/Read-UsbDescriptors.ps1`)
- **[H]** seen on the hardware with iD14 Open Driver
- **[C]** seen in a capture of the original driver (none yet)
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
| 0x0a | - | 1-4 | - | output unit; its descriptor declares **no** controls | D |
| 0x0b | 0x0b | 1-10 | int16 | input gain, declared read/write on all ten inputs; GET stalls, SET accepted | D, H |
| 0x0b | 0x0d | 1-10 | 1 byte | phase invert | D, H |
| 0x0c | 0x02 | 1-4 | int16 | bus masters Main L/R, Cue L/R | D, H |
| 0x28 | 0x01 | 0 | 1 byte | clock source pin | D, H |
| 0x29 | 0x01 | 0 | uint32 | sample rate in Hz | D, H |
| 0x29-0x2b | 0x02 | 0 | 1 byte | clock valid | ? for 0x2a/0x2b: no controls declared |
| 0x33 | 0x06 | 0-3 | 1 byte | router source for each output | ? |
| 0x36 | 0x00, 0x03, 0x04, 0x05 | 0 | 1 byte | mono, polarity, cut, dim | H |
| 0x36 | 0x01, 0x06, 0x07, 0x08 | 0 | | mono mode, dim level, talkback, talkback source | ? |
| 0x36 | 0x12 | 0 | int16 | speaker volume, follows the front knob | H |
| 0x37 | ? | ? | ? | extension code 2, two outputs from the bus masters; purpose unknown | D |
| 0x3c | 0x01 | input*4+output | int16 | mixer cell; inputs Mic 1-2, Opt 1-8, DAW 1-4 | H |
| 0x3c | MEM | 0 | block | meters | H |

## Router source codes

The router has 26 input channels, in pin order [D]. If the code is simply the index [?]:

| Code | Source |
| --- | --- |
| 0x00-0x03 | DAW 1-4 |
| 0x04-0x0d | inputs 1-10 |
| 0x0e-0x11 | bus masters Main L/R, Cue L/R |
| 0x12-0x17 | monitor section outputs 1-6 |
| 0x18-0x19 | unit 0x37 outputs 1-2 |

MixiD's iD14 table uses 0x19-0x1e. Most of that lies outside this range, so it probably belongs to the
MkII and **must not** be used here. Captures of the original driver have to settle this.

## Still to be captured

Router codes, headphone level, purpose of 0x37, input gain values (+10 dB boost), optical format, iD button
modes and HID reports, talkback, and what is sent at plug-in, app start and stream start.
