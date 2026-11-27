using SDRSharp.Radio;
using System;

namespace SDRSharp.DMR
{
    // DMR Tier I / II air interface (ETSI TS 102 361-1, -2): frames of 144 symbols (30 ms) = CACH (12, base station
    // only) + burst (132): 54 symbols, sync or embedded signalling (24), 54 symbols. Finds the sync, follows the frames,
    // separates the two time slots, decodes headers, terminators, embedded LC and Talker Alias, and the three AMBE+2
    // frames of every voice burst of the selected slots. Worker thread, except the members marked otherwise.
    public unsafe sealed class DMRDecoder : IVoiceDecoder
    {
        public const int SlotTS1 = 1; // TimeSlots bit of time slot 1
        public const int SlotTS2 = 2; // TimeSlots bit of time slot 2
        public const int SlotBoth = SlotTS1 | SlotTS2;

        private const int FrameSymbols = 144;
        private const int CachSymbols = 12;
        private const int SyncSymbols = 24;
        private const int SyncOffset = 66; // first sync symbol in the frame: CACH (12) + half burst (54)
        private const int BurstBits = 264;
        private const int VoiceBurstSamples = 3 * AmbeDecoder.FrameSamples;
        private const float DetectCorrelation = 0.8f;
        private const int MaxSyncErrors = 6; // bits of 48
        private const int MaxSlotTypeErrors = 1; // bits of 20, slot type of a burst without sync
        private const int MaxSyncSlotTypeErrors = 3; // bits of 20, slot type of a burst with a data sync (Golay(20,8) corrects 3)
        private const int MaxEmbErrors = 2; // bits of 16
        private const int MaxMissedFrames = 12; // 360 ms
        private const int TimingSearch = 2; // samples either side of the expected sync
        private const int SyncWindow = 16; // syncs in the bit error rate
        private const int VoiceWindow = 32; // AMBE frames in the mean of the Golay corrections
        private const int StatusSlotCount = 8;
        private const int DataTypeVoiceHeader = 1; // TS 102 361-1 9.3.6
        private const int DataTypeTerminator = 2;
        private const int DataTypeIdle = 9;
        private const int PrivacyFlag = 0x40; // Service Options privacy bit, TS 102 361-2 7.2.1 (dsd-neo keys Basic Privacy on dmr_so & 0x40)
        private const int FlcoGroup = 0; // TS 102 361-2 7.1.1.1
        private const int FlcoPrivate = 3; // TS 102 361-2 7.1.1.2
        private const int FlcoAliasHeader = 4; // TS 102 361-2 7.1.1.4
        private const int FlcoAliasBlock3 = 7; // TS 102 361-2 7.1.1.5
        private const int LcssFirst = 1; // TS 102 361-1 9.3.3
        private const int LcssLast = 2;
        private const int LcssContinuation = 3;

        // Voice SYNC patterns, TS 102 361-1 table 9.2; the data patterns are their complements.
        private static readonly ulong[] VoiceSyncs = new ulong[] { 0x755FD7DF75F7, 0x7F7D5DD57DFD, 0x5D577F7757FF, 0x7DFFD5F55D5F };
        private static readonly DMRSource[] SyncSources = new DMRSource[] { DMRSource.BaseStation, DMRSource.MobileStation, DMRSource.DirectMode, DMRSource.DirectMode };
        private static readonly int[] SyncSlots = new int[] { -1, -1, 0, 1 };
        // Positions of AT, TC, LCSS(1), LCSS(0), H(2), H(1), H(0) in the 24 CACH bits, TS 102 361-1 B.4.1
        private static readonly int[] TactPositions = new int[] { 0, 4, 8, 12, 14, 18, 22 };

