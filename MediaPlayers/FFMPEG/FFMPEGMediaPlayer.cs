using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FlyleafLib;
using FlyleafLib.Controls.WinForms;
using FlyleafLib.MediaPlayer;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Serilog;
using LibVLCSharp.Shared;

namespace opentuner.MediaPlayers.FFMPEG
{
   
    public class FFMPEGMediaPlayer : OTMediaPlayer
    {
        private int player_volume = 0;

        public override event EventHandler<MediaStatus> onVideoOut;

        public Player player { get; set; }
        public Config config { get; set; }

        FlyleafHost media_player;

        MediaStream media_stream;

        CircularBuffer ts_data_queue;

        int _id = 0;

        // AV1 in a transport stream is converted to Matroska for FFmpeg (#306), other streams are not touched
        private readonly bool _av1_convert;

        // latency: 0 = Normal (as before), 1 = Low, 2 = Custom (like Low, with the buffer min_buffer_s), see #128
        public FFMPEGMediaPlayer( FlyleafHost MediaPlayer, int latency = 0, double min_buffer_s = 0.3, bool av1_convert = false )
        {
            _av1_convert = av1_convert;
            media_player = MediaPlayer;

            config = new Config();
            config.Video.BackColor = System.Windows.Media.Colors.Black;
            config.Demuxer.AllowTimeouts = false;
            
            config.Player.MinBufferDuration = TimeSpan.FromSeconds(1.5).Ticks;
            config.Decoder.MaxAudioFrames = 40;
            // a weak or disturbed DATV signal loses TS packets: show the damaged pictures (with errors, like VLC and MPV
            // do) instead of dropping them, otherwise a stream such as the QO-100 beacon with lost packets stays black
            config.Decoder.ShowCorrupted = true;
            //config.Decoder.VideoThreads = 2;
            config.Demuxer.BufferDuration = TimeSpan.FromSeconds(10).Ticks;
            //config.Player.ThreadPriority = ThreadPriority.Highest;
            //config.Demuxer.AllowFindStreamInfo = false;

            // Low and Custom: smaller buffer and frame queues for less delay, e.g. a full duplex QSO. A weak signal with lost
            // packets can stutter. probesize / analyzeduration only limit the analysis at the start (see below).
            if (latency >= 1)
            {
                double buffer_s = latency == 2 ? Math.Max(0.1, Math.Min(5.0, min_buffer_s)) : 0.3;
                config.Player.MinBufferDuration = TimeSpan.FromSeconds(buffer_s).Ticks;
                config.Demuxer.BufferDuration = TimeSpan.FromSeconds(2).Ticks;
                config.Demuxer.FormatOpt["probesize"] = (1 * (long)1024 * 1024).ToString();
                // 3 s is only the limit: FFmpeg ends the analysis as soon as every stream is known. 0.5 s was shorter than the gap to
                // the next VPS/SPS/PPS (key frame every 0.8 s at GOP 20, 25 fps), so a start in the middle of a GOP often ended with
                // audio but no video size (0 x 0)
                config.Demuxer.FormatOpt["analyzeduration"] = (3000 * (long)1000).ToString();
                config.Decoder.MaxAudioFrames = 7;
                config.Decoder.MaxVideoFrames = 3;
                Log.Information("FFMPEG latency " + (latency == 2 ? "Custom" : "Low") + ", buffer " + buffer_s.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " s");
            }

            //config.Player.KeyBindings.Remove(KeyBindingAction.FullScreen);

            player = new Player(config);
            
            media_player.Player = player;
            player.OpenCompleted += Player_OpenCompleted;
            player.PlaybackStopped += Player_PlaybackStopped;

            
            //player.BufferingStarted += Player_BufferingStarted;
            //player.PropertyChanged += Player_PropertyChanged;

            media_player.Enabled = true;
        }

        private void Player_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            //Log.Information("FFMPEG : Player Property Changed: " + e.PropertyName);
        }

