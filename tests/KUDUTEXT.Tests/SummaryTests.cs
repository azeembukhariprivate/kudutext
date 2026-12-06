// Tests of the summary: cutting the text into parts, the instructions, cleaning the model's answer, the steps (one go,
// part by part, notes put together), the engine's requests and answers, and the summary model's download.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Kudutext.Core;

namespace Kudutext.Tests
{
    public static partial class Program
    {
        /// <summary>A transcript of numbered lines, one every 5 seconds (speakers taking turns when asked).</summary>
        private static Transcript Talk(int lines, string language = "en", bool speakers = false, string words = "we talked about the plan for the new school building")
        {
            var t = new Transcript { Language = language };
            for (int i = 0; i < lines; i++)
                t.Segments.Add(new Segment { StartMs = i * 5000, EndMs = i * 5000 + 4000, Text = $"Line {i}: {words}.", Speaker = speakers ? i / 3 % 2 : -1 });
            if (speakers) t.SpeakerNames = new List<string> { "Ann", "Ravi" };
            return t;
        }

        /// <summary>Tokens are counted generously: other scripts take far more than English.</summary>
        private static void TestSummaryTokens()
        {
            Equal(0, Summarizer.Tokens(""), "nothing");
            var english = "The quick brown fox jumps over the lazy dog.";
            Check(Summarizer.Tokens(english) >= english.Length / 4, "at least a token for every four English letters");
            var malayalam = "ഇന്ന് നമ്മൾ സ്കൂളിന്റെ പുതിയ കെട്ടിടത്തെക്കുറിച്ച് സംസാരിച്ചു";
            Check(Summarizer.Tokens(malayalam) >= malayalam.Length, "at least a token for every Malayalam letter");
        }

        /// <summary>The lines given to the model: a time each minute, a name when someone else speaks.</summary>
        private static void TestSummaryLines()
        {
            var t = Talk(30, speakers: true);
            t.Segments[4].Text = "   ";
            var lines = Summarizer.Lines(t);
            Equal(29, lines.Count, "empty lines left out");
            Check(lines[0].StartsWith("[0:00] Ann: Line 0"), "the first line with its time and speaker: " + lines[0]);
            Check(lines[1] == "Line 1: we talked about the plan for the new school building.", "same speaker, no name: " + lines[1]);
            Check(lines[3].StartsWith("Ravi: Line 3"), "a name when someone else speaks: " + lines[3]);
            Check(lines.Count(l => l.StartsWith("[")) == 3, "a time each minute (0:00, 1:00, 2:00): " + string.Join(" / ", lines.Where(l => l.StartsWith("["))));
            Check(lines.Any(l => l.StartsWith("[1:00]")), "the minute shown");
            Equal("1:02:03", Summarizer.Clock(3723000), "hours");
            Equal("2:05", Summarizer.Clock(125000), "minutes");
        }

        /// <summary>Parts never go over the size, keep every word in order, and cut a long line between words.</summary>
        private static void TestSummaryParts()
        {
            var lines = Summarizer.Lines(Talk(2000));
            var parts = Summarizer.Parts(lines, 1000);
            Check(parts.Count > 5, "several parts: " + parts.Count);
            Check(parts.All(p => Summarizer.Tokens(p) <= 1000), "none too big");
            Equal(string.Join("\n", lines), string.Join("\n", parts), "every line, in order");

            var oneLong = string.Join(" ", Enumerable.Range(0, 3000).Select(i => "word" + i));
            var cut = Summarizer.Parts(new[] { "short", oneLong }, 500);
            Check(cut.All(p => Summarizer.Tokens(p) <= 500), "a long line cut to fit");
            Check(cut.Skip(1).All(p => !p.StartsWith("ord")), "cut between words");
            Equal(oneLong.Replace(" ", ""), string.Concat(cut.Skip(1).Select(p => p.Replace("short\n", ""))).Replace(" ", "").Replace("\n", ""), "nothing lost");

            var emoji = string.Concat(Enumerable.Repeat("😀", 2000));
            foreach (var p in Summarizer.Parts(new[] { emoji }, 300))
                Check(!char.IsHighSurrogate(p[p.Length - 1]) && !char.IsLowSurrogate(p[0]), "never cut inside a letter");
        }

        /// <summary>The summary is written in the recording's language; the instructions say so.</summary>
        private static void TestSummaryLanguage()
        {
            Equal("Malayalam", Summarizer.LanguageName(Talk(1, "ml")), "Malayalam");
            Equal("English", Summarizer.LanguageName(Talk(1, null)), "unknown: English");
            Equal("English", Summarizer.LanguageName(Talk(1, "xx")), "not a known code: English");
            Check(Summarizer.SummaryInstructions("Hindi", false).EndsWith("Write in Hindi."), "the language asked for");
            Check(Summarizer.PartInstructions("Tamil", 2, 5).Contains("part 2 of 5") && Summarizer.PartInstructions("Tamil", 2, 5).EndsWith("Write in Tamil."), "which part, and the language");
            Check(Summarizer.SummaryInstructions("English", true).Contains("notes"), "from notes");
        }

