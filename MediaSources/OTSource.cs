using System;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Forms;
using opentuner.MediaPlayers;
using opentuner.Utilities;

namespace opentuner.MediaSources
{
    public abstract class OTSource
    {
        public delegate void VideoChangeCallback(int video_number, bool start);
        public delegate void SourceDataChange(int video_nr, OTSourceData properties, string description);
        public abstract event SourceDataChange OnSourceData;


        // Request the Source Name (eg. Minitiouner)
        public abstract string GetName();

        // Request Device Name (eg. FTDI, Picotuner, etc)
        public abstract string GetDeviceName();

        // Hardware details for the "Hardware Info" window (label / value), null if the source has none.
        public virtual List<KeyValuePair<string, string>> GetHardwareInfo() { return null; }

        // Request Source Description (can also include some info regarding its current settings)
        public abstract string GetDescription();

        public abstract string GetMoreInfoLink();

        // Shows a Source specific setting screen. Called when user clicks "Settings" in source selection screen.
        public abstract void ShowSettings();

        // Screen position where a source that shows several settings dialogs next to each other puts the first one (#217),
        // set by the main form before ShowSettings; null = centred on the screen.
        public System.Drawing.Point? SettingsDialogAnchor { get; set; }

        // Like ShowSettings, but `closed` is called when the user is done: ShowSettings of most sources returns only after
        // its (modal) dialog was closed, a source with several dialogs (MiniTiouner boards) overrides this.
        public virtual void ShowSettings(Action closed)
        {
            ShowSettings();
            closed?.Invoke();
        }

        // Optional extra tabs next to "Properties" (tab title, panel), e.g. "Expert" and "Frequency".
        // The default is none.
        public virtual List<KeyValuePair<string, Control>> GetExtraTabs() { return new List<KeyValuePair<string, Control>>(); }

        public abstract void SetFrequency(int device, uint frequency, uint symbol_rate, bool offset_included);

        // A signal clicked in the BATC spectrum (frequency incl. LNB offset, symbol rate estimated from its width).
        // Sources can retry with other rates if that estimate does not lock; the default just tunes.
        public virtual void SetFrequencyFromSpectrum(int device, uint frequency, uint symbol_rate)
        {
            SetFrequency(device, frequency, symbol_rate, true);
        }
        public abstract long GetFrequency(int device, bool offset_included);

        // A tuner was set by hand in the controls of the source itself (the Special tab: frequency entry, symbol rate, memory), not by a
        // click in the spectrum: global tuner number (0 = first), frequency incl. LNB offset in kHz and symbol rate in kS. The BATC
        // spectrum marks it at once, but only inside its own frequency range (QO-100).
        public static event Action<int, uint, uint> TunedByUser;

        protected static void RaiseTunedByUser(int tuner, uint frequency_khz, uint symbol_rate)
        {
            TunedByUser?.Invoke(tuner, frequency_khz, symbol_rate);
        }

        // A tuner was stopped by hand (Stop TS button, the S key, the menu of the video): global tuner number (0 = first). The BATC
        // spectrum takes the mark of that tuner away.
        public static event Action<int> TunerStopped;

        protected static void RaiseTunerStopped(int tuner)
        {
            TunerStopped?.Invoke(tuner);
        }

        // Symbol rate (kS) the tuner is set to, 0 if the source does not know it.
        public virtual uint GetSymbolRate(int device) { return 0; }

        // Title of the extra tab with the symbol rate buttons and the fine tuning of that tuner ("Special"), null if the
        // source has none.
        public virtual string GetSpecialTabTitle(int device) { return null; }

        // true: with four streams the video fields are filled by columns (1 top left, 2 bottom left, 3 top right, 4 bottom right),
        // otherwise by rows (1 top left, 2 top right, 3 bottom left, 4 bottom right)
        public virtual bool VideoGridByColumns { get { return false; } }


        // Title of the "Properties" tab of that tuner, null if the source has only the one page
        public virtual string GetPropertiesTabTitle(int device) { return null; }

