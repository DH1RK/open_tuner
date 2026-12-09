using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static opentuner.MediaPlayers.MPV.LibMpv;

namespace opentuner.MediaPlayers.MPV
{
    public class MPVMediaPlayer : OTMediaPlayer
    {

        public delegate Int64 MyStreamCbReadFn(IntPtr cookie, IntPtr buf, Int64 numbytes);
        public delegate Int64 MyStreamCbSeekFn(IntPtr cookie, Int64 offset);
        public delegate void MyStreamCbCloseFn(IntPtr cookie);
        public delegate Int64 MyStreamCbSizeFn(IntPtr cookie);

        private IntPtr handler_ptr;
        private MyStreamCbOpenFn handler;

        private MyStreamCbReadFn readfn;
        private MyStreamCbCloseFn closefn;

        private CircularBuffer _videoBuffer;

        bool stopFlag = false;

        // Every Play() starts one instance of mpv. The read callback of an instance only serves while its generation
        // (the cookie) is the current one, so an old instance that is still ending cannot take data from the new one.
        private long _generation = 0;
        private readonly object _lifecycleLock = new object();
        private EventLoopToken _eventLoop;
        private Task _terminationTask = Task.CompletedTask;

        private class EventLoopToken
        {
            public volatile bool Cancel;
            public Task Task;
            public long Generation;     // the instance of mpv this loop belongs to (for the log)
        }

        // The log lines of the diagnostics of #284 (Information level, --debuglevel 2): "MPV #<player> g<generation>"
        private string LogTag(long generation)
        {
            return "MPV #" + _id + " g" + generation;
        }

        public override event EventHandler<MediaStatus> onVideoOut;
        private IntPtr _mpvHandle;

        private Int64 _videoViewHandle;
        private long _volume = 100;

        private int _id = 0;

        public override string GetName()
        {
            return "MPV";
        }

        private void debug(string msg)
        {
            //Log.Information("MPVMediaPlayer: " + msg);
        }

        private EventLoopToken StartEventLoop(IntPtr handle)
        {
            var token = new EventLoopToken { Generation = Interlocked.Read(ref _generation) };
            token.Task = Task.Run(() => {
                try
                {
                    EventLoop(handle, token);
                }
                catch (Exception ex)
                {
                    debug("Eventloop Exception : " + ex.ToString());
                }
            });

            return token;
        }

        // handle: the instance asked, default = the current one
        public int GetPropertyInt(string propertyName, IntPtr handle = default)
        {
            mpv_get_property(handle != default ? handle : _mpvHandle, GetUtf8Bytes(propertyName), mpv_format.MPV_FORMAT_INT64, out IntPtr buffer);
            return buffer.ToInt32();
        }

        public string GetPropertyString(string propertyName, IntPtr handle = default)
        {
            mpv_error error = mpv_get_property(handle != default ? handle : _mpvHandle, GetUtf8Bytes(propertyName), mpv_format.MPV_FORMAT_STRING, out IntPtr buffer);

            if (error == mpv_error.MPV_ERROR_SUCCESS)
            {
                string ret = ConvertFromUtf8(buffer);
                mpv_free(buffer);
                return ret;
            }

            return "";
        }


