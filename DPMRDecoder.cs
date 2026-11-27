using SDRSharp.Radio;
using System;

namespace SDRSharp.DMR
{
    // dPMR Mode 1 / 2 traffic channel (ETSI TS 102 658): header frame (preamble, FS1, MI0, Channel Code, MI1), then
    // payload frames of 192 symbols (80 ms): FS2 (frames 1 and 3 of a superframe) or Channel Code (frames 2 and 4),
    // CCH (36 symbols), 4 TCH of 36 symbols (one AMBE+2 frame each); End frame: FS3 + END. Finds the header (FS1) or
    // a payload frame (FS2, confirmed by the next frame), follows the frames and decodes the voice. Worker thread,
    // except the members marked otherwise.
    public unsafe sealed class DPMRDecoder : IVoiceDecoder
    {
        private const int FrameSymbols = 192;
        private const int FS1Symbols = 24;
        private const int ShortSyncSymbols = 12; // FS2, FS3, Channel Code
        private const int HeaderToPayload = 156; // symbols from the start of FS1 to the first payload frame: FS1 24, MI0 60, CC 12, MI1 60
        private const int CchOffset = 12; // symbols
        private const int TchOffset = 48; // symbols
        private const int TchSymbols = 36;
        private const int Tchs = 4;
        private const int VoiceFrameSamples = Tchs * AmbeDecoder.FrameSamples;
        private const float DetectCorrelation = 0.8f;
        private const float DetectShortCorrelation = 0.9f;
        private const int MaxFS1Errors = 6; // bits of 48
        private const int MaxShortSyncErrors = 1; // bits of 24, FS2 found while searching
        private const int MaxFrameSyncErrors = 3; // bits of 24, FS2 / FS3 / Channel Code where a frame is expected
        private const int MaxMissedFrames = 3; // 240 ms
        private const int TimingSearch = 2; // samples either side of the expected FS2
        private const int SyncWindow = 16;
        private const int VoiceWindow = 32;
        private const int StatusSlotCount = 8;
        private const int Crc7Generator = 0x09; // x^7 + x^3 + 1, TS 102 658 7.1
        private const int Crc8Generator = 0x07; // x^8 + x^2 + x + 1, TS 102 658 7.1
        private const int ModeData1 = 2; // TS 102 658 5.5.7
        private const int ModeData2 = 3;
        private const int ModeData3 = 4;

        private readonly SyncPattern _fs1 = new SyncPattern(0x57FF5F75D577, FS1Symbols); // TS 102 658 6.1.1
        private readonly SyncPattern _fs2 = new SyncPattern(0x5FF77D, ShortSyncSymbols); // TS 102 658 6.1.2
        private readonly SyncPattern _fs3 = new SyncPattern(0x7DDFF5, ShortSyncSymbols); // TS 102 658 6.1.3
        private readonly SymbolLevels _levels = new SymbolLevels();
        private readonly SymbolLevels _candidateLevels = new SymbolLevels();
        private readonly byte[] _dibits = new byte[FrameSymbols];
        private readonly byte[] _bits = new byte[2 * FrameSymbols];
        private readonly byte[] _work = new byte[120];
        private readonly byte[] _data = new byte[10];
        private readonly byte[] _ids = new byte[4 * 2];
        private readonly AmbeDecoder _ambe = new AmbeDecoder();
        private readonly int[] _syncErrors = new int[SyncWindow];
        private readonly int[] _voiceErrors = new int[VoiceWindow];
        private readonly DPMRStatus[] _statusSlots = new DPMRStatus[StatusSlotCount];
        private UnsafeBuffer _pcm;
        private double _samplesPerSymbol;
        private volatile bool _locked;
        private volatile DPMRStatus _lastStatus;
        private bool _confirmed;
        private bool _firstFrame; // the frame whose FS2 the search found: it cannot confirm itself
        private bool _headerPending;
        private double _headerStart;
        private double _frameStart;
        private long _searchPosition;
        private int _missed;
        private int _channelCode = -1;
        private DPMRActivity _activity;
        private int _mode = -1;
        private int _format = -1;
        private int _calledId = -1;
        private int _ownId = -1;
        private int _idParts;
        private long _lastHeard;
        private int _syncIndex;
        private int _syncCount;
        private int _syncErrorSum;
        private int _voiceIndex;
        private int _voiceCount;
        private int _voiceErrorSum;
        private int _statusSlot;

        public DPMRDecoder()
        {
            for (var i = 0; i < StatusSlotCount; i++)
            {
                _statusSlots[i] = new DPMRStatus();
            }
            _pcm = UnsafeBuffer.Create(VoiceFrameSamples, sizeof(float));
        }

