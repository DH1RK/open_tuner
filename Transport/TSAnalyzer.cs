using Serilog;
using System;

namespace opentuner
{
    // What the "TS Info" tab shows (issue #61): the TS packets of the last seconds sorted into Video, Audio, Null and
    // Overhead (everything else: PAT, SDT, PMT, PCR, other PIDs), as a per-second history for the bit rate chart and as
    // sums over the last StatWindowSeconds seconds for the pie chart and the statistics (a sliding window, so they move).
    public struct TSAnalysis
    {
        // packets per second of the last HistorySeconds seconds, oldest first, the newest entry is the last COMPLETE second
        public uint[] PacketsPerSecond;

        // packets in the window, by category
        public long Video, Audio, Null, Overhead;

        public long Total => Video + Audio + Null + Overhead;

        // complete seconds the window covers (less than StatWindowSeconds right after a start or a reset)
        public int Seconds;

        // the PIDs seen in the window, most packets first (issue #63)
        public TSPidInfo[] Pids;

        // picture size from the AV1 sequence header (issue #305), 0 = no AV1 or none seen yet
        public int Av1Width, Av1Height;

        // how the PMT labels an AV1 video (issue #306): 0 = no AV1, 1 = private data with the "AV01" registration descriptor
        // (as it should be), 2 = AV1 without that descriptor (private data without any descriptor, the picture data is AV1)
        public int Av1Label;

        // sample rate in the ADTS header of the AAC audio (#312), 0 = no AAC seen. HE-AAC (AAC+) puts half the rate there,
        // the decoder delivers the full one.
        public int AacRate;
    }

    // One PID of the TS Info table: packets in the window and what the PAT / PMT say about it.
    public struct TSPidInfo
    {
        public int Pid;
        public long Packets;
        public bool IsPmt;       // a PID the PAT names as the PMT of a program
        public int StreamType;   // stream_type from the PMT (TSAnalyzer.StreamTypeAv1 for AV1), -1 = not in a PMT (yet)
        public bool IsPcr;       // the PID a PMT names as the carrier of the PCR
        public string Info;      // decoded content of the table or stream ("" = nothing known), for the hover text
        public byte Category;    // 0 = overhead, 1 = video, 2 = audio, 3 = null packets (as in the Payload Diagram)
    }

    // Counts TS packets by category. AddPacket() is called by one thread only (TSParserThread), Get() and the resets by
    // the UI thread, hence the lock around the published data. The packets of the running second are collected without
    // a lock and published when the second is over.
    public class TSAnalyzer
    {
        public const int HistorySeconds = 120;
        public const int StatWindowSeconds = 10;

        private const byte Other = 0, Video = 1, Audio = 2;

        // classification of the PIDs, written and read by the parser thread only
        private readonly byte[] _pid_class = new byte[TSParserThread.MAX_PID];
        private readonly bool[] _pmt_pid = new bool[TSParserThread.MAX_PID];

        // running second (parser thread only)
        private long _current_second = -1;
        private uint _cur_video, _cur_audio, _cur_null, _cur_overhead;

        // published data
        private readonly object _lock = new object();
        private readonly uint[] _history = new uint[HistorySeconds];       // packets of that second
        private readonly long[] _history_second = new long[HistorySeconds];
        private readonly uint[] _video_history = new uint[HistorySeconds];
        private readonly uint[] _audio_history = new uint[HistorySeconds];
        private readonly uint[] _null_history = new uint[HistorySeconds];
        private readonly uint[] _overhead_history = new uint[HistorySeconds];
        private long _stats_since = 0;   // seconds before this one don't count for the statistics (reset)
        private volatile bool _forget_requested = false;