        // Runs for one instance (handle) until it is cancelled: it must not touch the handle after that, because the
        // core is destroyed right then (hence the short timeout instead of waiting for ever).
        private void EventLoop(IntPtr handle, EventLoopToken token)
        {
            // the messages of mpv: a message is shown once per second, how often it came after that is added when the second is over
            // (a stream that starts in the middle of a picture group makes hundreds of the same message)
            long message_second = 0;
            var messages_seen = new Dictionary<string, int>();

            while (!token.Cancel)
            {
                IntPtr ptr = LibMpv.mpv_wait_event(handle, 0.2);
                if (token.Cancel)
                    break;

                mpv_event evt = (mpv_event)Marshal.PtrToStructure(ptr, typeof(mpv_event));

                if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                {
                    Log.Information(LogTag(token.Generation) + ": event SHUTDOWN");
                    break;
                }

                try
                {
                    switch (evt.event_id)
                    {
                        case (mpv_event_id.MPV_EVENT_VIDEO_RECONFIG):
                            //reconfigureVideo();
                            Log.Information(LogTag(token.Generation) + ": event VIDEO_RECONFIG");
                            break;

                        case (mpv_event_id.MPV_EVENT_AUDIO_RECONFIG):
                            Log.Information(LogTag(token.Generation) + ": event AUDIO_RECONFIG");
                            break;

                        case (mpv_event_id.MPV_EVENT_START_FILE):
                            Log.Information(LogTag(token.Generation) + ": event START_FILE");
                            break;

                        case (mpv_event_id.MPV_EVENT_FILE_LOADED):
                            Log.Information(LogTag(token.Generation) + ": event FILE_LOADED");
                            break;

                        case (mpv_event_id.MPV_EVENT_END_FILE):
                            // reason: 0 end of the stream, 2 stop, 3 quit, 4 error, 5 redirect
                            var end_file = (mpv_event_end_file)Marshal.PtrToStructure(evt.data, typeof(mpv_event_end_file));
                            Log.Information(LogTag(token.Generation) + ": event END_FILE reason " + end_file.reason + ", error " + end_file.error + (end_file.reason == 0 ? " (the stream gave end of data)" : ""));
                            break;

                        case (mpv_event_id.MPV_EVENT_LOG_MESSAGE):
                            var logdata = (mpv_event_log_message)Marshal.PtrToStructure(evt.data, typeof(mpv_event_log_message));
                            long now_second = Environment.TickCount64 / 1000;
                            if (now_second != message_second)
                            {
                                foreach (var seen in messages_seen)
                                {
                                    if (seen.Value > 1)
                                        Log.Information(LogTag(token.Generation) + ": mpv: \"" + seen.Key + "\" " + (seen.Value - 1) + " more time(s)");
                                }
                                messages_seen.Clear();
                                message_second = now_second;
                            }
                            string message_text = ConvertFromUtf8(logdata.text).Trim();
                            string message_key = ConvertFromUtf8(logdata.prefix) + "/" + ConvertFromUtf8(logdata.level) + "] " + message_text;
                            if (messages_seen.TryGetValue(message_key, out int message_count))
                                messages_seen[message_key] = message_count + 1;
                            else if (messages_seen.Count < 50)
                            {
                                messages_seen[message_key] = 1;
                                Log.Information(LogTag(token.Generation) + ": mpv [" + message_key);
                            }
                            break;

                        case (mpv_event_id.MPV_EVENT_PLAYBACK_RESTART):
                            MediaStatus info = new MediaStatus();

                            int width = GetPropertyInt("dwidth", handle);
                            int height = GetPropertyInt("dheight", handle);

                            info.VideoHeight = (uint)height;
                            info.VideoWidth = (uint)width;

                            //string data = GetPropertyString("audio-device-list");
                            string data = "";

                            //data = GetPropertyString("video-format");
                            
                            // "video-format" is the short name (like h264), "video-codec" a description
                            data = GetPropertyString("video-format", handle);
                            if (string.IsNullOrEmpty(data))
                                data = GetPropertyString("video-codec", handle);
                            info.VideoCodec = data;
                            data = GetPropertyString("audio-codec-name", handle);
                            info.AudioCodec = data;
                            data = GetPropertyString("audio-device", handle);
                            debug(data);
                            data = GetPropertyString("audio-params/channel-count", handle);
                            uint.TryParse(data, out info.AudioChannels);
                            data = GetPropertyString("audio-params/samplerate", handle);
                            uint.TryParse(data, out info.AudioRate);

                            Log.Information(LogTag(token.Generation) + ": event PLAYBACK_RESTART " + info.VideoWidth + "x" + info.VideoHeight + " " + info.VideoCodec + ", audio " + info.AudioCodec + " " + info.AudioChannels + " ch " + info.AudioRate + " Hz");
                            onVideoOut?.Invoke(this,info);
                            break;
                        default: debug("MPV Event: " + evt.event_id.ToString()); break;
                    }
                }
                catch (Exception ex)
                {
                    debug(ex.ToString());
                }
            }

            debug("Closing Event Loop");

        }

