// The "Summary" window: a short summary of a finished file, made on this PC by the summary model (downloaded once),
// kept beside the file's text, copied or saved as a text file.
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Kudutext.Controls;
using Kudutext.Core;

namespace Kudutext.Views
{
    /// <summary>
    /// Shows a finished file's summary, or makes it: the summary model is downloaded the first time, then the engine
    /// reads the text on this PC. The summary is kept, so it opens straight away next time.
    /// </summary>
    public sealed class SummaryWindow : Window
    {
        /// <summary>The file summed up.</summary>
        private readonly Job _job;
        /// <summary>The summary (it can be changed before copying or saving).</summary>
        private readonly TextBox _text;
        /// <summary>A note (what's happening, done, or what went wrong).</summary>
        private readonly Border _note;
        /// <summary>The words of that note.</summary>
        private readonly TextBlock _noteText = Ui.Text(string.Empty, 12.5, wrap: true);
        /// <summary>How far it's got.</summary>
        private readonly ProgressBar _bar = new ProgressBar { Maximum = 1000, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        /// <summary>Makes the summary (again).</summary>
        private readonly Button _make;
        /// <summary>Stops it.</summary>
        private readonly Button _stop;
        /// <summary>Copies the summary.</summary>
        private readonly Button _copy;
        /// <summary>Saves it as a text file.</summary>
        private readonly Button _save;
        /// <summary>Stops the work (null when none is running).</summary>
        private CancellationTokenSource _cancel;

        /// <summary>For the self-test: where the summary model is downloaded from instead of the usual address.</summary>
        public static string ModelUrlOverride { get; set; }
        /// <summary>For the self-test: close without asking while working.</summary>
        public bool SkipClosePrompt { get; set; }

        /// <summary>Opens the window for a finished file.</summary>
        public SummaryWindow(Window owner, Job job)
        {
            _job = job;
            Width = 680;
            Height = 620;
            MinWidth = 480;
            MinHeight = 420;
            ShowInTaskbar = false;
            Dialogs.Prepare(this, "Summary · " + job.FileName, owner);

            var root = new Grid { Margin = new Thickness(24, 20, 24, 20) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var top = Ui.Column(Ui.Heading("Summary", 18), Ui.Subtle(job.FileName, 12.5, false).Margin(0, 3, 0, 12));
            root.Children.Add(top.At(0, 0));

            _text = new TextBox
            {
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalContentAlignment = VerticalAlignment.Top,
                FontSize = 13.5,
                Padding = new Thickness(10, 8, 10, 8)
            };
            System.Windows.Automation.AutomationProperties.SetName(_text, "Summary");
            _text.TextChanged += (s, e) => Refresh();
            root.Children.Add(_text.At(1, 0));

            _note = Ui.Banner("IconInfo", Ui.Column(_noteText, _bar));
            root.Children.Add(_note.Margin(0, 12, 0, 0).At(2, 0));

            var bottom = Ui.Columns(Ui.Auto, Ui.Star(), Ui.Auto);
            _copy = Ui.Button("Copy", "IconCopy", "SecondaryButton", (s, e) => Ui.Copy(_text.Text));
            _save = Ui.Button("Save as…", "IconSave", "SecondaryButton", (s, e) => SaveAs());
            bottom.Children.Add(Ui.Row(_copy, _save.Margin(8, 0, 0, 0)).At(0, 0));
            var close = Ui.Button("Close", null, "SecondaryButton", (s, e) => Close());
            close.IsCancel = true;
            _stop = Ui.Button("Stop", "IconStop", "SecondaryButton", (s, e) => Stop());
            _make = Ui.Button("Make the summary", "IconPlay", "PrimaryButton", async (s, e) => await Make());
            bottom.Children.Add(Ui.Row(close, _stop.Margin(8, 0, 0, 0), _make.Margin(8, 0, 0, 0)).At(0, 2));
            root.Children.Add(bottom.Margin(0, 16, 0, 0).At(3, 0));
            Content = root;

            var kept = Summarizer.Load(job);
            if (kept != null)
            {
                _text.Text = kept;
                ShowNote(TextChangedSince()
                    ? "The text was corrected after this summary was made. Make it again to sum up the corrected text."
                    : "Made on this PC. You can change it here before copying or saving it.");
            }
            else
            {
                ShowNote(SummaryModel.Current.IsReady
                    ? IntroText
                    : IntroText + " " + Lang.T("The summary model is downloaded once ({0}) when you start.", Format.Size(SummaryModel.Current.Size)));
            }
            Refresh();
            Closing += (s, e) =>
            {
                if (IsRunning && !SkipClosePrompt && !Dialogs.Confirm(this, "The summary is being made. Stop it and close?"))
                {
                    e.Cancel = true;
                    return;
                }
                _cancel?.Cancel();
            };
        }

        /// <summary>What making a summary does, before the first one.</summary>
        private static string IntroText => Lang.T("A summary model reads the text on this PC and writes a short summary: what it's about, the main points and anything to do. Nothing is sent anywhere. It needs about 4 GB of free memory, and a long recording can take several minutes.");

        /// <summary>True while the summary is being made.</summary>
        public bool IsRunning => _cancel != null;
        /// <summary>The summary shown.</summary>
        public string Summary => _text.Text;
        /// <summary>The note shown.</summary>
        public string Note => _noteText.Text;

        /// <summary>True when the text was saved again after the summary was made.</summary>
        private bool TextChangedSince()
        {
            try { return File.GetLastWriteTimeUtc(JobList.TranscriptFile(_job)) > File.GetLastWriteTimeUtc(Summarizer.FileOf(_job)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        /// <summary>Shows the buttons that fit.</summary>
        private void Refresh()
        {
            var has = _text.Text.Trim().Length > 0;
            _make.Visibility = IsRunning ? Visibility.Collapsed : Visibility.Visible;
            var words = Lang.T(has ? "Make it again" : "Make the summary");
            _make.Content = Ui.Label("IconPlay", words);
            System.Windows.Automation.AutomationProperties.SetName(_make, words);
            _stop.Visibility = IsRunning ? Visibility.Visible : Visibility.Collapsed;
            _copy.IsEnabled = _save.IsEnabled = has && !IsRunning;
            _text.IsReadOnly = IsRunning;
        }

        /// <summary>Shows a note, with a progress bar when `progress` is given (0 to 1).</summary>
        private void ShowNote(string text, double progress = -1)
        {
            _noteText.Text = Lang.T(text);
            _bar.Visibility = progress >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (progress >= 0) _bar.Value = progress * 1000;
        }

        /// <summary>Stops making the summary.</summary>
        public void Stop() => _cancel?.Cancel();

        /// <summary>Makes the summary (getting the model first when needed) and keeps it. True when it was made.</summary>
        public async Task<bool> Make()
        {
            if (IsRunning) return false;
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            Refresh();
            try
            {
                var model = SummaryModel.Current;
                if (!model.IsReady)
                {
                    ShowNote("Getting the summary model, once…", 0);
                    var lastShown = DateTime.MinValue;
                    var getting = true; // a late progress report mustn't write over the next note
                    try
                    {
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
                        {
                            http.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Name + "/" + AppInfo.VersionText);
                            await model.Download(http, (done, total) =>
                            {
                                if ((DateTime.UtcNow - lastShown).TotalMilliseconds < 200 && done < total) return;
                                lastShown = DateTime.UtcNow;
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (getting) ShowNote(Lang.T("Getting the summary model, once: {0} of {1}", Format.Size(done), Format.Size(total)), total > 0 ? (double)done / total : 0);
                                }));
                            }, token, ModelUrlOverride);
                        }
                    }
                    finally
                    {
                        getting = false;
                    }
                }

                var t = Transcript.Load(JobList.TranscriptFile(_job));
                ShowNote("Starting the summary model…", 0);
                var making = true;
                string summary;
                try
                {
                    summary = await SummaryEngine.Summarize(t, model.PathOf, (done, steps) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!making) return;
                        ShowNote(steps > 1 && done < steps - 1
                            ? Lang.T("Reading the text: part {0} of {1}…", done + 1, steps - 1)
                            : Lang.T("Writing the summary…"), steps > 0 ? (double)done / steps : 0);
                    })), token);
                }
                finally
                {
                    making = false;
                }
                token.ThrowIfCancellationRequested();
                Summarizer.Save(_job, summary);
                _text.Text = summary;
                ShowNote("Made on this PC. You can change it here before copying or saving it.");
                return true;
            }
            catch (OperationCanceledException)
            {
                ShowNote("Stopped. The summary wasn't made.");
                return false;
            }
            catch (DownloadFailedException ex)
            {
                ShowNote(ex.Message);
                return false;
            }
            catch (SummaryException ex)
            {
                ShowNote(Lang.T("The summary couldn't be made. {0}", ex.Message));
                return false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                ShowNote(Lang.T("The summary couldn't be made. {0}", ex.Message));
                return false;
            }
            finally
            {
                _cancel = null;
                Refresh();
            }
        }

        /// <summary>The name a saved summary gets: "name (summary).txt".</summary>
        public string SuggestedName => Path.GetFileNameWithoutExtension(_job.File) + " (summary).txt";

        /// <summary>Asks where to save the summary, and saves it.</summary>
        private void SaveAs()
        {
            var file = Dialogs.SaveFile(this, "Save the summary", SuggestedName, "Text files|*.txt");
            if (file != null) SaveTo(file);
        }

        /// <summary>Saves the summary shown as a text file. True when saved.</summary>
        public bool SaveTo(string file)
        {
            try
            {
                File.WriteAllText(file, _text.Text, new UTF8Encoding(true));
                ShowNote(Lang.T("Saved \"{0}\".", Path.GetFileName(file)));
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ShowNote(Lang.T("The summary couldn't be saved: {0}", ex.Message));
                return false;
            }
        }
    }
}