        private readonly BasicPrivacy _privacy = new BasicPrivacy();
        private readonly SyncPattern[] _patterns = new SyncPattern[4];
        private readonly SymbolLevels _levels = new SymbolLevels();
        private readonly SymbolLevels _candidateLevels = new SymbolLevels();
        private readonly byte[] _dibits = new byte[FrameSymbols];
        private readonly byte[] _syncDibits = new byte[SyncSymbols];
        private readonly byte[] _cach = new byte[2 * CachSymbols];
        private readonly byte[] _burst = new byte[BurstBits];
        private readonly byte[] _info = new byte[196];
        private readonly byte[] _matrix = new byte[196];
        private readonly byte[] _payload = new byte[12];
        private readonly byte[] _lc = new byte[9];
        private readonly byte[] _voiceBits = new byte[3 * AmbeDecoder.FrameBits];
        private readonly Slot[] _slots = new Slot[] { new Slot(), new Slot() };
        private readonly int[] _syncErrors = new int[SyncWindow];
        private readonly int[] _voiceErrors = new int[VoiceWindow];
        private readonly DMRStatus[] _statusSlots = new DMRStatus[StatusSlotCount];
        private UnsafeBuffer _pcm;
        private double _samplesPerSymbol;
        private volatile bool _locked;
        private volatile int _timeSlots = SlotBoth;
        private volatile DMRStatus _lastStatus;
        private double _frameStart;
        private long _searchPosition;
        private int _missed;
        private int _frameSlot;
        private DMRSource _source;
        private int _colourCode = -1;
        private int _syncIndex;
        private int _syncCount;
        private int _syncErrorSum;
        private int _voiceIndex;
        private int _voiceCount;
        private int _voiceErrorSum;
        private int _statusSlot;

        public DMRDecoder()
        {
            for (var i = 0; i < _patterns.Length; i++)
            {
                _patterns[i] = new SyncPattern(VoiceSyncs[i], SyncSymbols);
            }
            for (var i = 0; i < StatusSlotCount; i++)
            {
                _statusSlots[i] = new DMRStatus();
            }
            _pcm = UnsafeBuffer.Create(VoiceBurstSamples, sizeof(float));
        }

        public double SymbolRate => 4800.0; // symbols/s, TS 102 361-1 10.2.1

        public double OuterDeviation => 1944.0; // Hz, TS 102 361-1 10.2.2.1

        public double ChannelBandwidth => 12500.0; // Hz, the 12,5 kHz channel

        public bool Locked => _locked;

        // Slots whose voice is decoded: SlotTS1, SlotTS2 or SlotBoth (any thread).
        public int TimeSlots
        {
            get { return _timeSlots; }
            set
            {
                _timeSlots = value >= SlotTS1 && value <= SlotBoth ? value : SlotBoth;
            }
        }

        // Motorola Basic Privacy key, 0 = off, 1..255 (any thread). Applied only to calls flagged encrypted.
        public int BasicPrivacyKey
        {
            get { return _privacy.Key; }
            set { _privacy.Key = value; }
        }

        // Latest published status (any thread); null until the first frame.
        public DMRStatus LastStatus => _lastStatus;

        public void Configure(double sampleRate)
        {
            _samplesPerSymbol = sampleRate / SymbolRate;
            Reset();
        }

        public void Reset()
        {
            Unlock();
            _searchPosition = 0;
            _source = DMRSource.None;
            _colourCode = -1;
            _syncIndex = 0;
            _syncCount = 0;
            _syncErrorSum = 0;
            _voiceIndex = 0;
            _voiceCount = 0;
            _voiceErrorSum = 0;
            for (var s = 0; s < 2; s++)
            {
                _slots[s].Clear();
            }
        }

        public void Process(SampleHistory history, IVoiceSink sink)
        {
            var frameLength = FrameSymbols * _samplesPerSymbol;
            while (true)
            {
                if (!_locked)
                {
                    if (!Search(history))
                    {
                        return;
                    }
                    continue;
                }

                if (_frameStart - TimingSearch < history.Start)
                {
                    _frameStart += frameLength;
                    continue;
                }
                if (!history.Contains(_frameStart - TimingSearch, _frameStart + frameLength + TimingSearch))
                {
                    return;
                }
                DecodeFrame(history, sink);
            }
        }

        #region Synchronisation

