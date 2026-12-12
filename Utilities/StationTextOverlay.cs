using System;
using System.Drawing;
using System.Windows.Forms;
using opentuner.MediaSources;

namespace opentuner.Utilities
{
    // the field "TELE" in the info line: no text, there is one, it is shown
    public enum TeleState { None, Available, Shown }

    // The text a station sends with its picture (#341), shown over the lower part of its video in the size of the settings:
    // as high as the text needs, at most the whole video. Only when the user asks for it (field "TELE" in the info line, key T, menu of the video).
    // It is a sibling of the video control and lies in front of it.
    public sealed class StationTextOverlay : Control
    {
        private const int Margin_ = 6;

        private readonly Control _video;
        private readonly MainSettings _settings;
        private readonly Timer _hide_timer = new Timer();
        private string _shown_at_once;   // the text that already appeared on its own, so it does not come back

        // the text was hidden again after its time
        public event Action StateChanged;
        private GuideText _text;
        private string _service;
        private bool _wanted;

        public StationTextOverlay(Control video, MainSettings settings)
        {
            _video = video;
            _settings = settings;
            _hide_timer.Tick += (s, e) =>
            {
                Wanted = false;
                StateChanged?.Invoke();
            };
            Disposed += (s, e) => _hide_timer.Dispose();
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = Color.Black;
            Visible = false;

            _video.SizeChanged += (s, e) => Place();
            _video.LocationChanged += (s, e) => Place();
            // full screen, large view, own window: the views move the video, the text goes with it
            _video.ParentChanged += (s, e) => Attach();
            Attach();
        }

        private void Attach()
        {
            Parent = _video.Parent;
            Place();
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Wanted
        {
            get { return _wanted; }
            set
            {
                _hide_timer.Stop();   // switched by the user: it stays as it is
                _wanted = value;
                Place();
            }
        }

        public bool HasText { get { return _text != null; } }

        public TeleState State { get { return _text == null ? TeleState.None : _wanted ? TeleState.Shown : TeleState.Available; } }

        // the data of the tuner, several times a second (UI thread)
        public void UpdateData(OTSourceData data)
        {
            // another station: its text is not shown before the user asks again
            if (!string.IsNullOrEmpty(data.service_name) && data.service_name != _service)
            {
                if (_service != null)
                {
                    _hide_timer.Stop();
                    _wanted = false;
                    _shown_at_once = null;
                }
                _service = data.service_name;
            }

            if (!ReferenceEquals(data.guide, _text))
            {
                _text = data.guide;

                // a new text appears on its own if the user wants that, for the time set
                string key = _text == null ? null : _text.Title + "\n" + _text.Text;
                if (key != null && _settings.station_text_auto && key != _shown_at_once)
                {
                    _shown_at_once = key;
                    _hide_timer.Stop();
                    _wanted = true;
                    if (_settings.station_text_seconds > 0)
                    {
                        _hide_timer.Interval = Math.Min(_settings.station_text_seconds, 3600) * 1000;
                        _hide_timer.Start();
                    }
                }

                Place();
                Invalidate();
            }
        }

        // as high as the text needs, at most the whole video, at its lower edge
        private void Place()
        {
            bool show = _wanted && _text != null && _video.Width > 4 * Margin_ && _video.Height > 0;

            if (show)
            {
                using (Graphics g = CreateGraphics())
                using (Font font = TextFont())
                {
                    int height = Measure(g, font, _video.Width, _text.Title) + Measure(g, font, _video.Width, _text.Text) + 2 * Margin_;
                    height = Math.Min(height, _video.Height);
                    Bounds = new Rectangle(_video.Left, _video.Bottom - height, _video.Width, height);
                }
            }

            if (Visible != show)
                Visible = show;
            if (show)
            {
                BringToFront();
                Invalidate();
            }
        }

        // the size of the settings, never smaller to make a long text fit (what does not fit is cut off)
        private Font TextFont()
        {
            return new Font("Segoe UI Semibold", Math.Max(8, Math.Min(24, _settings.station_text_font)));
        }

        private static int Measure(Graphics g, Font font, int width, string text)
        {
            return string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(g.MeasureString(text, font, width - 2 * Margin_).Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            if (_text == null)
                return;

            using (Font font = TextFont())
            using (StringFormat format = new StringFormat() { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit })
            {
                float y = Margin_;
                int title_height = Measure(e.Graphics, font, Width, _text.Title);

                e.Graphics.DrawString(_text.Title, font, Brushes.Gold, new RectangleF(Margin_, y, Width - 2 * Margin_, title_height), format);
                y += title_height;

                float rest = Height - y - Margin_;
                if (rest > 0)
                    e.Graphics.DrawString(_text.Text, font, Brushes.White, new RectangleF(Margin_, y, Width - 2 * Margin_, rest), format);
            }
        }
    }
}
