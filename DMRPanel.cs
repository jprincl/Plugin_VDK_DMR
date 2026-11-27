using System;
using System.Text;
using System.Windows.Forms;

namespace SDRSharp.DMR
{
    // Plugin window: settings and the DMR read-outs in one panel (docked Top, vertical scroll from the host). Polls
    // the decoder's status ring (docs\04-streams-threads.md 4.7).
    public partial class DMRPanel : UserControl
    {
        private readonly VoiceProcessor _processor;
        private readonly DMRDecoder _decoder;
        private readonly Label[] _activityLabels;
        private readonly Label[] _callLabels;
        private readonly Label[] _sourceLabels;
        private readonly Label[] _destinationLabels;
        private readonly Label[] _aliasLabels;
        private readonly Label[] _privacyLabels;
        private readonly DMRActivity[] _activity = new DMRActivity[2];
        private readonly DMRCallType[] _callType = new DMRCallType[2];
        private readonly int[] _sourceId = new int[2];
        private readonly int[] _destinationId = new int[2];
        private readonly long[] _lastHeard = new long[2];
        private readonly int[] _aliasFormat = new int[2];
        private readonly int[] _aliasLength = new int[2];
        private readonly int[] _aliasParts = new int[2];
        private readonly bool[] _encrypted = new bool[2];
        private readonly byte[] _aliasData = new byte[2 * DMRStatus.AliasBytes];

        public DMRPanel(VoiceProcessor processor, DMRDecoder decoder)
        {
            _processor = processor;
            _decoder = decoder;

            InitializeComponent();

            this.AutoSize = true;
            this.Dock = DockStyle.Top;

            _activityLabels = new Label[] { ts1ActivityLabel, ts2ActivityLabel };
            _callLabels = new Label[] { ts1CallLabel, ts2CallLabel };
            _sourceLabels = new Label[] { ts1SourceLabel, ts2SourceLabel };
            _destinationLabels = new Label[] { ts1DestinationLabel, ts2DestinationLabel };
            _aliasLabels = new Label[] { ts1AliasLabel, ts2AliasLabel };
            _privacyLabels = new Label[] { ts1PrivacyLabel, ts2PrivacyLabel };

            enableCheckBox.Checked = _processor.Enabled;
            switch (_decoder.TimeSlots)
            {
                case DMRDecoder.SlotTS1:
                    ts1RadioButton.Checked = true;
                    break;

                case DMRDecoder.SlotTS2:
                    ts2RadioButton.Checked = true;
                    break;

                default:
                    bothRadioButton.Checked = true;
                    break;
            }
            bpKeyNumericUpDown.Value = Math.Min(Math.Max(_decoder.BasicPrivacyKey, (int)bpKeyNumericUpDown.Minimum), (int)bpKeyNumericUpDown.Maximum);

            enableCheckBox_ValueChanged(null, null);
            timeSlotRadioButton_CheckedChanged(null, null);
            bpKeyNumericUpDown_ValueChanged(null, null);
        }

        public void StopRefresh()
        {
            refreshTimer.Enabled = false;
        }

        private void enableCheckBox_ValueChanged(object sender, EventArgs e)
        {
            _processor.Enabled = enableCheckBox.Checked;
            refreshTimer.Enabled = enableCheckBox.Checked;
        }

        private void timeSlotRadioButton_CheckedChanged(object sender, EventArgs e)
        {
            if (ts1RadioButton.Checked)
            {
                _decoder.TimeSlots = DMRDecoder.SlotTS1;
            }
            else if (ts2RadioButton.Checked)
            {
                _decoder.TimeSlots = DMRDecoder.SlotTS2;
            }
            else
            {
                _decoder.TimeSlots = DMRDecoder.SlotBoth;
            }
        }

        private void bpKeyNumericUpDown_ValueChanged(object sender, EventArgs e)
        {
            _decoder.BasicPrivacyKey = (int)bpKeyNumericUpDown.Value;
        }

