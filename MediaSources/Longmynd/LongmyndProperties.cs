using opentuner.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static FTD2XX_NET.FTDI;
using System.Drawing;
using opentuner.MediaSources.Minitiouner;
using FlyleafLib.MediaFramework.MediaFrame;
using LibVLCSharp.Shared;
using Vortice.MediaFoundation;
using Serilog;
using System.Globalization;

namespace opentuner.MediaSources.Longmynd
{
    public enum LongmyndPropertyCommands
    {
        SETFREQUENCY,
        SETPRESET,
        SETTSLOCAL,
        SETRFINPUTA,
        SETRFINPUTB,
        LNBA_OFF,
        LNBA_VERTICAL,
        LNBA_HORIZONTAL,
        LNBB_OFF,
        LNBB_VERTICAL,
        LNBB_HORIZONTAL,
        SETOFFSET,
        SETSYMBOLRATE
    }

    public partial class LongmyndSource
    {
        // Feeds the info line above the video (raised from the websocket monitor message, #130).
        public override event SourceDataChange OnSourceData;

        // properties management
        Control _parent = null;

        private static DynamicPropertyGroup _tuner1_properties = null;
        private static DynamicPropertyGroup _source_properties = null;

        // context menu strip
        ContextMenuStrip _genericContextStrip;

        private List<StoredFrequency> _frequency_presets = null;

        private Panel _expert_panel = null;
        private ExpertTunerView _expert_1 = null;
        private Panel _tsinfo_panel = null;
        private TsInfoTunerView _tsinfo_1 = null;
        private Panel _frequency_panel = null;
        private FrequencyTunerView _frequency_1 = null;

        // extra tabs next to "Properties": the views of the MiniTiouner that Longmynd gives the data for
        public override List<KeyValuePair<string, Control>> GetExtraTabs()
        {
            var tabs = new List<KeyValuePair<string, Control>>();

            if (_expert_panel != null)
                tabs.Add(new KeyValuePair<string, Control>("Expert", _expert_panel));

            if (_tsinfo_panel != null)
                tabs.Add(new KeyValuePair<string, Control>("TS Info", _tsinfo_panel));

            if (_frequency_panel != null)
                tabs.Add(new KeyValuePair<string, Control>("Special", _frequency_panel));

            return tabs;
        }

        // Title of the Properties tab of this tuner. Without it MainForm builds no tab entries for the right click menu of the video,
        // and with one stream and no tabs in the menu the right click only switches the info line.
        public override string GetPropertiesTabTitle(int device)
        {
            return device == 0 ? "Properties" : null;
        }

        // the colour of the selected tuner in its groups, like with the MiniTiouner
        public override void SetTunerHighlight(int device, System.Drawing.Color color)
        {
            System.Drawing.Color first = device == 0 ? color : System.Drawing.Color.Empty;

            _tuner1_properties?.SetHighlight(first);
            _expert_1?.SetHighlight(first);
            _tsinfo_1?.SetHighlight(first);
            _frequency_1?.SetHighlight(first);
        }

