using opentuner.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;
using opentuner.MediaSources.Longmynd;
using opentuner.MediaSources.Minitiouner;
using Serilog;
using System.Globalization;

namespace opentuner.MediaSources.WinterHill
{
    public partial class WinterHillSource
    {
        private Control _parent;

        private DynamicPropertyGroup[] _tuner_properties = new DynamicPropertyGroup[4];

        // the receiver selected by a click on its video: its group gets the border colour, the others the normal one
        public override void SetTunerHighlight(int device, System.Drawing.Color color)
        {
            if (device >= 0)
                ShowReceiverPair(device / ReceiversPerPage);

            for (int c = 0; c < _tuner_properties.Length; c++)
            {
                System.Drawing.Color tuner_color = c == device ? color : System.Drawing.Color.Empty;
                _tuner_properties[c]?.SetHighlight(tuner_color);
                _tsinfo_views[c]?.SetHighlight(tuner_color);
            }
        }

        // "TS Info" tab next to "Properties" (MainForm adds it via GetExtraTabs), the same view as with the MiniTiouner and Longmynd (#201)
        private Panel _tsinfo_panel = null;
        private TsInfoTunerView[] _tsinfo_views = new TsInfoTunerView[4];

        // Like a MiniTiouner board, the Properties and the TS Info page show two receivers at a time: receivers 1 and 2 or 3 and 4,
        // the pair of the receiver that was selected last (click on its video). The video fields are in the same order, see
        // VideoGridByColumns: 1 top left, 2 bottom left, 3 top right, 4 bottom right.
        private const int ReceiversPerPage = 2;
        private Panel[] _property_pages = new Panel[2];
        private Panel[] _tsinfo_pages = new Panel[2];

        public override bool VideoGridByColumns { get { return ts_devices == 4; } }

        private static Panel NewPairPanel()
        {
            var panel = new Panel();
            panel.Dock = DockStyle.Fill;
            panel.AutoScroll = true;
            opentuner.DarkTheme.DarkScrollBars(panel);
            return panel;
        }

        private void ShowReceiverPair(int pair)
        {
            for (int i = 0; i < 2; i++)
            {
                if (_property_pages[i] != null)
                    _property_pages[i].Visible = i == pair;
                if (_tsinfo_pages[i] != null)
                    _tsinfo_pages[i].Visible = i == pair;
            }
        }
        public override List<KeyValuePair<string, Control>> GetExtraTabs()
        {
            var tabs = new List<KeyValuePair<string, Control>>();

            if (_tsinfo_panel != null)
                tabs.Add(new KeyValuePair<string, Control>("TS Info", _tsinfo_panel));

            return tabs;
        }

        // Title of the Properties tab (MainForm builds the tab entries of the right click menu of the video from it)
        public override string GetPropertiesTabTitle(int device)
        {
            return "Properties";
        }
        private DynamicPropertyGroup _source_properties;

        ContextMenuStrip _genericContextStrip;

        private List<StoredFrequency> _frequency_presets = null;

        Dictionary<int, string> scanstate_lookup = new Dictionary<int, string>()
        {
            { 0 , "Hunting" },
            { 1 , "Header" },
            { 2 , "Lock DVB-S2" },
            { 3 , "Lock DVB-S" },
            { 0x80 , "Lost" },
            { 0x81 , "Timeout" },
            { 0x82 , "Idle" },
        };