        // AV1 in a transport stream is converted to Matroska for mpv (#306), other streams are passed on unchanged
        private readonly bool _av1_convert;
        private opentuner.Transport.Av1StreamAdapter _av1;

        public MPVMediaPlayer(Int64 VideoViewHandle, bool av1_convert = false)
        {
            _av1_convert = av1_convert;
            handler = StreamCBOpenFN;
            handler_ptr = Marshal.GetFunctionPointerForDelegate(handler);
            _videoViewHandle = VideoViewHandle;
        }

        bool ts_sync = false;

        // diagnostics of the stream that mpv gets (#284), per instance of mpv
        private long _stream_bytes;             // bytes handed to mpv since the first sync byte
        private long _stream_bytes_window;      // ... in the last window
        private int _stream_phase = -1;         // where the sync bytes are (position modulo 188), -1 = not known yet
        private long _stream_shifts;            // how often that place changed (bytes lost or inserted inside the stream)
        private long _stream_dropped_at_start;  // DroppedBytes of the buffer when this instance started
        private long _stream_window_start_ms;
        private bool _stream_first_read_logged;
        private bool _stream_end_logged;
        private const int StreamWindowMs = 10000;

        // checks the data on its way to mpv: where the sync bytes are (a change means bytes were lost or inserted, the stream is
        // shifted from then on), the bytes in the last 10 s, the buffer
        private void StreamDiagnostics(long generation, byte[] data, int length)
        {
            long now = Environment.TickCount64;

            if (!_stream_first_read_logged)
            {
                _stream_first_read_logged = true;
                _stream_window_start_ms = now;
                Log.Information(LogTag(generation) + ": stream: first read " + length + " bytes, first byte 0x" + data[0].ToString("X2") + ", queue " + _videoBuffer.Count);
            }

            // the first place in this chunk where three packets in a row start with 0x47
            for (int i = 0; i + 2 * 188 < length && i < 188; i++)
            {
                if (data[i] == 0x47 && data[i + 188] == 0x47 && data[i + 2 * 188] == 0x47)
                {
                    int phase = (int)((_stream_bytes + i) % 188);
                    if (_stream_phase >= 0 && phase != _stream_phase)
                    {
                        _stream_shifts++;
                        Log.Warning(LogTag(generation) + ": stream: the packets moved by " + ((phase - _stream_phase + 188) % 188) + " byte(s) after " + _stream_bytes + " bytes (bytes lost or inserted in the data for mpv), " + _stream_shifts + " time(s) in all");
                    }
                    _stream_phase = phase;
                    break;
                }
            }

            _stream_bytes += length;
            _stream_bytes_window += length;

            if (now - _stream_window_start_ms >= StreamWindowMs)
            {
                long dropped = _videoBuffer.DroppedBytes - _stream_dropped_at_start;
                Log.Information(LogTag(generation) + ": stream: " + (_stream_bytes_window / 1024) + " kB in " + ((now - _stream_window_start_ms) / 1000) + " s, queue " + _videoBuffer.Count + ", dropped by the buffer " + dropped + " B, shifts " + _stream_shifts);
                _stream_window_start_ms = now;
                _stream_bytes_window = 0;
            }
        }

        // the end of the data for mpv, once per instance (mpv asks again after it)
        private void LogStreamEnd(long generation, string reason)
        {
            if (_stream_end_logged)
                return;
            _stream_end_logged = true;
            Log.Information(LogTag(generation) + ": stream: end of data for mpv (" + reason + "), " + _stream_bytes + " bytes were delivered, shifts " + _stream_shifts);
        }

