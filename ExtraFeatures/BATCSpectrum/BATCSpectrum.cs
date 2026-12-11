using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static opentuner.signal;
using System.Windows.Forms;
using System.Xml.Linq;
using System.Diagnostics;
using System.IO;
using System.Drawing.Drawing2D;
using Serilog;
using opentuner.Utilities;

namespace opentuner.ExtraFeatures.BATCSpectrum
{
    public class BATCSpectrum
    {
        public delegate void SignalSelected(int Receiver, uint Freq, uint SymbolRate);

        public event SignalSelected OnSignalSelected;

        // right click in the signal area: tuner of the clicked row, frequency in kHz (centre of the signal under the
        // mouse, else the frequency of the mouse position) and symbol rate of that signal (kS, 0 if there is none)
        public event SignalSelected OnSpectrumRightClick;

        // a tuner was chosen by hand: left click on its row, tuning a bandplan channel (not by AutoTune)
        public event Action<int> OnTunerSelected;

        private static readonly Object list_lock = new Object();

        const int DataHeight = 255;     // range of the spectrum data
        const int MinHeight = 100;
        int height = DataHeight;        // height of the drawing = height of the picture box, so there is no unused area below
        float HeightScale => height / (float)DataHeight;

        // Vertical range (#215): the noise floor (11000 units) stays at its place, the range above it is RangeDb dB high.
        // Units per dB as in CalcDbb; the full height of the data is 65025 units (255 x 255).
        const double FloorUnits = 11000;
        const double UnitsPerDb = 65536.0 * 0.052778;
        private double vertical_gain = 1.0;

        private void SetRangeDb(double range_db)
        {
            double full_range_db = (255.0 * 255.0 - FloorUnits) / UnitsPerDb;       // what the display showed before (15.6 dB)
            vertical_gain = range_db >= 1 ? full_range_db / range_db : 1.0;
        }

        // y position of a spectrum value (given in units / 255, 0 to 255)
        private float YOf(double value255)
        {
            double floor255 = FloorUnits / 255.0;
            return (float)(height - HeightScale * (floor255 + (value255 - floor255) * vertical_gain));
        }
        const int BandplanBaseHeight = 30;
        static int bandplan_height = BandplanBaseHeight;

        // #291: texts, bandplan bars and receiver markers are drawn at full size from this height of the spectrum on and shrink with it,
        // down to half size at half this height (the spectrum can be made low to take little room)
        const float FullSizeHeight = 260f;
        float ui_scale = 1f;

        private void UpdateScale()
        {
            ui_scale = Math.Max(0.5f, Math.Min(1f, height / FullSizeHeight));
            bandplan_height = Math.Max(BandplanBaseHeight / 2, (int)Math.Round(BandplanBaseHeight * ui_scale));
            TunerMarker.Scale = Math.Max(MinTextSize, 10f * ui_scale) / 10f;      // the same factor as the signal texts
        }

        // a font of the size for the height of the spectrum (size in points at full size)
        // (nothing smaller than the text of the frequencies at the top of the spectrum, MinTextSize)
        private const float MinTextSize = 8f;

        private Font ScaledFont(string family, float size)
        {
            return new Font(family, Math.Max(MinTextSize, size * ui_scale));
        }

        private float S(float value) => value * ui_scale;


        Bitmap bmp;
        static Bitmap bmp2;
        Pen greyPen = new Pen(Color.FromArgb(200, 123, 123, 123));
        Pen greyPen2 = new Pen(Color.FromArgb(200, 123, 123, 123));
        SolidBrush bandplanBrush = new SolidBrush(Color.FromArgb(180, 250, 250, 255));
        SolidBrush overpowerBrush = new SolidBrush(Color.FromArgb(128, Color.Red));
        Pen overpowerPen = new Pen(Color.FromArgb(200, Color.Red), 2);

        SolidBrush tuner1Brush = new SolidBrush(Color.FromArgb(50, Color.Blue));
        SolidBrush tuner2Brush = new SolidBrush(Color.FromArgb(50, Color.Green));

        Graphics tmp;
        Graphics tmp2;

        int[,] rx_blocks = new int[4, 3];

        // the demodulator of a tuner is locked (SetTunerLock, reported by the source about twice a second): "RX n" is shown in
        // the colour of the tuner only then, grey while the tuner is free, i.e. stopped or without a lock
        private const int TunerLockSeconds = 5;
        private readonly bool[] _rx_locked = new bool[4];
        private readonly DateTime[] _rx_locked_at = new DateTime[4];

        double start_freq = 10490.5f;

        XElement bandplan;
        Rectangle[] channels;
        IList<XElement> indexedbandplan;
        string InfoText;

        List<string> blocks = new List<string>();

        SpectrumFeed web_socket;
        signal sigs;

        // where the spectrum comes from (#215): the BATC server, an ADI Pluto read over libiio, or a bridge on another machine
        private SpectrumSetup setup = new SpectrumSetup();

        // The setup to switch to when the active one gives no spectrum for FallbackAfterSeconds (null = none). It does not switch back
        // by itself; the menu does.
        public SpectrumSetup FallbackSetup;
        private const int FallbackAfterSeconds = 15;
        private DateTime feed_down_since = DateTime.MinValue;
        private bool on_fallback;

        // the start setup of the settings the setup was taken from: another value there is switched to, otherwise the running one stays
        private int start_setup_setting;


        private PictureBox _spectrum;
        private int _tuners;

        Timer SpectrumTuneTimer;
        Timer websocketTimer;

        // AutoTune: the settings (settings\spectrumSettings.json) and what every tuner is tuned to
        private BATCSpectrumSettings spectrumSettings = new BATCSpectrumSettings();
        private readonly SettingsManager<BATCSpectrumSettings> spectrumSettingsManager = new SettingsManager<BATCSpectrumSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("spectrumSettings"));

        private class TunerState
        {
            public double frequency;                        // MHz, 0 = not tuned yet
            public float sr;                                // MHz
            public DateTime changed = DateTime.MinValue;    // last time it was tuned
            public bool stopped;                            // stopped by hand: no marker, the tuning below is only remembered (#253)
            public bool lost;                               // the signal is gone from the spectrum
            public DateTime lost_since = DateTime.MinValue;
        }

        private readonly TunerState[] tuner_state = { new TunerState(), new TunerState(), new TunerState(), new TunerState() };
        private DateTime autotune_start = DateTime.MaxValue;    // AutoTune waits a few seconds after the connection

        // with QuickTune all tuners stay manual
        public bool QuickTuneActive;

        int connect_retries = 5;
        int connect_retry_count = 0;
        int slow_retry_seconds = 15;
        DateTime last_slow_retry = DateTime.MinValue;

        public void updateSignalCallsign(string callsign, double freq, float sr)
        {
            sigs.updateCurrentSignal(callsign, freq, sr);
        }

