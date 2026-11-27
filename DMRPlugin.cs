using SDRSharp.Common;
using SDRSharp.Radio;
using System.Windows.Forms;

namespace SDRSharp.DMR
{
    public class DMRPlugin : ISharpPlugin, ICanLazyLoadGui, ISupportStatus, IExtendedNameProvider
    {
        private ISharpControl _control;
        private DMRDecoder _decoder;
        private DecodedAudioProcessor _audio;
        private VoiceProcessor _processor;
        private DMRPanel _configGui;

        public UserControl Gui
        {
            get
            {
                LoadGui();
                return _configGui;
            }
        }

        public bool IsActive => _processor.Enabled;

        public string DisplayName => "DMR Decoder";

        public string Category => SharpConstants.CategoryNameAudio;

        public string MenuItemName => "DMR Decoder";

        public void Initialize(ISharpControl control)
        {
            _control = control;

            _decoder = new DMRDecoder();
            _decoder.TimeSlots = Utils.GetIntSetting("plugin.dmr.timeSlots", DMRDecoder.SlotBoth);
            _decoder.BasicPrivacyKey = Utils.GetIntSetting("plugin.dmr.bpKey", 0);
            _audio = new DecodedAudioProcessor();
            _processor = new VoiceProcessor(_decoder, _audio);

            _control.RegisterStreamHook(_processor, ProcessorType.PreIF);
            _control.RegisterStreamHook(_audio, ProcessorType.PreAF);

            _processor.Enabled = Utils.GetBooleanSetting("plugin.dmr.enabled");
        }

        public void Close()
        {
            Utils.SaveSetting("plugin.dmr.enabled", _processor.Enabled);
            Utils.SaveSetting("plugin.dmr.timeSlots", _decoder.TimeSlots);
            Utils.SaveSetting("plugin.dmr.bpKey", _decoder.BasicPrivacyKey);

            _processor.Enabled = false;
            if (_configGui != null)
            {
                _configGui.StopRefresh();
            }

            _processor.Dispose();
        }

        public void LoadGui()
        {
            if (_configGui == null)
            {
                _configGui = new DMRPanel(_processor, _decoder);
            }
        }
    }

    public class DPMRPlugin : ISharpPlugin, ICanLazyLoadGui, ISupportStatus, IExtendedNameProvider
    {
        private ISharpControl _control;
        private DPMRDecoder _decoder;
        private DecodedAudioProcessor _audio;
        private VoiceProcessor _processor;
        private DPMRPanel _configGui;

        public UserControl Gui
        {
            get
            {
                LoadGui();
                return _configGui;
            }
        }

        public bool IsActive => _processor.Enabled;

        public string DisplayName => "dPMR Decoder";

        public string Category => SharpConstants.CategoryNameAudio;

        public string MenuItemName => "dPMR Decoder";

        public void Initialize(ISharpControl control)
        {
            _control = control;

            _decoder = new DPMRDecoder();
            _audio = new DecodedAudioProcessor();
            _processor = new VoiceProcessor(_decoder, _audio);

            _control.RegisterStreamHook(_processor, ProcessorType.PreIF);
            _control.RegisterStreamHook(_audio, ProcessorType.PreAF);

            _processor.Enabled = Utils.GetBooleanSetting("plugin.dpmr.enabled");
        }

        public void Close()
        {
            Utils.SaveSetting("plugin.dpmr.enabled", _processor.Enabled);

            _processor.Enabled = false;
            if (_configGui != null)
            {
                _configGui.StopRefresh();
            }

            _processor.Dispose();
        }

        public void LoadGui()
        {
            if (_configGui == null)
            {
                _configGui = new DPMRPanel(_processor, _decoder);
            }
        }
    }
}