        // packets per PID of the last seconds, a ring with one array per second (only the window is needed)
        private const int PidRing = StatWindowSeconds + 2;
        private readonly uint[][] _pid_history = CreatePidHistory();
        private readonly long[] _pid_history_second = new long[PidRing];
        private readonly uint[] _cur_pid_count = new uint[TSParserThread.MAX_PID];   // running second (parser thread only)
        private readonly System.Collections.Generic.List<int> _cur_pids = new System.Collections.Generic.List<int>();
        // what the PAT / PMT said, published (written by the parser thread under the lock)
        private readonly bool[] _pub_pmt = new bool[TSParserThread.MAX_PID];
        private readonly short[] _pub_stream_type = CreateStreamTypes();
        private readonly bool[] _pub_pcr = new bool[TSParserThread.MAX_PID];
        private readonly byte[] _pub_class = new byte[TSParserThread.MAX_PID];
        private readonly string[] _pub_info = new string[TSParserThread.MAX_PID];
        private string _eit_now = "", _eit_next = "";   // parser thread only
        private int _av1_width, _av1_height;            // published under the lock
        private int _pub_av1_label;                     // TSAnalysis.Av1Label, published under the lock
        private readonly bool[] _av1_candidate = new bool[TSParserThread.MAX_PID];   // private data without a descriptor, may be AV1 (parser thread only)
        private readonly bool[] _av1_unlabeled = new bool[TSParserThread.MAX_PID];   // ... and the first PES proved it (parser thread only)
        private long _av1_seen_ms;
        private int _aac_rate;                          // TSAnalysis.AacRate, published under the lock

        private static uint[][] CreatePidHistory()
        {
            var ring = new uint[PidRing][];
            for (int i = 0; i < PidRing; i++)
                ring[i] = new uint[TSParserThread.MAX_PID];
            return ring;
        }

        private static short[] CreateStreamTypes()
        {
            var types = new short[TSParserThread.MAX_PID];
            Array.Fill(types, (short)-1);
            return types;
        }

        // stream_type the PMT gave for a PID, -1 = not known (yet); only for the parser thread (TsStartDiag)
        public int StreamTypeOf(uint pid)
        {
            return pid < TSParserThread.MAX_PID ? _pub_stream_type[pid] : -1;
        }

        // the name in the log lines (the tuner), set by the owner
        public string LogName = "TS";

        // what the last PMT said (program, PCR PID, PIDs with their stream types), to log a change (#284)
        private string _last_pmt_signature = "";
        private long _last_pmt_ms;

        public TSAnalyzer()
        {
            Array.Fill(_history_second, -1L);
            Array.Fill(_pid_history_second, -1L);
        }

        // Forget which PID is video / audio (new service); the PAT and PMT repeat within a few hundred ms.
        public void ForgetServices()
        {
            _forget_requested = true;
        }

        // Starts the pie chart and the statistics from zero (the running second is left out, it is partly from before).
        public void ResetStats()
        {
            lock (_lock)
                _stats_since = Environment.TickCount64 / 1000 + 1;
        }

        // Starts the bit rate history from zero.
        public void ResetHistory()
        {
            lock (_lock)
            {
                Array.Clear(_history, 0, _history.Length);
                Array.Fill(_history_second, -1L);
            }
        }

        public TSAnalysis Get()
        {
            long now = Environment.TickCount64 / 1000;
            var packets = new uint[HistorySeconds];
            var result = new TSAnalysis { PacketsPerSecond = packets };

            lock (_lock)
            {
                // entry i = second (now - HistorySeconds + i); the running second (now) is not complete yet and left out
                for (int i = 0; i < HistorySeconds; i++)
                {
                    long second = now - HistorySeconds + i;
                    int slot = (int)(second % HistorySeconds);
                    if (_history_second[slot] == second)
                        packets[i] = _history[slot];
                }

                for (long second = now - StatWindowSeconds; second < now; second++)
                {
                    int slot = (int)(second % HistorySeconds);
                    if (_history_second[slot] != second || second < _stats_since)
                        continue;

                    result.Video += _video_history[slot];
                    result.Audio += _audio_history[slot];
                    result.Null += _null_history[slot];
                    result.Overhead += _overhead_history[slot];
                    result.Seconds++;
                }

                // packets per PID in the same window
                var sums = new long[TSParserThread.MAX_PID];
                for (long second = now - StatWindowSeconds; second < now; second++)
                {
                    int slot = (int)(second % PidRing);
                    if (_pid_history_second[slot] != second || second < _stats_since)
                        continue;

                    uint[] counts = _pid_history[slot];
                    for (int pid = 0; pid < sums.Length; pid++)
                        sums[pid] += counts[pid];
                }

                var pids = new System.Collections.Generic.List<TSPidInfo>();
                for (int pid = 0; pid < sums.Length; pid++)
                {
                    if (sums[pid] > 0)
                        pids.Add(new TSPidInfo { Pid = pid, Packets = sums[pid], IsPmt = _pub_pmt[pid], StreamType = _pub_stream_type[pid],
                                             IsPcr = _pub_pcr[pid], Info = _pub_info[pid] ?? "",
                                             Category = pid == TSParserThread.TS_PID_NULL ? (byte)3 : _pub_class[pid] });
                }

                pids.Sort((a, b) => b.Packets.CompareTo(a.Packets));
                result.Pids = pids.ToArray();
                result.Av1Width = _av1_width;
                result.Av1Height = _av1_height;
                result.Av1Label = _pub_av1_label;
                result.AacRate = _aac_rate;
            }

            return result;
        }