        /// <summary>The model's own thinking and extra blank lines are taken out.</summary>
        private static void TestSummaryClean()
        {
            var nl = Environment.NewLine;
            Equal("The summary." + nl + nl + "- A point", Summarizer.Clean("<think>\nhmm\n</think>\n\nThe summary.\n\n\n\n- A point\n"), "thinking taken out");
            Equal("Start", Summarizer.Clean("Start\n<think>cut off"), "thinking that never ended");
            Equal("", Summarizer.Clean(null), "nothing");
        }

        /// <summary>A short text is summed up in one go.</summary>
        private static void TestSummaryOneGo()
        {
            var asked = new List<(string Instructions, string Text, int Most)>();
            var steps = new List<string>();
            var summary = Summarizer.Run(Talk(20), (i, t, m, c) =>
            {
                asked.Add((i, t, m));
                return Task.FromResult("<think></think>A short summary.");
            }, (d, s) => steps.Add(d + "/" + s), CancellationToken.None).GetAwaiter().GetResult();
            Equal("A short summary.", summary, "the answer, cleaned");
            Equal(1, asked.Count, "asked once");
            Equal(Summarizer.SummaryInstructions("English", false), asked[0].Instructions, "asked for the summary");
            Check(asked[0].Text.Contains("Line 19"), "with the whole text");
            Equal(Summarizer.SummaryTokens, asked[0].Most, "room for the summary");
            Equal("0/1,1/1", string.Join(",", steps), "progress");
        }

        /// <summary>A long text is noted down part by part, then the notes are put together.</summary>
        private static void TestSummaryPartByPart()
        {
            var t = Talk(1500, "es");
            var count = Summarizer.Parts(Summarizer.Lines(t), Summarizer.PartTokens).Count;
            Check(count >= 3, "several parts: " + count);
            var asked = new List<(string Instructions, string Text)>();
            var steps = new List<string>();
            var summary = Summarizer.Run(t, (i, x, m, c) =>
            {
                asked.Add((i, x));
                return Task.FromResult(i.StartsWith("You are given part") ? "- notes " + asked.Count : "Resumen.");
            }, (d, s) => steps.Add(d + "/" + s), CancellationToken.None).GetAwaiter().GetResult();
            Equal("Resumen.", summary, "the summary");
            Equal(count + 1, asked.Count, "each part, then the summary");
            for (int i = 0; i < count; i++)
                Equal(Summarizer.PartInstructions("Spanish", i + 1, count), asked[i].Instructions, "part " + (i + 1));
            Equal(Summarizer.SummaryInstructions("Spanish", true), asked[count].Instructions, "the summary from the notes");
            Check(Enumerable.Range(1, count).All(n => asked[count].Text.Contains("- notes " + n)), "with every part's notes");
            Equal($"{count + 1}/{count + 1}", steps.Last(), "progress to the end");
            Check(steps.Select(s => int.Parse(s.Split('/')[0])).SequenceEqual(Enumerable.Range(0, count + 2)), "one step at a time");
        }