        private bool BuildSourceProperties()
        {
            if (_parent == null)
            {
                Log.Information("Fatal Error: No Properties Panel");
                return false;
            }

            _genericContextStrip = new ContextMenuStrip();
            _genericContextStrip.Opening += _genericContextStrip_Opening;


            _tuner1_properties = ConfigureTunerProperties(1);

            // "Expert" tab: constellation, gauges and error counts, without the chip register lamps (Longmynd does not report them)
            _expert_panel = new Panel();
            _expert_panel.Dock = DockStyle.Fill;
            _expert_panel.AutoScroll = true;
            opentuner.DarkTheme.DarkScrollBars(_expert_panel);
            _expert_panel.Padding = new Padding(0, 0, 0, 14);
            _expert_1 = new ExpertTunerView("Tuner 1", _expert_panel, false);

            // "TS Info" tab (MainForm adds it next to "Properties" via GetExtraTabs), the same view as with the MiniTiouner
            _tsinfo_panel = new Panel();
            _tsinfo_panel.Dock = DockStyle.Fill;
            _tsinfo_panel.AutoScroll = true;
            opentuner.DarkTheme.DarkScrollBars(_tsinfo_panel);
            _tsinfo_1 = new TsInfoTunerView("Tuner 1", _tsinfo_panel, () => _testModeParser ?? _tsParser);

            // "Special" tab: symbol rate buttons, derotator and the tuning trim (the capture range cannot be changed with Longmynd)
            _frequency_panel = new Panel();
            _frequency_panel.Dock = DockStyle.Fill;
            _frequency_panel.AutoScroll = true;
            opentuner.DarkTheme.DarkScrollBars(_frequency_panel);
            _freq_correction_ppm = _settings.FreqCorrectionPpm;
            _frequency_1 = new FrequencyTunerView("Tuner 1", _frequency_panel, false);
            _frequency_1.SetTrim(0, _freq_correction_ppm);
            _frequency_1.TrimChanged += (capture, correction) => ApplyTunerTrim(capture, correction);
            _frequency_1.SymbolRateSelected += rate =>
            {
                if (requested_frequency_0 > 0)
                    SetFrequency(0, requested_frequency_0, rate, true);
            };

            muted = _settings.DefaultMuted;
            preMute = (int)_settings.DefaultVolume;
            _tuner1_properties.UpdateValue("balance_slider_1", _settings.DefaultBalance.ToString());

            if (!_settings.DefaultMuted)
            {
                _tuner1_properties.UpdateValue("volume_slider_1", _settings.DefaultVolume.ToString());
                _settings.DefaultVolume = (uint)preMute;        // restore as changed by update volume_slider function
                _tuner1_properties.UpdateMuteButtonColor("media_controls_1", Color.Transparent);
            }
            else
            {
                _tuner1_properties.UpdateValue("volume_slider_1", "0");
                _settings.DefaultVolume = (uint)preMute;        // restore as changed by update volume_slider function
                _tuner1_properties.UpdateMuteButtonColor("media_controls_1", Color.PaleVioletRed);
            }

            // source properties
            _source_properties = new DynamicPropertyGroup("Longmynd Properties", _parent);
            _source_properties.AddItem("source_ip", "IP Address");
            _source_properties.AddItem("source_ts_ip", "TS IP", _genericContextStrip);
            _source_properties.UpdateColor("source_ts_ip", Color.PaleVioletRed);

            return true;
        }

        private DynamicPropertyGroup ConfigureTunerProperties(int tuner)
        {
            DynamicPropertyGroup dynamicPropertyGroup = new DynamicPropertyGroup("Tuner " + tuner.ToString(), _parent);
            dynamicPropertyGroup.OnSlidersChanged += DynamicPropertyGroup_OnSliderChanged;
            dynamicPropertyGroup.OnMediaButtonPressed += DynamicPropertyGroup_OnMediaButtonPressed;

            dynamicPropertyGroup.AddItem("demodstate", "Demod State", Color.PaleVioletRed);
            dynamicPropertyGroup.AddItem("ts_status", "TS Status");
            dynamicPropertyGroup.AddItem("mer", "MER");
            dynamicPropertyGroup.AddItem("cn_needed", "C/N needed");
            //dynamicPropertyGroup.AddItem("db_margin", "db Margin");
            dynamicPropertyGroup.AddItem("rf_input_level", "RF Input Level");
            dynamicPropertyGroup.AddItem("rf_input", "RF Input");
            dynamicPropertyGroup.AddItem("requested_freq", "Requested Freq"); //, _genericContextStrip);
            dynamicPropertyGroup.AddItem("symbol_rate", "Symbol Rate");
            dynamicPropertyGroup.AddItem("offset", "Freq Offset");
            dynamicPropertyGroup.AddItem("modcod", "Modcod");
            //dynamicPropertyGroup.AddItem("lna_gain", "LNA Gain");
            dynamicPropertyGroup.AddItem("ber", "BER");
            dynamicPropertyGroup.AddItem("freq_carrier_offset", "Freq Carrier Offset");
            dynamicPropertyGroup.AddItem("stream_format", "Stream Format");
            dynamicPropertyGroup.AddItem("service_name", "Service Name");
            dynamicPropertyGroup.SetValueBold("service_name");
            dynamicPropertyGroup.SetValueTextColor("service_name", Color.Orange);
            dynamicPropertyGroup.AddItem("service_name_provider", "Service Name Provider");
            dynamicPropertyGroup.AddItem("null_packets", "Null Packets");
            dynamicPropertyGroup.AddItem("video_codec", "Video Codec");
            dynamicPropertyGroup.AddItem("video_resolution", "Video Resolution");
            dynamicPropertyGroup.AddItem("audio_info", "Audio Info");
            dynamicPropertyGroup.AddBalanceSlider("balance_slider_" + tuner.ToString(), "Balance");
            dynamicPropertyGroup.AddSlider("volume_slider_" + tuner.ToString(), "Volume", 0, 200);
            dynamicPropertyGroup.AddMediaControls("media_controls_" + tuner.ToString(), "Media Controls", showStopTS: false);
            return dynamicPropertyGroup;
        }