        Int64 MyStreamReadFn(IntPtr cookie, IntPtr buf, Int64 numbytes)
        {
            if (stopFlag == true || (long)cookie != Interlocked.Read(ref _generation))
            {
                LogStreamEnd((long)cookie, stopFlag ? "stopped" : "newer instance");
                return 0;
            }

            try
            {
                var av1 = _av1;
                if (av1 != null)
                {
                    byte[] converted = new byte[numbytes];
                    int n = av1.Read(converted, 0, (int)numbytes, () => stopFlag == true || (long)cookie != Interlocked.Read(ref _generation));
                    if (n == 0)
                    {
                        LogStreamEnd((long)cookie, "stopped or newer instance (AV1 converter)");
                        return 0;
                    }
                    if (n > 0)
                    {
                        Marshal.Copy(converted, 0, buf, n);
                        _stream_bytes += n;
                        return n;
                    }
                    if (av1.PassThroughStarted)
                        ts_sync = true;
                }

                int timeout = 0;

                while (_videoBuffer.Count < 2000)
                {

                    if (stopFlag == true || (long)cookie != Interlocked.Read(ref _generation))
                    {
                        LogStreamEnd((long)cookie, (stopFlag ? "stopped" : "newer instance") + ", while waiting for data");
                        return 0;
                    }

                    if (timeout > 5000)
                    {
                        LogStreamEnd((long)cookie, "read timeout, no data for 5 s, queue " + _videoBuffer.Count);
                        return 0;
                    }

                    Thread.Sleep(5);
                    timeout += 5;
                }

                int queue_count = _videoBuffer.Count;

                if (queue_count > 0)
                {
                    //RawTSData raw_ts_data = null;
                    byte raw_ts_data = 0;

                    Int64 buildLen = numbytes;

                    if (queue_count < buildLen)
                    {
                        buildLen = queue_count;
                    }

                    byte[] ts_data = new byte[buildLen];

                    int counter = 0;

                    while (counter < buildLen)
                    {
                        if (_videoBuffer.Count > 0)
                        {
                            raw_ts_data = _videoBuffer.Dequeue();


                            if (ts_sync == false && raw_ts_data != 0x47)
                            {
                                buildLen--;
                                continue;
                            }
                            else
                            {
                                ts_sync = true;
                                ts_data[counter++] = raw_ts_data;
                            }
                        }
                        else
                        {
                            Log.Information("Warning: Failing to dequeue, nothing to dequeue: TSStream");
                        }
                    }

                    if (ts_data.Length > 0)
                        StreamDiagnostics((long)cookie, ts_data, ts_data.Length);

                    Marshal.Copy(ts_data.ToArray(), 0, buf, ts_data.Length);
                    return ts_data.Length;

                }
            }
            catch (Exception ex)
            {
                Log.Information("Stream Read Callback Exception: " + ex.Message);
            }

            Log.Information("TS StreamInput: Shouldn't be here");

            return 0;
        }

        void MyStreamCloseFn(IntPtr cookie)
        {
            Log.Information(LogTag((long)cookie) + ": stream: closed by mpv");
            debug("Close Callback Called");
        }


        int StreamCBOpenFN(String userdata, String uri, ref MPV_STREAM_CB_INFO info)
        {
            debug("StreamCBOpenFN Called");
            //debug(userdata);
            //debug(uri);

            readfn = MyStreamReadFn;
            closefn = MyStreamCloseFn;

            info.ReadFn = Marshal.GetFunctionPointerForDelegate(readfn);
            info.CloseFn = Marshal.GetFunctionPointerForDelegate(closefn);
            info.Cookie = (IntPtr)Interlocked.Read(ref _generation);

            return 0;
        }

