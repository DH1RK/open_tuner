using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

using opentuner.MediaSources;
using opentuner.MediaSources.Minitiouner;
using opentuner.MediaSources.Longmynd;
using opentuner.MediaSources.WinterHill;
using opentuner.MediaSources.WbSdr;

using opentuner.MediaPlayers;
using opentuner.MediaPlayers.MPV;
using opentuner.MediaPlayers.FFMPEG;
using opentuner.MediaPlayers.VLC;

using opentuner.Utilities;
using opentuner.ExtraFeatures.BATCSpectrum;
using opentuner.ExtraFeatures.BATCWebchat;
using opentuner.ExtraFeatures.MqttClient;
using opentuner.ExtraFeatures.QuickTuneControl;

using Serilog;
using Serilog.Events;

namespace opentuner
{
    delegate void updateNimStatusGuiDelegate(MainForm gui, TunerStatus new_status);
    delegate void updateTSStatusGuiDelegate(int device, MainForm gui, TSStatus new_status);
    delegate void updateMediaStatusGuiDelegate(int tuner, MainForm gui, MediaStatus new_status);
    delegate void UpdateLBDelegate(ListBox LB, Object obj);
    delegate void UpdateLabelDelegate(Label LB, Object obj);
    delegate void updateRecordingStatusDelegate(MainForm gui, bool recording_status, string id);

    delegate void UpdateInfoDelegate(StreamInfoContainer info_object, OTSourceData info);

    public partial class MainForm : Form, IMessageFilter
    {
        // extras
        MqttManager mqtt_client;
        BATCSpectrum batc_spectrum = null;
        BATCChat batc_chat;
        QuickTuneControl quickTune_control;

        private static List<OTMediaPlayer> _mediaPlayers;
        private static List<OTSource> _availableSources = new List<OTSource>();
        private static List<TSRecorder> _ts_recorders = new List<TSRecorder>();
        private static List<TSUdpStreamer> _ts_streamers = new List<TSUdpStreamer>();

        private static OTSource videoSource;

        private MainSettings _settings;
        private SettingsManager<MainSettings> _settingsManager;

        private bool _settings_save = true;

        // what the command line gave for this start (it wins over the saved settings): nosave, autoconnect, defaultsource, window, properties,
        // extratools, videoinfo and the extra features spectrum, chat, mqtt, quicktune
        private readonly HashSet<string> _cli_overrides = new HashSet<string>();
        private (int state, int width, int height, int x, int y) _stored_window;

        SettingsManager<List<StoredFrequency>> frequenciesManager;

        List<StoredFrequency> stored_frequencies = new List<StoredFrequency>();
        List<ExternalTool> external_tools = new List<ExternalTool>();

        List<VolumeInfoContainer> volume_display = new List<VolumeInfoContainer>();
        List<StreamInfoContainer> info_display = new List<StreamInfoContainer>();
        // the station's text over each video (#341), same index as info_display
        private readonly List<StationTextOverlay> _text_overlays = new List<StationTextOverlay>();

        private bool source_connected = false;

        SplitterPanel[] video_panels = new SplitterPanel[4];

        bool properties_hidden = false;
        bool ExtraTool_hidden = false;

        public void UpdateInfo(StreamInfoContainer info_object, OTSourceData info)
        {

            if (info_object == null)
                return;

            if (info == null)
                return;

            if (info_object.InvokeRequired)
            {
                UpdateInfoDelegate ulb = new UpdateInfoDelegate(UpdateInfo);
                info_object?.Invoke(ulb, new object[] { info_object, info });
            }
            else
            {
                info_object.UpdateInfo(info);
            }
        }

        void ParseCommandLineOptions(string[] args)
        {
            int i = 0;

            while (i < args.Length)
            {
                switch (args[i])
                {
                    case "--nosave":
                        _cli_overrides.Add("nosave");
                        _settings_save = false;
                        break;

                    case "--autoconnect":
                        _cli_overrides.Add("autoconnect");
                        _settings.auto_connect = true;
                        break;

                    case "--enablebatcspectrum":
                        _cli_overrides.Add("spectrum");
                        _settings.enable_spectrum_checkbox = true;
                        break;

                    case "--disablebatcspectrum":
                        _cli_overrides.Add("spectrum");
                        _settings.enable_spectrum_checkbox = false;
                        break;

                    case "--enablebatcchat":
                        _cli_overrides.Add("chat");
                        _settings.enable_chatform_checkbox = true;
                        break;

                    case "--disablebatcchat":
                        _cli_overrides.Add("chat");
                        _settings.enable_chatform_checkbox = false;
                        break;

                    case "--enablemqtt":
                        _cli_overrides.Add("mqtt");
                        _settings.enable_mqtt_checkbox = true;
                        break;

                    case "--disablemqtt":
                        _cli_overrides.Add("mqtt");
                        _settings.enable_mqtt_checkbox = false;
                        break;

                    case "--enablequicktune":
                        _cli_overrides.Add("quicktune");
                        _settings.enable_quicktune_checkbox = true;
                        break;

                    case "--disablequicktune":
                        _cli_overrides.Add("quicktune");
                        _settings.enable_quicktune_checkbox = false;
                        break;

                    case "--hideproperties":
                        _cli_overrides.Add("properties");
                        _settings.hide_properties = true;
                        break;

                    case "--showproperties":
                        _cli_overrides.Add("properties");
                        _settings.hide_properties = false;
                        break;

                    case "--showextratools":
                        _cli_overrides.Add("extratools");
                        _settings.hide_ExtraTool = false;
                        break;

                    case "--hideextratools":
                        _cli_overrides.Add("extratools");
                        _settings.hide_ExtraTool = true;
                        break;

                    case "--hidevideoinfo":
                        _cli_overrides.Add("videoinfo");
                        for (int j = 0; j < 4; j++)
                            _settings.show_video_info[j] = false;
                        break;

                    case "--showvideoinfo":
                        _cli_overrides.Add("videoinfo");
                        for (int j = 0; j < 4; j++)
                            _settings.show_video_info[j] = true;
                        break;

                    case "--windowwidth":
                        _cli_overrides.Add("window");
                        int new_window_width = 0;

                        if (int.TryParse(args[i + 1], out new_window_width))
                        {
                            _settings.gui_window_width = new_window_width;
                        }
                        else
                        {
                            Log.Error(args[i + 1] + " is not a valid window width. Integer Expected");
                        }
                        i += 1;
                        break;

                    case "--windowheight":
                        _cli_overrides.Add("window");
                        int new_window_height = 0;

                        if (int.TryParse(args[i + 1], out new_window_height))
                        {
                            _settings.gui_window_height = new_window_height;
                        }
                        else
                        {
                            Log.Error(args[i + 1] + " is not a valid window height. Integer Expected");
                        }
                        i += 1;
                        break;

                    case "--windowx":
                        _cli_overrides.Add("window");
                        int new_window_x = 0;

                        if (int.TryParse(args[i + 1], out new_window_x))
                        {
                            _settings.gui_window_x = new_window_x;
                        }
                        else
                        {
                            Log.Error(args[i + 1] + " is not a valid window x. Integer Expected");
                        }
                        i += 1;
                        break;

                    case "--windowy":
                        _cli_overrides.Add("window");
                        int new_window_y = 0;

                        if (int.TryParse(args[i + 1], out new_window_y))
                        {
                            _settings.gui_window_y = new_window_y;
                        }
                        else
                        {
                            Log.Error(args[i + 1] + " is not a valid window y. Integer Expected");
                        }
                        i += 1;
                        break;

                    case "--defaultsource":
                        _cli_overrides.Add("defaultsource");
                        int new_default_source = 0;

                        if (int.TryParse(args[i + 1], out new_default_source))
                        {
                            if (new_default_source < 4 && new_default_source >= 0)
                            {
                                _settings.default_source = new_default_source;
                            }
                            else
                            {
                                Log.Error(args[i + 1] + " is not a valid default source parameter. 0-3 Expected");
                            }
                        }
                        else
                        {
                            Log.Error(args[i + 1] + " is not a valid default source parameter. 0-3 Expected");
                        }
                        i += 1;
                        break;

                    case "--hideconsolewindow":
                        break;

                    case "--debuglevel":
                        i += 1;
                        break;

                    case "--breakonstall":
                        break;

                    case "--instance":
                        i += 1;     // read in Program.Main
                        break;

                    default:
                        Log.Warning("Unknown command line param: " + args[i]);
                        break;
                }
                // grab next param
                i += 1;
            }
        }

        // "" on main, "-#13" on branch issue-13_..., "-<branch>" on any other branch.
        private static string BranchSuffix()
        {
            string b = Builtin.GitBranch;
            if (b == "main" || b == "unknown") return "";
            var m = System.Text.RegularExpressions.Regex.Match(b, @"^issue-(\d+)");
            return m.Success ? "-#" + m.Groups[1].Value : "-" + b;
        }

        public MainForm(string[] args)
        {
            var compileTime = new DateTime(Builtin.CompileTime, DateTimeKind.Utc);
            DateTimeFormatInfo usDateFormat = new CultureInfo("en-US", false).DateTimeFormat;
            string compileTime_usFormat = compileTime.ToString("u", usDateFormat);

            ThreadPool.GetMinThreads(out int workers, out int ports);
            ThreadPool.SetMinThreads(workers + 6, ports + 6);

            InitializeComponent();

            // one more link under "Documentation and Resources", made like the one of the British Amateur Television Club
            var link_amsat_forum = new Label
            {
                Name = "linkAmsatDlForum",
                Text = "AMSAT-DL Forum",
                AutoSize = true,
                Font = linkBatc.Font,
                ForeColor = linkBatc.ForeColor,
                Cursor = Cursors.Hand,
                Location = new System.Drawing.Point(link2ndTS.Left, link2ndTS.Top)   // right under the BATC link
            };
            // the two links that were below the BATC one move down by one place
            int step = linkPicoTuner.Top - link2ndTS.Top;
            linkPicoTuner.Top += step;
            link2ndTS.Top += step;
            link_amsat_forum.Click += (s, e) => opentuner.Utilities.CommonFunctions.OpenUrl("https://forum.amsat-dl.org/index.php?board/5-wb-transponder/");
            groupBox3.Controls.Add(link_amsat_forum);

            // all the settings dialogs are entries of the menu bar next to "Main" on the start page (#217)
            SettingsInMenuBar(true);

            // the place of the source info box in the window, before a connect hides it (#239)
            Shown += (s, e) => RememberSourceInfoPosition();

            // Must run AFTER InitializeComponent(): the designer bakes a stale "$this.Text" value
            // into MainForm.resx (last saved 2024-07 as "Open Tuner (ZR6TG) - 0.B Version -
            // 2024/07/09"), and InitializeComponent() applies it via resources.ApplyResources(this,
            // "$this") - setting Text before that call gets silently overwritten by the resx value
            // every time, regardless of what it's set to.
            Text = "OpenTuner" + (opentuner.MediaSources.Minitiouner.BoardTable.InstanceGiven ? " #" + opentuner.MediaSources.Minitiouner.BoardTable.Instance : "") + " (" + Builtin.GitUser + " - " + Builtin.GitDescribe + BranchSuffix() + ")";

            // Always log the version information
            // swith logging level to Information
            LogEventLevel lastMinimumLevel = Program.levelSwitch.MinimumLevel;
            Program.levelSwitch.MinimumLevel = LogEventLevel.Information;

            Log.Information(Text + " - built " + compileTime_usFormat);

            // swith logging level back
            Program.levelSwitch.MinimumLevel = lastMinimumLevel;

            // The tab headers of the TabControl are hidden, TabRowStrip draws them instead: the active tab orange (the 3D
            // tab look was hard to read), one row per board when there are several (Pro, V2).
            tabControl1.SizeMode = TabSizeMode.Fixed;
            tabControl1.ItemSize = new System.Drawing.Size(0, 1);
            splitContainer3.SizeChanged += (s, e) => FitLargeVideo();   // the large stream keeps its format when the window changes
            _tab_strip = new TabRowStrip(tabControl1);
            splitContainer1.Panel1.Controls.Add(_tab_strip);   // added after the TabControl (Dock Fill), so it docks at the top

            BuildMuteAllButton();
            WireSplitterReset(splitContainer3, splitContainer3_MouseDoubleClick);
            WireSplitterReset(splitContainer4, splitContainer4_MouseDoubleClick);
            WireSplitterReset(splitContainer5, splitContainer5_MouseDoubleClick);
            DarkTheme.Apply(this, menuStrip1);
            BuildDonateMenu();   // after the theme, which makes every menu entry white
            DarkTheme.DarkScrollBars(PropertiesPage);   // the page of the first board scrolls itself; further boards have their own panel (#272)

            Application.AddMessageFilter(this);

            _settings = new MainSettings();

            //SettingsFormBuilder test = new SettingsFormBuilder(_settings);

            _settingsManager = new SettingsManager<MainSettings>(opentuner.MediaSources.Minitiouner.BoardTable.MainSettingsName());
            _settings = (_settingsManager.LoadSettings(_settings));

            // The first start of an instance: its file is a copy of the one of instance 1. The window of instance 1 and its "Keep window
            // size and position" are not taken over (the instance would never keep a window of its own, #216): it starts where Windows
            // puts it and keeps its own window from then on. Saved at once, so a start that is not closed normally leaves no copy of it.
            if (opentuner.MediaSources.Minitiouner.BoardTable.MainSettingsCopied)
            {
                _settings.gui_window_locked = false;
                _settings.gui_window_state = (int)FormWindowState.Normal;
                _settings.gui_window_width = -1;
                _settings.gui_window_height = -1;
                _settings.gui_window_x = -1;
                _settings.gui_window_y = -1;
                _settingsManager.SaveSettings(_settings);
            }

            // reset autoconnect. Will be updated in the next step
            _settings.auto_connect = false;

            // the window as the settings file has it: with "Keep window size and position" this is what the file keeps, also when a
            // command line option sets another window for this start
            _stored_window = (_settings.gui_window_state, _settings.gui_window_width, _settings.gui_window_height, _settings.gui_window_x, _settings.gui_window_y);

            // parse command line options
            ParseCommandLineOptions(args);

            //setup
            _spectrum_natural_height = splitContainer2.Panel2.Height;
            // the spectrum is shown without the header of its tab ("BATC Spectrum"), the panel is the spectrum
            ExtraToolsTab.Visible = false;
            splitContainer2.Panel2.Controls.Add(spectrum);
            spectrum.Dock = DockStyle.Fill;
            splitContainer2.Panel2Collapsed = true;
            splitContainer2.Panel2.Enabled = false;
            splitContainer2.Panel2.Hide();

            checkBatcSpectrum.Checked = _settings.enable_spectrum_checkbox;
            checkBatcChat.Checked = _settings.enable_chatform_checkbox;
            UpdateSpectrumSettingsLink();
            checkMqttClient.Checked = _settings.enable_mqtt_checkbox;
            checkMqttClient.Enabled = _settings.show_mqtt_feature;
            checkQuicktune.Checked = _settings.enable_quicktune_checkbox;

            MarkCommandLineOverrides();

            // load available sources
            _availableSources.Add(new MinitiounerMultiSource());
            _availableSources.Add(new LongmyndSource());
            _availableSources.Add(new WinterHillSource());
            _availableSources.Add(new WbSdrSource());

            comboAvailableSources.Items.Clear();

            for (int c = 0; c < _availableSources.Count; c++)
            {
                comboAvailableSources.Items.Add(_availableSources[c].GetName());
            }

            comboAvailableSources.SelectedIndex = _settings.default_source;
            sourceInfo.Text = _availableSources[_settings.default_source].GetDescription();

            // load stored presets
            frequenciesManager = new SettingsManager<List<StoredFrequency>>("frequency_presets");
            stored_frequencies = frequenciesManager.LoadSettings(stored_frequencies);
        }