        private int preMute = 50;
        private const int MinUnmuteVolume = 10;   // of 200
        private bool muted = true;
        private int indicatorStatus = 0;


//        public void SetIndicator(ref int indicatorInput, PropertyIndicators indicator)
//        {
//            indicatorInput |= (byte)(1 << (int)indicator);
//        }

//        public void ClearIndicator(ref int indicatorInput, PropertyIndicators indicator)
//        {
//            indicatorInput &= (byte)~(1 << (int)indicator);
//        }

        private void DynamicPropertyGroup_OnMediaButtonPressed(string key, int function)
        {
            switch (function)
            {
                case 5: // TELE: the station's text (#341)
                    RaiseStationTextButton(0);
                    break;
                case 0: // mute
                    if (!muted)
                    {
                        preMute = _media_player.GetVolume();
                        _media_player.SetVolume(0);
                        _tuner1_properties.UpdateValue("volume_slider_1", "0");
                        _settings.DefaultVolume = (byte)preMute;
                        _settings.DefaultMuted = muted = true;
                        _tuner1_properties.UpdateMuteButtonColor("media_controls_1", Color.PaleVioletRed);
                    }
                    else
                    {
                        preMute = Math.Max(preMute, MinUnmuteVolume);   // unmuting a stream that was at 0 must be heard
                        _media_player.SetVolume(preMute);
                        _tuner1_properties.UpdateValue("volume_slider_1", preMute.ToString());
                        _settings.DefaultMuted = muted = false;
                        _tuner1_properties.UpdateMuteButtonColor("media_controls_1", Color.Transparent);
                    }
                    break;
                case 1: // snapshot
                    Log.Information("Snapshot");
                    if (playing)
                        _media_player.SnapShot(_mediaPath + CommonFunctions.GenerateTimestampFilename() + ".png");
                    break;
                case 2: // record
                    Log.Information("Record");

                    if (_recorder.record)
                    {
                        _recorder.record = false;    // stop recording
//                        ClearIndicator(ref indicatorStatus, PropertyIndicators.RecordingIndicator);
                        _tuner1_properties.UpdateRecordButtonColor("media_controls_1", Color.Transparent);
                    }
                    else
                    {
                        // are we locked onto a signal ? (test mode: no Longmynd status, the video running means TS data is there)
                        if (demodState >= 3 || (_settings.TestMode && playing))
                        {
                            _recorder.record = true;     // start recording
//                            SetIndicator(ref indicatorStatus, PropertyIndicators.RecordingIndicator);
                            _tuner1_properties.UpdateRecordButtonColor("media_controls_1", opentuner.Utilities.CommonFunctions.RecordActiveColor);
                        }
                        else
                        {
                            Log.Information("Can't record, not locked to a signal");
                        }
                    }

                    _tuner1_properties.UpdateValue("media_controls_1", indicatorStatus.ToString());

                    break;

                case 3: // stream
                    Log.Information("UDP Stream");

                    
                    if ( _streamer.stream)
                    {
                        _streamer.stream = false;   
//                        ClearIndicator(ref indicatorStatus, PropertyIndicators.StreamingIndicator);
                        _tuner1_properties.UpdateStreamButtonColor("media_controls_1", Color.Transparent);
                    }
                    else
                    {
                        if (demodState >= 3 || (_settings.TestMode && playing))
                        {
                            _streamer.stream = true;
//                            SetIndicator(ref indicatorStatus, PropertyIndicators.StreamingIndicator);
                            _tuner1_properties.UpdateStreamButtonColor("media_controls_1", opentuner.Utilities.CommonFunctions.UdpActiveColor);
                        }
                    }

                    _tuner1_properties.UpdateValue("media_controls_1", indicatorStatus.ToString());

                    break;

            }
        }

