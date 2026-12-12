using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Drawing;
using opentuner.MediaSources;
using System.Globalization;
using opentuner.ExtraFeatures.BATCSpectrum;

namespace opentuner.Utilities
{
    // The symbols of the info line that can be clicked
    public enum InfoLineItem { Mute, Udp, Record, Text }

    public class StreamInfoContainer : Label
    {
        // Left click on the mute symbol (toggles the audio) and on a lit U or R (switches the stream / recording off)
        public event Action<InfoLineItem> ItemClicked;

        // click areas: the audio symbol in the coordinates of the (possibly scaled) content, U and R in client coordinates
        private RectangleF _audio_rect = RectangleF.Empty;
        private RectangleF _udp_rect = RectangleF.Empty;
        private RectangleF _rec_rect = RectangleF.Empty;
        private RectangleF _text_rect = RectangleF.Empty;
        private TeleState _tele = TeleState.None;
        private float _hit_scale = 1f;
        private float _hit_offset_y = 0f;

        OTSourceData last_info_data = null;
        private Font font = new Font("Segoe UI Semibold", 12, FontStyle.Bold);
        private readonly ToolTip _toolTip = new ToolTip { ShowAlways = true };
        private string _toolTipText = "";

        // the tuner selected by a click on its video: frame of the info line in the colour of the tuner instead of white
        private Color _highlight_color = Color.Empty;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Color HighlightColor
        {
            get { return _highlight_color; }
            set
            {
                if (_highlight_color == value)
                    return;

                _highlight_color = value;
                Invalidate();
            }
        }

        // "TELE" at the right end (#341): grey = the station sends no text, orange = it does, blue = the text is shown
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public TeleState Tele
        {
            get { return _tele; }
            set
            {
                if (_tele == value)
                    return;

                _tele = value;
                Invalidate();
            }
        }

        // new data of the tuner, after the line took it over (UI thread)
        public event Action<OTSourceData> DataUpdated;

        public StreamInfoContainer(bool show) 
        {
            BackColor = Color.Black;
            Dock = DockStyle.Top;
            DoubleBuffered = true;   // the line is repainted several times a second: no flicker

            //Height = 30;
            Visible = show;
        }

        public void UpdateInfo(OTSourceData info_data)
        {
            last_info_data = info_data;
            UpdateToolTip();
            Invalidate();
            DataUpdated?.Invoke(info_data);
        }

        // Below this scale the text is clipped at the window edge instead of shrinking further.
        private const float MinScale = 0.6f;

