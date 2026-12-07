// The commands for scripts: files turned into subtitles and text without a window, and mistakes in the command line.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kudutext.Core;

namespace Kudutext.Tests
{
    public static partial class Program
    {
        /// <summary>Runs a command as a script would: its exit code and what it wrote.</summary>
        private static (int Code, string Output) Script(params string[] args)
        {
            var output = new StringWriter();
            ScriptOutput.Capture = output;
            try
            {
                return (Commands.Run(args), output.ToString().Replace("\r\n", "\n"));
            }
            finally
            {
                ScriptOutput.Capture = null;
            }
        }

        private static void TestScriptCommands()
        {
            var dir = Folder("script");
            var talk = Path.Combine(dir, "talk.mp4");
            var song = Path.Combine(dir, "song.mkv");
            File.WriteAllText(talk, "video");
            File.WriteAllText(song, "sound");

            // The model is there already, so nothing is downloaded.
            var fast = SpeechModels.Find("fast");
            Directory.CreateDirectory(SpeechModels.Folder);
            File.WriteAllText(SpeechModels.PathOf(fast), "model");
            File.WriteAllText(SpeechModels.PathOf(fast) + ".ok", fast.Sha1);
            var heard = new List<string>();
            var failing = new HashSet<string>();
            Commands.MakeRunner = () =>
            {
                var r = FakeRunner(heard);
                var decode = r.Decode;
                r.Decode = (source, wav, progress, cancel) =>
                {
                    if (failing.Contains(source)) throw new AudioException("No sound could be read from this file.");
                    return decode(source, wav, progress, cancel);
                };
                return r;
            };
            try
            {
                var one = Script("--transcribe", talk, "--model", "fast");
                Equal(ScriptExit.Done, one.Code, "done: 0 (" + one.Output + ")");
                Check(File.Exists(Path.Combine(dir, "talk.srt")) && File.Exists(Path.Combine(dir, "talk.txt")) && !File.Exists(Path.Combine(dir, "talk.vtt")), "srt and txt beside it");
                Check(one.Output.Contains("talk.mp4...") && one.Output.Contains("Done: 2 lines in English, 0:43 long.") && one.Output.Contains(Path.Combine(dir, "talk.srt")), "what was done: " + one.Output);
                Check(!one.Output.Contains("Getting the"), "nothing downloaded");
                Check(heard.Last().EndsWith("|auto|False|" + fast.FileName), "the language found by itself, the model asked for: " + heard.Last());
                Check(!Directory.Exists(JobList.Folder) || Directory.GetFiles(JobList.Folder, "*.json", SearchOption.AllDirectories).All(f => !f.Contains("Texts")), "no text left in the data folder");

                // Again: a new name, never over the first files.
                var again = Script("--transcribe", talk, "--model", "fast", "--as", "vtt,.SRT", "--language", "ML", "--translate");
                Equal(ScriptExit.Done, again.Code, "again: 0");
                Check(File.Exists(Path.Combine(dir, "talk.vtt")) && File.Exists(Path.Combine(dir, "talk (2).srt")), "a new name for the srt: " + again.Output);
                Check(heard.Last().Contains("|ml|True|"), "the language and translating: " + heard.Last());

                // Into a folder, two files, one of which can't be read.
                var subs = Path.Combine(dir, "subs");
                failing.Add(song);
                var two = Script("--transcribe", talk, song, "--model", "fast", "--to", subs, "--as", "txt");
                Equal(ScriptExit.Found, two.Code, "some done: 1");
                Check(File.Exists(Path.Combine(subs, "talk.txt")) && !File.Exists(Path.Combine(subs, "song.txt")), "only the one done: " + two.Output);
                Check(two.Output.Contains("Couldn't be done: No sound could be read from this file.") && two.Output.Contains("1 of 2 files done."), "how it went: " + two.Output);
                Equal(ScriptExit.Failed, Script("--transcribe", song, "--model", "fast", "--to", subs).Code, "none done: 3");
            }
            finally
            {
                Commands.MakeRunner = null;
            }

            // --speakers with and without a number, and never taking a file name.
            var cmd = ScriptArgs.Parse(new[] { "--transcribe", talk, "--speakers", "3" }, "translate");
            Check(Commands.Jobs(cmd, out _, out _).Single().SpeakerCount == 3, "speakers: 3");
            var bare = Commands.Jobs(ScriptArgs.Parse(Commands.Speakers(new[] { "--transcribe", "--speakers", talk }), "translate"), out var formats, out var folder);
            Check(bare.Single().FindSpeakers && bare.Single().SpeakerCount == 0 && bare.Single().File == talk, "--speakers alone: as many as there are");
            Check(formats.SequenceEqual(new[] { "srt", "txt" }) && folder == null, "the usual kinds, beside the file");
            Equal(SpeechModels.Default.Id, bare.Single().Model, "the usual model");

            // --languages, help.
            var langs = Script("--languages");
            Check(langs.Code == 0 && langs.Output.Contains("ml    Malayalam") && langs.Output.Contains("auto "), "languages: " + langs.Output.Substring(0, Math.Min(200, langs.Output.Length)));
            var help = Script("--help");
            Check(help.Code == 0 && help.Output.Contains("kudutext --transcribe <file>") && help.Output.Contains("Exit codes:"), "help");
            Check(Commands.IsScript(new[] { "--transcribe", "a.mp4" }) && Commands.IsScript(new[] { "--languages" }) && !Commands.IsScript(new[] { "a.mp4" }) &&
                  !Commands.IsScript(new[] { "--self-test", "--model", "x" }), "script command lines");

            // Mistakes.
            Equal(ScriptExit.WrongUse, Script("--transcribe").Code, "no file");
            Equal(ScriptExit.WrongUse, Script("--transcribe", Path.Combine(dir, "none.mp4")).Code, "a file that isn't there");
            var notes = Path.Combine(dir, "notes.txt");
            File.WriteAllText(notes, "x");
            Equal(ScriptExit.WrongUse, Script("--transcribe", notes).Code, "not a video or recording");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--as", "pdf").Code, "a kind it can't write");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--as", ",").Code, "no kind");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--model", "huge").Code, "a model that isn't there");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--language", "xx").Code, "a language that isn't there");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--speakers", "50").Code, "too many speakers");
            Equal(ScriptExit.WrongUse, Script("--transcribe", talk, "--colour").Code, "an option it doesn't know");
            Equal(ScriptExit.WrongUse, Script("--languages", "en").Code, "--languages takes nothing");
        }

    }
}
