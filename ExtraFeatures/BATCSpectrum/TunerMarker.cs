using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using opentuner.MediaSources.Minitiouner;

namespace opentuner
{
    // The mark of the signal a receiver is tuned to in the BATC spectrum (#218): an area in the colour of the receiver (the colour of
    // its "RX n" label at the left edge) over the bandwidth of the signal, in the row of the receiver, and the number of the
    // receiver in a framed circle in it. With two receivers on one signal both marks show, each in its own row.
    internal static class TunerMarker
    {
        // the colour of a receiver (0 = RX 1)
        public static Color ColorOf(int tuner)
        {
            var colors = InstrumentLook.TunerColors;
            return colors[((tuner % colors.Length) + colors.Length) % colors.Length];
        }

        // the colour for the name above the signal: the colour of the receiver, lighter so it can be read on the dark spectrum
        public static Color NameColorOf(int tuner)
        {
            Color c = ColorOf(tuner);
            const int toward_white = 40;      // percent
            return Color.FromArgb(c.R + (255 - c.R) * toward_white / 100, c.G + (255 - c.G) * toward_white / 100, c.B + (255 - c.B) * toward_white / 100);
        }

        // the area is the block of the receiver: the width of the signal, the height of the row of the receiver. Drawn before the text of
        // the signals; the number (DrawNumber) after it, so it is not covered by the text.
        public static void DrawArea(Graphics g, int tuner, RectangleF area, bool emphasised = true)
        {
            Color colour = ColorOf(tuner);
            area = Visible(area);
            // translucent, so the curve of the spectrum can be seen through it
            // faint, the full strength while the mouse is over the mark of the receiver (#291)
            using (var fill = new SolidBrush(Color.FromArgb(emphasised ? 100 : 60, colour)))
            using (var edge = new Pen(Color.FromArgb(emphasised ? 220 : 90, colour), 1f))
            {
                g.FillRectangle(fill, area);
                g.DrawRectangle(edge, area.X, area.Y, area.Width, Math.Max(1, area.Height - 1));
            }
        }

        // the size of the circle with the number of a receiver
        public const float BaseNumberDiameter = 20f;

        // 1 = full size; like the signal texts a low spectrum makes the circles smaller, down to 0.8 (#291)
        public static float Scale = 1f;

        public static float NumberDiameter => BaseNumberDiameter * Scale;

        // the number of the receiver in a framed circle around this point (the place is worked out by the spectrum: in the lower third
        // below the text of the signals, receivers on the same signal side by side)
        public static void DrawNumber(Graphics g, int tuner, PointF centre, bool emphasised = true)
        {
            Color colour = ColorOf(tuner);
            SmoothingMode old_smoothing = g.SmoothingMode;
            System.Drawing.Text.TextRenderingHint old_text = g.TextRenderingHint;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            try
            {
                var circle = new RectangleF(centre.X - NumberDiameter / 2f, centre.Y - NumberDiameter / 2f, NumberDiameter, NumberDiameter);
                using (var disc = new SolidBrush(Color.FromArgb(emphasised ? 255 : 170, colour)))
                using (var frame = new Pen(Color.White, 1.5f))
                using (var font = new Font("Segoe UI Semibold", 11f * Scale, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var digits = new GraphicsPath())
                {
                    g.FillEllipse(disc, circle);
                    if (emphasised)         // the light frame only while the mouse is over the mark (#291)
                        g.DrawEllipse(frame, circle);

                    // The digits as a path, moved so that the middle of their real outline lies in the middle of the circle. DrawString
                    // centres the line box of the font (ascent and descent, plus a padding at the sides), so the number sat off the middle.
                    digits.AddString((tuner + 1).ToString(), font.FontFamily, (int)font.Style, font.Size, PointF.Empty, StringFormat.GenericTypographic);
                    RectangleF outline = digits.GetBounds();
                    using (var move = new Matrix())
                    {
                        move.Translate(centre.X - (outline.X + outline.Width / 2f), centre.Y - (outline.Y + outline.Height / 2f));
                        digits.Transform(move);
                    }
                    using (var digit_brush = new SolidBrush(Color.FromArgb(emphasised ? 255 : 210, Color.White)))
                        g.FillPath(digit_brush, digits);
                }
            }
            finally
            {
                g.SmoothingMode = old_smoothing;
                g.TextRenderingHint = old_text;
            }
        }

        // a narrow signal (33 kS is a few pixels) stays visible
        private static RectangleF Visible(RectangleF area)
        {
            return area.Width < 3 ? new RectangleF(area.X + area.Width / 2 - 1.5f, area.Y, 3, area.Height) : area;
        }
    }
}