        protected override void OnPaint(PaintEventArgs pe)
        {
            base.OnPaint(pe);

            ForeColor = Color.Black;

            Graphics g = pe.Graphics;

            SizeF temp_text_size = g.MeasureString("Temp", font);
            int wanted_height = (int)temp_text_size.Height + 10;
            if (Height != wanted_height)   // changing Height inside OnPaint re-triggers layout: only when needed
                Height = wanted_height;

            g.FillRectangle(Brushes.Black, 0, 0, Width, Height);
            if (_highlight_color.IsEmpty)
            {
                g.DrawRectangle(Pens.White, 0, 0, Width - 1, Height - 1);
            }
            else
            {
                // twice as thick as the normal frame so that it is seen at a glance
                using (Pen highlight_pen = new Pen(_highlight_color, 2))
                {
                    g.DrawRectangle(highlight_pen, 1, 1, Width - 3, Height - 3);
                }
            }

            _audio_rect = _udp_rect = _rec_rect = _text_rect = RectangleF.Empty;

            if (last_info_data == null)
                return;

            // In a narrow window the right end (icons, U/R, TS error flags) used to be cut off:
            // measure first and shrink the whole line to fit, down to MinScale.
            // The "R" (recording) and the "U" (UDP stream) sit at the right edge and are not shrunk: the line gets the room it needs.
            float udp_width = last_info_data.streaming ? g.MeasureString("U", font).Width + 4 : 0;
            float rec_width = last_info_data.recording ? g.MeasureString("R", font).Width + 4 : 0;
            float man_width = last_info_data.fec_manual ? g.MeasureString("M", font).Width + 4 : 0;
            float pid_width = last_info_data.pid_manual ? g.MeasureString("P", font).Width + 4 : 0;
            float tele_width = g.MeasureString("TELE", font).Width + 4;
            float needed = DrawContent(g, false);
            float available = Width - 4 - udp_width - rec_width - man_width - pid_width - tele_width;
            float scale = 1f;
            if (needed > available && needed > 0)
                scale = Math.Max(MinScale, available / needed);

            _hit_scale = scale;
            _hit_offset_y = scale < 1f ? Height * (1f - scale) / 2f : 0f;

            if (scale < 1f)
            {
                g.TranslateTransform(0, Height * (1f - scale) / 2f);   // keep it vertically centred
                g.ScaleTransform(scale, scale);
            }

            DrawContent(g, true);

            g.ResetTransform();

            // TELE has the right end, the other letters stand left of it
            Brush tele_brush = _tele == TeleState.Shown ? Brushes.DeepSkyBlue : _tele == TeleState.Available ? Brushes.Orange : Brushes.DimGray;
            g.DrawString("TELE", font, tele_brush, new PointF(Width - tele_width - 2, 5));
            _text_rect = new RectangleF(Width - tele_width - 2, 0, tele_width + 2, Height);
            float right = Width - tele_width;

            if (last_info_data.streaming)
            {
                // orange: a temporary UDP stream (U key), green: a steady one (Shift+U, or switched on in the Main Settings)
                using (Brush udp_brush = new SolidBrush(last_info_data.streaming_steady ? CommonFunctions.UdpSteadyColor : CommonFunctions.UdpActiveColor))
                    g.DrawString("U", font, udp_brush, new PointF(right - udp_width - 2, 5));
                _udp_rect = new RectangleF(right - udp_width - 2, 0, udp_width + 2, Height);
            }
            if (last_info_data.recording)
            {
                using (Brush rec_brush = new SolidBrush(CommonFunctions.RecordActiveColor))
                    g.DrawString("R", font, rec_brush, new PointF(right - udp_width - rec_width - 2, 5));
                _rec_rect = new RectangleF(right - udp_width - rec_width - 2, 0, rec_width, Height);
            }
            if (last_info_data.fec_manual)
            {
                // red: the tuner receives only the chosen MODCOD, not every stream
                using (Brush man_brush = new SolidBrush(CommonFunctions.ManualFecColor))
                    g.DrawString("M", font, man_brush, new PointF(right - udp_width - rec_width - man_width - 2, 5));
            }
            if (last_info_data.pid_manual)
            {
                // red: only the typed in PIDs reach the media player, not every stream
                using (Brush pid_brush = new SolidBrush(CommonFunctions.ManualPidColor))
                    g.DrawString("P", font, pid_brush, new PointF(right - udp_width - rec_width - man_width - pid_width - 2, 5));
            }
        }

        private InfoLineItem? ItemAt(Point location)
        {
            if (_text_rect.Contains(location))
                return InfoLineItem.Text;
            if (_udp_rect.Contains(location))
                return InfoLineItem.Udp;
            if (_rec_rect.Contains(location))
                return InfoLineItem.Record;

            // the content may have been shrunk to fit: back to its coordinates
            var content = new PointF(location.X / _hit_scale, (location.Y - _hit_offset_y) / _hit_scale);
            if (_audio_rect.Contains(content))
                return InfoLineItem.Mute;

            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = ItemAt(e.Location).HasValue ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);

            if (e.Button != MouseButtons.Left)
                return;

            InfoLineItem? item = ItemAt(e.Location);
            if (item.HasValue)
                ItemClicked?.Invoke(item.Value);
        }

        // The recording was switched on or off (button, menu, Shift+R key): show it at once, not with the next data update.
        public void SetRecording(bool recording)
        {
            if (last_info_data == null || last_info_data.recording == recording)
                return;

            last_info_data.recording = recording;
            Invalidate();
        }