        public static IntPtr AllocateUtf8IntPtrArrayWithSentinel(string[] arr, out IntPtr[] byteArrayPointers)
        {
            int numberOfStrings = arr.Length + 1; // add extra element for extra null pointer last (sentinel)
            byteArrayPointers = new IntPtr[numberOfStrings];
            IntPtr rootPointer = Marshal.AllocCoTaskMem(IntPtr.Size * numberOfStrings);
            for (int index = 0; index < arr.Length; index++)
            {
                var bytes = LibMpv.GetUtf8Bytes(arr[index]);
                IntPtr unmanagedPointer = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, unmanagedPointer, bytes.Length);
                byteArrayPointers[index] = unmanagedPointer;
            }
            Marshal.Copy(byteArrayPointers, 0, rootPointer, numberOfStrings);
            return rootPointer;
        }

        private void DoMpvCommand(params string[] args)
        {
            IntPtr[] byteArrayPointers;
            var mainPtr = AllocateUtf8IntPtrArrayWithSentinel(args, out byteArrayPointers);
            LibMpv.mpv_command(_mpvHandle, mainPtr);
            foreach (var ptr in byteArrayPointers)
            {
                Marshal.FreeHGlobal(ptr);
            }
            Marshal.FreeHGlobal(mainPtr);
        }

        public override void Close()
        {
            lock (_lifecycleLock)
            {
                StopLocked();
                _terminationTask.Wait(500);
            }
        }

        public override int GetVolume()
        {
            return (int)_volume;
        }

        public override void Initialize(CircularBuffer TSDataQueue)
        {
            _videoBuffer = TSDataQueue;
        }

        public override void Play()
        {
            lock (_lifecycleLock)
            {
                PlayLocked();
            }
        }

        private void PlayLocked()
        {
            // a running instance is stopped first and has to be gone before the next one starts
            StopLocked();
            if (!_terminationTask.Wait(2000))
                Log.Warning("MPV: the previous instance did not end within 2 s");

            ts_sync = false;
            stopFlag = false;
            Interlocked.Increment(ref _generation);
            _stream_bytes = 0;
            _stream_bytes_window = 0;
            _stream_phase = -1;
            _stream_shifts = 0;
            _stream_end_logged = false;
            _stream_first_read_logged = false;
            _av1 = _av1_convert ? new opentuner.Transport.Av1StreamAdapter(_videoBuffer) : null;
            _stream_dropped_at_start = _videoBuffer?.DroppedBytes ?? 0;
            Log.Information(LogTag(Interlocked.Read(ref _generation)) + ": play");

            _mpvHandle = LibMpv.mpv_create();

            debug("start event loop");
            _eventLoop = StartEventLoop(_mpvHandle);


            mpv_initialize(_mpvHandle);
            mpv_request_log_messages(_mpvHandle, "warn");     // #284: what mpv complains about goes to the log (Information level)
            mpv_set_option_string(_mpvHandle, LibMpv.GetUtf8Bytes("keep-open"), LibMpv.GetUtf8Bytes("always"));
            //var windowID = _videoView.Handle.ToInt64();
            var windowID = _videoViewHandle;
            LibMpv.mpv_set_option(_mpvHandle, LibMpv.GetUtf8Bytes("wid"), LibMpv.mpv_format.MPV_FORMAT_INT64, ref windowID);

            //mpv_stream_cb_add_ro(_mpvHandle, "myprotocol", "", handler_ptr);
            mpv_stream_cb_add_ro(_mpvHandle, "myprotocol", "", handler);

            _videoBuffer.Clear();

            string balance_filter = AudioBalance.MpvFilter(_balance);
            if (balance_filter.Length > 0)
                mpv_set_option_string(_mpvHandle, LibMpv.GetUtf8Bytes("af"), LibMpv.GetUtf8Bytes(balance_filter));

            DoMpvCommand("loadfile", "myprotocol://fake");
            //DoMpvCommand("loadfile", "udp://127.0.0.1:4003");        }
        }

