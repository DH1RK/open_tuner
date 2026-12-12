// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 DH1RK
// Additional attribution term under section 7(b) of the GNU GPL v3: see ADDITIONAL-TERMS.md in this folder.

using Serilog;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace opentuner.MediaSources.WbSdr
{
    // P/Invoke of ot_sdr.dll (https://github.com/DH1RK/ot-sdr-core, ot/ot_sdr.h): several DVB-S2 receivers on one wide capture of a
    // PlutoSDR compatible radio. The DLL and the libraries it needs are in the otsdr\ folder next to the program.
    internal static class OtSdrNative
    {
        public const int ApiVersion = 5;

        public const int Ok = 0;
        public const int ErrorArgument = -1;
        public const int ErrorWindow = -2;      // the channel does not fit into the capture
        public const int ErrorReceiver = -3;    // the receiver refuses these rates

        private const string Library = "ot_sdr.dll";

        [StructLayout(LayoutKind.Sequential)]
        public struct Config
        {
            public double sample_rate;      // samples per second
            public double center_freq;      // Hz, satellite frequency
            public double lnb_lo;           // Hz
            public double gain_db;          // below 0: the radio's slow AGC
            public int sample_bits;         // 16 or 8
            public int use_gpu;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
            public byte[] uri;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RadioStatus
        {
            public double sample_rate;
            public ulong samples;
            public ulong lost_samples;
            public int sample_bits;         // what the radio really sends
            public int receiving;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public byte[] note;
            public float peak_dbfs;         // the largest sample of the last second, dB below full scale, -200: none yet
            public float gain_db;           // what the radio runs at now (its AGC changes it), -1000: not known
            public float gain_min_db;       // the manual range of the radio, both 0: not known
            public float gain_max_db;
            public ulong clipped_samples;   // at or near full scale since the start: the converter is overloaded
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ChannelStatus
        {
            public double freq;
            public double symbol_rate;
            public double carrier_offset_hz;
            public double measured_symbol_rate;
            public double bitrate;
            public ulong ts_packets;
            public ulong ts_cc_errors;
            public ulong lost_samples;
            public ulong ts_dropped_bytes;
            public int active;
            public int state;               // 0 searching, 1 partly locked, 2 locked and decoding
            public int standard;            // 0 not known, 1 DVB-S, 2 DVB-S2, 3 DVB-S2X
            public float mer_db;
            public float carrier_snr_db;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] modulation;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] code_rate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
            public byte[] service;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
            public byte[] provider;
            public float pre_fec_ber;       // before the error correction (an estimate), -1: not known
            public float level_dbfs;        // power of the channel in dB below full scale of the converter, -200: none yet
            public float ldpc_iter_avg;     // DVB-S2: average LDPC iterations per frame
            public float lock_seconds;      // since the transport stream lock was gained, 0: no lock
            public ulong blocks_ok;         // FEC frames (DVB-S2) or Reed-Solomon packets (DVB-S) decoded well / badly since the start
            public ulong blocks_bad;
            public ulong bch_ok;            // DVB-S2 BCH decoder: frames fixed or clean / not decodable
            public ulong bch_bad;
            public ulong rs_corrected;      // DVB-S Reed-Solomon packets that needed a correction / could not be corrected
            public ulong rs_failed;
            public ulong ts_packets_bad;    // transport stream packets with the transport error indicator
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_api_version();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr ots_create(ref Config config, byte[] error, int error_size);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void ots_destroy(IntPtr receiver);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_set_channel(IntPtr receiver, int channel, double freq, double symbol_rate);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_read_ts(IntPtr receiver, int channel, byte[] buffer, int size, int timeout_ms);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_get_channel_status(IntPtr receiver, int channel, ref ChannelStatus status);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_get_radio_status(IntPtr receiver, ref RadioStatus status);

        // the recent symbols of a channel after carrier recovery (unit mean power) as interleaved I, Q: the number of points (#336)
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_get_constellation(IntPtr receiver, int channel, float[] iq, int max_points);

        // the standard a channel searches: 0 automatic, 1 DVB-S only, 2 DVB-S2 only; takes effect at once and stays for the channels set up later (#336)
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_set_standard(IntPtr receiver, int channel, int standard);

        // changes the gain while the receiver runs: gain_db >= 0 by hand, below 0 the AGC of the radio (#325)
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_set_gain(IntPtr receiver, double gain_db);

        // The spectrum of the whole capture in dB (relative to full scale), lowest frequency first (DC in the middle), SpectrumBins values.
        // Returns the number of values, 0 as long as there is no spectrum yet (#334).
        public const int SpectrumBins = 4096;

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int ots_get_spectrum(IntPtr receiver, float[] db, int count, out float floor_db);

        // the zero terminated UTF-8 text of a fixed size field
        public static string Text(byte[] field)
        {
            if (field == null)
                return "";

            int length = Array.IndexOf(field, (byte)0);
            return Encoding.UTF8.GetString(field, 0, length < 0 ? field.Length : length);
        }

        private static bool _loaded;

        // Loads the DLL from the otsdr\ folder, so that the DllImports above find it. false: why says what is wrong.
        public static bool TryLoad(out string why)
        {
            why = null;
            if (_loaded)
                return true;

            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "otsdr", Library);

            try
            {
                if (!File.Exists(path))
                {
                    why = "The receiver library is missing: " + path;
                    return false;
                }

                NativeLibrary.Load(path);

                int version = ots_api_version();
                if (version != ApiVersion)
                {
                    why = "The receiver library has interface version " + version + ", this program needs version " + ApiVersion + ": " + path;
                    return false;
                }

                _loaded = true;
                Log.Information("WB SDR: receiver library loaded from " + path);
                return true;
            }
            catch (Exception ex)
            {
                why = "The receiver library could not be loaded: " + ex.Message;
                return false;
            }
        }
    }
}