        // The audio of the stream was muted or switched on (menu, M key): the loudspeaker symbol at once, not with the next data update.
        public void SetVolume(int volume)
        {
            if (last_info_data == null || last_info_data.volume == volume)
                return;

            last_info_data.volume = volume;
            Invalidate();
        }

        // The audio balance changed (keys L / C / R, slider): the L or R behind the loudspeaker at once.
        public void SetBalance(int balance)
        {
            if (last_info_data == null || last_info_data.balance == balance)
                return;

            last_info_data.balance = balance;
            Invalidate();
        }

        // The UDP stream was switched on or off (button, menu, U key): show it at once, not with the next data update.
        // steady: the stream is a steady one (Shift+U, Main Settings), the U is green instead of orange
        public void SetStreaming(bool streaming, bool steady)
        {
            if (last_info_data == null || (last_info_data.streaming == streaming && last_info_data.streaming_steady == steady))
                return;

            last_info_data.streaming = streaming;
            last_info_data.streaming_steady = steady;
            Invalidate();
        }

        // Draws the info line (or, with draw = false, only measures it) and returns its width.
        private float DrawContent(Graphics g, bool draw)
        {
            string info = "";

            // service_name is still null right after the start, before the first value arrived (#163)
            string locked_info = (string.IsNullOrEmpty(last_info_data.service_name) ? "Lock" : last_info_data.service_name) +" - " + " D" + last_info_data.db_margin.ToString("F1");

            if (last_info_data.demod_locked)
            {
                info = "MER: " + last_info_data.mer.ToString("F1") + " dB";
            }
            // the channel of the bandplan (the "CH:" of the spectrum) in front of the frequency
            string channel = BandplanChannels.Find(last_info_data.frequency, last_info_data.symbol_rate);
            if (channel.Length > 0)
            {
                info = info + " - " + channel;
            }
            info = info + " - " + last_info_data.frequency.ToString("N0", CultureInfo.CurrentCulture);
            // the codec has its own colour for AV1: green = the PMT labels it correctly, orange = no AV01 descriptor (#306)
            string codec = MediaStatus.CodecDisplayName(last_info_data.video_codec);
            string info_after_codec = "";
            Color codec_color = codec == "AV1" ? MediaStatus.VideoCodecColor(last_info_data.video_codec_label) : Color.Empty;
            string info_before_codec = info;
            if (codec.Length > 0)
            {
                info_before_codec = info + " - ";
                info = info + " - " + codec;
            }
            info_after_codec = " - " + last_info_data.symbol_rate.ToString();
            // "AV1/Opus" (#312): the audio codec behind the video codec, without the colour of the video codec
            if (!string.IsNullOrEmpty(last_info_data.audio_codec))
                info_after_codec = (codec.Length > 0 ? "/" : " - ") + last_info_data.audio_codec + info_after_codec;
            if (last_info_data.demod_locked && !string.IsNullOrEmpty(last_info_data.modcode))
            {
                info_after_codec = info_after_codec + " - " + last_info_data.modcode;
            }
            info = info + info_after_codec;

            float x_pos = 2;
            int y_pos = 5;

            if (last_info_data.demod_locked)
            {
                if (draw) g.DrawString(locked_info, font, Brushes.LimeGreen, new PointF(x_pos, y_pos));
                x_pos += g.MeasureString(locked_info, font).Width;
            }
            else
            {
                if (draw) g.DrawString("No Lock", font, Brushes.PaleVioletRed, new PointF(x_pos, y_pos));
                x_pos += g.MeasureString("No Lock", font).Width;
            }

            if (codec_color.IsEmpty || codec.Length == 0)
            {
                if (draw) g.DrawString(info, font, Brushes.AntiqueWhite, new PointF(x_pos, y_pos));
                x_pos += g.MeasureString(info, font).Width;
            }
            else
            {
                // three pieces, so that only the codec has the colour (spaces at the ends count, they are part of the line)
                using (StringFormat format = (StringFormat)StringFormat.GenericDefault.Clone())
                {
                    format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                    using (Brush codec_brush = new SolidBrush(codec_color))
                    {
                        string[] pieces = { info_before_codec, codec, info_after_codec };
                        Brush[] brushes = { Brushes.AntiqueWhite, codec_brush, Brushes.AntiqueWhite };
                        for (int i = 0; i < pieces.Length; i++)
                        {
                            if (draw) g.DrawString(pieces[i], font, brushes[i], new PointF(x_pos, y_pos), format);
                            x_pos += g.MeasureString(pieces[i], font, int.MaxValue, format).Width;
                        }
                    }
                }
            }

            using (Font emojiFont = new Font("Segoe UI Emoji", 12, FontStyle.Bold))
            {
                string audio_icon_mute = "\U0001F507";
                string audio_icon_high = "\uD83D\uDD0A";

                if (draw)
                {
                    if (last_info_data.volume > 0)
                        g.DrawString(audio_icon_high, emojiFont, Brushes.LimeGreen, new PointF(x_pos - 5, 2));
                    else
                        g.DrawString(audio_icon_mute, emojiFont, Brushes.IndianRed, new PointF(x_pos - 5, 2));
                }

                if (draw) _audio_rect = new RectangleF(x_pos - 5, 0, g.MeasureString(audio_icon_mute, emojiFont).Width + 5, Height);
                x_pos += g.MeasureString(audio_icon_mute, emojiFont).Width;
            }

            // audio balance (#257): L or R behind the loudspeaker while the stream is not in the centre
            if (last_info_data.balance != 0)
            {
                string side = last_info_data.balance < 0 ? "L" : "R";
                if (draw) g.DrawString(side, font, last_info_data.volume > 0 ? Brushes.LimeGreen : Brushes.IndianRed, new PointF(x_pos - 3, y_pos));
                x_pos += g.MeasureString(side + " ", font).Width;
            }

            // TS health flags (issue #19): only shown while errors occurred in the last few seconds
            x_pos = DrawFlag(g, draw, "CC", last_info_data.ts_cc_errors, true, Brushes.PaleVioletRed, x_pos, y_pos);
            x_pos = DrawFlag(g, draw, "TEI", last_info_data.ts_tei_errors, true, Brushes.Orange, x_pos, y_pos);
            x_pos = DrawFlag(g, draw, "SYNC", last_info_data.ts_sync_losses, true, Brushes.Orange, x_pos, y_pos);
            x_pos = DrawFlag(g, draw, "BUF", last_info_data.ts_buffer_overflows, true, Brushes.Orange, x_pos, y_pos);
            x_pos = DrawFlag(g, draw, "ENC", last_info_data.ts_scrambled, false, Brushes.Gold, x_pos, y_pos);   // no count: the number of packets says nothing

            return x_pos;
        }