        private bool BuildSourceProperties()
        {
            if (_parent == null)
            {
                Log.Information("Fatal Error: No Properties Panel");
                return false;
            }

            _genericContextStrip = new ContextMenuStrip();
            _genericContextStrip.Opening += _genericContextStrip_Opening;


            // the pages of the receiver pairs fill the panel, the group of the hardware docks above them (added after them)
            for (int page = 0; page < (ts_devices > ReceiversPerPage ? 2 : 1); page++)
            {
                _property_pages[page] = NewPairPanel();
                _parent.Controls.Add(_property_pages[page]);
            }

            for (int c = ts_devices-1; c >= 0; c--)
            {
                _tuner_properties[c] = new DynamicPropertyGroup("Tuner " +  (c+1).ToString(), _property_pages[c / ReceiversPerPage]);
                _tuner_properties[c].setID(c);  // set this before creating any items
                _tuner_properties[c].OnSlidersChanged += WinterHillSource_OnSlidersChanged;
                _tuner_properties[c].OnMediaButtonPressed += WinterHillSource_OnMediaButtonPressed;
                _tuner_properties[c].AddItem("demodstate", "Demod State", Color.PaleVioletRed);
                _tuner_properties[c].AddItem("mer", "MER");
                _tuner_properties[c].AddItem("cn_needed", "C/N needed");

                if (hw_device == 2) // picotuner
                {
                    _tuner_properties[c].AddItem("rf_input", "RF Input", _genericContextStrip);
                }
                
                _tuner_properties[c].AddItem("frequency", "Requested Freq" ,_genericContextStrip);
                _tuner_properties[c].AddItem("nim_frequency", "Nim Frequency");
                _tuner_properties[c].AddItem("symbol_rate", "Symbol Rate", _genericContextStrip);
                _tuner_properties[c].AddItem("offset", "Freq Offset", _genericContextStrip);
                _tuner_properties[c].AddItem("modcod", "Modcod");
                _tuner_properties[c].AddItem("service_name", "Service Name");
                _tuner_properties[c].SetValueBold("service_name");
                _tuner_properties[c].SetValueTextColor("service_name", Color.Orange);
                _tuner_properties[c].AddItem("service_name_provider", "Service Name Provider");
                _tuner_properties[c].AddItem("null_packets", "Null Packets");
                _tuner_properties[c].AddItem("video_codec", "Video Codec");
                _tuner_properties[c].AddItem("video_resolution", "Video Resolution");
                _tuner_properties[c].AddItem("audio_info", "Audio Info");
                _tuner_properties[c].AddBalanceSlider("balance_slider_" + c.ToString(), "Balance");
                _tuner_properties[c].AddSlider("volume_slider_" + c.ToString(), "Volume", 0, 200);
                _tuner_properties[c].AddMediaControls("media_controls_" + c.ToString(), "Media Controls", showStopTS: false);

                muted[c] = _settings.DefaultMuted[c];
                preMute[c] = (int)_settings.DefaultVolume[c];
                _tuner_properties[c].UpdateValue("balance_slider_" + c.ToString(), _settings.DefaultBalance[c].ToString());

                if (!_settings.DefaultMuted[c])
                {
                    _tuner_properties[c].UpdateValue("volume_slider_" + c.ToString(), _settings.DefaultVolume[c].ToString());
                    _settings.DefaultVolume[c] = (uint)preMute[c];  // restore as changed by update volume_slider function
                    _tuner_properties[c].UpdateMuteButtonColor("media_controls_" + c.ToString(), Color.Transparent);
                }
                else
                {
                    _tuner_properties[c].UpdateValue("volume_slider_" + c.ToString(), "0");
                    _settings.DefaultVolume[c] = (uint)preMute[c];  // restore as changed by update volume_slider function
                    _tuner_properties[c].UpdateMuteButtonColor("media_controls_" + c.ToString(), Color.PaleVioletRed);
                }
            }

            // "TS Info" tab: one group per receiver, in the order of the receivers (the view stacks itself by the order of creation)
            _tsinfo_panel = new Panel();
            _tsinfo_panel.Dock = DockStyle.Fill;
            for (int page = 0; page < (ts_devices > ReceiversPerPage ? 2 : 1); page++)
            {
                _tsinfo_pages[page] = NewPairPanel();
                _tsinfo_panel.Controls.Add(_tsinfo_pages[page]);
            }
            for (int c = 0; c < ts_devices; c++)
            {
                int receiver = c;
                _tsinfo_views[c] = new TsInfoTunerView("Tuner " + (c + 1).ToString(), _tsinfo_pages[c / ReceiversPerPage], () => _ts_parsers[receiver]);
            }

            // source properties
            _source_properties = new DynamicPropertyGroup(hw_device == 1 ? "WinterHill Properties" : "Picotuner Properties", _parent);
            _source_properties.setID(99);

            // the TS of all receivers goes to the same address, only the ports differ: one line each
            ShowReceiverPair(0);

            _source_properties.AddItem("ts_addr", "TS Address", _genericContextStrip);
            _source_properties.AddItem("ts_port", "TS Port");

            if (hw_device == 2)
            {
                bool two_picotuners = ts_devices > ReceiversPerPicoTuner;

                for (int plug = 0; plug < ts_devices; plug++)
                {
                    string input = plug % ReceiversPerPicoTuner == 0 ? "LNB-A" : "LNB-B";
                    string label = two_picotuners ? "PicoTuner " + (plug / ReceiversPerPicoTuner + 1) + " " + input : input + " Power Supply";
                    _source_properties.AddItem(LnbKey(plug), label, _genericContextStrip);
                }
            }

            _tuner_forms = new List<TunerControlForm>();

            // tuner for each device
            for (int c = 0; c < ts_devices; c++)
            {
                var tunerControl = new TunerControlForm(c, 0, 0, (uint)_current_offset[c], this);
                tunerControl.OnTunerChange += TunerControl_OnTunerChange;

                _tuner_forms.Add(tunerControl);
            }

            return true;
        }

        // "hw_lnba" / "hw_lnbb" for the first PicoTuner, "hw_lnba2" / "hw_lnbb2" for the second one
        private static string LnbKey(int plug)
        {
            return (plug % ReceiversPerPicoTuner == 0 ? "hw_lnba" : "hw_lnbb") + (plug < ReceiversPerPicoTuner ? "" : "2");
        }

        private void AddLnbMenuItems(ContextMenuStrip menu, int unit, LongmyndPropertyCommands off, LongmyndPropertyCommands vertical, LongmyndPropertyCommands horizontal)
        {
            menu.Items.Add(ConfigureMenuItem("OFF", off, new int[] { unit, 0 }));
            menu.Items.Add(ConfigureMenuItem("Switch Vertical", vertical, new int[] { unit, 0 }));
            menu.Items.Add(ConfigureMenuItem("Switch Horizontal", horizontal, new int[] { unit, 0 }));
        }

        private void TunerControl_OnTunerChange(int id, uint freq)
        {
            Log.Information("set frequency : " + id.ToString() + "," + freq.ToString());
            SetFrequency(id, freq,  (uint)_current_sr[id] , false);
        }

        private void _genericContextStrip_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            ContextMenuStrip contextMenuStrip = (ContextMenuStrip)sender;
            Log.Information("Opening Context Menu :" + contextMenuStrip.SourceControl.Name + ", Tag: " + contextMenuStrip.SourceControl.Tag);

            contextMenuStrip.Items.Clear();

