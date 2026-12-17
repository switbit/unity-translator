using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace UnityTranslator
{
    internal struct TranslationResult
    {
        public bool Success;
        public string Text;
        public string DetectedLanguage;
        public string Error;

        public static TranslationResult Ok(string text, string detected)
        {
            TranslationResult r = new TranslationResult();
            r.Success = true;
            r.Text = text;
            r.DetectedLanguage = detected;
            return r;
        }

        public static TranslationResult Fail(string error)
        {
            TranslationResult r = new TranslationResult();
            r.Success = false;
            r.Error = error;
            return r;
        }
    }

    internal interface ITranslator
    {
        string Name { get; }
        TranslationResult Translate(string text, string targetLanguage);
    }

    /// <summary>
    /// Serialises the start of requests across all worker threads and provides a
    /// global cool-down when a provider asks us to slow down.
    /// </summary>
    internal static class RateLimiter
    {
        private static readonly object Sync = new object();
        private static DateTime _nextRequestUtc = DateTime.MinValue;
        private static DateTime _pauseUntilUtc = DateTime.MinValue;

        public static void Wait(int delayMs)
        {
            if (delayMs < 0) delayMs = 0;
            while (true)
            {
                int sleepMs;
                lock (Sync)
                {
                    DateTime now = DateTime.UtcNow;
                    DateTime earliest = _pauseUntilUtc > _nextRequestUtc ? _pauseUntilUtc : _nextRequestUtc;
                    if (earliest <= now)
                    {
                        _nextRequestUtc = now.AddMilliseconds(delayMs);
                        return;
                    }
                    sleepMs = (int)Math.Min(1000, Math.Ceiling((earliest - now).TotalMilliseconds));
                }
                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }
        }

        public static void Pause(int seconds)
        {
            if (seconds <= 0) return;
            lock (Sync)
            {
                DateTime until = DateTime.UtcNow.AddSeconds(seconds);
                if (until > _pauseUntilUtc) _pauseUntilUtc = until;
            }
        }
    }

    internal sealed class GoogleTranslator : ITranslator
    {
        private const int MaxEncodedChunk = 5200;

        // clients5 is the endpoint used by Chrome's dictionary extension. In practice
        // it is much more tolerant of short bursts than translate_a/single.
        private static readonly string[] Endpoints =
        {
            "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={0}&q={1}",
            "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={0}&dt=t&dj=1&q={1}",
            "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={0}&dt=t&q={1}",
            "https://translate.google.com/translate_a/single?client=gtx&sl=auto&tl={0}&dt=t&q={1}"
        };

        private readonly HttpClient _http;
        private int _preferredEndpoint;

        public string Name { get { return "Google"; } }

        static GoogleTranslator()
        {
            try
            {
                // TLS 1.2 on older Unity/Mono runtimes. The numeric value is used
                // because netstandard2.0 does not define SecurityProtocolType.Tls12.
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch { }
        }

        public GoogleTranslator()
        {
            HttpClientHandler handler = new HttpClientHandler();
            handler.UseCookies = false;
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            _http = new HttpClient(handler);
            _http.Timeout = TimeSpan.FromSeconds(30);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        }

        public TranslationResult Translate(string text, string targetLanguage)
        {
            if (string.IsNullOrEmpty(text)) return TranslationResult.Ok(text ?? string.Empty, null);

            string prefix, core, suffix;
            SplitOuterWhitespace(text, out prefix, out core, out suffix);
            if (core.Length == 0) return TranslationResult.Ok(text, null);

            List<string> chunks = SplitChunks(core);
            StringBuilder translated = new StringBuilder(core.Length + 32);
            string detected = null;

            for (int i = 0; i < chunks.Count; i++)
            {
                TranslationResult part = TranslateChunk(chunks[i], targetLanguage);
                if (!part.Success) return part;
                if (detected == null && !string.IsNullOrEmpty(part.DetectedLanguage))
                    detected = part.DetectedLanguage;
                translated.Append(part.Text);
            }

            string result = prefix + translated + suffix;
            return TranslationResult.Ok(result, detected);
        }

        private TranslationResult TranslateChunk(string chunk, string targetLanguage)
        {
            string encoded = Uri.EscapeDataString(chunk);
            string encodedTarget = Uri.EscapeDataString(targetLanguage);
            Exception last = null;
            int totalAttempts = Endpoints.Length * 2;

            for (int attempt = 0; attempt < totalAttempts; attempt++)
            {
                int endpointIndex = (_preferredEndpoint + attempt) % Endpoints.Length;
                string url = string.Format(Endpoints[endpointIndex], encodedTarget, encoded);
                bool rateLimited = false;

                try
                {
                    using (HttpResponseMessage response = _http.GetAsync(url).GetAwaiter().GetResult())
                    {
                        if ((int)response.StatusCode == 429)
                        {
                            rateLimited = true;
                            last = new Exception("Google returned HTTP 429 (rate limit)");
                            RateLimiter.Pause(8);
                        }
                        else if (!response.IsSuccessStatusCode)
                        {
                            last = new Exception("Google returned HTTP " + (int)response.StatusCode);
                            if ((int)response.StatusCode >= 500) RateLimiter.Pause(3);
                        }
                        else
                        {
                            byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            string json = Encoding.UTF8.GetString(bytes);

                            TranslationResult parsed = ParseGoogleResponse(json, chunk, targetLanguage);
                            if (parsed.Success)
                            {
                                _preferredEndpoint = endpointIndex;
                                return parsed;
                            }
                            last = new Exception(parsed.Error ?? "Empty response");
                        }
                    }
                }
                catch (Exception ex)
                {
                    last = ex;
                }

                if (attempt + 1 < totalAttempts)
                {
                    int pause = rateLimited ? 0 : 500 * (attempt + 1);
                    if (rateLimited && (attempt + 1) % Endpoints.Length == 0) pause = 3000;
                    if (pause > 0) Thread.Sleep(pause);
                }
            }

            string message = last == null ? "unknown error" : last.Message;
            if (message.Length > 300) message = message.Substring(0, 300);
            return TranslationResult.Fail(message);
        }

        private static TranslationResult ParseGoogleResponse(string json, string source, string targetLanguage)
        {
            object root = Json.Parse(json);
            StringBuilder translated = new StringBuilder();
            string detected = null;
            bool parsed = false;

            Dictionary<string, object> rootObject = JsonUtil.AsObject(root);
            if (rootObject != null)
            {
                // dj=1: {"sentences":[{"trans":"...","orig":"..."}],"src":"en"}
                List<object> sentences = JsonUtil.AsArray(JsonUtil.Get(rootObject, "sentences"));
                if (sentences != null)
                {
                    for (int i = 0; i < sentences.Count; i++)
                    {
                        string value = JsonUtil.GetString(sentences[i], "trans");
                        if (value != null)
                        {
                            translated.Append(value);
                            parsed = true;
                        }
                    }
                }
                detected = JsonUtil.GetString(rootObject, "src");
            }
            else
            {
                List<object> rootArray = JsonUtil.AsArray(root);
                if (rootArray == null || rootArray.Count == 0)
                    return TranslationResult.Fail("Unexpected Google response");

                // translate_a/single: [[[text, source, ...], ...], null, "en", ...]
                List<object> first = JsonUtil.AsArray(rootArray[0]);
                if (first != null && first.Count > 0 && JsonUtil.AsArray(first[0]) != null)
                {
                    for (int i = 0; i < first.Count; i++)
                    {
                        List<object> segment = JsonUtil.AsArray(first[i]);
                        if (segment == null || segment.Count == 0) continue;
                        string value = JsonUtil.AsString(segment[0]);
                        if (value != null)
                        {
                            translated.Append(value);
                            parsed = true;
                        }
                    }
                    detected = rootArray.Count > 2 ? JsonUtil.AsString(rootArray[2]) : null;
                }
                else
                {
                    // clients5: [["translated text", "en"]]
                    for (int i = 0; i < rootArray.Count; i++)
                    {
                        List<object> pair = JsonUtil.AsArray(rootArray[i]);
                        if (pair != null && pair.Count > 0)
                        {
                            string value = JsonUtil.AsString(pair[0]);
                            if (value != null)
                            {
                                translated.Append(value);
                                parsed = true;
                            }
                            string partDetected = pair.Count > 1 ? JsonUtil.AsString(pair[1]) : null;
                            if (!string.IsNullOrEmpty(partDetected)) detected = partDetected;
                        }
                        else
                        {
                            string value = JsonUtil.AsString(rootArray[i]);
                            if (value != null)
                            {
                                translated.Append(value);
                                parsed = true;
                            }
                        }
                    }
                }
            }

            if (!parsed)
                return TranslationResult.Fail("Google response has no translation segments");

            string result = translated.ToString();
            if (result.Length == 0 && source.Length > 0)
                return TranslationResult.Fail("Google returned an empty translation");

            if (!string.IsNullOrEmpty(detected) && !string.IsNullOrEmpty(targetLanguage))
            {
                string targetBase = BaseLanguage(targetLanguage);
                string detectedBase = BaseLanguage(detected);
                if (string.Equals(targetBase, detectedBase, StringComparison.OrdinalIgnoreCase))
                    result = source;
            }

            return TranslationResult.Ok(result, detected);
        }

        private static string BaseLanguage(string code)
        {
            if (string.IsNullOrEmpty(code)) return code;
            int dash = code.IndexOf('-');
            return dash > 0 ? code.Substring(0, dash) : code;
        }

        private static void SplitOuterWhitespace(string text, out string prefix, out string core, out string suffix)
        {
            int start = 0;
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            int end = text.Length - 1;
            while (end >= start && char.IsWhiteSpace(text[end])) end--;
            prefix = text.Substring(0, start);
            suffix = text.Substring(end + 1);
            core = text.Substring(start, end - start + 1);
        }

        private static List<string> SplitChunks(string text)
        {
            List<string> chunks = new List<string>();
            int start = 0;
            while (start < text.Length)
            {
                int end = FindChunkEnd(text, start);
                if (end <= start) end = Math.Min(text.Length, start + 1);
                chunks.Add(text.Substring(start, end - start));
                start = end;
            }
            if (chunks.Count == 0) chunks.Add(text);
            return chunks;
        }

        private static int FindChunkEnd(string text, int start)
        {
            int encoded = 0;
            int i = start;
            int hardEnd = start;
            while (i < text.Length)
            {
                int add = EncodedCharLength(text[i]);
                if (encoded + add > MaxEncodedChunk || i - start >= 2000) break;
                encoded += add;
                i++;
                hardEnd = i;
            }

            if (hardEnd >= text.Length) return text.Length;
            if (hardEnd <= start) return Math.Min(text.Length, start + 1);

            int minimum = start + Math.Max(1, (hardEnd - start) / 2);
            for (int j = hardEnd; j > minimum; j--)
            {
                char c = text[j - 1];
                if (c == '\n') return j;
            }
            for (int j = hardEnd; j > minimum; j--)
            {
                char c = text[j - 1];
                if (c == '.' || c == '!' || c == '?' || c == ';' ||
                    c == '\u3002' || c == '\uFF01' || c == '\uFF1F')
                {
                    if (j < text.Length && char.IsWhiteSpace(text[j])) return j + 1;
                    return j;
                }
            }
            for (int j = hardEnd; j > minimum; j--)
            {
                if (char.IsWhiteSpace(text[j - 1])) return j;
            }

            // Do not split a surrogate pair.
            if (hardEnd > start + 1 && char.IsHighSurrogate(text[hardEnd - 1])) hardEnd--;
            return hardEnd;
        }

        private static int EncodedCharLength(char c)
        {
            if (c < 128) return 1;
            if (c < 0x800) return 6;
            return 9;
        }
    }

    internal sealed class LibreTranslator : ITranslator
    {
        private readonly HttpClient _http;
        private readonly string _endpoint;
        private readonly string _apiKey;

        public string Name { get { return "LibreTranslate"; } }

        public LibreTranslator(string endpoint, string apiKey)
        {
            _endpoint = (endpoint ?? string.Empty).TrimEnd('/');
            _apiKey = apiKey ?? string.Empty;
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(30);
        }

        public TranslationResult Translate(string text, string targetLanguage)
        {
            if (string.IsNullOrEmpty(text)) return TranslationResult.Ok(text ?? string.Empty, null);
            if (string.IsNullOrEmpty(_endpoint)) return TranslationResult.Fail("LibreTranslate URL is empty");

            string body = "{\"q\":" + Json.Escape(text) +
                          ",\"source\":\"auto\",\"target\":" + Json.Escape(targetLanguage) +
                          ",\"format\":\"text\"";
            if (_apiKey.Length > 0)
                body += ",\"api_key\":" + Json.Escape(_apiKey);
            body += "}";

            Exception last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (StringContent content = new StringContent(body, Encoding.UTF8, "application/json"))
                    using (HttpResponseMessage response = _http.PostAsync(_endpoint + "/translate", content)
                                                               .GetAwaiter().GetResult())
                    {
                        byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        string json = Encoding.UTF8.GetString(bytes);
                        if (!response.IsSuccessStatusCode)
                        {
                            last = new Exception("LibreTranslate returned HTTP " + (int)response.StatusCode +
                                                 ": " + Trim(json, 200));
                        }
                        else
                        {
                            object root = Json.Parse(json);
                            string translated = JsonUtil.GetString(root, "translatedText");
                            if (translated == null)
                            {
                                last = new Exception("LibreTranslate response has no translatedText");
                            }
                            else
                            {
                                string detected = JsonUtil.GetString(JsonUtil.Get(root, "detectedLanguage"), "language");
                                return TranslationResult.Ok(translated, detected);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    last = ex;
                }
                Thread.Sleep(700);
            }

            return TranslationResult.Fail(last == null ? "unknown error" : Trim(last.Message, 300));
        }

        private static string Trim(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= max ? text : text.Substring(0, max);
        }
    }

    internal static class SourceLanguage
    {
        /// <summary>
        /// Cheap script-based source detection. It is only used by providers that
        /// require an explicit source language (for example MyMemory), so false
        /// positives are acceptable as long as the script is recognised reliably.
        /// </summary>
        public static string Detect(string text)
        {
            string visible = TextUtil.StripForAnalysis(text);
            if (string.IsNullOrEmpty(visible)) return null;

            int total = 0;
            int cyrillic = 0;
            int han = 0;
            int kana = 0;
            int hangul = 0;
            int arabic = 0;
            int hebrew = 0;
            int greek = 0;
            int thai = 0;
            int devanagari = 0;
            int latin = 0;

            for (int i = 0; i < visible.Length; i++)
            {
                char c = visible[i];
                if (!char.IsLetter(c)) continue;
                total++;
                if (LanguageUtil.IsCyrillic(c)) cyrillic++;
                else if (LanguageUtil.IsHan(c)) han++;
                else if (c >= '\u3040' && c <= '\u30FF') kana++;
                else if (LanguageUtil.IsHangul(c)) hangul++;
                else if (LanguageUtil.IsArabic(c)) arabic++;
                else if (LanguageUtil.IsHebrew(c)) hebrew++;
                else if (LanguageUtil.IsGreek(c)) greek++;
                else if (LanguageUtil.IsThai(c)) thai++;
                else if (LanguageUtil.IsDevanagari(c)) devanagari++;
                else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                         (c >= '\u00C0' && c <= '\u024F')) latin++;
            }

            if (total == 0) return null;
            double share = 0.4 * total;

            if (kana > 0 && kana + han >= share) return "ja";
            if (han >= share) return "zh-CN";
            if (hangul >= share) return "ko";
            if (cyrillic >= share) return "ru";
            if (arabic >= share) return "ar";
            if (hebrew >= share) return "he";
            if (greek >= share) return "el";
            if (thai >= share) return "th";
            if (devanagari >= share) return "hi";
            if (latin >= share) return "en";
            return null;
        }

        public static string Base(string code)
        {
            if (string.IsNullOrEmpty(code)) return code;
            int dash = code.IndexOf('-');
            return dash > 0 ? code.Substring(0, dash) : code;
        }

        public static bool Same(string left, string right)
        {
            return string.Equals(Base(left), Base(right), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class MyMemoryTranslator : ITranslator
    {
        private const int MaxChunk = 450;
        private readonly HttpClient _http;
        private readonly string _email;

        public string Name { get { return "MyMemory"; } }

        public MyMemoryTranslator(string email)
        {
            _email = (email ?? string.Empty).Trim();
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(30);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "UnityTranslator/1.1 (+https://github.com/switbit/unity-translator)");
        }

        public TranslationResult Translate(string text, string targetLanguage)
        {
            if (string.IsNullOrEmpty(text)) return TranslationResult.Ok(text ?? string.Empty, null);

            string sourceLanguage = SourceLanguage.Detect(text) ?? "en";
            if (SourceLanguage.Same(sourceLanguage, targetLanguage))
                return TranslationResult.Ok(text, sourceLanguage);

            string prefix, core, suffix;
            SplitOuterWhitespace(text, out prefix, out core, out suffix);
            if (core.Length == 0) return TranslationResult.Ok(text, sourceLanguage);

            List<string> chunks = SplitChunks(core);
            StringBuilder translated = new StringBuilder(core.Length + 32);
            for (int i = 0; i < chunks.Count; i++)
            {
                TranslationResult part = TranslateChunk(chunks[i], sourceLanguage, targetLanguage);
                if (!part.Success) return part;
                translated.Append(part.Text);
            }

            return TranslationResult.Ok(prefix + translated + suffix, sourceLanguage);
        }

        private TranslationResult TranslateChunk(string chunk, string sourceLanguage, string targetLanguage)
        {
            string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(chunk) +
                         "&langpair=" + Uri.EscapeDataString(sourceLanguage + "|" + targetLanguage);
            if (_email.Length > 0) url += "&de=" + Uri.EscapeDataString(_email);

            Exception last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (HttpResponseMessage response = _http.GetAsync(url).GetAwaiter().GetResult())
                    {
                        byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        string json = Encoding.UTF8.GetString(bytes);
                        if (!response.IsSuccessStatusCode)
                        {
                            last = new Exception("MyMemory returned HTTP " + (int)response.StatusCode);
                            if ((int)response.StatusCode == 429) RateLimiter.Pause(5);
                        }
                        else
                        {
                            object root = Json.Parse(json);
                            object responseData = JsonUtil.Get(root, "responseData");
                            string translated = JsonUtil.GetString(responseData, "translatedText");
                            if (translated == null)
                            {
                                last = new Exception("MyMemory response has no translatedText");
                                return TranslationResult.Fail(last.Message);
                            }

                            string upper = translated.TrimStart();
                            if (upper.StartsWith("'AUTO' IS", StringComparison.OrdinalIgnoreCase) ||
                                upper.StartsWith("QUERY LENGTH", StringComparison.OrdinalIgnoreCase) ||
                                upper.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                            {
                                return TranslationResult.Fail(Trim(translated, 200));
                            }

                            translated = WebUtility.HtmlDecode(translated);
                            if (translated.Length == 0) return TranslationResult.Fail("MyMemory returned an empty translation");
                            return TranslationResult.Ok(translated, sourceLanguage);
                        }
                    }
                }
                catch (Exception ex)
                {
                    last = ex;
                }
                Thread.Sleep(700);
            }

            return TranslationResult.Fail(last == null ? "unknown error" : Trim(last.Message, 300));
        }

        private static void SplitOuterWhitespace(string text, out string prefix, out string core, out string suffix)
        {
            int start = 0;
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            int end = text.Length - 1;
            while (end >= start && char.IsWhiteSpace(text[end])) end--;
            prefix = text.Substring(0, start);
            suffix = text.Substring(end + 1);
            core = text.Substring(start, end - start + 1);
        }

        private static List<string> SplitChunks(string text)
        {
            List<string> chunks = new List<string>();
            int start = 0;
            while (start < text.Length)
            {
                int end = Math.Min(text.Length, start + MaxChunk);
                if (end < text.Length)
                {
                    int minimum = start + MaxChunk / 2;
                    int cut = -1;
                    for (int i = end; i > minimum; i--)
                    {
                        char c = text[i - 1];
                        if (c == '\n' || c == '.' || c == '!' || c == '?' ||
                            c == '\u3002' || c == '\uFF01' || c == '\uFF1F')
                        {
                            cut = i;
                            break;
                        }
                    }
                    if (cut < 0)
                    {
                        for (int i = end; i > minimum; i--)
                        {
                            if (char.IsWhiteSpace(text[i - 1])) { cut = i; break; }
                        }
                    }
                    if (cut > start) end = cut;
                    else if (end > start + 1 && char.IsHighSurrogate(text[end - 1])) end--;
                }
                chunks.Add(text.Substring(start, end - start));
                start = end;
            }
            if (chunks.Count == 0) chunks.Add(text);
            return chunks;
        }

        private static string Trim(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= max ? text : text.Substring(0, max);
        }
    }

    internal sealed class FallbackTranslator : ITranslator
    {
        private readonly ITranslator[] _translators;

        public FallbackTranslator(ITranslator[] translators)
        {
            List<ITranslator> list = new List<ITranslator>();
            if (translators != null)
            {
                for (int i = 0; i < translators.Length; i++)
                {
                    if (translators[i] != null) list.Add(translators[i]);
                }
            }
            _translators = list.ToArray();

            StringBuilder name = new StringBuilder();
            for (int i = 0; i < _translators.Length; i++)
            {
                if (i > 0) name.Append(" -> ");
                name.Append(_translators[i].Name);
            }
            _name = name.Length == 0 ? "None" : name.ToString();
        }

        private readonly string _name;

        public string Name { get { return _name; } }

        public TranslationResult Translate(string text, string targetLanguage)
        {
            TranslationResult last = new TranslationResult();
            bool hasLast = false;
            for (int i = 0; i < _translators.Length; i++)
            {
                TranslationResult result = _translators[i].Translate(text, targetLanguage);
                if (result.Success) return result;
                last = result;
                hasLast = true;
            }
            return hasLast ? last : TranslationResult.Fail("No translation providers are configured");
        }
    }
}