        // Scans the history for a sync pattern; on success locks the frame timing on it.
        private bool Search(SampleHistory history)
        {
            var sps = _samplesPerSymbol;
            var refine = (int)Math.Ceiling(sps);
            var span = (SyncSymbols - 1) * sps;
            var position = Math.Max(_searchPosition, history.Start);
            var last = history.End - 2 - (long)Math.Ceiling(span) - refine;

            while (position <= last)
            {
                var best = 0.0f;
                var bestPattern = -1;
                for (var p = 0; p < _patterns.Length; p++)
                {
                    var r = _patterns[p].Correlate(history, position, sps);
                    if (Math.Abs(r) > Math.Abs(best))
                    {
                        best = r;
                        bestPattern = p;
                    }
                }

                if (Math.Abs(best) >= DetectCorrelation)
                {
                    var bestPosition = position;
                    for (var d = 1; d <= refine; d++)
                    {
                        var r = _patterns[bestPattern].Correlate(history, position + d, sps);
                        if (Math.Abs(r) > Math.Abs(best))
                        {
                            best = r;
                            bestPosition = position + d;
                        }
                    }
                    var errors = CheckSync(history, bestPattern, bestPosition, best < 0.0f);
                    if (errors <= MaxSyncErrors)
                    {
                        CopyCandidateLevels();
                        _frameStart = bestPosition - SyncOffset * sps;
                        _searchPosition = bestPosition + 1;
                        _locked = true;
                        _missed = 0;
                        _frameSlot = 1;
                        return true;
                    }
                }
                position++;
            }

            _searchPosition = position;
            return false;
        }

        // Measures the levels on a candidate sync into _candidateLevels and returns the bits in error.
        private int CheckSync(SampleHistory history, int pattern, double start, bool complement)
        {
            var sps = _samplesPerSymbol;
            _patterns[pattern].MeasureLevels(history, start, sps, complement, _candidateLevels);
            if (!_candidateLevels.Valid)
            {
                return int.MaxValue;
            }
            for (var k = 0; k < SyncSymbols; k++)
            {
                _syncDibits[k] = _candidateLevels.Dibit(history.Sample(start + k * sps));
            }
            return _patterns[pattern].BitErrors(_syncDibits, 0, complement);
        }

        private void CopyCandidateLevels()
        {
            _levels.CopyFrom(_candidateLevels);
        }

        private void Unlock()
        {
            _locked = false;
            _missed = 0;
            for (var s = 0; s < 2; s++)
            {
                _slots[s].VoiceIndex = -1;
                _slots[s].FragmentCount = 0;
                _slots[s].Encrypted = false;
            }
        }

        #endregion

        #region Frames