            switch (contextMenuStrip.SourceControl.Name)
            {
                case "symbol_rate":
                    uint[] symbol_rates = new uint[] { 2000, 1500, 1000, 500, 333, 250, 125, 66 };
                    foreach (uint rate in symbol_rates)
                        contextMenuStrip.Items.Add(ConfigureMenuItem(rate.ToString(), LongmyndPropertyCommands.SETSYMBOLRATE, new int[] { (int)contextMenuStrip.SourceControl.Tag, (int)rate }));
                    break;

                case "hw_lnba":
                case "hw_lnba2":
                    AddLnbMenuItems(contextMenuStrip, contextMenuStrip.SourceControl.Name == "hw_lnba" ? 0 : 1,
                        LongmyndPropertyCommands.LNBA_OFF, LongmyndPropertyCommands.LNBA_VERTICAL, LongmyndPropertyCommands.LNBA_HORIZONTAL);
                    break;
                case "hw_lnbb":
                case "hw_lnbb2":
                    AddLnbMenuItems(contextMenuStrip, contextMenuStrip.SourceControl.Name == "hw_lnbb" ? 0 : 1,
                        LongmyndPropertyCommands.LNBB_OFF, LongmyndPropertyCommands.LNBB_VERTICAL, LongmyndPropertyCommands.LNBB_HORIZONTAL);
                    break;

                case "rf_input":
                    contextMenuStrip.Items.Add(ConfigureMenuItem("A", LongmyndPropertyCommands.SETRFINPUTA, new int[] { (int)contextMenuStrip.SourceControl.Tag }));
                    contextMenuStrip.Items.Add(ConfigureMenuItem("B", LongmyndPropertyCommands.SETRFINPUTB, new int[] { (int)contextMenuStrip.SourceControl.Tag  }));
                    break;


                case "offset":
                    int tuner = (int)contextMenuStrip.SourceControl.Tag;
                    contextMenuStrip.Items.Add(ConfigureMenuItem("Default: " + _settings.DefaultOffset[tuner], LongmyndPropertyCommands.SETOFFSET, new int[] { (int)contextMenuStrip.SourceControl.Tag, 0 }));
                    contextMenuStrip.Items.Add(ConfigureMenuItem("Zero", LongmyndPropertyCommands.SETOFFSET, new int[] { (int)contextMenuStrip.SourceControl.Tag, 1 }));
                    break;
                // change frequency
                case "frequency":
                    contextMenuStrip.Items.Add(ConfigureMenuItem("Tuner Control", LongmyndPropertyCommands.SETFREQUENCY, new int[] { (int)contextMenuStrip.SourceControl.Tag }));

                    if (_frequency_presets != null)
                    {
                        contextMenuStrip.Items.Add(new ToolStripSeparator());

                        for (int c = 0; c < _frequency_presets.Count; c++)
                        {
                            contextMenuStrip.Items.Add(ConfigureMenuItem(_frequency_presets[c].Name + " (" + _frequency_presets[c].Frequency + ")", LongmyndPropertyCommands.SETPRESET, new int[] { (int)contextMenuStrip.SourceControl.Tag, c }));
                        }
                    }
                    break;
                case "ts_addr":

                    // get local ip's
                    if (_LocalIp.Length == 0)
                    {
                        Log.Error("Warning: No Ip's detected");
                    }
                    else
                    {
                        contextMenuStrip.Items.Add(ConfigureMenuItem("Update TS to " + _LocalIp, LongmyndPropertyCommands.SETTSLOCAL, new int[] { (int)contextMenuStrip.SourceControl.Tag }));
                    }
                    break;
            }
        }

        private readonly string[] _ts_addrs = new string[4];
        private readonly string[] _ts_ports = new string[4];

        // TS address and ports of all receivers in one line each; red if a receiver sends its TS to another address than this PC
        private void UpdateTsProperties()
        {
            var addresses = _ts_addrs.Take(ts_devices).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
            _source_properties.UpdateValue("ts_addr", string.Join(", ", addresses));
            _source_properties.UpdateColor("ts_addr", addresses.Any(a => a != _LocalIp) ? Color.PaleVioletRed : Color.Bisque);
            _source_properties.UpdateValue("ts_port", string.Join(" / ", _ts_ports.Take(ts_devices).Select(port => string.IsNullOrEmpty(port) ? "-" : port)));
        }

        private ToolStripMenuItem ConfigureMenuItem(string Text, LongmyndPropertyCommands command, int[] option)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(Text);
            item.Click += (sender, e) =>
            {
                properties_OnPropertyMenuSelect(command, option);
            };

