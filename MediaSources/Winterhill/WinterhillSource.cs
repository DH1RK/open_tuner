using opentuner.MediaPlayers;
using opentuner.Utilities;
using Serilog;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace opentuner.MediaSources.WinterHill
{
    public partial class WinterHillSource : OTSource
    {
        private WinterHillSettings _settings;
        private SettingsManager<WinterHillSettings> _settingsManager;

        public override event SourceDataChange OnSourceData;

        private bool _connected = false;
        public override bool DeviceConnected => _connected;

        private VideoChangeCallback VideoChangeCB;

        Thread[] ts_thread_t = null;
        TSThread[] ts_threads;
        private TSParserThread[] _ts_parsers = new TSParserThread[4];    // for the TS Info tab, one per receiver

        // todo: fix double buffer read
        private CircularBuffer[] udp_buffer; // = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);
        public CircularBuffer[] ts_data_queue; // = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);

        private OTMediaPlayer[] _media_player = new OTMediaPlayer[4];
        private TSRecorder[] _recorders = new TSRecorder[4];
        private TSUdpStreamer[] _streamer = new TSUdpStreamer[4];
        private List<TunerControlForm> _tuner_forms;

        private int ts_devices = 4;

        UDPClient[] udp_clients;

        private string _MediaPath;
        private string _LocalIp;

        private int[] _current_frequency = new int[4] {0, 0, 0, 0};
        private int[] _current_offset = new int[4] { 0, 0, 0, 0 };
        private int[] _current_sr = new int[4] { 0, 0, 0, 0 };

        private string[] last_service_name = new string[4] { "", "", "", "" };
        private string[] last_service_provider = new string[4] { "", "", "", "" };
        private string[] last_dbm = new string[4] { "", "", "", "" };
        private string[] last_mer = new string[4] { "", "", "", "" };
        private string[] last_video_codec = new string[4] { "", "", "", "" };
        private string[] last_audio_codec = new string[4] { "", "", "", "" };
        private uint[] _requested_sr = new uint[4];          // kS, what OpenTuner asked for (shown without a lock)
        private bool[] _was_locked = new bool[4];
        
        private int[] demodstate = new int[4] {0, 0, 0, 0};

        private bool[] playing = new bool[4] {false, false, false, false};

        bool _videoPlayersReady = false;

        int hw_device = 1;

        public WinterHillSource()
        {
            // settings
            _settings = new WinterHillSettings();
            _settingsManager = new SettingsManager<WinterHillSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("winterhill_settings"));
            _settings = _settingsManager.LoadSettings(_settings);
        }


        public override int Initialize(VideoChangeCallback VideoChangeCB, Control Parent)
        {
            _parent = Parent;

            int udp_port = _settings.WinterHillWSUdpBasePort;

            int defaultInterface = _settings.DefaultInterface;

            if (defaultInterface == 0)
            {
                ChooseWinterHillHardwareInterfaceForm chooseInterfaceForm = new ChooseWinterHillHardwareInterfaceForm();

                if (chooseInterfaceForm.ShowDialog() == DialogResult.OK)
                {
                    defaultInterface = chooseInterfaceForm.comboHardwareInterface.SelectedIndex + 1;
                }
                else
                {
                    return -1;
                }
            }

            for (int c = 0; c < 4; c++)
                _current_offset[c] = (int)_settings.DefaultOffset[c];

            // connect interface
            switch (defaultInterface)
            {
                case 1: // websockets
                    connectWebsockets();
                    udp_port = _settings.WinterHillWSUdpBasePort;
                    ts_devices = 4;
                    hw_device = 1;

                    break;
                case 2: // udp pico wh, one or two devices (#301)
                    ts_devices = _settings.SecondPicoTuner ? 2 * ReceiversPerPicoTuner : ReceiversPerPicoTuner;
                    hw_device = 2;

                    ConnectWinterHillUDP();

                    for (int plug = 0; plug < ts_devices; plug++)
                        UDPSetVoltage(plug, LnbVoltages(plug / ReceiversPerPicoTuner)[plug % ReceiversPerPicoTuner]);
                    break;
            }

            for (int c = 0; c < ts_devices; c++)
                SetFrequency(c, _settings.DefaultFrequency[c], _settings.DefaultSR[c], true);

            // open udp ts ports
            udp_clients = new UDPClient[4];
            ts_threads = new TSThread[4];
            ts_thread_t = new Thread[4];
            ts_data_queue = new CircularBuffer[4];
            udp_buffer = new CircularBuffer[4];

            for (int c = 0; c < ts_devices; c++)
            {
                // every PicoTuner has its own base port, the websocket variant one for all receivers
                int port = hw_device == 2
                    ? UdpBasePort(c / ReceiversPerPicoTuner) + 41 + c % ReceiversPerPicoTuner
                    : udp_port + 41 + c;

                Log.Information("TS UDP Ports: " + port.ToString());

                udp_buffer[c] = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);
                ts_data_queue[c] = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);

                udp_clients[c] = new UDPClient(port, c);
                udp_clients[c].ConnectionStatusChanged += WinterHillSource_ConnectionStatusChanged;
                udp_clients[c].DataReceived += WinterHillSource_DataReceived;
                udp_clients[c].Connect();

                FlushTS flush_ts = null;
                ReadTS read_ts = null;

                switch(c)
                {
                    case 0: flush_ts = FlushTS0; read_ts = ReadTS0; break;
                    case 1: flush_ts = FlushTS1; read_ts = ReadTS1; break;
                    case 2: flush_ts = FlushTS2; read_ts = ReadTS2; break;
                    case 3: flush_ts = FlushTS3; read_ts = ReadTS3; break;
                }


                ts_threads[c] = new TSThread(ts_data_queue[c], flush_ts, read_ts, "WH TS" + c.ToString());
                ts_thread_t[c] = new Thread(ts_threads[c].worker_thread);
                ts_thread_t[c].IsBackground = true;
                ts_thread_t[c].Start();

                // TS parser for the TS Info tab (the service name itself comes from the WinterHill status)
                int receiver = c;
                _ts_parsers[c] = new TSParserThread(ts_status => _tsinfo_views[receiver]?.SetService(ts_status.ServiceName, ts_status.ServiceProvider));
                ts_threads[c].RegisterTSConsumer(_ts_parsers[c].parser_ts_data_queue);
                Thread ts_parser_t = new Thread(_ts_parsers[c].worker_thread);
                ts_parser_t.IsBackground = true;
                ts_parser_t.Start();
            }

            BuildSourceProperties();

            this.VideoChangeCB = VideoChangeCB;

            // get local ip
            List<string> detected_ips = CommonFunctions.determineIP();

            if (detected_ips.Count > 0)
                _LocalIp = detected_ips[0];

            if (detected_ips.Count > 1)
            {
                for (int c = 0; c < detected_ips.Count; c++)
                {
                    Log.Warning(detected_ips[c]);
                }
                Log.Warning("Multiple IP's detected, using " + _LocalIp);
            }

            return ts_devices;
        }

        public void FlushTS0()
        {
            udp_buffer[0].Clear();
        }
        public void FlushTS1()
        {
            udp_buffer[1].Clear();
        }
        public void FlushTS2()
        {
            udp_buffer[2].Clear();
        }
        public void FlushTS3()
        {
            udp_buffer[3].Clear();
        }

        byte ReadTSGeneric(int id, ref byte[] data, ref uint dataRead)
        {
            // Never read more than the caller's buffer holds, so the caller can detect leftover data (more_data)
            int read = Math.Min(udp_buffer[id].Count, data.Length);
            uint written = 0;

            for (int c = 0; c < read; c++)
            {
                data[c] = udp_buffer[id].Dequeue();
                written += 1;
            }

            dataRead = written;

            return 0;
        }

        byte ReadTS0(ref byte[] data, ref uint dataRead)
        {
            return ReadTSGeneric(0, ref data, ref dataRead);
        }

        byte ReadTS1(ref byte[] data, ref uint dataRead)
        {
            return ReadTSGeneric(1, ref data, ref dataRead);
        }

        byte ReadTS2(ref byte[] data, ref uint dataRead)
        {
            return ReadTSGeneric(2, ref data, ref dataRead);
        }

        byte ReadTS3(ref byte[] data, ref uint dataRead)
        {
            return ReadTSGeneric(3, ref data, ref dataRead);
        }

        private void WinterHillSource_DataReceived(object sender, byte[] e)
        {
            int device = ((UDPClient)sender).getID();

            if (!playing[device])
                return;

            for (int c = 0; c < e.Length; c++)
            {
                udp_buffer[device].Enqueue(e[c]);
            }
            ts_threads[device].NewDataPresent();
        }

        private void WinterHillSource_ConnectionStatusChanged(object sender, bool connection_status)
        {
            Log.Information("Connection Status " + ((UDPClient)sender).getID() + " : " + (connection_status ? "Connected" : "Disconnected"));
        }

        public override void Close()
        {
            Log.Information("Closing WinterHill Source");

            int defaultInterface = _settings.DefaultInterface;
            _settingsManager.SaveSettings(_settings);

            switch (defaultInterface)
            {
                case 1: // websockets
                    DisconnectWebsockets();
                    break;
                case 2: // udp pico wh
                    DisconnectWinterHillUDP();
                    break;
            }
            for (int c = 0; c < _ts_parsers.Length; c++)
                _ts_parsers[c]?.Stop();

            if (ts_threads != null)
            {
                // Thread.Abort() doesn't exist on modern .NET (throws PlatformNotSupportedException)
                // - stop each TSThread cooperatively via its own Stop() instead.
                for (int c = 0; c < ts_threads.Length; c++)
                {
                    bool stopped = false;
                    ts_threads[c]?.Stop(ref stopped);
                }
            }

            if (udp_clients != null)
            {
                for (int c = 0; c < udp_clients.Length; c++)
                {
                    udp_clients[c]?.Disconnect();
                }

            }
            //UDPClient[] udp_clients;
        }

        public override void ConfigureMediaPath(string MediaPath)
        {
            _MediaPath = MediaPath;
        }

        public override void ConfigureTSRecorders(List<TSRecorder> TSRecorders)
        {
            for (int c = 0; c  < TSRecorders.Count; c++)
            {
                _recorders[c] = TSRecorders[c];
            }
        }

        public override void ConfigureTSStreamers(List<TSUdpStreamer> TSStreamers)
        {
            for (int c = 0; c < TSStreamers.Count; c++)
            {
                _streamer[c] = TSStreamers[c];

                // a steady UDP stream is on from the start
                if (_streamer[c].stream)
                    _tuner_properties[c]?.UpdateStreamButtonColor("media_controls_" + c.ToString(), opentuner.Utilities.CommonFunctions.UdpActiveColor);
            }
        }

        public override void ConfigureVideoPlayers(List<OTMediaPlayer> MediaPlayers)
        {
            for (int c = 0; c < ts_devices; c++)
            {
                _media_player[c] = MediaPlayers[c];
                _media_player[c].onVideoOut += WinterHillSource_onVideoOut;
                if (_settings.DefaultMuted[c])
                {
                    _media_player[c].SetVolume(0);
                }
                else
                {
                    _media_player[c].SetVolume((int)_settings.DefaultVolume[c]);
                }
                _media_player[c].SetBalance(_settings.DefaultBalance[c]);
                _tuner_properties[c]?.SetBalanceSupported("balance_slider_" + c.ToString(), _media_player[c].SupportsBalance, _media_player[c].GetName() + " can't set the audio balance");
            }

            _videoPlayersReady = true;
        }

        private void WinterHillSource_onVideoOut(object sender, MediaStatus e)
        {
            int video_id = ((OTMediaPlayer)sender).getID();

            preMute[video_id] = (int)_settings.DefaultVolume[video_id];
            muted[video_id] = _settings.DefaultMuted[video_id];
            if (muted[video_id] == true)
            {
                _media_player[video_id].SetVolume(0);
            }
            else
            {
                _media_player[video_id].SetVolume(preMute[video_id]);
            }
            _media_player[video_id].SetBalance(_settings.DefaultBalance[video_id]);
            _tuner_properties[video_id]?.SetBalanceSupported("balance_slider_" + video_id.ToString(), _media_player[video_id].SupportsBalance, _media_player[video_id].GetName() + " can't set the audio balance");

            UpdateMediaProperties(video_id, e);
        }

        public override string GetDescription()
        {
            return "WinterHill Client, Compatible with:" +
            Environment.NewLine + Environment.NewLine +
            "ZR6TG - WH Variant (websocket)" + Environment.NewLine +
            "G4EWJ - PicoTuner WH (Ethernet), one or two" + Environment.NewLine;

        }

        public override string GetDeviceName()
        {
            switch (hw_device)
            {
                case 1: return "WinterHill (ZR6TG Variant)";
                case 2: return (ts_devices > ReceiversPerPicoTuner ? "2 x " : "") + "PicoTuner (G4EWJ Ethernet WH)";
            }

            return "Unknown";
        }

        public override long GetFrequency(int device, bool offset_included)
        {
            return _current_frequency[device] + (offset_included ? _current_offset[device] : 0);
        }

        public override string GetName()
        {
            return "WinterHill Variant";
        }

        public override void OverrideDefaultMuted(bool Override)
        {
            if (Override)
            {
                for (int i = 0; i < ts_devices; i++)
                {
                    preMute[i] = (int)_settings.DefaultVolume[i];                           // save DefaultVolume in preMute
                    _tuner_properties[i].UpdateValue("volume_slider_" + i.ToString(), "0"); // side effect: will set DefaultVolume to 0
                    _tuner_properties[i].UpdateMuteButtonColor("media_controls_" + i.ToString(), Color.PaleVioletRed);
                    muted[i] = _settings.DefaultMuted[i] = true;
                    _settings.DefaultVolume[i] = (uint)preMute[i];                          // restore DefaultVolume
                }
            }
        }

        public override CircularBuffer GetVideoDataQueue(int device)
        {
            return ts_data_queue[device];
        }

        public override int GetVideoSourceCount()
        {
            return ts_devices;
        }

        public override void RegisterTSConsumer(int device, CircularBuffer ts_buffer_queue)
        {
            ts_threads[device].RegisterTSConsumer(ts_buffer_queue);
        }

        public void SetRFPort(int device, int port)
        {
            Console.WriteLine("Set Device: " + device.ToString() + "," + port.ToString());
            _settings.RFPort[device] = (uint)port;

            SetFrequency(device, (uint)_current_frequency[device], (uint)_current_sr[device], false);
        }


        public override void SetFrequency(int device, uint frequency, uint symbol_rate, bool offset_included)
        {
            Log.Information("SetFrequency: " + device.ToString() + "," + frequency.ToString() + "," + symbol_rate.ToString() + "," + offset_included.ToString());

            // the service name still belongs to the old signal (#206)
            if (device >= 0 && device < 4)
            {
                _requested_sr[device] = symbol_rate;
                _tuner_properties?[device]?.UpdateValue("service_name", "");
                _tuner_properties?[device]?.UpdateValue("service_name_provider", "");
                _tsinfo_views?[device]?.SetService("", "");
                last_service_name[device] = "";
                last_service_provider[device] = "";
            }


            if (offset_included)
            {
                switch (hw_device)
                {
                    case 1: WSSetFrequency(device, (int)frequency, (int)symbol_rate);
                        break;
                    case 2: UDPSetFrequency(device, (int)frequency, (int)symbol_rate);
                        break;
                }

            }
            else
            {
                switch (hw_device)
                {
                    case 1:  WSSetFrequency(device, (int)frequency + (int)_current_offset[device], (int)symbol_rate);
                        break;
                    case 2: UDPSetFrequency(device, (int)frequency + (int)_current_offset[device], (int)symbol_rate);
                        break;
                }
            }

        }

        public override void ShowSettings()
        {
            WinterHillSettingsForm settingsForm = new WinterHillSettingsForm(_settings);

            if (settingsForm.ShowDialog() == DialogResult.OK)
            {
                _settingsManager.SaveSettings(_settings);
            }

        }

        public override void StartStreaming(int device)
        {
            if (ts_threads != null)
            {
                if (ts_threads[device] != null)
                {
                    ts_threads[device].start_ts();
                }
            }
        }

        public override void StopStreaming(int device)
        {
            if (ts_threads != null)
            {
                if (ts_threads[device] != null)
                {
                    ts_threads[device].stop_ts();
                }
            }
        }

        public override string GetMoreInfoLink()
        {
            return "https://www.zr6tg.co.za/opentuner-winterhill-source/";
        }
    }
}
