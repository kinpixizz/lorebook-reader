using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace Frtal.LorebookReader {

    /// <summary>
    /// Neural hlasy Microsoft Edge (online, neoficiální Read Aloud endpoint).
    /// Vlastní WebSocket klient kvůli hlavičkám, které ClientWebSocket
    /// na .NET Frameworku zakazuje. Protokol dle edge-tts (Chromium 143):
    /// Sec-MS-GEC podpis + MUID cookie. Čte po dávkách s generováním
    /// dopředu; onChunk hlásí právě čtený text (pro titulky).
    /// </summary>
    public sealed class EdgeTtsService : IDisposable {

        private const string TrustedToken   = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
        private const string Host           = "speech.platform.bing.com";
        private const string BasePath       =
            "/consumer/speech/synthesize/readaloud/edge/v1";
        private const string ChromiumFull   = "143.0.3650.75";
        private const string ChromiumMajor  = "143";
        private const uint Cs64Factor       = 0x82893933;
        private const ulong WindowsEpochSeconds = 11644473600UL;

        private static readonly uint[] Sha256Constants = {
            0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5,
            0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
            0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3,
            0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
            0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC,
            0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
            0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7,
            0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
            0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13,
            0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
            0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3,
            0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
            0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5,
            0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
            0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208,
            0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2
        };
        private static readonly uint[] Sha256Initial = {
            0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
            0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19
        };
        private static readonly uint[] Sha256Round14State = {
            0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A,
            0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2
        };
        private static readonly uint[] Sha256ScheduleBase = {
            0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA,
            0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6,
            0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33,
            0xD258B060, 0x72766564
        };
        private static readonly uint[] Cs64Coefficients = {
            0xE82E91B1, 0x44DE24C6, 0x3BEB65BC, 0xC89C5933,
            0x8D1EC211, 0x314EF5D5, 0xE92491B1, 0xF0A5B9D5,
            0x06064CF3, 0xDA79FA60, 0xBED20560, 0x89F9C9F8,
            0x35FA38C6, 0xCB49E3C6
        };
        private static readonly uint[] Cs64Offsets = {
            0xB32700D0, 0x88DFF51D, 0x29514038, 0xB328CBDF,
            0xD405B4D5, 0x26E55F3C, 0x607801C6, 0x82B2C1FB,
            0xFA51A3DA, 0x207CC464, 0x3C3C74F3, 0xD2D14B61,
            0xBB04A2C1, 0xC5626167
        };

        /// <summary>Osvědčené hlasy pro jazyky klienta GW2.</summary>
        public static readonly string[] CuratedVoices = {
            "en-GB-RyanNeural",
            "en-GB-SoniaNeural",
            "en-US-AvaMultilingualNeural",
            "en-US-ChristopherNeural",
            "en-US-SteffanNeural",
            "en-US-AndrewNeural",
            "en-US-AvaNeural",
            "en-US-GuyNeural",
            "en-US-JennyNeural",
            "de-DE-ConradNeural",
            "de-DE-KatjaNeural",
            "fr-FR-HenriNeural",
            "fr-FR-DeniseNeural",
            "es-ES-AlvaroNeural",
            "es-ES-ElviraNeural"
        };

        /// <summary>Výchozí neural hlas pro cílový jazyk překladu.</summary>
        public static string VoiceForLanguage(string lang) {
            switch ((lang ?? "").ToLowerInvariant()) {
                case "cs":    return "cs-CZ-AntoninNeural";
                case "de":    return "de-DE-ConradNeural";
                case "es":    return "es-ES-AlvaroNeural";
                case "fr":    return "fr-FR-HenriNeural";
                case "it":    return "it-IT-DiegoNeural";
                case "pl":    return "pl-PL-MarekNeural";
                case "pt":    return "pt-PT-DuarteNeural";
                case "ru":    return "ru-RU-DmitryNeural";
                case "ja":    return "ja-JP-KeitaNeural";
                case "ko":    return "ko-KR-InJoonNeural";
                case "zh-cn": return "zh-CN-YunxiNeural";
                default:      return null;
            }
        }

        private CancellationTokenSource _cts;
        private WaveOutEvent _currentOut;
        // viz TtsService: s pauzou musí stát i hodiny pro sync titulků
        private System.Diagnostics.Stopwatch _currentClock;

        public bool IsPaused { get; private set; }

        public void Pause() {
            try { _currentOut?.Pause(); } catch { /* ignore */ }
            try { _currentClock?.Stop(); } catch { /* ignore */ }
            IsPaused = true;
        }

        public void Resume() {
            try { _currentOut?.Play(); } catch { /* ignore */ }
            try { _currentClock?.Start(); } catch { /* ignore */ }
            IsPaused = false;
        }

        static EdgeTtsService() {
            System.Net.ServicePointManager.SecurityProtocol |=
                System.Net.SecurityProtocolType.Tls12;
        }

        /// <summary>Přečte text; onChunk dostává právě čtenou dávku
        /// (null po skončení). Při problému se sítí vyhodí výjimku.</summary>
        public async Task SpeakAsync(string text, string voice, double rate,
                                     Action<string> onChunk = null,
                                     Action<int> onWord = null) {
            Stop();
            var cts = new CancellationTokenSource();
            _cts = cts;
            CancellationToken ct = cts.Token;

            List<string> chunks = TextCleaner.SplitChunks(text);
            if (chunks.Count == 0) return;
            string prosodyRate = RateToProsody(rate);

            try {
                var nextTask = SynthesizeChunkAsync(
                    chunks[0], voice, prosodyRate, ct);
                for (int i = 0; i < chunks.Count; i++) {
                    var (mp3, words) = await nextTask.ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;

                    nextTask = (i + 1 < chunks.Count)
                        ? SynthesizeChunkAsync(chunks[i + 1], voice,
                                               prosodyRate, ct)
                        : Task.FromResult<(byte[], List<TimeSpan>)>((null, null));

                    onChunk?.Invoke(chunks[i]);
                    await PlayMp3Async(mp3, words, onWord, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                }
            } finally {
                onChunk?.Invoke(null);
            }
        }

        public void Stop() {
            IsPaused = false;
            try { _cts?.Cancel(); } catch { /* ignore */ }
            try { _currentOut?.Stop(); } catch { /* ignore */ }
        }

        /// <summary>Viz TtsService.Dispose — při aktualizaci modulu běží
        /// úklid z finalizeru, kdy už NAudio nemusí být načitatelné.</summary>
        public void Dispose() {
            try { Stop(); } catch { /* shutting down */ }
            try { _currentOut?.Dispose(); } catch { /* NAudio už nemusí být */ }
        }

        // ------------------------ syntéza jedné dávky ------------------------

        private static async Task<(byte[] mp3, List<TimeSpan> words)>
                SynthesizeChunkAsync(
                string text, string voice, string prosodyRate,
                CancellationToken outerCt) {

            using (var timeout = new CancellationTokenSource(
                       TimeSpan.FromSeconds(15)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                       outerCt, timeout.Token))
            using (var ws = new WebSocketLite()) {
                CancellationToken ct = linked.Token;

                string pathAndQuery = BasePath
                    + $"?TrustedClientToken={TrustedToken}"
                    + $"&ConnectionId={Guid.NewGuid():N}"
                    + $"&Sec-MS-GEC={GenerateSecMsGec()}"
                    + $"&Sec-MS-GEC-Version=2-{ChromiumFull}";

                var headers = new Dictionary<string, string> {
                    ["Pragma"]          = "no-cache",
                    ["Cache-Control"]   = "no-cache",
                    ["Origin"]          =
                        "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold",
                    ["User-Agent"]      =
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
                        "AppleWebKit/537.36 (KHTML, like Gecko) " +
                        $"Chrome/{ChromiumMajor}.0.0.0 Safari/537.36 " +
                        $"Edg/{ChromiumMajor}.0.0.0",
                    ["Accept-Encoding"] = "gzip, deflate, br, zstd",
                    ["Accept-Language"] = "en-US,en;q=0.9",
                    ["Cookie"]          = $"muid={GenerateMuid()};"
                };

                await ws.ConnectAsync(Host, pathAndQuery, headers, ct)
                        .ConfigureAwait(false);

                string ts = DateTime.UtcNow.ToString(
                    "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'");

                string config =
                    $"X-Timestamp:{ts}\r\n" +
                    "Content-Type:application/json; charset=utf-8\r\n" +
                    "Path:speech.config\r\n\r\n" +
                    "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":" +
                    "{\"sentenceBoundaryEnabled\":\"false\"," +
                    "\"wordBoundaryEnabled\":\"true\"}," +
                    "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";
                await ws.SendTextAsync(config, ct).ConfigureAwait(false);

                string ssml =
                    "<speak version='1.0' " +
                    "xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
                    $"<voice name='{voice}'>" +
                    $"<prosody pitch='+0Hz' rate='{prosodyRate}' volume='+0%'>" +
                    XmlEscape(text) +
                    "</prosody></voice></speak>";
                string ssmlMsg =
                    $"X-RequestId:{Guid.NewGuid():N}\r\n" +
                    "Content-Type:application/ssml+xml\r\n" +
                    $"X-Timestamp:{ts}Z\r\nPath:ssml\r\n\r\n" + ssml;
                await ws.SendTextAsync(ssmlMsg, ct).ConfigureAwait(false);

                var audio = new MemoryStream();
                var words = new List<TimeSpan>();
                while (true) {
                    var (type, data) = await ws.ReceiveAsync(ct)
                        .ConfigureAwait(false);
                    if (type == WebSocketLite.FrameType.Closed)
                        throw new IOException("Edge TTS closed the connection.");

                    if (type == WebSocketLite.FrameType.Text) {
                        string msg = Encoding.UTF8.GetString(data);
                        if (msg.Contains("Path:turn.end"))
                            break;
                        if (msg.Contains("Path:audio.metadata")) {
                            // WordBoundary: "Offset" ve 100ns tikách od začátku
                            var mm = System.Text.RegularExpressions.Regex.Match(
                                msg, "\"Offset\"\\s*:\\s*(\\d+)");
                            if (mm.Success
                                && long.TryParse(mm.Groups[1].Value, out long off))
                                words.Add(TimeSpan.FromTicks(off));
                        }
                    } else {
                        // [2 B délka hlavičky big-endian][hlavička][mp3 data]
                        if (data.Length < 2) continue;
                        int headerLen = (data[0] << 8) | data[1];
                        int offset = 2 + headerLen;
                        if (data.Length > offset)
                            audio.Write(data, offset, data.Length - offset);
                    }
                }

                if (audio.Length == 0)
                    throw new IOException("Edge TTS returned no audio.");
                return (audio.ToArray(), words);
            }
        }

        // --------------------------- přehrávání -----------------------------

        private async Task PlayMp3Async(byte[] mp3, List<TimeSpan> words,
                                        Action<int> onWord, CancellationToken ct) {
            if (mp3 == null || mp3.Length == 0) return;
            using (var ms = new MemoryStream(mp3))
            using (var reader = new Mp3FileReader(ms))
            using (var output = new WaveOutEvent()) {
                _currentOut = output;
                var done = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (s, e) => done.TrySetResult(true);
                output.Init(reader);
                output.Play();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                _currentClock = sw;
                if (IsPaused) { output.Pause(); sw.Stop(); }
                int wi = 0;
                using (ct.Register(() => {
                           try { output.Stop(); } catch { /* ignore */ }
                           done.TrySetResult(true);
                       })) {
                    while (!done.Task.IsCompleted) {
                        if (words != null && onWord != null) {
                            while (wi < words.Count && sw.Elapsed >= words[wi]) {
                                try { onWord(wi); } catch { /* ignore */ }
                                wi++;
                            }
                        }
                        await Task.WhenAny(done.Task, Task.Delay(25))
                                  .ConfigureAwait(false);
                    }
                }
                _currentOut = null;
                _currentClock = null;
            }
        }

        // ---------------------------- pomocné -------------------------------

        /// <summary>Sec-MS-GEC v2: CS64 checksum + SHA-256 variant.</summary>
        private static string GenerateSecMsGec() {
            long unixSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ulong winSec = (ulong)(unixSec + (long)WindowsEpochSeconds);
            winSec -= winSec % 300UL;
            ulong winTicks = winSec * 10_000_000UL;
            byte[] input = Encoding.ASCII.GetBytes(
                winTicks.ToString(CultureInfo.InvariantCulture) + TrustedToken);

            byte[] digest = GenerateSecMsGecSha256Variant(input);
            uint cs0, cs1;
            GenerateSecMsGecCs64(input, digest, out cs0, out cs1);

            byte[] cs64 = new byte[8];
            WriteUInt32LittleEndian(cs64, 0, cs0);
            WriteUInt32LittleEndian(cs64, 4, cs1);
            return ConvertHexUpper(cs64) + "-" + ConvertHexUpper(digest);
        }

        private static string GenerateMuid() {
            byte[] bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            var sb = new StringBuilder(32);
            foreach (byte b in bytes) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }

        private static uint RotateRight(uint value, int count) =>
            (value >> count) | (value << (32 - count));

        private static uint RotateLeft16(uint value) =>
            (value << 16) | (value >> 16);

        private static uint ShaSigma0(uint value) =>
            RotateRight(value, 7) ^ RotateRight(value, 18) ^ (value >> 3);

        private static uint ShaSigma1(uint value) =>
            RotateRight(value, 17) ^ RotateRight(value, 19) ^ (value >> 10);

        private static uint ReadUInt32BigEndian(byte[] data, int offset) =>
            ((uint)data[offset] << 24) |
            ((uint)data[offset + 1] << 16) |
            ((uint)data[offset + 2] << 8) |
            data[offset + 3];

        private static uint ReadUInt32LittleEndian(byte[] data, int offset) =>
            data[offset] |
            ((uint)data[offset + 1] << 8) |
            ((uint)data[offset + 2] << 16) |
            ((uint)data[offset + 3] << 24);

        private static void WriteUInt32LittleEndian(byte[] data, int offset,
                                                    uint value) {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteUInt32BigEndian(byte[] data, int offset,
                                                 uint value) {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }

        private static void WriteUInt64BigEndian(byte[] data, int offset,
                                                 ulong value) {
            WriteUInt32BigEndian(data, offset, (uint)(value >> 32));
            WriteUInt32BigEndian(data, offset + 4, (uint)value);
        }

        private static string ConvertHexUpper(byte[] data) {
            var sb = new StringBuilder(data.Length * 2);
            foreach (byte value in data)
                sb.Append(value.ToString("X2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static uint[] Sha256Rounds(uint[] start, uint[] words,
                                           int firstRound,
                                           Func<int, uint> constant) {
            uint a = start[0], b = start[1], c = start[2], d = start[3];
            uint e = start[4], f = start[5], g = start[6], h = start[7];
            for (int i = firstRound; i < 64; i++) {
                uint s1 = RotateRight(e, 6) ^ RotateRight(e, 11)
                        ^ RotateRight(e, 25);
                uint t1 = h + s1 + ((e & f) ^ (~e & g))
                        + constant(i) + words[i];
                uint s0 = RotateRight(a, 2) ^ RotateRight(a, 13)
                        ^ RotateRight(a, 22);
                uint t2 = s0 + ((a & b) ^ (a & c) ^ (b & c));
                h = g; g = f; f = e; e = d + t1;
                d = c; c = b; b = a; a = t1 + t2;
            }
            return new[] { a, b, c, d, e, f, g, h };
        }

        private static uint[] GenerateSecMsGecFirstShaBlock(byte[] data) {
            var words = new uint[64];
            words[14] = (uint)((data[0] << 16) | (data[1] << 8) | data[2]);
            words[15] = ReadUInt32BigEndian(data, 3);

            for (int i = 16; i < 30; i++) {
                uint value = Sha256ScheduleBase[i - 16]
                    + (i == 16
                        ? ShaSigma1(words[i - 2]) ^ 0x000B92C0
                        : ShaSigma1(words[i - 2]));
                if (i >= 21) value += words[i - 7];
                if (i >= 29)
                    value += i == 29
                        ? ShaSigma0(words[i - 15]) ^ 0x059C0B80
                        : ShaSigma0(words[i - 15]);
                words[i] = value;
            }

            words[30] = ShaSigma1(words[28]) + words[23]
                + ShaSigma0(words[15]) + words[14]
                + 0xC9DC06A7 - Sha256Constants[14];
            for (int i = 31; i < 64; i++) {
                words[i] = ShaSigma1(words[i - 2]) + words[i - 7]
                    + ShaSigma0(words[i - 15]) + words[i - 16];
            }

            uint[] work = Sha256Rounds(
                Sha256Round14State, words, 14,
                i => i == 14 ? 0xC9DC06A7 : Sha256Constants[i]);
            var state = new uint[8];
            for (int i = 0; i < 8; i++)
                state[i] = Sha256Initial[i] + work[i];
            return state;
        }

        private static byte[] GenerateSecMsGecSha256Variant(byte[] data) {
            int rest = data.Length - 7;
            var message = new byte[((rest + 9 + 63) / 64) * 64];
            Array.Copy(data, 7, message, 0, rest);
            message[rest] = 0x80;
            WriteUInt64BigEndian(message, message.Length - 8,
                                 (ulong)(57 + data.Length) * 8UL);

            uint[] state = GenerateSecMsGecFirstShaBlock(data);
            var words = new uint[64];
            for (int offset = 0; offset < message.Length; offset += 64) {
                for (int i = 0; i < 16; i++)
                    words[i] = ReadUInt32BigEndian(message, offset + i * 4);
                for (int i = 16; i < 64; i++) {
                    words[i] = ShaSigma1(words[i - 2]) + words[i - 7]
                        + ShaSigma0(words[i - 15]) + words[i - 16];
                }
                uint[] work = Sha256Rounds(
                    state, words, 0, i => Sha256Constants[i]);
                for (int i = 0; i < 8; i++)
                    state[i] += work[i];
            }

            var digest = new byte[32];
            for (int i = 0; i < 8; i++)
                WriteUInt32BigEndian(digest, i * 4, state[i]);
            return digest;
        }

        private static void GenerateSecMsGecCs64(byte[] data, byte[] digest,
                                                 out uint result0,
                                                 out uint result1) {
            uint keyA = ReadUInt32LittleEndian(digest, 0) | 1;
            uint keyB = ReadUInt32LittleEndian(digest, 4) | 1;
            uint factorA = keyA * Cs64Factor;
            uint factorB = keyB * Cs64Factor;
            var factors = new[] { factorA, factorB };

            var terms = new List<uint>();
            var offsets = new List<uint>();
            for (int i = 0; i < Cs64Coefficients.Length; i++) {
                terms.Add(Cs64Coefficients[i] * factors[i % 2]);
                offsets.Add(Cs64Offsets[i]);
            }

            int byteLength = ((data.Length + 1 + 3) / 4) * 4;
            var padded = new byte[byteLength];
            Array.Copy(data, 0, padded, 1, data.Length);
            int wordCount = padded.Length / 4;
            int pairedWordCount = wordCount + (wordCount % 2);
            for (int i = 0; i < pairedWordCount; i++) {
                uint word = i < wordCount
                    ? ReadUInt32LittleEndian(padded, i * 4) : 0;
                bool even = i % 2 == 0;
                uint term = word * (even ? keyA : keyB);
                uint offset = RotateLeft16(word)
                    * (even ? 0xEF0569FB : 0xC31713DB);
                if (i == 0) {
                    term += 0xF2F90B1A * factorA;
                    offset += 0x0B1A0000;
                }
                terms.Add(term);
                offsets.Add(offset);
            }

            uint mixSum = 0, mixLast = 0, state = 0, sum = 0;
            for (int i = 0; i < terms.Count; i += 2) {
                uint x = terms[i], y = terms[i + 1];
                uint q = RotateLeft16(offsets[i] + x) * 0x76F50F34;
                mixSum += RotateLeft16(q) * 0xC3EFEA97 + q;
                q = RotateLeft16(offsets[i + 1] + y) * 0x1881CE3C;
                mixLast = RotateLeft16(q) * 0x35BD1EC9 + q;
                mixSum += mixLast;

                state = state * keyA + x;
                state = RotateLeft16(state) * 0xCF98B111;
                state = RotateLeft16(state) * 0x87085B9F;
                state = RotateLeft16(state) * 0x12CEB96D;
                state = RotateLeft16(state) * 0x257E1D83;
                sum += state;
                uint t = state * keyB + y;
                t = RotateLeft16(t) * 0xA27416F5;
                t = RotateLeft16(t) * 0xD38396FF;
                state = RotateLeft16(
                    RotateLeft16(t) * 0x7C932B89) * 0xBFA49F69;
                sum += state;
            }
            result0 = mixLast ^ state;
            result1 = mixSum ^ sum;
        }

        private static string RateToProsody(double rate) {
            int pct = (int)Math.Round((rate - 1.0) * 100);
            pct = Math.Max(-50, Math.Min(100, pct));
            return (pct >= 0 ? "+" : "") + pct + "%";
        }

        private static string XmlEscape(string s) =>
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }
}