        /// <summary>
        /// Connect to Media Source and configure Media Players + extra's based on Media Source initialization.
        /// </summary>
        /// <param name="MediaSource"></param>
        private bool SourceConnect(OTSource MediaSource)
        {
            Log.Information("Connecting to " + MediaSource.GetName());

            videoSource = MediaSource;

            int video_players_required = 0;
            DiagnosticsHelper.Measure("Connect: source Initialize", () => video_players_required = videoSource.Initialize(ChangeVideo, PropertiesPage));

            if (video_players_required < 0)
            {
                Log.Error("Error Connecting MediaSource: " + videoSource.GetName());
                MessageBox.Show("Error Connecting MediaSource: " + videoSource.GetName());
                return false;
            }

            this.Text = this.Text += " - " + videoSource.GetDeviceName();

            // preferred player to use for each video view
            // 0 = vlc, 1 = ffmpeg, 2 = mpv
            Log.Information("Configuring Media Players");
            DiagnosticsHelper.Measure("Connect: media players", () =>
            {
                _mediaPlayers = ConfigureMediaPlayers(videoSource.GetVideoSourceCount(), _settings.mediaplayer_preferences, _settings.mediaplayer_windowed );
                videoSource.ConfigureVideoPlayers(_mediaPlayers);

                // the video size of every stream, for the large view (FitLargeVideo)
                _video_sizes.Clear();
                for (int i = 0; i < _mediaPlayers.Count; i++)
                {
                    int video_nr = i;
                    if (_mediaPlayers[i] != null)
                        _mediaPlayers[i].onVideoOut += (s, status) => VideoSizeReported(video_nr, status);
                }
            });
            videoSource.ConfigureMediaPath(_settings.media_path);

            // set recorders
            DiagnosticsHelper.Measure("Connect: TS recorders and streamers", () =>
            {
                _ts_recorders = ConfigureTSRecorders(videoSource, _settings.media_video_path);
                videoSource.ConfigureTSRecorders(_ts_recorders);

                // set udp streamers
                _ts_streamers = ConfigureTSStreamers(videoSource, _settings.streamer_udp_hosts, _settings.streamer_udp_ports);
                videoSource.ConfigureTSStreamers(_ts_streamers);
            });

            // update gui
            DiagnosticsHelper.Measure("Connect: tabs", () =>
            {
                DiagnosticsHelper.Measure("Connect: tabs, switch to properties page", () =>
                {
                    SourcePage.Hide();
                    tabControl1.TabPages.Remove(SourcePage);
                    tabControl1.TabPages.Add(PropertiesPage);
                });

                // extra tabs next to "Properties" (e.g. "Expert", "Frequency") if the source provides any
                List<KeyValuePair<string, Control>> extra_tabs = null;
                DiagnosticsHelper.Measure("Connect: tabs, create extra tabs", () => extra_tabs = videoSource.GetExtraTabs());

                DiagnosticsHelper.Measure("Connect: tabs, add extra tabs", () =>
                {
                    foreach (var extra_tab in extra_tabs)
                    {
                        TabPage extra_page = new TabPage(extra_tab.Key);
                        extra_page.BackColor = DarkTheme.Frame;   // like the Properties page: the controls on it inherit colours
                        extra_page.ForeColor = System.Drawing.Color.White;
                        extra_page.Controls.Add(extra_tab.Value);
                        tabControl1.TabPages.Add(extra_page);
                    }
                });

                _tab_strip.Rebuild();

                tabControl1.Width = 100;
                DiagnosticsHelper.Measure("Connect: tabs, update (repaint)", () => tabControl1.Update());
            });
            videoSource.OnSourceData += VideoSource_OnSourceData;
            videoSource.StationTextButtonPressed += ToggleStationText;

            return true;
        }

        private TabRowStrip _tab_strip;

        private void VideoSource_OnSourceData(int video_nr, OTSourceData properties, string description)
        {
            if (video_nr >= 0 && video_nr < _tuner_locked.Length)
                _tuner_locked[video_nr] = properties.demod_locked;

            if (video_nr < info_display.Count && video_nr >= 0)
            {
                if (info_display[video_nr] != null)
                {
                    properties.streaming = videoSource.IsUdpStreaming(video_nr) == true;
                    properties.streaming_steady = videoSource.IsSteadyStream(video_nr) == true;
                    properties.recording = videoSource.IsRecording(video_nr) == true;
                    UpdateInfo(info_display[video_nr], properties);
                }
                else
                {
                    Log.Error("info_display is a NULL ponter");
                }
            }
            else
            {
                Log.Error("info_display count does not fit video_nr");
            }

            if (batc_spectrum != null)
            {
                float freq = properties.frequency;
                float sr = properties.symbol_rate;
                string callsign = properties.service_name;

                //Log.Information(callsign.ToString() + "," + freq.ToString() + "," + sr.ToString());

                batc_spectrum.updateSignalCallsign(callsign, freq/1000, sr/1000);
                batc_spectrum.SetTunerLock(video_nr, properties.demod_locked);

                // A source can be tuned from outside: a Longmynd that already runs on a frequency when OpenTuner starts, or one that is
                // changed at the Longmynd. The grey block of the tuner in the spectrum follows what the source reports, unless the report
                // fits what OpenTuner tuned itself (see FollowTuner).
                if (video_nr >= 0 && properties.frequency > 0 && properties.symbol_rate > 0)
                    batc_spectrum.FollowTuner(video_nr, (uint)properties.frequency, (uint)properties.symbol_rate);
            }

            if (mqtt_client != null)
            {
                // send mqtt data
                mqtt_client.SendProperties(properties, videoSource.GetName() + "/" + description);
            }
        }

        public static void UpdateLB(ListBox LB, Object obj)
        {
            if (LB == null)
                return;

            if (LB.InvokeRequired)
            {
                UpdateLBDelegate ulb = new UpdateLBDelegate(UpdateLB);
                if (LB != null)
                {
                    LB?.Invoke(ulb, new object[] { LB, obj });
                }
            }
            else
            {
                if (LB.Items.Count > 1000)
                {
                    LB.Items.Remove(0);
                }

                int i = LB.Items.Add(DateTime.Now.ToShortTimeString() + " : " + obj);
                LB.TopIndex = i;
            }
        }

        public void start_video(int video_number)
        {
            if (_mediaPlayers == null)
            {
                Log.Debug("Media player is still null");
                return;
            }

            if (video_number < _mediaPlayers.Count)
            {
                if (video_number == 0)
                {
                    Log.Information("Ping");
                }

                opentuner.Utilities.DiagnosticsHelper.Measure("Source StartStreaming " + video_number, () => videoSource.StartStreaming(video_number));
                opentuner.Utilities.DiagnosticsHelper.Measure("Player " + _mediaPlayers[video_number].GetName() + " Play " + video_number, () => _mediaPlayers[video_number].Play());
                // Start with volume "muted".
                // The real audio volume is set later.
                // Reason for muting here:
                //   If audio is muted for the tuner and stream
                //   we start with Volume 100 or so here and get an annoying audio glitch.
                //   (detected with MPV player)
                _mediaPlayers[video_number].SetVolume(0);
            }
        }

        public void stop_video(int video_number)
        {
            if (_mediaPlayers == null)
            {
                return;
            }

            if (video_number < _mediaPlayers.Count)
            {
                opentuner.Utilities.DiagnosticsHelper.Measure("Source StopStreaming " + video_number, () => videoSource.StopStreaming(video_number));
                opentuner.Utilities.DiagnosticsHelper.Measure("Player " + _mediaPlayers[video_number].GetName() + " Stop " + video_number, () => _mediaPlayers[video_number].Stop());
            }
        }

        private void ChangeVideo(int video_number, bool start)
        {
            Log.Information("Change Video " + video_number.ToString());

            if (start)
                start_video(video_number-1);
            else 
                stop_video(video_number-1);
        }

        private bool _closing;

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            // Closing the source pumps messages (Application.DoEvents), a second close request (e.g. another
            // click on the close button while the first one is still working) would run all of this a second time.
            if (_closing)
            {
                Log.Information("Exiting: already closing, ignoring the second close request");
                e.Cancel = true;
                return;
            }
            _closing = true;

            Log.Information("Exiting...");

            _uiWatchdog?.Dispose();
            _uiWatchdog = null;

            StopStreamDeck();

            Application.RemoveMessageFilter(this);

            Log.Information("* Saving Settings");

            // save current windows properties
            LeaveVideoFullScreen();
            if (!_settings.gui_window_locked)
            {
                StoreWindowGeometry();
            }
            else
            {
                this.WindowState = FormWindowState.Normal;
                (_settings.gui_window_state, _settings.gui_window_width, _settings.gui_window_height, _settings.gui_window_x, _settings.gui_window_y) = _stored_window;
            }
            _settings.gui_main_splitter_position = splitContainer1.SplitterDistance;
            if (_spectrum_height_applied && !splitContainer2.Panel2Collapsed)
                _settings.gui_spectrum_height = splitContainer2.Panel2.Height;

            if (_settings_save && !_settings.no_save_on_exit)
                _settingsManager.SaveSettings(_settings);

            try
            {
                if (mqtt_client != null)
                {
                    mqtt_client.Disconnect();
                }

                if (batc_spectrum != null)
                    batc_spectrum.Close();

                if (batc_chat != null)
                    batc_chat.Close();

                if (_tuner_highlight_timer != null)
                    _tuner_highlight_timer.Dispose();

                if (quickTune_control != null)
                    quickTune_control.Close();

                if (videoSource != null)
                {
                    // Stop TS (issue #9): put the tuner(s) into the same idle state a "Stop TS"
                    // button click would, before tearing anything else down on exit.
                    for (int i = 0; i < videoSource.GetVideoSourceCount(); i++)
                    {
                        videoSource.StopTuner(i);
                    }
                }

                Log.Information("* Stopping Playing Video");

                if (videoSource != null)
                {
                    for (int i = 0; i < videoSource.GetVideoSourceCount(); i++)
                    {
                        ChangeVideo(i+1, false);
                    }
                }

                Log.Information("* Closing Extra TS Threads");

                // Every step is logged before and after, so a hang on exit shows where it stands (issue #34).
                // close ts streamers
                for (int c = 0; c < _ts_streamers.Count; c++)
                {
                    Log.Information("* Closing TS streamer " + c + "...");
                    _ts_streamers[c].Close();
                    Log.Information("* TS streamer " + c + " closed");
                }

                // close ts recorders
                for (int c = 0; c < _ts_recorders.Count; c++)
                {
                    Log.Information("* Closing TS recorder " + c + "...");
                    _ts_recorders[c].Close();
                    Log.Information("* TS recorder " + c + " closed");
                }

                // close available media sources
                for (int c = 0; c < _availableSources.Count; c++)
                {
                    string source_name = _availableSources[c].GetName();
                    Log.Information("* Closing source " + source_name + "...");
                    var close_sw = System.Diagnostics.Stopwatch.StartNew();
                    _availableSources[c].Close();
                    Log.Information("* Source " + source_name + " closed in " + close_sw.ElapsedMilliseconds + " ms");
                }
            }
            catch (Exception ex)
            {
                // we are closing, we don't really care about exceptions at this point
                Log.Error(ex, "Closing Exception");
            }