        private void DynamicPropertyGroup_OnSliderChanged(string key, int value)
        {
            switch (key)
            {
                case "volume_slider_1":
                    // volume 0 is a mute (the Mute button follows), any other value cancels the mute
                    _settings.DefaultMuted = muted = (value == 0);
                    _media_player?.SetVolume(value);
                    _settings.DefaultVolume = (byte)value;
                    _tuner1_properties.UpdateMuteButtonColor("media_controls_1", value == 0 ? Color.PaleVioletRed : Color.Transparent);
                    break;
                case "balance_slider_1":
                    _settings.DefaultBalance = value;
                    _media_player?.SetBalance(value);
                    break;
            }
        }

        private void UpdateMediaProperties(int player, MediaStatus media_status)
        {
            int tuner = player + 1;

            DynamicPropertyGroup _tuner = _tuner1_properties;

            _tuner.UpdateTitle("Tuner " + tuner.ToString() + " - " + _media_player.GetName());

            string video_res = media_status.ResolutionText();

            TSParserThread parser = _testModeParser ?? _tsParser;
            TSAnalysis analysis = parser != null ? parser.Analyzer.Get() : default(TSAnalysis);
            _tuner.UpdateValue("video_codec", MediaStatus.VideoCodecText(media_status.VideoCodec, analysis));
            _tuner.UpdateValueTextColor("video_codec", MediaStatus.VideoCodecColor(analysis.Av1Label));
            _tuner.UpdateValue("video_resolution", MediaStatus.VideoResolutionText(video_res, analysis));
            _tuner.UpdateValue("audio_info", media_status.AudioInfoText(analysis));

            last_video_codec_0 = media_status.VideoCodec;
            last_audio_codec_0 = media_status.AudioCodecText(analysis);
        }




        private void _genericContextStrip_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            ContextMenuStrip contextMenuStrip = (ContextMenuStrip)sender;
            Log.Information("Opening Context Menu :" + contextMenuStrip.SourceControl.Name);

            contextMenuStrip.Items.Clear();

            switch (contextMenuStrip.SourceControl.Name)
            {
                // change frequency
                case "requested_freq":
                    contextMenuStrip.Items.Add(ConfigureMenuItem("Change Frequency", LongmyndPropertyCommands.SETFREQUENCY, 0));
                    break;
                case "source_ts_ip":
                    // get local ip's
                    if (_settings.TestMode)
                    {
                        // no Longmynd to tell
                    }
                    else if (_TsAddress.Length == 0)
                    {
                        Log.Information("Warning: No Ip's detected");
                    }
                    else
                    {
                        contextMenuStrip.Items.Add(ConfigureMenuItem("Update TS to " + _TsAddress, LongmyndPropertyCommands.SETTSLOCAL, 0));
                    }
                    break;
            }

        }

        private ToolStripMenuItem ConfigureMenuItem(string Text, LongmyndPropertyCommands command, int option)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(Text);
            item.Click += (sender, e) =>
            {
                properties_OnPropertyMenuSelect(command, option);
            };