        // One TS packet (188 bytes, sync byte checked, PID already extracted). Called by the parser thread for every packet.
        public void AddPacket(byte[] packet, uint pid)
        {
            long second = Environment.TickCount64 / 1000;
            if (second != _current_second)
            {
                Publish();
                _current_second = second;

                if (_forget_requested)
                {
                    _forget_requested = false;
                    Array.Clear(_pid_class, 0, _pid_class.Length);
                    Array.Clear(_pmt_pid, 0, _pmt_pid.Length);
                    Array.Clear(_av1_candidate, 0, _av1_candidate.Length);
                    Array.Clear(_av1_unlabeled, 0, _av1_unlabeled.Length);

                    lock (_lock)
                    {
                        Array.Clear(_pub_pmt, 0, _pub_pmt.Length);
                        Array.Clear(_pub_pcr, 0, _pub_pcr.Length);
                        Array.Clear(_pub_class, 0, _pub_class.Length);
                        Array.Clear(_pub_info, 0, _pub_info.Length);
                        Array.Fill(_pub_stream_type, (short)-1);
                        _av1_width = _av1_height = 0;
                        _pub_av1_label = 0;
                        _aac_rate = 0;
                    }
                    _eit_now = _eit_next = "";
                    _last_pmt_signature = "";
                }
            }

            if (_cur_pid_count[pid]++ == 0)
                _cur_pids.Add((int)pid);

            if (pid == TSParserThread.TS_PID_NULL)
            {
                _cur_null++;
                return;
            }

            bool payload_start = (packet[1] & 0x40) != 0;
            bool has_payload = (packet[3] & 0x10) != 0;

            if (has_payload && payload_start && (pid == TSParserThread.TS_PID_PAT || _pmt_pid[pid] || IsSiPid(pid)))
            {
                int offset = 4;
                if ((packet[3] & 0x20) != 0)
                    offset += 1 + packet[4];

                if (pid == TSParserThread.TS_PID_PAT)
                    ParsePat(packet, offset);
                else if (_pmt_pid[pid])
                    ParsePmt(packet, offset, (int)pid);
                else
                    ParseSi(packet, offset, (int)pid);
            }

            // the start of an AV1 PES (_pub_stream_type is written by this thread only, so reading needs no lock)
            if (has_payload && payload_start)
            {
                short stream_type_of_pid = _pub_stream_type[pid];
                if (stream_type_of_pid == StreamTypeAv1 || stream_type_of_pid == StreamTypeAv1NoDescriptor)
                    ReadAv1Size(packet);
                else if (stream_type_of_pid == 0x0F)
                    ReadAacRate(packet);
                else if (_av1_candidate[pid])
                    CheckAv1WithoutDescriptor(packet, (int)pid);
            }

            switch (_pid_class[pid])
            {
                case Video: _cur_video++; break;
                case Audio: _cur_audio++; break;
                default: _cur_overhead++; break;
            }
        }