        private void refreshTimer_Tick(object sender, EventArgs e)
        {
            if (!_processor.Enabled)
            {
                var failure = _processor.Failure;
                statusLabel.Text = failure != null ? failure : "Disabled";
                return;
            }
            if (_processor.RateTooLow)
            {
                statusLabel.Text = "Rate too low: " + _processor.InputRate.ToString("0") + " S/s, needs " + _processor.MinSampleRate.ToString("0") + " S/s (widen the filter)";
                return;
            }

            var status = _decoder.LastStatus;
            if (status == null)
            {
                statusLabel.Text = "Searching, nothing received yet";
                return;
            }

            var created = status.Created;
            var locked = status.Locked;
            var source = status.Source;
            var colourCode = status.ColourCode;
            var syncErrorRate = status.SyncBitErrorRate;
            var voiceCorrections = status.VoiceCorrections;
            var bpKey = status.BasicPrivacyKey;
            Array.Copy(status.Activity, _activity, 2);
            Array.Copy(status.CallType, _callType, 2);
            Array.Copy(status.SourceId, _sourceId, 2);
            Array.Copy(status.DestinationId, _destinationId, 2);
            Array.Copy(status.LastHeard, _lastHeard, 2);
            Array.Copy(status.AliasFormat, _aliasFormat, 2);
            Array.Copy(status.AliasLength, _aliasLength, 2);
            Array.Copy(status.AliasParts, _aliasParts, 2);
            Array.Copy(status.Encrypted, _encrypted, 2);
            Array.Copy(status.AliasData, _aliasData, _aliasData.Length);

            var now = Environment.TickCount64;
            var gaps = _processor.GapCount;
            statusLabel.Text = (locked ? "Locked, " + SourceText(source) : "Searching") + ", updated " + ((now - created) * 0.001).ToString("0.0") + " s ago" + (gaps > 0 ? ", input gaps " + gaps : "");
            colourCodeLabel.Text = colourCode >= 0 ? colourCode.ToString() : "-";
            syncErrorsLabel.Text = syncErrorRate >= 0.0f ? (syncErrorRate * 100.0f).ToString("0.0") + " %" : "-";
            voiceErrorsLabel.Text = voiceCorrections >= 0.0f ? voiceCorrections.ToString("0.00") + " bits / frame" : "-";

            for (var s = 0; s < 2; s++)
            {
                var activity = _activity[s];
                _activityLabels[s].Text = activity == DMRActivity.None || _lastHeard[s] == 0 ? "-" : ActivityText(activity) + " (" + ((now - _lastHeard[s]) * 0.001).ToString("0.0") + " s ago)";
                _callLabels[s].Text = CallText(_callType[s]);
                _sourceLabels[s].Text = _sourceId[s] >= 0 ? _sourceId[s].ToString() : "-";
                _destinationLabels[s].Text = _destinationId[s] >= 0 ? _destinationId[s].ToString() : "-";
                _aliasLabels[s].Text = AliasText(s);
                _privacyLabels[s].Text = PrivacyText(s, bpKey);
            }
        }

        private string PrivacyText(int slot, int bpKey)
        {
            // A key set means the voice is being descrambled with it. The detected flag (Service Options privacy bit)
            // is shown too, so a mismatch is visible: "BP, key N" with the call not flagged still descrambles.
            if (bpKey >= 1)
            {
                return _encrypted[slot] ? "BP, key " + bpKey + " (flagged)" : "BP, key " + bpKey;
            }
            return _encrypted[slot] ? "Encrypted, no key" : "Clear";
        }

        private static string SourceText(DMRSource source)
        {
            switch (source)
            {
                case DMRSource.BaseStation:
                    return "repeater (BS sourced)";

                case DMRSource.MobileStation:
                    return "radio (MS sourced)";

                case DMRSource.DirectMode:
                    return "direct mode";

                default:
                    return "-";
            }
        }

        private static string ActivityText(DMRActivity activity)
        {
            switch (activity)
            {
                case DMRActivity.Voice:
                    return "Voice";

                case DMRActivity.Data:
                    return "Data";

                case DMRActivity.Idle:
                    return "Idle";

                case DMRActivity.End:
                    return "Call end";

                default:
                    return "-";
            }
        }

        private static string CallText(DMRCallType callType)
        {
            switch (callType)
            {
                case DMRCallType.Group:
                    return "Group";

                case DMRCallType.Private:
                    return "Private";

                default:
                    return "-";
            }
        }

        // Talker Alias, TS 102 361-2 5.4.3, 7.1.1.4, 7.1.1.5: the characters whose PDUs have arrived.
        private string AliasText(int slot)
        {
            var parts = _aliasParts[slot];
            if ((parts & 1) == 0)
            {
                return "-";
            }
            var format = _aliasFormat[slot];
            var length = _aliasLength[slot];
            var offset = slot * DMRStatus.AliasBytes;

            if (format == 0)
            {
                // 7-bit: header 49 bits (after format 2 + length 5), blocks 56 bits each, 7 bits per character
                var text = new StringBuilder();
                for (var c = 0; c < length; c++)
                {
                    var position = 7 + c * 7;
                    var lastPart = (position + 6) / 56;
                    if (lastPart > 3 || (parts & (1 << (position / 56))) == 0 || (parts & (1 << lastPart)) == 0)
                    {
                        break;
                    }
                    var value = 0;
                    for (var b = 0; b < 7; b++)
                    {
                        var p = position + b;
                        value = (value << 1) | ((_aliasData[offset + p / 8] >> (7 - p % 8)) & 1);
                    }
                    text.Append((char)value);
                }
                return text.ToString();
            }

            // 8-bit, UTF-8, UTF-16BE: the header's octets 3 .. 8 (6 octets), then octets 2 .. 8 of each block (7 octets)
            var bytes = new byte[27];
            var count = 0;
            for (var part = 0; part < 4; part++)
            {
                if ((parts & (1 << part)) == 0)
                {
                    break;
                }
                for (var i = part == 0 ? 1 : 0; i < 7; i++)
                {
                    bytes[count] = _aliasData[offset + part * 7 + i];
                    count++;
                }
            }
            var units = format == 3 ? 2 : 1;
            count = Math.Min(count, length * units);
            switch (format)
            {
                case 1:
                    return Encoding.Latin1.GetString(bytes, 0, count);

                case 2:
                    return Encoding.UTF8.GetString(bytes, 0, count);

                default:
                    return Encoding.BigEndianUnicode.GetString(bytes, 0, count - count % 2);
            }
        }
    }
}