        public double SymbolRate => 2400.0; // symbols/s, TS 102 658 14.2.1

        public double OuterDeviation => 1050.0; // Hz, TS 102 658 14.2.2.1

        public double ChannelBandwidth => 6250.0; // Hz, the 6,25 kHz channel

        // true while frames are followed: after a header, or after an FS2 confirmed by the next frame.
        public bool Locked => _locked && _confirmed;

        // Latest published status (any thread); null until the first frame.
        public DPMRStatus LastStatus => _lastStatus;

        public void Configure(double sampleRate)
        {
            _samplesPerSymbol = sampleRate / SymbolRate;
            Reset();
        }

        public void Reset()
        {
            Unlock();
            _searchPosition = 0;
            _channelCode = -1;
            _activity = DPMRActivity.None;
            ClearCall();
            _lastHeard = 0;
            _syncIndex = 0;
            _syncCount = 0;
            _syncErrorSum = 0;
            _voiceIndex = 0;
            _voiceCount = 0;
            _voiceErrorSum = 0;
        }

        public void Process(SampleHistory history, IVoiceSink sink)
        {
            var sps = _samplesPerSymbol;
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

                if (_headerPending)
                {
                    if (!history.Contains(_headerStart, _headerStart + HeaderToPayload * sps))
                    {
                        return;
                    }
                    DecodeHeader(history);
                    _headerPending = false;
                    continue;
                }

                if (_frameStart - TimingSearch < history.Start)
                {
                    _frameStart += FrameSymbols * sps;
                    continue;
                }
                if (!history.Contains(_frameStart - TimingSearch, _frameStart + FrameSymbols * sps + TimingSearch))
                {
                    return;
                }
                DecodeFrame(history, sink);
            }
        }

        #region Synchronisation

        private bool Search(SampleHistory history)
        {
            var sps = _samplesPerSymbol;
            var refine = (int)Math.Ceiling(sps);
            var position = Math.Max(_searchPosition, history.Start);
            var last = history.End - 2 - (long)Math.Ceiling((FS1Symbols - 1) * sps) - refine;

            while (position <= last)
            {
                var r1 = _fs1.Correlate(history, position, sps);
                if (r1 >= DetectCorrelation)
                {
                    var bestPosition = Refine(history, _fs1, position, r1, refine);
                    var errors = CheckSync(history, _fs1, bestPosition);
                    if (errors <= MaxFS1Errors)
                    {
                        _levels.CopyFrom(_candidateLevels);
                        AddSyncErrors(errors, 2 * FS1Symbols);
                        _headerStart = bestPosition;
                        _headerPending = true;
                        _frameStart = bestPosition + HeaderToPayload * sps;
                        _searchPosition = bestPosition + 1;
                        _locked = true;
                        _confirmed = true;
                        _missed = 0;
                        return true;
                    }
                }

                var r2 = _fs2.Correlate(history, position, sps);
                if (r2 >= DetectShortCorrelation)
                {
                    var bestPosition = Refine(history, _fs2, position, r2, refine);
                    var errors = CheckSync(history, _fs2, bestPosition);
                    if (errors <= MaxShortSyncErrors)
                    {
                        _levels.CopyFrom(_candidateLevels);
                        _frameStart = bestPosition;
                        _searchPosition = bestPosition + 1;
                        _locked = true;
                        _confirmed = false;
                        _firstFrame = true;
                        _missed = 0;
                        return true;
                    }
                }
                position++;
            }

            _searchPosition = position;
            return false;
        }

        private long Refine(SampleHistory history, SyncPattern pattern, long position, float r, int refine)
        {
            var best = r;
            var bestPosition = position;
            for (var d = 1; d <= refine; d++)
            {
                var rd = pattern.Correlate(history, position + d, _samplesPerSymbol);
                if (rd > best)
                {
                    best = rd;
                    bestPosition = position + d;
                }
            }
            return bestPosition;
        }

        // Measures the levels on a candidate sync into _candidateLevels and returns the bits in error.
        private int CheckSync(SampleHistory history, SyncPattern pattern, double start)
        {
            var sps = _samplesPerSymbol;
            pattern.MeasureLevels(history, start, sps, false, _candidateLevels);
            if (!_candidateLevels.Valid)
            {
                return int.MaxValue;
            }
            for (var k = 0; k < pattern.Symbols; k++)
            {
                _dibits[k] = _candidateLevels.Dibit(history.Sample(start + k * sps));
            }
            return pattern.BitErrors(_dibits, 0, false);
        }

        private void Unlock()
        {
            _locked = false;
            _confirmed = false;
            _firstFrame = false;
            _headerPending = false;
            _missed = 0;
        }

        #endregion

        #region Frames

