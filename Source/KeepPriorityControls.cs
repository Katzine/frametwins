using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace FrameTwins
{
    internal sealed class KeepPriorityControls
    {
        private readonly ListBox list;
        private readonly Button up, down;
        private readonly ObservableCollection<ListBoxItem> rows = new ObservableCollection<ListBoxItem>();
        private readonly Action<KeeperCriterion[]> changed;

        internal KeepPriorityControls(Window window, IEnumerable<KeeperCriterion> order, Action<KeeperCriterion[]> changed)
        {
            list = (ListBox)window.FindName("KeepPriorityList");
            up = (Button)window.FindName("KeepPriorityUp");
            down = (Button)window.FindName("KeepPriorityDown");
            this.changed = changed;
            foreach (var criterion in order) rows.Add(new ListBoxItem { Tag = criterion });
            NumberRows();
            list.ItemsSource = rows;
            list.SelectionChanged += delegate { UpdateButtons(); };
            up.Click += delegate { Move(-1); };
            down.Click += delegate { Move(1); };
            list.SelectedIndex = 0;
            UpdateButtons();
        }

        private void NumberRows()
        {
            for (int i = 0; i < rows.Count; i++)
                rows[i].Content = (i + 1) + ".  " + KeeperPriority.Label((KeeperCriterion)rows[i].Tag);
        }

        private void UpdateButtons()
        {
            int selected = list.SelectedIndex;
            up.IsEnabled = selected > 0;
            down.IsEnabled = selected >= 0 && selected < rows.Count - 1;
        }

        private void Move(int direction)
        {
            int selected = list.SelectedIndex, target = selected + direction;
            if (selected < 0 || target < 0 || target >= rows.Count) return;
            rows.Move(selected, target);
            NumberRows();
            list.SelectedIndex = target;
            UpdateButtons();
            changed(rows.Select(row => (KeeperCriterion)row.Tag).ToArray());
        }
    }
}
