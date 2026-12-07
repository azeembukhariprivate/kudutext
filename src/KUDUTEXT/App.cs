// The app's start: reads the command line (files to add, the self-test), keeps to one running copy, applies the theme
// and language, and catches errors nobody expected.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Kudutext.Core;
using Kudutext.Views;

namespace Kudutext
{
    public static class Program
    {
        /// <summary>The runner the commands for scripts use: Windows' readers, the engine next to the app, the voice model.</summary>
        public static Runner ScriptRunner() => new Runner
        {
            Decode = AudioReader.Convert,
            Transcribe = (model, audio, language, translate, progress, cancel) => Whisper.Run(MainWindow.EnginePath, model, audio, language, translate, progress, cancel),
            FindSpeakers = (t, samples, count, progress, cancel) =>
            {
                using (var voices = new OnnxVoicePrints(VoiceModel.PathOf)) Speakers.Assign(t, samples, voices, count, progress, cancel);
            }
        };

        /// <summary>
        /// KUDUTEXT.exe                          open
        /// KUDUTEXT.exe file...                  open and add these videos or recordings to the list
        /// KUDUTEXT.exe --transcribe file...     commands for scripts, no window (--help lists them)
        /// KUDUTEXT.exe --self-test --model ggml-tiny.bin --samples folder-with-jfk.mp3 --ffmpeg ffmpeg-essentials.zip   automated checks for the build
        /// </summary>
        [STAThread]
        public static int Main(string[] args)
        {
            Portable.Start(); // a portable copy keeps everything next to itself
            // Commands for scripts: no window, and not stopped by an open KUDUTEXT (Core/Commands.cs; --help lists them).
            if (Commands.IsScript(args))
            {
                Whisper.SafePath = AudioReader.ShortPath;
                Commands.MakeRunner = ScriptRunner;
                return Commands.Run(args);
            }

            var app = new App();
            if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                string Value(string name)
                {
                    var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
                }
                return app.RunSelfTest(Value("--model"), Value("--samples"), Value("--ffmpeg"));
            }

            // One copy at a time: two would share (and fight over) the same list.
            using (var mutex = new Mutex(true, @"Local\KUDUTEXT-" + Environment.UserName, out var first))
            {
                if (!first)
                {
                    MessageBox.Show("KUDUTEXT is already open.", AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Information);
                    return 0;
                }
                return app.Run(args.Where(a => !a.StartsWith("--")).Select(Full).Where(a => a != null).ToArray());
            }
        }

        /// <summary>A path made whole (relative to the folder KUDUTEXT was started in).</summary>
        private static string Full(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return null; }
        }
    }

    public sealed class App : Application
    {
        /// <summary>Opens the main window with the files given (or hands them to the copy already running).</summary>
        public int Run(string[] files)
        {
            Startup += (s, e) =>
            {
                Init();
                var window = new MainWindow();
                MainWindow = window;
                window.Show();
                if (files.Length > 0) window.Add(files);
            };
            return Run();
        }

        /// <summary>
        /// Runs the self-test with the tiny speech model, the sample recordings and FFmpeg given, and ends with 0 when
        /// it passed.
        /// </summary>
        public int RunSelfTest(string model, string samples, string ffmpeg)
        {
            var code = 1;
            Startup += (s, e) =>
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                DispatcherUnhandledException += OnUnhandledException;
                code = SelfTest.Run(model, samples, ffmpeg);
                Shutdown(code);
            };
            Run();
            return code;
        }

        /// <summary>The theme, the language and the error catchers, set up once.</summary>
        private void Init()
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            DispatcherUnhandledException += OnUnhandledException;
            SafetyNet.Install(); // says so if an error behind the window closes the app
            LangUi.Start(); // the app in the chosen language
            ThemeManager.Init(Settings.Theme);
            ThemeManager.WatchSystem();
        }

        /// <summary>
        /// An error nobody expected: told in plain words and written to the log, instead of the app just closing.
        /// </summary>
        private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            if (SelfTest.Running)
            {
                SelfTest.Errors.Add(e.Exception.ToString());
                e.Handled = true;
                return;
            }
            Dialogs.Error(MainWindow?.IsVisible == true ? MainWindow : null, "Something went wrong:\n\n" + e.Exception.Message);
            e.Handled = true;
        }
    }
}
