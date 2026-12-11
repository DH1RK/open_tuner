using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace opentuner
{
    public class MediaStatus
    {
        public uint VideoWidth;
        public uint VideoHeight;
        public string VideoCodec;

        public uint AudioRate;
        public uint AudioChannels;
        public string AudioCodec;

        // "1280 x 720", empty while the size is not known (0 x 0)
        public string ResolutionText()
        {
            return VideoWidth > 0 && VideoHeight > 0 ? VideoWidth + " x " + VideoHeight : "";
        }

        // "MP2, 48000 Hz, 2 channels" for the Audio Info line of the Properties (codec, rate and channels in one line, #257).
        // If the media player shows the picture and no audio although the PMT names an audio stream, the line says what
        // is sent: "E-AC-3 (not supported)" (#312).
        public string AudioInfoText(TSAnalysis analysis)
        {
            string codec = AudioCodecText(analysis);
            string rest = AudioRate > 0 ? AudioRate + " Hz, " + AudioChannels + " channels" : "";

            if (codec.Length == 0)
                return rest;
            if (codec.EndsWith("?"))
                return codec.TrimEnd('?') + " (not supported)";

            return rest.Length == 0 ? codec : codec + ", " + rest;
        }

        // The audio codec for the info line and the signal report: "Opus", "AAC", "AAC+" (HE-AAC: the decoder delivers
        // twice the rate of the ADTS header), "E-AC-3?" = sent but not played, "" = not known.
        public string AudioCodecText(TSAnalysis analysis)
        {
            string codec = AudioCodecDisplayName(AudioCodec);
            if (codec == "AAC" && analysis.AacRate > 0 && AudioRate >= 2 * analysis.AacRate)
                return "AAC+";
            if (codec.Length > 0 || AudioRate > 0)
                return codec;

            bool picture = VideoWidth > 0 || !string.IsNullOrWhiteSpace(VideoCodec);
            if (!picture || analysis.Pids == null)
                return "";

            foreach (TSPidInfo pid in analysis.Pids)
            {
                if (pid.Category == 2)
                    return (TSAnalyzer.AudioTypeName(pid.StreamType) ?? "unknown") + "?";
            }

            return "";
        }

        // The media players report the codec differently (VLC: FourCC like "hevc"/"h264", FFMPEG: ffmpeg names like
        // "hevc"/"h264"/"mpeg2video", MPV: sometimes a description like "H.264 / AVC / MPEG-4 AVC / MPEG-4").
        // Shown everywhere (tuner properties, info line, Digole, signal report, as the TS Info tab) with one name:
        // H.264 (= AVC), H.265 (= HEVC), H.266 (= VVC), AV1, MPEG-2, MPEG-4. Unknown names are just upper-cased.
        public static string CodecDisplayName(string codec)
        {
            if (string.IsNullOrWhiteSpace(codec))
                return "";

            string c = codec.Trim().ToLowerInvariant();
            switch (c)
            {
                case "h264": case "h.264": case "avc": case "avc1": case "x264":
                    return "H.264";
                case "hevc": case "h265": case "h.265": case "hev1": case "hvc1": case "x265":
                    return "H.265";
                case "vvc": case "h266": case "h.266": case "vvc1": case "vvi1":
                    return "H.266";
                case "av1": case "av01":
                    return "AV1";
                case "mpeg2video": case "mpeg2": case "mpgv": case "mp2v":
                    return "MPEG-2";
                case "mpeg4": case "mp4v":
                    return "MPEG-4";
            }

            // a description (mpv "video-codec"): the newer standards first, "MPEG-4" is also part of the H.264 text
            if (c.Contains("h.264") || c.Contains("h264") || c.Contains("avc"))
                return "H.264";
            if (c.Contains("h.265") || c.Contains("h265") || c.Contains("hevc"))
                return "H.265";
            if (c.Contains("h.266") || c.Contains("h266") || c.Contains("vvc"))
                return "H.266";
            // FFmpeg names the decoder that is used: "libdav1d", "libaom-av1", "av1_cuvid" (#306)
            if (c.StartsWith("av1") || c.StartsWith("av01") || c.Contains("alliance for open media") || c.Contains("dav1d") || c.Contains("libaom"))
                return "AV1";

            return c.ToUpperInvariant();
        }

        // What the "Video Codec" property shows: the codec the media player reported. If the player knows none (e.g. FFmpeg sees
        // AV1 or other video in private data without a usable descriptor as "bin_data"), the TS analysis tells what the PMT
        // says: "AV1" for private data with the "AV01" registration descriptor, "0x06 (private data)" for any other private
        // data PID, "" if there is nothing like that. The video codec the player reported is not changed by this.
        public static string VideoCodecText(string player_codec, TSAnalysis analysis)
        {
            string text = CodecDisplayName(player_codec);
            if (text.Length > 0 || analysis.Pids == null)
                return text;

            bool private_data = false;
            foreach (TSPidInfo pid in analysis.Pids)
            {
                if (TSAnalyzer.IsAv1Type(pid.StreamType))
                    return "AV1";
                if (pid.StreamType == 0x06)
                    private_data = true;
            }

            return private_data ? "0x06 (private data)" : "";
        }

        // The colour of the video codec for AV1 (#306): green if the PMT labels it as it should (private data with the "AV01"
        // registration descriptor), orange if the data is AV1 but the PMT has no such descriptor. Color.Empty = the normal colour
        // (other codecs, no AV1). label = TSAnalysis.Av1Label.
        public static Color VideoCodecColor(int av1_label)
        {
            switch (av1_label)
            {
                case 1: return Color.LimeGreen;
                case 2: return Color.Orange;
                default: return Color.Empty;
            }
        }

        public static string VideoCodecToolTip(int av1_label)
        {
            switch (av1_label)
            {
                case 1: return "AV1, labelled correctly in the PMT (registration descriptor AV01).";
                case 2: return "AV1, but the PMT has no AV01 registration descriptor: the stream is not labelled as AV1 by the encoder.";
                default: return "";
            }
        }

        // What the "Video Resolution" property shows: the size the media player reported; if it knows none, the size from the
        // AV1 sequence header of the TS analysis, as long as the stream still has an AV1 PID (issue #305).
        public static string VideoResolutionText(string player_resolution, TSAnalysis analysis)
        {
            if (!string.IsNullOrEmpty(player_resolution) || analysis.Pids == null || analysis.Av1Width <= 0)
                return player_resolution;

            foreach (TSPidInfo pid in analysis.Pids)
            {
                if (TSAnalyzer.IsAv1Type(pid.StreamType))
                    return analysis.Av1Width + " x " + analysis.Av1Height;
            }

            return player_resolution;
        }

        // The same for the audio codec (VLC: FourCC like "mpga"/"mp4a", FFMPEG/MPV: ffmpeg names like "mp2"/"aac_latm").
        // "mpga" is VLC's name for MPEG audio of any layer; it is shown as MP2, the audio of the DVB-S beacons.
        public static string AudioCodecDisplayName(string codec)
        {
            if (string.IsNullOrWhiteSpace(codec))
                return "";

            string c = codec.Trim().ToLowerInvariant();
            switch (c)
            {
                case "mp2": case "mp2a": case "mpga":
                    return "MP2";
                case "mp3": case ".mp3":
                    return "MP3";
                case "aac": case "aac_latm": case "mp4a": case "latm": case "aac_fixed":
                    return "AAC";
                case "ac3": case "a52": case "a52b":
                    return "AC-3";
                case "eac3": case "ec-3": case "eac-3":
                    return "E-AC-3";
                case "opus":
                    return "Opus";
                default:
                    return c.ToUpperInvariant();
            }
        }

    }
}