            // swith logging level to Information
            LogEventLevel lastMinimumLevel = Program.levelSwitch.MinimumLevel;
            Program.levelSwitch.MinimumLevel = LogEventLevel.Information;

            Log.Information("Bye!");

            // swith logging level back
            Program.levelSwitch.MinimumLevel = lastMinimumLevel;
        }

        private opentuner.Utilities.UiWatchdog _uiWatchdog;

        private void Form1_Load(object sender, EventArgs e)
        {
            _uiWatchdog = new opentuner.Utilities.UiWatchdog();

            if (_settings.media_path.Length == 0 || _settings.media_path == AppDomain.CurrentDomain.BaseDirectory)
            {
                _settings.media_path = AppDomain.CurrentDomain.BaseDirectory + "Screenshots\\";
            }

            if (!Directory.Exists(_settings.media_path))
            {
                try
                {
                    DirectoryInfo di;
                    di = Directory.CreateDirectory(_settings.media_path);
                    Log.Information("directory " + _settings.media_path + " created");
                }
                catch
                {
                    Log.Error("Can not create directory: " + _settings.media_path);
                }
            }

            if (_settings.media_video_path.Length == 0 || _settings.media_video_path == AppDomain.CurrentDomain.BaseDirectory)
            {
                _settings.media_video_path = AppDomain.CurrentDomain.BaseDirectory + "Videos\\";
            }

            if (!Directory.Exists(_settings.media_video_path))
            {
                try
                {
                    DirectoryInfo di;
                    di = Directory.CreateDirectory(_settings.media_video_path);
                    Log.Information("directory " + _settings.media_video_path + " created");
                }
                catch
                {
                    Log.Error("Can not create directory: " + _settings.media_video_path);
                }
            }

            if (_settings.gui_window_width != -1)
            {
                Log.Information("Restoring Window Position:");
                Log.Information(" Size: (h = " + _settings.gui_window_height.ToString() + ", w = " + _settings.gui_window_width.ToString() + ")");
                Log.Information(" Position: (x = " + _settings.gui_window_x.ToString() + ", y = " + _settings.gui_window_y.ToString() + ")");

                this.Height = _settings.gui_window_height;
                this.Width = _settings.gui_window_width;

                this.Left = _settings.gui_window_x;
                this.Top = _settings.gui_window_y;

                this.WindowState = (FormWindowState)_settings.gui_window_state;
            }

            StartStreamDeck();

            // auto connect if specified
            if (_settings.auto_connect || _settings.connect_at_start)
            {
                // blue while the source connects (the UI thread is busy then), dark again when it did not work
            btnSourceConnect.Active = true;
            btnSourceConnect.Refresh();

            source_connected = ConnectSelectedSource();

            btnSourceConnect.Active = source_connected;
            }
            // hide/show video overlay
        }

        private void Batc_spectrum_OnSignalSelected(int Receiver, uint Freq, uint SymbolRate)
        {
            // the rate is only estimated from the width of the signal: the source tries smaller standard rates if it
            // does not lock; the rate can be chosen per tuner in the tuner properties (Symbol Rate, right click)
            videoSource.SetFrequencyFromSpectrum(Receiver, Freq, SymbolRate);
        }

