namespace opentuner.ExtraFeatures.BATCSpectrum
{
    // Settings of the BATC spectrum, stored in settings\spectrumSettings.json. AutoTune design and the settings window
    // after DL1RF's version (upstream tomvdb/open_tuner#105).
    public class BATCSpectrumSettings
    {
        public const int ModeManual = 0;
        public const int ModeAutoHold = 1;      // stay on the signal, go to the nearest one after it was lost for the hold time
        public const int ModeAutoNextNew = 2;   // like hold, and after the timed interval to the nearest signal without callsign
        public const int ModeAutoTimed = 3;     // to the next signal (ascending frequency) after the timed interval

        // per tuner (RX 1 to 4)
        public int[] tuneMode = { ModeManual, ModeManual, ModeManual, ModeManual };
        public bool[] avoidBeacon = { true, true, true, true };

        // only signals at least this strong relative to the beacon (dBb) are tuned by AutoTune
        public float threshold = -6.0f;

        public int autoHoldTimeValue = 5;       // seconds
        public int autoTuneTimeValue = 30;      // seconds

        // 0 classic, 1 classic + line, 2 box from top to line, 3 box from line to bottom, 4 line
        public int overPowerIndicatorLayout = 0;

        // ---- the source of the spectrum (#215) ----------------------------------------------------------------------
        // 0 = the BATC server, 2 = other bridge (URL, e.g. on a Pi), 3 = ADI Pluto (OpenTuner reads an AD9361/AD9363/AD9364 over libiio
        // and calculates the spectrum). 1 is free (the former PlutoSky R2 source, taken out in #220; a saved 1 is read as the BATC server).
        // spectrumSetup is the setup OpenTuner starts with, spectrumFallback (-1 = none, else 0, 2 or 3) the one it switches to when the first
        // gives no spectrum for a while. A right click on the source name in the spectrum chooses a setup for the running session only.
        public int spectrumSetup = 0;
        public int spectrumFallback = -1;
        public const string UrlPlaceholder = "ws://<rpi-ip>:8096/wb/fft";
        public string spectrumUrl = UrlPlaceholder;    // other bridge: the placeholder shows that an address has to be entered

        // true when a real address is there (not empty, the placeholder with its <...> not replaced)
        public static bool UrlIsSet(string url)
        {
            return !string.IsNullOrWhiteSpace(url) && url.IndexOf('<') < 0;
        }

        // ---- the ADI Pluto (setup 3, libiio) ----
        // The view is given in QO-100 frequencies (RF): the receiver LO of the Pluto is the view minus the LNB LO. The LO comes from the
        // Source Settings of the connected source (Freq Offset of tuner 1) unless spectrumLnbLoMhz is set.
        public double spectrumViewMhz = 10496.0;                        // RF frequency in the middle of the view
        public double spectrumLnbLoMhz = 0;                             // 0 = from the source (9360 if none is connected)
        public const string IioUriPlaceholder = "ip:<pluto-ip>";
        public string iioUri = IioUriPlaceholder;                       // libiio URI: ip:192.168.6.1, usb:...; empty and the placeholder = not set

        // an address that was entered: not empty and not the placeholder (nor anything with <...> in it)
        public static bool IioUriIsSet(string uri)
        {
            return !string.IsNullOrWhiteSpace(uri) && uri.Trim() != IioUriPlaceholder && uri.IndexOf('<') < 0;
        }
        public double iioAverageSeconds = 1.0;                          // smoothing: time constant of the average of the spectrum over time (0 to 10 s, 0 = off)
        public double iioBlocksPerSecond = 60;                          // how often the device is read, 2 to 60 (4 ms of signal and 262 KB over the link each)
        public int iioSmoothBins = 0;                                   // smoothing: passes of [1 2 1] over the neighbouring bins (0 to 5, 0 = off; 2 = 1 4 6 4 1)
        public bool iioShowDbb = true;                                  // show dBb (level relative to the beacon) with this source
        public double iioGainDb = 20;                                   // manual gain of the receiver
        public double iioSampleRateMhz = 16;                            // sampling rate; 16 MS/s with 16 MHz bandwidth is flat over the 9 MHz of the band
        public double iioBandwidthMhz = 16;                             // RF bandwidth of the receiver