        public BATCSpectrum(PictureBox Spectrum, int Tuners, Func<double> lnb_lo_provider = null) 
        {
            _spectrum = Spectrum;

            _tuners = Tuners;
            lnb_lo_mhz_provider = lnb_lo_provider;

            _spectrum.Click += new System.EventHandler(this.spectrum_Click);
            _spectrum.MouseLeave += new System.EventHandler(this.spectrum_MouseLeave);
            _spectrum.MouseMove += new System.Windows.Forms.MouseEventHandler(this.spectrum_MouseMove);
            _spectrum.SizeChanged += new System.EventHandler(this.spectrum_SizeChanged);

            height = Math.Max(_spectrum.Height, MinHeight);
            UpdateScale();
            bmp2 = new Bitmap(_spectrum.Width, bandplan_height);     //bandplan
            bmp = new Bitmap(_spectrum.Width, height);
            tmp = Graphics.FromImage(bmp);
            tmp2 = Graphics.FromImage(bmp2);

            greyPen.DashCap = System.Drawing.Drawing2D.DashCap.Round;
            greyPen.DashPattern = new float[] { 4.0F, 4.0F };

            try
            {
                bandplan = XElement.Load(Path.GetDirectoryName(Application.ExecutablePath) + @"\extra\bandplan.xml");
                drawspectrum_bandplan();
                indexedbandplan = bandplan.Elements().ToList();
                BuildChannelLabels();
                foreach (var channel in bandplan.Elements("channel"))
                {
                    if (!blocks.Contains(channel.Element("block").Value))
                    {
                        blocks.Add(channel.Element("block").Value);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message);
            }

            // the source of the spectrum comes from the settings of the spectrum
            LoadSpectrumSettings();
            start_setup_setting = spectrumSettings.spectrumSetup;
            setup = MakeSetup(EffectiveSetup(start_setup_setting));
            FallbackSetup = MakeFallback();
            SetRangeDb(spectrumSettings.RangeFor(setup.Mode));
            web_socket = setup.CreateFeed();

            sigs = new signal(list_lock);
            sigs.ExternalSource = setup.External;
            sigs.OverpowerExternal = setup.Overpower;
            sigs.AdiPluto = setup.Mode == SpectrumSetup.IioDevice;
            sigs.ReceiverSpectrum = setup.Mode == SpectrumSetup.Receiver;
            web_socket.callback += drawspectrum;
            web_socket.ConnectionStatusChanged += Web_socket_ConnectionStatusChanged;
            sigs.debug += debug;

            // try to connect
            web_socket.start();

            SpectrumTuneTimer = new Timer();
            SpectrumTuneTimer.Interval = 1000;
            SpectrumTuneTimer.Tick += new System.EventHandler(this.SpectrumTuneTimer_Tick);
            SpectrumTuneTimer.Enabled = true;

            websocketTimer = new Timer();
            websocketTimer.Interval = 2000;
            websocketTimer.Tick += new System.EventHandler(this.websocketTimer_Tick);
            websocketTimer.Enabled = true;

            draw_disconnect();
        }

        private void draw_disconnect()
        {
            tmp.Clear(Color.Black);
            tmp.DrawString("Spectrum server not reachable (" + web_socket.Description + ")", new Font("Segoe UI Semibold", 10), Brushes.Red, new PointF(10, 10));

            string retry_text;
            if (connect_retry_count < connect_retries)
                retry_text = "Retrying ...." + connect_retry_count.ToString() + "/" + connect_retries.ToString();
            else
                retry_text = "Trying again every " + (slow_retry_seconds).ToString() + " s";

            tmp.DrawString(retry_text, new Font("Segoe UI Semibold", 10), Brushes.Red, new PointF(10, 30));
            tmp.DrawString("Manual tuning: right click on the bandplan bars below", new Font("Segoe UI Semibold", 10), Brushes.Gray, new PointF(10, 50));

            // keep the bandplan visible and clickable without spectrum data
            DrawBandplan();
            DrawSetupLabel();
            UpdateDrawing();
        }

        private void Web_socket_ConnectionStatusChanged(object sender, bool connection_status)
        {
            if (connection_status)  // we are connected
            {
                // reset retry count
                connect_retry_count = 0;

                // AutoTune starts a few seconds after the connection, when the signals are known
                autotune_start = DateTime.Now.AddSeconds(5);
            }
            else
            {
                // no spectrum data: no AutoTune
                autotune_start = DateTime.MaxValue;
            }
            
        }

        public void Close()
        {
            websocketTimer?.Stop();
            websocketTimer?.Dispose();

            SpectrumTuneTimer?.Stop();
            SpectrumTuneTimer?.Dispose();
            
            // stop socket - not on the UI thread: WebSocket.Close() waits for the server and took up to 8 s with a
            // connection that was not clean, which froze the window on exit (issue #34)
            var socket_to_stop = web_socket;
            if (socket_to_stop != null)
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { socket_to_stop.Shutdown(); }
                    catch (Exception ex) { Log.Debug(ex, "BATC spectrum: closing the websocket failed"); }
                });
        }

        private void websocketTimer_Tick(object sender, EventArgs e)
        {
            if (web_socket != null)
            {
                // no spectrum for a while: the fallback setup, once
                if (web_socket.connected)
                    feed_down_since = DateTime.MinValue;
                else if (feed_down_since == DateTime.MinValue)
                    feed_down_since = DateTime.Now;
                else if (!on_fallback && FallbackSetup != null && FallbackSetup.Mode != setup.Mode
                         && (DateTime.Now - feed_down_since).TotalSeconds >= FallbackAfterSeconds)
                {
                    Log.Information("BATC spectrum: no spectrum from " + setup.Name + " for " + FallbackAfterSeconds + " s, switching to " + FallbackSetup.Name);
                    ApplySetup(FallbackSetup, true);
                    return;
                }

                TimeSpan t = DateTime.Now - web_socket.lastdata;

                if (t.TotalSeconds > 2)
                {
                    web_socket.stop();
                }

                if (!web_socket.connected)
                {
                    draw_disconnect();

                    // first retries every tick, afterwards slowly but without giving up - the server
                    // was once down for days and the spectrum never came back without a restart
                    if (connect_retry_count < connect_retries)
                    {
                        connect_retry_count += 1;
                        debug("Websocket Not Connected: Retrying " + connect_retry_count.ToString() + "/" + connect_retries.ToString());
                        web_socket.start();
                    }
                    else if ((DateTime.Now - last_slow_retry).TotalSeconds >= slow_retry_seconds)
                    {
                        last_slow_retry = DateTime.Now;
                        debug("Websocket Not Connected: Retrying (every " + slow_retry_seconds.ToString() + " s)");
                        web_socket.start();
                    }
                }

            }
        }

        // ---- AutoTune -------------------------------------------------------------------------------------------
        // Once a second (SpectrumTuneTimer, UI thread) the tuners in an Auto mode are looked at, and at most one of
        // them is tuned per round, so that two tuners never choose the same signal. What every tuner is tuned to is
        // noted wherever a signal is tuned (SetTunerState): left click, bandplan, right click and AutoTune itself.

        private void LoadSpectrumSettings()
        {
            try
            {
                spectrumSettings = spectrumSettingsManager.LoadSettings(new BATCSpectrumSettings());
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "BATC spectrum: the settings could not be loaded, using the defaults");
            }

            if (spectrumSettings == null)
                spectrumSettings = new BATCSpectrumSettings();

            // a hand edited file may have fewer than 4 tuners
            if (spectrumSettings.tuneMode == null)
                spectrumSettings.tuneMode = new int[4];
            if (spectrumSettings.avoidBeacon == null)
                spectrumSettings.avoidBeacon = new bool[4];
            Array.Resize(ref spectrumSettings.tuneMode, 4);
            Array.Resize(ref spectrumSettings.avoidBeacon, 4);
        }

        // after the settings window: a tuner that went from Manual to an Auto mode is looked at at once
        public void ReloadSettings()
        {
            int[] old_modes = (int[])spectrumSettings.tuneMode.Clone();
            LoadSpectrumSettings();

            for (int i = 0; i < tuner_state.Length; i++)
                NoteModeChange(i, old_modes[i]);

            // the source: the values of the setups, another start setup is switched to (the range follows in ApplySetup)
            FallbackSetup = MakeFallback();
            int mode = spectrumSettings.spectrumSetup != start_setup_setting ? EffectiveSetup(spectrumSettings.spectrumSetup) : setup.Mode;
            start_setup_setting = spectrumSettings.spectrumSetup;
            ApplySetup(MakeSetup(mode), on_fallback && mode == setup.Mode);
        }

        private void NoteModeChange(int rx, int old_mode)
        {
            if (old_mode == BATCSpectrumSettings.ModeManual && spectrumSettings.tuneMode[rx] != BATCSpectrumSettings.ModeManual)
            {
                tuner_state[rx].changed = DateTime.MinValue;
                tuner_state[rx].lost_since = DateTime.MinValue;
            }
        }

        private void SetTunerState(int rx, double frequency_mhz, float sr_mhz)
        {
            if (rx < 0 || rx >= tuner_state.Length)
                return;

            TunerState state = tuner_state[rx];
            state.frequency = frequency_mhz;
            state.sr = sr_mhz;
            state.changed = DateTime.Now;
            state.stopped = false;
            state.lost = false;
            state.lost_since = DateTime.MinValue;
        }

        // A tuner was stopped by hand (Stop TS, the S key, the menu of the video): its block and number are taken away. A lost signal does
        // not do this, the tuner still stands on the channel and hunts there, so the mark stays. What the tuner was tuned to is kept
        // (AutoTune uses it, and a report of the source that still shows the same tuning does not bring the mark back); the mark returns
        // with the next tuning: a click, the bandplan, a right click, AutoTune, the Special tab, or a report with another tuning.
        public void ClearTuner(int rx)
        {
            if (rx < 0 || rx >= tuner_state.Length)
                return;

            lock (list_lock)
            {
                rx_blocks[rx, 0] = 0;
                rx_blocks[rx, 1] = 0;
                tuner_state[rx].stopped = true;
            }
        }

        // tune a tuner to a signal of the list, like a click on it
        private void TuneToSignal(int rx, signal.Sig s)
        {
            rx_blocks[rx, 0] = Convert.ToInt16(s.fft_centre);
            rx_blocks[rx, 1] = Convert.ToInt16(s.fft_stop - s.fft_start);

            uint freq = Convert.ToUInt32(s.frequency * 1000);
            uint sr = Convert.ToUInt32(s.sr * 1000.0);

            SetTunerState(rx, s.frequency, s.sr);

            debug("Freq: " + freq.ToString());
            debug("SR: " + sr.ToString());

            OnSignalSelected?.Invoke(rx, freq, sr);
        }

        // "Auto (Hold)" under "RX n" in the spectrum, nothing for Manual
        private string TuneModeText(int rx)
        {
            if (QuickTuneActive)
                return "QuickTune";

            switch (spectrumSettings.tuneMode[rx])
            {
                case BATCSpectrumSettings.ModeAutoHold:
                    return "Auto (Hold)";
                case BATCSpectrumSettings.ModeAutoNextNew:
                    return "Auto (Next)";
                case BATCSpectrumSettings.ModeAutoTimed:
                    return spectrumSettings.avoidBeacon[rx] ? "Auto (Timed), no beacon" : "Auto (Timed)";
                default:
                    return "";
            }
        }

        private void SpectrumTuneTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                AutoTuneStep();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: AutoTune failed");
            }
        }

        private void AutoTuneStep()
        {
            DateTime now = DateTime.Now;

            if (QuickTuneActive || now < autotune_start)
                return;

            int tuners = Math.Min(_tuners, tuner_state.Length);

            bool any_auto = false;
            for (int i = 0; i < tuners; i++)
            {
                if (spectrumSettings.tuneMode[i] != BATCSpectrumSettings.ModeManual)
                    any_auto = true;
            }

            if (!any_auto)
                return;

            // the signals the tuners are on, also those of manual tuners: nobody else goes there
            var tuned = new List<signal.TunedSignal>();
            for (int i = 0; i < tuners; i++)
            {
                if (tuner_state[i].frequency > 0)
                    tuned.Add(new signal.TunedSignal(i, tuner_state[i].frequency, tuner_state[i].sr));
            }

            for (int i = 0; i < tuners; i++)
            {
                int mode = spectrumSettings.tuneMode[i];
                if (mode == BATCSpectrumSettings.ModeManual)
                    continue;

                TunerState state = tuner_state[i];
                bool avoid_beacon = spectrumSettings.avoidBeacon[i] || mode != BATCSpectrumSettings.ModeAutoTimed;
                float threshold = spectrumSettings.threshold;
                double timed_seconds = spectrumSettings.autoTuneTimeValue;
                double hold_seconds = spectrumSettings.autoHoldTimeValue;

                List<signal.TunedSignal> others = tuned.Where(t => t.tuner != i).ToList();
                bool is_tuned = state.frequency > 0;

                bool lost = is_tuned && sigs.SignalLost(state.frequency, state.sr, avoid_beacon);
                if (lost && !state.lost)
                    state.lost_since = now;
                state.lost = lost;

                double since_tuned = (now - state.changed).TotalSeconds;
                double since_lost = (now - state.lost_since).TotalSeconds;

                signal.Sig next = new signal.Sig();

                if (mode == BATCSpectrumSettings.ModeAutoTimed)
                {
                    if (!is_tuned || lost || since_tuned > timed_seconds)
                        next = sigs.FindNextTimedSignal(state.frequency, state.sr, others, avoid_beacon, threshold);
                }
                else if (!is_tuned)
                {
                    // start: the strongest signal nobody is on
                    next = sigs.FindStrongestSignal(others, avoid_beacon, threshold);
                }
                else if (lost)
                {
                    signal.Sig same = sigs.FindSameSignal(state.frequency, state.sr, others, avoid_beacon, threshold);

                    if (same.frequency > 0)
                    {
                        // the signal is back (the beacon is never "back"); tune again only if its symbol rate is measured differently
                        if (Math.Abs(same.sr - state.sr) > 0.0005f)
                            next = same;
                        else
                            state.lost = false;
                    }
                    else if (since_lost > hold_seconds || signal.IsBeacon(state.frequency))
                    {
                        next = sigs.FindNearestSignal(state.frequency, state.sr, others, avoid_beacon, threshold, false);
                    }
                }
                else if (mode == BATCSpectrumSettings.ModeAutoNextNew && since_tuned > timed_seconds)
                {
                    next = sigs.FindNearestSignal(state.frequency, state.sr, others, avoid_beacon, threshold, true);
                }

                if (next.frequency > 0)
                {
                    debug("AutoTune: RX " + (i + 1) + " -> " + next.frequency.ToString("0.000", CultureInfo.InvariantCulture) + " MHz, " + (next.sr * 1000).ToString("0") + " kS");
                    TuneToSignal(i, next);
                    return;     // one tuner per round
                }
            }
        }

        // the tuner row whose label ("RX n" and the mode text under it, at the left of the row) is at this point, -1 if none
        private int TuneModeLabelRow(int X, int Y)
        {
            const int LabelWidth = 150;     // the widest text is "Auto (Timed), no beacon"
            const int LabelHeight = 44;     // RX n, mode text

            int tuners = Math.Min(_tuners, tuner_state.Length);
            if (X > LabelWidth || tuners <= 0)
                return -1;

            int rx = determine_rx(Y);
            if (rx < 0 || rx >= tuners)
                return -1;

            int row_top = rx * ((_spectrum.Height - bandplan_height) / _tuners);
            return Y - row_top <= LabelHeight ? rx : -1;
        }

        // right click on the label: the four tuning modes, the current one ticked; stored in the settings at once
        private void ShowTuneModeMenu(int rx, int X, int Y)
        {
            if (QuickTuneActive)
                return;

            string[] names = { "Manual", "Auto (Hold)", "Auto (Next new)", "Auto (Timed)" };

            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripLabel("RX " + (rx + 1).ToString() + " tuning mode"));
            menu.Items.Add(new ToolStripSeparator());

            for (int mode = 0; mode < names.Length; mode++)
            {
                int selected_mode = mode;
                var item = new ToolStripMenuItem(names[mode]);
                item.Checked = spectrumSettings.tuneMode[rx] == mode;
                item.Click += (s, e) => SetTuneMode(rx, selected_mode);
                menu.Items.Add(item);
            }

            menu.Closed += (s, e) => _spectrum.BeginInvoke(new MethodInvoker(menu.Dispose)); // after the item click ran
            menu.Show(_spectrum, new Point(X, Y));
        }

        // the mode of a tuner is changed and stored, like the middle click dialog does (Avoid Beacon stays as it is)
        private void SetTuneMode(int rx, int mode)
        {
            int old_mode = spectrumSettings.tuneMode[rx];
            if (old_mode == mode)
                return;

            spectrumSettings.tuneMode[rx] = mode;
            NoteModeChange(rx, old_mode);

            if (!spectrumSettingsManager.SaveSettings(spectrumSettings))
                Log.Warning("BATC spectrum: the settings could not be saved");
        }

        // middle click: small dialog for the tuning mode of the tuner of the clicked row
        private void ShowTuneModeDialog(int X, int Y)
        {
            int rx = Math.Min(determine_rx(Y), Math.Min(_tuners, tuner_state.Length) - 1);
            if (rx < 0 || QuickTuneActive)
                return;

            int old_mode = spectrumSettings.tuneMode[rx];

            using (var dialog = new oneTunerTuneModeForm(rx + 1, old_mode, spectrumSettings.avoidBeacon[rx]))
            {
                // at the mouse, kept on the screen
                Point at = _spectrum.PointToScreen(new Point(X - dialog.Width / 2, Y));
                Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                at.X = Math.Max(area.Left, Math.Min(at.X, area.Right - dialog.Width));
                at.Y = Math.Max(area.Top, Math.Min(at.Y, area.Bottom - dialog.Height));

                dialog.StartPosition = FormStartPosition.Manual;
                dialog.Location = at;

                if (dialog.ShowDialog() == DialogResult.OK)
                {
                    spectrumSettings.tuneMode[rx] = dialog.getTuneMode();
                    spectrumSettings.avoidBeacon[rx] = dialog.getAvoidBeacon();
                    NoteModeChange(rx, old_mode);

                    if (!spectrumSettingsManager.SaveSettings(spectrumSettings))
                        Log.Warning("BATC spectrum: the settings could not be saved");
                }
            }
        }

        private void debug(string msg)
        {
            Log.Information(msg);
        }

        private void spectrum_MouseLeave(object sender, EventArgs e)
        {
            spectrumTunerHighlight = -1;
            _bandplan_hover = false;
            _label_hover = false;
            _marker_hover = -1;
        }

        // the receiver whose circle or area is under the point, -1 if there is none
        private int MarkerUnder(Point point)
        {
            for (int tuner = 0; tuner < _tuners && tuner < _marker_centres.Length; tuner++)
            {
                if (rx_blocks[tuner, 0] <= 0)
                    continue;

                float radius = TunerMarker.NumberDiameter / 2f;
                float dx = point.X - _marker_centres[tuner].X, dy = point.Y - _marker_centres[tuner].Y;
                if (dx * dx + dy * dy <= radius * radius || TunerBlockArea(tuner).Contains(point))
                    return tuner;
            }
            return -1;
        }

        private void spectrum_SizeChanged(object sender, EventArgs e)
        {
            try
            {
                height = Math.Max(_spectrum.Height, MinHeight);
                UpdateScale();
                bmp2 = new Bitmap(_spectrum.Width, bandplan_height);     //bandplan
                bmp = new Bitmap(_spectrum.Width, height);
                tmp = Graphics.FromImage(bmp);
                tmp2 = Graphics.FromImage(bmp2);

                if (bandplan != null)
                {
                    drawspectrum_bandplan();
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: update failed");
            }
        }


        // Value i of an external source is start + (i + 1) * 9 / 922 MHz (signal.FrequencyAt) and is drawn at place i, so a
        // frequency stands one value left of the linear raster of the grid, the bandplan and the receiver blocks (#274).
        // The raster of the BATC server is less than half a value off, it stays as it is.
        private double RasterShiftValues => setup != null && setup.External ? -1.0 : 0.0;

        private float RasterShiftPixels => (float)(RasterShiftValues * _spectrum.Width / 922.0);

        // quicktune functions
        private void drawspectrum_bandplan()
        {
            int span = 9;
            int count = 0;

            float spectrum_w = _spectrum.Width;
            float spectrum_wScale = spectrum_w / 922;

            List<string> blocks = new List<string>();

            //count blocks ('layers' of bandplan)
            foreach (var channel in bandplan.Elements("channel"))
            {
                count++;
                if (!blocks.Contains(channel.Element("block").Value))
                {
                    blocks.Add(channel.Element("block").Value);
                }
            }

            channels = new Rectangle[count];

            int n = 0;

            //create rectangle blocks to display bandplan
            foreach (var channel in bandplan.Elements("channel"))
            {
                int w = 0;
                int offset = 0;
                float rolloff = 1.35f;
                string xval = channel.Element("x-freq").Value;

                float freq;
                int sr;

                freq = Convert.ToSingle(xval, CultureInfo.InvariantCulture);
                sr = Convert.ToInt32(channel.Element("sr").Value, CultureInfo.InvariantCulture);

                int pos = Convert.ToInt16((922.0 / span) * (freq - start_freq));
                w = Convert.ToInt32(sr / (span * 1000.0) * 922 * rolloff);
                w = Convert.ToInt32(w * spectrum_wScale);

                int split = bandplan_height / blocks.Count();
                int b = blocks.Count();
                foreach (string blk in blocks)
                {
                    if (channel.Element("block").Value == blk)
                    {
                        offset = b * split;
                    }
                    b--;
                }
                channels[n] = new Rectangle(Convert.ToInt32(pos * spectrum_wScale) - (w / 2), offset - (split / 2) - 3, w, split - 2);
                n++;
            }

            //draw blocks
            for (int i = 0; i < count; i++)
            {
                tmp2.FillRectangles(bandplanBrush, new RectangleF[] { channels[i] });      //x,y,w,h
            }
        }

        // the block of a receiver in the spectrum: the width of its signal, the height of its row
        private RectangleF TunerBlockArea(int tuner)
        {
            float scale = _spectrum.Width / 922f;
            float row_height = (_spectrum.Height - bandplan_height) / _tuners;
            return new RectangleF(rx_blocks[tuner, 0] * scale - (rx_blocks[tuner, 1] * scale) / 2f, tuner * row_height, rx_blocks[tuner, 1] * scale, row_height);
        }

        // Where the number of a receiver is drawn (#218): at the signal, at the same height for all receivers in the lower third of the
        // spectrum (below the text of the signals); receivers on the same signal stand side by side, in the order of their numbers
        private readonly bool[] _number_lowered = new bool[4];

        private PointF TunerNumberCentre(int tuner, List<signal.Sig> signals)
        {
            float scale = _spectrum.Width / 922f;
            float spectrum_h = _spectrum.Height - bandplan_height;
            int together = 0, before = 0;
            for (int other = 0; other < _tuners; other++)
            {
                if (rx_blocks[other, 0] <= 0)
                    continue;
                // the same signal: the middle of the other block lies in this block (or the other way round)
                if (Math.Abs(rx_blocks[other, 0] - rx_blocks[tuner, 0]) <= Math.Max(rx_blocks[other, 1], rx_blocks[tuner, 1]) / 2.0)
                {
                    together++;
                    if (other < tuner)
                        before++;
                }
            }
            float x = rx_blocks[tuner, 0] * scale + (before - (together - 1) / 2f) * (TunerMarker.NumberDiameter + 8f);

            // A weak signal (about -4 dBb and below) is so low that its curve reaches the circle: the circle then goes down to half the
            // distance to the bottom, just above the typical noise floor. A few pixels of hysteresis, so it does not jump.
            float high_y = spectrum_h * 0.72f;
            float low_y = spectrum_h - (spectrum_h - high_y) / 2f;
            float radius = TunerMarker.NumberDiameter / 2f;
            foreach (signal.Sig s in signals)
            {
                if (rx_blocks[tuner, 0] >= s.fft_start && rx_blocks[tuner, 0] <= s.fft_stop)
                {
                    float curve_y = YOf(s.fft_strength);
                    if (curve_y >= high_y - radius - 14f)
                        _number_lowered[tuner] = true;
                    else if (curve_y < high_y - radius - 28f)
                        _number_lowered[tuner] = false;
                    break;
                }
            }
            return new PointF(x, _number_lowered[tuner] ? low_y : high_y);
        }

        // the first receiver that is tuned to this signal (its block lies in the signal), -1 if none
        private int TunerOnSignal(signal.Sig s)
        {
            for (int tuner = 0; tuner < _tuners; tuner++)
            {
                if (rx_blocks[tuner, 0] > 0 && rx_blocks[tuner, 0] >= s.fft_start && rx_blocks[tuner, 0] <= s.fft_stop)
                    return tuner;
            }
            return -1;
        }

        private void drawspectrum_signals(List<signal.Sig> signals)
        {
            float spectrum_w = _spectrum.Width;
            float spectrum_wScale = spectrum_w / 922;

            lock (list_lock)        //hopefully lock signals list while drawing
            {
                //draw the text for each signal found
                foreach (signal.Sig s in signals)
                {
                    // a signal weaker than the Threshold (dB below the beacon) is drawn but gets no label (#236), unless a receiver is tuned to it
                    if (!float.IsNaN(s.dbb) && s.dbb < spectrumSettings.threshold && TunerOnSignal(s) < 0)
                        continue;

                    // the info block (Dn: SR: Up: CH:) is over the beacon: the text of the station a receiver is tuned to is not shown then
                    if (!string.IsNullOrEmpty(InfoText) && TunerOnSignal(s) >= 0)
                        continue;

                    // no level of an external source (not linear, the beacon may be partly out of view)
                    string dbb_line = float.IsNaN(s.dbb) || !setup.ShowDbb ? "" : "\n " + s.dbb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "dBb";

                    // the decoded callsign (first line) in orange, the rest white: the white text starts with an empty line
                    using (Font signal_font = ScaledFont("Segoe UI Semibold", 10))
                    {
                        // one line of the font higher than before, so the text (the dBb line in particular) does not touch the curve
                        PointF text_position = new PointF(Convert.ToSingle((s.fft_centre * spectrum_wScale) - 25 * signal_font.Size / 10f), Math.Max(1f, YOf(s.fft_strength) - (50 + (dbb_line.Length > 0 ? 14 : 0)) * signal_font.Size / 10f - signal_font.GetHeight(tmp)));
                        // the callsign in the colour of the first receiver tuned to this signal (#218), orange if there is none
                        int on_tuner = TunerOnSignal(s);
                        using (var callsign_brush = new SolidBrush(on_tuner >= 0 ? TunerMarker.NameColorOf(on_tuner) : Color.Orange))
                            tmp.DrawString(s.callsign, signal_font, callsign_brush, text_position);
                        tmp.DrawString("\n" + s.frequency.ToString("#.000") + "\n " + (s.sr * 1000).ToString("#kS") + dbb_line, signal_font, Brushes.White, text_position);
                    }
                }
            }

            // the numbers of the receivers over the text, so they can always be read
            lock (list_lock)
            {
                for (int tuner = 0; tuner < _tuners; tuner++)
                {
                    if (rx_blocks[tuner, 0] > 0)
                    {
                        PointF centre = TunerNumberCentre(tuner, signals);
                        if (tuner < _marker_centres.Length)
                            _marker_centres[tuner] = centre;
                        TunerMarker.DrawNumber(tmp, tuner, centre, tuner == _marker_hover);
                    }
                }
            }

            DrawSetupLabel();
            UpdateDrawing();
        }

        // ---- Spectrum setups (#215) ------------------------------------------------------------------------------

        // #291: the bandplan bars and the label of the source are faint, so they do not weigh much when the spectrum is shown small;
        // they get their full strength while the mouse is over them
        private const float BandplanFaintAlpha = 0.45f;
        private const int LabelFaintAlpha = 120;
        private const int LabelOffsetX = 70;      // from the left edge of the bar of the beacon
        private int _marker_hover = -1;         // the receiver whose circle or area the mouse is over
        private readonly PointF[] _marker_centres = new PointF[8];
        private bool _bandplan_hover;
        private bool _label_hover;
        private Rectangle _label_rect = Rectangle.Empty;

        private void DrawBandplan()
        {
            using (var attributes = new System.Drawing.Imaging.ImageAttributes())
            {
                attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = _bandplan_hover ? 1f : BandplanFaintAlpha });
                tmp.DrawImage(bmp2, new Rectangle((int)Math.Round(RasterShiftPixels), height - bandplan_height, bmp2.Width, bmp2.Height),
                    0, 0, bmp2.Width, bmp2.Height, GraphicsUnit.Pixel, attributes);
            }
        }

        // the bar of the beacon in the bandplan (bitmap coordinates), Empty if there is none
        private Rectangle BeaconBar()
        {
            if (channels == null || indexedbandplan == null)
                return Rectangle.Empty;

            for (int i = 0; i < indexedbandplan.Count && i < channels.Length; i++)
            {
                if (string.Equals(indexedbandplan[i].Element("name")?.Value, "BEACON", StringComparison.OrdinalIgnoreCase))
                    return new Rectangle(channels[i].X + (int)Math.Round(RasterShiftPixels), channels[i].Y + height - bandplan_height, channels[i].Width, channels[i].Height);
            }
            return Rectangle.Empty;
        }

        // the active setup, always the same size, left above the bar of the beacon: "BATC (right click)"; the full strength while the
        // mouse is over it
        private void DrawSetupLabel()
        {
            string text = setup.Name + (on_fallback ? " - fallback" : "") + " (right click)";
            using (Font font = new Font("Segoe UI", 8.5f))
            using (var brush = new SolidBrush(Color.FromArgb(_label_hover ? 255 : LabelFaintAlpha, Color.Silver)))
            {
                SizeF size = tmp.MeasureString(text, font);
                Rectangle beacon = BeaconBar();
                float x = (beacon.IsEmpty ? 8 : Math.Max(2, beacon.X)) + LabelOffsetX;
                float y = (beacon.IsEmpty ? height - bandplan_height : beacon.Y) - size.Height - 1;
                _label_rect = Rectangle.Round(new RectangleF(x, y, size.Width, size.Height));
                tmp.DrawString(text, font, brush, new PointF(x, y));
            }
        }

        public SpectrumSetup CurrentSetup => setup;

        // Another setup (or other values of the same one). The feed is only replaced when the source differs; the signals and the
        // beacon of the old source are dropped.
        public void ApplySetup(SpectrumSetup new_setup, bool as_fallback = false)
        {
            if (new_setup == null)
                return;

            on_fallback = as_fallback;
            feed_down_since = DateTime.MinValue;

            bool same_source = setup.SameSourceAs(new_setup);
            setup = new_setup;
            SetRangeDb(spectrumSettings.RangeFor(setup.Mode));      // the range of the source that is shown (#241)
            if (sigs != null)
            {
                sigs.ExternalSource = setup.External;
                sigs.OverpowerExternal = setup.Overpower;
                sigs.AdiPluto = setup.Mode == SpectrumSetup.IioDevice;
                sigs.ReceiverSpectrum = setup.Mode == SpectrumSetup.Receiver;
            }
            if (same_source)
                return;

            var old_feed = web_socket;
            if (old_feed != null)
            {
                old_feed.callback = null;
                old_feed.ConnectionStatusChanged -= Web_socket_ConnectionStatusChanged;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { old_feed.Shutdown(); }
                    catch (Exception ex) { Log.Debug(ex, "BATC spectrum: closing the spectrum feed failed"); }
                });
            }

            sigs?.ResetSignals();
            connect_retry_count = 0;
            autotune_start = DateTime.MaxValue;

            web_socket = setup.CreateFeed();
            web_socket.callback += drawspectrum;
            web_socket.ConnectionStatusChanged += Web_socket_ConnectionStatusChanged;
            Log.Information("BATC spectrum: setup " + setup.Name);
            web_socket.start();
            draw_disconnect();
        }

        // right click on the label of the source: choose the setup
        private void ShowSetupMenu(int x, int y)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripLabel("Spectrum source"));
            menu.Items.Add(new ToolStripSeparator());

            string iio_text = "ADI Pluto (" + iio_uri_text() + ")" + (setup.Mode == SpectrumSetup.IioDevice && !web_socket.connected ? " - not running" : "");
            var items = new (int mode, string text)[]
            {
                (SpectrumSetup.Default, "Default (BATC)"),
                (SpectrumSetup.OtherBridge, "Other bridge (" + other_url_text() + ")"),
                (SpectrumSetup.IioDevice, iio_text),
                (SpectrumSetup.Receiver, "Receiver (WB SDR)" + (setup.Mode == SpectrumSetup.Receiver && !web_socket.connected ? " - not running" : ""))
            };
            foreach (var item in items)
            {
                int mode = item.mode;
                if ((mode == SpectrumSetup.IioDevice || mode == SpectrumSetup.OtherBridge) && SpectrumSetup.ReceiverAvailable)
                    continue;       // beside the WB SDR source its own spectrum is used: the ADI Pluto would read the same radio a second time, a bridge is not needed (#334)
                if (setup.Mode != mode && !spectrumSettings.IsSetupEnabled(mode))
                    continue;       // a source that is not used (#242), unless it is the one that is shown
                var entry = new ToolStripMenuItem(item.text) { Checked = setup.Mode == mode };
                entry.Click += (s, e) =>
                {
                    if (setup.Mode != mode)
                        ChooseSetup(mode);
                    else if (!web_socket.connected)
                        web_socket.start();     // the same setup that is not running: start it again
                };
                menu.Items.Add(entry);
            }

            menu.Closed += (s, e) => _spectrum.BeginInvoke(new MethodInvoker(menu.Dispose));
            menu.Show(_spectrum, new Point(x, y));
        }

        // The LNB LO (MHz) for the view of the ADI Pluto: the setting if there is one, else the Freq Offset of tuner 1 of the source
        // (the source tells it as the difference of its frequency with and without the offset), else 9360.
        private Func<double> lnb_lo_mhz_provider;

        private double ResolveLnbLoMhz()
        {
            if (spectrumSettings.spectrumLnbLoMhz > 0)
                return spectrumSettings.spectrumLnbLoMhz;
            try
            {
                double from_source = lnb_lo_mhz_provider != null ? lnb_lo_mhz_provider() : 0;
                if (from_source > 1000)
                    return from_source;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: the LNB LO of the source is not known");
            }
            return 9360;
        }

        private SpectrumSetup MakeSetup(int mode)
        {
            var made = spectrumSettings.BuildSetup(mode);
            made.LnbLoMHz = ResolveLnbLoMhz();
            return made;
        }

        // With the WB SDR source its own spectrum is the standard (#334): the ADI Pluto would fetch the samples from the same radio a
        // second time and disturb the reception, and a bridge is not needed. BATC stays a choice of the menu for the running session.
        private static int EffectiveSetup(int mode)
        {
            return SpectrumSetup.ReceiverAvailable ? SpectrumSetup.Receiver : mode;
        }

        private SpectrumSetup MakeFallback()
        {
            var made = spectrumSettings.BuildFallback();
            if (made != null && SpectrumSetup.ReceiverAvailable && (made.Mode == SpectrumSetup.IioDevice || made.Mode == SpectrumSetup.OtherBridge))
                made = spectrumSettings.BuildSetup(SpectrumSetup.Default);      // not the ADI Pluto or a bridge beside the WB SDR (#334)
            if (made != null)
                made.LnbLoMHz = ResolveLnbLoMhz();
            return made;
        }

        // a setup chosen in the menu, for the running session
        private void ChooseSetup(int mode)
        {
            if (mode == SpectrumSetup.OtherBridge && !BATCSpectrumSettings.UrlIsSet(spectrumSettings.spectrumUrl))
            {
                MessageBox.Show("Enter the URL of the other bridge in the BATC spectrum settings first.");
                return;
            }
            if (mode == SpectrumSetup.IioDevice && !BATCSpectrumSettings.IioUriIsSet(spectrumSettings.iioUri))
            {
                MessageBox.Show("Enter the address of the ADI Pluto (libiio address, e.g. ip:192.168.6.1) first, in the BATC spectrum settings.");
                return;
            }

            ApplySetup(MakeSetup(mode));
        }

        private string other_url_text()
        {
            return !BATCSpectrumSettings.UrlIsSet(spectrumSettings.spectrumUrl) ? "not set" : spectrumSettings.spectrumUrl;
        }

        private string iio_uri_text()
        {
            return !BATCSpectrumSettings.IioUriIsSet(spectrumSettings.iioUri) ? "not set" : spectrumSettings.iioUri;
        }

        private void UpdateDrawing()
        {
            try
            {
                _spectrum.Parent?.Invoke(new MethodInvoker(delegate () { _spectrum.Image = bmp; _spectrum.Update(); }));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: update failed");
            }

        }

        private void drawspectrum(UInt16[] fft_data)
        {
            tmp.Clear(Color.Black);     //clear canvas


            int spectrum_h = _spectrum.Height - bandplan_height;
            float spectrum_w = _spectrum.Width;
            float spectrum_wScale = spectrum_w / 922;

            int i = 1;
            int y = 0;


            PointF[] points = new PointF[fft_data.Length - 2];

            for (i = 1; i < fft_data.Length - 3; i++)     //ignore padding?
            {
                PointF point = new PointF(i * spectrum_wScale, YOf(fft_data[i] / 255.0));
                points[i] = point;
            }

            points[0] = new PointF(0, height);
            points[points.Length - 1] = new PointF(spectrum_w, height);

            // background like the panadapter of SmartSDR (FlexDefault.png): dark blue at the top, lighter blue towards the bottom,
            // with a faint grid
            using (var background = new LinearGradientBrush(new Point(0, 0), new Point(0, height), opentuner.MediaSources.Minitiouner.InstrumentLook.SpectrumTop, opentuner.MediaSources.Minitiouner.InstrumentLook.SpectrumBottom))
            using (var grid_pen = new Pen(Color.FromArgb(45, 190, 220, 240)))
            {
                tmp.FillRectangle(background, 0, 0, spectrum_w, height);

                // a vertical line at every MHz of the 9 MHz wide spectrum (start_freq ...), the frequency at the top
                using (var label_font = new Font("Segoe UI Semibold", 8))
                using (var label_format = new StringFormat { Alignment = StringAlignment.Center })
                {
                    for (int mhz = (int)Math.Ceiling(start_freq); mhz < start_freq + 9.0; mhz++)
                    {
                        float x = (float)((mhz - start_freq) / 9.0 * spectrum_w) + RasterShiftPixels;
                        tmp.DrawLine(grid_pen, x, 0, x, height);
                        tmp.DrawString(mhz.ToString(), label_font, Brushes.LightGray, new PointF(x, 1), label_format);
                    }
                }

                for (int row = 1; row < 8; row++)
                    tmp.DrawLine(grid_pen, 0, height * row / 8f, spectrum_w, height * row / 8f);
            }

            if (spectrumTunerHighlight > -1)
            {
                y = spectrumTunerHighlight * (spectrum_h / _tuners);
                tmp.FillRectangle(tuner1Brush, new RectangleF(0, y, spectrum_w, (spectrum_h/_tuners)));
            }

            //tmp.FillRectangle((spectrumTunerHighlight == 1 ? tuner1Brush : tuner2Brush), new RectangleF(0, (spectrumTunerHighlight == 1 ? 0 : spectrum_h / 2), spectrum_w, _tuners == 1 ? spectrum_h : spectrum_h / 2));

            //tmp.DrawPolygon(greenpen, points);
            // like SmartSDR: the area below the curve is a translucent grey, the envelope (the curve itself) a bright line
            using (var area_brush = new SolidBrush(opentuner.MediaSources.Minitiouner.InstrumentLook.SpectrumFill))
            using (var envelope_pen = new Pen(Color.FromArgb(240, 245, 248, 250), 1.2f))
            {
                tmp.FillPolygon(area_brush, points);
                tmp.DrawLines(envelope_pen, points.Skip(1).Take(points.Length - 2).ToArray());
            }

            DrawBandplan();

            y = 0;

            // the signal a receiver is tuned to: an area in the colour of the receiver (#218); its number follows after the text of the signals
            for (int tuner = 0; tuner < _tuners; tuner++)
            {
                if (rx_blocks[tuner, 0] > 0)
                    TunerMarker.DrawArea(tmp, tuner, TunerBlockArea(tuner), tuner == _marker_hover);
            }

            using (Font info_font = ScaledFont("Segoe UI Semibold", 15))
            using (StringFormat info_format = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                info_format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;

                // "SR:" (line 1) and "CH:" (line 2) start at the same place, behind the widest "Dn: ..." text; the labels
                // (Dn: SR: Up: CH:) are orange, the values white
                float tab_x = tmp.MeasureString(" Dn: 10499.25", info_font, int.MaxValue, info_format).Width + S(10);
                float line_height = info_font.GetHeight(tmp);
                string[] info_lines = (InfoText ?? "").Split(new[] { Environment.NewLine }, StringSplitOptions.None);

                // the block is centred over the beacon (not over the RX column at the left edge)
                float block_width = 0;
                foreach (string info_line in info_lines)
                {
                    string[] parts = info_line.Split('	');
                    float line_width = parts.Length > 1 ? tab_x + tmp.MeasureString(parts[1], info_font, int.MaxValue, info_format).Width
                                                         : tmp.MeasureString(parts[0], info_font, int.MaxValue, info_format).Width;
                    block_width = Math.Max(block_width, line_width);
                }
                Rectangle info_beacon = BeaconBar();
                float block_left = info_beacon.IsEmpty ? S(10) : info_beacon.X + info_beacon.Width / 2f - block_width / 2f;
                block_left = Math.Max(55, Math.Min(block_left, _spectrum.Width - block_width - 5));

                for (int line = 0; line < info_lines.Length; line++)
                {
                    string[] cells = info_lines[line].Split('\t');
                    for (int cell = 0; cell < cells.Length; cell++)
                    {
                        int colon = cells[cell].IndexOf(':');
                        string label = colon >= 0 ? cells[cell].Substring(0, colon + 1) : "";
                        string value = cells[cell].Substring(label.Length);
                        float x = block_left + (cell == 0 ? 0 : tab_x);
                        float label_y = S(22) + line * line_height;

                        tmp.DrawString(label, info_font, Brushes.Orange, new PointF(x, label_y), info_format);
                        tmp.DrawString(value, info_font, Brushes.White, new PointF(x + tmp.MeasureString(label, info_font, int.MaxValue, info_format).Width, label_y), info_format);
                    }
                }
            }

            //drawspectrum_signals(sigs.detect_signals(fft_data));
            sigs.detect_signals(fft_data);

            // draw over power, in the layout of the settings (classic = the whole signal red)
            // locked like every other signalsData access (detect_signals, updateCurrentSignal,
            // drawspectrum_signals) - this loop was the one unprotected spot and could race with
            // a concurrent mutation from the socket data thread ("Collection was modified").
            lock (list_lock)
            {
                // the level above which a signal overpowers, as a line across the signal
                int limit_y = (int)YOf(sigs.OverpowerLimit / 255.0);
                int layout = spectrumSettings.overPowerIndicatorLayout;

                foreach (var sig in sigs.signalsData)
                {
                    if (!sig.overpower)
                        continue;

                    float box_x = sig.fft_centre * spectrum_wScale - ((sig.fft_stop - sig.fft_start) * spectrum_wScale) / 2;
                    float box_w = (sig.fft_stop - sig.fft_start) * spectrum_wScale;
                    bool with_line = layout >= 1 && sigs.OverpowerLimit > 0;

                    if (with_line)
                        tmp.DrawLine(overpowerPen, sig.fft_start * spectrum_wScale - 15, limit_y, sig.fft_stop * spectrum_wScale + 15, limit_y);

                    switch (layout)
                    {
                        case 2:     // box from top to line
                            if (with_line)
                                tmp.FillRectangle(overpowerBrush, box_x, 1, box_w, limit_y - 1);
                            break;
                        case 3:     // box from line to bottom
                            if (with_line)
                                tmp.FillRectangle(overpowerBrush, box_x, limit_y, box_w, height - 4 - limit_y);
                            break;
                        case 4:     // line only
                            break;
                        default:    // classic, classic + line
                            tmp.FillRectangle(overpowerBrush, box_x, 1, box_w, height - 4);
                            break;
                    }
                }
            }

            for (i = 0; i < _tuners; i++)
            {
                y = i * (spectrum_h / _tuners);
                tmp.DrawLine(greyPen, 10, y, spectrum_w, y);
                // the label has the colour of the tuner while it is locked, grey while it is free
                var tuner_colors = opentuner.MediaSources.Minitiouner.InstrumentLook.TunerColors;
                Color label_color = TunerLocked(i) ? tuner_colors[i % tuner_colors.Length] : Color.Gray;
                using (var label_brush = new SolidBrush(label_color))
                using (var rx_font = new Font("Segoe UI Semibold", 10))
                    tmp.DrawString("RX " + (i+1).ToString(), rx_font, label_brush, new PointF(5, y));

                string mode_text = TuneModeText(i);
                if (mode_text.Length > 0)
                {
                    using (var mode_font = new Font("Segoe UI Semibold", 10))
                        tmp.DrawString(mode_text, mode_font, Brushes.White, new PointF(5, y + 14));
                }
            }

            drawspectrum_signals(sigs.signalsData);
        }

        private void spectrum_Click(object sender, EventArgs e)
        {

            float spectrum_w = _spectrum.Width;
            float spectrum_wScale = spectrum_w / 922;

            System.Windows.Forms.MouseEventArgs me = (System.Windows.Forms.MouseEventArgs)e;
            var pos = me.Location;


            int X = pos.X;
            int Y = pos.Y;

            if (me.Button == MouseButtons.Right)
            {
                // the label of the source: the spectrum setups (only here)
                if (_label_rect.Contains(pos))
                {
                    ShowSetupMenu(X, Y);
                    return;
                }

                // manual tuning: right click on a bandplan channel tunes to its frequency with the
                // symbol rate of the bar (A 1000, B 333, C 125 kS, from bandplan.xml). Works without
                // spectrum data, so it is also usable while the spectrum server is down.
                if (find_bandplan_channel(X, Y) >= 0)
                    tuneBandplanChannel(X, Y);
                else if (Y <= height - bandplan_height)
                {
                    // the label of a tuner row ("RX n", its mode) opens the menu of the tuning modes
                    int label_rx = TuneModeLabelRow(X, Y);
                    if (label_rx >= 0)
                        ShowTuneModeMenu(label_rx, X, Y);
                    else
                        rightClickSignalArea(X, Y);
                }
            }
            else if (me.Button == MouseButtons.Middle)
            {
                // tuning mode (Manual, AutoTune) of the tuner of the clicked row
                if (Y <= height - bandplan_height)
                    ShowTuneModeDialog(X, Y);
            }
            else
            {
                selectSignal(X, Y);

                if (Y <= height - bandplan_height)
                    OnTunerSelected?.Invoke(Math.Min(determine_rx(Y), Math.Min(_tuners, tuner_state.Length) - 1));
            }

        }


        // right click in the signal area (above the bandplan): the tuner of the clicked RX row is tuned to the signal
        // under the mouse, or to the frequency of the mouse position if there is none (narrow signals of 20 / 25 kS
        // are often not detected); the caller picks the symbol rate and opens the tab of the tuner
        private void rightClickSignalArea(int X, int Y)
        {
            float spectrum_wScale = _spectrum.Width / 922f;
            float bin = X / spectrum_wScale;
            int rx = Math.Min(determine_rx(Y), _tuners - 1);

            double freq_mhz = sigs.FrequencyAt(bin, 922);   // same as detect_signals
            uint signal_sr = 0;

            try
            {
                foreach (signal.Sig s in sigs.signals)
                {
                    if (bin > s.fft_start & bin < s.fft_stop)
                    {
                        freq_mhz = s.frequency;
                        signal_sr = Convert.ToUInt32(s.sr * 1000.0);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: right click failed");
            }

            uint freq = Convert.ToUInt32(freq_mhz * 1000.0);   // kHz
            debug("Spectrum right click - RX: " + rx + " Freq: " + freq + " SR: " + signal_sr);

            OnSpectrumRightClick?.Invoke(rx, freq, signal_sr);
        }

        // the lock state of the tuner of a video (rx = video number), from the status data of the source
        public void SetTunerLock(int rx, bool locked)
        {
            if (rx < 0 || rx >= _rx_locked.Length)
                return;

            _rx_locked[rx] = locked;
            _rx_locked_at[rx] = DateTime.Now;
        }

        // a lock that is not reported again (source stopped) does not count for long
        private bool TunerLocked(int rx)
        {
            return rx >= 0 && rx < _rx_locked.Length && _rx_locked[rx] && (DateTime.Now - _rx_locked_at[rx]).TotalSeconds < TunerLockSeconds;
        }

        // grey block of a tuner in the spectrum (frequency in kHz, symbol rate in kS), for a tuning done outside of it
        // width_factor: block width in symbol rates (1.35 = the roll-off of the signal, the right click; a source that follows the tuning uses 1.1)
        public void MarkTuner(int rx, uint freq_khz, uint sr_ks, double width_factor = 1.35)
        {
            if (rx < 0 || rx >= 4)
                return;

            // a frequency or width that does not fit the 9 MHz of the spectrum (a terrestrial band, an IF) cannot be drawn
            double block_position = ((freq_khz / 1000.0 - start_freq) / 9.0) * 922.0 + RasterShiftValues;
            double block_width = sr_ks / 1000.0 / 9.0 * 922.0 * width_factor;
            if (block_position < short.MinValue || block_position > short.MaxValue || block_width > short.MaxValue)
                return;

            rx_blocks[rx, 0] = Convert.ToInt16(block_position);
            rx_blocks[rx, 1] = Convert.ToInt16(block_width);

            SetTunerState(rx, freq_khz / 1000.0, sr_ks / 1000f);
        }

        // true if the frequency (kHz, incl. LNB offset) lies in the 9 MHz of the spectrum (QO-100), with half a MHz of margin on each side
        public bool IsInSpectrum(uint freq_khz)
        {
            double freq_mhz = freq_khz / 1000.0;
            return freq_mhz >= start_freq - 0.5 && freq_mhz <= start_freq + 9.5;
        }

        // A source that was tuned from outside (a Longmynd that already runs when OpenTuner starts, or one changed at the Longmynd)
        // reports its frequency and symbol rate: the block of the tuner follows it. A report that fits what OpenTuner tuned itself
        // (click, bandplan, right click, AutoTune: SetTunerState) changes nothing, so the block stays as the click made it and
        // does not turn wider or move by the carrier offset after every tuning.
        public void FollowTuner(int rx, uint freq_khz, uint sr_ks)
        {
            // Only a frequency inside the spectrum can be followed: a MiniTiouner reports the frequency of a terrestrial band or an IF,
            // which cannot be drawn. And a display must never throw into the status thread of a source (it ended the MiniTiouner polling).
            if (!IsInSpectrum(freq_khz))
                return;

            try
            {
                FollowTunerInRange(rx, freq_khz, sr_ks);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: following the tuner failed");
            }
        }

        private void FollowTunerInRange(int rx, uint freq_khz, uint sr_ks)
        {
            if (rx < 0 || rx >= tuner_state.Length || freq_khz == 0 || sr_ks == 0)
                return;

            TunerState state = tuner_state[rx];

            // After OpenTuner tuned, the source still reports the OLD tuning for a while (the Longmynd retunes, hunts, locks) and
            // then the new one with the measured symbol rate. Neither may move the block, so reports are ignored for this time.
            if ((DateTime.Now - state.changed).TotalSeconds < FollowIgnoreSeconds)
                return;
            double freq_mhz = freq_khz / 1000.0;
            double sr_mhz = sr_ks / 1000.0;

            if (state.frequency > 0 && state.sr > 0)
            {
                double freq_tolerance = Math.Max(0.05, state.sr * 0.6);
                bool freq_fits = Math.Abs(state.frequency - freq_mhz) <= freq_tolerance;
                bool sr_fits = sr_mhz >= state.sr * 0.8 && sr_mhz <= state.sr * 1.25;

                if (freq_fits && sr_fits)
                    return;
            }

            // Where the BATC spectrum shows the signal is not exactly where the Longmynd found it (the two have their own frequency
            // errors, easily 40 kHz). So the block is drawn on the signal the spectrum detected there, exactly like a click on it.
            if (_follow_first_call == DateTime.MinValue)
                _follow_first_call = DateTime.Now;

            List<signal.Sig> detected = null;
            try
            {
                detected = sigs.signals.ToList();
            }
            catch (Exception)
            {
                // the list changed while it was copied, the next report tries again
                return;
            }

            bool found = false;
            signal.Sig best = new signal.Sig();
            double best_distance = double.MaxValue;
            double detect_tolerance = Math.Max(0.08, sr_mhz * 0.4);   // MHz
            foreach (signal.Sig s in detected)
            {
                double distance = Math.Abs(s.frequency - freq_mhz);
                bool rate_fits = s.sr <= 0 || (s.sr >= sr_mhz * 0.6 && s.sr <= sr_mhz * 1.6);
                if (distance <= detect_tolerance && rate_fits && distance < best_distance)
                {
                    best = s;
                    best_distance = distance;
                    found = true;
                }
            }

            if (found)
            {
                rx_blocks[rx, 0] = Convert.ToInt16(best.fft_centre);
                rx_blocks[rx, 1] = Convert.ToInt16(best.fft_stop - best.fft_start);
                SetTunerState(rx, best.frequency, best.sr);
                return;
            }

            // no signal list yet (the spectrum connects a moment after the start): wait a few seconds for it before the block is
            // drawn by the formula, a block without a spectrum behind it would only stay as the formula made it
            if (detected.Count == 0 && (DateTime.Now - _follow_first_call).TotalSeconds < 8)
                return;

            // no signal found there (a station off the transponder, no spectrum): by the symbol rate, as wide as the signal itself (1.1)
            MarkTuner(rx, freq_khz, sr_ks, 1.1);
        }

        private DateTime _follow_first_call = DateTime.MinValue;

        private const double FollowIgnoreSeconds = 10;

        // quick tune functions - From https://github.com/m0dts/QO-100-WB-Live-Tune - Rob Swinbank

        private int determine_rx(int pos)
        {
            int rx = 0;
            int div = (_spectrum.Height - bandplan_height) / _tuners;
            rx = pos / div;

            return rx;
        }

        private void selectSignal(int X, int Y)
        {

            float spectrum_w = _spectrum.Width;
            float spectrum_wScale = spectrum_w / 922;
            int spectrum_h = _spectrum.Height - bandplan_height;

            int rx = determine_rx(Y);

            debug("Select Signal - RX: " + rx.ToString());

            try
            {
                foreach (signal.Sig s in sigs.signals)
                {
                    if ((X / spectrum_wScale) > s.fft_start & (X / spectrum_wScale) < s.fft_stop)
                    {

                        TuneToSignal(rx, s);

                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: update failed");
            }
        }

        int spectrumTunerHighlight = -1;

        public void spectrum_MouseMove(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            get_bandplan_TX_freq(e.X, e.Y);  // dh3cs

            _bandplan_hover = e.Y > height - bandplan_height;
            _label_hover = _label_rect.Contains(e.Location);
            _marker_hover = MarkerUnder(e.Location);

            spectrumTunerHighlight = determine_rx(e.Y);

        }

        // index of the bandplan channel under the mouse, -1 if there is none
        private int find_bandplan_channel(int x, int y)
        {
            // the bandplan is drawn at a fixed place in the bitmap (see drawspectrum), not at the bottom of the
            // PictureBox, which can be taller or smaller than the bitmap
            int bandplan_top = height - bandplan_height;

            if (channels == null || indexedbandplan == null || y <= bandplan_top)
                return -1;

            int n = 0;
            int found = -1;
            int bandplan_x = x - (int)Math.Round(RasterShiftPixels);   // the bandplan is drawn shifted by this
            foreach (Rectangle ch in channels)
            {
                if (bandplan_x >= ch.Location.X & bandplan_x <= ch.Location.X + ch.Width)
                {
                    if (y - bandplan_top >= ch.Location.Y - (ch.Height / 2) + 3 & y - bandplan_top <= ch.Location.Y + (ch.Height / 2) + 3)
                    {
                        found = n;
                    }
                }
                n++;
            }
            return found;
        }

        // "A1", "B3", ...: the row of a bandplan channel and its number in that row, counted by ascending frequency
        // (bandplan.xml has no channel numbers); same index as indexedbandplan
        private string[] bandplan_channel_labels;

        private void BuildChannelLabels()
        {
            bandplan_channel_labels = BandplanChannels.BuildLabels(indexedbandplan);
        }

        // returns TX-Freq in MHz from the rectangle in Bandplan and updates the info text, dh3cs
        private string get_bandplan_TX_freq(int x, int y)
        {
            string tx_freq_MHz = "";
            int n = find_bandplan_channel(x, y);

            if (n >= 0)
            {
                tx_freq_MHz = indexedbandplan[n].Element("s-freq").Value;
                // "SR:" and "CH:" start at the tab stop set where the text is drawn, so they are aligned
                InfoText = " Dn: " + indexedbandplan[n].Element("x-freq").Value + "\tSR: " + indexedbandplan[n].Element("name").Value + Environment.NewLine
                    + " Up: " + tx_freq_MHz + "\tCH: " + bandplan_channel_labels[n];
            }
            else if (InfoText != "")
            {
                InfoText = "";
            }
            return tx_freq_MHz;
        }

        // tune the bandplan channel under the mouse (frequency and symbol rate from bandplan.xml): directly with
        // one tuner, otherwise the tuner is chosen from a small menu that only lists the available ones
        private void tuneBandplanChannel(int x, int y)
        {
            int n = find_bandplan_channel(x, y);
            if (n < 0)
                return;

            if (_tuners <= 1)
            {
                tuneBandplanChannelRx(n, 0);
                return;
            }

            string name = indexedbandplan[n].Element("x-freq").Value + " MHz, " + indexedbandplan[n].Element("sr").Value + " kS";

            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripLabel(name));
            menu.Items.Add(new ToolStripSeparator());
            for (int rx = 0; rx < _tuners && rx < 4; rx++)
            {
                int selected_rx = rx;
                menu.Items.Add("Tune RX" + (rx + 1).ToString(), null, (s, e) => tuneBandplanChannelRx(n, selected_rx));
            }
            menu.Closed += (s, e) => _spectrum.BeginInvoke(new MethodInvoker(menu.Dispose)); // after the item click ran
            menu.Show(_spectrum, new Point(x, y));
        }

        private void tuneBandplanChannelRx(int n, int rx)
        {
            try
            {
                double freq_mhz = Convert.ToDouble(indexedbandplan[n].Element("x-freq").Value, CultureInfo.InvariantCulture);
                double sr_ks = Convert.ToDouble(indexedbandplan[n].Element("sr").Value, CultureInfo.InvariantCulture);

                uint freq = Convert.ToUInt32(freq_mhz * 1000.0);   // kHz
                uint sr = Convert.ToUInt32(sr_ks);                  // kS, same units as selectSignal

                debug("Bandplan tune - RX: " + rx.ToString() + " Freq: " + freq.ToString() + " SR: " + sr.ToString());

                // grey block for the selected channel
                MarkTuner(rx, freq, sr);

                OnSignalSelected?.Invoke(rx, freq, sr);
                OnTunerSelected?.Invoke(rx);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "BATC spectrum: bandplan tune failed");
            }
        }
    }
}