        // The tuner selected by a click on its video: the groups of that tuner in the tabs get this border colour, those of
        // the other tuners the normal one. device -1 = none.
        public virtual void SetTunerHighlight(int device, Color color) { }

        public abstract int GetVolume(int device);
        public abstract void UpdateVolume(int device, int volume_delta);
        public abstract void ToggleMute(int device);

        // Audio balance of that tuner, -100 (left ear) .. 0 (centre) .. +100 (right ear), see AudioBalance (#257). A source without
        // this keeps the centre.
        public virtual int GetBalance(int device) { return 0; }

        // Whether the player of that tuner can set a balance (FFMPEG and MPV can, VLC can't): the slider is greyed out and the keys do nothing otherwise.
        public virtual bool SupportsBalance(int device) { return false; }
        public virtual void SetBalance(int device, int balance) { }

        // Whether that tuner's audio is muted, null if the source can't mute it with ToggleMute (no menu entry then).
        public virtual bool? IsMuted(int device) { return null; }

        // Whether that tuner's UDP stream is on, null if the source can't switch it with ToggleUdpStream (no menu entry then).
        public virtual bool? IsUdpStreaming(int device) { return null; }

        // Same as the UDP button of the tuner's Properties group (right click menu and the U key of the video).
        public virtual void ToggleUdpStream(int device) { }

        // Whether that tuner's UDP stream is a steady one (stays on when the signal is lost or the tuner is stopped), null if
        // the source has no UDP stream to make steady (no menu entry then). Same as "Steady stream" in the Main Settings.
        public virtual bool? IsSteadyStream(int device) { return null; }

        // Switches the steady stream on (the UDP stream is switched on too) or off (the UDP stream stays as it is).
        public virtual void SetSteadyStream(int device, bool steady) { }

        // Whether that tuner's TS recording is on, null if the source can't switch it with ToggleRecording (no menu entry then).
        public virtual bool? IsRecording(int device) { return null; }

        // Same as the REC button of the tuner's Properties group (right click menu and the Shift+R key of the video).
        public virtual void ToggleRecording(int device) { }

        public abstract Dictionary<string, string> GetSignalData(int device);

        public abstract void StartStreaming(int device);
        public abstract void StopStreaming(int device);

        // Stops that tuner's demodulator (issue #9 "Stop TS") - a new signal has to be tuned in
        // afterwards, like at startup. Only MiniTiouner/PicoTuner implement this so far; a no-op
        // default lets MainForm call it on every source without a type check.
        public virtual void StopTuner(int device) { }

        // Whether that tuner can be stopped with StopTuner (it has a "Stop TS" button); the other sources: false.
        public virtual bool CanStopTuner(int device) { return false; }

        // The button "TELE" of the tuner's Properties group (#341): MainForm shows or hides the station's text and tells the
        // source the state for the colour of the button.
        public event Action<int> StationTextButtonPressed;
        protected void RaiseStationTextButton(int device) { StationTextButtonPressed?.Invoke(device); }
        public virtual void SetStationTextState(int device, TeleState state) { }
        public abstract int GetVideoSourceCount();
        public abstract CircularBuffer GetVideoDataQueue(int device);
        public abstract void RegisterTSConsumer(int device, CircularBuffer ts_buffer_queue);

        public abstract void Close();

        // initialize returns how many video players it need
        public abstract int Initialize(VideoChangeCallback VideoChangeCB, Control Parent);

        public abstract void ConfigureVideoPlayers(List<OTMediaPlayer> MediaPlayers);

        public abstract void ConfigureTSRecorders(List<TSRecorder> TSRecorders);

        public abstract void ConfigureTSStreamers(List<TSUdpStreamer> TSStreamers);

        public abstract void ConfigureMediaPath(string MediaPath);
        public abstract bool DeviceConnected { get; }

        //public abstract byte SelectHardwareInterface(int hardware_interface);

        public abstract void OverrideDefaultMuted(bool Override);

        public abstract void UpdateFrequencyPresets(List<StoredFrequency> FrequencyPresets);

    }
}