        // Moves the packets of the second that just ended into the history and the totals.
        private void Publish()
        {
            if (_current_second < 0)
                return;

            uint total = _cur_video + _cur_audio + _cur_null + _cur_overhead;

            lock (_lock)
            {
                int slot = (int)(_current_second % HistorySeconds);
                _history[slot] = total;
                _history_second[slot] = _current_second;

                _video_history[slot] = _cur_video;
                _audio_history[slot] = _cur_audio;
                _null_history[slot] = _cur_null;
                _overhead_history[slot] = _cur_overhead;

                int pid_slot = (int)(_current_second % PidRing);
                uint[] counts = _pid_history[pid_slot];
                Array.Clear(counts, 0, counts.Length);
                foreach (int pid in _cur_pids)
                    counts[pid] = _cur_pid_count[pid];
                _pid_history_second[pid_slot] = _current_second;
            }

            foreach (int pid in _cur_pids)
                _cur_pid_count[pid] = 0;
            _cur_pids.Clear();

            _cur_video = _cur_audio = _cur_null = _cur_overhead = 0;
        }

        // A section that fits into one packet (PAT and PMT of a normal service do): pointer_field, table_id,
        // section_length, ... Sections spread over several packets are ignored.
        private static bool SectionStart(byte[] packet, int offset, byte table_id, out int start, out int end)
        {
            start = end = 0;

            if (offset >= TSParserThread.TS_PACKET_SIZE)
                return false;

            start = offset + 1 + packet[offset];   // pointer_field
            if (start + 3 > TSParserThread.TS_PACKET_SIZE || packet[start] != table_id)
                return false;

            int section_length = ((packet[start + 1] & 0x0F) << 8) | packet[start + 2];
            end = start + 3 + section_length - 4;   // without the CRC
            return end <= TSParserThread.TS_PACKET_SIZE;
        }

        private void ParsePat(byte[] packet, int offset)
        {
            if (!SectionStart(packet, offset, TSParserThread.TS_TABLE_PAT, out int start, out int end))
                return;

            for (int p = start + 8; p + 4 <= end; p += 4)
            {
                int program = (packet[p] << 8) | packet[p + 1];
                int pid = ((packet[p + 2] & 0x1F) << 8) | packet[p + 3];

                if (program != 0)   // 0 = network PID
                {
                    _pmt_pid[pid] = true;
                    lock (_lock)
                        _pub_pmt[pid] = true;
                }
            }

            SetInfo(TSParserThread.TS_PID_PAT, TSTableDecoder.Pat(packet, start, end));
        }