        private float DrawFlag(Graphics g, bool draw, string name, uint count, bool showCount, Brush brush, float x_pos, int y_pos)
        {
            if (count == 0)
                return x_pos;

            string text = showCount ? name + " " + count.ToString() : name;
            if (draw) g.DrawString(text, font, brush, new PointF(x_pos, y_pos));
            return x_pos + g.MeasureString(text + " ", font).Width;
        }

        private void UpdateToolTip()
        {
            string text = "";

            if (last_info_data != null &&
                (last_info_data.ts_cc_errors > 0 || last_info_data.ts_tei_errors > 0 || last_info_data.ts_sync_losses > 0 ||
                 last_info_data.ts_buffer_overflows > 0 || last_info_data.ts_scrambled > 0))
            {
                text = "TS problems in the last " + TSHealth.WindowSeconds + " s:\n" +
                       "CC = continuity errors (TS packets lost)\n" +
                       "TEI = packets flagged uncorrectable by the demodulator\n" +
                       "SYNC = lost TS sync, bytes skipped\n" +
                       "BUF = a queue overflowed, bytes dropped (player/recorder/UDP too slow)\n" +
                       "ENC = scrambled (encrypted) packets";
            }

            // only touch the ToolTip when the text changed - this runs several times a second
            if (text != _toolTipText)
            {
                _toolTipText = text;
                _toolTip.SetToolTip(this, text);
            }
        }
    }
}