        /// <summary>Notes too long to put together at once are put together a few at a time first.</summary>
        private static void TestSummaryLongNotes()
        {
            var t = Talk(6000);
            var calls = 0;
            var longNote = string.Join("\n", Enumerable.Range(0, 40).Select(i => "- a point that was made " + i));
            var lastText = "";
            var summary = Summarizer.Run(t, (i, x, m, c) =>
            {
                calls++;
                if (i.StartsWith("You are given notes")) lastText = x;
                return Task.FromResult(i.StartsWith("You are given part") ? longNote : "Summary.");
            }, null, CancellationToken.None).GetAwaiter().GetResult();
            Equal("Summary.", summary, "a summary");
            var parts = Summarizer.Parts(Summarizer.Lines(t), Summarizer.PartTokens).Count;
            Check(calls > parts + 1, $"notes put together first ({calls} asks for {parts} parts)");
            Check(Summarizer.Tokens(lastText) <= Summarizer.PartTokens, "the last ask fits");

            // Notes far too long (more than the model would ever write) are cut down to fit, never sent too big.
            var huge = string.Join("\n", Enumerable.Range(0, 3000).Select(i => "- a point that was made " + i));
            var sizes = new List<int>();
            Summarizer.Run(t, (i, x, m, c) =>
            {
                sizes.Add(Summarizer.Tokens(x));
                return Task.FromResult(i.StartsWith("You are given part") ? huge : "Summary.");
            }, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(sizes.All(n => n <= Summarizer.PartTokens), "every ask fits: " + sizes.Max());
        }

        /// <summary>No speech, or no answer, is said in plain words; stopping stops.</summary>
        private static void TestSummaryProblems()
        {
            Summarizer.AskFn nothing = (i, x, m, c) => Task.FromResult("<think>only thinking</think>");
            foreach (var (t, words) in new[] { (new Transcript(), "no speech"), (Talk(5), "no answer"), (Talk(1500), "no answer") })
            {
                try
                {
                    Summarizer.Run(t, nothing, null, CancellationToken.None).GetAwaiter().GetResult();
                    throw new Exception("expected a refusal");
                }
                catch (SummaryException ex)
                {
                    Check(ex.Message.Length > 10, words + ": " + ex.Message);
                }
            }
            using (var stop = new CancellationTokenSource())
            {
                var calls = 0;
                try
                {
                    Summarizer.Run(Talk(1500), (i, x, m, c) =>
                    {
                        calls++;
                        stop.Cancel();
                        return Task.FromResult("- notes");
                    }, null, stop.Token).GetAwaiter().GetResult();
                    throw new Exception("expected it to stop");
                }
                catch (OperationCanceledException)
                {
                }
                Equal(1, calls, "nothing more asked after stopping");
            }
        }

        /// <summary>The engine's request and answer: every letter kept, the words read back.</summary>
        private static void TestSummaryChatJson()
        {
            var json = ChatJson.Ask("Write in Malayalam.", "അവർ \"പറഞ്ഞു\"\n- line", 900);
            Check(json.Contains("\"role\":\"system\"") && json.Contains("\"role\":\"user\""), "instructions and text: " + json);
            Check(json.Contains("\"max_tokens\":900") && json.Contains("\"stream\":false"), "the most to write, all at once");
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var doc = System.Text.Json.JsonDocument.Parse(ms);
                Equal("അവർ \"പറഞ്ഞു\"\n- line", doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString(), "the text exactly");
            }
            var answer = "{\"choices\":[{\"finish_reason\":\"stop\",\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ചുരുക്കം.\\n- ഒന്ന്\"}}],\"created\":1,\"model\":\"m\",\"usage\":{\"completion_tokens\":5}}";
            Equal("ചുരുക്കം.\n- ഒന്ന്", ChatJson.Words(answer), "the words of an answer");
            Check(ChatJson.Words("not json") == null && ChatJson.Words("{\"choices\":[]}") == null && ChatJson.Words(null) == null, "nothing from a broken answer");

            var args = SummaryEngine.Arguments("m.gguf", 51234, 6);
            var line = string.Join(" ", args);
            Check(line.Contains("--host 127.0.0.1") && line.Contains("--port 51234"), "only this PC: " + line);
            Check(line.Contains("--reasoning off") && line.Contains("--no-webui") && line.Contains("-c " + Summarizer.Context), "no thinking, no web page, the room");
            var port = SummaryEngine.FreePort();
            Check(port > 0 && port < 65536, "a free port");
        }

        /// <summary>The summary model: kept only when its checksum matches; removed when asked.</summary>
        private static void TestSummaryModelDownload()
        {
            var body = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray();
            string sha;
            using (var h = SHA256.Create()) sha = string.Concat(h.ComputeHash(body).Select(b => b.ToString("x2")));
            var model = new SummaryModel { FileName = "summary-test.gguf", Size = body.Length, Sha256 = sha, Url = "http://127.0.0.1:1/none" };
            using (var server = new TestServer())
            using (var http = new HttpClient())
            {
                var wrong = (byte[])body.Clone();
                wrong[1000] ^= 1;
                server.Add("wrong.gguf", wrong);
                server.Add("right.gguf", body);
                try
                {
                    model.Download(http, null, CancellationToken.None, server.Url("wrong.gguf")).GetAwaiter().GetResult();
                    throw new Exception("expected a refusal");
                }
                catch (DownloadFailedException)
                {
                }
                Check(!model.IsReady && !File.Exists(model.PathOf), "a wrong file not kept");
                model.Download(http, null, CancellationToken.None, server.Url("right.gguf")).GetAwaiter().GetResult();
                Check(model.IsReady && File.ReadAllBytes(model.PathOf).SequenceEqual(body), "kept when right");
                model.Remove();
                Check(!model.IsReady && !File.Exists(model.PathOf), "removed");
            }
            Check(SummaryModel.Usual.Url.Contains("/resolve/" + "bc640142c66e1fdd12af0bd68f40445458f3869b/") && SummaryModel.Usual.Sha256.Length == 64, "a fixed version, with its checksum");
        }

        /// <summary>A summary is kept beside the file's text.</summary>
        private static void TestSummaryKept()
        {
            var job = new Job { File = Path.Combine(_root, "Meeting.mp3") };
            Check(Summarizer.Load(job) == null, "none yet");
            Summarizer.Save(job, "Kept.\r\n- ഒന്ന്");
            Equal("Kept.\r\n- ഒന്ന്", Summarizer.Load(job), "read back");
            Check(Summarizer.FileOf(job).EndsWith(job.Id + ".summary.txt"), "beside the text: " + Summarizer.FileOf(job));
        }
    }
}