        private void ParsePmt(byte[] packet, int offset, int pmt_pid)
        {
            if (!SectionStart(packet, offset, TSParserThread.TS_TABLE_PMT, out int start, out int end) || start + 12 > end)
                return;

            SetInfo(pmt_pid, TSTableDecoder.Pmt(packet, start, end, out int program, out int pcr_pid, out _));

            int program_info_length = ((packet[start + 10] & 0x0F) << 8) | packet[start + 11];
            int p = start + 12 + program_info_length;
            bool pcr_in_stream = false;
            int av1_label = 0;
            var signature = new System.Text.StringBuilder("program " + program + ", PCR 0x" + pcr_pid.ToString("X4") + ":");

            while (p + 5 <= end)
            {
                byte stream_type = packet[p];
                int pid = ((packet[p + 1] & 0x1F) << 8) | packet[p + 2];
                int es_info_length = ((packet[p + 3] & 0x0F) << 8) | packet[p + 4];
                int descriptors_end = Math.Min(p + 5 + es_info_length, end);

                byte stream_class = ClassOf(stream_type, packet, p + 5, descriptors_end);

                // private data without any descriptor may be AV1 that the encoder did not label (#306): the first PES decides
                bool av1_candidate = stream_type == 0x06 && es_info_length == 0;
                _av1_candidate[pid] = av1_candidate;
                if (!av1_candidate)
                    _av1_unlabeled[pid] = false;
                bool av1_unlabeled = av1_candidate && _av1_unlabeled[pid];
                if (av1_unlabeled)
                    stream_class = Video;

                _pid_class[pid] = stream_class;

                string language = TSTableDecoder.EsLanguage(packet, p + 5, descriptors_end);
                pcr_in_stream |= pid == pcr_pid;
                signature.Append(" 0x").Append(pid.ToString("X4")).Append('=').Append(stream_type.ToString("X2"));
                lock (_lock)
                {
                    short published_type = stream_type == 0x06 && IsAv1(packet, p + 5, descriptors_end) ? StreamTypeAv1
                                         : av1_unlabeled ? StreamTypeAv1NoDescriptor
                                         : (short)AudioStreamType(stream_type, packet, p + 5, descriptors_end);
                    _pub_stream_type[pid] = published_type;
                    if (published_type == StreamTypeAv1)
                        av1_label = 1;
                    else if (published_type == StreamTypeAv1NoDescriptor && av1_label == 0)
                        av1_label = 2;
                    _pub_class[pid] = stream_class;
                    _pub_info[pid] = "program " + program + (language == "" ? "" : ", " + language) + (pid == pcr_pid ? ", carries the PCR" : "");
                }

                p += 5 + es_info_length;
            }

            lock (_lock)
                _pub_av1_label = av1_label;

            // what the stream is made of, and every change of it while it runs (a wrong stream is a suspect of #284); Information level
            string pmt_text = signature.ToString();
            long pmt_now = Environment.TickCount64;
            if (pmt_now - _last_pmt_ms > 3000)
                _last_pmt_signature = "";       // a PMT repeats within half a second: after a longer pause it is a new start (a tune), not a change
            _last_pmt_ms = pmt_now;
            if (pmt_text != _last_pmt_signature)
            {
                Log.Information(LogName + ": PMT " + (_last_pmt_signature.Length == 0 ? "" : "CHANGED (was " + _last_pmt_signature + ") ") + pmt_text + " (stream_type 0x02 MPEG-2, 0x1B H.264, 0x24 H.265, 0x03/0x04/0x0F audio, 0x06 private)");
                _last_pmt_signature = pmt_text;
            }

            if (pcr_pid != TSParserThread.TS_PID_NULL)
            {
                lock (_lock)
                {
                    _pub_pcr[pcr_pid] = true;
                    if (!pcr_in_stream)
                        _pub_info[pcr_pid] = "PCR of program " + program;
                }
            }
        }

        // AV1 picture size, if a sequence header came within the last 10 s. Cheap, for the periodic status update: with AV1
        // the media player may never report anything, so the properties must not depend on it.
        public bool TryGetAv1Size(out int width, out int height)
        {
            lock (_lock)
            {
                width = _av1_width;
                height = _av1_height;
                return width > 0 && Environment.TickCount64 - _av1_seen_ms < 10000;
            }
        }

        // PES header, then the elementary stream: a key frame starts with the sequence header that has the picture size.
        private void ReadAv1Size(byte[] packet)
        {
            int pes = 4;
            if ((packet[3] & 0x20) != 0)
                pes += 1 + packet[4];

            if (pes + 9 > TSParserThread.TS_PACKET_SIZE || packet[pes] != 0 || packet[pes + 1] != 0 || packet[pes + 2] != 1)
                return;

            int payload = pes + 9 + packet[pes + 8];   // PES_header_data_length
            if (!Av1SequenceHeader.TryReadSize(packet, payload, TSParserThread.TS_PACKET_SIZE, out int width, out int height))
                return;

            lock (_lock)
            {
                _av1_width = width;
                _av1_height = height;
                _av1_seen_ms = Environment.TickCount64;
            }
        }

        private static readonly int[] AdtsRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