        public override void SetVolume(int Volume)
        {
            _volume = Volume;
            if (_mpvHandle != IntPtr.Zero)
            {
                try
                {
                    LibMpv.mpv_set_option(_mpvHandle, LibMpv.GetUtf8Bytes("volume"), mpv_format.MPV_FORMAT_INT64, ref _volume);
                }
                catch (Exception ex)
                {
                    Log.Information("Error setting volume for MediaPlayer MPV: " + ex.Message);
                }
            }
        }

        // Audio balance (#257): an audio filter of mpv (pan on a stereo upmix), none in the centre. "af set" works while it plays,
        // a new instance (every Play) gets it as an option before the file is loaded.
        private int _balance = AudioBalance.Centre;

        public override bool SupportsBalance { get { return true; } }

        public override void SetBalance(int Balance)
        {
            _balance = AudioBalance.Clamp(Balance);

            if (_mpvHandle == IntPtr.Zero)
                return;

            try
            {
                string filter = AudioBalance.MpvFilter(_balance);
                if (filter.Length == 0)
                    DoMpvCommand("af", "clr", "");
                else
                    DoMpvCommand("af", "set", filter);
            }
            catch (Exception ex)
            {
                Log.Information("Error setting the audio balance for MediaPlayer MPV: " + ex.Message);
            }
        }

        public override int GetBalance()
        {
            return _balance;
        }

        public override void SnapShot(string FileName)
        {
            Log.Information("MPV Snapshot: " + Path.GetDirectoryName(FileName) + "\\");

            if (_mpvHandle != IntPtr.Zero)
            {
                LibMpv.mpv_set_option_string(_mpvHandle, LibMpv.GetUtf8Bytes("screenshot-directory"), LibMpv.GetUtf8Bytes(Path.GetDirectoryName(FileName) + "\\"));
                LibMpv.mpv_set_option_string(_mpvHandle, LibMpv.GetUtf8Bytes("screenshot-template"), LibMpv.GetUtf8Bytes("ot_mpv_%n"));
                LibMpv.mpv_set_option_string(_mpvHandle, LibMpv.GetUtf8Bytes("screenshot-format"), LibMpv.GetUtf8Bytes("png"));
                DoMpvCommand("screenshot", "video");
            }
        }

        public override void Stop()
        {
            lock (_lifecycleLock)
            {
                StopLocked();
            }
        }

        // Ends the running instance without waiting for it. The event loop is cancelled first (it must not touch the
        // handle any more), then the core is ended on a background thread. mpv_destroy alone returns at once and
        // leaves the old core running with its video window and its read callback: the old instance then keeps its
        // last picture and takes data from the new one. mpv_terminate_destroy waits for the end of the core, which on
        // the UI thread could block against the window of the core, so it never runs there.
        private void StopLocked()
        {
            stopFlag = true;
            Interlocked.Increment(ref _generation);   // the read callback of the old instance returns 0 from now on

            IntPtr handle = _mpvHandle;
            EventLoopToken token = _eventLoop;
            _mpvHandle = IntPtr.Zero;
            _eventLoop = null;

            if (handle == IntPtr.Zero)
                return;

            long stopped_generation = token != null ? token.Generation : Interlocked.Read(ref _generation) - 1;
            Log.Information(LogTag(stopped_generation) + ": stop, ending the instance");

            if (token != null)
                token.Cancel = true;

            _terminationTask = Task.Run(() =>
            {
                try
                {
                    var watch = Stopwatch.StartNew();
                    token?.Task?.Wait(1000);
                    long loop_ms = watch.ElapsedMilliseconds;
                    LibMpv.mpv_terminate_destroy(handle);
                    Log.Information(LogTag(stopped_generation) + ": instance ended (event loop " + loop_ms + " ms, mpv_terminate_destroy " + (watch.ElapsedMilliseconds - loop_ms) + " ms)");
                }
                catch (Exception ex)
                {
                    Log.Warning("MPV: ending the instance failed: " + ex.Message);
                }
            });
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
}
