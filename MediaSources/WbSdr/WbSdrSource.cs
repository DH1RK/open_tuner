// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 DH1RK
// Additional attribution term under section 7(b) of the GNU GPL v3: see ADDITIONAL-TERMS.md in this folder.
// Parts follow the WinterHill source of OpenTuner, those keep the copyright of their authors.

using opentuner.MediaPlayers;
using opentuner.Utilities;
using Serilog;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace opentuner.MediaSources.WbSdr
{
    // The WB SDR-Receiver (#323): a PlutoSDR compatible radio captures the whole wideband transponder and ot_sdr.dll splits the
    // capture into several receivers. Each of them is a tuner like those of the other sources.
    public partial class WbSdrSource : OTSource
    {
        public const int Tuners = 4;

        internal class CaptureMode
        {
            public string Name;
            public double SampleRate;
            public int Bits;
        }

        // 16 bit at 16 MS/s is not offered: the radios lose samples with it. 8 bit needs the Tezuka firmware.
        internal static readonly CaptureMode[] CaptureModes = new CaptureMode[]
        {
            new CaptureMode { Name = "12 MS/s, 16 bit", SampleRate = 12e6, Bits = 16 },
            new CaptureMode { Name = "12 MS/s, 8 bit (Tezuka)", SampleRate = 12e6, Bits = 8 },
            new CaptureMode { Name = "16 MS/s, 8 bit (Tezuka)", SampleRate = 16e6, Bits = 8 },
        };

        private readonly WbSdrSettings _settings;
        private readonly SettingsManager<WbSdrSettings> _settingsManager;

        public override event SourceDataChange OnSourceData;

        private IntPtr _receiver = IntPtr.Zero;
        public override bool DeviceConnected => _receiver != IntPtr.Zero;

        private VideoChangeCallback _videoChangeCB;

        private TSThread[] _ts_threads;
        private readonly TSParserThread[] _ts_parsers = new TSParserThread[Tuners];     // for the TS Info tab
        private readonly int[] _null_percent = new int[Tuners];                        // share of null packets in the TS in percent, from the parser (#336)
        private CircularBuffer[] _received_ts;      // from the library to the TS thread
        private CircularBuffer[] _player_ts;        // from the TS thread to the media player
        private Thread[] _reader_threads;
        private volatile bool _reading;

        private readonly OTMediaPlayer[] _media_player = new OTMediaPlayer[Tuners];
        private readonly TSRecorder[] _recorders = new TSRecorder[Tuners];
        private readonly TSUdpStreamer[] _streamer = new TSUdpStreamer[Tuners];
        private bool _videoPlayersReady;
        private string _media_path;

        private readonly uint[] _frequency = new uint[Tuners];      // kHz, satellite frequency (incl. the LNB oscillator)
        private readonly uint[] _symbol_rate = new uint[Tuners];    // kS, 0 = tuner off
        private readonly bool[] _playing = new bool[Tuners];
        private readonly object _receiver_lock = new object();     // the spectrum is read from another thread while the receiver is closed (#334)

        public WbSdrSource()
        {
            _settingsManager = new SettingsManager<WbSdrSettings>(opentuner.MediaSources.Minitiouner.BoardTable.SettingsName("wbsdr_settings"));
            _settings = _settingsManager.LoadSettings(new WbSdrSettings());
        }

        public override string GetName()
        {
            return "WB SDR-Receiver";
        }

        public override string GetDescription()
        {
            return Tuners + " tuners from one SDR on the network (receive only):" + Environment.NewLine +
                "PlutoSky, LibreSDR or another PlutoSDR compatible" + Environment.NewLine + Environment.NewLine +
                "WB SDR-Receiver by DH1RK - https://github.com/DH1RK/open_tuner" + Environment.NewLine +
                // the two lines below are required by OnAir (ADDITIONAL-TERMS.md of OnAir), keep them unchanged
                "Based on OnAir by Kristijonas Adomaitis - https://on-air.dev" + Environment.NewLine +
                "OnAir contributors: https://github.com/adswill/OnAir-SDR/blob/main/CONTRIBUTORS.md" + Environment.NewLine;
        }

        public override string GetMoreInfoLink()
        {
            return "https://github.com/DH1RK/ot-sdr-core";
        }

        public override string GetDeviceName()
        {
            return "SDR " + _settings.SdrAddress;
        }

        // connected: the live window of the SDR (it has a button for the settings), else the settings
        public override void ShowSettings()
        {
            if (_receiver != IntPtr.Zero)
                ShowLive();
            else
                ShowSettingsDialog();
        }

        private void ShowSettingsDialog()
        {
            using (var settingsForm = new WbSdrSettingsForm(_settings))
            {
                if (settingsForm.ShowDialog() == DialogResult.OK)
                    _settingsManager.SaveSettings(_settings);
            }
        }

        // Changes the gain of the radio while the receiver runs (#325): in dB, -1 = the AGC of the radio. false: the radio refused it.
        internal bool SetGain(int gain)
        {
            lock (_receiver_lock)
            {
                if (_receiver == IntPtr.Zero)
                    return false;

                int result = OtSdrNative.ots_set_gain(_receiver, gain >= 0 ? gain : -1);
                if (result != OtSdrNative.Ok)
                {
                    Log.Warning("WB SDR: the gain " + gain + " was refused (" + result + ")");
                    return false;
                }
            }

            _settings.Gain = gain;
            _settingsManager.SaveSettings(_settings);
            Log.Information("WB SDR: gain " + (gain >= 0 ? gain + " dB" : "automatic"));
            return true;
        }

        private CaptureMode Capture
        {
            get { return CaptureModes[Math.Max(0, Math.Min(CaptureModes.Length - 1, _settings.CaptureMode))]; }
        }

        public override int Initialize(VideoChangeCallback VideoChangeCB, Control Parent)
        {
            _videoChangeCB = VideoChangeCB;
            _parent = Parent;

            if (!OtSdrNative.TryLoad(out string why) || !OpenReceiver(out why))
            {
                Log.Error("WB SDR: " + why);
                MessageBox.Show(why, GetName(), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return -1;
            }

            // the spectrum display can take the spectrum of the receiver (#334); rate and centre are those of the capture
            double sample_rate_mhz = Capture.SampleRate / 1e6;
            double center_if_mhz = ((double)_settings.CenterFrequency - _settings.LnbOffset) / 1000.0;
            SpectrumSetup.ReceiverFeedFactory = setup => new WbSdrSpectrumFeed(GetSpectrum, sample_rate_mhz, center_if_mhz, setup.LnbLoMHz,
                setup.IioAverageSeconds, setup.IioSmoothBins);

            _ts_threads = new TSThread[Tuners];
            _received_ts = new CircularBuffer[Tuners];
            _player_ts = new CircularBuffer[Tuners];
            _reader_threads = new Thread[Tuners];
            _reading = true;

            for (int c = 0; c < Tuners; c++)
            {
                int tuner = c;

                _playing[c] = false;
                _received_ts[c] = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);
                _player_ts[c] = new CircularBuffer(GlobalDefines.CircularBufferStartingCapacity);

                _ts_threads[c] = new TSThread(_player_ts[c], () => _received_ts[tuner].Clear(),
                    (ref byte[] data, ref uint data_read) => ReadTS(tuner, data, ref data_read), "WB SDR TS" + c);
                new Thread(_ts_threads[c].worker_thread) { IsBackground = true }.Start();
                ApplyPidFilter(c);

                // TS parser for the TS Info tab (the service name itself comes from the receiver library)
                _ts_parsers[c] = new TSParserThread(ts_status =>
                {
                    _tsinfo_views[tuner]?.SetService(ts_status.ServiceName, ts_status.ServiceProvider);
                    _null_percent[tuner] = (int)ts_status.NullPacketsPerc;
                });
                _ts_threads[c].RegisterTSConsumer(_ts_parsers[c].parser_ts_data_queue);
                new Thread(_ts_parsers[c].worker_thread) { IsBackground = true }.Start();
            }

            BuildSourceProperties();

            for (int c = 0; c < Tuners; c++)
            {
                Tune(c, _settings.DefaultFrequency[c], _settings.DefaultSR[c]);

                int tuner = c;
                _reader_threads[c] = new Thread(() => ReaderThread(tuner)) { IsBackground = true, Name = "WB SDR reader " + c };
                _reader_threads[c].Start();
            }

            StartStatusTimer();

            return Tuners;
        }

        private bool OpenReceiver(out string why)
        {
            why = null;
            CaptureMode capture = Capture;

            var uri = new byte[128];
            byte[] text = Encoding.ASCII.GetBytes("ip:" + _settings.SdrAddress.Trim());
            Array.Copy(text, uri, Math.Min(text.Length, uri.Length - 1));

            var config = new OtSdrNative.Config
            {
                sample_rate = capture.SampleRate,
                center_freq = _settings.CenterFrequency * 1000.0,
                lnb_lo = _settings.LnbOffset * 1000.0,
                gain_db = _settings.Gain,
                sample_bits = capture.Bits,
                use_gpu = _settings.UseGpu ? 1 : 0,
                uri = uri,
            };

            Log.Information("WB SDR: opening " + _settings.SdrAddress + ", " + capture.Name + ", centre " + _settings.CenterFrequency +
                            " kHz, LNB oscillator " + _settings.LnbOffset + " kHz, gain " + _settings.Gain);

            var error = new byte[512];
            _receiver = OtSdrNative.ots_create(ref config, error, error.Length);

            if (_receiver != IntPtr.Zero)
                return true;

            why = "The SDR at " + _settings.SdrAddress + " could not be opened: " + OtSdrNative.Text(error);
            return false;
        }

        // Fetches the transport stream of one tuner from the library. It is only passed on while the video of the tuner runs.
        private void ReaderThread(int tuner)
        {
            var buffer = new byte[188 * 20];

            while (_reading)
            {
                int length = OtSdrNative.ots_read_ts(_receiver, tuner, buffer, buffer.Length, 100);

                if (length < 0)     // the tuner is off
                {
                    Thread.Sleep(100);
                    continue;
                }

                if (length == 0 || !_playing[tuner])
                    continue;

                for (int c = 0; c < length; c++)
                    _received_ts[tuner].Enqueue(buffer[c]);

                _ts_threads[tuner].NewDataPresent();
            }
        }

        private byte ReadTS(int tuner, byte[] data, ref uint data_read)
        {
            // Never read more than the caller's buffer holds, so the caller can detect leftover data (more_data)
            int read = Math.Min(_received_ts[tuner].Count, data.Length);

            for (int c = 0; c < read; c++)
                data[c] = _received_ts[tuner].Dequeue();

            data_read = (uint)read;
            return 0;
        }

        public override void SetFrequency(int device, uint frequency, uint symbol_rate, bool offset_included)
        {
            // the tuner state belongs to the UI thread, which also reads the status
            if (_parent != null && _parent.InvokeRequired)
            {
                _parent.BeginInvoke(new Action(() => SetFrequency(device, frequency, symbol_rate, offset_included)));
                return;
            }

            Tune(device, offset_included ? frequency : frequency + _settings.LnbOffset, symbol_rate);
        }

        // frequency: kHz incl. the LNB oscillator, symbol_rate: kS, 0 switches the tuner off
        private void Tune(int device, uint frequency, uint symbol_rate)
        {
            if (_receiver == IntPtr.Zero || device < 0 || device >= Tuners)
                return;

            Log.Information("WB SDR: tuner " + (device + 1) + " to " + frequency + " kHz, " + symbol_rate + " kS");

            // the video and the service name still belong to the old signal
            SignalLost(device);

            _frequency[device] = frequency;
            _symbol_rate[device] = symbol_rate;
            ShowRequested(device);

            // the tuner is set off by the correction of the reference (ppm of the tuner frequency); the displayed frequency stays the nominal one
            double correction_hz = _settings.FreqCorrectionPpm * ((double)frequency - _settings.LnbOffset) / 1000.0;
            OtSdrNative.ots_set_standard(_receiver, device, StandardHint(device, frequency));
            int result = OtSdrNative.ots_set_channel(_receiver, device, frequency * 1000.0 + correction_hz, symbol_rate * 1000.0);
            _refused[device] = null;

            if (result != OtSdrNative.Ok)
            {
                _refused[device] = result == OtSdrNative.ErrorWindow ? "Outside the capture" : "Not possible";
                Log.Warning("WB SDR: tuner " + (device + 1) + " refused (" + result + "): " + _refused[device]);
                OtSdrNative.ots_set_channel(_receiver, device, 0, 0);   // the old channel would keep running
            }

            UpdateTuner(device);
        }

        // The standard the receiver searches: Auto looks for both, except in the wideband range of QO-100 (10491 to 10499.5 MHz) where only DVB-S2 is sent
        private int StandardHint(int device, uint frequency)
        {
            int mode = _settings.DvbMode != null && _settings.DvbMode.Length > device ? _settings.DvbMode[device] : 0;
            if (mode == 1 || mode == 2)
                return mode;

            return frequency >= 10491000 && frequency <= 10499500 ? 2 : 0;
        }

        public override long GetFrequency(int device, bool offset_included)
        {
            return (long)_frequency[device] - (offset_included ? 0 : (long)_settings.LnbOffset);
        }

        public override uint GetSymbolRate(int device)
        {
            return device >= 0 && device < Tuners ? _symbol_rate[device] : 0;
        }

        public override void StopTuner(int device)
        {
            if (!CanStopTuner(device))
                return;

            _tuner_properties[device].FlashStopButton("media_controls_" + device);
            Tune(device, _frequency[device], 0);
            RaiseTunerStopped(device);
        }

        public override bool CanStopTuner(int device)
        {
            return _receiver != IntPtr.Zero && device >= 0 && device < Tuners;
        }

        public override void Close()
        {
            Log.Information("Closing WB SDR-Receiver Source");

            _settingsManager.SaveSettings(_settings);
            StopStatusTimer();

            _reading = false;
            if (_reader_threads != null)
            {
                foreach (Thread reader in _reader_threads)
                    reader?.Join(1000);
            }

            for (int c = 0; c < Tuners; c++)
                _ts_parsers[c]?.Stop();

            if (_ts_threads != null)
            {
                foreach (TSThread ts_thread in _ts_threads)
                {
                    bool stopped = false;
                    ts_thread?.Stop(ref stopped);
                }
            }

            SpectrumSetup.ReceiverFeedFactory = null;

            if (_live_form != null && !_live_form.IsDisposed)
                _live_form.Close();

            lock (_receiver_lock)
            {
                if (_receiver != IntPtr.Zero)
                {
                    IntPtr receiver = _receiver;
                    _receiver = IntPtr.Zero;
                    OtSdrNative.ots_destroy(receiver);
                }
            }
        }

        // The spectrum of the whole capture for the spectrum display (#334): the same samples as the tuners, no second connection to the radio.
        // Returns the number of bins, 0 while there is none (also when the receiver is closed).
        private int GetSpectrum(float[] db)
        {
            lock (_receiver_lock)
            {
                if (_receiver == IntPtr.Zero)
                    return 0;
                return OtSdrNative.ots_get_spectrum(_receiver, db, db.Length, out _);
            }
        }

        public override void ConfigureMediaPath(string MediaPath)
        {
            _media_path = MediaPath;
        }

        public override void ConfigureTSRecorders(List<TSRecorder> TSRecorders)
        {
            for (int c = 0; c < TSRecorders.Count && c < Tuners; c++)
                _recorders[c] = TSRecorders[c];
        }

        public override void ConfigureTSStreamers(List<TSUdpStreamer> TSStreamers)
        {
            for (int c = 0; c < TSStreamers.Count && c < Tuners; c++)
            {
                _streamer[c] = TSStreamers[c];

                // a steady UDP stream is on from the start
                if (_streamer[c].stream)
                    _tuner_properties[c]?.UpdateStreamButtonColor("media_controls_" + c, CommonFunctions.UdpActiveColor);
            }
        }

        public override void ConfigureVideoPlayers(List<OTMediaPlayer> MediaPlayers)
        {
            for (int c = 0; c < MediaPlayers.Count && c < Tuners; c++)
            {
                _media_player[c] = MediaPlayers[c];
                _media_player[c].onVideoOut += WbSdrSource_onVideoOut;
                ApplyAudio(c);
            }

            _videoPlayersReady = true;
        }

        private void ApplyAudio(int tuner)
        {
            _media_player[tuner].SetVolume(_settings.DefaultMuted[tuner] ? 0 : (int)_settings.DefaultVolume[tuner]);
            _media_player[tuner].SetBalance(_settings.DefaultBalance[tuner]);
            _tuner_properties[tuner]?.SetBalanceSupported("balance_slider_" + tuner, _media_player[tuner].SupportsBalance,
                _media_player[tuner].GetName() + " can't set the audio balance");
        }

        private void WbSdrSource_onVideoOut(object sender, MediaStatus e)
        {
            int tuner = ((OTMediaPlayer)sender).getID();

            ApplyAudio(tuner);
            UpdateMediaProperties(tuner, e);
        }

        public override void StartStreaming(int device)
        {
            _ts_threads?[device]?.start_ts();
        }

        public override void StopStreaming(int device)
        {
            _ts_threads?[device]?.stop_ts();
        }

        public override int GetVideoSourceCount()
        {
            return Tuners;
        }

        public override CircularBuffer GetVideoDataQueue(int device)
        {
            return _player_ts[device];
        }

        public override void RegisterTSConsumer(int device, CircularBuffer ts_buffer_queue)
        {
            _ts_threads[device].RegisterTSConsumer(ts_buffer_queue);
        }
    }
}