        // Vertical range of the spectrum in dB above the noise floor: the floor stays where it is, the signals get more room with a
        // smaller value. The default shows the same as before.
        public const double RangeDefaultDb = 15.0;
        public double rangeDb = RangeDefaultDb;                         // the BATC server

        // The range of the other sources (#241). The Pluto shows the signals higher than the BATC server at the same range, so its default is larger.
        public const double RangeIioDefaultDb = 16.4;
        public double rangeIioDb = RangeIioDefaultDb;
        public const double RangeBridgeDefaultDb = 17.0;
        public double rangeBridgeDb = RangeBridgeDefaultDb;

        // Whether the ADI Pluto and the other bridge are used (#242): they are offered in the lists of the settings and in the right click menu.
        // null = not set yet (a file from before): used if it is the start or the fallback, or if an address is entered.
        public bool? useIio = null;
        public bool? useBridge = null;

        public bool IsIioEnabled()
        {
            return useIio ?? (spectrumSetup == SpectrumSetup.IioDevice || spectrumFallback == SpectrumSetup.IioDevice || IioUriIsSet(iioUri));
        }

        public bool IsBridgeEnabled()
        {
            return useBridge ?? (spectrumSetup == SpectrumSetup.OtherBridge || spectrumFallback == SpectrumSetup.OtherBridge || UrlIsSet(spectrumUrl));
        }

        public bool IsSetupEnabled(int mode)
        {
            if (mode == SpectrumSetup.Receiver)
                return SpectrumSetup.ReceiverAvailable;
            return mode == SpectrumSetup.IioDevice ? IsIioEnabled() : mode == SpectrumSetup.OtherBridge ? IsBridgeEnabled() : true;
        }

        // the range of the source that is shown (0 or a nonsense value in the file: the default of the source)
        public double RangeFor(int setup_mode)
        {
            if (setup_mode == SpectrumSetup.IioDevice || setup_mode == SpectrumSetup.Receiver)
                return rangeIioDb >= 1 ? rangeIioDb : RangeIioDefaultDb;
            if (setup_mode == SpectrumSetup.OtherBridge)
                return rangeBridgeDb >= 1 ? rangeBridgeDb : RangeBridgeDefaultDb;
            return rangeDb >= 1 ? rangeDb : RangeDefaultDb;
        }

        public SpectrumSetup BuildSetup(int mode)
        {
            return new SpectrumSetup
            {
                Mode = IsKnownSetup(mode) ? mode : SpectrumSetup.Default,
                Url = spectrumUrl ?? "",
                ViewMHz = spectrumViewMhz,
                LnbLoMHz = spectrumLnbLoMhz,
                IioUri = IioUriIsSet(iioUri) ? iioUri.Trim() : "",      // the placeholder never reaches the feed
                IioAverageSeconds = iioAverageSeconds,
                IioBlocksPerSecond = iioBlocksPerSecond,
                IioSmoothBins = System.Math.Max(0, System.Math.Min(5, iioSmoothBins)),
                IioShowDbb = iioShowDbb,
                IioGainDb = iioGainDb,
                IioSampleRateMHz = iioSampleRateMhz,
                IioBandwidthMHz = iioBandwidthMhz
            };
        }

        // the setup to fall back to, null = none
        public SpectrumSetup BuildFallback()
        {
            return IsKnownSetup(spectrumFallback) ? BuildSetup(spectrumFallback) : null;
        }

        // the numbers of the setups there are (1 was the PlutoSky R2 and is free)
        public static bool IsKnownSetup(int mode)
        {
            return mode == SpectrumSetup.Default || mode == SpectrumSetup.OtherBridge || mode == SpectrumSetup.IioDevice || mode == SpectrumSetup.Receiver;
        }
    }
}
