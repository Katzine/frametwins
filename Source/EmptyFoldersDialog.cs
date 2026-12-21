using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace FrameTwins
{
    internal sealed class EmptyFoldersDialog
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private readonly string[] roots;
        private readonly bool recursive, confirmDeletions, recycle;
        private readonly HashSet<string> recent;
        private readonly Window window;
        private readonly ListBox list;
        private readonly TextBlock status, message;
        private readonly Button selectAll, rescan, notes, remove;
        private List<Row> rows = new List<Row>();
        private List<string> warnings = new List<string>();
        private EmptyFolderScan snapshot;
        private CancellationTokenSource operation;
        private bool removing, closed, closeAfterRemoval;
        private readonly List<string> removedPaths = new List<string>();

        private sealed class Row : INotifyPropertyChanged
        {
            private readonly EmptyFoldersDialog review;
            private bool selected;
            internal readonly EmptyFolderItem Item;
            public string Path { get { return Item.Path; } }
            public bool CanRemove { get { return Item.CanRemove; } }
            public string Label { get; private set; }
            public bool Selected
            {
                get { return selected; }
                set { if (selected != value && CanRemove) review.Select(this, value); }
            }
            public event PropertyChangedEventHandler PropertyChanged;

            internal Row(EmptyFoldersDialog review, EmptyFolderItem item, bool recentlyEmptied)
            {
                this.review = review;
                Item = item;
                Label = item.IsEmpty ? (recentlyEmptied ? "Emptied by last deletion" : "Empty")
                    : (item.CanRemove ? "Only empty subfolders · selecting this includes them" : "Only empty subfolders");
                if (item.IsRoot) Label += " · scan folder (kept)";
                else if (!item.CanRemove) Label += " · protected";
            }

            internal void Check(bool value)
            {
                if (selected == value || !CanRemove) return;
                selected = value;
                var changed = PropertyChanged;
                if (changed != null) changed(this, new PropertyChangedEventArgs("Selected"));
            }
        }

        internal static List<string> Show(Window owner, IEnumerable<string> roots, bool recursive,
            IEnumerable<string> emptiedByLastDeletion, bool confirmDeletions, bool recycle)
        {
            var review = new EmptyFoldersDialog(owner, roots, recursive, emptiedByLastDeletion, confirmDeletions, recycle);
            review.window.ShowDialog();
            return review.removedPaths;
        }

        private EmptyFoldersDialog(Window owner, IEnumerable<string> roots, bool recursive, IEnumerable<string> lastDeletion, bool confirmDeletions, bool recycle)
        {
            this.roots = roots.ToArray();
            this.recursive = recursive;
            this.confirmDeletions = confirmDeletions;
            this.recycle = recycle;
            recent = new HashSet<string>(lastDeletion ?? Enumerable.Empty<string>(), Paths);
            window = (Window)MainWindowController.LoadView("EmptyFoldersDialog.xaml");
            window.Owner = owner;
            window.FontFamily = owner.FontFamily;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.SourceInitialized += delegate { ThemeDialogs.MatchOwnerTitleBar(window); };
            list = (ListBox)window.FindName("EmptyFolderList");
            status = (TextBlock)window.FindName("EmptyFolderStatus");
            message = (TextBlock)window.FindName("EmptyFolderMessage");
            selectAll = (Button)window.FindName("SelectAllFolders");
            rescan = (Button)window.FindName("RescanEmptyFolders");
            notes = (Button)window.FindName("FolderScanNotes");
            remove = (Button)window.FindName("RemoveEmptyFolders");
            MainWindowController.PreventRepeatedDelete(remove);
            remove.ToolTip = (recycle ? "Move selected empty folders to the Recycle Bin" : "Permanently delete selected empty folders") +
                (confirmDeletions ? " after confirmation." : " in one click.");
            selectAll.Click += delegate
            {
                bool next = rows.Any(r => r.CanRemove && !r.Selected);
                foreach (var row in rows) row.Check(next);
                UpdateSelection();
            };
            notes.Click += delegate { ThemeDialogs.Notes(window, String.Join("\n\n", warnings)); };
            remove.Click += async delegate { await RemoveSelected(); };
            rescan.Click += async delegate
            {
                if (operation == null) await Scan();
                else Cancel();
            };
            window.Closing += delegate(object sender, CancelEventArgs e)
            {
                if (removing)
                {
                    e.Cancel = true;
                    closeAfterRemoval = true;
                }
                Cancel();
            };
            window.Closed += delegate { closed = true; };
            window.ContentRendered += async delegate { await Scan(); };
        }

        private void Cancel()
        {
            if (operation == null) return;
            operation.Cancel();
            rescan.IsEnabled = false;
            status.Text = removing ? "Stopping folder removal…" : "Canceling scan…";
        }

        private static bool IsBelow(string path, string parent)
        {
            string prefix = parent.EndsWith("\\", StringComparison.Ordinal) ? parent : parent + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private void Select(Row row, bool selected)
        {
            if (operation != null) return;
            row.Check(selected);
            foreach (var other in rows)
            {
                if (!row.Item.IsEmpty && IsBelow(other.Path, row.Path)) other.Check(selected);
                else if (!selected && other.Selected && IsBelow(row.Path, other.Path)) other.Check(false);
            }
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            int eligible = rows.Count(r => r.CanRemove);
            int selected = rows.Count(r => r.Selected);
            selectAll.IsEnabled = operation == null && eligible > 0;
            selectAll.Content = selected > 0 && eligible == selected ? "Clear selection" : "Select all";
            selectAll.ToolTip = selected > 0 && eligible == selected ? "Clear the folder selection" : "Select all removable folders";
            remove.IsEnabled = operation == null && selected > 0;
            remove.Content = (recycle ? "Recycle " : "Delete ") + (selected > 0 ? Count(selected, "folder") : "selected") +
                (confirmDeletions ? "…" : " now");
        }

        private static string Count(int value, string noun)
        {
            return value.ToString("N0") + " " + noun + (value == 1 ? "" : "s");
        }

        private void SetNotes(List<string> items)
        {
            warnings = items;
            notes.Visibility = warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            notes.Content = "Notes (" + warnings.Count.ToString("N0") + ")";
        }

        private void EmptyMessage(string text)
        {
            message.Text = text;
            message.Visibility = String.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task Scan(string outcome = null, List<string> removalNotes = null)
        {
            if (closed || operation != null) return;
            var source = new CancellationTokenSource();
            operation = source;
            snapshot = null;
            rows = new List<Row>();
            list.ItemsSource = null;
            UpdateSelection();
            SetNotes(removalNotes ?? new List<string>());
            EmptyMessage("");
            rescan.Content = "Cancel scan";
            rescan.IsEnabled = true;
            status.Text = (outcome == null ? "" : outcome + "  ") + "Scanning for empty folders…";
            try
            {
                var found = await Task.Run(() => EmptyFolders.Scan(roots, recursive, source.Token));
                if (closed) return;
                source.Token.ThrowIfCancellationRequested();
                snapshot = found;
                rows = found.Folders.OrderByDescending(f => f.IsEmpty && recent.Contains(f.Path))
                    .ThenBy(f => f.Path, Paths).Select(f => new Row(this, f, recent.Contains(f.Path))).ToList();
                list.ItemsSource = rows;
                int emptyCount = rows.Count(r => r.Item.IsEmpty);
                int branchCount = rows.Count - emptyCount;
                status.Text = (outcome == null ? "" : outcome + "  ") + Count(emptyCount, "empty folder") +
                    (branchCount == 0 ? "" : " · " + branchCount.ToString("N0") + " with only empty subfolders") +
                    " · " + Count(found.FoldersChecked, "folder") + " checked";
                SetNotes(warnings.Concat(found.Warnings).ToList());
                EmptyMessage(rows.Count == 0 ? "No empty folders found." : "");
            }
            catch (OperationCanceledException)
            {
                if (!closed) status.Text = (outcome == null ? "" : outcome + "  ") + "Scan canceled.";
            }
            catch (Exception ex)
            {
                if (!closed)
                {
                    status.Text = "Folder scan could not finish.";
                    SetNotes(warnings.Concat(new[] { ex.Message }).ToList());
                }
            }
            finally
            {
                source.Dispose();
                operation = null;
                if (!closed)
                {
                    rescan.Content = "Rescan";
                    rescan.IsEnabled = true;
                    UpdateSelection();
                }
            }
        }

        private async Task RemoveSelected()
        {
            if (operation != null || snapshot == null) return;
            var selected = rows.Where(r => r.Selected && r.CanRemove).Select(r => r.Item).ToList();
            if (selected.Count == 0) return;
            if (confirmDeletions)
            {
                string question = String.Format(recycle ? "Move {0} to the Recycle Bin?" : "Permanently delete {0}?",
                    Count(selected.Count, "empty folder")) + "\n\n" +
                    String.Join("\n", selected.Select(f => f.Path));
                if (!ThemeDialogs.ConfirmRemoveFolders(window, question, recycle)) return;
            }
            var source = new CancellationTokenSource();
            operation = source;
            removing = true;
            list.IsEnabled = false;
            UpdateSelection();
            rescan.Content = "Stop";
            rescan.IsEnabled = true;
            status.Text = recycle ? "Moving selected folders to the Recycle Bin…" : "Permanently deleting empty folders…";
            string outcome;
            var removalNotes = new List<string>();
            try
            {
                var result = await Task.Run(() => EmptyFolders.Remove(snapshot, selected, source.Token, recycle));
                removedPaths.AddRange(result.Removed);
                recent.ExceptWith(result.Removed);
                outcome = (recycle ? "Recycled " : "Deleted ") + Count(result.Removed.Count, "folder") +
                    (result.Cancelled ? " before stopping." : ".");
                if (result.Warnings.Count > 0) outcome += " Check Notes for skipped folders.";
                removalNotes.AddRange(result.Warnings);
            }
            catch (OperationCanceledException) { outcome = "Folder removal canceled."; }
            catch (Exception ex) { outcome = "Folder removal could not finish."; removalNotes.Add(ex.Message); }
            finally
            {
                removing = false;
                source.Dispose();
                operation = null;
                list.IsEnabled = true;
            }
            if (closeAfterRemoval) { window.Close(); return; }
            await Scan(outcome, removalNotes);
        }
    }
}