        private void DecodeFrame(SampleHistory history, IVoiceSink sink)
        {
            var sps = _samplesPerSymbol;
            var syncStart = _frameStart + SyncOffset * sps;

            var best = 0.0f;
            var bestPattern = -1;
            var bestShift = 0;
            for (var shift = -TimingSearch; shift <= TimingSearch; shift++)
            {
                for (var p = 0; p < _patterns.Length; p++)
                {
                    var r = _patterns[p].Correlate(history, syncStart + shift, sps);
                    if (Math.Abs(r) > Math.Abs(best))
                    {
                        best = r;
                        bestPattern = p;
                        bestShift = shift;
                    }
                }
            }

            var isSync = false;
            var complement = best < 0.0f;
            if (Math.Abs(best) >= DetectCorrelation)
            {
                var errors = CheckSync(history, bestPattern, syncStart + bestShift, complement);
                if (errors <= MaxSyncErrors)
                {
                    isSync = true;
                    CopyCandidateLevels();
                    _frameStart += bestShift;
                    AddSyncErrors(errors);
                }
            }

            for (var k = 0; k < FrameSymbols; k++)
            {
                _dibits[k] = _levels.Dibit(history.Sample(_frameStart + k * sps));
            }
            for (var k = 0; k < CachSymbols; k++)
            {
                _cach[2 * k] = (byte)(_dibits[k] >> 1);
                _cach[2 * k + 1] = (byte)(_dibits[k] & 1);
            }
            for (var k = 0; k < BurstBits / 2; k++)
            {
                _burst[2 * k] = (byte)(_dibits[CachSymbols + k] >> 1);
                _burst[2 * k + 1] = (byte)(_dibits[CachSymbols + k] & 1);
            }

            var endPosition = (long)(_frameStart + FrameSymbols * sps);
            var slot = _frameSlot ^ 1;
            var valid = isSync;

            if (isSync)
            {
                _source = SyncSources[bestPattern];
                if (SyncSlots[bestPattern] >= 0)
                {
                    slot = SyncSlots[bestPattern];
                }
            }
            if (_source == DMRSource.BaseStation)
            {
                var tact = 0;
                for (var i = 0; i < 7; i++)
                {
                    tact = (tact << 1) | _cach[TactPositions[i]];
                }
                if (DMRCodes.Hamming0704.Syndrome(tact) == 0)
                {
                    slot = (tact >> 5) & 1;
                }
            }
            _frameSlot = slot;

            var state = _slots[slot];
            if (isSync)
            {
                if (!complement)
                {
                    state.VoiceIndex = 0;
                    VoiceBurst(slot, endPosition, sink);
                }
                else
                {
                    state.VoiceIndex = -1;
                    DataBurst(slot, true);
                }
            }
            else
            {
                var emb = DecodeEmb(out var embErrors);
                var embValid = emb >= 0 && embErrors <= MaxEmbErrors && ((emb >> 3) == _colourCode || _colourCode < 0);
                if (state.VoiceIndex >= 0 && state.VoiceIndex < 5)
                {
                    state.VoiceIndex++;
                    if (embValid)
                    {
                        valid = true;
                        _colourCode = emb >> 3;
                        EmbeddedFragment(slot, emb & 3);
                    }
                    else
                    {
                        state.FragmentCount = 0;
                    }
                    VoiceBurst(slot, endPosition, sink);
                }
                else
                {
                    state.VoiceIndex = -1;
                    valid = DataBurst(slot, false);
                }
            }

            _frameStart += FrameSymbols * sps;
            if (valid)
            {
                _missed = 0;
            }
            else if (_missed < MaxMissedFrames)
            {
                _missed++;
            }
            if (_missed >= MaxMissedFrames)
            {
                Unlock();
                _searchPosition = (long)_frameStart;
            }

            Publish();
        }

        // EMB of a burst without sync: 8 bits either side of the embedded signalling, QR(16,7). Returns CC (4), PI (1),
        // LCSS (2) as 7 bits, or -1.
        private int DecodeEmb(out int errors)
        {
            var codeword = (BlockCode.Pack(_burst, 108, 8) << 8) | BlockCode.Pack(_burst, 148, 8);
            return DMRCodes.QR1607.DecodeNearest(codeword, MaxEmbErrors, out errors);
        }

        // Data burst: slot type (Golay(20,8)) and BPTC(196,96) payload. Without a sync the slot type must be nearly
        // error-free and carry the known colour code, so that noise is not taken for a burst. Returns true when the
        // slot type decoded.
        private bool DataBurst(int slot, bool withSync)
        {
            var codeword = (BlockCode.Pack(_burst, 98, 10) << 10) | BlockCode.Pack(_burst, 156, 10);
            var slotType = DMRCodes.Golay2008.DecodeNearest(codeword, withSync ? MaxSyncSlotTypeErrors : MaxSlotTypeErrors, out _);
            if (slotType < 0)
            {
                return false;
            }
            var colourCode = slotType >> 4;
            var dataType = slotType & 15;
            if (!withSync && _colourCode >= 0 && colourCode != _colourCode)
            {
                return false;
            }
            _colourCode = colourCode;

            var state = _slots[slot];
            state.LastHeard = Environment.TickCount64;
            Array.Copy(_burst, 0, _info, 0, 98);
            Array.Copy(_burst, 166, _info, 98, 98);

            switch (dataType)
            {
                case DataTypeVoiceHeader:
                    if (DMRCodes.DecodeBptc196(_info, 0, _matrix, _payload) && DMRCodes.CheckFullLC(_payload, DMRCodes.VoiceLCHeaderMask))
                    {
                        state.AliasParts = 0;
                        state.Ambe.Reset();
                        ParseLC(slot, _payload);
                    }
                    state.Activity = DMRActivity.Voice;
                    break;

                case DataTypeTerminator:
                    if (DMRCodes.DecodeBptc196(_info, 0, _matrix, _payload) && DMRCodes.CheckFullLC(_payload, DMRCodes.TerminatorMask))
                    {
                        ParseLC(slot, _payload);
                    }
                    state.Activity = DMRActivity.End;
                    break;

                case DataTypeIdle:
                    if (state.Activity != DMRActivity.End)
                    {
                        state.Activity = DMRActivity.Idle;
                    }
                    break;

                default:
                    state.Activity = DMRActivity.Data;
                    break;
            }
            return true;
        }

