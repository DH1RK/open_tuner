using System;
using System.Collections.Generic;
using System.Text;

namespace opentuner
{
    // The text a station sends with its picture: title and text of the present event of the programme guide (#341).
    public sealed class GuideText
    {
        public readonly string Title;
        public readonly string Text;

        public GuideText(string title, string text)
        {
            Title = title;
            Text = text;
        }
    }

    // Reads the EIT present/following table (PID 0x12, table 0x4E, section 0 = now) out of the TS packets of one tuner.
    // A long text makes a section of several packets, so they are collected first. Fed by the parser thread only;
    // Current may be read from any thread.
    public sealed class EitReader
    {
        public const ushort PID = 0x0012;

        // a station repeats the present event every few seconds: without it for this long there is no text any more
        private const int TimeoutMs = 10000;

        private const int MaxSection = 4096;

        private readonly byte[] _section = new byte[MaxSection + 188];
        private int _length = -1;   // bytes collected of the current section, -1: waiting for a start

        private volatile GuideText _text;
        private long _seen_ms;
        private int _service_id = -1;   // the first service that sends a guide, a stream with several keeps to it

        public GuideText Current
        {
            get
            {
                GuideText text = _text;
                return text != null && Environment.TickCount64 - System.Threading.Interlocked.Read(ref _seen_ms) < TimeoutMs ? text : null;
            }
        }

        // another station on this tuner
        public void Reset()
        {
            _length = -1;
            _service_id = -1;
            _text = null;
        }

        public void AddPacket(byte[] packet)
        {
            if (packet.Length < 188 || (packet[1] & 0x80) != 0 || (packet[3] & 0x10) == 0)
                return;

            int pos = 4;
            if ((packet[3] & 0x20) != 0)
                pos += 1 + packet[4];
            if (pos >= 188)
                return;

            if ((packet[1] & 0x40) != 0)   // a section starts in this packet, behind the end of the one before
            {
                int start = pos + 1 + packet[pos];
                if (start > 188)
                {
                    _length = -1;
                    return;
                }

                Append(packet, pos + 1, start - pos - 1);
                _length = 0;

                while (start < 188 && packet[start] != 0xFF)
                {
                    int rest = 188 - start;
                    Append(packet, start, rest);
                    if (_length >= 0)
                        break;   // goes on in the next packet

                    start += 3 + (((packet[start + 1] & 0x0F) << 8) | packet[start + 2]);
                    _length = 0;
                }

                if (start >= 188 || packet[start] == 0xFF)
                    _length = -1;
            }
            else
            {
                Append(packet, pos, 188 - pos);
            }
        }

        // Adds bytes to the current section and reads it once it is complete (then _length is -1 again).
        private void Append(byte[] packet, int offset, int count)
        {
            if (_length < 0 || count <= 0)
                return;

            if (_length + count > _section.Length)
            {
                _length = -1;
                return;
            }

            Array.Copy(packet, offset, _section, _length, count);
            _length += count;

            if (_length < 3)
                return;

            int size = 3 + (((_section[1] & 0x0F) << 8) | _section[2]);
            if (_length >= size)
            {
                ReadSection(size);
                _length = -1;
            }
        }

        private void ReadSection(int size)
        {
            byte[] p = _section;

            // present/following of this stream, the current version, section 0 = present
            if (size < 18 || p[0] != 0x4E || (p[5] & 0x01) == 0 || p[6] != 0)
                return;
            if (TsPidFilter.Crc32(p, 0, size) != 0)
                return;

            int service_id = (p[3] << 8) | p[4];
            if (_service_id < 0)
                _service_id = service_id;
            if (service_id != _service_id)
                return;

            int end = size - 4;
            if (14 + 12 > end)   // no event
            {
                _text = null;
                return;
            }

            string title = "", short_text = "";
            var parts = new SortedDictionary<int, string>();

            int descriptors_end = Math.Min(14 + 12 + (((p[24] & 0x0F) << 8) | p[25]), end);

            for (int d = 26; d + 2 <= descriptors_end; d += 2 + p[d + 1])
            {
                int body = d + 2;
                int body_end = body + p[d + 1];
                if (body_end > descriptors_end)
                    break;

                if (p[d] == 0x4D && body + 5 <= body_end)   // short event: language, name, text
                {
                    int name_length = p[body + 3];
                    if (body + 5 + name_length > body_end)
                        continue;

                    title = Text(p, body + 4, name_length);
                    int text_length = p[body + 4 + name_length];
                    if (body + 5 + name_length + text_length <= body_end)
                        short_text = Text(p, body + 5 + name_length, text_length);
                }
                else if (p[d] == 0x4E && body + 6 <= body_end)   // extended event: number, language, items, text
                {
                    int text_at = body + 5 + p[body + 4];
                    if (text_at < body_end && text_at + 1 + p[text_at] <= body_end)
                        parts[p[body] >> 4] = Text(p, text_at + 1, p[text_at]);
                }
            }

            var extended = new StringBuilder();
            foreach (string part in parts.Values)
                extended.Append(part);

            string text = (extended.Length > 0 ? extended.ToString() : short_text).Trim();
            title = title.Trim();

            System.Threading.Interlocked.Exchange(ref _seen_ms, Environment.TickCount64);

            if (title.Length == 0 && text.Length == 0)
                _text = null;
            else if (_text == null || _text.Title != title || _text.Text != text)
                _text = new GuideText(title, text);
        }

        // DVB text (EN 300 468 annex A): a first byte below 0x20 selects the character set. UTF-8 and UTF-16 are decoded,
        // every other set as Latin-1. Line breaks: CR/LF as a control code or as a plain line feed.
        private static string Text(byte[] p, int offset, int length)
        {
            if (length <= 0)
                return "";

            Encoding encoding = Encoding.Latin1;
            int skip = 0;

            if (p[offset] < 0x20)
            {
                skip = p[offset] == 0x10 ? 3 : p[offset] == 0x1F ? 2 : 1;
                if (p[offset] == 0x15)
                    encoding = Encoding.UTF8;
                else if (p[offset] == 0x11)
                    encoding = Encoding.BigEndianUnicode;
            }

            if (length <= skip)
                return "";

            var result = new StringBuilder();
            foreach (char c in encoding.GetString(p, offset + skip, length - skip))
            {
                if (c == '\u008A' || c == '' || c == '\n')
                    result.Append('\n');
                else if (!char.IsControl(c) && !(c >= '' && c <= ''))   // emphasis on / off and the like
                    result.Append(c);
            }

            return result.ToString();
        }
    }
}