        private void Player_BufferingStarted(object sender, EventArgs e)
        {
            //Log.Information("FFMPEG : Buffering Started");
        }

        private void Player_PlaybackStopped(object sender, PlaybackStoppedArgs e)
        {
            Log.Information("FFMPEG : Playback Stopped");
        }

        private void Player_OpenCompleted(object sender, OpenCompletedArgs e)
        {
            // A stopped open also ends with this event (a new Play follows quickly when the lock of a source flutters):
            // that is no video, the player must not report one
            if (!e.Success || media_stream == null || media_stream.end
                || (e.IOStream != null && !ReferenceEquals(e.IOStream, media_stream)))
            {
                Log.Information("FFMPEG : Open Completed of a stopped or old stream, ignored");
                return;
            }

            Log.Information("FFMPEG : Open Completed");

            player.Audio.Volume = player_volume;
            if (_balance != AudioBalance.Centre)
                ApplyBalance(true);

            MediaStatus media_status = ReadMediaStatus();
            Log.Information("FFMPEG : size at Open Completed " + media_status.VideoWidth + " x " + media_status.VideoHeight + ", video decoder \"" + media_status.VideoCodec + "\"");

            if (onVideoOut != null)
            {
                onVideoOut(this, media_status);
            }

            if (media_status.VideoWidth == 0 || media_status.VideoHeight == 0)
                ReportSizeWhenKnown(media_stream);
        }

        private MediaStatus ReadMediaStatus()
        {
            MediaStatus media_status = new MediaStatus();

            media_status.VideoCodec = player.Video.Codec;
            media_status.VideoWidth = Convert.ToUInt32(player.Video.Width);
            media_status.VideoHeight = Convert.ToUInt32(player.Video.Height);
            media_status.AudioCodec = player.Audio.Codec;
            media_status.AudioChannels = Convert.ToUInt32(player.Audio.Channels);
            media_status.AudioRate = Convert.ToUInt32(player.Audio.SampleRate);

            return media_status;
        }