            return item;
        }

        private void properties_OnPropertyMenuSelect(LongmyndPropertyCommands command, int[] option)
        {
            Log.Information("Config Change: " + command.ToString() + " - " + option.ToString());

            int tuner = 0;

            switch (command)
            {
                case LongmyndPropertyCommands.LNBA_OFF:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner, 0);
                    break;

                case LongmyndPropertyCommands.LNBA_VERTICAL:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner, 13);
                    break;

                case LongmyndPropertyCommands.LNBA_HORIZONTAL:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner, 18);
                    break;

                case LongmyndPropertyCommands.LNBB_OFF:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner + 1, 0);
                    break;

                case LongmyndPropertyCommands.LNBB_VERTICAL:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner + 1, 13);
                    break;

                case LongmyndPropertyCommands.LNBB_HORIZONTAL:
                    UDPSetVoltage(option[0] * ReceiversPerPicoTuner + 1, 18);
                    break;


                case LongmyndPropertyCommands.SETRFINPUTA:
                    tuner = option[0];

                    SetRFPort(tuner, 0);
                    //_settings.RFPort[tuner] = 0;

                    //SetFrequency(tuner, (uint)_current_frequency[tuner], (uint)_current_sr[tuner], false);
                    break;

                case LongmyndPropertyCommands.SETRFINPUTB:
                    tuner = option[0];

                    SetRFPort(tuner, 1);
                    //_settings.RFPort[tuner] = 1;

                    //SetFrequency(tuner, (uint)_current_frequency[tuner], (uint)_current_sr[tuner], false);
                    break;

                case LongmyndPropertyCommands.SETOFFSET:
                    tuner = option[0];
                    
                    switch (option[1])
                    {
                        case 0: _current_offset[tuner] = (int)_settings.DefaultOffset[tuner]; break;
                        case 1: _current_offset[tuner] = 0; break;
                    }

                    SetFrequency(tuner, (uint)_current_frequency[tuner], (uint)_current_sr[tuner], false);
                    break;

                case LongmyndPropertyCommands.SETSYMBOLRATE:
                    tuner = option[0];
                    var new_rate = option[1];
                    SetFrequency(tuner, (uint)_current_frequency[option[0]], (uint)new_rate, false);
                    break;

                case LongmyndPropertyCommands.SETFREQUENCY:
                    tuner = option[0];
                    _tuner_forms[tuner].ShowTuner((uint)_current_frequency[tuner], (uint)_current_sr[tuner], (uint)_current_offset[tuner]);
                    break;

                case LongmyndPropertyCommands.SETPRESET:
                    tuner = option[0];
                    int presetNumber = option[1];

                    if (_frequency_presets != null)
                    {
                        if (_frequency_presets.Count > presetNumber)
                        {
                            Log.Information("Tuning to preset " + presetNumber);
                            Log.Information("Preset Name: " + _frequency_presets[presetNumber].Name);
                            Log.Information("Preset Frequency: " + _frequency_presets[presetNumber].Frequency.ToString());
                            Log.Information("Preset Offset: " + _frequency_presets[presetNumber].Offset.ToString());
                            Log.Information("Preset SymbolRate: " + _frequency_presets[presetNumber].SymbolRate.ToString());
                            Log.Information("Preset RF Input: " + _frequency_presets[presetNumber].RFInput.ToString());

                            _current_offset[tuner] = (int)_frequency_presets[presetNumber].Offset;
                            _settings.RFPort[tuner] = (uint)(_frequency_presets[presetNumber].RFInput- 1);
                            SetFrequency(tuner, _frequency_presets[presetNumber].Frequency, _frequency_presets[presetNumber].SymbolRate, true) ;
                        }
                    }
                    break;

                case LongmyndPropertyCommands.SETTSLOCAL:

                    if (_LocalIp.Length > 0)
                    {
                        Log.Information("Updating TS Ip to " + _LocalIp);

                        // the TS address is one line for all receivers: every receiver whose TS goes to another address is switched
                        for (int receiver = 0; receiver < ts_devices; receiver++)
                        {
                            if (_ts_addrs[receiver] == _LocalIp)
                                continue;

                            if (hw_device == 1)
                            {
                                WSSetTS(receiver);
                            }
                            else
                            {
                                // to change ts for pico tuner ethernet we need to send a tuning command
                                SetFrequency(receiver, (uint)_current_frequency[receiver], (uint)_current_sr[receiver], false);
                            }

                            // reset status
                            VideoChangeCB?.Invoke(receiver + 1, false);
                            playing[receiver] = false;
                            _tuner_properties[receiver].UpdateColor("demodstate", Color.PaleVioletRed);
                            demodstate[receiver] = -1;
                        }
                    }
                    break;

                default:
                    Log.Warning("Unconfigured Command Change - " + command.ToString());
                    break;
            }
        }

//        public void SetIndicator(ref int indicatorInput, PropertyIndicators indicator)
//        {
//            indicatorInput |= (byte)(1 << (int)indicator);
//        }

