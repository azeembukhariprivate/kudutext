// KUDUTEXT's commands for scripts (no window): turn videos and recordings into subtitle and text files, on this PC.
// What this writes stays in English. lang.py: only Lang.T texts
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Kudutext.Core
{
    public static class Commands
    {
        /// <summary>What --help shows.</summary>
        public const string HelpText =
@"Commands for scripts (they open no window; everything is done on this PC):

  kudutext --transcribe <file> [<file>...] [--as srt,vtt,txt] [--to <folder>] [--model fast|good|best]
                        [--language <code>] [--translate] [--speakers [<how many>]]
      Writes down what's said in each video or recording, one after another, and saves it next to the file
      (or in --to) as subtitles and text. A file already there is never replaced: a new name is used.
      --as                   the kinds of file, with commas between: srt, vtt and txt (srt,txt unless given)
      --model                fast, good (the usual) or best; downloaded once, the first time
      --language <code>      the language spoken, like en or ml (found by itself unless given; --languages lists them)
      --translate            write it down in English, whatever the language spoken
      --speakers [<n>]       say who speaks each line (how many speak, when you know); the voice model is
                             downloaded once, the first time
      Exit code 0 when every file was done, 1 when some couldn't be, 3 when none could.

  kudutext --languages
      The languages and their codes.

  kudutext --help | --version";

        /// <summary>Makes the runner that reads sound and listens (set by Program.Main; the tests use a stand-in).</summary>
        public static Func<Runner> MakeRunner { get; set; }

        /// <summary>Where the speech and voice models come from (the self-test's own copies; null for the usual places).</summary>
        public static string ModelUrl { get; set; }
        public static string VoiceModelUrl { get; set; }

        /// <summary>True when the command line asks for a script command rather than a window.</summary>
        public static bool IsScript(string[] args)
        {
            var first = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant();
            return first == "--transcribe" || first == "--languages" || first == "--help" || first == "--version" || args.Any(a => a == "-h" || a == "/?");
        }

        /// <summary>Runs a script command and returns its exit code.</summary>
        public static int Run(string[] args) => ScriptOutput.Run(() =>
        {
            if (args.Any(a => a == "-h" || a == "/?")) return ScriptOutput.Help(HelpText);
            var cmd = ScriptArgs.Parse(Speakers(args), "translate");
            switch (cmd.Command)
            {
                case "help": return ScriptOutput.Help(HelpText);
                case "version":
                    ScriptOutput.Line($"{AppInfo.Name} {AppInfo.VersionText}");
                    return ScriptExit.Done;
                case "languages":
                    if (cmd.Plain.Count > 0) throw new ScriptUsageException("--languages takes nothing after it.");
                    cmd.NothingElse();
                    foreach (var l in Languages.All) ScriptOutput.Line($"{l.Key,-5} {l.Value}");
                    return ScriptExit.Done;
                case "transcribe": return Transcribe(cmd);
                default: throw new ScriptUsageException($"Unknown command --{cmd.Command}.");
            }
        });

        /// <summary>"--speakers" with no number after it gets "0" (as many as there are), so it never takes a file name.</summary>
        public static IEnumerable<string> Speakers(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                yield return args[i];
                if (string.Equals(args[i], "--speakers", StringComparison.OrdinalIgnoreCase) &&
                    !(i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                    yield return "0";
            }
        }

        /// <summary>What a --transcribe command line asks for: the jobs, the kinds of file and the folder.</summary>
        public static List<Job> Jobs(ScriptArgs cmd, out List<string> formats, out string folder)
        {
            var files = cmd.AtLeastOne("one or more videos or recordings");
            var asText = cmd.Value("as", "srt,txt");
            formats = asText.Split(',').Select(f => f.Trim().TrimStart('.').ToLowerInvariant()).Where(f => f.Length > 0).Distinct().ToList();
            var unknown = formats.FirstOrDefault(f => !SubtitleFiles.Known.Contains(f));
            if (unknown != null || formats.Count == 0) throw new ScriptUsageException("--as takes srt, vtt and txt, with commas between.");
            folder = cmd.Value("to");
            if (folder != null) folder = Path.GetFullPath(folder);
            var modelId = cmd.Choice("model", SpeechModels.Default.Id, SpeechModels.All.Select(m => m.Id).Concat(new[] { SpeechModels.Tiny.Id }).ToArray());
            var language = (cmd.Value("language", "auto") ?? "auto").ToLowerInvariant();
            if (!Languages.All.Any(l => l.Key == language)) throw new ScriptUsageException($"There's no language with the code \"{language}\". --languages lists them.");
            var translate = cmd.Has("translate");
            var speakers = cmd.Has("speakers");
            var count = speakers ? cmd.Number("speakers", 0, 0, 20) : 0;
            cmd.NothingElse();

            var jobs = new List<Job>();
            foreach (var f in files)
            {
                var full = Path.GetFullPath(f);
                if (!File.Exists(full)) throw new ScriptUsageException($"\"{f}\" can't be found.");
                if (!JobList.Kinds.Contains(Path.GetExtension(full).ToLowerInvariant()))
                    throw new ScriptUsageException($"\"{Path.GetFileName(full)}\" isn't a kind of video or recording KUDUTEXT reads.");
                jobs.Add(new Job { File = full, Model = modelId, Language = language, Translate = translate, FindSpeakers = speakers, SpeakerCount = count });
            }
            return jobs;
        }

        /// <summary>--transcribe: each file in turn, and how it went.</summary>
        private static int Transcribe(ScriptArgs cmd)
        {
            var jobs = Jobs(cmd, out var formats, out var folder);
            var model = SpeechModels.Find(jobs[0].Model);
            if (!SpeechModels.IsReady(model))
            {
                ScriptOutput.Line($"Getting the {model.Name} speech model ({Format.Size(model.Size)}, only this once)...");
                Fetch((http, progress, cancel) => SpeechModels.Download(http, model, progress, cancel, ModelUrl));
            }
            if (jobs[0].FindSpeakers && !VoiceModel.IsReady)
            {
                ScriptOutput.Line("Getting the voice model that tells speakers apart (only this once)...");
                Fetch((http, progress, cancel) => VoiceModel.Download(http, progress, cancel, VoiceModelUrl));
            }

            var runner = MakeRunner?.Invoke() ?? throw new InvalidOperationException("The speech engine isn't there.");
            var done = 0;
            foreach (var job in jobs)
            {
                ScriptOutput.Line($"{job.FileName}...");
                var last = -1;
                runner.Do(job, formats, folder, () =>
                {
                    if (job.Percent / 10 == last) return;
                    last = job.Percent / 10;
                    ScriptOutput.Progress($"\r  {job.Step ?? "Done"}: {job.Percent}%   ");
                }, CancellationToken.None).GetAwaiter().GetResult();
                ScriptOutput.Progress("\r" + new string(' ', 40) + "\r");
                try { File.Delete(JobList.TranscriptFile(job)); }
                catch (IOException) { /* only left in the data folder */ }
                catch (UnauthorizedAccessException) { }

                if (job.State == JobState.Done)
                {
                    done++;
                    var heard = Languages.All.FirstOrDefault(l => l.Key == job.Heard).Value ?? job.Heard;
                    ScriptOutput.Line($"  Done: {job.Lines} lines in {heard}" + (job.LengthSeconds > 0 ? $", {Length(job.LengthSeconds)} long" : string.Empty) + ".");
                    foreach (var o in job.Outputs ?? new List<string>()) ScriptOutput.Line("  " + o);
                }
                else ScriptOutput.Line("  Couldn't be done: " + (job.Error ?? "it was stopped."));
            }
            if (jobs.Count > 1) ScriptOutput.Line($"{done} of {jobs.Count} files done.");
            return done == jobs.Count ? ScriptExit.Done : done > 0 ? ScriptExit.Found : ScriptExit.Failed;
        }

        /// <summary>Downloads a model, showing how far it got.</summary>
        private static void Fetch(Func<HttpClient, Action<long, long>, CancellationToken, Task> download)
        {
            using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            {
                var last = -1L;
                try
                {
                    download(http, (got, total) =>
                    {
                        var percent = total > 0 ? got * 100 / total : 0;
                        if (percent == last) return;
                        last = percent;
                        ScriptOutput.Progress($"\r  {percent}%   ");
                    }, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
                {
                    throw new IOException("It couldn't be downloaded: " + ex.Message, ex);
                }
                ScriptOutput.Progress("\r        \r");
            }
        }

        /// <summary>A length like "1:02:03" or "4:05".</summary>
        public static string Length(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Round(seconds, MidpointRounding.AwayFromZero));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }
}