        // Right click in the signal area of the spectrum: tune the tuner of that row to the frequency. The tab is not changed
        // (the Special tab with the symbol rate buttons and the fine tuning is one click away, also in the right click menu
        // of the video). The rate is that of the signal under the mouse; without a signal it stays the one the tuner has.
        private void Batc_spectrum_OnSpectrumRightClick(int Receiver, uint Freq, uint SignalSymbolRate)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new MethodInvoker(() => Batc_spectrum_OnSpectrumRightClick(Receiver, Freq, SignalSymbolRate)));
                return;
            }

            if (videoSource == null || Receiver >= videoSource.GetVideoSourceCount())
                return;

            // a detected signal brings its rate (like a left click); the rate of the tuner only stays if there is no
            // signal under the mouse (narrow signals are often not detected)
            uint symbol_rate = SignalSymbolRate;
            if (symbol_rate == 0)
                symbol_rate = videoSource.GetSymbolRate(Receiver);

            if (symbol_rate == 0)
            {
                Log.Information("Spectrum right click: no symbol rate known for tuner " + (Receiver + 1));
                return;
            }

            videoSource.SetFrequency(Receiver, Freq, symbol_rate, true);
            batc_spectrum?.MarkTuner(Receiver, Freq, symbol_rate);

            HighlightTuner(Receiver);
        }


        // A tuner was set by hand in the Special tab (frequency entry, symbol rate, memory): the block of the tuner in the spectrum is drawn
        // at once, like after a right click, instead of after the source's report (which the spectrum waits for several seconds). Only inside
        // the spectrum's own range (QO-100): a terrestrial frequency or an IF cannot be shown there and leaves the spectrum alone.
        private void Source_TunedByUser(int tuner, uint frequency_khz, uint symbol_rate)
        {
            if (this.IsDisposed)
                return;

            if (this.InvokeRequired)
            {
                this.BeginInvoke(new MethodInvoker(() => Source_TunedByUser(tuner, frequency_khz, symbol_rate)));
                return;
            }

            if (batc_spectrum == null || symbol_rate == 0 || !batc_spectrum.IsInSpectrum(frequency_khz))
                return;

            batc_spectrum.MarkTuner(tuner, frequency_khz, symbol_rate);
        }

        // A tuner was stopped by hand (Stop TS button, S key, menu of the video): its mark (block and number) leaves the spectrum (#253).
        // Not for a lost signal: the tuner still stands on the channel and hunts there.
        private void Source_TunerStopped(int tuner)
        {
            if (this.IsDisposed)
                return;

            if (this.InvokeRequired)
            {
                this.BeginInvoke(new MethodInvoker(() => Source_TunerStopped(tuner)));
                return;
            }

            batc_spectrum?.ClearTuner(tuner);
        }

        // The highlight is shown for a while only, then everything looks as before.
        private const int TunerHighlightSeconds = 10;
        private System.Windows.Forms.Timer _tuner_highlight_timer;

        private void ClearTunerHighlight()
        {
            if (_tuner_highlight_timer != null)
                _tuner_highlight_timer.Stop();

            if (videoSource != null)
                videoSource.SetTunerHighlight(-1, System.Drawing.Color.Empty);

            foreach (StreamInfoContainer info in info_display)
            {
                if (info != null)
                    info.HighlightColor = System.Drawing.Color.Empty;
            }
        }

        // Left click on a video or in the row of a tuner in the spectrum: this tuner is the selected one. Its groups in the
        // tabs and the frame of its info line get the colour of the tuner for a while (the others keep the normal look).
        // The tab is not changed: the user decides what to see (tab strip, right click menu of the video).
        private void SelectTuner(int video_nr)
        {
            HighlightTuner(video_nr);
        }

        // colours the groups of the tuner in the tabs and the frame of its info line for a while, false if there is no such tuner
        private bool HighlightTuner(int video_nr)
        {
            if (videoSource == null || _fullscreen_form != null || video_nr < 0 || video_nr >= videoSource.GetVideoSourceCount())
                return false;

            var tuner_colors = opentuner.MediaSources.Minitiouner.InstrumentLook.TunerColors;
            System.Drawing.Color color = tuner_colors[video_nr % tuner_colors.Length];

            videoSource.SetTunerHighlight(video_nr, color);
            _selected_tuner = video_nr;

            for (int i = 0; i < info_display.Count; i++)
            {
                if (info_display[i] != null)
                    info_display[i].HighlightColor = (i == video_nr) ? color : System.Drawing.Color.Empty;
            }

            if (_tuner_highlight_timer == null)
            {
                _tuner_highlight_timer = new System.Windows.Forms.Timer();
                _tuner_highlight_timer.Tick += (s, ev) => ClearTunerHighlight();
            }
            _tuner_highlight_timer.Stop();
            _tuner_highlight_timer.Interval = TunerHighlightSeconds * 1000;
            _tuner_highlight_timer.Start();

            FollowTunerTab(video_nr);

            return true;
        }

        // The tab strip follows the selected tuner: with several boards every board has its own tabs ("Expert-Pro", "Expert-V2").
        // If one of them is shown (Properties, Expert, TS Info, Special, Chip) and the tuner belongs to another board, the same
        // kind of tab of that board is shown. Tuners of the same board, and any other tab (spectrum, ...), change nothing.
        private void FollowTunerTab(int video_nr)
        {
            string properties_title = videoSource?.GetPropertiesTabTitle(video_nr);
            TabPage current = tabControl1.SelectedTab;
            if (current == null || properties_title == null || !properties_title.StartsWith("Properties"))
                return;

            string suffix = properties_title.Substring("Properties".Length);   // "" or "-Pro"

            foreach (string kind in new[] { "Properties", "Expert", "TS Info", "Special", "Chip" })
            {
                if (!current.Text.StartsWith(kind))
                    continue;

                string rest = current.Text.Substring(kind.Length);
                if (rest != "" && !rest.StartsWith("-"))
                    continue;   // another tab whose name only begins like this

                // the "Properties" page of the first board is the one of the main window, named without the board
                foreach (string wanted in kind == "Properties" ? new[] { kind + suffix, kind } : new[] { kind + suffix })
                {
                    foreach (TabPage page in tabControl1.TabPages)
                    {
                        if (page.Text == wanted)
                        {
                            if (page != current)
                                tabControl1.SelectedTab = page;
                            return;
                        }
                    }
                }

                return;
            }
        }


        private void quitToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Application.Exit();
        }

        private void settingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            settingsForm settings_form = new settingsForm(ref _settings, _cli_overrides);
            bool was_locked = _settings.gui_window_locked;

            if (settings_form.ShowDialog() == DialogResult.OK)
            {
                // the window as it is now becomes the one that is kept
                if (_settings.gui_window_locked && !was_locked)
                {
                    StoreWindowGeometry();
                    _stored_window = (_settings.gui_window_state, _settings.gui_window_width, _settings.gui_window_height, _settings.gui_window_x, _settings.gui_window_y);
                }

                _settingsManager.SaveSettings(_settings);
            }
        }

        // The text of a setting that the command line gave for this start is orange (also in the Settings dialog).
        public static readonly System.Drawing.Color CommandLineColor = System.Drawing.Color.FromArgb(255, 165, 0);

        private void MarkCommandLineOverrides()
        {
            var marks = new (string key, Control control)[]
            {
                ("spectrum", checkBatcSpectrum), ("chat", checkBatcChat), ("mqtt", checkMqttClient),
                ("quicktune", checkQuicktune)
            };

            var tips = new ToolTip();
            foreach (var mark in marks)
            {
                if (!_cli_overrides.Contains(mark.key))
                    continue;

                mark.control.ForeColor = CommandLineColor;
                tips.SetToolTip(mark.control, "Set by a command line option for this start");
            }

            if (_cli_overrides.Contains("properties"))
                hidePanelToolStripMenuItem.ForeColor = CommandLineColor;
            if (_cli_overrides.Contains("extratools"))
                hideExtraToolStripMenuItem.ForeColor = CommandLineColor;
        }

        // The window state, size and position as they are now (a minimised or maximised window with the size it returns to)
        // go into the settings.
        private void StoreWindowGeometry()
        {
            _settings.gui_window_state = (int)this.WindowState;
            if (this.WindowState == FormWindowState.Minimized)
                _settings.gui_window_state = (int)FormWindowState.Normal;

            System.Drawing.Rectangle bounds = this.WindowState == FormWindowState.Normal ? this.Bounds : this.RestoreBounds;
            this.WindowState = FormWindowState.Normal;
            if (this.WindowState == FormWindowState.Normal && bounds.Width <= 0)
                bounds = this.Bounds;

            _settings.gui_window_width = bounds.Width;
            _settings.gui_window_height = bounds.Height;
            _settings.gui_window_x = bounds.Left;
            _settings.gui_window_y = bounds.Top;
        }

        private void sourceSettingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // Once a source is connected the source selection panel (with its Source Settings
            // button) is gone, so this is the way to reach the connected source's settings.
            var source = (source_connected && videoSource != null) ? videoSource : _availableSources[comboAvailableSources.SelectedIndex];
            source.SettingsDialogAnchor = SettingsDialogAnchor();
            source.ShowSettings();
        }

        // Where the settings dialogs of a source with several of them start (#217): on the source info box of the start page,
        // the others go to the right of it. The box is gone once a source is connected, so its place in the window is remembered
        // while it is visible (#239); null = never seen, the dialogs are centred.
        private System.Drawing.Point? _source_info_client_position;

        private void RememberSourceInfoPosition()
        {
            if (sourceInfo.IsHandleCreated && sourceInfo.Visible)
                _source_info_client_position = PointToClient(sourceInfo.PointToScreen(System.Drawing.Point.Empty));
        }

        private System.Drawing.Point? SettingsDialogAnchor()
        {
            RememberSourceInfoPosition();
            return _source_info_client_position.HasValue ? PointToScreen(_source_info_client_position.Value) : (System.Drawing.Point?)null;
        }

        private void hardwareInfoToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // FTDI devices as the USB driver lists them, plus what the connected source knows (none before connect)
            var selected = (source_connected && videoSource != null) ? videoSource : _availableSources[comboAvailableSources.SelectedIndex];
            string other_source = selected is MinitiounerMultiSource ? null : selected.GetName();

            using (var info = new HardwareOverviewForm((source_connected && videoSource != null) ? videoSource : null, other_source))
            {
                info.ShowDialog(this);
            }
        }

        private void qO100WidebandChatToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (batc_chat != null)
                batc_chat.Show();
        }

        private void LoadSeperateWindow(Control VideoControl, string Title, int Nr, Control[] extraControls)
        {
            var external_video_form = new VideoViewForm(VideoControl, Title, Nr, videoSource, extraControls);
            external_video_form.Show();
        }

        private OTMediaPlayer ConfigureVideoPlayer(int nr, int preference, bool seperate_window)
        {
            OTMediaPlayer player = null;

            VolumeInfoContainer video_volume_display = null;
            StreamInfoContainer video_info_display = null;
            Control video_control = null;

            video_volume_display = new VolumeInfoContainer();
            video_volume_display.Tag = nr;

            video_info_display = new StreamInfoContainer(_settings.show_video_info[nr]);
            video_info_display.Tag = nr;
            video_info_display.ItemClicked += (item) => InfoLineItemClicked(nr, item);


            switch (preference)
            {
                case 0: // vlc
                    Log.Information(nr.ToString() + " - " + "VLC");
                    var vlc_video_player = new LibVLCSharp.WinForms.VideoView();
                    vlc_video_player.Dock = DockStyle.Fill;
                    vlc_video_player.MouseClick += video_player_MouseClick;
                    vlc_video_player.MouseWheel += video_player_MouseWheel;
                    vlc_video_player.MouseDoubleClick += video_player_MouseDoubleClick;
                    vlc_video_player.Tag = nr;
                    video_control = vlc_video_player;


                    if (seperate_window)
                    {
                        LoadSeperateWindow(vlc_video_player, "VLC - " + (nr + 1).ToString(), nr, new Control[] {video_volume_display, video_info_display});
                    }
                    else
                    {
                        video_panels[nr].Controls.Add(video_volume_display);
                        video_panels[nr].Controls.Add(video_info_display);
                        video_panels[nr].Controls.Add(vlc_video_player);
                    }

                    player = new VLCMediaPlayer(vlc_video_player);
                    player.Initialize(videoSource.GetVideoDataQueue(nr), nr);
                    break;
                    
                case 1: // ffmpeg
                    Log.Information(nr.ToString() + " - " + "FFMPEG");
                    var ffmpeg_video_player = new FlyleafLib.Controls.WinForms.FlyleafHost();
                    ffmpeg_video_player.Dock = DockStyle.Fill;
                    ffmpeg_video_player.MouseClick += video_player_MouseClick;
                    ffmpeg_video_player.MouseWheel += video_player_MouseWheel;
                    ffmpeg_video_player.MouseDoubleClick += video_player_MouseDoubleClick;
                    ffmpeg_video_player.ToggleFullScreenOnDoubleClick = false; // own full screen handling, see issue #22
                    ffmpeg_video_player.Tag = nr;
                    video_control = ffmpeg_video_player;


                    if (seperate_window)
                    {
                        LoadSeperateWindow(ffmpeg_video_player, "FFMPEG - " + (nr + 1).ToString(), nr, new Control[] { video_volume_display, video_info_display });
                    }
                    else
                    {
                        video_panels[nr].Controls.Add(video_volume_display);
                        video_panels[nr].Controls.Add(video_info_display);
                        video_panels[nr].Controls.Add(ffmpeg_video_player);
                    }

                    player = new FFMPEGMediaPlayer(ffmpeg_video_player, _settings.ffmpeg_latency, _settings.ffmpeg_min_buffer_s);
                    player.Initialize(videoSource.GetVideoDataQueue(nr), nr);
                    break;

                case 2: // mpv
                    Log.Information(nr.ToString() + " - " + "MPV");
                    var mpv_video_player = new PictureBox();
                    mpv_video_player.Dock = DockStyle.Fill;
                    mpv_video_player.MouseClick += video_player_MouseClick;
                    mpv_video_player.MouseWheel += video_player_MouseWheel;
                    mpv_video_player.MouseDoubleClick += video_player_MouseDoubleClick;
                    mpv_video_player.Tag = nr;
                    video_control = mpv_video_player;



                    if (seperate_window)
                    {
                        LoadSeperateWindow(mpv_video_player, "MPV - " + (nr + 1).ToString(), nr, new Control[] { video_volume_display, video_info_display});
                    }
                    else
                    {
                        video_panels[nr].Controls.Add(video_volume_display);
                        video_panels[nr].Controls.Add(video_info_display);
                        video_panels[nr].Controls.Add(mpv_video_player);
                    }

                    player = new MPVMediaPlayer(mpv_video_player.Handle.ToInt64());
                    player.Initialize(videoSource.GetVideoDataQueue(nr), nr);
                    break;
            }


            if (video_volume_display != null)
                volume_display.Add(video_volume_display);

            if (video_info_display != null)
            {
                info_display.Add(video_info_display);

                // the info line takes room from the video: the large view has to follow its height (set when it is painted) and its visibility
                int info_nr = nr;
                video_info_display.SizeChanged += (s, e) => { if (info_nr == _large_video) FitLargeVideo(); };
                video_info_display.VisibleChanged += (s, e) => { if (info_nr == _large_video) FitLargeVideo(); };
            }

            // The player (Fill) has to be laid out last to get what is left below the info line (Top). Added last it is laid
            // out first, fills the whole field and the info line hides the top of the picture.
            if (!seperate_window)
            {
                foreach (Control part in video_panels[nr].Controls)
                {
                    if (part.Dock == DockStyle.Fill)
                    {
                        part.BringToFront();
                        break;
                    }
                }
            }

            // the controls of this video field (volume display, info line, player), for the large view of one stream
            while (_video_parts.Count <= nr)
                _video_parts.Add(null);
            _video_parts[nr] = seperate_window ? null : video_panels[nr].Controls.Cast<Control>().ToArray();

            // after the parts were taken: the text is not one of them, it follows the video on its own
            StationTextOverlay text_overlay = video_control != null ? new StationTextOverlay(video_control, _settings) : null;
            _text_overlays.Add(text_overlay);
            if (text_overlay != null && video_info_display != null)
            {
                StreamInfoContainer info_line = video_info_display;
                info_line.DataUpdated += (data) =>
                {
                    text_overlay.UpdateData(data);
                    ShowTeleState((int)info_line.Tag);
                };
                int text_nr = nr;
                text_overlay.StateChanged += () => ShowTeleState(text_nr);
            }

            return player;
        }

        // Double click on the video shows only the video full screen: the video control is moved into a
        // borderless form and put back into its panel afterwards. Done here instead of by Flyleaf, which
        // restored the window a few pixels smaller on every exit (issue #22).
        private Form _fullscreen_form;
        private Control _fullscreen_video;
        private Control _fullscreen_parent;
        private int _fullscreen_index;
        private Control _fullscreen_info; // the info line above the video, shown in full screen too
        private int _fullscreen_info_index;

        private void video_player_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
                return;

            if (_fullscreen_form != null)
            {
                LeaveVideoFullScreen();
                return;
            }

            Control video = (Control)sender;
            if (video.Parent == null)
                return;

            _fullscreen_video = video;
            _fullscreen_parent = video.Parent;
            _fullscreen_index = _fullscreen_parent.Controls.GetChildIndex(video);

            var form = new Form();
            form.FormBorderStyle = FormBorderStyle.None;
            form.BackColor = System.Drawing.Color.Black;
            form.ShowInTaskbar = false;
            form.KeyPreview = true;
            form.StartPosition = FormStartPosition.Manual;
            form.Bounds = Screen.FromControl(video).Bounds;
            form.KeyDown += (s, ke) =>
            {
                if (ke.KeyCode == Keys.Escape)
                    LeaveVideoFullScreen();
                else if (IsVideoKey(ke.KeyData) && video.Tag is int)
                    VideoKey(ke.KeyData, (int)video.Tag);
            };
            _fullscreen_form = form;

            _fullscreen_info = null;
            foreach (Control c in _fullscreen_parent.Controls)
            {
                if (c is StreamInfoContainer && c.Tag is int && c.Tag.Equals(video.Tag))
                    _fullscreen_info = c;
            }

            // info first, then video: keeps the dock order of the panel
            if (_fullscreen_info != null)
            {
                _fullscreen_info_index = _fullscreen_parent.Controls.GetChildIndex(_fullscreen_info);
                _fullscreen_info.Parent = form;
            }
            video.Parent = form;
            form.Show(this);
        }

        private void LeaveVideoFullScreen()
        {
            Form form = _fullscreen_form;
            if (form == null)
                return;

            _fullscreen_form = null;

            // lower index first
            if (_fullscreen_info != null && _fullscreen_info_index < _fullscreen_index)
            {
                _fullscreen_info.Parent = _fullscreen_parent;
                _fullscreen_parent.Controls.SetChildIndex(_fullscreen_info, _fullscreen_info_index);
            }
            _fullscreen_video.Parent = _fullscreen_parent;
            _fullscreen_parent.Controls.SetChildIndex(_fullscreen_video, _fullscreen_index);
            if (_fullscreen_info != null && _fullscreen_info.Parent != _fullscreen_parent)
            {
                _fullscreen_info.Parent = _fullscreen_parent;
                _fullscreen_parent.Controls.SetChildIndex(_fullscreen_info, _fullscreen_info_index);
            }
            _fullscreen_info = null;
            form.Close();
            form.Dispose();
        }

        private void video_player_MouseWheel(object sender, MouseEventArgs e)
        {
            int video_nr = (int)((Control)sender).Tag;

            // one step of the volume scale per notch (#254): 1 % up to 20 %, then 5 %
            int current_volume = videoSource.GetVolume(video_nr);
            if (current_volume < 0)
                return;   // no player

            if (e.Delta < 0)
            {
                videoSource.UpdateVolume(video_nr, VolumeSteps.Down(current_volume) - current_volume);
            }
            if (e.Delta > 0)
            {
                videoSource.UpdateVolume(video_nr, VolumeSteps.Up(current_volume) - current_volume);
            }

            if (volume_display.Count > video_nr)
            {
                volume_display[video_nr].UpdateVolume(videoSource.GetVolume(video_nr));
            }
        }

        // Left click selects the tuner (SelectTuner). Right click toggles the info line above the video and the choice is
        // saved. Left click used to do this too, so an accidental click in the picture hid it for good (issue #19).
        private void video_player_MouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                SelectTuner((int)((Control)sender).Tag);
                return;
            }

            if (e.Button != MouseButtons.Right && e.Button != MouseButtons.Middle)
                return;

            int video_nr = (int)((Control)sender).Tag;

            // the wheel click always switches the info line at once, whatever the number of streams
            if (e.Button == MouseButtons.Middle)
            {
                ToggleInfoLine(video_nr);
                return;
            }

            // A menu offers the tabs of this tuner (Properties, Expert, TS Info, Special), the large view of this stream
            // (with three or more streams) and the info line. (In full screen, or when there is nothing but the info line to
            // choose, the right click still switches the info line at once.)
            var tab_pages = TunerTabPages(video_nr);
            if (CanChangeVideoLayout || tab_pages.Count > 0)
            {
                var menu = new ContextMenuStrip();

                // the UDP stream of this tuner at the very top, as the U key of the video does
                bool? udp_streaming = videoSource.IsUdpStreaming(video_nr);
                if (udp_streaming.HasValue)
                {
                    var udp_item = new ToolStripMenuItem(udp_streaming.Value ? "Stop UDP stream" : "Start UDP stream", null, (s, ev) => ToggleUdpStream(video_nr));
                    udp_item.ShortcutKeyDisplayString = "U";
                    menu.Items.Add(udp_item);

                    // ... with the steady stream right below it (the same setting as "Steady stream" in the Main Settings)
                    bool? steady_stream = videoSource.IsSteadyStream(video_nr);
                    if (steady_stream.HasValue)
                    {
                        var steady_item = new ToolStripMenuItem("Steady stream", null, (s, ev) => ToggleSteadyStream(video_nr));
                        steady_item.Checked = steady_stream.Value;
                        steady_item.ShortcutKeyDisplayString = "Shift+U";
                        menu.Items.Add(steady_item);
                    }
                }

                // ... and the recording below it
                bool? recording = videoSource.IsRecording(video_nr);
                if (recording.HasValue)
                {
                    var rec_item = new ToolStripMenuItem(recording.Value ? "Stop recording" : "Start recording", null, (s, ev) => ToggleRecording(video_nr));
                    rec_item.ShortcutKeyDisplayString = "Shift+R";
                    menu.Items.Add(rec_item);
                }

                // ... and stopping the decoder (the "Stop TS" button of the tuner)
                bool can_stop = videoSource.CanStopTuner(video_nr);
                if (can_stop)
                {
                    var stop_item = new ToolStripMenuItem("Stop decoder", null, (s, ev) => StopDecoder(video_nr));
                    stop_item.ShortcutKeyDisplayString = "S";
                    menu.Items.Add(stop_item);
                }

                // ... and the text the station sends, if it sends one
                StationTextOverlay station_text = video_nr < _text_overlays.Count ? _text_overlays[video_nr] : null;
                bool has_text = station_text != null && station_text.HasText;
                if (has_text)
                    menu.Items.Add(new ToolStripMenuItem("Show station text", null, (s, ev) => ToggleStationText(video_nr)) { ShortcutKeyDisplayString = "T", Checked = station_text.Wanted });

                if (udp_streaming.HasValue || recording.HasValue || can_stop || has_text)
                    menu.Items.Add(new ToolStripSeparator());

                if (tab_pages.Count > 0)
                {
                    foreach (var entry in tab_pages)
                    {
                        TabPage page = entry.Value;
                        var item = new ToolStripMenuItem(entry.Key, null, (s, ev) => { HighlightTuner(video_nr); tabControl1.SelectedTab = page; });
                        item.Checked = tabControl1.SelectedTab == page;
                        menu.Items.Add(item);
                    }
                }

                // audio shortcuts as a group of their own below the tabs: this stream on / off, only this stream, all streams off
                bool? muted = videoSource.IsMuted(video_nr);
                if (muted.HasValue && _fullscreen_form == null)
                {
                    if (menu.Items.Count > 0)
                        menu.Items.Add(new ToolStripSeparator());

                    var mute_item = new ToolStripMenuItem(muted.Value ? "Unmute this stream" : "Mute this stream", null, (s, ev) => ToggleMuteAndShow(video_nr));
                    mute_item.ShortcutKeyDisplayString = "M";
                    menu.Items.Add(mute_item);

                    // audio balance of this tuner: one ear or both (#257)
                    // (greyed out when the player can't pan, VLC)
                    int balance = videoSource.GetBalance(video_nr);
                    bool can_balance = videoSource.SupportsBalance(video_nr);
                    menu.Items.Add(new ToolStripMenuItem("Audio left", null, (s, ev) => SetVideoBalance(video_nr, AudioBalance.Left)) { ShortcutKeyDisplayString = "L", Checked = can_balance && balance == AudioBalance.Left, Enabled = can_balance });
                    menu.Items.Add(new ToolStripMenuItem("Audio centre", null, (s, ev) => SetVideoBalance(video_nr, AudioBalance.Centre)) { ShortcutKeyDisplayString = "C", Checked = can_balance && balance == AudioBalance.Centre, Enabled = can_balance });
                    menu.Items.Add(new ToolStripMenuItem("Audio right", null, (s, ev) => SetVideoBalance(video_nr, AudioBalance.Right)) { ShortcutKeyDisplayString = "R", Checked = can_balance && balance == AudioBalance.Right, Enabled = can_balance });

                    if (videoSource.GetVideoSourceCount() > 1)
                    {
                        menu.Items.Add("Audio only this stream", null, (s, ev) => SetAudioOnly(video_nr));
                        menu.Items.Add("Mute all streams", null, (s, ev) => SetAudioOnly(-1));
                    }
                }

                if (menu.Items.Count > 0)
                    menu.Items.Add(new ToolStripSeparator());

                if (CanChangeVideoLayout)
                {
                    if (_large_video != video_nr || _large_only)
                        menu.Items.Add(new ToolStripMenuItem("Show large, the others below", null, (s, ev) => ShowLargeVideo(video_nr, false)) { ShortcutKeyDisplayString = "B" });
                    if (_large_video != video_nr || !_large_only)
                        menu.Items.Add(new ToolStripMenuItem("Show only this stream", null, (s, ev) => ShowLargeVideo(video_nr, true)) { ShortcutKeyDisplayString = "X" });
                    if (_large_video >= 0)
                        menu.Items.Add(new ToolStripMenuItem("Show all streams (grid)", null, (s, ev) => ShowVideoGrid()) { ShortcutKeyDisplayString = "G" });
                    menu.Items.Add(new ToolStripMenuItem("Reset grid (equal sizes)", null, (s, ev) => ResetVideoGrid()) { ShortcutKeyDisplayString = "Shift+G" });
                    menu.Items.Add(new ToolStripSeparator());
                }

                menu.Items.Add(InfoLineVisible(video_nr) ? "Hide info line (wheel click)" : "Show info line (wheel click)", null, (s, ev) => ToggleInfoLine(video_nr));
                menu.Closed += (s, ev) => BeginInvoke(new MethodInvoker(menu.Dispose));

                // at least 75 px wider than the longest entry, so that the keys at the right (S, M, B, X, G ...) stand apart from the text
                menu.Renderer = new VideoMenuRenderer();
                menu.MinimumSize = new System.Drawing.Size(menu.PreferredSize.Width + 75, 0);
                // the entries keep their narrow width when the menu is made wider: stretch them over the whole menu, so that the keys can stand at its right edge
                menu.Opened += (s, ev) =>
                {
                    foreach (ToolStripItem entry in menu.Items)
                    {
                        entry.AutoSize = false;
                        entry.Width = menu.ClientSize.Width - menu.Padding.Right;
                    }
                };
                menu.Show(Cursor.Position);
                CloseMenuWhenMouseLeaves(menu, video_nr, (Control)sender);
                return;
            }

            ToggleInfoLine(video_nr);
        }

        // The UDP button of the tuner's Properties group, for the right click menu of the video and the U key.
        private void ToggleUdpStream(int video_nr)
        {
            if (videoSource == null || !videoSource.IsUdpStreaming(video_nr).HasValue)
                return;

            videoSource.ToggleUdpStream(video_nr);
            Log.Information("UDP stream of video " + video_nr.ToString() + ": " + (videoSource.IsUdpStreaming(video_nr) == true ? "on" : "off"));

            if (video_nr >= 0 && video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].SetStreaming(videoSource.IsUdpStreaming(video_nr) == true, videoSource.IsSteadyStream(video_nr) == true);
        }

        // "Steady stream" of this video (Shift+U and the right click menu): the same setting as in the Main Settings, so it is
        // saved there too. Switching it on switches the UDP stream on, switching it off leaves the UDP stream as it is.
        private void ToggleSteadyStream(int video_nr)
        {
            bool? steady = videoSource?.IsSteadyStream(video_nr);
            if (!steady.HasValue)
            {
                Log.Information("Steady stream: video " + (video_nr + 1) + " has no UDP stream to make steady");
                return;
            }

            bool on = !steady.Value;
            videoSource.SetSteadyStream(video_nr, on);
            if (video_nr >= 0 && video_nr < _settings.streamer_udp_steady.Length)
                _settings.streamer_udp_steady[video_nr] = on;
            Log.Information("Steady stream of video " + video_nr.ToString() + ": " + (on ? "on" : "off"));

            if (video_nr >= 0 && video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].SetStreaming(videoSource.IsUdpStreaming(video_nr) == true, videoSource.IsSteadyStream(video_nr) == true);
        }

        // The REC button of the tuner's Properties group, for the right click menu of the video and the Shift+R key.
        private void ToggleRecording(int video_nr)
        {
            if (videoSource == null || !videoSource.IsRecording(video_nr).HasValue)
                return;

            videoSource.ToggleRecording(video_nr);
            Log.Information("Recording of video " + video_nr.ToString() + ": " + (videoSource.IsRecording(video_nr) == true ? "on" : "off"));

            if (video_nr >= 0 && video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].SetRecording(videoSource.IsRecording(video_nr) == true);
        }

        // Left click on a symbol of the info line: the mute symbol toggles the audio, a lit U or R (stream / recording
        // is on) switches it off.
        private void InfoLineItemClicked(int video_nr, InfoLineItem item)
        {
            switch (item)
            {
                case InfoLineItem.Mute:
                    VideoKey(Keys.M, video_nr);
                    break;
                case InfoLineItem.Text:
                    ToggleStationText(video_nr);
                    break;
                case InfoLineItem.Udp:
                    if (videoSource != null && videoSource.IsUdpStreaming(video_nr) == true)
                        ToggleUdpStream(video_nr);
                    break;
                case InfoLineItem.Record:
                    if (videoSource != null && videoSource.IsRecording(video_nr) == true)
                        ToggleRecording(video_nr);
                    break;
            }
        }

        // The field "TELE" of the info line, the key T and the menu of the video: the station's text over the video on / off (#341)
        private void ToggleStationText(int video_nr)
        {
            if (video_nr < 0 || video_nr >= _text_overlays.Count || _text_overlays[video_nr] == null)
                return;

            StationTextOverlay overlay = _text_overlays[video_nr];
            if (!overlay.HasText && !overlay.Wanted)
                return;   // nothing to show

            overlay.Wanted = !overlay.Wanted;
            ShowTeleState(video_nr);

            Log.Information("Station text of video " + video_nr.ToString() + ": " + (overlay.Wanted ? "on" : "off"));
        }

        // the colour of TELE: info line and button of the Properties
        private void ShowTeleState(int video_nr)
        {
            if (video_nr < 0 || video_nr >= _text_overlays.Count || _text_overlays[video_nr] == null)
                return;

            TeleState state = _text_overlays[video_nr].State;
            if (video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].Tele = state;
            videoSource?.SetStationTextState(video_nr, state);
        }

        // The "Stop TS" button of the tuner's Properties group, for the right click menu of the video and the S key: stops the
        // demodulator so that AutoTune can find the next station.
        private void StopDecoder(int video_nr)
        {
            if (videoSource == null || !videoSource.CanStopTuner(video_nr))
                return;

            Log.Information("Stop decoder: video " + video_nr.ToString());
            videoSource.StopTuner(video_nr);
        }

        // The keys of a video: U = UDP stream, Shift+U = steady stream, Shift+R = recording, M = mute, S = stop decoder (same as the buttons of the Properties group),
        // L / C / R = audio left / centre / right (#257, the balance of this tuner), T = the station's text on / off (#341).
        private static bool IsVideoKey(Keys key)
        {
            switch (key)
            {
                case Keys.U: case Keys.U | Keys.Shift: case Keys.R | Keys.Shift: case Keys.M: case Keys.S:
                case Keys.L: case Keys.C: case Keys.R: case Keys.T:
                    return true;
            }

            return false;
        }

        private void VideoKey(Keys key, int video_nr)
        {
            switch (key)
            {
                case Keys.U: ToggleUdpStream(video_nr); break;
                case Keys.U | Keys.Shift: ToggleSteadyStream(video_nr); break;
                case Keys.R | Keys.Shift: ToggleRecording(video_nr); break;
                case Keys.S: StopDecoder(video_nr); break;
                case Keys.T: ToggleStationText(video_nr); break;
                case Keys.L: SetVideoBalance(video_nr, AudioBalance.Left); break;
                case Keys.C: SetVideoBalance(video_nr, AudioBalance.Centre); break;
                case Keys.R: SetVideoBalance(video_nr, AudioBalance.Right); break;
                case Keys.M:
                    if (videoSource != null && videoSource.IsMuted(video_nr).HasValue)
                        ToggleMuteAndShow(video_nr);
                    else
                        Log.Information("Key M: video " + (video_nr + 1) + " cannot be muted (no source or no player)");
                    break;
            }
        }

        // The audio balance of this video's tuner: the key L / C / R, the right click menu (#257). The slider of the Properties follows.
        private void SetVideoBalance(int video_nr, int balance)
        {
            if (videoSource == null || video_nr < 0 || video_nr >= videoSource.GetVideoSourceCount())
                return;

            // a player that can't pan (VLC): the keys do nothing
            if (!videoSource.SupportsBalance(video_nr))
            {
                Log.Information("Audio balance: the player of video " + video_nr.ToString() + " can't set it");
                return;
            }

            videoSource.SetBalance(video_nr, balance);
            Log.Information("Audio balance of video " + video_nr.ToString() + ": " + AudioBalance.ToText(videoSource.GetBalance(video_nr)));

            if (video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].SetBalance(videoSource.GetBalance(video_nr));
        }

        // U, Shift+U, Shift+R, M, S, L, C or R with the mouse over a video act on that video (not while typing in a text field).
        // The layout keys: B = show that video large with the others below, X = only that video (X-large), G = all videos (grid, the sizes as they were), Shift+G = grid reset (equal sizes).
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (CanChangeVideoLayout && !TypingInTextField())
            {
                if (keyData == (Keys.G | Keys.Shift))
                {
                    ResetVideoGrid();
                    return true;
                }

                if (keyData == Keys.G && _large_video >= 0)
                {
                    ShowVideoGrid();
                    return true;
                }

                if (keyData == Keys.B || keyData == Keys.X)
                {
                    int video_nr = VideoUnderMouse(Cursor.Position);
                    if (video_nr >= 0)
                    {
                        ShowLargeVideo(video_nr, keyData == Keys.X);
                        return true;
                    }
                }
            }

            if (IsVideoKey(keyData) && videoSource != null && !TypingInTextField())
            {
                int video_nr = VideoUnderMouse(Cursor.Position);
                if (video_nr >= 0)
                {
                    VideoKey(keyData, video_nr);
                    return true;
                }
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        // The panel a stream is in right now: the one of the grid, or the one it was moved to by "Show large" / "Show only this
        // stream" (video_panels[i] is the panel of the grid position i, in the other views other streams sit in it).
        private Control VideoHost(int video_nr)
        {
            var parts = video_nr < _video_parts.Count ? _video_parts[video_nr] : null;
            if (parts != null && parts.Length > 0 && parts[0].Parent != null)
                return parts[0].Parent;

            return video_nr < video_panels.Length ? video_panels[video_nr] : null;
        }

        // The stream whose field is shown at this screen position, -1 for none (hidden fields of "Show only this stream" do not count).
        private int VideoUnderMouse(System.Drawing.Point position)
        {
            for (int i = 0; i < video_panels.Length; i++)
            {
                Control host = VideoHost(i);
                if (host != null && host.Visible && host.RectangleToScreen(host.ClientRectangle).Contains(position))
                    return i;
            }

            return -1;
        }

        private bool TypingInTextField()
        {
            Control focused = this;
            while (focused is ContainerControl container && container.ActiveControl != null)
                focused = container.ActiveControl;

            return focused is TextBoxBase || focused is ComboBox || focused is NumericUpDown;
        }

        // The right click menu of a video: the key of an entry (S, M, B, X, G ...) stands right aligned, this far from
        // the right edge, not right behind the longest text.
        private class VideoMenuRenderer : ToolStripProfessionalRenderer
        {
            private const int KeyDistanceFromRight = 25;

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                if (e.Item is ToolStripMenuItem item && item.ShortcutKeyDisplayString != null && e.Text == item.ShortcutKeyDisplayString)
                {
                    var area = new System.Drawing.Rectangle(0, e.TextRectangle.Y, item.Width - KeyDistanceFromRight, e.TextRectangle.Height);
                    TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, area, e.TextColor, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    return;
                }

                base.OnRenderItemText(e);
            }
        }

        // The menu of the video closes by itself when the mouse is more than this far (pixels) from it, or when it
        // moves over the field of another stream.
        private const int VideoMenuCloseDistance = 100;

        private void CloseMenuWhenMouseLeaves(ContextMenuStrip menu, int video_nr, Control own_video)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (s, ev) =>
            {
                if (menu.IsDisposed || !menu.Visible)
                {
                    timer.Stop();
                    return;
                }

                System.Drawing.Point mouse = Cursor.Position;
                System.Drawing.Rectangle bounds = menu.Bounds;   // screen coordinates

                if (bounds.Contains(mouse))
                    return;

                int dx = Math.Max(Math.Max(bounds.Left - mouse.X, mouse.X - bounds.Right), 0);
                int dy = Math.Max(Math.Max(bounds.Top - mouse.Y, mouse.Y - bounds.Bottom), 0);
                bool too_far = dx * dx + dy * dy > VideoMenuCloseDistance * VideoMenuCloseDistance;

                int stream_under_mouse = VideoUnderMouse(mouse);
                // _video_parts is cleared when the media players are rebuilt, while the menu may still be open
                bool over_other_stream = stream_under_mouse >= 0 && stream_under_mouse != video_nr
                    && stream_under_mouse < _video_parts.Count && _video_parts[stream_under_mouse] != null;

                if (too_far || over_other_stream)
                    menu.Close();
            };
            menu.Closed += (s, ev) => { timer.Stop(); timer.Dispose(); };
            timer.Start();
        }

        // The tabs of this tuner (name without the board suffix, page) for the right click menu: Properties, Expert, TS Info
        // and Special, as far as the source has them. With several boards the pages carry the board name ("Expert-V2").
        private List<KeyValuePair<string, TabPage>> TunerTabPages(int video_nr)
        {
            var result = new List<KeyValuePair<string, TabPage>>();

            string properties_title = videoSource?.GetPropertiesTabTitle(video_nr);
            if (_fullscreen_form != null || properties_title == null || !properties_title.StartsWith("Properties"))
                return result;

            string suffix = properties_title.Substring("Properties".Length);   // "" or "-Pro"

            foreach (string name in new[] { "Properties", "Expert", "TS Info", "Special" })
            {
                foreach (TabPage page in tabControl1.TabPages)
                {
                    if (page.Text == name + suffix)
                    {
                        result.Add(new KeyValuePair<string, TabPage>(name, page));
                        break;
                    }
                }
            }

            return result;
        }

        // Mutes or unmutes a stream and shows it in the info line at once (the loudspeaker symbol).
        private void ToggleMuteAndShow(int video_nr)
        {
            videoSource.ToggleMute(video_nr);

            if (video_nr >= 0 && video_nr < info_display.Count && info_display[video_nr] != null)
                info_display[video_nr].SetVolume(videoSource.GetVolume(video_nr));
        }
        // Only the audio of this stream is on, all others are muted; -1 mutes everything.
        private void SetAudioOnly(int video_nr)
        {
            for (int device = 0; device < videoSource.GetVideoSourceCount(); device++)
            {
                bool? muted = videoSource.IsMuted(device);
                if (!muted.HasValue)
                    continue;

                bool want_muted = device != video_nr;
                if (muted.Value != want_muted)
                    ToggleMuteAndShow(device);
            }
        }

        private bool InfoLineVisible(int video_nr)
        {
            return info_display.Count > video_nr && info_display[video_nr] != null && info_display[video_nr].Visible;
        }

        private void ToggleInfoLine(int video_nr)
        {
            if (info_display.Count > video_nr)
            {
                if (info_display[video_nr] != null)
                    _settings.show_video_info[video_nr] = info_display[video_nr].Visible = !info_display[video_nr].Visible;
            }
        }

        // ---- large view of one stream (right click on the video) ----------------------------------------------------
        // The controls of every video field are moved between the panels of the 2x2 grid (like the full screen does with
        // the video). One stream on the whole top row and the others below it (one to three fields, the third split in
        // two), or only that stream on the whole video area; "grid" puts everything back.

        private readonly List<Control[]> _video_parts = new List<Control[]>();
        private int _large_video = -1;          // the stream shown large, -1 = the grid
        private bool _large_only = false;       // only that stream is shown
        private SplitContainer _extra_bottom_split;
        private int _grid_splitter = -1;        // where the splitter between the two rows of the grid was, for "grid"
        private int _grid_splitter_top = -1;    // and the splitters between the streams of the top and of the bottom row
        private int _grid_splitter_bottom = -1;
        private readonly Dictionary<int, System.Drawing.Size> _video_sizes = new Dictionary<int, System.Drawing.Size>();

        // A player reports the size of its video (any thread).
        private void VideoSizeReported(int video_nr, MediaStatus status)
        {
            if (status == null || status.VideoWidth == 0 || status.VideoHeight == 0 || !IsHandleCreated)
                return;

            var size = new System.Drawing.Size((int)status.VideoWidth, (int)status.VideoHeight);

            try
            {
                BeginInvoke(new MethodInvoker(() =>
                {
                    if (_video_sizes.TryGetValue(video_nr, out var known) && known == size)
                        return;

                    _video_sizes[video_nr] = size;
                    if (video_nr == _large_video)
                        FitLargeVideo();
                }));
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException)
            {
            }
        }

        // "Show large, the others below": the row of the large stream is as high as its video needs at the full width (the
        // aspect ratio of the video, 16:9 until the player has reported the size), so it is shown completely. The other
        // streams get the rest, but at least a fifth of the area.
        private void FitLargeVideo()
        {
            if (_large_video < 0 || _large_only || splitContainer3.Panel2Collapsed || splitContainer3.Width <= 0)
                return;

            double ratio = 9.0 / 16.0;
            if (_video_sizes.TryGetValue(_large_video, out var size) && size.Width > 0 && size.Height > 0)
                ratio = (double)size.Height / size.Width;

            // the video area is below the info line of the stream (docked at the top of the same panel): it has to fit in as well
            int info_line = _large_video < info_display.Count && info_display[_large_video] != null && info_display[_large_video].Visible
                ? info_display[_large_video].Height : 0;

            int wanted = (int)Math.Round(splitContainer3.Width * ratio) + info_line;
            int smallest_bottom = Math.Max(splitContainer3.Panel2MinSize, splitContainer3.Height / 5);
            int most = splitContainer3.Height - splitContainer3.SplitterWidth - smallest_bottom;
            int distance = Math.Max(splitContainer3.Panel1MinSize, Math.Min(wanted, most));

            if (distance > 0 && distance != splitContainer3.SplitterDistance)
            {
                try
                {
                    splitContainer3.SplitterDistance = distance;
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        // double click on a splitter: the rows get the same height again - except in the large view, where the large stream
        // gets the height of its format
        private void ResetRowSplitter()
        {
            if (_large_video >= 0 && !_large_only)
                FitLargeVideo();
            else
                splitContainer3.SplitterDistance = (int)(splitContainer3.Height * 0.5);
        }

        // two streams are enough: the grid of two is two rows (half the height each), "large" gives one of them the whole width
        // at the height of its format with the other below it, "only this stream" the whole video area
        private bool CanChangeVideoLayout => _fullscreen_form == null && _video_parts.Count >= 2 && _video_parts.All(p => p != null);

        private static void PlaceVideo(Control parent, Control[] parts)
        {
            foreach (var part in parts)
                parent.Controls.Add(part);
        }

        private void TakeOutVideos()
        {
            foreach (var parts in _video_parts)
            {
                foreach (var part in parts)
                    part.Parent?.Controls.Remove(part);
            }

            if (_extra_bottom_split != null)
            {
                _extra_bottom_split.Parent?.Controls.Remove(_extra_bottom_split);
                _extra_bottom_split.Dispose();
                _extra_bottom_split = null;
            }
        }

        private void ShowLargeVideo(int video_nr, bool only_this)
        {
            if (!CanChangeVideoLayout || video_nr < 0 || video_nr >= _video_parts.Count)
                return;

            int count = _video_parts.Count;
            var others = Enumerable.Range(0, count).Where(i => i != video_nr).ToList();

            if (_large_video < 0)
            {
                // the grid comes back with the splitters where they were
                _grid_splitter = splitContainer3.SplitterDistance;
                _grid_splitter_top = splitContainer4.Panel2Collapsed ? -1 : splitContainer4.SplitterDistance;
                _grid_splitter_bottom = splitContainer5.Panel2Collapsed ? -1 : splitContainer5.SplitterDistance;
            }

            SuspendLayout();
            try
            {
                TakeOutVideos();
                _large_video = video_nr;
                _large_only = only_this;

                // the top row holds only this stream, over its whole width
                splitContainer4.Panel2Collapsed = true;
                PlaceVideo(splitContainer4.Panel1, _video_parts[video_nr]);

                if (only_this)
                {
                    // no bottom row; the other streams stay in it, hidden, and keep running
                    splitContainer3.Panel2Collapsed = true;
                    splitContainer5.Panel2Collapsed = false;
                    for (int i = 0; i < others.Count; i++)
                        PlaceVideo(i == 0 ? splitContainer5.Panel1 : splitContainer5.Panel2, _video_parts[others[i]]);
                }
                else
                {
                    splitContainer3.Panel2Collapsed = false;

                    if (others.Count == 1)
                    {
                        splitContainer5.Panel2Collapsed = true;
                        PlaceVideo(splitContainer5.Panel1, _video_parts[others[0]]);
                    }
                    else if (others.Count == 2)
                    {
                        splitContainer5.Panel2Collapsed = false;
                        PlaceVideo(splitContainer5.Panel1, _video_parts[others[0]]);
                        PlaceVideo(splitContainer5.Panel2, _video_parts[others[1]]);
                    }
                    else
                    {
                        // three streams under the large one: the right field of the bottom row is split in two
                        splitContainer5.Panel2Collapsed = false;
                        // looks like the other splitters of the video area (dark bar, black panels, same width)
                        _extra_bottom_split = new SplitContainer
                        {
                            Dock = DockStyle.Fill,
                            Orientation = Orientation.Vertical,
                            BackColor = splitContainer5.BackColor,
                            SplitterWidth = splitContainer5.SplitterWidth
                        };
                        WireSplitterReset(_extra_bottom_split, extra_bottom_split_MouseDoubleClick);
                        _extra_bottom_split.Panel1.BackColor = splitContainer5.Panel1.BackColor;
                        _extra_bottom_split.Panel2.BackColor = splitContainer5.Panel2.BackColor;
                        splitContainer5.Panel2.Controls.Add(_extra_bottom_split);
                        PlaceVideo(splitContainer5.Panel1, _video_parts[others[0]]);
                        PlaceVideo(_extra_bottom_split.Panel1, _video_parts[others[1]]);
                        PlaceVideo(_extra_bottom_split.Panel2, _video_parts[others[2]]);

                        splitContainer5.SplitterDistance = Math.Max(1, splitContainer5.Width / 3);
                        _extra_bottom_split.SplitterDistance = Math.Max(1, _extra_bottom_split.Width / 2);
                    }
                }
            }
            finally
            {
                ResumeLayout(true);
            }

            FitLargeVideo();
        }

        // the grid with equal tiles, from the large view or from the grid itself
        private void ResetVideoGrid()
        {
            if (_large_video >= 0)
                ShowVideoGrid(true);
            else
                ResetGridSplitters();
        }

        // reset: the splitters get equal sizes instead of the sizes they had before the large view
        private void ShowVideoGrid(bool reset = false)
        {
            if (_large_video < 0)
                return;

            SuspendLayout();
            try
            {
                TakeOutVideos();
                _large_video = -1;
                _large_only = false;

                // the grid of two streams (ConfigureVideoLayout) has no right column: one stream in each row
                bool two_streams = _video_parts.Count == 2;
                splitContainer3.Panel2Collapsed = false;
                splitContainer4.Panel2Collapsed = two_streams;
                splitContainer5.Panel2Collapsed = two_streams;

                for (int i = 0; i < _video_parts.Count; i++)
                    PlaceVideo(video_panels[i], _video_parts[i]);
            }
            finally
            {
                ResumeLayout(true);
            }

            Action set_splitters = reset ? (Action)ResetGridSplitters : RestoreGridSplitters;
            set_splitters();

            // once more when the layout has settled: the splitters have been seen to keep the sizes of the large view
            BeginInvoke(new MethodInvoker(() =>
            {
                if (_large_video < 0)
                    set_splitters();
            }));
        }

        private void ResetGridSplitters()
        {
            RestoreSplitter(splitContainer3, (int)(splitContainer3.Height * 0.5));
            if (!splitContainer4.Panel2Collapsed)
                RestoreSplitter(splitContainer4, (int)(splitContainer4.Width * 0.5));
            if (!splitContainer5.Panel2Collapsed)
                RestoreSplitter(splitContainer5, (int)(splitContainer5.Width * 0.5));
        }

        private void RestoreGridSplitters()
        {
            RestoreSplitter(splitContainer3, _grid_splitter);
            RestoreSplitter(splitContainer4, _grid_splitter_top);
            RestoreSplitter(splitContainer5, _grid_splitter_bottom);
        }

        private static void RestoreSplitter(SplitContainer splitter, int distance)
        {
            if (distance <= 0)
                return;

            try
            {
                // a splitter that already reports the wanted distance is not laid out again: move it away first
                if (splitter.SplitterDistance == distance && distance > 1)
                    splitter.SplitterDistance = distance - 1;

                splitter.SplitterDistance = distance;
            }
            catch (InvalidOperationException)
            {
            }
        }

        // configure TS recorders
        private List<TSRecorder> ConfigureTSRecorders(OTSource video_source, string video_path)
        {
            List<TSRecorder> tSRecorders = new List<TSRecorder>();

            for (int c = 0; c < video_source.GetVideoSourceCount(); c++)
            {
                var ts_recorder = new TSRecorder(video_path, c, video_source);
                tSRecorders.Add(ts_recorder);
            }

            return tSRecorders;
        }

        // configure TS streamers
        private List<TSUdpStreamer> ConfigureTSStreamers(OTSource video_source, string[] udpHosts, int[] udpPorts )
        {
            List<TSUdpStreamer> tsStreamers = new List<TSUdpStreamer>();

            for (int c= 0; c < videoSource.GetVideoSourceCount(); c++)
            {
                var ts_streamer = new TSUdpStreamer(udpHosts[c], udpPorts[c], c, video_source);

                // steady UDP stream (Settings): on from the start, the sources show it on the UDP button
                if (c < _settings.streamer_udp_steady.Length && _settings.streamer_udp_steady[c])
                {
                    ts_streamer.steady = true;
                    ts_streamer.stream = true;
                }

                tsStreamers.Add(ts_streamer);   
            }

            return tsStreamers;
        }

        // configure media players
        private List<OTMediaPlayer> ConfigureMediaPlayers(int amount, int[] playerPreference, bool[] windowed)
        {
            List<OTMediaPlayer> mediaPlayers = new List<OTMediaPlayer>();

            _video_parts.Clear();
            _large_video = -1;

            if (amount == 4 && !(videoSource != null && videoSource.VideoGridByColumns))
            {
                video_panels[0] = splitContainer4.Panel1;
                video_panels[2] = splitContainer5.Panel1;
                video_panels[1] = splitContainer4.Panel2;
                video_panels[3] = splitContainer5.Panel2;
            }
            else
            {
                video_panels[0] = splitContainer4.Panel1;
                video_panels[1] = splitContainer5.Panel1;
                video_panels[2] = splitContainer4.Panel2;
                video_panels[3] = splitContainer5.Panel2;
            }

            for (int c = 0; c < amount; c++)
            {
                var media_player = ConfigureVideoPlayer(c, playerPreference[c], windowed[c]);
                mediaPlayers.Add(media_player);
            }

            ConfigureVideoLayout(amount);

            return mediaPlayers;
        }


        // configure video layout - only for 1, 2 or 4 video players 
        // todo: reset for changing sources
        private void ConfigureVideoLayout(int amount)
        {
            splitContainer3.Visible = true;
            splitContainer4.Visible = true;
            splitContainer5.Visible = true;

            switch (amount)
            {
                case 1:
                    splitContainer4.Panel2Collapsed = true;
                    splitContainer4.Panel2.Hide();
                    splitContainer3.Panel2Collapsed = true;
                    splitContainer3.Panel2.Hide();
                    break;
                case 2:
                    splitContainer4.Panel2Collapsed = true;
                    splitContainer4.Panel2.Hide();
                    splitContainer5.Panel2Collapsed = true;
                    splitContainer5.Panel2.Hide();
                    break;
            }
        }

        private void DisconnectCurrentSource()
        {
            toolstripConnectToggle.Text = "Connect Source";
        }

        // The settings dialogs are entries of the menu bar next to "Main" on the start page (a click opens the dialog, no drop-down):
        // Main Settings, Hardware Info and the settings of the source and of the extra features (#217). On the tuner page the menu bar
        // has little room, so they go into the menu "Main", behind its first separator (with the dots of a drop-down entry).
        private void SettingsInMenuBar(bool in_bar)
        {
            var entries = new (ToolStripMenuItem item, string bar_text, string menu_text)[]
            {
                (settingsToolStripMenuItem, "Main Settings", "Main Settings..."),
                (hardwareInfoToolStripMenuItem, "Hardware Info", "Hardware Info..."),
                (sourceSettingsToolStripMenuItem, "Source Settings", "Source Settings"),
                (spectrumSettingsToolStripMenuItem, "BATC Spectrum Settings", "BATC Spectrum Settings..."),
                (chatSettingsToolStripMenuItem, "Wideband Chat Settings", "Wideband Chat Settings..."),
                (mqttSettingsToolStripMenuItem, "MQTT Settings", "MQTT Settings..."),
                (quickTuneSettingsToolStripMenuItem, "Quick Tune Settings", "Quick Tune Settings...")
            };

            int position = in_bar ? menuStrip1.Items.IndexOf(openTunerToolStripMenuItem) + 1 : openTunerToolStripMenuItem.DropDownItems.IndexOf(toolStripSeparator3) + 1;

            foreach (var entry in entries)
            {
                if (entry.item.Owner != null)
                    entry.item.Owner.Items.Remove(entry.item);

                entry.item.Text = in_bar ? entry.bar_text : entry.menu_text;
                if (in_bar)
                    menuStrip1.Items.Insert(position++, entry.item);
                else
                    openTunerToolStripMenuItem.DropDownItems.Insert(position++, entry.item);
            }
        }
        // Both sides of the window (the tabs on the left, the videos and the spectrum on the right) are covered by a dark surface
        // while the source is connected and everything is built (a few seconds): the old start page, the half built tabs with
        // their scroll bars and the half built video fields are not seen, the window goes from the start page to the tuner view
        // in one step.
        private Panel _connect_cover;
        private Panel _connect_cover_right;

        private static Panel CoverFor(Control panel)
        {
            var cover = new Panel { BackColor = DarkTheme.Frame, Dock = DockStyle.Fill };
            panel.Controls.Add(cover);
            cover.BringToFront();
            return cover;
        }

        private void ShowConnectCover(string source_name)
        {
            if (_connect_cover != null)
                return;

            _connect_cover = CoverFor(splitContainer1.Panel1);
            _connect_cover.Controls.Add(new Label
            {
                Text = "Connecting " + source_name + " ...",
                ForeColor = System.Drawing.Color.White,
                Dock = DockStyle.Top,
                Height = 60,
                TextAlign = System.Drawing.ContentAlignment.BottomCenter
            });
            _connect_cover_right = CoverFor(splitContainer1.Panel2);

            // painted now, the UI thread is busy afterwards
            _connect_cover.Refresh();
            _connect_cover_right.Refresh();
        }

        private void HideConnectCover()
        {
            if (_connect_cover == null)
                return;

            splitContainer1.Panel1.Controls.Remove(_connect_cover);
            splitContainer1.Panel2.Controls.Remove(_connect_cover_right);
            _connect_cover.Dispose();
            _connect_cover_right.Dispose();
            _connect_cover = null;
            _connect_cover_right = null;
            splitContainer1.Refresh();
        }
        private bool ConnectSelectedSource()
        {
            ShowConnectCover(_availableSources[comboAvailableSources.SelectedIndex].GetName());
            try
            {
                return ConnectSelectedSourceCore();
            }
            finally
            {
                HideConnectCover();
            }
        }

        private bool ConnectSelectedSourceCore()
        {
            if (!SourceConnect(_availableSources[comboAvailableSources.SelectedIndex]))
                return false;

            // the tuner page has its menu bar tidy: the settings go into the menu Main (on the start page they are in the bar)
            SettingsInMenuBar(false);
            hidePanelToolStripMenuItem.Visible = true;

            if (checkBatcSpectrum.Checked)
            {
                hideExtraToolStripMenuItem.Visible = true;
                // show spectrum
                splitContainer2.Panel2Collapsed = false;
                splitContainer2.Panel2.Enabled = true;
                splitContainer2.Panel2.Show();
                ApplySpectrumHeight(videoSource.GetVideoSourceCount());

                this.DoubleBuffered = true;
                DiagnosticsHelper.Measure("Connect: BATC spectrum", () =>
                {
                    batc_spectrum = new BATCSpectrum(spectrum, videoSource.GetVideoSourceCount(), SourceLnbLoMhz);
                    batc_spectrum.QuickTuneActive = checkQuicktune.Checked;
                    batc_spectrum.OnSignalSelected += Batc_spectrum_OnSignalSelected;
                    batc_spectrum.OnSpectrumRightClick += Batc_spectrum_OnSpectrumRightClick;
                    batc_spectrum.OnTunerSelected += SelectTuner;
                    OTSource.TunedByUser -= Source_TunedByUser;   // once, however often the source is connected
                    OTSource.TunedByUser += Source_TunedByUser;
                    OTSource.TunerStopped -= Source_TunerStopped;
                    OTSource.TunerStopped += Source_TunerStopped;
                });
            }

            if (checkBatcChat.Checked)
            {
                qO100WidebandChatToolStripMenuItem.Visible = true;
                DiagnosticsHelper.Measure("Connect: BATC chat", () => batc_chat = new BATCChat(videoSource));
            }

            if (checkQuicktune.Checked)
            {
                DiagnosticsHelper.Measure("Connect: QuickTune", () => quickTune_control = new QuickTuneControl(videoSource));
            }

            if (checkMqttClient.Checked)
            {
                DiagnosticsHelper.Measure("Connect: MQTT", () => mqtt_client = new MqttManager());
            }

            if (_settings.mute_at_startup)
            {
                _availableSources[comboAvailableSources.SelectedIndex].OverrideDefaultMuted(_settings.mute_at_startup);
            }

            // the saved width of the Properties panel, but wide enough for the tabs of all boards in one row
            splitContainer1.SplitterDistance = Math.Max(_settings.gui_main_splitter_position, _tab_strip.PreferredWidth + 4);

            videoSource.UpdateFrequencyPresets(stored_frequencies);

            //toolstripConnectToggle.Text = "Disconnect Source";
            toolstripConnectToggle.Visible = false;

            // hide/show panels
            TogglePropertiesPanel(_settings.hide_properties);
            if (checkBatcSpectrum.Checked)
            {
                ToggleExtraToolPanel(_settings.hide_ExtraTool);
            }
            this.Focus();
            return true;
        }

        private void btnSourceConnect_Click(object sender, EventArgs e)
        {
            // blue while the source connects (the UI thread is busy then), dark again when it did not work
            btnSourceConnect.Active = true;
            btnSourceConnect.Refresh();

            source_connected = ConnectSelectedSource();

            btnSourceConnect.Active = source_connected;
        }

        private void btnSourceSettings_Click(object sender, EventArgs e)
        {
            // blue from the click (also while the board menu is open) until the settings dialog was closed
            btnSourceSettings.Active = true;
            btnSourceSettings.Refresh();

            var selected_source = _availableSources[comboAvailableSources.SelectedIndex];
            selected_source.SettingsDialogAnchor = SettingsDialogAnchor();
            selected_source.ShowSettings(() => btnSourceSettings.Active = false);
            sourceInfo.Text = _availableSources[comboAvailableSources.SelectedIndex].GetDescription();
        }

        private void comboAvailableSources_SelectedIndexChanged(object sender, EventArgs e)
        {
            // the source chosen here is the one that is selected at the next start (#198); Main Settings > Default source shows the same value
            if (comboAvailableSources.SelectedIndex >= 0)
                _settings.default_source = comboAvailableSources.SelectedIndex;

            sourceInfo.Text = _availableSources[comboAvailableSources.SelectedIndex].GetDescription();
        }

        private void checkMqttClient_CheckedChanged(object sender, EventArgs e)
        {
            _settings.enable_mqtt_checkbox = checkMqttClient.Checked;
        }

        private void checkQuicktune_CheckedChanged(object sender, EventArgs e)
        {
            _settings.enable_quicktune_checkbox = checkQuicktune.Checked;
        }

        private void checkBatcSpectrum_CheckedChanged(object sender, EventArgs e)
        {
            _settings.enable_spectrum_checkbox = checkBatcSpectrum.Checked;
            UpdateSpectrumSettingsLink();
        }

        // no spectrum, no AutoTune: the settings of the spectrum are shown but cannot be used without it; the same for the
        // chat (the entries of the menu "Main"; the Extra Features of the start page have no Settings links any more)
        private void UpdateSpectrumSettingsLink()
        {
            spectrumSettingsToolStripMenuItem.Enabled = checkBatcSpectrum.Checked;
            chatSettingsToolStripMenuItem.Enabled = checkBatcChat.Checked;
        }

        private void spectrumSettingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ShowSpectrumSettings();
        }

        private void ShowSpectrumSettings()
        {
            if (!checkBatcSpectrum.Checked)
                return;

            // tuning modes (AutoTune), threshold, times and the overpower layout of the BATC spectrum
            var spectrum_settingsManager = new SettingsManager<BATCSpectrumSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("spectrumSettings"));
            BATCSpectrumSettings spectrum_settings = spectrum_settingsManager.LoadSettings(new BATCSpectrumSettings());

            using (var spectrum_settings_form = new BATCSpectrumSettingsForm(spectrum_settings, SourceLnbLoMhz))
            {
                if (spectrum_settings_form.ShowDialog() == DialogResult.OK)
                {
                    spectrum_settingsManager.SaveSettings(spectrum_settings);
                    batc_spectrum?.ReloadSettings();
                }
            }
        }

        // The LNB LO (MHz) of tuner 1 of the connected source, 0 if not known: the Freq Offset of its Source Settings, which every source
        // adds when it tells a frequency with the offset (MiniTiouner, Longmynd, WinterHill).
        private double SourceLnbLoMhz()
        {
            if (!source_connected || videoSource == null)
                return 0;
            return (videoSource.GetFrequency(0, true) - videoSource.GetFrequency(0, false)) / 1000.0;
        }

        private void checkBatcChat_CheckedChanged(object sender, EventArgs e)
        {
            UpdateSpectrumSettingsLink();
            _settings.enable_chatform_checkbox = checkBatcChat.Checked;
        }

        private void chatSettingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ShowChatSettings();
        }

        private void ShowChatSettings()
        {
            // webchat settings; with a running chat its own settings are edited: they apply at once, and the chat does not
            // write its old values over the new ones when it is closed
            SettingsManager<WebChatSettings> wc_settingsManager = new SettingsManager<WebChatSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("qo100_webchat_settings"));
            WebChatSettings wc_settings = batc_chat != null
                ? batc_chat.Settings
                : wc_settingsManager.LoadSettings(new WebChatSettings());

            int old_font_size = wc_settings.chat_font_size;

            WebChatSettngsForm wc_settings_form = new WebChatSettngsForm(ref wc_settings);

            if (wc_settings_form.ShowDialog() == DialogResult.OK)
            {
                if (batc_chat != null)
                {
                    batc_chat.ApplySettings();

                    // the lines already written keep their font: build the chat again, it gets the history from the server
                    if (wc_settings.chat_font_size != old_font_size)
                        RestartChat();
                }
                else
                {
                    wc_settingsManager.SaveSettings(wc_settings);
                }
            }

        }

        // a new chat window with the saved settings, shown again if it was visible (the login has to be done again unless
        // auto login is on)
        private void RestartChat()
        {
            if (batc_chat == null || videoSource == null)
                return;

            bool was_visible = batc_chat.Visible;

            batc_chat.CloseForRestart();
            batc_chat = new BATCChat(videoSource);

            if (was_visible)
                batc_chat.Show();
        }

        private void linkDocumentation_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/opentuner-documentation/");
        }

        private void mqttSettingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // mqtt settings
            MqttManagerSettings mqtt_settings = new MqttManagerSettings();
            SettingsManager<MqttManagerSettings> mqtt_settingsManager = new SettingsManager<MqttManagerSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("mqttclient_settings"));
            mqtt_settings = mqtt_settingsManager.LoadSettings(mqtt_settings);

            MqttSettingsForm mqtt_settings_form = new MqttSettingsForm(ref mqtt_settings);

            if (mqtt_settings_form.ShowDialog(this) == DialogResult.OK)   // with the owner, so that it opens in the middle of the app window (#262)
            {
                mqtt_settingsManager.SaveSettings(mqtt_settings);
            }
        }

        private void quickTuneSettingsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // quick tune settings
            QuickTuneControlSettings quicktune_settings = new QuickTuneControlSettings();
            SettingsManager<QuickTuneControlSettings> quicktune_settingsManager = new SettingsManager<QuickTuneControlSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("quicktune_settings"));
            quicktune_settings = quicktune_settingsManager.LoadSettings(quicktune_settings);

            QuickTuneControlSettingsForm quicktune_settings_form = new QuickTuneControlSettingsForm(ref quicktune_settings);

            if (quicktune_settings_form.ShowDialog() == DialogResult.OK)
            {
                quicktune_settingsManager.SaveSettings(quicktune_settings);
            }
        }

        private void linkSpectrumDocumentation_Click(object sender, EventArgs e)
        {           
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/opentuner-spectrum/");
        }

        private void LinkMqttDocumentation_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/opentuner-mqtt-client/");
        }

        private void linkQuickTuneDocumentation_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/opentuner-quicktune-control/");
        }

        private void linkBatcWebchatDocumentation_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/opentuner-webchat/");
        }

        private void linkOpenTunerUpdates_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/open-tuner/");
        }

        private void linkSourceMoreInfo_Click(object sender, EventArgs e)
        {
            if (_availableSources[comboAvailableSources.SelectedIndex].GetMoreInfoLink().Length > 0 ) 
            {
                opentuner.Utilities.CommonFunctions.OpenUrl(_availableSources[comboAvailableSources.SelectedIndex].GetMoreInfoLink());
            }
        }

        private void linkGithubIssues_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://github.com/DH1RK/open_tuner/issues");

        }

        private void linkForum_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://forum.batc.org.uk/viewforum.php?f=142");

        }

        private void linkSupport_Click(object sender, EventArgs e)
        {
            OpenDonatePage();
        }

        private void linkBatc_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://batc.org.uk/");

        }

        private void link2ndTS_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/adding-2nd-transport-to-batc-minitiouner-v2/");
        }

        private void linkPicoTuner_Click(object sender, EventArgs e)
        {
            opentuner.Utilities.CommonFunctions.OpenUrl("https://www.zr6tg.co.za/2024/02/11/picotuner-an-experimental-dual-ts-alternative/");
        }

        private void menuManageFrequencyPresets_Click(object sender, EventArgs e)
        {
            frequencyManagerForm freqManager = new frequencyManagerForm(stored_frequencies);

            freqManager.ShowDialog();

            frequenciesManager.SaveSettings(stored_frequencies);

            videoSource?.UpdateFrequencyPresets(stored_frequencies);
        }

        private void TogglePropertiesPanel(bool hide)
        {
            if (hide)
            {
                splitContainer1.Panel1.Hide();
                splitContainer1.Panel1Collapsed = true;
                properties_hidden = true;
                hidePanelToolStripMenuItem.Text = "Show Properties";
            }
            else
            {
                splitContainer1.Panel1.Show();
                splitContainer1.Panel1Collapsed = false;
                properties_hidden = false;
                hidePanelToolStripMenuItem.Text = "Hide Properties";
            }
        }

        // Height of the spectrum panel: the splitter above it can be dragged between 75 % of the height of the design
        // and 25 % of the window, the height is saved and restored at the next start (without a saved value: the
        // height of the design). The minimum also keeps every tuner row readable (RX n label area, bandplan).
        private int _spectrum_natural_height;
        private int _spectrum_rows_height;
        private bool _spectrum_height_applied;

        private int SpectrumMaxHeight => Math.Max(_spectrum_rows_height, splitContainer2.Height / 4);

        private void ApplySpectrumHeight(int tuners)
        {
            try
            {
                _spectrum_rows_height = tuners * 22 + 30 + 6;
                int max = SpectrumMaxHeight;
                int min = Math.Min(Math.Max(_spectrum_rows_height, _spectrum_natural_height * 3 / 8), max);
                splitContainer2.IsSplitterFixed = false;
                splitContainer2.SplitterWidth = 6;
                splitContainer2.Panel2MinSize = min;

                if (!_spectrum_height_applied)
                {
                    splitContainer2.SplitterMoved += splitContainer2_SplitterMoved;

                    int wanted = _settings.gui_spectrum_height > 0 ? _settings.gui_spectrum_height : _spectrum_natural_height;
                    wanted = Math.Min(Math.Max(wanted, min), max);
                    int distance = splitContainer2.Height - wanted - splitContainer2.SplitterWidth;
                    distance = Math.Min(distance, splitContainer2.Height - min - splitContainer2.SplitterWidth);
                    distance = Math.Max(distance, splitContainer2.Panel1MinSize);
                    if (distance > 0)
                        splitContainer2.SplitterDistance = distance;

                    _spectrum_height_applied = true;
                    Log.Information("Spectrum height " + splitContainer2.Panel2.Height + " px (saved " + _settings.gui_spectrum_height + ", design " + _spectrum_natural_height + ", minimum " + min + ", maximum " + max + ")");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Spectrum height could not be set");
            }
        }

        private bool _fixing_spectrum_height;

        // the splitter must not make the spectrum higher than the maximum
        private void splitContainer2_SplitterMoved(object sender, SplitterEventArgs e)
        {
            // The spectrum can't be lower than its minimum height. With a small window and a source with few tuners the maximum is
            // below that minimum, and moving the splitter to it raised this event again and again until the stack overflowed (#328).
            int max = Math.Max(SpectrumMaxHeight, splitContainer2.Panel2MinSize);
            int distance = splitContainer2.Height - max - splitContainer2.SplitterWidth;

            if (_fixing_spectrum_height || _spectrum_rows_height <= 0 || splitContainer2.Panel2.Height <= max
                || distance < splitContainer2.Panel1MinSize || distance == splitContainer2.SplitterDistance)
                return;

            _fixing_spectrum_height = true;
            try
            {
                splitContainer2.SplitterDistance = distance;
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                _fixing_spectrum_height = false;
            }
        }

        private void ToggleExtraToolPanel(bool hide)
        {
            if (hide)
            {
                splitContainer2.Panel2.Hide();
                splitContainer2.Panel2Collapsed = true;
                ExtraTool_hidden = true;
                hideExtraToolStripMenuItem.Text = "Show Spectrum";
            }
            else
            {
                splitContainer2.Panel2.Show();
                splitContainer2.Panel2Collapsed = false;
                ExtraTool_hidden = false;
                hideExtraToolStripMenuItem.Text = "Hide Spectrum";
            }
        }

        // Logs the exact moment Windows delivers the close request, before any of our own
        // FormClosing code runs - lets us tell apart "Windows took a while to deliver WM_CLOSE"
        // (something outside our message loop, e.g. a hung child/owned window blocking window
        // activation) from "our own handler took a while to start" (see issue #6).
        protected override void WndProc(ref Message m)
        {
            const int WM_CLOSE = 0x0010;
            if (m.Msg == WM_CLOSE)
            {
                Log.Information("MainForm: WM_CLOSE received (thread " + Environment.CurrentManagedThreadId + ")");
            }
            base.WndProc(ref m);
        }

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg == 0X0100 && (Keys)m.WParam.ToInt32() == Keys.P && ModifierKeys == Keys.Control)
            {
                TogglePropertiesPanel(!properties_hidden);
                _settings.hide_properties = properties_hidden;
                return true;
            }
            if (m.Msg == 0X0100 && (Keys)m.WParam.ToInt32() == Keys.E && ModifierKeys == Keys.Control)
            {
                if (checkBatcSpectrum.Checked)
                {
                    ToggleExtraToolPanel(!ExtraTool_hidden);
                    _settings.hide_ExtraTool = ExtraTool_hidden;
                }
                return true;
            }

            return false;
        }

        private void toolstripConnectToggle_Click(object sender, EventArgs e)
        {
            if (!source_connected)
            {
                // blue while the source connects (the UI thread is busy then), dark again when it did not work
            btnSourceConnect.Active = true;
            btnSourceConnect.Refresh();

            source_connected = ConnectSelectedSource();

            btnSourceConnect.Active = source_connected;
            }
        }

        private void ExtraToolsTab_DrawItem(object sender, DrawItemEventArgs e)
        {

        }

        // double click on the bar of a splitter (the handlers were never connected before): the fields get equal sizes again.
        // Both events are used (a SplitContainer does not always raise the double click for its bar); one double click runs it once.
        private static void WireSplitterReset(SplitContainer splitter, MouseEventHandler reset)
        {
            DateTime last = DateTime.MinValue;
            MouseEventHandler guarded = (s, e) =>
            {
                if (!splitter.SplitterRectangle.Contains(e.Location) || (DateTime.Now - last).TotalMilliseconds < 400)
                    return;
                last = DateTime.Now;
                reset(s, e);
            };
            splitter.MouseDoubleClick += guarded;
            splitter.MouseDown += (s, e) =>
            {
                if (e.Clicks == 2)
                    guarded(s, e);
            };
        }

        private void splitContainer3_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            ResetRowSplitter();
            if (splitContainer4.Panel2Collapsed == false)
                splitContainer4.SplitterDistance = (int)(splitContainer4.Width * 0.5);
            if (splitContainer5.Panel2Collapsed == false)
                splitContainer5.SplitterDistance = (int)(splitContainer5.Width * 0.5);
        }

        private void splitContainer4_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            ResetRowSplitter();
            splitContainer4.SplitterDistance = (int)(splitContainer4.Width * 0.5);
            if (splitContainer5.Panel2Collapsed == false)
                splitContainer5.SplitterDistance = (int)(splitContainer5.Width * 0.5);
        }

        private void splitContainer5_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            ResetRowSplitter();
            if (splitContainer4.Panel2Collapsed == false)
                splitContainer4.SplitterDistance = (int)(splitContainer4.Width * 0.5);
            ResetBottomRowSplitters();
        }

        // large view with three streams below: the bottom row gets three equal fields, otherwise two
        private void ResetBottomRowSplitters()
        {
            if (_extra_bottom_split != null)
            {
                splitContainer5.SplitterDistance = Math.Max(1, splitContainer5.Width / 3);
                _extra_bottom_split.SplitterDistance = Math.Max(1, _extra_bottom_split.Width / 2);
            }
            else
                splitContainer5.SplitterDistance = (int)(splitContainer5.Width * 0.5);
        }

        private void extra_bottom_split_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            splitContainer5_MouseDoubleClick(sender, e);
        }

        private void hidePanelToolStripMenuItem_Click(object sender, EventArgs e)
        {
            TogglePropertiesPanel(!properties_hidden);
        }

        private void hideExtraToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ToggleExtraToolPanel(!ExtraTool_hidden);
        }
    }
}
