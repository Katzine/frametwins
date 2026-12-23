using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using Forms = System.Windows.Forms;

namespace FrameTwins
{
    internal static class App
    {
        [STAThread]
        public static void Main(string[] args)
        {
            if (args.Length == 1 && args[0] == SceneWorker.Command)
            {
                Environment.ExitCode = SceneWorker.Run();
                return;
            }
            var app = new Application();
            var controller = new MainWindowController();
            app.Run(controller.Window);
        }
    }

    public sealed class MainWindowController
    {
        public readonly Window Window;
        private readonly List<string> roots = new List<string>();
        private string preferredLocation;
        private KeeperPriority keeperPriority = KeeperPriority.Default;
        private List<string> emptiedByLastDeletion = new List<string>();
        private readonly Dictionary<string, BitmapSource> previews = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> previewOrder = new Queue<string>();
        private readonly HashSet<Task> pendingPreviews = new HashSet<Task>();
        private readonly SemaphoreSlim previewSlots = new SemaphoreSlim(3);
        private readonly ComparisonList comparisons = new ComparisonList();
        private readonly string settingsFile;
        private readonly KeeperSelections keepers = new KeeperSelections();
        private readonly IgnoredPairs ignoredPairs;
        private ResourceDictionary palette;
        private ScanResult results;
        private List<MatchGroup> scanGroups = new List<MatchGroup>();
        private List<MatchGroup> reviewGroups = new List<MatchGroup>();
        // Retain the filtered rows in scan order for CSV and all file actions.
        private List<MatchGroup> visibleGroups = new List<MatchGroup>();
        private List<KeeperReview> pages = new List<KeeperReview>();
        private MatchGroup selectedMatch;
        private CancellationTokenSource scan, preview;
        private bool reviewBusy, closing, loading, changingGroup;
        private int leftIndex;
        private string lastRun = "";
        private string[] scannedRoots;
        private bool scannedSubfolders, changedScope;
        private ReviewPosition resuming;

        public MainWindowController() : this(DataPaths.Settings) {}