        // PES header, then the first ADTS frame: its sample rate index
        private void ReadAacRate(byte[] packet)
        {
            int pes = 4;
            if ((packet[3] & 0x20) != 0)
                pes += 1 + packet[4];

            if (pes + 9 > TSParserThread.TS_PACKET_SIZE || packet[pes] != 0 || packet[pes + 1] != 0 || packet[pes + 2] != 1)
                return;

            int p = pes + 9 + packet[pes + 8];   // PES_header_data_length
            if (p + 3 > TSParserThread.TS_PACKET_SIZE || packet[p] != 0xFF || (packet[p + 1] & 0xF6) != 0xF0)
                return;

            int index = (packet[p + 2] >> 2) & 0x0F;
            if (index >= AdtsRates.Length)
                return;

            lock (_lock)
                _aac_rate = AdtsRates[index];
        }

        private static bool IsSiPid(uint pid)
        {
            return pid == 0x10 || pid == 0x11 || pid == 0x12 || pid == 0x14;   // NIT, SDT/BAT, EIT, TDT/TOT
        }

        private void SetInfo(int pid, string text)
        {
            if (text == "")
                return;

            lock (_lock)
                _pub_info[pid] = text;
        }

        // The DVB service information tables that are worth a line in the hover text: SDT, NIT, EIT now/next, TDT/TOT.
        private void ParseSi(byte[] packet, int offset, int pid)
        {
            if (offset >= TSParserThread.TS_PACKET_SIZE)
                return;

            int start = offset + 1 + packet[offset];   // pointer_field
            if (start + 3 > TSParserThread.TS_PACKET_SIZE)
                return;

            byte table_id = packet[start];
            int section_length = ((packet[start + 1] & 0x0F) << 8) | packet[start + 2];
            int end = start + 3 + section_length - 4;   // without the CRC; a TDT has none, see TSTableDecoder.Time
            if (end > TSParserThread.TS_PACKET_SIZE)
                return;

            switch (pid)
            {
                case 0x11 when table_id == 0x42:   // SDT of this transport stream
                    SetInfo(pid, TSTableDecoder.Sdt(packet, start, end));
                    break;

                case 0x10 when table_id == 0x40:   // NIT of this network
                    SetInfo(pid, TSTableDecoder.Nit(packet, start, end));
                    break;

                case 0x12 when table_id == 0x4E:   // EIT present / following of this transport stream
                    string name = TSTableDecoder.EitEvent(packet, start, end, out int section_number);
                    if (section_number == 0) _eit_now = name;
                    if (section_number == 1) _eit_next = name;
                    SetInfo(pid, (_eit_now == "" ? "" : "now: " + _eit_now) + (_eit_now != "" && _eit_next != "" ? " | " : "") + (_eit_next == "" ? "" : "next: " + _eit_next));
                    break;

                case 0x14 when table_id == 0x70 || table_id == 0x73:   // TDT / TOT
                    SetInfo(pid, TSTableDecoder.Time(packet, start, end));
                    break;
            }
        }

        // AV1 has no stream_type of its own in MPEG-TS: private data (0x06) with a registration descriptor (tag 0x05) "AV01"
        public const short StreamTypeAv1 = 0x106;   // not a PMT value, only to tell AV1 from other private data
        public const short StreamTypeAv1NoDescriptor = 0x107;   // private data without a descriptor whose pictures are AV1 (#306)

        public static bool IsAv1Type(int stream_type)
        {
            return stream_type == StreamTypeAv1 || stream_type == StreamTypeAv1NoDescriptor;
        }

        // How the PMT labels an AV1 video, see TSAnalysis.Av1Label (cheap, for the periodic status updates)
        public int Av1Label
        {
            get { lock (_lock) return _pub_av1_label; }
        }