//        public void ClearIndicator(ref int indicatorInput, PropertyIndicators indicator)
//        {
//            indicatorInput &= (byte)~(1 << (int)indicator);
//        }

        private void MediaControlsHandler(int tuner, int function)
        {
            switch (function)
            {
                case 5: // TELE: the station's text (#341)
                    RaiseStationTextButton(tuner);
                    break;
                case 0: // mute
                    if (!muted[tuner])
                    {
                        preMute[tuner] = _media_player[tuner].GetVolume();
                        _media_player[tuner].SetVolume(0);
                        _tuner_properties[tuner].UpdateValue("volume_slider_" + tuner.ToString(), "0");
                        _settings.DefaultVolume[tuner] = (byte)preMute[tuner];
                        _settings.DefaultMuted[tuner] = muted[tuner] = true;
                        _tuner_properties[tuner].UpdateMuteButtonColor("media_controls_" + tuner.ToString(), Color.PaleVioletRed);
                    }
                    else
                    {
                        _media_player[tuner].SetVolume(preMute[tuner]);
                        _tuner_properties[tuner].UpdateValue("volume_slider_" + tuner.ToString(), preMute[tuner].ToString());
                        _settings.DefaultMuted[tuner] = muted[tuner] = false;
                        _tuner_properties[tuner].UpdateMuteButtonColor("media_controls_" + tuner.ToString(), Color.Transparent);
                    }

                    break;
                case 1: // snapshot
                    if (playing[tuner])
                    {
                        _media_player[tuner].SnapShot(_MediaPath + CommonFunctions.GenerateTimestampFilename() + ".png");
                    }
                    else
                    {
                        Log.Error("Can't do snapshot, not locked to a signal");
                    }

                    break;

                case 2: // record
                    if (_recorders[tuner].record)
                    {
                        _recorders[tuner].record = false;
//                        ClearIndicator(ref indicatorStatus[tuner], PropertyIndicators.RecordingIndicator);
                        _tuner_properties[tuner].UpdateRecordButtonColor("media_controls_" + tuner.ToString(), Color.Transparent);
                    }
                    else
                    {
                        if (demodstate[tuner] == 3 || demodstate[tuner] == 2)
                        {
                            _recorders[tuner].record = true;
//                            SetIndicator(ref indicatorStatus[tuner], PropertyIndicators.RecordingIndicator);
                            _tuner_properties[tuner].UpdateRecordButtonColor("media_controls_" + tuner.ToString(), opentuner.Utilities.CommonFunctions.RecordActiveColor);
                        }
                        else
                        {
                            Log.Error("Can't record, not locked to a signal");
                        }
                    }

                    _tuner_properties[tuner].UpdateValue("media_controls_" + tuner.ToString(), indicatorStatus[tuner].ToString());

                    break;
                case 3: // udp stream
                    if (_streamer[tuner].stream)
                    {
                        _streamer[tuner].stream = false;
//                        ClearIndicator(ref indicatorStatus[tuner], PropertyIndicators.StreamingIndicator);
                        _tuner_properties[tuner].UpdateStreamButtonColor("media_controls_" + tuner.ToString(), Color.Transparent);
                    }
                    else
                    {
                        if (demodstate[tuner] == 3 || demodstate[tuner] == 2)
                        {
                            _streamer[tuner].stream = true;
//                            SetIndicator(ref indicatorStatus[tuner], PropertyIndicators.StreamingIndicator);
                            _tuner_properties[tuner].UpdateStreamButtonColor("media_controls_" + tuner.ToString(), opentuner.Utilities.CommonFunctions.UdpActiveColor);
                        }
                        else
                        {
                            Log.Error("Can't stream, not locked to a signal");
                        }
                    }

                    _tuner_properties[tuner].UpdateValue("media_controls_" + tuner.ToString(), indicatorStatus[tuner].ToString());

                    break;
            }
        }

        private void WinterHillSource_OnMediaButtonPressed(string key, int function)
        {
            switch(key)
            {
                case "media_controls_0":
                    MediaControlsHandler(0, function);
                    break;
                case "media_controls_1":
                    MediaControlsHandler(1, function);
                    break;
                case "media_controls_2":
                    MediaControlsHandler(2, function);
                    break;
                case "media_controls_3":
                    MediaControlsHandler(3, function);
                    break;
            }
        }

        private bool[] muted = new bool[] {true, true, true, true};
        private int[] preMute = new int[] { 50, 50, 50, 50 };
        private int[] indicatorStatus = new int[] {0, 0, 0, 0};

        private void WinterHillSource_OnSlidersChanged(string key, int value)
        {
            // TODO: pull in id and simplify
            switch(key)
            {
                case "volume_slider_0":
                    _settings.DefaultMuted[0] = muted[0] = (value == 0);   // volume 0 is a mute, the Mute button follows
                    if (_media_player.Count() > 0 )
                        _media_player[0]?.SetVolume(value);
                    _settings.DefaultVolume[0] = (byte)value;
                    _tuner_properties[0].UpdateMuteButtonColor("media_controls_0", value == 0 ? Color.PaleVioletRed : Color.Transparent);
                    break;
                case "volume_slider_1":
                    _settings.DefaultMuted[1] = muted[1] = (value == 0);   // volume 0 is a mute, the Mute button follows
                    if (_media_player.Count() > 1)
                        _media_player[1]?.SetVolume(value);
                    _settings.DefaultVolume[1] = (byte)value;
                    _tuner_properties[1].UpdateMuteButtonColor("media_controls_1", value == 0 ? Color.PaleVioletRed : Color.Transparent);
                    break;
                case "volume_slider_2":
                    _settings.DefaultMuted[2] = muted[2] = (value == 0);   // volume 0 is a mute, the Mute button follows
                    if (_media_player.Count() > 2)
                        _media_player[2]?.SetVolume(value);
                    _settings.DefaultVolume[2] = (byte)value;
                    _tuner_properties[2].UpdateMuteButtonColor("media_controls_2", value == 0 ? Color.PaleVioletRed : Color.Transparent);
                    break;
                case "volume_slider_3":
                    _settings.DefaultMuted[3] = muted[3] = (value == 0);   // volume 0 is a mute, the Mute button follows
                    if (_media_player.Count() > 3)
                        _media_player[3]?.SetVolume(value);
                    _settings.DefaultVolume[3] = (byte)value;
                    _tuner_properties[3].UpdateMuteButtonColor("media_controls_3", value == 0 ? Color.PaleVioletRed : Color.Transparent);
                    break;
            }

            // audio balance (#257): balance_slider_<receiver>
            const string balance_prefix = "balance_slider_";
            if (key.StartsWith(balance_prefix) && int.TryParse(key.Substring(balance_prefix.Length), out int receiver)
                && receiver >= 0 && receiver < _settings.DefaultBalance.Length)
            {
                _settings.DefaultBalance[receiver] = value;
                if (receiver < _media_player.Count())
                    _media_player[receiver]?.SetBalance(value);
            }
        }

        private void UpdateMediaProperties(int player, MediaStatus media_status)
        {
            int tuner = player + 1;

            _tuner_properties[player].UpdateTitle("Tuner " + tuner.ToString() + " - " + _media_player[player].GetName());

            string video_res = media_status.ResolutionText();

            _tuner_properties[player].UpdateValue("video_codec", MediaStatus.CodecDisplayName(media_status.VideoCodec));
            _tuner_properties[player].UpdateValueTextColor("video_codec", MediaStatus.VideoCodecColor(_ts_parsers[player] != null ? _ts_parsers[player].Analyzer.Av1Label : 0));
            _tuner_properties[player].UpdateValue("video_resolution", video_res);
            TSAnalysis analysis = _ts_parsers[player] != null ? _ts_parsers[player].Analyzer.Get() : default(TSAnalysis);
            _tuner_properties[player].UpdateValue("audio_info", media_status.AudioInfoText(analysis));
            last_audio_codec[player] = media_status.AudioCodecText(analysis);

            last_video_codec[player] = media_status.VideoCodec;
        }

        // first_receiver: the receiver rx[1] of the message belongs to (2 for the messages of a second PicoTuner)
        private void UpdateInfo(monitorMessage mm, int first_receiver = 0)
        {
            try
            {
                // still setting up
                if (!_videoPlayersReady)
                    return;

                if (_tuner_properties == null)
                    return;


                //Log.Information("REady for info");

                for (int entry = 0; entry < mm.rx.Length - 1; entry++)
                {
                    ReceiverMessage rx = mm.rx[entry + 1];
                    int c = first_receiver + entry;

                    // provision for single messages from picotuner ethernet
                    if (rx.rx == 99)
                        continue;

                    if (demodstate[c] != rx.scanstate)
                    {
                        if (rx.scanstate == 2 || rx.scanstate == 3)
                        {
                            Log.Information("Playing" + c.ToString());
                            VideoChangeCB?.Invoke(c + 1, true);
                            playing[c] = true;
                            _tuner_properties[c].UpdateColor("demodstate", Color.PaleGreen);
                        }
                        else
                        {
                            _tuner_properties[c].UpdateBigLabel("");

                            Log.Information("Stopping " + c.ToString() + " - " + rx.scanstate.ToString());

                            VideoChangeCB?.Invoke(c + 1, false);
                            playing[c] = false;
                            _tuner_properties[c].UpdateColor("demodstate", Color.PaleVioletRed);
                            if (_recorders[c].record)
                            {
                                _recorders[c].record = false;
                                _tuner_properties[c].UpdateRecordButtonColor("media_controls_" + c.ToString(), Color.Transparent);
                            }
                            if (_streamer[c].stream && !_streamer[c].steady)
                            {
                                _streamer[c].stream = false;
                                _tuner_properties[c].UpdateStreamButtonColor("media_controls_" + c.ToString(), Color.Transparent);
                            }


                        }

                        demodstate[c] = rx.scanstate;

                        float sent_freq = 0;

                        try
                        {
                            if (float.TryParse(rx.frequency, NumberStyles.Any, CultureInfo.InvariantCulture, out sent_freq))
                            {
                                _current_frequency[c] = Convert.ToInt32((sent_freq * 1000) - _current_offset[c]);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Frequency Parse Error : " + rx.frequency + " - " + (10.5f).ToString(CultureInfo.InvariantCulture));
                        }

                        uint symbol_rate = 0;

                        if (uint.TryParse(rx.symbol_rate, out symbol_rate))
                        {
                            _current_sr[c] = (int)symbol_rate;
                        }


                    }

                    
                    if (hw_device == 2)
                    {
                        for (int plug = 0; plug < ts_devices; plug++)
                        {
                            switch (LnbVoltages(plug / ReceiversPerPicoTuner)[plug % ReceiversPerPicoTuner])
                            {
                                case 0:
                                    _source_properties.UpdateValue(LnbKey(plug), "OFF");
                                    break;
                                case 13:
                                    _source_properties.UpdateValue(LnbKey(plug), "Vertical (12V)");
                                    break;
                                case 18:
                                    _source_properties.UpdateValue(LnbKey(plug), "Horizontal (18V)");
                                    break;
                            }
                        }
                    }

                    _tuner_properties[c].UpdateValue("demodstate", scanstate_lookup[rx.scanstate]);

                    // AV1 in the TS: codec and size come from the TS analysis, the media player may not have the stream (yet) (issue #305)
                    if ((rx.scanstate == 2 || rx.scanstate == 3) && _ts_parsers[c] != null)
                    {
                        TSAnalysis ts_analysis = _ts_parsers[c].Analyzer.Get();
                        if (ts_analysis.Av1Width > 0)
                        {
                            _tuner_properties[c].UpdateValue("video_codec", MediaStatus.VideoCodecText("", ts_analysis));
                            _tuner_properties[c].UpdateValueTextColor("video_codec", MediaStatus.VideoCodecColor(ts_analysis.Av1Label));
                            _tuner_properties[c].UpdateValue("video_resolution", MediaStatus.VideoResolutionText("", ts_analysis));
                        }
                    }
                    _tuner_properties[c].UpdateValue("mer", rx.mer);

                    // C/N needed for the received MODCOD: the MER minus the margin WinterHill reports, the margin in brackets (like the MiniTiouner view)
                    double cn_mer = 0, cn_margin = 0;
                    bool cn_known = (rx.scanstate == 2 || rx.scanstate == 3)   // locked (the states from 0x80 on are Lost, Timeout, Idle)
                                    && double.TryParse(rx.mer, NumberStyles.Number, CultureInfo.InvariantCulture, out cn_mer)
                                    && double.TryParse(rx.dbmargin, NumberStyles.Number, CultureInfo.InvariantCulture, out cn_margin);
                    _tuner_properties[c].UpdateValue("cn_needed", cn_known ? (cn_mer - cn_margin).ToString("N1") + " dB [D " + cn_margin.ToString("N1") + "]" : "-");
                    _tuner_properties[c].UpdateValue("frequency", GetFrequency(c, true).ToString("#,##0") + "  (" + GetFrequency(c, false).ToString("#,##0") + ") kHz");
                    _tuner_properties[c].UpdateValue("offset", _current_offset[c].ToString() + " kHz");
                    _tuner_properties[c].UpdateValue("nim_frequency", GetFrequency(c, false).ToString() + " kHz");
                    _tuner_properties[c].UpdateValue("symbol_rate", string.IsNullOrEmpty(rx.symbol_rate) ? "" : rx.symbol_rate + " KS");
                    _tuner_properties[c].UpdateValue("modcod", rx.modcod.ToString());
                    _tuner_properties[c].UpdateValue("service_name", rx.service_name);
                    _tsinfo_views[c]?.SetService(rx.service_name, rx.service_provider_name);
                    _tuner_properties[c].UpdateValue("service_name_provider", rx.service_provider_name);
                    _tuner_properties[c].UpdateValue("null_packets", rx.null_percentage);
                    _ts_addrs[c] = rx.ts_addr;
                    _ts_ports[c] = rx.ts_port;

                    if (hw_device == 2)
                    {
                        _tuner_properties[c].UpdateValue("rf_input", (rx.rfport == 0 ? "A" : "B"));
                    }

                    last_mer[c] = rx.mer;
                    last_service_name[c] = rx.service_name;
                    last_service_provider[c] = rx.service_provider_name;
                    last_dbm[c] = rx.dbmargin.ToString();

                    UpdateTsProperties();
                    _tuner_properties[c].UpdateBigLabel("D" + rx.dbmargin.ToString());

                    //Log.Information("(S)ROLF Test: " + rx.mer);
                    //Log.Information("(D)ROLF Test: " + Convert.ToDouble(rx.mer).ToString());

                    CultureInfo specific_culture = CultureInfo.CreateSpecificCulture("en-US");

                    var source_data = new OTSourceData();
                    source_data.frequency = GetFrequency(c, true);
                    source_data.video_number = c;
                    double mer_d = 0.0;
                    double.TryParse(rx.mer, NumberStyles.Number, CultureInfo.InvariantCulture, out mer_d);
                    source_data.mer = mer_d;

                    //Log.Information(" * ROLF Test: " + (mer_d).ToString());

                    double db_margin_d = 0.0;
                    double.TryParse(rx.dbmargin, NumberStyles.Number, CultureInfo.InvariantCulture, out db_margin_d);
                    source_data.db_margin = db_margin_d;
                    int symbol_rate_i = 0;
                    int.TryParse(rx.symbol_rate, NumberStyles.Number, CultureInfo.InvariantCulture, out symbol_rate_i);
                    source_data.demod_locked = (rx.scanstate == 2 || rx.scanstate == 3);
                    // without a lock: the rate that was asked for, and nothing of the last signal. Only when the lock is
                    // lost (not on every message), the player may know its codecs before the status says locked.
                    source_data.symbol_rate = source_data.demod_locked || _requested_sr[c] == 0 ? symbol_rate_i : (int)_requested_sr[c];
                    if (_was_locked[c] && !source_data.demod_locked)
                    {
                        last_video_codec[c] = "";
                        last_audio_codec[c] = "";
                        _tuner_properties[c].UpdateValue("video_codec", "");
                        _tuner_properties[c].UpdateValueTextColor("video_codec", System.Drawing.Color.Empty);
                        _tuner_properties[c].UpdateValue("video_resolution", "");
                        _tuner_properties[c].UpdateValue("audio_info", "");
                    }
                    _was_locked[c] = source_data.demod_locked;
                    source_data.service_name = rx.service_name;
                    source_data.demode_state = scanstate_lookup[rx.scanstate];
                    source_data.modcode = rx.modcod.ToString();
                    source_data.video_codec = last_video_codec[c];
                    source_data.audio_codec = last_audio_codec[c];
                    source_data.video_codec_label = _ts_parsers[c] != null ? _ts_parsers[c].Analyzer.Av1Label : 0;
                    source_data.guide = _ts_parsers[c]?.Guide;

                    if (_media_player.Count() > c)
                    {
                        if (_media_player[c] != null)
                            source_data.volume = _media_player[c].GetVolume();
                            source_data.balance = _media_player[c].GetBalance();
                    }

                    OnSourceData?.Invoke(c, source_data, "Tuner " + c.ToString());
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error");
            }
        }

        private void WebSocketTimeout()
        {
            try
            {
                // still setting up
                if (!_videoPlayersReady)
                    return;

                if (_tuner_properties == null)
                    return;

                for (int c = 0; c < ts_devices; c++)
                {
                    demodstate[c] = 0x81;   // timeout
                    Log.Information("Stopping " + c.ToString() + " - " + demodstate[c].ToString());

                    VideoChangeCB?.Invoke(c + 1, false);
                    playing[c] = false;
                    _tuner_properties[c].UpdateColor("demodstate", Color.PaleVioletRed);
                    _tuner_properties[c].UpdateValue("demodstate", scanstate_lookup[demodstate[c]]);

                    //var data = _tuner_properties[c].GetAll();
                    //OnSourceData?.Invoke(c, data, "Tuner " + c.ToString());

                    var source_data = new OTSourceData();
                    source_data.frequency = GetFrequency(c, true);
                    source_data.video_number = 0;
                    source_data.mer = 0;
                    source_data.db_margin = 0;
                    source_data.demod_locked = false;

                    OnSourceData?.Invoke(c, source_data, "Tuner " + (c+1).ToString());
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error");
            }
        }

        public override Dictionary<string, string> GetSignalData(int device)
        {
            Dictionary<string, string> data = new Dictionary<string, string>();

            // Gets a NumberFormatInfo associated with the en-US culture.
            NumberFormatInfo nfi = new CultureInfo("en-US", false).NumberFormat;

            data.Add("ServiceName", last_service_name[device]);
            data.Add("ServiceProvider", last_service_provider[device]);
            data.Add("dbMargin", last_dbm[device]);
            data.Add("Mer", last_mer[device]);
            data.Add("SR", _current_sr[device].ToString());
            data.Add("VideoCodec", last_video_codec[device]);
            data.Add("AudioCodec", last_audio_codec[device]);
            data.Add("Frequency", ((float)(_current_frequency[device] + _current_offset[device])/1000.0f).ToString("F", nfi));

            return data;
        }

        public override void UpdateFrequencyPresets(List<StoredFrequency> FrequencyPresets)
        {
            _frequency_presets = FrequencyPresets;
        }

        public override void UpdateVolume(int device, int volume)
        {
            if (device >= _media_player.Count() || device < 0)
                return;

            if (_media_player[device] == null)
                return;

            int new_volume = _media_player[device].GetVolume() + volume;

            if (new_volume < 0) new_volume = 0;
            if (new_volume > 200) new_volume = 200;
            
            _media_player[device].SetVolume(new_volume);

            if (device >= _tuner_properties.Count())
                return;

            if (_tuner_properties[device] == null)
                return;

            _tuner_properties[device].UpdateValue("volume_slider_" + device.ToString(), new_volume.ToString());
        }

        public override void SetStationTextState(int device, opentuner.Utilities.TeleState state)
        {
            if (device >= 0 && device < _tuner_properties.Length)
                _tuner_properties[device]?.UpdateTeleButton("media_controls_" + device.ToString(), state);
        }

        // Audio balance of that tuner (#257): the slider in the Properties follows and sets the player and the setting.
        public override void SetBalance(int device, int balance)
        {
            if (device < 0 || device >= _settings.DefaultBalance.Length)
                return;

            balance = opentuner.MediaPlayers.AudioBalance.Clamp(balance);
            if (device < _tuner_properties.Count() && _tuner_properties[device] != null)
                _tuner_properties[device].UpdateValue("balance_slider_" + device.ToString(), balance.ToString());
            else if (device < _media_player.Count())
                _media_player[device]?.SetBalance(balance);
        }

        public override bool SupportsBalance(int device)
        {
            return device >= 0 && device < _media_player.Count() && _media_player[device] != null && _media_player[device].SupportsBalance;
        }

        public override int GetBalance(int device)
        {
            return device >= 0 && device < _settings.DefaultBalance.Length ? _settings.DefaultBalance[device] : 0;
        }

        // The Mute button of the Properties group, for the right click menu of the video, the M key, Mute all and the Stream Deck.
        public override void ToggleMute(int device)
        {
            if (device < 0 || device >= ts_devices || _tuner_properties[device] == null || _media_player == null || device >= _media_player.Count() || _media_player[device] == null)
                return;

            MediaControlsHandler(device, 0);
        }

        public override bool? IsMuted(int device)
        {
            if (device < 0 || device >= ts_devices || _media_player == null || device >= _media_player.Count() || _media_player[device] == null)
                return null;

            return muted[device];
        }

        public override void ToggleUdpStream(int device)
        {
            if (device < 0 || device >= _streamer.Length || _streamer[device] == null)
                return;

            MediaControlsHandler(device, 3);
        }

        public override bool? IsUdpStreaming(int device)
        {
            if (device < 0 || device >= _streamer.Length || _streamer[device] == null)
                return null;

            return _streamer[device].stream;
        }

        public override bool? IsSteadyStream(int device)
        {
            if (device < 0 || device >= _streamer.Length || _streamer[device] == null)
                return null;

            return _streamer[device].steady;
        }

        public override void SetSteadyStream(int device, bool steady)
        {
            if (device < 0 || device >= _streamer.Length || _streamer[device] == null)
                return;

            _streamer[device].steady = steady;
            if (steady && !_streamer[device].stream)
                ToggleUdpStream(device);
        }

        public override void ToggleRecording(int device)
        {
            if (device < 0 || device >= _recorders.Length || _recorders[device] == null)
                return;

            MediaControlsHandler(device, 2);
        }

        public override bool? IsRecording(int device)
        {
            if (device < 0 || device >= _recorders.Length || _recorders[device] == null)
                return null;

            return _recorders[device].record;
        }

        public override int GetVolume(int device)
        {
            if (device >= _media_player.Count() || device < 0)
                return -1;

            if (_media_player[device] == null)
                return -1;

            return _media_player[device].GetVolume();
        }
    }
}