        private void VoiceBurst(int slot, long endPosition, IVoiceSink sink)
        {
            var state = _slots[slot];
            state.Activity = DMRActivity.Voice;
            state.LastHeard = Environment.TickCount64;

            if ((_timeSlots & (1 << slot)) == 0)
            {
                return;
            }

            // VS bits: VF1 = bits 0 .. 71, VF2 = bits 72 .. 107 and 156 .. 191, VF3 = bits 192 .. 263 (TS 102 361-1 6.1)
            Array.Copy(_burst, 0, _voiceBits, 0, 108);
            Array.Copy(_burst, 156, _voiceBits, 108, 108);

            // A key entered by the user is the intent to descramble: apply it whenever a key is set, whether or not
            // the LC flagged the call encrypted (a homebrew transmitter may scramble without setting the privacy bit;
            // dsd-neo's manual-key path does the same). Key 0 = off, so clear audio passes untouched.
            var privacy = _privacy.HasKey ? _privacy : null;

            var pcmPtr = (float*)_pcm;
            for (var f = 0; f < 3; f++)
            {
                state.Ambe.Decode(_voiceBits, f * AmbeDecoder.FrameBits, pcmPtr + f * AmbeDecoder.FrameSamples, privacy);
                AddVoiceErrors(state.Ambe.Errors);
            }
            sink.WriteVoice(slot, pcmPtr, VoiceBurstSamples, endPosition);
        }

        // Collects the embedded LC fragments of bursts B .. E (LCSS first, continuation, continuation, last).
        private void EmbeddedFragment(int slot, int lcss)
        {
            var state = _slots[slot];
            if (lcss == LcssFirst)
            {
                state.FragmentCount = 0;
            }
            else if (lcss != LcssContinuation && lcss != LcssLast)
            {
                state.FragmentCount = 0;
                return;
            }
            if (state.FragmentCount >= 4 || (lcss != LcssFirst && state.FragmentCount == 0))
            {
                state.FragmentCount = 0;
                return;
            }

            Array.Copy(_burst, 116, state.Embedded, state.FragmentCount * 32, 32);
            state.FragmentCount++;

            if (lcss == LcssLast)
            {
                if (state.FragmentCount == 4 && DMRCodes.DecodeEmbeddedLC(state.Embedded, _matrix, _lc))
                {
                    ParseLC(slot, _lc);
                }
                state.FragmentCount = 0;
            }
        }

        // Full LC, TS 102 361-2 7.1.1: octet 0 = PF, R, FLCO; octet 1 = FID; octets 2 .. 8 by FLCO.
        private void ParseLC(int slot, byte[] lc)
        {
            var flco = lc[0] & 0x3F;
            var fid = lc[1];

            var state = _slots[slot];
            if (flco == FlcoGroup || flco == FlcoPrivate)
            {
                // Octet 2 = Service Options, octets 3..5 = group / target, 6..8 = source (any FID: same layout).
                var serviceOptions = lc[2];
                var destination = (lc[3] << 16) | (lc[4] << 8) | lc[5];
                var source = (lc[6] << 16) | (lc[7] << 8) | lc[8];
                if (source != state.SourceId)
                {
                    state.AliasParts = 0;
                }
                state.CallType = flco == FlcoGroup ? DMRCallType.Group : DMRCallType.Private;
                state.DestinationId = destination;
                state.SourceId = source;
                state.Encrypted = (serviceOptions & PrivacyFlag) != 0;
                state.Fid = fid;
            }
            else if (fid == 0 && flco >= FlcoAliasHeader && flco <= FlcoAliasBlock3)
            {
                var part = flco - FlcoAliasHeader;
                if (part == 0)
                {
                    state.AliasFormat = lc[2] >> 6;
                    state.AliasLength = (lc[2] >> 1) & 0x1F;
                }
                Array.Copy(lc, 2, state.AliasData, part * 7, 7);
                state.AliasParts |= 1 << part;
            }
        }