        // The size of the picture is not known yet when the open is completed (0 x 0): ask again until it is there and
        // report once more. Stops when this stream is stopped or replaced (a service change plays a new one).
        private void ReportSizeWhenKnown(MediaStream stream)
        {
            Task.Run(() =>
            {
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (watch.ElapsedMilliseconds < 15000)
                    {
                        Thread.Sleep(250);

                        if (stream == null || stream.end || !ReferenceEquals(stream, media_stream))
                            return;

                        MediaStatus media_status = ReadMediaStatus();
                        if (media_status.VideoWidth > 0 && media_status.VideoHeight > 0)
                        {
                            Log.Information("FFMPEG : size known after " + watch.ElapsedMilliseconds + " ms: " + media_status.VideoWidth + " x " + media_status.VideoHeight + ", video decoder \"" + media_status.VideoCodec + "\"");
                            onVideoOut?.Invoke(this, media_status);
                            return;
                        }
                    }

                    Log.Information("FFMPEG : size still unknown after 15 s");
                }
                catch (Exception ex)
                {
                    Log.Information("FFMPEG : size check ended: " + ex.Message);
                }
            });
        }

        public override void Initialize(CircularBuffer TSDataQueue)
        {
            Log.Information("FFMPEG: " + TSDataQueue.ToString());
           
            ts_data_queue = TSDataQueue;
            media_stream = new MediaStream(TSDataQueue, _av1_convert);
            Log.Information("MediaStream: Open");
        }

        public override void Close()
        {
            // Release the stream first: MediaStream.Read waits for data until this is set, and the demuxer thread
            // that sits in it would keep player.Dispose() waiting when the carrier is gone (issue #34).
            if (media_stream != null)
                media_stream.end = true;

            _balance_timer?.Dispose();
            _balance_timer = null;

            if (player != null)
            {
                player.Dispose();
            }
            if (media_player != null)
            {
                media_player.Dispose();
            }
            if (media_stream != null)
            {
                media_stream.Dispose();
            }
        }

        // Play and Stop come from different threads (lock lost / locked again of a source, the user) and used to
        // overlap, a Stop takes 300 ms: one at a time. Every Play gets its own MediaStream and the old one stays "end"
        // for good, so a reader of the old stream that is still in Read cannot take data from the new one.
        private readonly object _lifecycleLock = new object();
        private bool _stopped = true;      // nothing to stop (Stop takes 300 ms, also when nothing is running)

        public override void Play()
        {
            lock (_lifecycleLock)
            {
                Log.Information("FFMPEG: Playing");

                StopLocked();

                ts_data_queue.Clear();

                media_stream = new MediaStream(ts_data_queue, _av1_convert);
                Log.Information("FFMPEG Play");
                _stopped = false;
                player.OpenAsync(media_stream);
                player.Play();
            }
        }

        public override void Stop()
        {
            lock (_lifecycleLock)
            {
                Log.Information("FFMPEG Stop");
                StopLocked();
            }
        }

        private void StopLocked()
        {
            if (_stopped)
                return;

            _stopped = true;

            if (media_stream != null)
                media_stream.end = true;

            // also while the media is still being opened (IsPlaying is false then)
            player.Stop();
        }

        public override void SnapShot(string FileName)
        {
            player.TakeSnapshotToFile(FileName);
        }

        public override void SetVolume(int Volume)
        {
            player_volume = Volume;
            player.Audio.Volume = Volume;
        }

        // Audio balance (#257). FlyleafLib has only a volume, so the output matrix of its XAudio2 source voice is set (the field
        // "sourceVoice" of player.Audio, found by reflection). Flyleaf makes a new voice when it opens a stream or changes the
        // audio format, so the matrix is set again at "Open Completed" and by a timer that notices another voice.
        private int _balance = AudioBalance.Centre;
        private object _balance_voice;                    // the voice the matrix was set on last
        private System.Threading.Timer _balance_timer;
        private bool _balance_failed_logged;
        private static System.Reflection.FieldInfo _source_voice_field;
        private static System.Reflection.FieldInfo _mastering_voice_field;

        public override bool SupportsBalance { get { return true; } }

        public override void SetBalance(int Balance)
        {
            _balance = AudioBalance.Clamp(Balance);
            ApplyBalance(true);

            if (_balance_timer == null && _balance != AudioBalance.Centre)
                _balance_timer = new System.Threading.Timer(_ => ApplyBalance(false), null, 2000, 2000);
        }

        public override int GetBalance()
        {
            return _balance;
        }

        // force: set the matrix also on the voice it was set on before (the balance changed)
        private void ApplyBalance(bool force)
        {
            try
            {
                if (player == null)
                    return;

                if (_source_voice_field == null)
                {
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                    _source_voice_field = player.Audio.GetType().GetField("sourceVoice", flags);
                    _mastering_voice_field = player.Audio.GetType().GetField("masteringVoice", flags);
                }

                var voice = _source_voice_field?.GetValue(player.Audio) as Vortice.XAudio2.IXAudio2SourceVoice;
                var mastering = _mastering_voice_field?.GetValue(player.Audio) as Vortice.XAudio2.IXAudio2MasteringVoice;

                if (voice == null || mastering == null)
                {
                    // no audio yet: set when it starts
                    _balance_voice = null;
                    if (_source_voice_field == null && !_balance_failed_logged)
                    {
                        _balance_failed_logged = true;
                        Log.Warning("FFMPEG: audio balance not possible, FlyleafLib has no sourceVoice");
                    }
                    return;
                }

                if (!force && ReferenceEquals(voice, _balance_voice))
                    return;

                uint source_channels = voice.VoiceDetails.InputChannels;
                uint destination_channels = mastering.VoiceDetails.InputChannels;
                if (source_channels == 0 || destination_channels < 2)
                    return;

                voice.SetOutputMatrix(source_channels, destination_channels, AudioBalance.Matrix(_balance, (int)source_channels, (int)destination_channels));
                _balance_voice = voice;
                Log.Information("FFMPEG: audio balance " + AudioBalance.ToText(_balance) + " (" + source_channels + " -> " + destination_channels + " channels)");
            }
            catch (Exception ex)
            {
                if (!_balance_failed_logged)
                {
                    _balance_failed_logged = true;
                    Log.Warning("FFMPEG: audio balance failed: " + ex.Message);
                }
            }
        }

        public override int GetVolume()
        {
            return player_volume;
        }

        public override string GetName()
        {
            return "FFMPEG";
        }

        public override int getID()
        {
            return _id;
        }

        public override void Initialize(CircularBuffer TSDataQueue, int ID)
        {
            _id = ID;
            Initialize(TSDataQueue);
        }
    }

    public class MediaStream : Stream
    {
        CircularBuffer ts_data_queue;
        public bool ts_sync = false;
        public bool end = false;

        // AV1 converter (#306): the first bytes are read and analysed until the PMT tells what the stream is. A stream with an AV1
        // video is handed to FFmpeg as Matroska, everything else (also when no PMT comes) as the transport stream, unchanged.
        private readonly bool _convert;
        private opentuner.Transport.Av1TsToMatroska _converter;
        private byte[] _prebuffer;                   // TS bytes read for the analysis, given to FFmpeg first when the stream is not AV1
        private int _prebuffer_pos;
        private byte[] _mkv_chunk;                   // Matroska chunk that did not fit into the last read
        private int _mkv_pos;
        private int _mode = 0;                       // 0 = not decided, 1 = transport stream as it is, 2 = Matroska
        private const int DecisionTimeoutMs = 4000;

        public MediaStream(CircularBuffer TSDataQueue, bool convert_av1 = false)
        {
            ts_data_queue = TSDataQueue;
            _convert = convert_av1;
            if (_convert)
                _converter = new opentuner.Transport.Av1TsToMatroska();
            else
                _mode = 1;
        }

        // all bytes that are in the queue now (at most max), null when there are none
        private byte[] TakeQueue(int max)
        {
            int n = Math.Min(ts_data_queue.Count, max);
            if (n <= 0)
                return null;
            byte[] data = new byte[n];
            int got = 0;
            while (got < n && ts_data_queue.Count > 0)
                data[got++] = ts_data_queue.Dequeue();
            if (got < n)
                Array.Resize(ref data, got);
            return data;
        }

        private int ReadConverted(byte[] buffer, int offset, int count)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();

            if (_mode == 0)
            {
                var prebuffer = new System.IO.MemoryStream();
                while (_mode == 0)
                {
                    if (end)
                        return 0;

                    byte[] data = TakeQueue(65536);
                    if (data == null)
                    {
                        System.Threading.Thread.Sleep(1);
                    }
                    else
                    {
                        prebuffer.Write(data, 0, data.Length);
                        _converter.Push(data, 0, data.Length);
                    }

                    if (_converter.Decision == opentuner.Transport.Av1TsToMatroska.DecisionKind.Av1)
                        _mode = 2;
                    else if (_converter.Decision == opentuner.Transport.Av1TsToMatroska.DecisionKind.Other)
                        _mode = 1;
                    else if (watch.ElapsedMilliseconds > DecisionTimeoutMs)
                    {
                        Log.Information("AV1 converter: no PMT within " + DecisionTimeoutMs + " ms, transport stream is passed on unchanged");
                        _mode = 1;
                    }
                }

                if (_mode == 1)
                {
                    _prebuffer = prebuffer.ToArray();
                    _prebuffer_pos = 0;
                    _converter = null;
                }
            }

            if (_mode == 2)
            {
                while (true)
                {
                    if (_mkv_chunk == null && !_converter.Output.TryDequeue(out _mkv_chunk))
                    {
                        if (end)
                            return 0;

                        byte[] data = TakeQueue(65536);
                        if (data == null)
                            System.Threading.Thread.Sleep(1);
                        else
                            _converter.Push(data, 0, data.Length);
                        continue;
                    }

                    int n = Math.Min(count, _mkv_chunk.Length - _mkv_pos);
                    Buffer.BlockCopy(_mkv_chunk, _mkv_pos, buffer, offset, n);
                    _mkv_pos += n;
                    if (_mkv_pos >= _mkv_chunk.Length)
                    {
                        _mkv_chunk = null;
                        _mkv_pos = 0;
                    }
                    return n;
                }
            }

            // mode 1 after the analysis: first the bytes that were read for it, then the queue as before
            if (_prebuffer != null)
            {
                int n = 0;
                while (_prebuffer_pos < _prebuffer.Length && n < count)
                {
                    byte b = _prebuffer[_prebuffer_pos++];
                    if (!ts_sync && b != 0x47)
                        continue;
                    ts_sync = true;
                    buffer[offset + n++] = b;
                }
                if (_prebuffer_pos >= _prebuffer.Length)
                    _prebuffer = null;
                if (n > 0)
                    return n;
            }

            return ReadTransportStream(buffer, offset, count);
        }

        public override bool CanRead => throw new NotImplementedException();

        public override bool CanSeek { get { return false; } }

        public override bool CanWrite { get { return false; } }

        public override long Length { get { return 0; } }

        public override long Position { set { }  get { return 0; } }

        public override void Flush()
        {
            Log.Information("MediaStream: Flush");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_mode != 1 || _prebuffer != null)
                return ReadConverted(buffer, offset, count);

            return ReadTransportStream(buffer, offset, count);
        }

        private int ReadTransportStream(byte[] buffer, int offset, int count)
        {
            //Log.Information("Buffer: Len: " + buffer.Length.ToString() + "," + offset.ToString() + "," + count.ToString());
        
            while (ts_data_queue.Count< 100000)
            {
                if (end == true)
                {
                    return 0;
                }
                // Sleep, not just spin: without it, a Release-JIT build can hoist the
                // Count read out of this loop (no lock/volatile on this side - Count is
                // otherwise only mutated under CircularBuffer's internal lock), so the
                // loop spins forever on a stale cached value and Read() never returns -
                // confirmed via log: "FFMPEG : Open Completed" then dead silence in the
                // Release build (2026-09-18), while the unoptimized Debug build worked.
                System.Threading.Thread.Sleep(1);
            }

            int queue_count = ts_data_queue.Count;   

            if (queue_count > 0)
            {
                byte raw_ts_data = 0;

                int buildLen = count-2;

                if (queue_count < buildLen)
                {
                    buildLen = queue_count;
                }

                int counter = 0;

                while (counter < buildLen)
                {
                    if (ts_data_queue.Count > 0)
                    {
                        raw_ts_data = ts_data_queue.Dequeue();

                        if (ts_sync == false && raw_ts_data != 0x47)
                        {
                            buildLen--;
                            continue;
                        }
                        else
                        {
                            ts_sync = true;
                            buffer[counter++] = raw_ts_data;
                        }
                    }
                    else
                    {
                        Log.Information("Warning: Trying to dequeue, but nothing available : ffmpeg: read : " + queue_count.ToString());
                    }
                }
                //Log.Information("Sent " + buildLen);
                return buildLen;
            }

            
            Log.Information("TS StreamInput: Shouldn't be here");
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            
            Log.Information("MediaStream: Seeking " + offset.ToString() + "," + origin.ToString());

            return 0;
        }

        public override void SetLength(long value)
        {
            Log.Information("MediaStream: SetLength");
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Log.Information("MediaStream: Write");
        }
    }
}
