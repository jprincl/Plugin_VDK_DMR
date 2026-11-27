# SDRSharp.DMR — handoff

DMR and dPMR voice decoders for SDR#, built on the VDK kit. One assembly, `SDRSharp.DMR.dll`, holding two plugin
classes. Verified in SDR# on 2026-11-18/19 (DMR repeater, DMR simplex, DMR Basic Privacy); dPMR is built from the
spec but not verified (no recording).

## What it does

- Two menu entries, both category Audio: `DMR Decoder` and `dPMR Decoder` (`DMRPlugin`, `DPMRPlugin`).
- Input hook `PreIF` (the tuned channel, before the host's channel filter, in every mode). Output hook `PreAF`.
- While a signal is locked, the decoded voice replaces the host audio; otherwise the host audio passes unchanged. The
  host mode is never switched (stays NFM or whatever the user set). Between calls (lock held, no voice) the output is
  silence. This matches the behaviour of the original SimpleDMR.
- DMR shows per time slot: activity, call type, source/destination ID, Talker Alias, privacy state; plus colour code,
  sync BER, AMBE correction count. Time slot selection TS1 / TS2 / Both. Motorola Basic Privacy key field.
- dPMR shows: activity, communications mode/format, called/own ID, channel code, sync BER, AMBE corrections.

## Vocoder — there is NO external codec DLL

The AMBE+2 decoder is a C# port of **mbelib 1.3.0** (szechyjs/mbelib, ISC licence), compiled into the plugin
assembly. No native DLL is loaded, no P/Invoke, no AMBE hardware.

- `AmbeDecoder.cs` — ports `mbe_processAmbe3600x2450Framef` and everything it calls (ECC, demodulate, parameter
  decode, spectral enhance, speech synthesis). `uvquality` = 3. The ISC copyright notice is kept at the top.
- `AmbeTables.cs` — the mbelib constant tables (`ambe3600x2450_const.h`, `ecc_const.h`, `mbelib_const.h`),
  mechanically converted, values unchanged. ISC notice kept.
- Contract: `AmbeDecoder.Decode(byte[] bits, int offset, float* pcm[, BasicPrivacy privacy])`. Input = 72 bits
  (one 0/1 per byte, transmission order) = one 20 ms AMBE frame. Output = 160 float samples at 8000 S/s, full scale 1.
  One `AmbeDecoder` instance per voice stream (it holds the previous-frame parameters).
- The 72-bit frame → `ambe_fr[4][24]` mapping is in `AmbeDecoder.FrameW/X/Y/Z` (C0 24, C1 23, C2 11, C3 14 bits).
  ETSI does not define this dibit layout; it was taken from DSD and confirmed by the AMBE correction count being ~0 on
  real signals.

How each mode calls it:
- **DMR** (`DMRDecoder.VoiceBurst`): each voice burst carries 3 AMBE frames. VS bits are `burst[0..107]` (VF1 + first
  half VF2) and `burst[156..263]` (second half VF2 + VF3), copied into one 216-bit buffer, then decoded as frames at
  bit offsets 0, 72, 144. A slot's own `AmbeDecoder` is used (per-slot state).
- **dPMR** (`DPMRDecoder.DecodeFrame`): each 80 ms payload frame carries 4 TCH, each one AMBE frame of 36 symbols
  (72 bits) at symbol offset `TchOffset + t*TchSymbols`. One `AmbeDecoder` for the single stream.

## Motorola DMR Basic Privacy

`BasicPrivacy.cs`. Weak published scrambler (not encryption), for interop testing of the user's own 433 MHz
transmitter; manual key only, no key search.

Ported verbatim from **dsd-neo** (github.com/arancormonk/dsd-neo), cloned to `C:\SDR\VDK\ref\dsd-neo` (outside the
project, kept for reference):
- Key table `BPK[256]` (key → 16-bit value): `include/dsd-neo/core/bp.h`.
- Keystream + XOR: `dmr_basic_privacy_apply_frame49()` in `src/crypto/crypt-etc.c`. The 16-bit value is expanded to a
  48-bit keystream `k = ((k & 0xFF0F) << 32) + (k << 16) + k`, then XORed MSB-first over the first 48 of the 49
  post-ECC AMBE bits (`ambe_d[48]` untouched).
- Detection gate reference: `src/core/vocoder/dsd_mbe.c` `mbeslot_*_apply_basic_privacy` (keys on
  Service Options bit `0x40`).

Integration:
- `AmbeDecoder.Decode` applies the XOR to `_data[0..47]` between `EccData()` and `ProcessData()` — the same point as
  dsd-neo (after the Golay ECC, before the parameter decode). Because the XOR is after ECC, the AMBE correction count
  (Golay bits) is measured pre-XOR and stays a valid quality metric for encrypted calls.
- **Application is gated on key-present only**, NOT on the detected encryption flag. `DMRDecoder.VoiceBurst`:
  `privacy = _privacy.HasKey ? _privacy : null`. Reason: the user's homebrew transmitter scrambles voice without
  setting the Service Options `0x40` bit, so gating on detection left the XOR never applied (every key behaved like
  key 0). Key 0 = off (clear passes through). This is dsd-neo's manual-key override path.
- The `0x40` flag is still read from the LC Service Options (`DMRDecoder.ParseLC`) and shown in the Privacy row
  ("(flagged)" suffix when present), but does not gate the descramble.

## Architecture (components and interfaces)

Signal path, one direction:

```
PreIF IIQProcessor (VoiceProcessor)
  -> ComplexCircularBuffer (256 samples x 256 slots)
  -> worker thread "Voice Decoder"
       FskDemodulator: IQResampler -> ComplexFilter (channel) -> FM discriminator -> RRC matched filter
         -> SampleHistory (linear buffer with rebase, absolute-indexed demod samples)
       IVoiceDecoder (DMRDecoder / DPMRDecoder): sync search, framing, FEC, AMBE -> IVoiceSink
       AudioTimeline (IVoiceSink): places 8000 S/s voice on a time line driven by the input, mixes streams
       RealResampler: 8000 S/s -> audio rate, duplicated to stereo
  -> DecodedAudioProcessor.Write -> FloatFifoStream
PreAF IRealProcessor (DecodedAudioProcessor): replaces host audio from the FIFO while Active; else passes host audio
```

Key interfaces and types:

- `IVoiceDecoder` (`IVoiceDecoder.cs`) — a protocol on top of the 4FSK front end. Members: `SymbolRate`,
  `OuterDeviation`, `ChannelBandwidth` (the front end configures itself from these), `Locked`, `Configure(sampleRate)`,
  `Reset()`, `Process(SampleHistory, IVoiceSink)`. Called on the worker thread only (except `Locked`, any thread).
  Implementations: `DMRDecoder`, `DPMRDecoder`.
- `IVoiceSink` — `WriteVoice(int stream, float* pcm, int count, long endPosition)`. `AudioTimeline` implements it.
  `stream` = DMR time slot 0/1, dPMR always 0. `endPosition` = history index where the voice ends on air.
- `VoiceProcessor.cs` — the `PreIF` hook and the worker thread owner. Holds the decoder, demodulator, history,
  timeline, output resampler; drives the whole chain. Generic over the decoder (constructor takes `IVoiceDecoder` +
  `DecodedAudioProcessor`), so the DMR and dPMR plugins differ only by which decoder they pass.
- `DecodedAudioProcessor.cs` — the `PreAF` hook. `Active` (set by the worker) = decoder locked. Decoded stereo audio
  arrives through a `FloatFifoStream`; `Process` reads it while active (or while audio is still queued) and overwrites
  the host buffer, else returns without touching it (host audio passes). Prebuffer 60 ms, max backlog 500 ms.
- `FskDemodulator.cs` — IQ (any rate) to a frequency-vs-time stream in units of the inner symbol deviation
  (+3/+1/-1/-3 at nominal). Work rate 48000 S/s, channel filter order 127, RRC roll-off 0.2, matched filter span 8
  symbols. FM discriminator = `(sample * ~previous).Argument() * scale`.
- `SampleHistory.cs` — linear buffer with rebase (docs 4.8), buffering factor 4; holds the latest demod samples
  addressable by absolute index. `Sample(pos)` = linear interpolation (used for fractional symbol timing).
- `SyncPattern.cs` — a frame sync made of +3/-3 symbols only. `Correlate` = Pearson correlation (level/offset
  independent). `MeasureLevels` sets the slicer thresholds from the sync. `BitErrors` for confirmation.
- `SymbolLevels.cs` — 4FSK slicer. Thresholds at centre and +/- 2/3 of the outer level, measured from each sync.
  Dibits: +3=01, +1=00, -1=10, -3=11.
- `BlockCode.cs` — generic systematic (n,k) binary block code: syndrome, single-error correction, nearest-codeword
  (k<=8), bit pack/unpack.
- `DMRCodes.cs` — DMR FEC (TS 102 361-1 annex B): Golay(20,8), QR(16,7), Hamming(13,9)/(15,11)/(16,11)/(7,4),
  BPTC(196,96) with the 181-mod-196 deinterleave, Reed-Solomon(12,9) check over GF(2^8), embedded-LC BPTC +
  5-bit checksum.
- `DPMRCodes.cs` — dPMR FEC (TS 102 658 clause 7): Hamming(12,8), x^9+x^5+1 descrambler, 12xN de-interleavers,
  CRC7/CRC8, the 64 channel codes.
- `AudioTimeline.cs` — 8000 S/s mix buffer, linear buffer with rebase. Latency 1280 samples (160 ms). A stream
  continues where its last voice ended if the next voice starts within 30 ms, so burst-position rounding leaves no
  gaps/overlaps. `Select(ts1, ts2)` drops unselected DMR slots.
- `DMRStatus.cs` / `DPMRStatus.cs` — result objects published to the UI through a preallocated ring
  (docs 4.7; 8 slots). Per-slot arrays for DMR.
- `DMRPanel` / `DPMRPanel` (+ `.Designer.cs`) — the plugin windows: settings plus the read-outs, stacked vertically
  (caption left, value right), docked Top; the host gives the vertical scrollbar. A 500 ms WinForms timer polls the
  status ring. There is no separate status window and no front control.
- `DMRPlugin` / `DPMRPlugin` (`DMRPlugin.cs`) — `ISharpPlugin, ICanLazyLoadGui, ISupportStatus, IExtendedNameProvider`.
  Register the two hooks in `Initialize`; save settings and dispose in `Close`.

## Threads

- `PreIF` `Process`: DSP thread. Writes IQ to the circular buffer, non-blocking; sets a gap flag on overflow.
- Worker thread "Voice Decoder": demodulates, decodes, resamples, writes decoded audio to the FIFO. Owns all the DSP
  objects. Started/stopped by `VoiceProcessor.Enabled` (create ring + thread, then set enabled; clear enabled first,
  then close/join/dispose). A worker that throws records the message, clears enabled, disables the processor.
- `PreAF` `Process`: DSP thread (or audio thread). Reads the FIFO. The FIFO lives as long as the processor (not
  re-created per enable), so a `Process` racing a disable never reads freed memory.
- UI thread: the panel's 500 ms timer reads the status ring; the settings controls write decoder properties.

## Audio output path (why it stays in sync)

Decoded voice is 8000 S/s. `AudioTimeline` lays each voice burst on an 8000 S/s time line whose position is derived
from the received-sample index (`endPosition`), so 60 ms of a slot's voice occupies 60 ms of signal — the audio
follows the transmitter clock as seen through the input. `Emit` outputs up to (now - 160 ms); while locked it emits
silence for gaps, while unlocked it emits only still-pending voice then stops (so host audio resumes). The 8000 S/s
result is resampled to the host audio rate (`RealResampler`), duplicated L=R, and queued to the `PreAF` FIFO. A
transmitter/receiver clock offset drifts the FIFO level until a slot is lost or it runs dry — a short glitch
(no reconstruction).

## Framing facts

- DMR: 4800 sym/s, deviation 1944 Hz, channel 12.5 kHz. Frame 144 symbols (30 ms) = CACH 12 (base station only) +
  burst 132; sync/embedded 24 symbols at frame offset 66. Voice SYNC patterns and their complements (data) in
  `DMRDecoder.VoiceSyncs`; source (BS/MS/direct) and slot come from which sync matched. Base-station slot also from the
  CACH TACT TC bit (TC=0 -> TS1, TC=1 -> TS2; Hamming(7,4) over the 7 interleaved TACT bits). Lock drops after 12
  missed frames (360 ms). Min PreIF rate = 12500 / 0.8 = 15625 S/s.
- dPMR: 2400 sym/s, deviation 1050 Hz, channel 6.25 kHz. Header frame (FS1 + MI0 + Channel Code + MI1) then 192-symbol
  (80 ms) payload frames: FS2 (frames 1,3) or Channel Code (frames 2,4), CCH 36, 4 TCH of 36. FS3+END ends a call.
  FS1/FS2/FS3 values in `DPMRDecoder`. An FS2 found while searching is not trusted until the next frame confirms it
  (`_firstFrame`). Lock drops after 3 missed frames. Min PreIF rate = 6250 / 0.8 = 7812.5 S/s.

## File layout

Project `C:\SDR\VDK\DMR` (23 `.cs` files). Build `dotnet build -c Release`; the target `DeployToSDRSharp` copies the
output to `sdrsharp\Plugins\SDRSharp.DMR\`.

- Plugin/UI: `DMRPlugin.cs`, `DMRPanel.cs`/`.Designer.cs`, `DPMRPanel.cs`/`.Designer.cs`, `Properties\AssemblyInfo.cs`.
- Processors/chain: `VoiceProcessor.cs`, `DecodedAudioProcessor.cs`, `FskDemodulator.cs`, `SampleHistory.cs`,
  `AudioTimeline.cs`, `IVoiceDecoder.cs`.
- Decoders: `DMRDecoder.cs`, `DPMRDecoder.cs`, `DMRStatus.cs`, `DPMRStatus.cs`.
- Codec/FEC: `AmbeDecoder.cs`, `AmbeTables.cs`, `BasicPrivacy.cs`, `BlockCode.cs`, `DMRCodes.cs`, `DPMRCodes.cs`,
  `SyncPattern.cs`, `SymbolLevels.cs`.
- `SDRSharp.DMR.csproj`, `sdrsharp\` (the kit's test SDR#, not shipped).

Outside the project: `C:\SDR\VDK\ref\dsd-neo` (BP reference), `C:\SDR\VDK\DMR\old_simpledmr_simpledpmr` (Vasili's
original plugins).

Settings keys (`SDRSharp.config`): `plugin.dmr.enabled`, `plugin.dmr.timeSlots`, `plugin.dmr.bpKey`,
`plugin.dpmr.enabled`.

## Test recordings

- `C:\SDR\VDK\DMR\IQ\19-28-03_439300000Hz.wav` — DMR, 70 cm ham repeater, 156250 S/s, ~28.9 s. Used for the DMR
  repeater test (locked BS, CC 1, TS1 group call 2300383 -> 230, Talker Alias OK2JMC, clear audio).
- User's own DMR simplex recording (448.568 MHz, MS sourced) — verified: lock, clear audio, IDs 12345 -> 1.
- User's own DMR + Basic Privacy recording — verified: clear audio with the correct key via the manual-key override.
- No dPMR recording exists; dPMR is unverified.

Test procedure: close SDR#, `dotnet build -c Release`, start `sdrsharp\SDRSharp.exe`; source Baseband File Player,
open the recording, Play; NFM, filter 12500 Hz (DMR) / 6250 Hz (dPMR); Plugins -> Audio : DMR/dPMR Decoder, Enabled.

## Non-obvious findings

- The old Vasili plugins (`old_simpledmr_simpledpmr\*.dll`) are x86 / .NET Framework 4.6; they cannot load in the
  64-bit .NET 10 SDR#. Everything here is a fresh implementation.
- Input is `PreIF`, not `DecimatedAndFilteredIQ`: the decoder brings its own channel filter, so it does not depend on
  the user's filter width, and `PreIF` is flat to +/- 0.4 x its rate (hence the 0.8 bandwidth-fraction rate floor).
- Decoded audio reaches `PreAF` through a `FloatFifoStream`, not a `ComplexCircularBuffer`. The FIFO lives for the life
  of the processor; a circular buffer would be closed+disposed on each disable while a `PreAF` `Process` may still hold
  a slot. (The kit's 2.8 pattern uses a circular buffer here — that pattern can free a slot still in use on disable.)
- AMBE+2 synthesis: the harmonic phase `PSIl` is wrapped to 2*pi each frame. mbelib lets it grow unbounded, losing
  `float` precision over a long call; wrapping does not otherwise change the output.
- The slicer levels are measured from each frame sync (a sync is all +3/-3), not assumed, so a DC/gain offset in the
  FM discriminator output does not shift the decisions.
- Basic Privacy gating is on key-present, not on the detected encryption flag — see the Basic Privacy section.
- dPMR: the receive de-interleavers read rows and write columns of a 12xN matrix (TS 102 658 7.4); CCH uses 12x6
  (6 Hamming blocks), MI/HI and appended data use 12x10. The descrambler preset is all ones.
- DMR private vs group and encryption come from the Full LC (Voice LC Header, Terminator, or the embedded LC collected
  over bursts B..E); the embedded LC completes only on burst E, so on mid-call entry those fields appear within ~360 ms.
