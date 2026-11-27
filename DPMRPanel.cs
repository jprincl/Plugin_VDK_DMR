using System;
using System.Windows.Forms;

namespace SDRSharp.DMR
{
    // Plugin window: settings and the dPMR read-outs in one panel (docked Top, vertical scroll from the host). Polls
    // the decoder's status ring (docs\04-streams-threads.md 4.7).
    public partial class DPMRPanel : UserControl
    {
        private readonly VoiceProcessor _processor;
        private readonly DPMRDecoder _decoder;

        public DPMRPanel(VoiceProcessor processor, DPMRDecoder decoder)
        {
            _processor = processor;
            _decoder = decoder;

            InitializeComponent();

            this.AutoSize = true;
            this.Dock = DockStyle.Top;

            enableCheckBox.Checked = _processor.Enabled;
            enableCheckBox_ValueChanged(null, null);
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
            var channelCode = status.ChannelCode;
            var syncErrorRate = status.SyncBitErrorRate;
            var voiceCorrections = status.VoiceCorrections;
            var activity = status.Activity;
            var mode = status.CommunicationsMode;
            var format = status.CommunicationsFormat;
            var calledId = status.CalledId;
            var ownId = status.OwnId;
            var lastHeard = status.LastHeard;

            var now = Environment.TickCount64;
            var gaps = _processor.GapCount;
            statusLabel.Text = (locked ? "Locked" : "Searching") + ", updated " + ((now - created) * 0.001).ToString("0.0") + " s ago" + (gaps > 0 ? ", input gaps " + gaps : "");
            channelCodeLabel.Text = channelCode >= 0 ? channelCode.ToString() : "-";
            syncErrorsLabel.Text = syncErrorRate >= 0.0f ? (syncErrorRate * 100.0f).ToString("0.0") + " %" : "-";
            voiceErrorsLabel.Text = voiceCorrections >= 0.0f ? voiceCorrections.ToString("0.00") + " bits / frame" : "-";
            activityLabel.Text = activity == DPMRActivity.None || lastHeard == 0 ? "-" : ActivityText(activity) + " (" + ((now - lastHeard) * 0.001).ToString("0.0") + " s ago)";
            modeLabel.Text = ModeText(mode);
            formatLabel.Text = FormatText(format);
            calledLabel.Text = calledId >= 0 ? calledId.ToString() : "-";
            ownLabel.Text = ownId >= 0 ? ownId.ToString() : "-";
        }

        private static string ActivityText(DPMRActivity activity)
        {
            switch (activity)
            {
                case DPMRActivity.Voice:
                    return "Voice";

                case DPMRActivity.Data:
                    return "Data";

                case DPMRActivity.End:
                    return "Call end";

                default:
                    return "-";
            }
        }

        // Communications Mode, TS 102 658 5.5.7
        private static string ModeText(int mode)
        {
            switch (mode)
            {
                case 0:
                    return "Voice";

                case 1:
                    return "Voice + slow data";

                case 2:
                    return "Data type 1";

                case 3:
                    return "Data type 2";

                case 4:
                    return "Packet data";

                case 5:
                    return "Voice + attached data";

                case 6:
                    return "Service by MI type";

                case 7:
                    return "Reserved";

                default:
                    return "-";
            }
        }

        // Communications Format, TS 102 658 5.5.6 (Mode 1 meanings; Mode 2 and 3 use other ones)
        private static string FormatText(int format)
        {
            switch (format)
            {
                case 0:
                    return "All call (F 0)";

                case 1:
                    return "Peer to peer (F 1)";

                case 2:
                    return "F 2";

                case 3:
                    return "F 3";

                default:
                    return "-";
            }
        }
    }
}