        // Header frame after FS1: MI0 and MI1 carry the same Communications_Start (or other) message.
        private void DecodeHeader(SampleHistory history)
        {
            var sps = _samplesPerSymbol;
            ReadBits(history, _headerStart + FS1Symbols * sps, 60);
            if (!DecodeMessage(0))
            {
                ReadBits(history, _headerStart + (FS1Symbols + 60 + ShortSyncSymbols) * sps, 60);
                DecodeMessage(0);
            }

            ReadDibits(history, _headerStart + (FS1Symbols + 60) * sps, ShortSyncSymbols);
            var code = MatchChannelCode(0, out var errors);
            if (code >= 0 && errors <= MaxFrameSyncErrors)
            {
                _channelCode = code;
            }
            _lastHeard = Environment.TickCount64;
            Publish();
        }

        // MI field (120 bits in _bits from offset): descramble, de-interleave 12 x 10, 10 x Hamming(12,8), CRC8
        // (TS 102 658 7.6). Returns true when the CRC matches; the message then sets the call.
        private bool DecodeMessage(int offset)
        {
            DPMRCodes.Descramble(_bits, offset, 120);
            DPMRCodes.Deinterleave(_bits, offset, _work, 10);
            DPMRCodes.DecodeHamming(_work, 0, 10, _data);
            if (DPMRCodes.Crc(_data, 72, 8, Crc8Generator) != _data[9])
            {
                return false;
            }

            var messageType = DPMRCodes.Field(_data, 0, 4);
            if (messageType == 0)
            {
                ClearCall();
                _calledId = DPMRCodes.Field(_data, 4, 24);
                _ownId = DPMRCodes.Field(_data, 28, 24);
                _mode = DPMRCodes.Field(_data, 52, 3);
                _format = DPMRCodes.Field(_data, 57, 2);
                _idParts = 15;
                _activity = IsDataMode(_mode) ? DPMRActivity.Data : DPMRActivity.Voice;
                _ambe.Reset();
            }
            return true;
        }

        private void DecodeFrame(SampleHistory history, IVoiceSink sink)
        {
            var sps = _samplesPerSymbol;

            var best = 0.0f;
            var bestShift = 0;
            for (var shift = -TimingSearch; shift <= TimingSearch; shift++)
            {
                var r = _fs2.Correlate(history, _frameStart + shift, sps);
                if (r > best)
                {
                    best = r;
                    bestShift = shift;
                }
            }
            var frameSync = false;
            if (best >= DetectCorrelation)
            {
                var errors = CheckSync(history, _fs2, _frameStart + bestShift);
                if (errors <= MaxFrameSyncErrors)
                {
                    frameSync = true;
                    _levels.CopyFrom(_candidateLevels);
                    _frameStart += bestShift;
                    AddSyncErrors(errors, 2 * ShortSyncSymbols);
                }
            }

            ReadDibits(history, _frameStart, FrameSymbols);

            if (!frameSync)
            {
                if (_fs3.BitErrors(_dibits, 0, false) <= MaxFrameSyncErrors)
                {
                    _activity = DPMRActivity.End;
                    _lastHeard = Environment.TickCount64;
                    Unlock();
                    _searchPosition = (long)(_frameStart + (ShortSyncSymbols + TchSymbols) * sps);
                    Publish();
                    return;
                }
                var code = MatchChannelCode(0, out var codeErrors);
                if (code >= 0 && codeErrors <= MaxFrameSyncErrors && (_channelCode < 0 || code == _channelCode))
                {
                    frameSync = true;
                    _channelCode = code;
                }
            }

            var endPosition = (long)(_frameStart + FrameSymbols * sps);
            _frameStart += FrameSymbols * sps;
            var firstFrame = _firstFrame;
            _firstFrame = false;

            if (frameSync)
            {
                _missed = 0;
                if (!_firstFrame)
                {
                    _confirmed = true;
                }
            }
            else
            {
                if (_missed < MaxMissedFrames)
                {
                    _missed++;
                }
                if (_missed >= MaxMissedFrames || (!_confirmed && !firstFrame))
                {
                    Unlock();
                    _searchPosition = (long)_frameStart;
                    Publish();
                    return;
                }
            }

            for (var k = 0; k < FrameSymbols; k++)
            {
                _bits[2 * k] = (byte)(_dibits[k] >> 1);
                _bits[2 * k + 1] = (byte)(_dibits[k] & 1);
            }
            DecodeControl();
            _lastHeard = Environment.TickCount64;

            if (_confirmed && _activity != DPMRActivity.Data)
            {
                _activity = DPMRActivity.Voice;
                var pcmPtr = (float*)_pcm;
                for (var t = 0; t < Tchs; t++)
                {
                    _ambe.Decode(_bits, 2 * (TchOffset + t * TchSymbols), pcmPtr + t * AmbeDecoder.FrameSamples);
                    AddVoiceErrors(_ambe.Errors);
                }
                sink.WriteVoice(0, pcmPtr, VoiceFrameSamples, endPosition);
            }
            Publish();
        }