        // Start of a PES of a private data PID without a descriptor: AV1 if the data starts with a temporal delimiter ("12 00")
        // and the OBU header of a sequence header, frame header or frame. The same test as in Av1TsToMatroska.
        private void CheckAv1WithoutDescriptor(byte[] packet, int pid)
        {
            int pes = 4;
            if ((packet[3] & 0x20) != 0)
                pes += 1 + packet[4];
            if (pes + 9 > TSParserThread.TS_PACKET_SIZE || packet[pes] != 0 || packet[pes + 1] != 0 || packet[pes + 2] != 1)
                return;

            int start = pes + 9 + packet[pes + 8];
            if (start + 3 > TSParserThread.TS_PACKET_SIZE || packet[start] != 0x12 || packet[start + 1] != 0x00)
                return;

            int header = packet[start + 2];
            int type = (header >> 3) & 0x0F;
            if ((header & 0x80) != 0 || (header & 0x02) == 0 || !(type == 1 || type == 3 || type == 6 || type == 7))
                return;

            _av1_unlabeled[pid] = true;
            _pid_class[pid] = Video;
            lock (_lock)
            {
                _pub_stream_type[pid] = StreamTypeAv1NoDescriptor;
                _pub_class[pid] = Video;
                if (_pub_av1_label == 0)
                    _pub_av1_label = 2;
            }
            Log.Information(LogName + ": AV1 on PID 0x" + pid.ToString("X4") + " without the AV01 descriptor in the PMT (private data, OBUs after a temporal delimiter)");
        }

        private static bool IsAv1(byte[] packet, int descriptors, int descriptors_end)
        {
            return HasRegistration(packet, descriptors, descriptors_end, "AV01");
        }

        // a registration descriptor (tag 0x05) with this four character code
        public static bool HasRegistration(byte[] packet, int descriptors, int descriptors_end, string code)
        {
            for (int d = descriptors; d + 2 <= descriptors_end; d += 2 + packet[d + 1])
            {
                if (packet[d] == 0x05 && packet[d + 1] >= 4 && d + 6 <= descriptors_end &&
                    packet[d + 2] == code[0] && packet[d + 3] == code[1] && packet[d + 4] == code[2] && packet[d + 5] == code[3])
                    return true;
            }

            return false;
        }

        public const short StreamTypeOpus = 0x108;   // not a PMT value: private data with the "Opus" registration descriptor

        // The stream type with the audio of private data (0x06) named by its descriptors (#312): Opus, AC-3, E-AC-3, DTS, AAC.
        // Everything else keeps the stream type of the PMT.
        public static int AudioStreamType(byte stream_type, byte[] packet, int descriptors, int descriptors_end)
        {
            if (stream_type != 0x06)
                return stream_type;

            if (HasRegistration(packet, descriptors, descriptors_end, "Opus"))
                return StreamTypeOpus;
            if (HasRegistration(packet, descriptors, descriptors_end, "AC-3"))
                return 0x81;

            for (int d = descriptors; d + 2 <= descriptors_end; d += 2 + packet[d + 1])
            {
                switch (packet[d])
                {
                    case 0x6A: return 0x81;
                    case 0x7A: return 0x87;
                    case 0x7B: return 0x82;   // DTS
                    case 0x7C: return 0x0F;   // AAC
                }
            }

            return stream_type;
        }

        // the name of an audio stream type, null if it is none
        public static string AudioTypeName(int stream_type)
        {
            switch (stream_type)
            {
                case 0x03: case 0x04: return "MPEG audio";
                case 0x0F: return "AAC";
                case 0x11: return "AAC LATM";
                case 0x81: return "AC-3";
                case 0x82: return "DTS";
                case 0x87: return "E-AC-3";
                case StreamTypeOpus: return "Opus";
                default: return null;
            }
        }

        private static byte ClassOf(byte stream_type, byte[] packet, int descriptors, int descriptors_end)
        {
            switch (stream_type)
            {
                case 0x01: case 0x02: case 0x10: case 0x1B: case 0x24: case 0x33:   // MPEG-1/2, MPEG-4 visual, H.264, H.265, H.266 (VVC)
                    return Video;
                case 0x03: case 0x04: case 0x0F: case 0x11: case 0x81: case 0x87:   // MPEG audio, AAC, LATM, AC-3, E-AC-3
                    return Audio;
                case 0x06:   // PES private data: video if it is AV1, audio if its descriptors say so
                    if (IsAv1(packet, descriptors, descriptors_end))
                        return Video;

                    return AudioStreamType(stream_type, packet, descriptors, descriptors_end) != stream_type ? Audio : Other;
                default:
                    return Other;
            }
        }
    }
}