        #endregion

        #region Measurements and status

        // Rolling window of the sync bit errors: the newest count replaces the oldest (Philosophy 5).
        private void AddSyncErrors(int errors)
        {
            _syncErrorSum += errors - _syncErrors[_syncIndex];
            _syncErrors[_syncIndex] = errors;
            if (_syncIndex < SyncWindow - 1)
            {
                _syncIndex++;
            }
            else
            {
                _syncIndex = 0;
            }
            if (_syncCount < SyncWindow)
            {
                _syncCount++;
            }
        }

        private void AddVoiceErrors(int errors)
        {
            _voiceErrorSum += errors - _voiceErrors[_voiceIndex];
            _voiceErrors[_voiceIndex] = errors;
            if (_voiceIndex < VoiceWindow - 1)
            {
                _voiceIndex++;
            }
            else
            {
                _voiceIndex = 0;
            }
            if (_voiceCount < VoiceWindow)
            {
                _voiceCount++;
            }
        }

        private void Publish()
        {
            var status = _statusSlots[_statusSlot];
            status.Locked = _locked;
            status.Source = _source;
            status.ColourCode = _colourCode;
            status.SyncBitErrorRate = _syncCount > 0 ? (float)_syncErrorSum / (_syncCount * 2 * SyncSymbols) : -1.0f;
            status.VoiceCorrections = _voiceCount > 0 ? (float)_voiceErrorSum / _voiceCount : -1.0f;
            status.BasicPrivacyKey = _privacy.Key;
            for (var s = 0; s < 2; s++)
            {
                var state = _slots[s];
                status.Activity[s] = state.Activity;
                status.CallType[s] = state.CallType;
                status.SourceId[s] = state.SourceId;
                status.DestinationId[s] = state.DestinationId;
                status.LastHeard[s] = state.LastHeard;
                status.AliasFormat[s] = state.AliasFormat;
                status.AliasLength[s] = state.AliasLength;
                status.AliasParts[s] = state.AliasParts;
                status.Encrypted[s] = state.Encrypted;
                Array.Copy(state.AliasData, 0, status.AliasData, s * DMRStatus.AliasBytes, DMRStatus.AliasBytes);
            }
            status.Created = Environment.TickCount64;
            _lastStatus = status;
            if (_statusSlot < StatusSlotCount - 1)
            {
                _statusSlot++;
            }
            else
            {
                _statusSlot = 0;
            }
        }

        #endregion

        private sealed class Slot
        {
            public readonly AmbeDecoder Ambe = new AmbeDecoder();
            public readonly byte[] Embedded = new byte[128];
            public readonly byte[] AliasData = new byte[DMRStatus.AliasBytes];
            public int VoiceIndex = -1; // 0 .. 5 = burst A .. F of a voice superframe, -1 = none
            public int FragmentCount;
            public DMRActivity Activity;
            public DMRCallType CallType;
            public int SourceId = -1;
            public int DestinationId = -1;
            public long LastHeard;
            public int AliasFormat;
            public int AliasLength;
            public int AliasParts;
            public bool Encrypted;
            public int Fid;

            public void Clear()
            {
                Ambe.Reset();
                VoiceIndex = -1;
                FragmentCount = 0;
                Activity = DMRActivity.None;
                CallType = DMRCallType.None;
                SourceId = -1;
                DestinationId = -1;
                LastHeard = 0;
                AliasFormat = 0;
                AliasLength = 0;
                AliasParts = 0;
                Encrypted = false;
                Fid = 0;
            }
        }
    }
}