        // CCH (72 bits): descramble, de-interleave 12 x 6, 6 x Hamming(12,8), CRC7 over 41 bits (TS 102 658 7.5, 11.1):
        // FN (2), 12 bits of the called (FN 0, 1) or own (FN 2, 3) ID, M (3), V (2), F (2), EP, reserved, SLD (18), CRC (7).
        private void DecodeControl()
        {
            var offset = 2 * CchOffset;
            DPMRCodes.Descramble(_bits, offset, 72);
            DPMRCodes.Deinterleave(_bits, offset, _work, 6);
            DPMRCodes.DecodeHamming(_work, 0, 6, _data);
            if (DPMRCodes.Crc(_data, 41, 7, Crc7Generator) != (_data[5] & 0x7F))
            {
                return;
            }

            var frameNumber = DPMRCodes.Field(_data, 0, 2);
            var idPart = DPMRCodes.Field(_data, 2, 12);
            _ids[2 * frameNumber] = (byte)(idPart >> 8);
            _ids[2 * frameNumber + 1] = (byte)idPart;
            _idParts |= 1 << frameNumber;
            if ((_idParts & 3) == 3)
            {
                _calledId = (((_ids[0] << 8) | _ids[1]) << 12) | (_ids[2] << 8) | _ids[3];
            }
            if ((_idParts & 12) == 12)
            {
                _ownId = (((_ids[4] << 8) | _ids[5]) << 12) | (_ids[6] << 8) | _ids[7];
            }
            _mode = DPMRCodes.Field(_data, 14, 3);
            _format = DPMRCodes.Field(_data, 19, 2);
            _activity = IsDataMode(_mode) ? DPMRActivity.Data : DPMRActivity.Voice;
        }

        // The Channel Code nearest to the 12 dibits at offset; errors = bits that differ.
        private int MatchChannelCode(int offset, out int errors)
        {
            var received = 0;
            for (var k = 0; k < ShortSyncSymbols; k++)
            {
                received = (received << 2) | _dibits[offset + k];
            }
            var best = -1;
            errors = int.MaxValue;
            var codes = DPMRCodes.ChannelCodes;
            for (var i = 0; i < codes.Length; i++)
            {
                var distance = BlockCode.PopCount(received ^ codes[i]);
                if (distance < errors)
                {
                    errors = distance;
                    best = i;
                }
            }
            return best;
        }

        private void ReadDibits(SampleHistory history, double start, int symbols)
        {
            var sps = _samplesPerSymbol;
            for (var k = 0; k < symbols; k++)
            {
                _dibits[k] = _levels.Dibit(history.Sample(start + k * sps));
            }
        }

        private void ReadBits(SampleHistory history, double start, int symbols)
        {
            ReadDibits(history, start, symbols);
            for (var k = 0; k < symbols; k++)
            {
                _bits[2 * k] = (byte)(_dibits[k] >> 1);
                _bits[2 * k + 1] = (byte)(_dibits[k] & 1);
            }
        }

        private void ClearCall()
        {
            _mode = -1;
            _format = -1;
            _calledId = -1;
            _ownId = -1;
            _idParts = 0;
        }

        private static bool IsDataMode(int mode)
        {
            return mode == ModeData1 || mode == ModeData2 || mode == ModeData3;
        }

        #endregion

        #region Measurements and status

        // Rolling windows: the newest count replaces the oldest (Philosophy 5). Sync errors are kept as parts per
        // 1000 of the pattern's bits, so that FS1 (48 bits) and FS2 (24 bits) weigh alike.
        private void AddSyncErrors(int errors, int bits)
        {
            var permille = errors * 1000 / bits;
            _syncErrorSum += permille - _syncErrors[_syncIndex];
            _syncErrors[_syncIndex] = permille;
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
            status.Locked = Locked;
            status.ChannelCode = _channelCode;
            status.SyncBitErrorRate = _syncCount > 0 ? _syncErrorSum / (_syncCount * 1000.0f) : -1.0f;
            status.VoiceCorrections = _voiceCount > 0 ? (float)_voiceErrorSum / _voiceCount : -1.0f;
            status.Activity = _activity;
            status.CommunicationsMode = _mode;
            status.CommunicationsFormat = _format;
            status.CalledId = _calledId;
            status.OwnId = _ownId;
            status.LastHeard = _lastHeard;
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
    }
}
