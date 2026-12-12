// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 DH1RK
// Additional attribution term under section 7(b) of the GNU GPL v3: see ADDITIONAL-TERMS.md in this folder.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using opentuner.MediaSources.Minitiouner;

namespace opentuner.MediaSources.WbSdr
{
    // What the live window shows of the SDR (made by the status timer of the source).
    internal class WbSdrLiveInfo
    {
        public string Address = "", Capture = "", Range = "", State = "", Gain = "", Level = "", Lost = "";
        public Color StateColor = Color.Transparent, LevelColor = Color.Transparent;
        public int GainMin, GainMax;          // the manual range of the radio, 0/0 = not known
        public bool Automatic;                // the radio's AGC sets the gain
        public int ManualGain;                // the gain set by hand (also while the AGC is on)
        public bool[] MerValid = new bool[WbSdrSource.Tuners];      // the MER of each tuner while it is locked, in dB
        public double[] Mer = new double[WbSdrSource.Tuners];
    }

    // "WB SDR Live" (#325): the state of the SDR and its gain while the receiver runs. It is one window that stays open next to the
    // program, the Properties show only one line of it. The gain is changed live (checkbox for the AGC of the radio, slider by hand).
    internal class WbSdrLiveForm : Form
    {
        private readonly Func<int, bool> _setGain;      // gain in dB, -1 = automatic; false: the radio refused it
        private readonly Action _openSettings;

        private readonly Label _address = NewValue(), _capture = NewValue(), _range = NewValue(), _state = NewValue();
        private readonly Label _gain = NewValue(), _level = NewValue(), _lost = NewValue();
        private readonly CheckBox _automatic = new CheckBox();
        private readonly TrackBar _slider = new TrackBar();
        private readonly Label _sliderValue = new Label();
        private readonly Timer _apply = new Timer { Interval = 300 };
        private readonly TraceBar _merTrace = new TraceBar("MER (2 s average)", " dB");
        private readonly Label _merStats = NewValue();
        private readonly List<double> _merSamples = new List<double>();     // the last 2 s of the chosen tuner (status polls of 250 ms) for the trace
        private const int MerAverage = 8;       // 2 s: the MER of a single poll jumps too much to read
        private long _merCount;                 // the long term measurement since the last reset: all values of the chosen tuner while locked
        private double _merSum, _merMin, _merMax;
        private readonly ComboBox _merTuner = new ComboBox();

        private bool _changing;     // the window changes its own controls: no gain is sent
        private bool _synced;       // the controls were set from the state of the receiver once

        public WbSdrLiveForm(Func<int, bool> setGain, Action openSettings)
        {
            _setGain = setGain;
            _openSettings = openSettings;

            Text = "WB SDR Live";
            Font = new Font("Segoe UI Semibold", 10F);
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            AutoScaleMode = AutoScaleMode.Dpi;

            var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10) };

            AddRow(layout, "SDR Address", _address);
            AddRow(layout, "Capture", _capture);
            AddRow(layout, "Range", _range);
            AddRow(layout, "State", _state);
            AddRow(layout, "Radio Gain", _gain);
            AddRow(layout, "Input Level", _level);
            AddRow(layout, "Lost Samples", _lost);

            _automatic.Text = "Automatic gain (AGC of the radio)";
            _automatic.AutoSize = true;
            _automatic.CheckedChanged += automatic_CheckedChanged;
            AddRow(layout, "Gain", _automatic);

            _slider.Minimum = 0;
            _slider.Maximum = 73;
            _slider.TickFrequency = 10;
            _slider.LargeChange = 5;
            _slider.Width = 260;
            _slider.ValueChanged += slider_ValueChanged;
            _slider.MouseWheel += slider_MouseWheel;
            _sliderValue.AutoSize = true;
            _sliderValue.Anchor = AnchorStyles.Left;
            AddRow(layout, "", _slider);
            AddRow(layout, "", _sliderValue);

            // the MER of one signal (the beacon) over the last 30 seconds: with the gain changed it shows at once what that did
            _merTuner.DropDownStyle = ComboBoxStyle.DropDownList;
            _merTuner.Width = 120;
            for (int tuner = 1; tuner <= WbSdrSource.Tuners; tuner++)
                _merTuner.Items.Add("Tuner " + tuner);
            _merTuner.SelectedIndex = 0;
            _merTuner.SelectedIndexChanged += (sender, e) => ResetMer();
            var buttonReset = new Button { Text = "Reset", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            buttonReset.Click += (sender, e) => ResetMer();
            var merChoice = new Panel { Width = 260, Height = _merTuner.PreferredHeight + 6 };
            _merTuner.Location = new Point(0, 0);
            buttonReset.Location = new Point(merChoice.Width - buttonReset.PreferredSize.Width, 0);
            merChoice.Controls.Add(_merTuner);
            merChoice.Controls.Add(buttonReset);
            AddRow(layout, "MER of", merChoice);
            _merTrace.Width = 260;
            _merTrace.Height = _merTrace.PreferredHeight;
            AddRow(layout, "MER trace", _merTrace);
            AddRow(layout, "MER since reset", _merStats);

            var buttonSettings = new Button { Text = "Settings...", AutoSize = true, Anchor = AnchorStyles.Right };
            buttonSettings.Click += (sender, e) => _openSettings();
            layout.Controls.Add(buttonSettings);
            layout.SetColumnSpan(buttonSettings, 2);

            Controls.Add(layout);
            _apply.Tick += (sender, e) => { _apply.Stop(); ApplyGain(); };
            FormClosed += (sender, e) => _apply.Dispose();

            DarkTheme.ApplyDialog(this);
        }

