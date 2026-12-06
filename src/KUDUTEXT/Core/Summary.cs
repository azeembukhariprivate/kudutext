// A short summary of a long recording, made on this PC: the text is cut into parts that fit the summary model, each
// part is noted down, and the notes are put together into the summary. The model (Qwen3, Apache-2.0) runs in
// llama.cpp's llama-server next to KUDUTEXT, reached only on this PC (127.0.0.1); nothing leaves the PC.
// lang.py: only Lang.T texts (the instructions to the model stay in English)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kudutext.Core
{
    /// <summary>
    /// The model that writes summaries: Qwen3-4B (Apache-2.0) from Qwen's own page on Hugging Face, at a fixed version,
    /// downloaded once into the models folder and kept only when its SHA-256 matches.
    /// </summary>
    public sealed class SummaryModel
    {
        /// <summary>Its file name.</summary>
        public string FileName { get; set; }
        /// <summary>Where it's downloaded from (a fixed version of the page, so the file never changes).</summary>
        public string Url { get; set; }
        /// <summary>Its size in bytes.</summary>
        public long Size { get; set; }
        /// <summary>Its SHA-256 checksum (it's kept only when it matches).</summary>
        public string Sha256 { get; set; }

        /// <summary>The model the app uses.</summary>
        public static readonly SummaryModel Usual = new SummaryModel
        {
            FileName = "Qwen3-4B-Q4_K_M.gguf",
            Url = "https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/bc640142c66e1fdd12af0bd68f40445458f3869b/Qwen3-4B-Q4_K_M.gguf",
            Size = 2497280256,
            Sha256 = "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5"
        };

        /// <summary>A much smaller model of the same family, for the self-test only.</summary>
        public static readonly SummaryModel Small = new SummaryModel
        {
            FileName = "Qwen3-0.6B-Q8_0.gguf",
            Url = "https://huggingface.co/Qwen/Qwen3-0.6B-GGUF/resolve/23749fefcc72300e3a2ad315e1317431b06b590a/Qwen3-0.6B-Q8_0.gguf",
            Size = 639446688,
            Sha256 = "9465e63a22add5354d9bb4b99e90117043c7124007664907259bd16d043bb031"
        };

        /// <summary>The model in use (the self-test sets the small one).</summary>
        public static SummaryModel Current { get; set; } = Usual;

        /// <summary>Where it's kept on this PC.</summary>
        public string PathOf => Path.Combine(SpeechModels.Folder, FileName);

        /// <summary>True when it's downloaded and was checked.</summary>
        public bool IsReady => File.Exists(PathOf) && File.Exists(PathOf + ".ok") && File.ReadAllText(PathOf + ".ok").Trim() == Sha256;

        /// <summary>Downloads it (carrying on after a drop), checks it, and keeps it.</summary>
        public async Task Download(HttpClient http, Action<long, long> progress, CancellationToken cancel, string url = null)
        {
            Directory.CreateDirectory(SpeechModels.Folder);
            var part = PathOf + ".part";
            await Downloads.Fetch(http, url ?? Url, part, Size, p => string.Equals(Downloads.Sha256Of(p), Sha256, StringComparison.OrdinalIgnoreCase),
                "the summary model", progress, cancel).ConfigureAwait(false);
            if (File.Exists(PathOf)) File.Delete(PathOf);
            File.Move(part, PathOf);
            File.WriteAllText(PathOf + ".ok", Sha256);
        }

        /// <summary>Removes it (and a part downloaded), to free the space.</summary>
        public void Remove()
        {
            foreach (var f in new[] { PathOf, PathOf + ".ok", PathOf + ".part" })
                if (File.Exists(f)) File.Delete(f);
        }
    }

    /// <summary>Why a summary couldn't be made, in plain words.</summary>
    public sealed class SummaryException : Exception
    {
        /// <summary>A summary couldn't be made: the message says why, in plain words.</summary>
        public SummaryException(string message, Exception inner = null) : base(message, inner)
        {
        }
    }

    /// <summary>
    /// Makes a summary from a transcript by asking the model (through <c>ask</c>: the instructions, the text, and the most
    /// words to write back). Long texts are cut into parts; each part is noted down, and the notes are put together.
    /// </summary>
    public static class Summarizer
    {
        /// <summary>The room the model has (tokens), as llama-server is started with.</summary>
        public const int Context = 8192;
        /// <summary>The most tokens of text in one part (room is left for the instructions and the answer).</summary>
        public const int PartTokens = 5000;
        /// <summary>The most tokens written for a part's notes.</summary>
        public const int NoteTokens = 500;
        /// <summary>The most tokens written for the summary.</summary>
        public const int SummaryTokens = 900;

        /// <summary>Asks the model: instructions, text, the most tokens to write back.</summary>
        public delegate Task<string> AskFn(string instructions, string text, int most, CancellationToken cancel);

        /// <summary>
        /// About how many tokens a text takes, never fewer than it really does: the model's pieces are about four
        /// letters of English, but often one letter or less of Malayalam, Hindi, Arabic or Chinese.
        /// </summary>
        public static int Tokens(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int plain = 0, other = 0;
            foreach (var c in text)
            {
                if (c < 128) plain++;
                else other++;
            }
            return (int)Math.Ceiling(plain / 3.0 + other * 1.5);
        }

        /// <summary>
        /// The transcript as lines for the model: a time every so often (to say where things are), and who speaks when
        /// speakers were found.
        /// </summary>
        public static List<string> Lines(Transcript t)
        {
            var lines = new List<string>();
            long lastTime = long.MinValue;
            string lastWho = null;
            foreach (var s in t.Segments)
            {
                var text = (s.Text ?? string.Empty).Trim();
                if (text.Length == 0) continue;
                var who = t.SpeakerOf(s);
                var sb = new StringBuilder();
                if (s.StartMs - lastTime >= 60000 || lastTime == long.MinValue)
                {
                    sb.Append('[').Append(Clock(s.StartMs)).Append("] ");
                    lastTime = s.StartMs;
                }
                if (who != null && who != lastWho) sb.Append(who).Append(": ");
                lastWho = who ?? lastWho;
                sb.Append(text);
                lines.Add(sb.ToString());
            }
            return lines;
        }

        /// <summary>A time as "m:ss" or "h:mm:ss".</summary>
        public static string Clock(long ms)
        {
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1
                ? ((int)t.TotalHours).ToString(CultureInfo.InvariantCulture) + t.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
                : ((int)t.TotalMinutes).ToString(CultureInfo.InvariantCulture) + t.ToString(@"\:ss", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Cuts lines into parts of at most <paramref name="most"/> tokens, between lines (a line too long on its own is
        /// cut between words, or anywhere).
        /// </summary>
        public static List<string> Parts(IEnumerable<string> lines, int most)
        {
            var parts = new List<string>();
            var part = new StringBuilder();
            int size = 0;
            void Close()
            {
                if (part.Length > 0) parts.Add(part.ToString());
                part.Clear();
                size = 0;
            }
            foreach (var whole in lines)
            {
                foreach (var line in Split(whole, most))
                {
                    var n = Tokens(line) + 1;
                    if (size + n > most) Close();
                    if (part.Length > 0) part.Append('\n');
                    part.Append(line);
                    size += n;
                }
            }
            Close();
            return parts;
        }

        /// <summary>A line too long for a part, cut between words where it can be.</summary>
        private static IEnumerable<string> Split(string line, int most)
        {
            while (Tokens(line) > most - 1)
            {
                // The longest start that fits, ending at a space when there's one in its second half.
                int lo = 1, hi = line.Length - 1;
                while (lo < hi)
                {
                    var mid = (lo + hi + 1) / 2;
                    if (Tokens(line.Substring(0, mid)) <= most - 1) lo = mid;
                    else hi = mid - 1;
                }
                var cut = line.LastIndexOf(' ', lo - 1, lo);
                if (cut < lo / 2) cut = lo;
                if (char.IsHighSurrogate(line[cut - 1])) cut--;
                yield return line.Substring(0, cut).TrimEnd();
                line = line.Substring(cut).TrimStart();
            }
            if (line.Length > 0) yield return line;
        }

        /// <summary>Notes cut down so that together they fit in <paramref name="most"/> tokens (each keeps its start).</summary>
        public static List<string> Shorten(IList<string> notes, int most)
        {
            var share = Math.Max(8, most / Math.Max(1, notes.Count) - 2);
            return notes.Select(n => Tokens(n) <= share ? n : Split(n.Replace(Environment.NewLine, "\n"), share).First()).ToList();
        }

        /// <summary>The language to write in: the transcript's, by its English name ("Malayalam"); English when not known.</summary>
        public static string LanguageName(Transcript t)
        {
            var code = t.Language;
            return string.IsNullOrEmpty(code) || code == "auto" || !Languages.Known(code) ? "English" : Languages.Name(code);
        }

        /// <summary>The instructions for noting down one part of several.</summary>
        public static string PartInstructions(string language, int number, int count) =>
            $"You are given part {number} of {count} of a transcript of a recording, made by speech recognition, so some words may be wrong. " +
            "Write short notes of what this part is about: the main points, decisions, names, numbers and dates said, and anything someone promised to do. " +
            "Use a short list with a dash at the start of each point. Don't add anything that wasn't said. " +
            $"Write in {language}.";

        /// <summary>The instructions for the summary (from the whole text, or from the notes of its parts).</summary>
        public static string SummaryInstructions(string language, bool fromNotes) =>
            (fromNotes
                ? "You are given notes made, part by part, from a transcript of a long recording. "
                : "You are given a transcript of a recording, made by speech recognition, so some words may be wrong. ") +
            "Write a short summary of the whole recording for someone who didn't hear it. " +
            "Start with two or three sentences saying what it is about. " +
            "Then, under the heading \"Main points\", a short list with a dash at the start of each point. " +
            "If decisions were made or someone said they would do something, add them under the heading \"To do\". " +
            "Use plain everyday words. Don't add anything that wasn't said. " +
            $"Write in {language}.";

        /// <summary>
        /// Takes the model's own thinking out of an answer (some models write it between &lt;think&gt; marks), and trims it.
        /// </summary>
        public static string Clean(string answer)
        {
            var text = Regex.Replace(answer ?? string.Empty, @"<think>.*?</think>", string.Empty, RegexOptions.Singleline);
            var open = text.IndexOf("<think>", StringComparison.Ordinal);
            if (open >= 0) text = text.Substring(0, open);
            text = text.Replace("\r\n", "\n").Trim();
            return Regex.Replace(text, @"\n{3,}", "\n\n").Replace("\n", Environment.NewLine);
        }

        /// <summary>
        /// Makes the summary of a transcript. <paramref name="progress"/> gets the step done and the number of steps.
        /// Throws SummaryException when there's nothing to sum up or the model gives nothing back.
        /// </summary>
        public static async Task<string> Run(Transcript t, AskFn ask, Action<int, int> progress, CancellationToken cancel)
        {
            var lines = Lines(t);
            if (lines.Count == 0) throw new SummaryException(Lang.T("There's no speech in it to sum up."));
            var language = LanguageName(t);
            var parts = Parts(lines, PartTokens);
            if (parts.Count == 1)
            {
                progress?.Invoke(0, 1);
                var only = Clean(await ask(SummaryInstructions(language, false), parts[0], SummaryTokens, cancel).ConfigureAwait(false));
                progress?.Invoke(1, 1);
                return only.Length > 0 ? only : throw new SummaryException(Lang.T("The summary model gave no answer."));
            }

            // Each part is noted down, then the notes are put together (themselves in parts, if there are many).
            var steps = parts.Count + 1;
            var done = 0;
            progress?.Invoke(done, steps);
            var notes = new List<string>();
            for (int i = 0; i < parts.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var note = Clean(await ask(PartInstructions(language, i + 1, parts.Count), parts[i], NoteTokens, cancel).ConfigureAwait(false));
                if (note.Length > 0) notes.Add(note);
                progress?.Invoke(++done, steps);
            }
            if (notes.Count == 0) throw new SummaryException(Lang.T("The summary model gave no answer."));
            while (Tokens(string.Join("\n\n", notes)) > PartTokens)
            {
                // Too many notes for one go: they're put together a few at a time first.
                var groups = Parts(notes.Select(n => n.Replace(Environment.NewLine, "\n")), PartTokens);
                if (groups.Count >= notes.Count)
                {
                    // Each note is too long to put any two together: each is shortened to its share instead.
                    notes = Shorten(notes, PartTokens);
                    break;
                }
                steps += groups.Count;
                var shorter = new List<string>();
                for (int i = 0; i < groups.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var note = Clean(await ask(PartInstructions(language, i + 1, groups.Count), groups[i], NoteTokens, cancel).ConfigureAwait(false));
                    if (note.Length > 0) shorter.Add(note);
                    progress?.Invoke(++done, steps);
                }
                if (shorter.Count == 0) break;
                notes = shorter;
            }
            if (Tokens(string.Join("\n\n", notes)) > PartTokens) notes = Shorten(notes, PartTokens);
            cancel.ThrowIfCancellationRequested();
            var summary = Clean(await ask(SummaryInstructions(language, true), string.Join("\n\n", notes), SummaryTokens, cancel).ConfigureAwait(false));
            progress?.Invoke(steps, steps);
            return summary.Length > 0 ? summary : throw new SummaryException(Lang.T("The summary model gave no answer."));
        }

        /// <summary>Where a file's summary is kept, beside its text.</summary>
        public static string FileOf(Job job) => Path.ChangeExtension(JobList.TranscriptFile(job), ".summary.txt");

        /// <summary>A kept summary, or null.</summary>
        public static string Load(Job job)
        {
            try { return File.Exists(FileOf(job)) ? File.ReadAllText(FileOf(job), Encoding.UTF8) : null; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        /// <summary>Keeps a summary beside the file's text.</summary>
        public static void Save(Job job, string summary)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileOf(job)));
            File.WriteAllText(FileOf(job), summary, new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// The requests and answers llama-server understands (its chat address, as OpenAI's): written and read here so they
    /// can be tested without the engine.
    /// </summary>
    public static class ChatJson
    {
        [DataContract]
        private sealed class Message
        {
            [DataMember(Name = "role", Order = 1)] public string Role { get; set; }
            [DataMember(Name = "content", Order = 2)] public string Content { get; set; }
        }

        [DataContract]
        private sealed class Request
        {
            [DataMember(Name = "messages", Order = 1)] public List<Message> Messages { get; set; }
            [DataMember(Name = "max_tokens", Order = 2)] public int MaxTokens { get; set; }
            [DataMember(Name = "temperature", Order = 3)] public double Temperature { get; set; }
            [DataMember(Name = "top_p", Order = 4)] public double TopP { get; set; }
            [DataMember(Name = "top_k", Order = 5)] public int TopK { get; set; }
            [DataMember(Name = "stream", Order = 6)] public bool Stream { get; set; }
        }

        [DataContract]
        private sealed class Answer
        {
            [DataMember(Name = "choices")] public List<Choice> Choices { get; set; }
        }

        [DataContract]
        private sealed class Choice
        {
            [DataMember(Name = "message")] public Message Message { get; set; }
        }

        /// <summary>
        /// A request: the instructions as the system message, the text as the user's, and the most tokens to write. The
        /// sampling is what Qwen suggests for answers without thinking.
        /// </summary>
        public static string Ask(string instructions, string text, int most)
        {
            var r = new Request
            {
                Messages = new List<Message>
                {
                    new Message { Role = "system", Content = instructions },
                    new Message { Role = "user", Content = text }
                },
                MaxTokens = most,
                Temperature = 0.7,
                TopP = 0.8,
                TopK = 20,
                Stream = false
            };
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(Request)).WriteObject(ms, r);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        /// <summary>The words in an answer, or null when it has none.</summary>
        public static string Words(string json)
        {
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json ?? string.Empty)))
                {
                    var a = (Answer)new DataContractJsonSerializer(typeof(Answer)).ReadObject(ms);
                    return a?.Choices?.FirstOrDefault()?.Message?.Content;
                }
            }
            catch (Exception ex) when (ex is SerializationException || ex is InvalidCastException || ex is ArgumentException)
            {
                return null;
            }
        }
    }
}
