// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 DH1RK
// Additional attribution term under section 7(b) of the GNU GPL v3: see ADDITIONAL-TERMS.md in this folder.
// Parts follow the WinterHill source of OpenTuner, those keep the copyright of their authors.

using opentuner.MediaPlayers;
using opentuner.MediaSources.Minitiouner;
using opentuner.Utilities;
using Serilog;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace opentuner.MediaSources.WbSdr
{
    // Properties and TS Info tabs, status and media controls of the WB SDR-Receiver
    public partial class WbSdrSource
    {
        private Control _parent;

        private DynamicPropertyGroup _source_properties;
        private readonly DynamicPropertyGroup[] _tuner_properties = new DynamicPropertyGroup[Tuners];
        private ContextMenuStrip _contextMenu;
        private List<TunerControlForm> _tuner_forms;
        private List<StoredFrequency> _frequency_presets;

        // "TS Info" tab next to "Properties" (MainForm adds it via GetExtraTabs)
        private Panel _tsinfo_panel;
        private readonly TsInfoTunerView[] _tsinfo_views = new TsInfoTunerView[Tuners];

        // Two tuners per page, 1 and 2 or 3 and 4, the pair of the tuner that was selected last (click on its video). The video
        // fields are in the same order, see VideoGridByColumns.
        private const int TunersPerPage = 2;
        private readonly Panel[] _property_pages = new Panel[Tuners / TunersPerPage];
        private readonly Panel[] _tsinfo_pages = new Panel[Tuners / TunersPerPage];

        private System.Windows.Forms.Timer _status_timer;
        private readonly DateTime[] _offset_logged = new DateTime[WbSdrSource.Tuners];     // when the carrier offset of a tuner was last written to the log (#325)
        private const int StatusIntervalMs = 250;
        private const int UnlockedPolls = 6;    // the video only stops after this many status polls without a lock

        private readonly string[] _refused = new string[Tuners];        // why the library did not take the tuner, else null
        private readonly int[] _unlocked_polls = new int[Tuners];

        private readonly string[] _last_service_name = new string[] { "", "", "", "" };
        private readonly string[] _last_service_provider = new string[] { "", "", "", "" };
        private readonly string[] _last_mer = new string[] { "", "", "", "" };
        private readonly string[] _last_margin = new string[] { "", "", "", "" };
        private readonly string[] _last_video_codec = new string[] { "", "", "", "" };
        private readonly string[] _last_audio_codec = new string[] { "", "", "", "" };

        public override bool VideoGridByColumns { get { return true; } }

        public override List<KeyValuePair<string, Control>> GetExtraTabs()
        {
            var tabs = new List<KeyValuePair<string, Control>>();

            if (_tsinfo_panel != null)
                tabs.Add(new KeyValuePair<string, Control>("TS Info", _tsinfo_panel));

            return tabs;
        }

        public override string GetPropertiesTabTitle(int device)
        {
            return "Properties";
        }

        public override void SetTunerHighlight(int device, Color color)
        {
            if (device >= 0)
                ShowTunerPair(device / TunersPerPage);

            for (int c = 0; c < Tuners; c++)
            {
                Color tuner_color = c == device ? color : Color.Empty;
                _tuner_properties[c]?.SetHighlight(tuner_color);
                _tsinfo_views[c]?.SetHighlight(tuner_color);
            }
        }

        private void ShowTunerPair(int pair)
        {
            for (int i = 0; i < _property_pages.Length; i++)
            {
                if (_property_pages[i] != null)
                    _property_pages[i].Visible = i == pair;
                if (_tsinfo_pages[i] != null)
                    _tsinfo_pages[i].Visible = i == pair;
            }
        }

        private static Panel NewPairPanel()
        {
            var panel = new Panel();
            panel.Dock = DockStyle.Fill;
            panel.AutoScroll = true;
            DarkTheme.DarkScrollBars(panel);
            return panel;
        }

        private void BuildSourceProperties()
        {
            _contextMenu = new ContextMenuStrip();
            _contextMenu.Opening += contextMenu_Opening;

            // the pages of the tuner pairs fill the panel, the group of the SDR docks above them (added after them)
            for (int page = 0; page < _property_pages.Length; page++)
            {
                _property_pages[page] = NewPairPanel();
                _parent.Controls.Add(_property_pages[page]);
            }

            for (int c = Tuners - 1; c >= 0; c--)
            {
                var group = new DynamicPropertyGroup("Tuner " + (c + 1), _property_pages[c / TunersPerPage]);
                _tuner_properties[c] = group;
                group.setID(c);     // set this before creating any items
                group.OnSlidersChanged += OnSlidersChanged;
                group.OnMediaButtonPressed += OnMediaButtonPressed;
                group.AddItem("demodstate", "Demod State", Color.PaleVioletRed);
                group.AddItem("mer", "MER");
                group.AddItem("cn_needed", "C/N needed");
                group.AddItem("rf_input_level", "RF Input Level");
                group.AddItem("frequency", "Requested Freq", _contextMenu);
                group.AddItem("carrier_offset", "Carrier Offset");
                group.AddItem("symbol_rate", "Symbol Rate", _contextMenu);
                group.AddItem("measured_sr", "Measured SR");
                group.AddItem("modcod", "Modcod");
                group.AddItem("ber", "BER");
                group.AddItem("service_name", "Service Name");
                group.SetValueBold("service_name");
                group.SetValueTextColor("service_name", Color.Orange);
                group.AddItem("service_name_provider", "Service Name Provider");
                group.AddItem("bitrate", "TS Bitrate");
                group.AddItem("null_packets", "Null Packets");
                group.AddItem("errors", "TS Errors");
                group.AddItem("video_codec", "Video Codec");
                group.AddItem("video_resolution", "Video Resolution");
                group.AddItem("audio_info", "Audio Info");
                group.AddBalanceSlider("balance_slider_" + c, "Balance");
                group.AddSlider("volume_slider_" + c, "Volume", 0, 200);
                group.AddMediaControls("media_controls_" + c, "Media Controls");

                // setting the sliders changes the settings, so they are restored afterwards
                uint volume = _settings.DefaultVolume[c];
                bool muted = _settings.DefaultMuted[c];
                _previous_volume[c] = (int)volume;
                group.UpdateValue("balance_slider_" + c, _settings.DefaultBalance[c].ToString());
                group.UpdateValue("volume_slider_" + c, muted ? "0" : volume.ToString());
                _settings.DefaultVolume[c] = volume;
                _settings.DefaultMuted[c] = muted;
                group.UpdateMuteButtonColor("media_controls_" + c, muted ? Color.PaleVioletRed : Color.Transparent);
            }

            // "TS Info" tab: the groups dock at the top, so the last one is added first
            _tsinfo_panel = new Panel();
            _tsinfo_panel.Dock = DockStyle.Fill;
            for (int page = 0; page < _tsinfo_pages.Length; page++)
            {
                _tsinfo_pages[page] = NewPairPanel();
                _tsinfo_panel.Controls.Add(_tsinfo_pages[page]);
            }
            for (int c = Tuners - 1; c >= 0; c--)
            {
                int tuner = c;
                _tsinfo_views[c] = new TsInfoTunerView("Tuner " + (c + 1), _tsinfo_pages[c / TunersPerPage], () => _ts_parsers[tuner]);
            }

            // the SDR has one line here, everything else is in the live window (right click, or Source Settings): more room for the tuners
            _source_properties = new DynamicPropertyGroup("SDR", _parent);
            _source_properties.setID(99);
            var sdrMenu = new ContextMenuStrip();
            AddMenuItem(sdrMenu, "SDR Live...", ShowLive);
            _source_properties.AddItem("sdr_line", "SDR Input", sdrMenu);

            ShowTunerPair(0);

            _tuner_forms = new List<TunerControlForm>();
            for (int c = 0; c < Tuners; c++)
            {
                var tunerControl = new TunerControlForm(c, 0, 0, _settings.LnbOffset, this);
                tunerControl.OnTunerChange += TunerControl_OnTunerChange;
                _tuner_forms.Add(tunerControl);
            }
        }

        // frequency without the LNB oscillator, from the Tuner Control window
        private void TunerControl_OnTunerChange(int id, uint frequency)
        {
            // an unused tuner has no symbol rate yet
            uint symbol_rate = _symbol_rate[id] > 0 ? _symbol_rate[id] : 333;
            SetFrequency(id, frequency, symbol_rate, false);
            RaiseTunedByUser(id, frequency + _settings.LnbOffset, symbol_rate);
        }

        private void contextMenu_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            var menu = (ContextMenuStrip)sender;
            int tuner = (int)menu.SourceControl.Tag;
            menu.Items.Clear();

            switch (menu.SourceControl.Name)
            {
                case "symbol_rate":
                    foreach (uint rate in new uint[] { 2000, 1500, 1000, 500, 333, 250, 125, 66 })
                    {
                        uint new_rate = rate;
                        AddMenuItem(menu, rate.ToString(), () =>
                        {
                            Tune(tuner, _frequency[tuner], new_rate);
                            RaiseTunedByUser(tuner, _frequency[tuner], new_rate);
                        });
                    }
                    break;

                case "frequency":
                    AddMenuItem(menu, "Tuner Control", () =>
                        _tuner_forms[tuner].ShowTuner(_frequency[tuner] - _settings.LnbOffset, _symbol_rate[tuner], _settings.LnbOffset));

                    if (_frequency_presets != null && _frequency_presets.Count > 0)
                    {
                        menu.Items.Add(new ToolStripSeparator());

                        foreach (StoredFrequency preset in _frequency_presets)
                        {
                            StoredFrequency chosen = preset;
                            AddMenuItem(menu, chosen.Name + " (" + chosen.Frequency + ")", () =>
                            {
                                Tune(tuner, chosen.Frequency, chosen.SymbolRate);
                                RaiseTunedByUser(tuner, chosen.Frequency, chosen.SymbolRate);
                            });
                        }
                    }
                    break;
            }

            e.Cancel = menu.Items.Count == 0;
        }

        private static void AddMenuItem(ContextMenuStrip menu, string text, Action action)
        {
            var item = new ToolStripMenuItem(text);
            item.Click += (sender, e) => action();
            menu.Items.Add(item);
        }

        private void StartStatusTimer()
        {
            _status_timer = new System.Windows.Forms.Timer { Interval = StatusIntervalMs };
            _status_timer.Tick += statusTimer_Tick;
            _status_timer.Start();
        }

        private void StopStatusTimer()
        {
            _status_timer?.Stop();
            _status_timer?.Dispose();
            _status_timer = null;
        }

        private void statusTimer_Tick(object sender, EventArgs e)
        {
            // still setting up
            if (!_videoPlayersReady || _receiver == IntPtr.Zero)
                return;

            try
            {
                UpdateRadio();

                for (int c = 0; c < Tuners; c++)
                    UpdateTuner(c);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "WB SDR: status");
            }
        }

        private void UpdateRadio()
        {
            var radio = new OtSdrNative.RadioStatus();
            if (OtSdrNative.ots_get_radio_status(_receiver, ref radio) != OtSdrNative.Ok)
                return;

            double half_width_khz = radio.sample_rate / 2000.0;
            string note = OtSdrNative.Text(radio.note);
            bool receiving = radio.receiving == 1;
            bool automatic = _settings.Gain < 0;

            // the level of the input (#325): the largest sample of the last second in dB below full scale. The converter is overloaded when
            // samples reach full scale: that is shown for a few seconds after the last one, a clipped signal does not decode.
            if (radio.clipped_samples > _clipped_before)
                _overload_until = DateTime.UtcNow.AddSeconds(3);
            _clipped_before = radio.clipped_samples;
            bool overload = DateTime.UtcNow < _overload_until;
            bool high = radio.peak_dbfs > -3;
            bool low = radio.peak_dbfs <= -40 && radio.peak_dbfs > -199;

            string level = "-";
            if (radio.peak_dbfs > -199)
            {
                level = radio.peak_dbfs.ToString("0.0") + " dBFS";
                if (overload)
                    level += " - OVERLOAD, " + radio.clipped_samples.ToString("N0") + " clipped";
                else if (high)
                    level += " - high, lower the gain";
                else if (low)
                    level += " - low, raise the gain";
            }
            Color level_color = overload ? Color.PaleVioletRed : high ? Color.Orange : low ? Color.Khaki : Color.PaleGreen;
            _radio_gain = radio.gain_db;
            string gain = radio.gain_db > -999 ? radio.gain_db.ToString("0") + " dB" : "-";
            string capture = (radio.sample_rate / 1e6).ToString("0.#") + " MS/s, " + radio.sample_bits + " bit";

            // the line of the Properties
            string line = (radio.sample_rate / 1e6).ToString("0.#") + " MS/s | " + gain + (automatic ? " AGC" : "") + " | " + (radio.peak_dbfs > -199 ? radio.peak_dbfs.ToString("0") + " dBFS" : "-");
            if (overload)
                line += " | OVERLOAD";
            else if (!receiving)
                line += " | no samples";
            _source_properties.UpdateValue("sdr_line", line);
            _source_properties.UpdateColor("sdr_line", !receiving || overload ? Color.PaleVioletRed : high ? Color.Orange : Color.PaleGreen);

            if (_live_form != null && !_live_form.IsDisposed)
            {
                _live_form.ShowStatus(new WbSdrLiveInfo
                {
                    Address = _settings.SdrAddress,
                    Capture = capture,
                    Range = ((_settings.CenterFrequency - half_width_khz) / 1000.0).ToString("N1") + " - " + ((_settings.CenterFrequency + half_width_khz) / 1000.0).ToString("N1") + " MHz",
                    State = note.Length > 0 ? note : receiving ? "Receiving" : "No samples",
                    StateColor = receiving ? Color.PaleGreen : Color.PaleVioletRed,
                    Gain = gain + (automatic ? " (AGC)" : " (manual)"),
                    Level = level,
                    LevelColor = level_color,
                    Lost = radio.lost_samples.ToString("N0"),
                    GainMin = (int)Math.Round(radio.gain_min_db),
                    GainMax = (int)Math.Round(radio.gain_max_db),
                    Automatic = automatic,
                    MerValid = (bool[])_mer_locked.Clone(),
                    Mer = (double[])_mer_now.Clone(),
                    ManualGain = _settings.Gain >= 0 ? _settings.Gain : (radio.gain_db > -999 ? (int)Math.Round(radio.gain_db) : 28)
                });
            }
        }

        private readonly bool[] _mer_locked = new bool[Tuners];     // for the trace of the live window (#325)
        private readonly double[] _mer_now = new double[Tuners];
        private double _radio_gain = -1000;         // the gain of the radio now, for the level of the tuners (#336)
        private ulong _clipped_before;
        private DateTime _overload_until = DateTime.MinValue;

        // the window with the state of the SDR and the gain (#325), one at a time
        private WbSdrLiveForm _live_form;

        private void ShowLive()
        {
            if (_parent == null || _receiver == IntPtr.Zero)
                return;

            if (_live_form != null && !_live_form.IsDisposed)
            {
                _live_form.Activate();
                return;
            }

            _live_form = new WbSdrLiveForm(SetGain, ShowSettingsDialog);
            _live_form.FormClosed += (sender, e) => _live_form = null;
            _live_form.FormClosing += (sender, e) =>
            {
                _settings.LiveOffsetX = _live_form.OffsetToAnchor.X;
                _settings.LiveOffsetY = _live_form.OffsetToAnchor.Y;
                _settingsManager.SaveSettings(_settings);
            };
            _live_form.Show(_parent.FindForm());
            _live_form.Place(_parent.PointToScreen(new Point(_parent.Width, 50)), _settings.LiveOffsetX, _settings.LiveOffsetY);
            UpdateRadio();
        }

        private void UpdateTuner(int c)
        {
            if (!_videoPlayersReady || _receiver == IntPtr.Zero)
                return;

            var status = new OtSdrNative.ChannelStatus();
            if (OtSdrNative.ots_get_channel_status(_receiver, c, ref status) != OtSdrNative.Ok)
                return;

            bool active = status.active != 0;
            bool locked = active && status.state == 2;

            if (locked)
            {
                _unlocked_polls[c] = 0;
                if (!_playing[c])
                {
                    Log.Information("WB SDR: playing tuner " + (c + 1));
                    _playing[c] = true;
                    _videoChangeCB?.Invoke(c + 1, true);
                }
            }
            else if (_playing[c] && ++_unlocked_polls[c] >= UnlockedPolls)
            {
                SignalLost(c);
            }

            string modulation = OtSdrNative.Text(status.modulation);
            string code_rate = OtSdrNative.Text(status.code_rate);
            string modcod = locked ? (modulation + " " + code_rate).Trim() : "";
            string service = locked ? OtSdrNative.Text(status.service) : "";
            string provider = locked ? OtSdrNative.Text(status.provider) : "";
            string standard = status.standard == 1 ? "DVB-S" : status.standard == 3 ? "DVB-S2X" : "DVB-S2";

            string state;
            if (_refused[c] != null)
                state = _refused[c];
            else if (!active)
                state = "Off";
            else if (locked)
                state = "Lock " + standard;
            else
                state = status.state == 1 ? "Header" : "Hunting";

            double mer = locked ? status.mer_db : 0;
            double needed = locked ? CnNeededDb(status.standard, modcod) : double.NaN;
            double margin = double.IsNaN(needed) ? 0 : mer - needed;

            DynamicPropertyGroup group = _tuner_properties[c];
            group.UpdateValue("demodstate", state);
            group.UpdateColor("demodstate", locked ? Color.PaleGreen : Color.PaleVioletRed);
            group.UpdateValue("mer", locked ? mer.ToString("N1") + " dB" : "-");
            group.UpdateValue("cn_needed", double.IsNaN(needed) ? "-" : needed.ToString("N1") + " dB [D " + margin.ToString("N1") + "]");
            group.UpdateValue("frequency", _frequency[c].ToString("#,##0") + "  (" + GetFrequency(c, false).ToString("#,##0") + ") kHz");
            group.UpdateValue("carrier_offset", locked ? (status.carrier_offset_hz / 1000.0).ToString("N1") + " kHz" : "-");
            if (locked && (DateTime.UtcNow - _offset_logged[c]).TotalSeconds >= 5)
            {
                // for the calibration of the frequency (#325): where the carrier is, in Hz
                _offset_logged[c] = DateTime.UtcNow;
                Log.Debug("WB SDR: tuner " + (c + 1) + " carrier offset " + status.carrier_offset_hz.ToString("N0") + " Hz at " + _frequency[c] + " kHz, " + _symbol_rate[c] + " kS, MER " + mer.ToString("N1") + " dB, measured SR (raw) " + status.measured_symbol_rate.ToString("N1"));
            }
            group.UpdateValue("symbol_rate", _symbol_rate[c] > 0 ? _symbol_rate[c] + " KS" : "-");
            // measured by the receiver from the spectrum of the signal (#336), only while locked
            group.UpdateValue("measured_sr", locked && status.measured_symbol_rate > 0 ? (status.measured_symbol_rate / 1000.0).ToString("N1") + " KS" : "-");
            group.UpdateValue("null_packets", locked ? _null_percent[c] + "%" : "-");
            // the power of the channel at the converter less the gain of the radio: the level at the input of the radio in dB (no
            // correction for LNB and cable yet), the bit error rate before the error correction
            // and the same per MHz of symbol rate: signals of different symbol rates are then comparable (equally high in the spectrum, equal value)
            string input_level = "-";
            if (active && status.level_dbfs > -199 && _radio_gain > -999 && _symbol_rate[c] > 0)
            {
                double total = status.level_dbfs - _radio_gain;
                double per_mhz = total - 10.0 * Math.Log10(_symbol_rate[c] / 1000.0);
                input_level = total.ToString("0.0") + " dB  |  " + per_mhz.ToString("0.0") + " dB/MHz";
            }
            group.UpdateValue("rf_input_level", input_level);
            group.UpdateValue("ber", locked && status.pre_fec_ber >= 0 ? status.pre_fec_ber.ToString("0.0E+0", CultureInfo.InvariantCulture) : "-");
            group.UpdateValue("modcod", modcod);
            group.UpdateValue("service_name", service);
            group.UpdateValue("service_name_provider", provider);
            group.UpdateValue("bitrate", locked ? (status.bitrate / 1000.0).ToString("N0") + " kbit/s" : "-");
            group.UpdateValue("errors", active ? status.ts_cc_errors.ToString("N0") + " CC, " + status.lost_samples.ToString("N0") + " lost samples" : "-");
            group.UpdateBigLabel(double.IsNaN(needed) ? "" : "D" + margin.ToString("N1"));

            TSAnalysis analysis = _ts_parsers[c] != null ? _ts_parsers[c].Analyzer.Get() : default(TSAnalysis);

            // AV1 in the TS: codec and size come from the TS analysis, the media player may not have the stream (yet) (issue #305)
            if (locked && analysis.Av1Width > 0)
            {
                group.UpdateValue("video_codec", MediaStatus.VideoCodecText("", analysis));
                group.UpdateValueTextColor("video_codec", MediaStatus.VideoCodecColor(analysis.Av1Label));
                group.UpdateValue("video_resolution", MediaStatus.VideoResolutionText("", analysis));
            }

            _tsinfo_views[c]?.SetService(service, provider);

            _last_service_name[c] = service;
            _last_service_provider[c] = provider;
            _last_mer[c] = locked ? mer.ToString("0.0", CultureInfo.InvariantCulture) : "";
            _mer_locked[c] = locked;
            _mer_now[c] = mer;
            _last_margin[c] = double.IsNaN(needed) ? "" : margin.ToString("0.0", CultureInfo.InvariantCulture);

            var source_data = new OTSourceData();
            source_data.video_number = c;
            source_data.frequency = _frequency[c];
            source_data.symbol_rate = (int)_symbol_rate[c];
            source_data.demod_locked = locked;
            source_data.demode_state = state;
            source_data.mer = mer;
            source_data.db_margin = margin;
            source_data.service_name = service;
            source_data.modcode = modcod;
            source_data.video_codec = _last_video_codec[c];
            source_data.audio_codec = _last_audio_codec[c];
            source_data.video_codec_label = _ts_parsers[c] != null ? _ts_parsers[c].Analyzer.Av1Label : 0;

            if (_media_player[c] != null)
            {
                source_data.volume = _media_player[c].GetVolume();
                source_data.balance = _media_player[c].GetBalance();
            }

            OnSourceData?.Invoke(c, source_data, "Tuner " + (c + 1));
        }

        // Stops the video of the tuner and what depends on it
        private void SignalLost(int c)
        {
            _unlocked_polls[c] = 0;

            if (!_playing[c])
                return;

            Log.Information("WB SDR: stopping tuner " + (c + 1));

            _playing[c] = false;
            _videoChangeCB?.Invoke(c + 1, false);
            _tuner_properties[c].UpdateBigLabel("");

            // codecs and size belong to the lost signal. Only here, not on a short loss of the lock: the player keeps running then
            // and does not report them again.
            _last_video_codec[c] = "";
            _last_audio_codec[c] = "";
            _tuner_properties[c].UpdateValue("video_codec", "");
            _tuner_properties[c].UpdateValueTextColor("video_codec", Color.Empty);
            _tuner_properties[c].UpdateValue("video_resolution", "");
            _tuner_properties[c].UpdateValue("audio_info", "");

            if (_recorders[c] != null && _recorders[c].record)
            {
                _recorders[c].record = false;
                _tuner_properties[c].UpdateRecordButtonColor("media_controls_" + c, Color.Transparent);
            }
            if (_streamer[c] != null && _streamer[c].stream && !_streamer[c].steady)
            {
                _streamer[c].stream = false;
                _tuner_properties[c].UpdateStreamButtonColor("media_controls_" + c, Color.Transparent);
            }
        }

        // C/N in dB the received MODCOD needs (threshold tables in lookups.cs), NaN if it is not in them
        private static double CnNeededDb(int standard, string modcod)
        {
            Dictionary<uint, string> names = standard == 1 ? lookups.modcod_lookup_dvbs : lookups.modcod_lookup_dvbs2;
            Dictionary<uint, double> thresholds = standard == 1 ? lookups.modcod_lookup_dvbs_threshold : lookups.modcod_lookup_dvbs2_threshold;

            foreach (KeyValuePair<uint, string> entry in names)
            {
                if (entry.Key != 0 && entry.Value == modcod && thresholds.TryGetValue(entry.Key, out double needed))
                    return needed;
            }

            return double.NaN;
        }

        private void UpdateMediaProperties(int tuner, MediaStatus media_status)
        {
            DynamicPropertyGroup group = _tuner_properties[tuner];

            group.UpdateTitle("Tuner " + (tuner + 1) + " - " + _media_player[tuner].GetName());
            group.UpdateValue("video_codec", MediaStatus.CodecDisplayName(media_status.VideoCodec));
            group.UpdateValueTextColor("video_codec", MediaStatus.VideoCodecColor(_ts_parsers[tuner] != null ? _ts_parsers[tuner].Analyzer.Av1Label : 0));
            group.UpdateValue("video_resolution", media_status.ResolutionText());

            TSAnalysis analysis = _ts_parsers[tuner] != null ? _ts_parsers[tuner].Analyzer.Get() : default(TSAnalysis);
            group.UpdateValue("audio_info", media_status.AudioInfoText(analysis));

            _last_audio_codec[tuner] = media_status.AudioCodecText(analysis);
            _last_video_codec[tuner] = media_status.VideoCodec;
        }

        public override Dictionary<string, string> GetSignalData(int device)
        {
            var data = new Dictionary<string, string>();

            data.Add("ServiceName", _last_service_name[device]);
            data.Add("ServiceProvider", _last_service_provider[device]);
            data.Add("dbMargin", _last_margin[device]);
            data.Add("Mer", _last_mer[device]);
            data.Add("SR", _symbol_rate[device].ToString());
            data.Add("VideoCodec", _last_video_codec[device]);
            data.Add("AudioCodec", _last_audio_codec[device]);
            data.Add("Frequency", (_frequency[device] / 1000.0).ToString("F", CultureInfo.InvariantCulture));

            return data;
        }

        public override void UpdateFrequencyPresets(List<StoredFrequency> FrequencyPresets)
        {
            _frequency_presets = FrequencyPresets;
        }

        // ---- media controls and audio ----

        private readonly int[] _previous_volume = new int[Tuners];      // what Unmute goes back to

        private void OnMediaButtonPressed(string key, int function)
        {
            if (!int.TryParse(key.Substring(key.LastIndexOf('_') + 1), out int tuner) || tuner < 0 || tuner >= Tuners)
                return;

            MediaControlsHandler(tuner, function);
        }

        private void MediaControlsHandler(int tuner, int function)
        {
            DynamicPropertyGroup group = _tuner_properties[tuner];
            string controls = "media_controls_" + tuner;

            switch (function)
            {
                case 0: // mute
                    if (_media_player[tuner] == null)
                        return;

                    if (!_settings.DefaultMuted[tuner])
                    {
                        int volume = _media_player[tuner].GetVolume();
                        _previous_volume[tuner] = volume;
                        group.UpdateValue("volume_slider_" + tuner, "0");
                        _media_player[tuner].SetVolume(0);
                        _settings.DefaultVolume[tuner] = (uint)Math.Max(0, volume);
                        _settings.DefaultMuted[tuner] = true;
                        group.UpdateMuteButtonColor(controls, Color.PaleVioletRed);
                    }
                    else
                    {
                        _media_player[tuner].SetVolume(_previous_volume[tuner]);
                        group.UpdateValue("volume_slider_" + tuner, _previous_volume[tuner].ToString());
                        _settings.DefaultMuted[tuner] = false;
                        group.UpdateMuteButtonColor(controls, Color.Transparent);
                    }
                    break;

                case 1: // snapshot
                    if (_playing[tuner])
                        _media_player[tuner].SnapShot(_media_path + CommonFunctions.GenerateTimestampFilename() + ".png");
                    else
                        Log.Error("Can't do snapshot, not locked to a signal");
                    break;

                case 2: // record
                    if (_recorders[tuner].record)
                    {
                        _recorders[tuner].record = false;
                        group.UpdateRecordButtonColor(controls, Color.Transparent);
                    }
                    else if (_playing[tuner])
                    {
                        _recorders[tuner].record = true;
                        group.UpdateRecordButtonColor(controls, CommonFunctions.RecordActiveColor);
                    }
                    else
                    {
                        Log.Error("Can't record, not locked to a signal");
                    }
                    break;

                case 3: // udp stream
                    if (_streamer[tuner].stream)
                    {
                        _streamer[tuner].stream = false;
                        group.UpdateStreamButtonColor(controls, Color.Transparent);
                    }
                    else if (_playing[tuner])
                    {
                        _streamer[tuner].stream = true;
                        group.UpdateStreamButtonColor(controls, CommonFunctions.UdpActiveColor);
                    }
                    else
                    {
                        Log.Error("Can't stream, not locked to a signal");
                    }
                    break;

                case 4: // stop TS
                    StopTuner(tuner);
                    break;
            }
        }

        private void OnSlidersChanged(string key, int value)
        {
            if (!int.TryParse(key.Substring(key.LastIndexOf('_') + 1), out int tuner) || tuner < 0 || tuner >= Tuners)
                return;

            if (key.StartsWith("volume_slider_"))
            {
                _settings.DefaultMuted[tuner] = value == 0;     // volume 0 is a mute, the Mute button follows
                _settings.DefaultVolume[tuner] = (uint)value;
                _media_player[tuner]?.SetVolume(value);
                _tuner_properties[tuner].UpdateMuteButtonColor("media_controls_" + tuner, value == 0 ? Color.PaleVioletRed : Color.Transparent);
            }
            else if (key.StartsWith("balance_slider_"))
            {
                _settings.DefaultBalance[tuner] = value;
                _media_player[tuner]?.SetBalance(value);
            }
        }

        public override void OverrideDefaultMuted(bool Override)
        {
            if (!Override)
                return;

            for (int c = 0; c < Tuners; c++)
            {
                uint volume = _settings.DefaultVolume[c];
                _previous_volume[c] = (int)volume;
                _tuner_properties[c].UpdateValue("volume_slider_" + c, "0");     // side effect: sets DefaultVolume to 0
                _tuner_properties[c].UpdateMuteButtonColor("media_controls_" + c, Color.PaleVioletRed);
                _settings.DefaultMuted[c] = true;
                _settings.DefaultVolume[c] = volume;
            }
        }

        private bool HasPlayer(int device)
        {
            return device >= 0 && device < Tuners && _media_player[device] != null;
        }

        public override int GetVolume(int device)
        {
            return HasPlayer(device) ? _media_player[device].GetVolume() : -1;
        }

        public override void UpdateVolume(int device, int volume_delta)
        {
            if (!HasPlayer(device))
                return;

            int volume = Math.Max(0, Math.Min(200, _media_player[device].GetVolume() + volume_delta));
            _media_player[device].SetVolume(volume);
            _tuner_properties[device]?.UpdateValue("volume_slider_" + device, volume.ToString());
        }

        public override void ToggleMute(int device)
        {
            if (HasPlayer(device))
                MediaControlsHandler(device, 0);
        }

        public override bool? IsMuted(int device)
        {
            return HasPlayer(device) ? _settings.DefaultMuted[device] : (bool?)null;
        }

        public override int GetBalance(int device)
        {
            return device >= 0 && device < Tuners ? _settings.DefaultBalance[device] : 0;
        }

        public override bool SupportsBalance(int device)
        {
            return HasPlayer(device) && _media_player[device].SupportsBalance;
        }

        // Audio balance (#257): the slider in the Properties follows and sets the player and the setting.
        public override void SetBalance(int device, int balance)
        {
            if (device < 0 || device >= Tuners)
                return;

            _tuner_properties[device]?.UpdateValue("balance_slider_" + device, AudioBalance.Clamp(balance).ToString());
        }

        private bool HasStreamer(int device)
        {
            return device >= 0 && device < Tuners && _streamer[device] != null;
        }

        public override void ToggleUdpStream(int device)
        {
            if (HasStreamer(device))
                MediaControlsHandler(device, 3);
        }

        public override bool? IsUdpStreaming(int device)
        {
            return HasStreamer(device) ? _streamer[device].stream : (bool?)null;
        }

        public override bool? IsSteadyStream(int device)
        {
            return HasStreamer(device) ? _streamer[device].steady : (bool?)null;
        }

        public override void SetSteadyStream(int device, bool steady)
        {
            if (!HasStreamer(device))
                return;

            _streamer[device].steady = steady;
            if (steady && !_streamer[device].stream)
                ToggleUdpStream(device);
        }

        public override void ToggleRecording(int device)
        {
            if (device >= 0 && device < Tuners && _recorders[device] != null)
                MediaControlsHandler(device, 2);
        }

        public override bool? IsRecording(int device)
        {
            return device >= 0 && device < Tuners && _recorders[device] != null ? _recorders[device].record : (bool?)null;
        }
    }
}