        // like the values of the Properties: black text on the coloured field
        private static void Colour(Label label, Color color)
        {
            label.BackColor = color;
            if (color.A == 0 || color == Color.Transparent)
                label.ResetForeColor();
            else
                label.ForeColor = Color.Black;
        }

        private static Label NewValue()
        {
            return new Label { AutoSize = false, Width = 260, Height = 24, TextAlign = ContentAlignment.MiddleLeft, Anchor = AnchorStyles.Left };
        }

        private static void AddRow(TableLayoutPanel layout, string label, Control control)
        {
            var caption = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
            control.Anchor = AnchorStyles.Left;
            layout.Controls.Add(caption);
            layout.Controls.Add(control);
        }

        private void automatic_CheckedChanged(object sender, EventArgs e)
        {
            _slider.Enabled = !_automatic.Checked;
            if (!_changing)
                ApplyGain();
        }

        // the mouse wheel changes the gain by 1 dB per notch (the TrackBar would take 3 lines)
        private void slider_MouseWheel(object sender, MouseEventArgs e)
        {
            if (e is HandledMouseEventArgs handled)
                handled.Handled = true;
            if (!_slider.Enabled)
                return;
            int step = e.Delta > 0 ? 1 : -1;
            _slider.Value = Math.Max(_slider.Minimum, Math.Min(_slider.Maximum, _slider.Value + step));
        }

        private void slider_ValueChanged(object sender, EventArgs e)
        {
            _sliderValue.Text = _slider.Value + " dB";
            if (!_changing && !_automatic.Checked)
            {
                _apply.Stop();      // while the slider is moved the gain is sent a moment after the last change
                _apply.Start();
            }
        }

        private void ApplyGain()
        {
            int gain = _automatic.Checked ? -1 : _slider.Value;
            if (!_setGain(gain))
                MessageBox.Show(this, "The radio did not accept the gain.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // The top left corner of the window sits at the top right corner of the tuner properties (the anchor, in screen
        // coordinates), moved by what the user changed; the window stays on the screen.
        private Point _anchor;

        public void Place(Point anchor, int offsetX, int offsetY)
        {
            _anchor = anchor;
            var screen = Screen.FromPoint(anchor).WorkingArea;
            int x = Math.Max(screen.Left, Math.Min(anchor.X + offsetX, screen.Right - Width));
            int y = Math.Max(screen.Top, Math.Min(anchor.Y + offsetY, screen.Bottom - Height));
            Location = new Point(x, y);
        }

        public Point OffsetToAnchor { get { return new Point(Left - _anchor.X, Top - _anchor.Y); } }

        // starts the long term measurement again (the button, and when another tuner is chosen)
        private void ResetMer()
        {
            _merSamples.Clear();
            _merCount = 0;
            _merSum = 0;
            _merTrace.SetValue(false, 0);
            _merStats.Text = "-";
        }

        // the trace shows the average of the last 2 s, the line under it the average, minimum and maximum since the reset
        private void ShowMer(WbSdrLiveInfo info)
        {
            int tuner = Math.Max(0, _merTuner.SelectedIndex);
            if (!info.MerValid[tuner])
            {
                // no lock: the trace starts again, the long term values stay
                _merSamples.Clear();
                _merTrace.SetValue(false, 0);
                return;
            }

            double mer = info.Mer[tuner];
            _merSamples.Add(mer);
            if (_merSamples.Count > MerAverage)
                _merSamples.RemoveAt(0);

            if (_merCount == 0)
                _merMin = _merMax = mer;
            _merCount++;
            _merSum += mer;
            _merMin = Math.Min(_merMin, mer);
            _merMax = Math.Max(_merMax, mer);

            _merTrace.SetValue(true, _merSamples.Average());
            _merStats.Text = "avg " + (_merSum / _merCount).ToString("0.0") + "   min " + _merMin.ToString("0.0") + "   max " + _merMax.ToString("0.0") + " dB   (" + _merCount / 4 + " s)";
        }

        // called by the status timer of the source
        public void ShowStatus(WbSdrLiveInfo info)
        {
            _address.Text = info.Address;
            _capture.Text = info.Capture;
            _range.Text = info.Range;
            _state.Text = info.State;
            Colour(_state, info.StateColor);
            _gain.Text = info.Gain;
            _level.Text = info.Level;
            Colour(_level, info.LevelColor);
            _lost.Text = info.Lost;
            ShowMer(info);

            _changing = true;
            try
            {
                if (info.GainMax > info.GainMin && (_slider.Minimum != info.GainMin || _slider.Maximum != info.GainMax))
                {
                    _slider.Minimum = info.GainMin;
                    _slider.Maximum = info.GainMax;
                }
                if (!_synced)
                {
                    _synced = true;     // after that the window is the one that decides, the status does not move the controls
                    _automatic.Checked = info.Automatic;
                    _slider.Enabled = !info.Automatic;
                    _slider.Value = Math.Max(_slider.Minimum, Math.Min(_slider.Maximum, info.ManualGain));
                    _sliderValue.Text = _slider.Value + " dB";
                }
            }
            finally
            {
                _changing = false;
            }
        }
    }
}
