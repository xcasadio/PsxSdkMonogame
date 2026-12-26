# PsxSpuCore

A software model of the PlayStation sound processing unit (SPU), written in C# for `net9.0` with no dependency. It
computes samples from register writes and sound RAM; playing them is the caller's job.

The code comes from [CasaEngine](https://github.com/xcasadio/CasaEngineMonogame). Comments in the sources that cite ADR
numbers, decision numbers or `docs/` paths refer to that repository.

## What it emulates

- 512 KB of SPU RAM (addresses masked), 24 voices, output at 44,100 Hz, 16-bit stereo.
- ADPCM decoding per 16-byte block: shift and filter from the block header, decoder history kept across blocks and loop
  jumps; loop start, loop end and repeat flags; ENDX.
- Pitch counter (1000h = 44,100 Hz, values above 3FFFh act as 4000h, 0 holds), pitch modulation (PMON) by the previous
  voice, noise generator and noise mode (NON).
- ADSR envelope (attack, decay, sustain, release; linear and exponential; ENVX), fixed and sweeping voice volumes
  (negative values invert the phase).
- Reverb unit driven by its registers, per-voice send (EON), master enable, output volume.
- Interpolation through `IPsxSpuInterpolator`: cubic by default, the Gaussian formula of psx-spx when a table is
  supplied.

Not emulated: CD audio and XA input, SPU interrupts, capture buffers, sound RAM reads by DMA, the volume sweep of the
reverb output. There is no sequencer and no audio device output.

## Usage

```csharp
using PsxSpuCore;

var spu = new PsxSpu(PsxSpuHardwareTables.CreateDefault()); // or your own tables
spu.WriteRam(0x1000, soundBank);          // your ADPCM bytes
spu.SetStartAddress(0, 0x1000 / 8);       // voice registers use 8-byte units
spu.SetPitch(0, 0x1000);
spu.SetAdsr(0, adsrWord);                 // ADSR1 in the low half, ADSR2 in the high half
spu.SetVolume(0, right: false, 0x3FFF);
spu.SetVolume(0, right: true, 0x3FFF);
spu.KeyOn(1u << 0);

var samples = new short[2 * 441];
spu.Render(samples, 441);                 // interleaved stereo, 44,100 Hz
```

`PsxSpu` is not thread safe: write the registers and render from one thread, or serialise the calls.

To use it from another repository, add PsxSdkMonogame as a Git submodule and reference `PsxSpuCore/PsxSpuCore.csproj`. That
reference brings neither MonoGame nor the `PsxSdkMonogame` project.

Build and tests, from the root of the repository: `dotnet test PsxSpuCore.Tests/PsxSpuCore.Tests.csproj`.

## Hardware tables

`PsxSpuHardwareTables` holds the three constant tables of the chip: the 5 ADPCM filter coefficient pairs (required), the
39 reverb FIR coefficients and the 512-entry Gaussian table (both optional). Tables are validated and copied at
construction. Without FIR coefficients the reverb is bypassed; without a Gaussian table the cubic interpolation is used.

`PsxSpuHardwareTables.CreateDefault()` gives the 5 ADPCM pairs and a computed FIR, and no Gaussian table.

## Difference from `PsxSdkMonogame/SpuCore.cs`

The repository holds a second model of the chip, `SpuCore`, inside the `PsxSdkMonogame` project. The two are independent: neither
uses the other, and a fix in one does not reach the other.

| | `PsxSpuCore` | `PsxSdkMonogame/SpuCore.cs` |
|---|---|---|
| Purpose | A library a program drives through typed calls | The chip behind the `LibSpu` and `LibSnd` calls of a ported game |
| Programming | Methods per voice and per function | The register block, `ReadReg16` and `WriteReg16` |
| Interpolation | Cubic, or Gaussian with a supplied table | Linear |
| Reverb, noise, pitch modulation, volume sweeps | Emulated (no sweep on the reverb output) | Not implemented; a noise voice is silent |
| CD audio input | None | XA audio mixed through the CD volume registers |
| Tick callback | None | About 240 per second, counted in samples |

## Rules

- No sound, no table and no file taken from a game or from a BIOS, in the sources, the tests or the history. Tests build their
  own synthetic blocks. A table read from a console stays in the program that reads it.
- The library keeps no package reference and no project reference.
- Do not invent hardware behaviour: cite a public source, and mark what the source leaves open `AMBIGUOUS (psx-spx)`.
- A change in the rendered samples is a change of behaviour: say so in the commit and in the "Accuracy" section.
- No allocation in `PsxSpu.Render` and in the register writes.
- Code, comments, documents and commit messages in English; commits as `type(area): summary`.

## Origins

Nothing comes from a commercial game or from a BIOS.

| Element | Origin |
|---|---|
| Five ADPCM coefficient pairs | Public documentation [psx-spx](https://psx-spx.consoledev.net/soundprocessingunitspu/), which declares no licence; this use is accepted by the author of this repository |
| Reverb filter, 39 values | Computed by a published signal processing formula: windowed-sinc low-pass with a Blackman window (S. W. Smith, "The Scientist and Engineer's Guide to Digital Signal Processing", ch. 16), cut-off 11025 Hz, unity DC gain. Not measured on the console |
| Gaussian table | Absent: the caller supplies it |
| Envelope and noise rules | Written from psx-spx and checked against the public captures of the `nugget` project (MIT), which are not copied here |
| Test sounds | Blocks built by the tests |

## Accuracy

The ADPCM decoder, the start of a voice, the Gaussian rounding and the ADSR follow the captures and ENVX tables of
`nugget/tests/spu` (MIT). No capture ships here, and the tests use synthetic blocks. Comparisons with the captures were
run outside the repository, so they cannot be checked from it.

Known limits:

- The decoder history stays at zero at key on, which the start of the captures `adpcm_edge_predictor_1` to `_4`
  contradicts.
- Shifts 13 to 15 are measured on the nibbles -8 and 7 only.
- For the capture `flag_end_mute`, this code and the capture are 8 frames apart; which goes silent first is unverified.
- Key on decodes a block, so ENDX and the repeat address move earlier. No capture fixes that moment.
- The hardware origin of the captures rests on their comments. The default cubic interpolation is not what they show, and
  the voice volume sweeps and the reverb have no capture.
- The reverb does not negate the stored value when the `vIIR` register is `-8000h`, which the hardware does.
- With the default tables the tone of the reverb is approximate. Its output resampling has a gain of two, the factor zero
  stuffing needs.

The points psx-spx leaves open (noise generator start, reverb resampling layout, and others) are marked
`AMBIGUOUS (psx-spx)` in the code. For them, the tests recompute the psx-spx formulas with synthetic tables, so a
misreading would be reproduced by them.

**Noise clock.** A period is `20000h >> shift` frames, and the level moves `4 + step` times in it, spread evenly, once
per frame at most. The position in the period runs freely: `SetNoiseClock` acts at the next frame, whatever clock ran
before.

- Source of the rate: psx-spx, "SPU Noise Generator". At a fixed clock the level is the one of its timer, frame for
  frame; a test checks the 64 clocks.
- The immediate change departs from psx-spx on purpose. Its pseudo-code, followed to the letter, keeps the timer loaded
  with the period of the old clock, and the level could stay still for 8000h frames (0.74 s) after the slowest clock.
- The emulator `pcsx-redux` (`src/spu/noise.cc`, commit `3ab302228`; read, nothing copied) also applies the new clock at
  the next sample. This is how its code behaves, not a measure it announces.
- Its position is reduced to the period of the current clock at each sample; the one here is not, and counts the frames
  modulo the longest period. The two differ after a change from a fast clock to a slow one.
- No console was measured for this, and the place in the period just after a change is a choice. That emulator also
  places the moves on eighths of the period when `step` is not 0; this code keeps the even spread of psx-spx, with the
  same number of moves per period.

## Licence

MIT, see the [LICENSE](../LICENSE) of the repository.
