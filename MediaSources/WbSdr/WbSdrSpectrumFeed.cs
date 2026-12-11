// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 DH1RK
// Additional attribution term under section 7(b) of the GNU GPL v3: see ADDITIONAL-TERMS.md in this folder.

using Serilog;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace opentuner.MediaSources.WbSdr
{
    // The spectrum of the WB SDR receiver for the spectrum display (#334, setup "Receiver"). The receiver has the spectrum of the whole
    // capture anyway (the samples are fetched once from the radio and divided among the tuners); this feed takes it from there instead of
    // opening a second connection to the radio. Rate and centre are always those of the receiver. IioSpectrumProcessor makes the 922 values
    // of the BATC format from it, the same way as for the ADI Pluto.
    class WbSdrSpectrumFeed : SpectrumFeed
    {
        const double FrameIntervalMs = 250;     // a picture four times a second
        const int PollMs = 33;                  // the spectrum of the receiver is fetched about 30 times a second and averaged over time

        private readonly Func<float[], int> get_spectrum;
        private readonly double sample_rate_mhz, center_if_mhz, lnb_lo_mhz, average_seconds;
        private readonly int smooth_bins;

        private readonly object run_lock = new object();
        private CancellationTokenSource cts;
        private volatile string problem;

        public WbSdrSpectrumFeed(Func<float[], int> get_spectrum, double sample_rate_mhz, double center_if_mhz, double lnb_lo_mhz, double average_seconds, int smooth_bins)
        {
            this.get_spectrum = get_spectrum;
            this.sample_rate_mhz = sample_rate_mhz;
            this.center_if_mhz = center_if_mhz;
            this.lnb_lo_mhz = lnb_lo_mhz;
            this.average_seconds = average_seconds;
            this.smooth_bins = smooth_bins;
        }

        public override string Description => "WB SDR receiver" + (problem != null ? ": " + problem : "");

        public override void start()
        {
            lock (run_lock)
            {
                if (cts != null)
                    return;     // running

                cts = new CancellationTokenSource();
                var token = cts.Token;
                Log.Information("Receiver spectrum: start, " + sample_rate_mhz.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " MS/s, centre "
                                + center_if_mhz.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " MHz (IF)");
                Task.Run(() => RunLoop(token));
            }
        }

        // the watchdog of BATCSpectrum calls this when no data comes any more; only while connected
        public override void stop()
        {
            if (connected)
                Cancel();
        }

        public override void Shutdown()
        {
            Cancel();
        }

        private void Cancel()
        {
            bool was_connected;
            lock (run_lock)
            {
                cts?.Cancel();
                cts = null;
                was_connected = connected;
                connected = false;
            }
            if (was_connected)
                RaiseConnectionStatusChanged(false);
        }

        private void RunLoop(CancellationToken ct)
        {
            var processor = new IioSpectrumProcessor(OtSdrNative.SpectrumBins, sample_rate_mhz * 1e6, center_if_mhz, lnb_lo_mhz, 7, average_seconds, false) { SmoothBins = smooth_bins };
            var db = new float[OtSdrNative.SpectrumBins];
            var clock = Stopwatch.StartNew();
            double next_delivery_ms = FrameIntervalMs;
            bool have_data = false;
            bool fresh = false;         // data came since the last picture; without it nothing is delivered, so the watchdog sees a stopped receiver

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int count = get_spectrum(db);
                    if (count == OtSdrNative.SpectrumBins)
                    {
                        processor.AddSpectrumDb(db, count);
                        have_data = true;
                        fresh = true;
                        problem = null;
                    }
                    else if (!have_data)
                        problem = "no spectrum yet";

                    double now = clock.Elapsed.TotalMilliseconds;
                    if (fresh && now >= next_delivery_ms)
                    {
                        next_delivery_ms = Math.Max(next_delivery_ms + FrameIntervalMs, now + FrameIntervalMs / 2);
                        fresh = false;
                        Deliver(ct, processor.GetFrame());
                    }
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                    Log.Debug(ex, "Receiver spectrum: failed");
                }

                if (ct.WaitHandle.WaitOne(PollMs))
                    return;
            }
        }

        private void Deliver(CancellationToken ct, ushort[] frame)
        {
            if (ct.IsCancellationRequested)
                return;

            lastdata = DateTime.Now;
            if (!connected)
            {
                connected = true;
                Log.Information("Receiver spectrum: connected");
                RaiseConnectionStatusChanged(true);
            }
            callback?.Invoke(frame);
        }
    }
}