        public MainWindowController(string preferencesPath)
        {
            settingsFile = preferencesPath;
            ignoredPairs = new IgnoredPairs(String.IsNullOrEmpty(settingsFile) ? null :
                Path.ChangeExtension(Path.GetFullPath(settingsFile), "ignored-pairs.xml"));
            Window = (Window)LoadView("MainWindow.xaml");
            var version = new Version(typeof(App).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>().Version);
            T("AppVersion").Text = "v" + version.ToString(version.Revision > 0 ? 4 : version.Build > 0 ? 3 : 2);
            var support = (System.Windows.Documents.Hyperlink)Window.FindName("SupportLink");
            support.RequestNavigate += delegate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
            {
                e.Handled = true;
                try { Process.Start(new ProcessStartInfo(support.NavigateUri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { ThemeDialogs.Notice(Window, support.NavigateUri.AbsoluteUri + "\n\n" + ex.Message, "Could not open Ko-fi"); }
            };
            var workspace = (FrameworkElement)Window.Content;
            workspace.SizeChanged += delegate { Window.Tag = workspace.ActualHeight < 690 ? "Compact" : null; };
            Window.Resources.MergedDictionaries.Add((ResourceDictionary)LoadView("ThemedControls.xaml"));
            Get<ContentControl>("ComparisonHost").Content = comparisons;
            Window.Height = Math.Max(Window.MinHeight, Math.Min(Window.Height, SystemParameters.WorkArea.Height));
            Window.Width = Math.Max(Window.MinWidth, Math.Min(Window.Width, SystemParameters.WorkArea.Width));
            WindowPlacementStore.Attach(Window, settingsFile);
            B("AddFolder").Click += delegate { BrowseRoot(); };
            B("ScanEmptyFolders").Click += delegate { ShowEmptyFolders(); };
            B("EmptyAction").Click += delegate
            {
                if (scanGroups.Count > 0 && results.Groups.Count == 0) ManageIgnoredPairs();
                else if (results != null && results.Groups.Count > 0 && visibleGroups.Count == 0) FilterPicker.SelectedIndex = 0;
                else BrowseRoot();
            };
            B("RunButton").Click += delegate { StartOrCancel(); };
            B("ExportButton").Click += delegate { Export(); };
            B("WarningsButton").Click += delegate { ShowWarnings(); };
            B("ManageIgnoredPairs").Click += delegate { ManageIgnoredPairs(); };
            B("ManageKeepers").Click += delegate { ManageKeepers(null); };
            var deleteOthers = B("DeleteOthers");
            var deleteEntireGroup = B("DeleteEntireGroup");
            deleteOthers.Click += delegate { DeleteGroupFiles(false); };
            deleteEntireGroup.Click += delegate { DeleteGroupFiles(true); };
            PreventRepeatedDelete(deleteOthers);
            PreventRepeatedDelete(deleteEntireGroup);
            B("Previous").Click += delegate { Picker.SelectedIndex--; };
            B("Next").Click += delegate { Picker.SelectedIndex++; };
            Picker.SelectionChanged += delegate { if (!changingGroup) { selectedMatch = null; ShowGroup(); } };
            FilterPicker.SelectionChanged += delegate { RefreshResults(0, CurrentGroup, false); };
            Get<CheckBox>("Subfolders").Click += delegate { UpdateScope(); SettingsChanged(); };
            Window.PreviewDragOver += DragOver;
            Window.Drop += Drop;
            Window.Closing += delegate(object o, System.ComponentModel.CancelEventArgs e)
            {
                if (reviewBusy) { e.Cancel = true; return; }
                closing = true;
                if (scan != null) scan.Cancel();
                StopPreviews();
            };
            loading = true;
            LoadSettings();
            new KeepPriorityControls(Window, keeperPriority.Order, SetKeepPriority);
            loading = false;
            ApplyTheme();
            ApplyDeletePreference();
            Get<CheckBox>("UseRecycleBin").Checked += DeletePreferenceChanged;
            Get<CheckBox>("UseRecycleBin").Unchecked += DeletePreferenceChanged;
            Get<CheckBox>("ConfirmDeletions").Checked += DeletePreferenceChanged;
            Get<CheckBox>("ConfirmDeletions").Unchecked += DeletePreferenceChanged;
            Get<CheckBox>("DarkMode").Checked += ThemeChanged;
            Get<CheckBox>("DarkMode").Unchecked += ThemeChanged;
            Window.SourceInitialized += delegate { ThemeDialogs.SetTitleBar(Window, IsDark); };
            RefreshRoots();
            RefreshResults(0);
        }

        internal static object LoadView(string name)
        {
            using (Stream input = typeof(MainWindowController).Assembly.GetManifestResourceStream(name))
            {
                if (input == null) throw new InvalidOperationException("Missing interface resource " + name);
                return XamlReader.Load(input);
            }
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private Button B(string name) { return Get<Button>(name); }
        private TextBlock T(string name) { return Get<TextBlock>(name); }
        private ComboBox Picker { get { return Get<ComboBox>("GroupPicker"); } }
        private ComboBox FilterPicker { get { return Get<ComboBox>("DifferenceFilter"); } }
        private ComboBox LocationPicker { get { return Get<ComboBox>("PreferredLocation"); } }
        private Difference Filter { get { return (Difference)Math.Max(0, FilterPicker.SelectedIndex); } }
        private bool IsDark { get { return Get<CheckBox>("DarkMode").IsChecked == true; } }
        private bool ConfirmDeletions { get { return Get<CheckBox>("ConfirmDeletions").IsChecked != false; } }
        private bool UseRecycleBin { get { return Get<CheckBox>("UseRecycleBin").IsChecked != false; } }

        // A different video or group can occupy the button before a double-click finishes.
        internal static void PreventRepeatedDelete(Button button)
        {
            button.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { if (e.ClickCount > 1) e.Handled = true; };
            button.PreviewKeyDown += delegate(object sender, KeyEventArgs e) { if (e.IsRepeat && (e.Key == Key.Space || e.Key == Key.Enter)) e.Handled = true; };
        }

        private void DeletePreferenceChanged(object sender, RoutedEventArgs e)
        {
            ApplyDeletePreference();
            SettingsChanged();
        }

        private void ApplyDeletePreference()
        {
            bool confirm = ConfirmDeletions, recycle = UseRecycleBin;
            // Update realized and future cards without rebuilding the group or decoding previews.
            Window.Resources["DeleteVideoLabel"] = (recycle ? "Recycle" : "Delete") + (confirm ? "…" : "");
            Window.Resources["DeleteVideoHint"] = (recycle ? "Move this video to the Recycle Bin" : "Permanently delete this video") +
                (confirm ? " after confirmation." : " in one click, even if marked to keep.");
            T("DeleteDestination").Visibility = recycle ? Visibility.Collapsed : Visibility.Visible;
            T("InstantDeleteNotice").Text = recycle ? "One click recycles even saved choices." : "One click deletes even saved choices.";
            T("InstantDeleteNotice").Visibility = confirm ? Visibility.Collapsed : Visibility.Visible;
            if (CurrentGroup != null) UpdateBulkAction(CurrentGroup);
        }

        private void ThemeChanged(object sender, RoutedEventArgs e)
        {
            ApplyTheme();
            SettingsChanged();
        }

        private void ApplyTheme()
        {
            var next = (ResourceDictionary)LoadView(IsDark ? "Dark.xaml" : "Light.xaml");
            var resources = Window.Resources.MergedDictionaries;
            if (palette == null) resources.Add(next);
            else resources[resources.IndexOf(palette)] = next;
            palette = next;
            ThemeDialogs.SetTitleBar(Window, IsDark);
        }

        private KeeperReview CurrentReview
        {
            get
            {
                int index = Picker.SelectedIndex;
                return index >= 0 && index < pages.Count ? pages[index] : null;
            }
        }

        private MatchGroup CurrentGroup
        {
            get
            {
                var page = CurrentReview;
                if (page == null) return null;
                return selectedMatch != null && page.Groups.Contains(selectedMatch) ? selectedMatch : page.Groups[0];
            }
        }

        private bool OnCurrentPage(MatchGroup group)
        {
            var page = CurrentReview;
            return page != null && page.Groups.Contains(group);
        }

        private VideoItem SelectedFile(MatchGroup group)
        {
            return group.Files[Math.Max(0, keepers.ManualIndex(group))];
        }

        private void SettingsChanged()
        {
            if (!loading) SaveSettings();
        }

        private void LoadSettings()
        {
            if (String.IsNullOrEmpty(settingsFile) || !File.Exists(settingsFile)) return;
            try
            {
                var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32000000 };
                using (var reader = XmlReader.Create(settingsFile, options))
                {
                    var root = XDocument.Load(reader).Root;
                    if (root == null) return;
                    Get<CheckBox>("DarkMode").IsChecked = !String.Equals((string)root.Attribute("theme"), "Light", StringComparison.OrdinalIgnoreCase);
                    Get<CheckBox>("Subfolders").IsChecked = (string)root.Attribute("recursive") != "False";
                    foreach (XElement folder in root.Elements("folder"))
                        if (Path.IsPathRooted(folder.Value) && !roots.Contains(folder.Value, StringComparer.OrdinalIgnoreCase)) roots.Add(folder.Value);
                    preferredLocation = roots.FirstOrDefault(p => String.Equals(p, (string)root.Attribute("preferredLocation"), StringComparison.OrdinalIgnoreCase));
                    keeperPriority = KeeperPriority.Load(root);
                    keepers.Load(root);
                    Get<CheckBox>("ConfirmDeletions").IsChecked = (string)root.Attribute("confirmDeletions") != "false";
                    // Existing profiles used direct deletion. New profiles and malformed values default to recycling.
                    var bin = root.Attribute("useRecycleBin");
                    Get<CheckBox>("UseRecycleBin").IsChecked = bin == null
                        ? root.Name != "settings" || root.Attribute("theme") == null || root.Attribute("recursive") == null
                        : bin.Value != "false";
                }
            }
            catch (Exception ex) { T("Foot").Text = "Saved settings could not be loaded. " + ex.Message; }
        }

        private void SaveSettings() { TrySaveSettings(); }

        private bool TrySaveSettings()
        {
            if (String.IsNullOrEmpty(settingsFile)) return true;
            string temp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsFile));
                temp = settingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var settings = new XElement("settings",
                    new XAttribute("theme", IsDark ? "Dark" : "Light"),
                    new XAttribute("confirmDeletions", ConfirmDeletions),
                    new XAttribute("useRecycleBin", UseRecycleBin),
                    new XAttribute("recursive", (Get<CheckBox>("Subfolders").IsChecked == true).ToString()),
                    preferredLocation == null ? null : new XAttribute("preferredLocation", preferredLocation),
                    keeperPriority.Settings(), roots.Select(p => new XElement("folder", p)), keepers.Settings());
                settings.Save(temp);
                if (File.Exists(settingsFile)) File.Replace(temp, settingsFile, null);
                else File.Move(temp, settingsFile);
                return true;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                    ex is XmlException || ex is ArgumentException || ex is NotSupportedException)) throw;
                var owner = Window.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.IsActive) ?? Window;
                ThemeDialogs.Notice(owner, "Changes could not be saved. Check the settings folder before closing the app.\n\n" +
                    ex.Message, "Settings not saved");
                return false;
            }
            finally { if (temp != null) { try { File.Delete(temp); } catch (IOException) {} catch (UnauthorizedAccessException) {} } }
        }

        public void AddRoot(string path)
        {
            if (scan != null || reviewBusy || !Directory.Exists(path)) return;
            string full = new DirectoryInfo(path).FullName;
            string drive = Path.GetPathRoot(full);
            if (full.Length > drive.Length) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (roots.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
            roots.Add(full);
            RefreshRoots();
            SaveSettings();
        }

        private void BrowseRoot()
        {
            using (var dialog = new Forms.FolderBrowserDialog { Description = "Choose a folder to scan.", ShowNewFolderButton = false })
            {
                if (dialog.ShowDialog(new OwnerHandle(Window)) == Forms.DialogResult.OK) AddRoot(dialog.SelectedPath);
            }
        }

        private sealed class OwnerHandle : Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public OwnerHandle(Window owner) { Handle = new WindowInteropHelper(owner).Handle; }
        }

        private static string[] DroppedFolders(IDataObject data)
        {
            if (!data.GetDataPresent(DataFormats.FileDrop)) return new string[0];
            var files = data.GetData(DataFormats.FileDrop) as string[];
            return files == null ? new string[0] : files.Where(Directory.Exists).ToArray();
        }

        private void DragOver(object sender, DragEventArgs e)
        {
            e.Effects = scan == null && !reviewBusy && DroppedFolders(e.Data).Length != 0 ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Drop(object sender, DragEventArgs e)
        {
            foreach (var path in DroppedFolders(e.Data)) AddRoot(path);
            e.Handled = true;
        }

        private void RefreshRoots()
        {
            var locations = LocationPicker;
            locations.SelectionChanged -= PreferredLocationChanged;
            locations.ItemsSource = new[] { "No preference" }.Concat(roots).ToList();
            locations.SelectedIndex = 1 + roots.IndexOf(preferredLocation);
            locations.SelectionChanged += PreferredLocationChanged;
            locations.IsEnabled = roots.Count > 0;
            ApplyPreferredLocation();
            var panel = Get<StackPanel>("FolderRows");
            panel.Children.Clear();
            foreach (string path in roots)
            {
                var row = new DockPanel { Margin = new Thickness(0, 1, 0, 2) };
                var remove = new Button { Content = "×", ToolTip = "Remove this scan folder", Style = (Style)Window.FindResource("RailAction"), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(3, 0, 0, 0) };
                AutomationProperties.SetName(remove, "Remove " + path);
                remove.Click += delegate { roots.Remove(path); RefreshRoots(); SaveSettings(); };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                var label = new StackPanel { ToolTip = path };
                string leaf = Path.GetFileName(path);
                var folder = new TextBlock { Text = String.IsNullOrEmpty(leaf) ? path : leaf, TextTrimming = TextTrimming.CharacterEllipsis };
                folder.SetResourceReference(TextBlock.ForegroundProperty, "RailFolder");
                label.Children.Add(folder);
                if (!String.IsNullOrEmpty(leaf))
                {
                    var parent = new TextBlock { Text = Path.GetDirectoryName(path), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                    parent.SetResourceReference(TextBlock.ForegroundProperty, "RailHint");
                    label.Children.Add(parent);
                }
                row.Children.Add(label);
                panel.Children.Add(row);
            }
            if (results == null && scan == null)
            {
                T("EmptyTitle").Text = roots.Count == 0 ? "Choose a folder to scan" : "Ready to scan";
                T("EmptyBody").Text = roots.Count == 0 ? "Add a folder or drop it here." : "Choose Find duplicate videos or Find empty folders in the sidebar.";
                B("EmptyAction").Content = "Add folder";
                B("EmptyAction").Visibility = roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            UpdateScope();
            UpdateActions();
        }

        private void UpdateScope()
        {
            bool changed = results != null && scannedRoots != null &&
                (scannedSubfolders != (Get<CheckBox>("Subfolders").IsChecked == true) ||
                 !new HashSet<string>(scannedRoots, StringComparer.OrdinalIgnoreCase).SetEquals(roots));
            if (changed == changedScope) return;
            changedScope = changed;
            T("ScopeWarning").Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            if (scan == null && CurrentGroup != null) ShowGroup(comparisons.TopPath, comparisons.Offset);
        }

        private void PreferredLocationChanged(object sender, SelectionChangedEventArgs e)
        {
            ApplyPreferredLocation();
            SettingsChanged();
        }

        private void ApplyPreferredLocation()
        {
            string selected = LocationPicker.SelectedIndex > 0 ? (string)LocationPicker.SelectedItem : null;
            if (String.Equals(preferredLocation, selected, StringComparison.OrdinalIgnoreCase)) return;
            preferredLocation = selected;
            if (results != null) RefreshPairMatches();
        }

        private void SetKeepPriority(KeeperCriterion[] order)
        {
            keeperPriority = new KeeperPriority(order);
            if (results != null) RefreshPairMatches();
            SettingsChanged();
        }

        private void UpdateActions()
        {
            bool idle = scan == null && !reviewBusy;
            Get<StackPanel>("Setup").IsEnabled = idle;
            Get<CheckBox>("ConfirmDeletions").IsEnabled = idle;
            Get<CheckBox>("UseRecycleBin").IsEnabled = idle;
            B("ScanEmptyFolders").IsEnabled = idle && roots.Count > 0;
            B("RunButton").IsEnabled = !reviewBusy && (scan != null ? !scan.IsCancellationRequested : roots.Count != 0);
            B("EmptyAction").IsEnabled = idle;
            Get<Grid>("ReviewPane").IsEnabled = idle;
            FilterPicker.IsEnabled = idle && results != null && results.Groups.Count > 0;
            B("ExportButton").IsEnabled = idle && visibleGroups.Count > 0;
            B("ManageIgnoredPairs").IsEnabled = idle;
            B("ManageKeepers").IsEnabled = idle;
        }

        private void ShowEmptyFolders()
        {
            if (closing || scan != null || reviewBusy || roots.Count == 0) return;
            var removed = EmptyFoldersDialog.Show(Window, roots, Get<CheckBox>("Subfolders").IsChecked == true, emptiedByLastDeletion, ConfirmDeletions, UseRecycleBin);
            if (removed.Count == 0) return;
            var paths = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            emptiedByLastDeletion.RemoveAll(paths.Contains);
            T("RunStatus").Text = removed.Count == 1 ? "Removed 1 empty folder" : String.Format("Removed {0:N0} empty folders", removed.Count);
        }

        private async Task CheckDeletedFileFolders(IList<string> removedFiles)
        {
            if (removedFiles.Count == 0) return;
            string[] selectedRoots = roots.ToArray();
            bool recursive = Get<CheckBox>("Subfolders").IsChecked == true;
            emptiedByLastDeletion = await Task.Run(() => EmptyFolders.EmptiedParents(removedFiles, selectedRoots, recursive));
            int count = emptiedByLastDeletion.Count;
            if (count > 0) T("RunStatus").Text += count == 1 ? " · 1 folder is now empty" : String.Format(" · {0:N0} folders are now empty", count);
        }

        private async void StartOrCancel()
        {
            if (scan != null)
            {
                scan.Cancel();
                T("RunStatus").Text = "Cancelling scan…";
                UpdateActions();
                return;
            }
            if (reviewBusy || roots.Count == 0) return;
            var run = new CancellationTokenSource();
            scan = run;
            var selectedRoots = roots.ToArray();
            var previousGroup = CurrentGroup;
            int previousIndex = Picker.SelectedIndex;
            var position = previousGroup != null && !changedScope ?
                new ReviewPosition(previousGroup, leftIndex, comparisons.TopPath, comparisons.Offset) : null;
            bool recursive = Get<CheckBox>("Subfolders").IsChecked == true;
            var watch = Stopwatch.StartNew();
            var bar = Get<ProgressBar>("ScanBar");
            bar.Visibility = Visibility.Visible;
            bar.IsIndeterminate = true;
            T("RunStatus").Text = "Finding videos…";
            B("RunButton").Content = "Cancel scan";
            if (results == null || results.Groups.Count == 0)
            {
                T("EmptyTitle").Text = "Scanning your folders";
                T("EmptyBody").Text = "Match groups will appear here when the scan finishes.";
                B("EmptyAction").Visibility = Visibility.Collapsed;
            }
            UpdateActions();
            ScanProgress pending = null;
            var reporter = new ProgressSink(delegate(ScanProgress p) { Interlocked.Exchange(ref pending, p); });
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
            timer.Tick += delegate
            {
                var p = Interlocked.Exchange(ref pending, null);
                if (p == null || run.IsCancellationRequested) return;
                T("RunStatus").Text = p.StatusText;
                bar.IsIndeterminate = p.Total <= 0;
                if (p.Total > 0) { bar.Maximum = p.Total; bar.Value = Math.Min(p.Total, Math.Max(0, p.Done)); }
            };
            timer.Start();
            try
            {
                var found = await Task.Run(() => Scanner.Run(selectedRoots, ScanMode.Combined, recursive, reporter, run.Token));
                run.Token.ThrowIfCancellationRequested();
                if (closing) return;
                ignoredPairs.Reload();
                if (!String.IsNullOrEmpty(ignoredPairs.LoadError))
                    found.Warnings.Add("Could not load saved ignored pairs. " + ignoredPairs.LoadError);
                scanGroups = found.ReviewSources ?? found.Groups;
                results = found;
                RebuildReviewGroups(null, null, false);
                scannedRoots = selectedRoots;
                scannedSubfolders = recursive;
                previousGroup = position == null ? null : position.Find(results.Groups);
                resuming = previousGroup == null ? null : position;
                if (position == null) previousIndex = 0;
                lastRun = String.Format("{0:N0} video {1} scanned in {2}", found.FilesSeen, found.FilesSeen == 1 ? "file" : "files",
                    watch.Elapsed.TotalSeconds < 60 ? watch.Elapsed.TotalSeconds.ToString("0.0") + " s" : watch.Elapsed.ToString(@"h\:mm\:ss"));
                T("RunStatus").Text = "Scan complete";
            }
            catch (OperationCanceledException) { if (!closing) T("RunStatus").Text = "Scan cancelled"; }
            catch (Exception ex)
            {
                if (!closing) { T("RunStatus").Text = "Scan could not finish"; ThemeDialogs.Notice(Window, ex.Message, "Scan could not finish"); }
            }
            finally
            {
                timer.Stop();
                scan = null;
                run.Dispose();
                if (!closing)
                {
                    B("RunButton").Content = "Find duplicate videos";
                    bar.Visibility = Visibility.Collapsed;
                    B("EmptyAction").Visibility = Visibility.Visible;
                    RefreshRoots();
                    RefreshResults(previousIndex, previousGroup);
                }
            }
        }

        private sealed class ProgressSink : IProgress<ScanProgress>
        {
            private readonly Action<ScanProgress> report;
            public ProgressSink(Action<ScanProgress> report) { this.report = report; }
            public void Report(ScanProgress p) { report(p); }
        }

        private void RefreshResults(int wanted, MatchGroup preferred = null, bool preserveComparison = true)
        {
            bool sameGroup = preserveComparison && preferred != null && preferred == CurrentGroup;
            string anchor = sameGroup ? comparisons.TopPath : null;
            double offset = sameGroup ? comparisons.Offset : 0;
            if (resuming != null)
            {
                anchor = resuming.Anchor;
                offset = resuming.Offset;
                resuming = null;
            }
            var all = results == null ? new List<MatchGroup>() : results.Groups;
            var groups = all.Where(g => Comparison.Differs(g.Files, Filter, Comparison.HasVideoRates(g))).ToList();
            string oldKeeper = CurrentReview == null ? null : CurrentReview.Keeper.Path;
            visibleGroups = groups;
            foreach (var group in groups) Comparison.RankForReview(group, preferredLocation, keeperPriority);
            pages = KeeperReview.Build(groups, SelectedFile);
            var distinctFiles = groups.SelectMany(g => g.Files).GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(paths => paths.First()).ToList();
            T("GroupCount").Text = pages.Count.ToString("N0");
            T("FileCount").Text = distinctFiles.Count.ToString("N0");
            long extra = distinctFiles.Where(f => !String.IsNullOrEmpty(f.Digest)).GroupBy(f => f.Digest).Sum(set => set.First().Size * (set.LongCount() - 1));
            T("ExtraSize").Text = FormatSize(extra);
            if (!String.IsNullOrEmpty(lastRun)) T("Foot").Text = lastRun + (Filter == Difference.All ? "" : String.Format("  ·  Showing {0} of {1} matches", groups.Count, all.Count));
            bool notes = results != null && results.Warnings.Count != 0;
            B("WarningsButton").Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
            if (notes) B("WarningsButton").Content = "Scan notes (" + results.Warnings.Count.ToString("N0") + ")";
            Get<Grid>("ReviewPane").Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("EmptyPane").Visibility = groups.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            B("EmptyAction").Visibility = roots.Count > 0 && results == null ? Visibility.Collapsed : Visibility.Visible;
            changingGroup = true;
            try
            {
                Picker.Items.Clear();
                for (int i = 0; i < pages.Count; i++)
                    Picker.Items.Add(GroupCaption(pages[i], i));
                int same = preferred == null ? -1 : pages.FindIndex(p => p.Groups.Contains(preferred));
                selectedMatch = same < 0 ? null : preferred;
                if (same < 0 && oldKeeper != null && preserveComparison)
                    same = pages.FindIndex(p => String.Equals(p.Keeper.Path, oldKeeper, StringComparison.OrdinalIgnoreCase));
                Picker.SelectedIndex = same >= 0 ? same : Math.Min(pages.Count - 1, Math.Max(0, wanted));
            }
            finally { changingGroup = false; }
            if (groups.Count > 0) ShowGroup(CurrentGroup == preferred ? anchor : null, CurrentGroup == preferred ? offset : 0);
            else
            {
                StopPreviews();
                comparisons.ClearFiles();
                Get<ContentControl>("KeeperHost").Content = null;
                if (all.Count > 0)
                {
                    T("EmptyTitle").Text = "No groups match this filter";
                    T("EmptyBody").Text = "Choose another difference to filter by, or show every match from this scan.";
                    B("EmptyAction").Content = "Show all matches";
                }
                else if (scanGroups.Count > 0)
                {
                    T("EmptyTitle").Text = "All matching pairs are ignored";
                    T("EmptyBody").Text = "Restore a comparison in Ignored pairs to see it here again.";
                    B("EmptyAction").Content = "View ignored pairs";
                }
                else if (results != null)
                {
                    T("EmptyTitle").Text = notes ? "No matches to review" : "No duplicate groups";
                    T("EmptyBody").Text = notes ? "Open the scan notes to see which files or folders could not be checked." :
                        (results.FilesSeen == 0 ? "The scan found no video files. Try another folder or include subfolders." : "There are no match groups in the current results.");
                    B("EmptyAction").Content = "Add another folder";
                }
            }
            UpdateActions();
        }

        private static string MatchLabel(string kind)
        {
            if (kind == "Exact") return "Exact copies";
            return kind == "Partial" ? "Partial matches" : "Visual matches";
        }

        private string GroupCaption(KeeperReview page, int index)
        {
            string description = page.Groups.Count == 1 ? MatchCaption(page.Groups[0]) :
                String.Format("{0:N0} matches", page.Groups.Count);
            return String.Format("{0:N0} / {1:N0}   ·   {2}   ·   {3} files   ·   {4}", index + 1, pages.Count,
                description, page.FileCount, Path.GetFileName(page.Keeper.Path));
        }

        private static string MatchCaption(MatchGroup group)
        {
            var body = group.MatchedBody;
            string kind = ReviewScenes.IsJoined(group) ? "Overlapping scenes" :
                group.Kind == "Excerpts" ? (group.Files.Count == 2 ? "Excerpt from source video" : "Excerpts from one video") :
                group.Kind == "Variant" || body != null ? Comparison.DifferenceLabel(group) :
                group.Kind == "Partial" ? "Shared footage" : MatchLabel(group.Kind);
            if (body == null && group.MatchStarts != null)
            {
                int ranges = ExcerptGroups.DisplayRanges(group, null, null).Count();
                kind += ranges > 1 ? " (" + ranges + " sections)" : " (~" + Comparison.Clock(group.OverlapSeconds) + " matched)";
            }
            return kind;
        }

        internal bool IsManuallyKept(VideoItem file) { return keepers.IsKept(file); }

        internal void ForgetRemovedPaths(ISet<string> paths)
        {
            keepers.ForgetRemoved(paths, reviewGroups);
            SettingsChanged();
        }

        internal static string FormatSize(long bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB" };
            int i = 0;
            double n = bytes;
            while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
            return n.ToString(i == 0 ? "N0" : "0.##") + " " + units[i];
        }

        private void StopPreviews()
        {
            if (preview != null) { preview.Cancel(); preview.Dispose(); preview = null; }
        }

        private void ShowGroup(string anchor = null, double offset = 0)
        {
            StopPreviews();
            MatchGroup group = CurrentGroup;
            if (group == null || group.Files.Count < 2) return;
            preview = new CancellationTokenSource();
            CancellationToken token = preview.Token;
            leftIndex = Math.Max(0, keepers.ManualIndex(group));
            VideoItem keeper = group.Files[leftIndex];
            bool videoOnly = Comparison.HasVideoRates(group);
            Get<ContentControl>("KeeperHost").Content = BuildKeeper(group, keeper, videoOnly, token);
            var page = CurrentReview;
            var entries = page.Entries(SelectedFile, Filter, preferredLocation, keeperPriority);
            bool multiple = page.Groups.Count > 1;
            T("CompareHeading").Text = multiple ?
                String.Format("Compare with · {0:N0} videos in {1:N0} matches", page.FileCount - 1, page.Groups.Count) :
                String.Format("Compare with · {0:N0} {1}", entries.Count, entries.Count == 1 ? "video" : "videos");
            // A manual pick can move the selected match deep into another page.
            // Keep that comparison visible when the previous scroll anchor is gone.
            if (multiple && group != page.Groups[0] && (anchor == null ||
                !entries.Any(e => String.Equals(e.File.Path, anchor, StringComparison.OrdinalIgnoreCase))))
            {
                anchor = entries.First(e => e.Group == group).File.Path;
                offset = 0;
            }
            comparisons.ShowFiles(entries, (entry, rowToken) =>
            {
                var card = BuildComparisonRow(entry.Group, entry.File, entry.Keeper, entry.VideoOnly,
                    token, rowToken, entry.Reason);
                if (multiple) ShowMatchHeader(card, entry, group, token, rowToken);
                return card;
            }, anchor, offset, group);
            B("Previous").IsEnabled = Picker.SelectedIndex > 0;
            B("Next").IsEnabled = Picker.SelectedIndex + 1 < pages.Count;
            T("GroupNote").Text = group.MatchedBody != null ?
                "About " + Comparison.Clock(group.MatchedBody.Seconds) + " of main footage lines up. Length priority ignores the marked sections. Check for brief edits or audio changes before deleting." :
                ReviewScenes.IsJoined(group) ? "Each row names the video that shares that scene. Check for unique footage before deleting." :
                group.Kind == "Exact" ? "These files have identical contents (SHA-256)." :
                group.Kind == "Excerpts" ? "Each clip shows the footage it shares with " + Path.GetFileName(ExcerptGroups.Source(group).Path) + "." :
                group.Kind == "Partial" ? "Only part of these videos matches. Each file may contain unique footage outside the indicated range." :
                group.Kind == "Variant" ? "Compare the marked times before deleting. The previews show the matched section." :
                "The sampled pictures match. Play both videos to check audio tracks, subtitles, and edits before choosing which copy to keep.";
            UpdateBulkAction(group);
        }

        private void ShowMatchHeader(Border card, ComparisonEntry entry, MatchGroup active,
            CancellationToken pageToken, CancellationToken rowToken)
        {
            var header = (DockPanel)card.FindName("MatchHeader");
            var title = (TextBlock)card.FindName("MatchTitle");
            var select = (Button)card.FindName("SelectMatch");
            bool current = entry.Group == active;
            header.Visibility = Visibility.Visible;
            title.Text = String.Format("Match {0} · {1}", entry.Number, MatchCaption(entry.Group));
            if (current)
            {
                card.SetResourceReference(Border.BorderBrushProperty, "Accent");
                title.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            }
            select.Content = current ? "Selected" : "Select match";
            select.IsEnabled = !current;
            select.Click += delegate
            {
                if (pageToken.IsCancellationRequested || rowToken.IsCancellationRequested ||
                    scan != null || reviewBusy || !OnCurrentPage(entry.Group)) return;
                selectedMatch = entry.Group;
                ShowGroup(comparisons.TopPath, comparisons.Offset);
            };
        }

        private sealed class KeeperOption
        {
            public string Label { get; set; }
            public string Path { get; set; }
            public override string ToString() { return Label; }
        }

        private Border BuildKeeper(MatchGroup group, VideoItem item, bool videoOnly, CancellationToken token)
        {
            var card = (Border)LoadView("VideoCard.xaml");
            var pick = (ComboBox)card.FindName("FilePicker");
            var side = (TextBlock)card.FindName("SideLabel");
            bool manual = keepers.ManualIndex(group) >= 0;
            var source = ExcerptGroups.Source(group);
            bool automaticSource = source != null && source.RepeatCount == 1;
            side.Text = manual ? "To keep · manual selection" : automaticSource ? "To keep · source video" :
                "To keep · " + Comparison.DecidingPriority(group, preferredLocation, keeperPriority);
            side.ToolTip = manual ? "Your saved choice for this group." : automaticSource ? "The longer video contains the matched scenes."
                : String.Join(" → ", keeperPriority.Order
                    .Where(c => c != KeeperCriterion.PreferredLocation || preferredLocation != null)
                    .Select(KeeperPriority.Label)) + "\nVideos within one second of the longest remaining copy tie on length.";
            var choices = group.Files.Select((f, i) => new KeeperOption { Label = (i + 1) + ".  " + Path.GetFileName(f.Path), Path = f.Path }).ToList();
            choices.Add(new KeeperOption { Label = manual ? (automaticSource ? "Keep the source video automatically" : "Use highest ranked automatically") : "Keep this selection" });
            var optionStyle = new Style(typeof(ComboBoxItem), (Style)Window.FindResource("PickerRow"));
            optionStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("Path")));
            pick.ItemContainerStyle = optionStyle;
            pick.ItemsSource = choices;
            pick.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            pick.SelectedIndex = leftIndex;
            pick.SelectionChanged += delegate
            {
                int n = pick.SelectedIndex;
                if (n < 0 || n == leftIndex || token.IsCancellationRequested) return;
                ChooseKeeper(group, n == group.Files.Count ? (manual ? null : item) : group.Files[n]);
            };
            PopulateCard(card, group, item, null, videoOnly, token, CancellationToken.None);
            return card;
        }

        private void ChooseKeeper(MatchGroup group, VideoItem item)
        {
            if (changingGroup || !OnCurrentPage(group) || scan != null || reviewBusy) return;
            if (item == null) keepers.Clear(group);
            else keepers.Select(group, item);
            SettingsChanged();
            // A changed choice can split this page or join another one.
            RefreshResults(Picker.SelectedIndex, group);
        }

        private MatchGroup RebuildReviewGroups(MatchGroup previous, VideoItem previousKeeper, bool wasManual)
        {
            var coveredPartials = new Dictionary<MatchGroup, List<MatchGroup>>();
            var coveredByVariants = new Dictionary<MatchGroup, List<MatchGroup>>();
            results.Groups = ignoredPairs.Project(scanGroups, coveredPartials, coveredByVariants, ExcerptGroups.Source(previous), preferredLocation, keeperPriority);
            reviewGroups = results.Groups.Concat(coveredByVariants.Values.SelectMany(g => g)).Distinct().ToList();
            if (keepers.MigratePartialChoices(reviewGroups, ignoredPairs, coveredPartials)) SettingsChanged();
            keepers.BindGroups(reviewGroups);
            keepers.BindVariantChoices(coveredByVariants);
            if (previous == null || results.Groups.Contains(previous)) return previous;

            // After a split, keep the reviewer on the closest group containing their chosen file.
            var source = IgnoredPairs.SourceOf(previous);
            var oldMembers = new HashSet<VideoItem>(previous.Files);
            var next = results.Groups.Where(g => IgnoredPairs.SourceOf(g) == source)
                .OrderByDescending(g => g.Files.Contains(previousKeeper))
                .ThenByDescending(g => g.Files.Count(oldMembers.Contains)).FirstOrDefault();
            if (next == null) next = results.Groups.FirstOrDefault(g => coveredPartials.ContainsKey(g) &&
                coveredPartials[g].Any(p => IgnoredPairs.SourceOf(p) == source && p.Files.Contains(previousKeeper)));
            if (next == null) next = results.Groups.FirstOrDefault(g => coveredByVariants.ContainsKey(g) &&
                coveredByVariants[g].Any(p => IgnoredPairs.SourceOf(p) == source && p.Files.Contains(previousKeeper)));
            var oldSource = ExcerptGroups.Source(previous);
            if (next == null && oldSource != null)
                next = results.Groups.Where(g => (g.Files.Contains(oldSource) ||
                    (ExcerptGroups.Source(g) != null && !String.IsNullOrEmpty(oldSource.Digest) && ExcerptGroups.Source(g).Digest == oldSource.Digest)) &&
                    g.Files.Any(f => f != oldSource && oldMembers.Contains(f)))
                    .OrderByDescending(g => g.Kind == "Excerpts").ThenByDescending(g => g.Files.Contains(previousKeeper))
                    .ThenByDescending(g => g.Files.Count(oldMembers.Contains)).FirstOrDefault();
            // A joined row is rebuilt from its surviving pairs after every file or ignore change.
            if (next == null && ReviewScenes.IsJoined(previous))
                next = results.Groups.Where(g => g.Files.Count(oldMembers.Contains) >= 2)
                    .OrderByDescending(g => g.Files.Contains(previousKeeper))
                    .ThenByDescending(g => g.Files.Count(oldMembers.Contains)).FirstOrDefault();
            if (wasManual && next != null && next.Files.Contains(previousKeeper) && keepers.ManualIndex(next) < 0)
            {
                keepers.Select(next, previousKeeper);
                SettingsChanged();
            }
            return next;
        }

        private void RefreshPairMatches()
        {
            if (results == null) return;
            MatchGroup group = CurrentGroup;
            VideoItem keeper = group == null ? null : group.Files[leftIndex];
            bool manual = group != null && keepers.ManualIndex(group) >= 0;
            int index = Picker.SelectedIndex;
            var next = RebuildReviewGroups(group, keeper, manual);
            RefreshResults(index, next);
        }

        private void IgnorePair(MatchGroup group, VideoItem keeper, VideoItem item)
        {
            if (scan != null || reviewBusy || !OnCurrentPage(group)) return;
            if (ReviewScenes.IsJoined(group))
            {
                if (!ReviewScenes.Ranges(group).Any(m => m.Files.Contains(item) && m.Files.Contains(keeper))) return;
            }
            else if (SelectedFile(group) != keeper && ExcerptGroups.Evidence(group, keeper, item) == null) return;
            try
            {
                ignoredPairs.Ignore(keeper, item);
                RefreshPairMatches();
                T("RunStatus").Text = "Pair ignored";
            }
            catch (Exception ex) { ThemeDialogs.Notice(Window, ex.Message, "Could not ignore this pair"); }
        }

        private void ManageIgnoredPairs()
        {
            if (scan != null || reviewBusy) return;
            ignoredPairs.Reload();
            if (!String.IsNullOrEmpty(ignoredPairs.LoadError))
            {
                ThemeDialogs.Notice(Window, ignoredPairs.LoadError, "Could not load ignored pairs");
                return;
            }
            RefreshPairMatches();
            IgnoredPairsDialog.Show(Window, () => ignoredPairs.Entries, key =>
            {
                ignoredPairs.Restore(key);
                RefreshPairMatches();
                T("RunStatus").Text = "Pair restored";
            });
        }

        private void ManageKeepers(VideoItem focus)
        {
            if (closing || scan != null || reviewBusy) return;
            KeeperDialog.Show(Window, keepers, focus, () => CurrentGroup, TrySaveSettings, RefreshPairMatches);
        }

        private Border BuildComparisonRow(MatchGroup group, VideoItem item, VideoItem keeper, bool videoOnly,
            CancellationToken groupToken, CancellationToken rowToken, string rankingReason)
        {
            var card = (Border)LoadView("ComparisonRow.xaml");
            ((TextBlock)card.FindName("RankReason")).Text = rankingReason;
            var savedChoice = keepers.SavedChoiceNote(item);
            var review = (Button)card.FindName("ReviewChoice");
            if (savedChoice != null)
            {
                review.Visibility = Visibility.Visible;
                review.Click += delegate
                {
                    if (!groupToken.IsCancellationRequested && !rowToken.IsCancellationRequested) ManageKeepers(item);
                };
            }
            var reason = (TextBlock)card.FindName("ReviewNote");
            string coverage = ExcerptGroups.CoverageNote(group, keeper, item);
            if (coverage != null || savedChoice != null)
            {
                reason.Text = String.Join(" ", new[] { savedChoice, coverage }.Where(s => !String.IsNullOrEmpty(s)));
                reason.Visibility = Visibility.Visible;
            }
            var keep = (Button)card.FindName("MakeFirst");
            StyleCardButton(keep);
            keep.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { if (e.ClickCount > 1) e.Handled = true; };
            keep.Click += delegate
            {
                if (!groupToken.IsCancellationRequested && !rowToken.IsCancellationRequested) ChooseKeeper(group, item);
            };
            var ignore = (Button)card.FindName("IgnorePair");
            StyleCardButton(ignore);
            var compareTo = PopulateCard(card, group, item, keeper, videoOnly, groupToken, rowToken);
            if (compareTo == null) ignore.IsEnabled = false;
            else if (ReviewScenes.IsJoined(group))
                ignore.ToolTip = "Ignore this match with " + compareTo.Path;
            else if (compareTo != keeper)
            {
                ignore.Content = "Ignore source match";
                ignore.ToolTip = "Ignore this clip’s match with " + Path.GetFileName(compareTo.Path);
            }
            ignore.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { if (e.ClickCount > 1) e.Handled = true; };
            ignore.PreviewKeyDown += delegate(object sender, KeyEventArgs e) { if (e.IsRepeat && (e.Key == Key.Space || e.Key == Key.Enter)) e.Handled = true; };
            ignore.Click += delegate
            {
                if (!groupToken.IsCancellationRequested && !rowToken.IsCancellationRequested) IgnorePair(group, compareTo, item);
            };
            return card;
        }

        private void StyleCardButton(Button button, bool compact = false)
        {
            button.Style = (Style)Window.FindResource("Action");
            button.Padding = new Thickness(compact ? 4 : 7, 3, compact ? 4 : 7, 3);
        }

        private VideoItem PopulateCard(Border card, MatchGroup group, VideoItem item, VideoItem keeper, bool videoOnly,
            CancellationToken groupToken, CancellationToken rowToken)
        {
            var title = (TextBlock)card.FindName("FileName");
            title.Text = Path.GetFileName(item.Path);
            title.ToolTip = title.Text;
            ((TextBox)card.FindName("FilePath")).Text = item.Path;
            var source = ExcerptGroups.Source(group);
            var joined = ReviewScenes.IsJoined(group);
            var evidence = joined ? ReviewScenes.Evidence(group, item, keeper) : null;
            var reference = joined ? (evidence == null ? null : evidence.Files.First(f => f != item)) :
                source != null && item != source ? source : keeper;
            var pair = reference == null ? new[] { item } : new[] { item, reference };
            var facts = (System.Windows.Controls.Primitives.UniformGrid)card.FindName("Details");
            facts.Columns = 3;
            AddFact(facts, videoOnly ? "Video bitrate" : "Total bitrate", Comparison.BitrateText(Comparison.Rate(item, videoOnly)), Comparison.Differs(pair, Difference.Bitrate, videoOnly));
            AddFact(facts, "Resolution", item.Width > 0 && item.Height > 0 ? item.Width + " × " + item.Height : "Unknown", Comparison.Differs(pair, Difference.Resolution, videoOnly));
            AddFact(facts, "File size", FormatSize(item.Size), reference != null && item.Size != reference.Size);
            AddFact(facts, "Duration", item.Duration > 0 ? Comparison.Clock(item.Duration) : "Unknown", Comparison.Differs(pair, Difference.Duration, videoOnly));
            AddFact(facts, "Frame rate", item.FrameRate > 0 ? item.FrameRate.ToString("0.###") + " fps" : "Unknown", reference != null && item.FrameRate > 0 && reference.FrameRate > 0 && Math.Round(item.FrameRate, 3) != Math.Round(reference.FrameRate, 3));
            AddFact(facts, "Codec / format", (String.IsNullOrEmpty(item.Codec) ? "Unknown" : item.Codec.ToUpperInvariant()) + " / " + Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant(), Comparison.Differs(pair, Difference.Codec, videoOnly));
            double previewTime = -1;
            double start;
            if (evidence != null)
            {
                previewTime = evidence.MatchStarts[item.Path] + evidence.PreviewOffset;
                var range = (TextBlock)card.FindName("OverlapRange");
                range.Text = keeper == null ? "Preview at " + Comparison.Clock(previewTime) :
                    String.Join("\n", ReviewScenes.Ranges(group)
                        .Where(m => m.Files.Contains(item) && m.Files.Contains(reference))
                        .OrderBy(m => m.MatchStarts[item.Path])
                        .Select(m => JoinedRange(m, item, reference)));
                range.ToolTip = reference.Path;
                range.Visibility = Visibility.Visible;
            }
            else if (source != null)
            {
                // A single source thumbnail cannot represent the different moments in all the clips.
                // Its caption names its preview position. Each clip row supplies both sides of its alignment.
                var clip = item != source ? item : keeper ?? group.Files.First(f => f != source);
                var ranges = ExcerptGroups.Ranges(group, source, clip).ToList();
                if (ranges.Count > 0)
                {
                    var first = ranges[0];
                    previewTime = first.MatchStarts[item.Path] + first.PreviewOffset;
                    var range = (TextBlock)card.FindName("OverlapRange");
                    range.Text = item == source && keeper == null ? "Source preview at " + Comparison.Clock(previewTime) :
                        String.Join("\n", ranges.Select(m => WithReviewNotes(
                            "Clip " + MatchRange(m, clip) + "  ·  Source " + MatchRange(m, source), ExcerptGroups.ReviewNotes(m, clip, source))));
                    range.Visibility = Visibility.Visible;
                }
            }
            else
            {
                string caption = "";
                if (group.MatchStarts != null && group.MatchStarts.TryGetValue(item.Path, out start))
                {
                    var body = group.MatchedBody;
                    if (body != null) caption = body.EdgeTimes(group, item);
                    else caption = String.Join("\n", ExcerptGroups.DisplayRanges(group, keeper ?? item, item)
                        .Select(m => (m.Kind == "Variant" ? "Matched section ≈ " : "Shared footage ≈ ") + MatchRange(m, item) +
                            (keeper != null && CurrentReview.Groups.Count > 1 && m.MatchStarts.ContainsKey(keeper.Path)
                                ? "  ·  To keep ≈ " + MatchRange(m, keeper) : "")));
                    previewTime = start + group.PreviewOffset;
                }
                if (keeper != null)
                {
                    caption = WithReviewNotes(caption, ExcerptGroups.ReviewNotes(group, item, keeper), item);
                    caption = WithReviewNotes(caption, ExcerptGroups.ReviewNotes(group, keeper, item), keeper);
                }
                if (caption.Length > 0)
                {
                    var range = (TextBlock)card.FindName("OverlapRange");
                    range.Text = caption;
                    range.Visibility = Visibility.Visible;
                }
            }
            if (item.RepeatCount > 1 || item.LoopIssue != LoopIssue.None)
            {
                var range = (TextBlock)card.FindName("OverlapRange");
                string label = item.RepeatCount > 1 ?
                    String.Format("Scene plays {0} times · Ranked as {1}", item.RepeatCount, Comparison.Clock(item.RankingDuration)) :
                    item.LoopIssue == LoopIssue.Pictures ? "Full length used · Pictures differ between passes" :
                    item.LoopIssue == LoopIssue.Timing ? "Full length used · Irregular frame timing" :
                    "Full length used · Could not verify every frame";
                range.Text = label + (String.IsNullOrEmpty(range.Text) ? "" : "\n" + range.Text);
                range.Visibility = Visibility.Visible;
            }
            foreach (var name in new[] { "Open", "Reveal", "Move", "Delete" })
            {
                var action = (Button)card.FindName(name);
                StyleCardButton(action, keeper == null);
                if (name == "Move" || name == "Delete") action.IsEnabled = !changedScope;
            }
            ((Button)card.FindName("Open")).Click += delegate { ShellAction(item, false); };
            ((Button)card.FindName("Reveal")).Click += delegate { ShellAction(item, true); };
            ((Button)card.FindName("Move")).Click += delegate
            {
                if (!groupToken.IsCancellationRequested && !rowToken.IsCancellationRequested) ChangeFile(group, item, FileAction.Move);
            };
            var delete = (Button)card.FindName("Delete");
            PreventRepeatedDelete(delete);
            delete.Click += delegate
            {
                if (!groupToken.IsCancellationRequested && !rowToken.IsCancellationRequested) ChangeFile(group, item, FileAction.Delete);
            };
            TrackPreview(LoadPreview(card, item, previewTime, groupToken, rowToken));
            return reference;
        }

        private static string JoinedRange(MatchGroup match, VideoItem item, VideoItem reference)
        {
            string caption = "This file ≈ " + MatchRange(match, item) + "  ·  " +
                Path.GetFileName(reference.Path) + " ≈ " + MatchRange(match, reference);
            caption = WithReviewNotes(caption, ExcerptGroups.ReviewNotes(match, item, reference), item);
            return WithReviewNotes(caption, ExcerptGroups.ReviewNotes(match, reference, item), reference);
        }

        private static string MatchRange(MatchGroup match, VideoItem item)
        {
            double start = match.MatchStarts[item.Path];
            return Comparison.Clock(start) + " – " + Comparison.Clock(start + match.OverlapSeconds);
        }

        private static string WithReviewNotes(string range, string notes, VideoItem clock = null)
        {
            if (String.IsNullOrEmpty(notes)) return range;
            string label = clock == null ? "Clip time" : "Time in " + Path.GetFileName(clock.Path);
            return (range.Length == 0 ? "" : range + "\n") + label + " · " + notes;
        }

        private async Task LoadPreview(Border card, VideoItem item, double seconds, CancellationToken groupToken, CancellationToken rowToken)
        {
            if (groupToken.IsCancellationRequested || rowToken.IsCancellationRequested) return;
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(groupToken, rowToken))
            {
                await FillPreview(card, item, seconds, lifetime.Token);
            }
        }

        private static void AddFact(Panel panel, string label, string value, bool differs)
        {
            var line = new StackPanel { Margin = new Thickness(0, 2, 8, 3), ToolTip = label + " · " + value + (differs ? " (different between these files)" : "") };
            var caption = new TextBlock { Text = label, FontSize = 11 };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var number = new TextBlock { Text = value, FontSize = 13, FontWeight = differs ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
            number.SetResourceReference(TextBlock.ForegroundProperty, differs ? "Accent" : "TextMain");
            line.Children.Add(caption);
            line.Children.Add(number);
            panel.Children.Add(line);
        }

        private async void TrackPreview(Task work)
        {
            pendingPreviews.Add(work);
            try { await work; }
            finally { pendingPreviews.Remove(work); }
        }

        private async Task ReleasePreviewFiles()
        {
            StopPreviews();
            await Task.WhenAll(pendingPreviews.ToArray());
        }

        private async Task FillPreview(Border card, VideoItem item, double seconds, CancellationToken token)
        {
            string key = item.MediaVersion == null || item.ToolVersion == null ? null :
                String.Join("|", item.Path, item.MediaVersion, item.ToolVersion, BitConverter.DoubleToInt64Bits(seconds));
            var status = (TextBlock)card.FindName("ImageStatus");
            try
            {
                BitmapSource image;
                if (key == null || !previews.TryGetValue(key, out image))
                {
                    await previewSlots.WaitAsync(token);
                    try
                    {
                        image = await Task.Run(() => seconds >= 0 ? Review.ThumbnailAt(item, seconds, token) : Review.Thumbnail(item, token), token);
                    }
                    finally { previewSlots.Release(); }
                    if (token.IsCancellationRequested || closing) return;
                    if (key != null && image != null && !previews.ContainsKey(key))
                    {
                        if (previews.Count >= 36) previews.Remove(previewOrder.Dequeue());
                        previews.Add(key, image);
                        previewOrder.Enqueue(key);
                    }
                }
                if (image == null) { status.Text = "Preview unavailable"; return; }
                ((Image)card.FindName("Frame")).Source = image;
                status.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException) {}
            catch (Exception) { if (!token.IsCancellationRequested && !closing) status.Text = "Preview unavailable"; }
        }

        private void ShellAction(VideoItem item, bool reveal)
        {
            try
            {
                if (!File.Exists(item.Path)) throw new FileNotFoundException("The file is no longer at its scanned path.", item.Path);
                if (reveal) Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + item.Path + "\""));
                else Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
            }
            catch (Exception ex) { ThemeDialogs.Notice(Window, ex.Message, "Could not open file"); }
        }

        private enum FileAction { Move, Delete }

        private List<VideoItem> BulkTargets(MatchGroup group, VideoItem keeper)
        {
            // Use the displayed group, including clips from separate parts of the source.
            // Keep the preview, count and file operation on exactly the same selection.
            return group.Files.Where(f => !String.Equals(f.Path, keeper.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private void UpdateBulkAction(MatchGroup group)
        {
            VideoItem keeper = group.Files[leftIndex];
            List<VideoItem> targets = BulkTargets(group, keeper);
            int count = targets.Count;
            bool recycle = UseRecycleBin;
            bool savedElsewhere = targets.Any(IsManuallyKept);
            var page = CurrentReview;
            bool multiple = page.Groups.Count > 1;
            int number = page.Groups.IndexOf(group) + 1;
            string match = "match " + number;
            T("BulkKeeper").Text = (multiple ? "Match " + number + " · " : "") + "Keep " + Path.GetFileName(keeper.Path);
            T("BulkKeeper").ToolTip = keeper.Path;
            string scope = group.Kind == "Exact" ? "These copies are byte-identical." :
                group.Kind == "Excerpts" && ExcerptGroups.Source(group) != keeper && ExcerptGroups.Source(group).RepeatCount == 1 ?
                "Only the selected clip stays. The longer source will be removed." :
                multiple ? "Check for unique footage or audio." :
                "This removes everything under Compare with, including any unique footage or audio.";
            if (multiple)
            {
                string target = count == 0 ? "" : Path.GetFileName(targets[0].Path);
                if (target.Length > 55) target = target.Substring(0, 36) + "…" + target.Substring(target.Length - 15);
                if (count > 1) target += " and " + (count - 1) + " more";
                scope = "Selected " + match + " · " + target + ". " + scope +
                    " Removing the keeper affects all its matches.";
            }
            if (savedElsewhere) scope += " Includes files marked to keep elsewhere.";
            T("BulkScope").Text = scope;
            Button button = B("DeleteOthers");
            button.Content = String.Format(recycle ? "Recycle {0:N0} other {1}" : "Delete {0:N0} other {1} permanently",
                count, count == 1 ? "file" : "files") + (ConfirmDeletions ? "…" : "");
            if (multiple)
                button.Content = (recycle ? "Recycle " : "Delete ") + count + (count == 1 ? " other" : " others") +
                    " in " + match + (recycle ? "" : " permanently") + (ConfirmDeletions ? "…" : "");
            var entire = B("DeleteEntireGroup");
            entire.Content = (recycle ? "Recycle " : "Delete ") + (multiple ? match + " + keeper" : "entire group") +
                (ConfirmDeletions ? "…" : " now");
            entire.ToolTip = (recycle ? "Move to the Recycle Bin" : "Permanently delete") +
                (ConfirmDeletions ? " after confirmation" : " in one click") + ", including To keep and saved choices." +
                (multiple ? "\n" + String.Join("\n", group.Files.Take(9).Select(f => f.Path)) : "");
            const int tooltipLimit = 8;
            ToolTipService.SetShowOnDisabled(button, true);
            button.ToolTip = changedScope ? T("ScopeWarning").Text :
                "Keep\n" + keeper.Path + (recycle ? "\n\nMove to Recycle Bin" : "\n\nDelete permanently") +
                (ConfirmDeletions ? " after confirmation\n" : " in one click\n") +
                String.Join("\n", targets.Take(tooltipLimit).Select(f => f.Path)) +
                (count > tooltipLimit ? String.Format("\n… and {0:N0} more", count - tooltipLimit) : "");
            button.IsEnabled = count > 0 && !changedScope;
            B("DeleteEntireGroup").IsEnabled = !changedScope;
        }

        private string GroupDeleteQuestion(MatchGroup group, VideoItem keeper, List<VideoItem> files, bool entireGroup, bool recycle)
        {
            string target = entireGroup ? String.Format("all {0:N0} files in this group", files.Count) : "every file under Compare with";
            if (CurrentReview.Groups.Count > 1)
                target = (entireGroup ? "all files" : "the other " + files.Count + (files.Count == 1 ? " file" : " files")) +
                    " in match " + (CurrentReview.Groups.IndexOf(group) + 1);
            string action = recycle ? "Move " + target + " to the Recycle Bin?" : "Permanently delete " + target + "?";
            var sections = new List<string> { action + (entireGroup ? " This includes the video marked To keep." : " The video marked To keep stays.") };
            if (files.Any(f => f != keeper && IsManuallyKept(f)))
                sections.Add("You previously chose to keep a file in this list. Continuing also removes that saved copy.");
            if (group.MatchedBody != null)
                sections.Add(Comparison.DifferenceLabel(group) + ". Check the marked sections before deleting.");
            else if (group.Kind == "Partial")
                sections.Add("Only part of these videos matches. Deleting them also removes footage outside the shared section.");
            else if (group.Kind == "Variant")
                sections.Add("Only the marked sections matched. Check for changes to the footage and audio before deleting.");
            else if (group.Kind == "Visual")
                sections.Add("These videos match visually. Their audio tracks, subtitles and edits can differ.");
            else if (group.Kind == "Excerpts")
                sections.Add("The clips can cover different scenes. Deleting a video can remove unique footage.");

            var paths = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            if (results.Groups.Any(g => g != group && g.Files.Any(f => paths.Contains(f.Path))))
                sections.Add("Some of these files also appear in other match groups. Deleting them removes them from those groups too.");

            sections.Add((entireGroup ? "Also removing the video marked To keep\n" : "Keeping\n") + keeper.Path);
            foreach (var set in files.Where(f => f != keeper).GroupBy(IsManuallyKept))
                sections.Add((set.Key ? "Removing files marked to keep elsewhere" : "Removing other files") + "\n" + String.Join("\n", set.Select(f => f.Path)));
            return String.Join("\n\n", sections);
        }

        private async void DeleteGroupFiles(bool entireGroup)
        {
            MatchGroup group = CurrentGroup;
            if (closing || scan != null || reviewBusy || changedScope || group == null || leftIndex < 0 || leftIndex >= group.Files.Count) return;
            VideoItem keeper = group.Files[leftIndex];
            List<VideoItem> targets = entireGroup ? group.Files.ToList() : BulkTargets(group, keeper);
            if (targets.Count == 0) return;
            bool recycle = UseRecycleBin;
            int index = Picker.SelectedIndex;
            reviewBusy = true;
            try
            {
                if (ConfirmDeletions)
                {
                    string question = GroupDeleteQuestion(group, keeper, targets, entireGroup, recycle);
                    if (entireGroup ? !ThemeDialogs.ConfirmDeleteEntireGroup(Window, question, recycle)
                                    : !ThemeDialogs.ConfirmDeleteOthers(Window, question, recycle)) return;
                }
                UpdateActions();
                T("RunStatus").Text = recycle ? "Moving files to the Recycle Bin…" : entireGroup ? "Deleting entire group…" :
                    String.Format("Deleting {0:N0} other {1}…", targets.Count, targets.Count == 1 ? "file" : "files");
                await ReleasePreviewFiles();
                GroupDeleteResult outcome = await Task.Run(() => entireGroup ? Review.DeleteEntireGroup(group, targets, recycle) : Review.DeleteOtherCopies(group, keeper, targets, recycle));
                group = RemoveReviewedPaths(outcome.DeletedPaths, group);
                string count = String.Format(recycle ? "Recycled {0:N0} of {1:N0}" : "Deleted {0:N0} of {1:N0}", outcome.DeletedPaths.Count, targets.Count);
                T("RunStatus").Text = count + (entireGroup ? " files in this group" : " · kept " + Path.GetFileName(keeper.Path));
                RefreshResults(index, group);
                await CheckDeletedFileFolders(outcome.DeletedPaths);
                if (outcome.Failures.Count != 0)
                {
                    string summary = entireGroup ? count + " files in this group." : count + ".\n\nKept file:\n" + keeper.Path;
                    string errors = String.Join("\n\n", outcome.Failures);
                    ThemeDialogs.Notice(Window, summary + "\n\n" + errors, recycle ? "Recycle Bin results" : "Group deletion results");
                }
            }
            catch (Exception ex)
            {
                T("RunStatus").Text = recycle ? "Recycling stopped" : "Group deletion stopped";
                RefreshResults(index, group);
                ThemeDialogs.Notice(Window, ex.Message, recycle ? "Could not move group to the Recycle Bin" : "Could not complete group deletion");
            }
            finally { reviewBusy = false; UpdateActions(); }
        }

        private MatchGroup RemoveReviewedPaths(IEnumerable<string> paths, MatchGroup preferred)
        {
            var removedPaths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            if (removedPaths.Count == 0) return preferred;
            VideoItem keeper = SelectedFile(preferred);
            bool manual = keepers.ManualIndex(preferred) >= 0;
            foreach (var entry in scanGroups.Concat(reviewGroups).Distinct())
            {
                if (entry.Files.RemoveAll(f => removedPaths.Contains(f.Path)) == 0) continue;
                if (entry.MatchStarts != null)
                {
                    foreach (var path in entry.MatchStarts.Keys.Where(removedPaths.Contains).ToList())
                        entry.MatchStarts.Remove(path);
                }
                if (entry.Files.Count < 2) continue;
                bool allExact = !String.IsNullOrEmpty(entry.Files[0].Digest) && entry.Files.All(f => f.Digest == entry.Files[0].Digest);
                if (allExact && entry.Kind == "Visual") entry.Kind = "Exact";
            }
            scanGroups.RemoveAll(g => g.Files.Count < 2);
            results.Groups.RemoveAll(g => g.Files.Count < 2 || IgnoredPairs.SourceOf(g).Files.Count < 2);
            reviewGroups.RemoveAll(g => g.Files.Count < 2 || IgnoredPairs.SourceOf(g).Files.Count < 2);
            ForgetRemovedPaths(removedPaths);
            return RebuildReviewGroups(preferred, keeper, manual);
        }

        private async void ChangeFile(MatchGroup group, VideoItem item, FileAction action)
        {
            if (scan != null || reviewBusy || changedScope || !OnCurrentPage(group)) return;
            bool move = action == FileAction.Move;
            bool recycle = !move && UseRecycleBin;
            string destination = null;
            if (move)
            {
                using (var dialog = new Forms.FolderBrowserDialog { Description = "Choose where to move " + Path.GetFileName(item.Path), ShowNewFolderButton = true })
                {
                    if (dialog.ShowDialog(new OwnerHandle(Window)) != Forms.DialogResult.OK) return;
                    destination = dialog.SelectedPath;
                }
            }
            else if (ConfirmDeletions)
            {
                string question = (recycle ? "Move this file to the Recycle Bin?" : "Permanently delete this file from disk?") +
                    "\n\n" + item.Path + "\n\nSize: " + FormatSize(item.Size);
                if (group.Kind == "Partial") question += "\n\nOnly part of these videos matches. Deleting this file also removes footage outside the shared section.";
                else if (group.Kind == "Variant") question += "\n\nThis version may have different characters, costumes or footage outside the scene.";
                else if (group.Kind == "Excerpts")
                {
                    var source = ExcerptGroups.Source(group);
                    if (source == item) question += "\n\nThis is the source video. Its excerpts cover individual sections.";
                    else if (ExcerptGroups.CoverageNote(group, source, item) != null) question += "\n\nThis clip may contain footage outside the verified match.";
                }
                else if (group.Kind != "Exact") question += "\n\nThis is a visual match. Audio and edits may differ.";
                if (!ThemeDialogs.ConfirmDelete(Window, question, recycle)) return;
            }
            reviewBusy = true;
            UpdateActions();
            T("RunStatus").Text = move ? "Moving video…" : recycle ? "Moving video to the Recycle Bin…" : "Deleting video…";
            int index = Picker.SelectedIndex;
            try
            {
                await ReleasePreviewFiles();
                await Task.Run(delegate { if (move) Review.MoveToFolder(group, item, destination); else Review.Delete(group, item, recycle); });
                group = RemoveReviewedPaths(new[] { item.Path }, group);
                T("RunStatus").Text = move ? "Video moved" : recycle ? "Video moved to the Recycle Bin" : "Video permanently deleted";
                RefreshResults(index, group);
                if (!move) await CheckDeletedFileFolders(new[] { item.Path });
            }
            catch (Exception ex)
            {
                T("RunStatus").Text = "File action stopped";
                RefreshResults(index, group);
                ThemeDialogs.Notice(Window, ex.Message, move ? "Could not move video" : recycle ? "Could not recycle video" : "Could not delete video");
            }
            finally { reviewBusy = false; UpdateActions(); }
        }

        private void Export()
        {
            if (!visibleGroups.Any()) return;
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", Title = "Export matches — FrameTwins", FileName = "FrameTwins matches.csv", DefaultExt = ".csv" };
            if (dialog.ShowDialog(Window) != true) return;
            try { Review.ExportCsv(dialog.FileName, visibleGroups); T("RunStatus").Text = "CSV exported"; }
            catch (Exception ex) { ThemeDialogs.Notice(Window, ex.Message, "Could not export CSV"); }
        }

        private void ShowWarnings()
        {
            if (results == null || results.Warnings.Count == 0) return;
            ThemeDialogs.Notes(Window, String.Join(Environment.NewLine + Environment.NewLine, results.Warnings));
        }
    }
}
