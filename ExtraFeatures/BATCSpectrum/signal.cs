// From https://github.com/m0dts/QO-100-WB-Live-Tune - Rob Swinbank

using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace opentuner
{
    class signal
    {

        public int beacon_strength = -1;

        // The spectrum does not come from the BATC server but from a bridge or an ADI Pluto (#215): everything below 10492.2 MHz is the
        // beacon whatever is seen of it, its level is read at a fixed place, and there is no overpower (the receiver is not linear),
        // unless OverpowerExternal is set (the ADI Pluto: a linear receiver that sees the whole beacon).
        // The BATC server keeps the original behaviour.
        public bool ExternalSource;
        public bool OverpowerExternal;
        // the source is the ADI Pluto: it has its own frequency correction, see FrequencyAt (#274)
        public bool AdiPluto;
        // the source is the spectrum of the WB SDR receiver (#334): flank centre like the ADI Pluto, but no correction of the ADI Pluto
        // (the calibration of the frequency is #325)
        public bool ReceiverSpectrum;

        // BATC, ADI Pluto and the WB SDR receiver: the frequency of a signal from its interpolated flanks, see FlankCentre (#274)
        private bool FineCentre => !ExternalSource || AdiPluto || ReceiverSpectrum;

        // another source: nothing known of the beacon and the signals of the old one
        public void ResetSignals()
        {
            lock (list_lock)
            {
                beacon_strength = -1;
                signals.Clear();
                signalsData.Clear();
            }
        }

        //struct for signal information
        public struct Sig
        {
            public int fft_start;
            public int fft_stop;
            public int fft_centre;
            public int fft_strength;
            public double frequency;
            public float sr;
            public string callsign;
            public bool overpower;
            public float dbb;
            public Sig(int _fft_start, int _fft_stop, int _fft_centre, int _fft_strength, double _frequency, float _sr, bool overpower, float _dbb)
            {
                this.fft_start = _fft_start;
                this.fft_stop = _fft_stop;
                this.fft_centre = _fft_centre;
                this.fft_strength = _fft_strength;
                this.frequency = _frequency;
                this.sr = _sr;
                this.callsign = "";
                this.overpower = overpower;
                this.dbb = _dbb;
            }

            public Sig(Sig old, string callsign)
            {
                this.fft_start = old.fft_start;
                this.fft_stop = old.fft_stop;
                this.fft_centre = old.fft_centre;
                this.fft_strength = old.fft_strength;
                this.frequency = old.frequency;
                this.sr = old.sr;
                this.callsign = callsign;
                this.overpower = old.overpower;
                this.dbb = old.dbb;
            }

            public Sig(Sig old, string callsign, float sr)
            {
                this.fft_start = old.fft_start;
                this.fft_stop = old.fft_stop;
                this.fft_centre = old.fft_centre;
                this.fft_strength = old.fft_strength;
                this.frequency = old.frequency;
                this.sr = sr;
                this.callsign = callsign;
                this.overpower = old.overpower;
                this.dbb = old.dbb;
            }


            public void updateCallsign(string callsign)
            {
                this.callsign = callsign;
            }

        }

        public Action<string> debug;


        Object list_lock;
        public List<Sig> signals = new List<Sig>();  //list of signals found: 
        public List<Sig> signalsData = new List<Sig>();
        double start_freq = 10490.5f;

        Random rnd = new Random();

        public signal(object _list_lock)
        {
            list_lock = _list_lock;
            //init nothing!


        }

        public bool diff_signals(Sig lastsig, Sig next)
        {
            // Log.Information(lastsig.frequency-next.frequency);
            float span;
            bool diff = true;
            if (lastsig.sr < 0.070 | next.sr < 0.070)
            {
                span = 0.01f;
            }
            else
            {
                span = 0.075f;
            }
            if (next.frequency > (lastsig.frequency - span) && next.frequency < (lastsig.frequency + span) && next.sr == lastsig.sr)      // +/- span, signal freq varies!
            {
                diff = false;
            }
            return diff;        //returns false if they are the same
        }

        public bool diff_signals(Sig sig, double frequency, float sr)
        {
            //debug(sig.frequency.ToString() + "," + frequency.ToString());
            // Log.Information(lastsig.frequency-next.frequency);
            float span;
            bool diff = true;
            if (sig.sr < 0.070 | sr < 0.070)
            {
                span = 0.01f;
            }
            else
            {
                span = 0.075f;
            }
            if (frequency > (sig.frequency - span) && frequency < (sig.frequency + span))      // +/- span, signal freq varies!
            {
                diff = false;
            }
            return diff;        //returns false if they are the same
        }

        public void updateSignalList()
        {
            // check current signal list
            //foreach (Sig s in signalsData.ToList())
            for (int x = 0; x < signalsData.Count; x++)
            {
                bool found = false;

                foreach (Sig sl in signals)
                {
                    if (diff_signals(signalsData[x], sl) == false) // same sig
                    {
                        signalsData[x] = new Sig(sl, signalsData[x].callsign);
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    //debug("Removing a signal");
                    signalsData.Remove(signalsData[x]);
                }
            }

            // check new signal list
            foreach (Sig s in signals)
            {
                bool found = false;

                foreach (Sig sl in signalsData)
                {
                    if (diff_signals(s, sl) == false) // same sig
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    //debug("Adding a signal");
                    signalsData.Add(s);
                }
            }




        }

        public void updateCurrentSignal(string callsign, double freq, float sr)
        {
            lock (list_lock)
            {
                for (int x = 0; x < signalsData.Count; x++)
                {
                    if (diff_signals(signalsData[x], freq, sr) == false)
                    {
                        //debug("found - updating callsign");
                        // keep the symbol rate of the BATC signal: a source reports a measured one (Longmynd 1.499 for 1.5), and
                        // updateSignalList compares the symbol rate exactly, so the signal would be new again with the next frame
                        // and lose its callsign
                        signalsData[x] = new Sig(signalsData[x], callsign);

                        break;
                    }
                }
            }
        }

        // ---- AutoTune: choosing the signal for a tuner ----------------------------------------------------------
        // The searches work on signalsData (kept over the frames, with the callsigns) and skip the signals the other
        // tuners are on. Frequency and symbol rate in MHz, like Sig.

        // Everything below 10492.2 MHz is the beacon A71A (10491.5 MHz, 1500 kS), whatever width is measured: a receiver that
        // does not cover the whole beacon (e.g. a receiver with a narrow passband, #215) sees only a part of it. The beacon is then
        // reported with its real frequency and symbol rate, so it can be tuned and gives the reference for dBb and overpower.
        private const double BeaconLimitMHz = 10492.2;       // below this frequency is the beacon (external sources)
        private const double BeaconLimitBatcMHz = 10492.0;   // the BATC server
        private const double BeaconMHz = 10491.5;
        private const float BeaconSymbolrateMHz = 1.5f;
        private const double BeaconMinWidthMHz = 0.2;        // a narrower bump below the limit is noise, not the (part of the) beacon
        // The level of the beacon (reference for dBb and overpower) is read at a fixed place on the flat top of the beacon, the mean of
        // the bins from 10491.90 to 10492.00 MHz, not from the detected signal: that is a part of the beacon only if the receiver does
        // not cover all of it, with the edge of the passband in it.
        private const double BeaconLevelFromMHz = 10491.90;
        private const double BeaconLevelToMHz = 10492.00;

        public struct TunedSignal
        {
            public int tuner;
            public double frequency;
            public float sr;

            public TunedSignal(int tuner, double frequency, float sr)
            {
                this.tuner = tuner;
                this.frequency = frequency;
                this.sr = sr;
            }
        }

        // The BATC server sends the bins 51 to 972 of an FFT of an AirSpy (10 MS/s, 1024 points, centre 745 MHz IF), so its raster is
        // known: value 461 is at 10495 MHz, 10/1024 MHz per value. The formula "10490.5 + (value + 1) / 922 * 9" (BATC web page) is
        // 4 to 12 kHz off from it.
        private const double BatcCentreValue = 461;
        private const double BatcCentreMHz = 10495.0;
        private const double BatcValueWidthMHz = 10.0 / 1024.0;

        // What is left between the frequency of a signal from its flanks and its real one, measured with own transmissions
        // (transmitter, LNB and receiver GPSDO referenced) on the channels 1, 25 and 27 (#274). In between the correction is
        // interpolated, outside it stays at the first / last value. The +1 kHz of BATC and the +2 kHz of the ADI Pluto on
        // channel 27 were the tilt of the transponder edge (#280), which FlankCentre now takes out itself (and for BATC the
        // edge of its receiver, see EqualizeBatcEdge); the table stays for later measurements.
        private static readonly double[] CorrectionAtMHz = { 10492.75, 10498.75, 10499.25 };
        private static readonly double[] BatcCorrectionKHz = { 0.0, 0.0, 0.0 };
        private static readonly double[] PlutoCorrectionKHz = { 0.0, 0.0, 0.0 };

        // The receiver of the BATC server falls off steeply above 10499.33 MHz (filter of the AirSpy at the edge of its band),
        // by 4 dB at 10499.45, much more than the transponder. The upper flank of a 333 kS signal on 10499.25 MHz lies in it,
        // so its centre came out 4.6 kHz too low (#280). The values there are raised by that loss before the signals are
        // measured; the drawn spectrum is not changed. The loss is the mean noise floor without signal, relative to 10499.29 ..
        // 10499.33 MHz, from 120 frames of 2026-12-03 and one of 2026-11-27 (units of the frame, values 905 to 917).
        private const int BatcEdgeFirstValue = 905;
        private static readonly int[] BatcEdgeLossUnits = { 151, 335, 281, 694, 1090, 1702, 2585, 3633, 4824, 6219, 7739, 9499, 11503 };

        private static UInt16[] EqualizeBatcEdge(UInt16[] fft_data)
        {
            if (fft_data.Length != 922)
                return fft_data;

            var equalized = (UInt16[])fft_data.Clone();
            for (int k = 0; k < BatcEdgeLossUnits.Length; k++)
            {
                int i = BatcEdgeFirstValue + k;
                equalized[i] = (UInt16)Math.Min(UInt16.MaxValue, fft_data[i] + BatcEdgeLossUnits[k]);
            }
            return equalized;
        }

        // Frequency in MHz of a place in the spectrum (position in the frame, fractions allowed). An external source builds its
        // frames with the formula itself, so it keeps it. BATC and ADI Pluto get their correction on top.
        public double FrequencyAt(double position, int length)
        {
            if (ExternalSource)
            {
                double frequency = start_freq + ((position + 1) / length) * 9.0;
                return AdiPluto ? Corrected(frequency, PlutoCorrectionKHz) : frequency;
            }

            return Corrected(BatcCentreMHz + (position - BatcCentreValue) * BatcValueWidthMHz, BatcCorrectionKHz);
        }

        private static double Corrected(double frequency, double[] correction_khz)
        {
            int next = 0;
            while (next < CorrectionAtMHz.Length && CorrectionAtMHz[next] < frequency)
                next++;

            double khz;
            if (next == 0)
                khz = correction_khz[0];
            else if (next == CorrectionAtMHz.Length)
                khz = correction_khz[next - 1];
            else
                khz = correction_khz[next - 1] + (correction_khz[next] - correction_khz[next - 1])
                      * (frequency - CorrectionAtMHz[next - 1]) / (CorrectionAtMHz[next] - CorrectionAtMHz[next - 1]);

            return frequency + khz / 1000.0;
        }

        public static bool IsBeacon(double frequency)
        {
            return frequency < BeaconLimitBatcMHz;     // external sources report the beacon as 10491.5 MHz, below this as well
        }

        // a signal AutoTune may tune: not the beacon if that is to be avoided, strong enough (no dBb yet = no beacon seen,
        // accepted) and not one of the signals the other tuners are on
        private bool IsCandidate(Sig s, List<TunedSignal> in_use, bool avoid_beacon, float threshold)
        {
            if (avoid_beacon && IsBeacon(s.frequency))
                return false;

            if (!float.IsNaN(s.dbb) && s.dbb < threshold)
                return false;

            foreach (TunedSignal t in in_use)
            {
                if (!diff_signals(s, t.frequency, t.sr))
                    return false;
            }

            return true;
        }

        // the tuned signal is gone from the spectrum (or it is the beacon and that is to be avoided)
        public bool SignalLost(double frequency, float sr, bool avoid_beacon)
        {
            if (avoid_beacon && IsBeacon(frequency))
                return true;

            lock (list_lock)
            {
                foreach (Sig s in signalsData)
                {
                    if (!diff_signals(s, frequency, sr))
                        return false;
                }
            }

            return true;
        }

        // the signal at this frequency again (the symbol rate may have been measured differently), not on another tuner
        public Sig FindSameSignal(double frequency, float sr, List<TunedSignal> in_use, bool avoid_beacon, float threshold)
        {
            lock (list_lock)
            {
                foreach (Sig s in signalsData)
                {
                    // the tolerance is that of the wider of the two rates: a signal that was tuned as 33 kS and is
                    // measured as 125 kS now is still the same
                    double tolerance = Math.Max(s.sr, sr) < 0.070f ? 0.01 : 0.075;

                    if (Math.Abs(s.frequency - frequency) < tolerance && IsCandidate(s, in_use, avoid_beacon, threshold))
                        return s;
                }
            }

            return new Sig();
        }

        // the strongest free signal (start of AutoTune)
        public Sig FindStrongestSignal(List<TunedSignal> in_use, bool avoid_beacon, float threshold)
        {
            Sig best = new Sig();

            lock (list_lock)
            {
                foreach (Sig s in signalsData)
                {
                    if (!IsCandidate(s, in_use, avoid_beacon, threshold))
                        continue;

                    if (best.frequency == 0 || s.fft_strength > best.fft_strength)
                        best = s;
                }
            }

            return best;
        }

        // the free signal nearest to the frequency, only one without callsign if only_new; never the signal at that frequency
        public Sig FindNearestSignal(double frequency, float sr, List<TunedSignal> in_use, bool avoid_beacon, float threshold, bool only_new)
        {
            Sig best = new Sig();

            lock (list_lock)
            {
                foreach (Sig s in signalsData)
                {
                    if (!IsCandidate(s, in_use, avoid_beacon, threshold))
                        continue;

                    if (frequency > 0 && !diff_signals(s, frequency, sr))
                        continue;

                    if (only_new && !string.IsNullOrEmpty(s.callsign))
                        continue;

                    if (best.frequency == 0 || Math.Abs(s.frequency - frequency) < Math.Abs(best.frequency - frequency))
                        best = s;
                }
            }

            return best;
        }

        // the next free signal above the frequency, from the bottom again after the last one (Auto Timed)
        public Sig FindNextTimedSignal(double frequency, float sr, List<TunedSignal> in_use, bool avoid_beacon, float threshold)
        {
            Sig next = new Sig();
            Sig lowest = new Sig();

            lock (list_lock)
            {
                foreach (Sig s in signalsData)
                {
                    if (!IsCandidate(s, in_use, avoid_beacon, threshold))
                        continue;

                    if (frequency > 0 && !diff_signals(s, frequency, sr))
                        continue;   // the signal it is on

                    if (lowest.frequency == 0 || s.frequency < lowest.frequency)
                        lowest = s;

                    if (s.frequency > frequency && (next.frequency == 0 || s.frequency < next.frequency))
                        next = s;
                }
            }

            return next.frequency > 0 ? next : lowest;
        }

        // A signal is overpowering when it is stronger than the beacon minus this many FFT units (0.75 * 3276.8 of 65536,
        // about -0.71 dBb, the original value, matches the QO-100 wideband web spectrum). Fixed by agreement. The
        // exception for signals up to 333 kS (8PSK and higher) is covered by the 0.4 MHz minimum width in isOverPower;
        // the modulation is not known here.
        public const float OverpowerLimitUnits = -0.75f * 3276.8f;

        private const float DbbUnitsPerDb = 65536.0f * 0.052778f;     // see CalcDbb

        // FFT value above which a signal is overpowering (see isOverPower), 0 without beacon
        public int OverpowerLimit
        {
            get { return beacon_strength > 0 ? beacon_strength + Convert.ToInt32(OverpowerLimitUnits) : 0; }
        }

        // Signal strength in dB relative to the beacon (dBb), NaN as long as no beacon has been seen.
        // Formula by DL1RF, the QO-100 wideband web site's calculation without its canvas height:
        // a 15 dB window spans ((7/8) - (1/12)) of the height, i.e. 0.052778 per dB at height 1.
        public float CalcDbb(int strength_signal)
        {
            if (beacon_strength <= 0)
                return float.NaN;

            return (strength_signal - beacon_strength) / 65536.0f / 0.052778f;
        }

        public bool isOverPower(int beacon_strength, int signal_strength, float signal_bw)
        {
            // no beacon seen (-1) or none at the moment (0): nothing is overpowering; not with an external source either,
            // except the ADI Pluto
            if (beacon_strength > 0 && (!ExternalSource || OverpowerExternal))
            {
                if (signal_bw < 0.4)
                {
                    return false;
                }

                if (signal_strength > beacon_strength + OverpowerLimitUnits)
                {
                    return true;
                }
            }

            return false;
        }

        public List<Sig> detect_signals(UInt16[] fft_data)
        {
            if (!ExternalSource)
                fft_data = EqualizeBatcEdge(fft_data);

            lock (list_lock)
            {
                signals.Clear();
                int i;

                int noise_level = 11000;
                int signal_threshold = SignalThresholdUnits;

                // external source: beacon level from the fixed place; below the signal threshold there is no beacon (no dBb, no overpower)
                if (ExternalSource)
                {
                    int first_bin = Math.Max(0, (int)Math.Round((BeaconLevelFromMHz - start_freq) / 9.0 * fft_data.Length - 1));
                    int last_bin = Math.Min(fft_data.Length - 1, (int)Math.Round((BeaconLevelToMHz - start_freq) / 9.0 * fft_data.Length - 1));
                    double beacon_sum = 0;
                    for (int b = first_bin; b <= last_bin; b++)
                        beacon_sum += fft_data[b];
                    double beacon_level = last_bin >= first_bin ? beacon_sum / (last_bin - first_bin + 1) : 0;
                    beacon_strength = beacon_level > signal_threshold ? (int)beacon_level : -1;
                }

                Boolean in_signal = false;
                int start_signal = 0;

                for (i = 2; i < fft_data.Length; i++)
                {
                    if (!in_signal)
                    {
                        if ((fft_data[i] + fft_data[i - 1] + fft_data[i - 2]) / 3.0 > signal_threshold)
                        {
                            in_signal = true;
                            start_signal = i;

                        }
                    }
                    else /* in_signal == true */
                    {
                        if ((fft_data[i] + fft_data[i - 1] + fft_data[i - 2]) / 3.0 < signal_threshold)
                        {
                            in_signal = false;

                            // two signals close together (333 kS 0.5 MHz apart) do not fall below the threshold between
                            // them: the range is split at every deep valley, each part is a signal of its own (#280)
                            var cuts = new List<int>();
                            FindValleys(fft_data, start_signal, i, cuts);
                            cuts.Sort();

                            int part_start = start_signal;
                            for (int c = 0; c <= cuts.Count; c++)
                            {
                                int part_end = c < cuts.Count ? cuts[c] : i;
                                // the flanks of a part are not looked for beyond a valley (that is the neighbour)
                                int limit_lo = c > 0 ? part_start : 0;
                                int limit_hi = c < cuts.Count ? part_end : fft_data.Length - 1;
                                MeasureSignal(fft_data, part_start, part_end, noise_level, limit_lo, limit_hi);
                                part_start = part_end;
                            }
                        }
                    }
                }
                AgeWidthTracks();
                updateSignalList();

            }
            return signals;
        }

        // ---- Signals close together (#280) ----------------------------------------------------------------------
        // A valley splits a range when it lies at least ValleyDb below the highest values on both sides of it (the lower
        // of the two), and both parts are at least MinPartValues wide. The ripple on the top of a wide signal is about
        // 1 dB, the valley between two 333 kS signals 0.5 MHz apart several dB.
        private const double ValleyDb = 3.0;
        private const int MinPartValues = 4;            // 39 kHz, about the top of the narrowest signals

        // the places in [start, stop] where the range is split, added to cuts (not sorted)
        private static void FindValleys(UInt16[] fft, int start, int stop, List<int> cuts)
        {
            int n = stop - start + 1;
            if (n < 2 * MinPartValues + 1)
                return;

            // mean of three values, so a single low value of the noise is no valley
            var mean = new double[n];
            for (int k = 0; k < n; k++)
            {
                int i = start + k;
                mean[k] = (fft[Math.Max(start, i - 1)] + fft[i] + fft[Math.Min(stop, i + 1)]) / 3.0;
            }

            var left_max = new double[n];
            var right_max = new double[n];
            left_max[0] = mean[0];
            for (int k = 1; k < n; k++)
                left_max[k] = Math.Max(left_max[k - 1], mean[k]);
            right_max[n - 1] = mean[n - 1];
            for (int k = n - 2; k >= 0; k--)
                right_max[k] = Math.Max(right_max[k + 1], mean[k]);

            int best = -1;
            double best_depth = 0;
            for (int k = MinPartValues; k <= n - 1 - MinPartValues; k++)
            {
                double depth = Math.Min(left_max[k], right_max[k]) - mean[k];
                if (depth > best_depth)
                {
                    best_depth = depth;
                    best = k;
                }
            }

            if (best < 0 || best_depth < ValleyDb * DbbUnitsPerDb)
                return;

            int cut = start + best;
            cuts.Add(cut);
            FindValleys(fft, start, cut, cuts);
            FindValleys(fft, cut, stop, cuts);
        }

        // One signal in the values [start_signal, end_signal]; its flanks are only looked for within [limit_lo, limit_hi].
        private void MeasureSignal(UInt16[] fft_data, int start_signal, int end_signal, int noise_level, int limit_lo, int limit_hi)
        {
            int j;
            int acc = 0;
            int acc_i = 0;

            for (j = Convert.ToInt16(start_signal + (0.3 * (end_signal - start_signal))) | 0; j < start_signal + (0.8 * (end_signal - start_signal)); j++)
            {
                acc = acc + fft_data[j];
                acc_i = acc_i + 1;
            }
            if (acc_i == 0)
                return;

            int strength_signal = acc / acc_i;

            /* Find real start of top of signal */
            for (j = start_signal; j < end_signal && (fft_data[j] - noise_level) < 0.75 * (strength_signal - noise_level); j++)
            {
                start_signal = j;
            }

            /* Find real end of the top of signal */
            for (j = end_signal; j > start_signal && (fft_data[j] - noise_level) < 0.75 * (strength_signal - noise_level); j--)
            {
                end_signal = j;
            }
            float mid_signal = Convert.ToSingle(start_signal + ((end_signal - start_signal) / 2.0));

            double signal_freq = FrequencyAt(mid_signal, fft_data.Length);

            // narrow signals: half-power width in linear power, averaged over the frames;
            // everything wider keeps the old measure (plenty of bins there)
            // a top that is already wider than a narrow signal can be is never measured as one (#279)
            double top_width_mhz = (end_signal - start_signal) * (9.0 / fft_data.Length);
            float narrow_sr = top_width_mhz > NarrowMaxTopWidthMHz
                ? -1f
                : NarrowSymbolrate(signal_freq, MeasureFwhmMHz(fft_data, start_signal - 5, end_signal + 5));
            float signal_bw = narrow_sr >= 0f
                ? narrow_sr
                : WideSymbolrate(signal_freq, (end_signal - start_signal) * (9.0 / (fft_data.Length)));

            // Exclude signals in beacon band
            if (signal_bw < 0.019) // 20 kS is the smallest rate (0.020f is slightly below the double 0.020)
                return;

            if (!ExternalSource && signal_freq < BeaconLimitBatcMHz && signal_bw > 1.0)
            {
                // the BATC server: the beacon is what is wider than 1 MS below 10492 MHz (the limit was
                // written in kHz, so every signal wider than 1 MS was taken as the beacon, #280)
                beacon_strength = strength_signal;
                // the beacon has its nominal frequency: its measured centre does not fit the other signals (#274)
                double shown_freq = IsBeacon(signal_freq) ? BeaconMHz : signal_freq;
                signals.Add(new Sig(start_signal, end_signal, Convert.ToInt32(mid_signal), strength_signal / 255, shown_freq, signal_bw, false, float.NaN));
            }
            else if (ExternalSource && signal_freq < BeaconLimitMHz)
            {
                // the beacon, or the part of it the receiver sees
                if (signal_bw >= BeaconMinWidthMHz)
                {
                    int beacon_centre = Math.Clamp((int)Math.Round((BeaconMHz - start_freq) / 9.0 * fft_data.Length - 1), 0, fft_data.Length - 1);
                    signals.Add(new Sig(start_signal, end_signal, beacon_centre, strength_signal / 255, BeaconMHz, BeaconSymbolrateMHz, false, float.NaN));
                }
            }
            else
            {
                bool overpower = isOverPower(beacon_strength, strength_signal, signal_bw);

                double shown_freq = signal_freq;
                if (FineCentre)
                {
                    double centre = FlankCentre(fft_data, start_signal, end_signal, noise_level, limit_lo, limit_hi);
                    // far from the middle of the edges: not one symmetric signal, the middle stays
                    // the middle of the edges above moves with the tilt of a wide signal as well, so the
                    // allowed distance grows with the width (#280)
                    double max_shift = Math.Max(MaxCentreShift, MaxCentreShiftOfWidth * (end_signal - start_signal));
                    if (!double.IsNaN(centre) && Math.Abs(centre - mid_signal) <= max_shift)
                        shown_freq = SmoothedCentre(FrequencyAt(centre, fft_data.Length));
                }

                signals.Add(new Sig(start_signal, end_signal, Convert.ToInt32(mid_signal), strength_signal / 255, shown_freq, signal_bw, overpower, CalcDbb(strength_signal)));
            }
        }

        // ---- Narrow signals (20 .. ~125 kS) ---------------------------------------------------------------
        // The FFT bins are 9.76 kHz wide, so a narrow signal is only a handful of bins. The old measure (75 % of the
        // peak of the log data, whole bins) gave e.g. 49 kHz for a 33 kS signal and one bucket "35" for everything
        // between 22 and 65 kHz. The spectrum values are 1/4096 dB (65535 = 16 dB), so they are converted back to
        // linear power, the noise is subtracted and the half-power width (FWHM) is measured with sub-bin
        // interpolation. That width does not depend on the level (measured on the live QO-100 downlink at
        // 8.5 .. 15 dB) and follows FWHM = sqrt(SR^2 + 10.7^2) kHz: 20 kS -> 23.1, 25 kS -> 27.1, 33 kS -> 34.7,
        // 66 kS -> 67.8 kHz measured. The width is averaged over the last frames of each signal.
        private const double FftUnitsPerDb = 4096.0;
        private const int SignalThresholdUnits = 16000;  // a value above this belongs to a signal (detect_signals)
        // the top (75 % of the level) of a 125 kS signal is about 0.1 MHz wide, of a 250 kS signal 0.2 MHz and more
        private const double NarrowMaxTopWidthMHz = 0.17;
        private const double TrackMatchMHz = 0.015;      // same signal if the frequency differs by less
        private const double WidthSmoothing = 0.25;      // exponential average over the frames
        private const double ClassHysteresisMHz = 0.0006; // a class only changes when the width is this far over the border
        private const int TrackMaxMissed = 40;           // frames a signal may be missing before its average is dropped
        private const double WideTrackMatchMHz = 0.05;   // wide signals: the edges (and so the centre) move more
        private const double WideHysteresisMHz = 0.012;  // about one FFT bin: a class only changes when the width is this far over the border

        private class WidthTrack
        {
            public double freq;
            public double width;
            public float cls;
            public bool seen;
            public int missed;
        }

        private readonly List<WidthTrack> width_tracks = new List<WidthTrack>();
        private readonly List<WidthTrack> wide_tracks = new List<WidthTrack>();

        private static double FftToLinear(double fft_value)
        {
            return Math.Pow(10.0, fft_value / FftUnitsPerDb / 10.0);
        }

        // Half-power width in MHz of the signal in bins [first, last] (padded by the caller), 0 if it cannot be
        // measured. The noise floor is the median of the bins on both sides of the signal that are below the signal
        // threshold: with signals 0.5 MHz apart the neighbours lie in that range, and their level as noise left only
        // the ripple of the top, which measured as 20 .. 33 kS or as no signal at all (#279).
        private static double MeasureFwhmMHz(UInt16[] fft, int first, int last)
        {
            first = Math.Max(1, first);
            last = Math.Min(fft.Length - 2, last);
            if (last - first < 2)
                return 0;

            var noise_samples = new List<double>();
            for (int i = Math.Max(0, first - 45); i <= first - 8; i++)
                if (fft[i] < SignalThresholdUnits)
                    noise_samples.Add(fft[i]);
            for (int i = last + 8; i <= Math.Min(fft.Length - 1, last + 45); i++)
                if (fft[i] < SignalThresholdUnits)
                    noise_samples.Add(fft[i]);

            double noise_units = 11500; // typical floor if there is nothing to measure it on
            if (noise_samples.Count >= 6)
            {
                noise_samples.Sort();
                noise_units = noise_samples[noise_samples.Count / 2];
            }

            double noise_linear = FftToLinear(noise_units);
            int count = last - first + 1;
            var power = new double[count];
            int peak = 0;
            for (int i = 0; i < count; i++)
            {
                power[i] = Math.Max(0, FftToLinear(fft[first + i]) - noise_linear);
                if (power[i] > power[peak])
                    peak = i;
            }

            if (power[peak] <= 0)
                return 0;

            double level = 0.5 * power[peak];

            int left = peak;
            while (left > 0 && power[left] >= level)
                left--;
            int right = peak;
            while (right < count - 1 && power[right] >= level)
                right++;

            // the window must be wide enough that the signal falls below half power on both sides
            if (power[left] >= level || power[right] >= level)
                return 0;

            double left_edge = left + (level - power[left]) / (power[left + 1] - power[left]);
            double right_edge = right - (level - power[right]) / (power[right - 1] - power[right]);

            return (right_edge - left_edge) * (9.0 / fft.Length);
        }

        // Symbol rate in MHz for a half-power width in MHz: 0 = too narrow to be a signal, -1 = not a narrow signal
        // (use the old measure). The borders are half way between the expected widths sqrt(SR^2 + 10.7^2).
        private static float ClassifyNarrow(double fwhm_mhz)
        {
            if (fwhm_mhz < 0.0170) return 0f;
            if (fwhm_mhz < 0.0250) return 0.020f;
            if (fwhm_mhz < 0.0309) return 0.025f;
            if (fwhm_mhz < 0.0508) return 0.033f;
            if (fwhm_mhz < 0.0966) return 0.066f;
            if (fwhm_mhz < 0.1870) return 0.125f;
            return -1f;
        }

        // Smoothed narrow symbol rate of the signal at signal_freq (MHz), -1 if it is not narrow.
        private float NarrowSymbolrate(double signal_freq, double fwhm_mhz)
        {
            // not measurable (0) or wide: the caller uses the old measure
            if (fwhm_mhz <= 0 || ClassifyNarrow(fwhm_mhz) < 0)
                return -1f;

            WidthTrack track = null;
            double best = TrackMatchMHz;
            foreach (var candidate in width_tracks)
            {
                double distance = Math.Abs(candidate.freq - signal_freq);
                if (distance < best)
                {
                    best = distance;
                    track = candidate;
                }
            }

            if (track == null)
            {
                track = new WidthTrack { freq = signal_freq, width = fwhm_mhz, cls = ClassifyNarrow(fwhm_mhz) };
                width_tracks.Add(track);
            }
            else
            {
                track.freq = signal_freq;
                track.width = track.width * (1.0 - WidthSmoothing) + fwhm_mhz * WidthSmoothing;

                // hysteresis: keep the class while the width is still inside its band +- margin
                float low = ClassifyNarrow(track.width - ClassHysteresisMHz);
                float high = ClassifyNarrow(track.width + ClassHysteresisMHz);
                if (track.cls != low && track.cls != high)
                    track.cls = ClassifyNarrow(track.width);
            }

            track.seen = true;
            return track.cls;
        }

        // Wide signals (old measure, whole bins): the width is averaged over the frames and the class has a
        // hysteresis, else a signal near a class border flips between two symbol rates with every frame.
        private float WideSymbolrate(double signal_freq, double width_mhz)
        {
            WidthTrack track = null;
            double best = WideTrackMatchMHz;
            foreach (var candidate in wide_tracks)
            {
                double distance = Math.Abs(candidate.freq - signal_freq);
                if (distance < best)
                {
                    best = distance;
                    track = candidate;
                }
            }

            if (track == null)
            {
                track = new WidthTrack { freq = signal_freq, width = width_mhz, cls = align_symbolrate((float)width_mhz) };
                wide_tracks.Add(track);
            }
            else
            {
                track.freq = signal_freq;
                track.width = track.width * (1.0 - WidthSmoothing) + width_mhz * WidthSmoothing;

                float low = align_symbolrate((float)(track.width - WideHysteresisMHz));
                float high = align_symbolrate((float)(track.width + WideHysteresisMHz));
                if (track.cls != low && track.cls != high)
                    track.cls = align_symbolrate((float)track.width);
            }

            track.seen = true;
            return track.cls;
        }

        // ---- Centre of a signal from its flanks (BATC and ADI Pluto, #274) ------------------------------------
        // The edges used above are whole values, so their middle moves in steps of half a value (4.9 kHz).
        private const double MaxCentreShift = 2.0;       // in values
        private const double MaxCentreShiftOfWidth = 0.1; // of the width of the top, for wide signals
        private const int WideFromValues = 8;
        private const double MaxTiltDbPerValue = 0.3;    // about 3 dB per 100 kHz; more is not a tilt but a second signal or a hump
        private const double MaxTiltResidualDb = 0.3;    // rms distance of the top from the line; real tops: 0.01 .. 0.1 dB
        private readonly List<WidthTrack> centre_tracks = new List<WidthTrack>();     // only freq is used

        // Place in the frame (fraction of a value) half way between the points where the two flanks of the signal
        // [start, stop] cross half of its power, interpolated between the values. NaN if there are no such points.
        // Near the upper edge of the transponder the downlink falls by about 0.7 dB per 100 kHz, so the top of a
        // wide signal is tilted: half of its mean power is then reached too early on the lower flank and too late on
        // the upper one, and the centre comes out too low (6 to 7 kHz for 333 kS on 10499.25 MHz, #280). The tilt is
        // a factor on the whole signal, so a straight line (in dB) is fitted through the middle of the top and the
        // power is divided by it before the flanks are measured. A flat top gives the same result as before, and so does a
        // top that is not a straight line (ripple, hump).
        // The flanks are only looked for within [limit_lo, limit_hi]: beyond a valley to a neighbour (#280) lies the neighbour.
        private static double FlankCentre(UInt16[] fft, int start, int stop, int noise_units, int limit_lo, int limit_hi)
        {
            start = Math.Max(0, start);
            stop = Math.Min(fft.Length - 1, stop);
            if (stop <= start)
                return double.NaN;

            double RawPower(int i) => Math.Max(0, Math.Pow(10.0, (fft[i] - noise_units) / DbbUnitsPerDb / 10.0) - 1);

            // tilt of the top in dB per value (0 = flat), and its level at the middle of the signal
            double slope_db = 0;
            double middle = (start + stop) / 2.0;
            if (stop - start >= WideFromValues)
            {
                int first = start + (int)(0.3 * (stop - start));
                int last = start + (int)(0.7 * (stop - start));
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                int n = 0;
                for (int i = first; i <= last; i++)
                {
                    double p = RawPower(i);
                    if (p <= 0)
                        continue;
                    double x = i - middle;
                    double y = 10.0 * Math.Log10(p);
                    sx += x; sy += y; sxx += x * x; sxy += x * y;
                    n++;
                }
                double d = n * sxx - sx * sx;
                if (n >= 4 && d > 0)
                {
                    double slope = (n * sxy - sx * sy) / d;
                    double offset = (sy - slope * sx) / n;

                    // only a top that really is a straight line is a tilt: a wide signal can have a ripple or a hump from
                    // the PA or the antenna (SWR), and a part of a ripple seen as a tilt moves the centre by up to 28 kHz
                    double sum_sq = 0;
                    for (int i = first; i <= last; i++)
                    {
                        double p = RawPower(i);
                        if (p <= 0)
                            continue;
                        double r = 10.0 * Math.Log10(p) - (offset + slope * (i - middle));
                        sum_sq += r * r;
                    }
                    if (Math.Sqrt(sum_sq / n) <= MaxTiltResidualDb)
                        slope_db = Math.Clamp(slope, -MaxTiltDbPerValue, MaxTiltDbPerValue);
                }
            }

            double Power(int i) => RawPower(i) / Math.Pow(10.0, slope_db * (i - middle) / 10.0);

            int peak = start;
            for (int i = start + 1; i <= stop; i++)
                if (fft[i] > fft[peak])
                    peak = i;

            // the top: of a wide signal the mean of its middle, of a narrow one its peak
            double top = Power(peak);
            if (stop - start >= WideFromValues)
            {
                int first = start + (int)(0.3 * (stop - start));
                int last = start + (int)(0.7 * (stop - start));
                double sum = 0;
                for (int i = first; i <= last; i++)
                    sum += Power(i);
                top = sum / (last - first + 1);
            }

            double level = 0.5 * top;
            if (level <= 0)
                return double.NaN;

            int left = peak;
            limit_lo = Math.Max(0, limit_lo);
            limit_hi = Math.Min(fft.Length - 1, limit_hi);
            while (left > limit_lo && Power(left) >= level)
                left--;
            int right = peak;
            while (right < limit_hi && Power(right) >= level)
                right++;
            if (Power(left) >= level || Power(right) >= level)
                return double.NaN;

            double left_edge = left + (level - Power(left)) / (Power(left + 1) - Power(left));
            double right_edge = right - (level - Power(right)) / (Power(right - 1) - Power(right));
            return (left_edge + right_edge) / 2.0;
        }

        // the frequency of a signal averaged over the frames, so the label stands still
        private double SmoothedCentre(double frequency)
        {
            WidthTrack track = null;
            double best = TrackMatchMHz;
            foreach (var candidate in centre_tracks)
            {
                double distance = Math.Abs(candidate.freq - frequency);
                if (distance < best)
                {
                    best = distance;
                    track = candidate;
                }
            }

            if (track == null)
            {
                track = new WidthTrack { freq = frequency };
                centre_tracks.Add(track);
            }
            else
            {
                track.freq += WidthSmoothing * (frequency - track.freq);
            }

            track.seen = true;
            return track.freq;
        }

        // Called once per frame after all signals were measured: forget signals that are gone.
        private void AgeWidthTracks()
        {
            AgeTracks(width_tracks);
            AgeTracks(wide_tracks);
            AgeTracks(centre_tracks);
        }

        private static void AgeTracks(List<WidthTrack> tracks)
        {
            for (int i = tracks.Count - 1; i >= 0; i--)
            {
                WidthTrack track = tracks[i];

                if (track.seen)
                {
                    track.missed = 0;
                }
                else if (++track.missed > TrackMaxMissed)
                {
                    tracks.RemoveAt(i);
                    continue;
                }

                track.seen = false;
            }
        }

        public float align_symbolrate(float width)
        {
            if (width < 0.022)
            {
                return 0;
            }
            else if (width < 0.065)
            {
                return 0.035f;
            }
            else if (width < 0.086)
            {
                return 0.066f;
            }
            else if (width < 0.195)
            {
                return 0.125f;
            }
            else if (width < 0.277)
            {
                return 0.250f;
            }
            else if (width < 0.388)
            {
                return 0.333f;
            }
            else if (width < 0.700)
            {
                return 0.500f;
            }
            else if (width < 1.2)
            {
                return 1.000f;
            }
            else if (width < 1.6)
            {
                return 1.500f;
            }
            else if (width < 2.2)
            {
                return 2.000f;
            }
            else
            {
                return Convert.ToSingle(Math.Round(width * 5) / 5.0);
            }
        }
    }
}