            return item;
        }

        public override Dictionary<string, string> GetSignalData(int device)
        {
            Dictionary<string, string> data = new Dictionary<string, string>();

            // Gets a NumberFormatInfo associated with the en-US culture.
            NumberFormatInfo nfi = new CultureInfo("en-US", false).NumberFormat;

            if (device == 0)
            {
                data.Add("ServiceName", last_service_name_0);
                data.Add("ServiceProvider", last_service_provider_0);
                data.Add("dbMargin", last_dbm_0);
                data.Add("Mer", last_mer_0);
                data.Add("SR", current_sr_0.ToString());
                data.Add("VideoCodec", last_video_codec_0);
                data.Add("AudioCodec", last_audio_codec_0);
                data.Add("Frequency", ((float)(current_frequency_0 + _settings.Offset1) / 1000.0f).ToString("F", nfi));
                data.Add("TSErrors", MinitiounerSource.TsErrorText(_testModeParser ?? _tsParser, ts_thread));
            }

            return data;
        }


        // Tells the Longmynd where to send the TS: the menu entry "Update TS to ..." of the TS IP, and at connect (#247)
        private void UpdateTsAddress(int option)
        {
            if (_TsAddress.Length == 0)
                return;

            Log.Information("Updating TS Ip to " + _TsAddress);

            if (_settings.DefaultInterface == 0)
            {
                // websocket
                WSSetTS(_TsAddress, _settings.TS_Port);
            }
            else
            {
                // mqtt
                MqttSetTS(_TsAddress, _settings.TS_Port);
            }

            // reset status
            VideoChangeCB?.Invoke(option + 1, false);
            playing = false;
            _tuner1_properties.UpdateColor("demodstate", Color.PaleVioletRed);
            demodState = -1;
        }

        private void properties_OnPropertyMenuSelect(LongmyndPropertyCommands command, int option)
        {
            Log.Information("Config Change: " + command.ToString() + " - " + option.ToString());

            switch (command)
            {
                case LongmyndPropertyCommands.SETFREQUENCY:
                    MessageBox.Show("Change Frequency");
                    break;

                case LongmyndPropertyCommands.SETTSLOCAL:
                    UpdateTsAddress(option);
                    break;

                default:
                    Log.Information("Unconfigured Command Change - " + command.ToString());
                    break;
            }
        }

        public override void UpdateFrequencyPresets(List<StoredFrequency> FrequencyPresets)
        {
            _frequency_presets = FrequencyPresets;
        }

        public override void UpdateVolume(int device, int volume)
        {
            if (_media_player == null)
                return;

            int new_volume = _media_player.GetVolume() + volume;

            if (new_volume < 0) new_volume = 0;
            if (new_volume > 200) new_volume = 200;

            _media_player.SetVolume(new_volume);

            _tuner1_properties?.UpdateValue("volume_slider_1", new_volume.ToString());
        }

        // The Mute button of the Properties group, for the right click menu of the video and the M key.
        public override void ToggleMute(int device)
        {
            if (device != 0 || _tuner1_properties == null || _media_player == null)
                return;

            DynamicPropertyGroup_OnMediaButtonPressed("media_controls_1", 0);
        }

        public override bool? IsMuted(int device)
        {
            if (device != 0 || _media_player == null)
                return null;

            return muted;
        }

        public override void ToggleUdpStream(int device)
        {
            if (device != 0 || _streamer == null)
                return;

            DynamicPropertyGroup_OnMediaButtonPressed("media_controls_1", 3);
        }

        public override bool? IsUdpStreaming(int device)
        {
            if (device != 0 || _streamer == null)
                return null;

            return _streamer.stream;
        }

        public override bool? IsSteadyStream(int device)
        {
            if (device != 0 || _streamer == null)
                return null;

            return _streamer.steady;
        }

        public override void SetSteadyStream(int device, bool steady)
        {
            if (device != 0 || _streamer == null)
                return;

            _streamer.steady = steady;
            if (steady && !_streamer.stream)
                ToggleUdpStream(device);
        }

        public override void ToggleRecording(int device)
        {
            if (device != 0 || _recorder == null)
                return;

            DynamicPropertyGroup_OnMediaButtonPressed("media_controls_1", 2);
        }

        public override bool? IsRecording(int device)
        {
            if (device != 0 || _recorder == null)
                return null;

            return _recorder.record;
        }

        public override void SetStationTextState(int device, opentuner.Utilities.TeleState state)
        {
            if (device == 0)
                _tuner1_properties?.UpdateTeleButton("media_controls_1", state);
        }

        // Audio balance of that tuner (#257): the slider in the Properties follows and sets the player and the setting.
        public override void SetBalance(int device, int balance)
        {
            if (device != 0)
                return;

            balance = opentuner.MediaPlayers.AudioBalance.Clamp(balance);
            if (_tuner1_properties != null)
                _tuner1_properties.UpdateValue("balance_slider_1", balance.ToString());
            else
                _media_player?.SetBalance(balance);
        }

        public override bool SupportsBalance(int device)
        {
            return device == 0 && _media_player != null && _media_player.SupportsBalance;
        }

        public override int GetBalance(int device)
        {
            return device == 0 ? _settings.DefaultBalance : 0;
        }

        public override int GetVolume(int device)
        {
            if (_media_player == null)
                return -1;

            return _media_player.GetVolume();
        }
    }
}
