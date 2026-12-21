using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace FrameTwins
{
    internal static class KeeperDialog
    {
        internal static void Show(Window owner, KeeperSelections keepers, VideoItem focus,
            Func<MatchGroup> current, Func<bool> save, Action refresh)
        {
            var dialog = new Window
            {
                Title = "Saved choices — FrameTwins", Owner = owner, ShowInTaskbar = false,
                Width = 700, Height = 465, MinWidth = 390, MinHeight = 335,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = owner.FontFamily, FontSize = 14, UseLayoutRounding = true
            };
            NameScope.SetNameScope(dialog, new NameScope());
            dialog.Resources.MergedDictionaries.Add(owner.Resources);
            dialog.SetResourceReference(Control.BackgroundProperty, "WindowBg");
            dialog.SetResourceReference(Control.ForegroundProperty, "TextMain");
            dialog.SourceInitialized += delegate { ThemeDialogs.MatchOwnerTitleBar(dialog); };

            var panel = new DockPanel { Margin = new Thickness(16) };
            var caption = new TextBlock
            {
                Text = "FrameTwins remembers your choice for each group. Turning off Confirm deletions also skips warnings for files marked to keep elsewhere.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
            };
            DockPanel.SetDock(caption, Dock.Top);
            panel.Children.Add(caption);

            var search = new TextBox { Name = "FindChoice", Padding = new Thickness(6, 4, 6, 4),
                ToolTip = "Find a saved choice by file or folder name" };
            search.SetResourceReference(Control.BackgroundProperty, "ControlBg");
            search.SetResourceReference(Control.ForegroundProperty, "TextMain");
            search.SetResourceReference(Control.BorderBrushProperty, "BorderTone");
            search.SetResourceReference(TextBox.CaretBrushProperty, "TextMain");
            AutomationProperties.SetName(search, "Find a saved choice");
            var filter = new DockPanel { Margin = new Thickness(0, 0, 0, 10),
                Visibility = focus == null ? Visibility.Visible : Visibility.Collapsed };
            filter.Children.Add(new TextBlock { Text = "Find", VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0) });
            filter.Children.Add(search);
            DockPanel.SetDock(filter, Dock.Top);
            panel.Children.Add(filter);

            var clear = new Button { Name = "ClearChoice", Content = "Clear choice…",
                ToolTip = "Review this choice before clearing it", Margin = new Thickness(0, 0, 8, 0) };
            var close = new Button { Name = "CloseChoices", Content = "Close", MinWidth = 80, IsDefault = true, IsCancel = true };
            clear.SetResourceReference(FrameworkElement.StyleProperty, "Action");
            close.SetResourceReference(FrameworkElement.StyleProperty, "Action");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0) };
            actions.Children.Add(clear);
            actions.Children.Add(close);
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);

            var list = new ListBox
            {
                Name = "ChoiceList", BorderThickness = new Thickness(0),
                ItemTemplate = (DataTemplate)owner.FindResource("KeeperChoicePaths"),
                ItemContainerStyle = (Style)owner.FindResource("KeeperChoiceRow")
            };
            list.SetResourceReference(Control.BackgroundProperty, "SurfaceBg");
            list.SetResourceReference(Control.ForegroundProperty, "TextMain");
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
            AutomationProperties.SetName(list, "Saved choices");
            var empty = new TextBlock { Name = "NoChoices", HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var content = new Grid();
            content.Children.Add(list);
            content.Children.Add(empty);
            var surface = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(4),
                BorderThickness = new Thickness(1), Child = content };
            surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBg");
            surface.SetResourceReference(Border.BorderBrushProperty, "BorderTone");
            panel.Children.Add(surface);
            dialog.Content = panel;
            foreach (var control in new FrameworkElement[] { search, list, clear, close, empty })
                dialog.RegisterName(control.Name, control);

            var choices = keepers.SavedChoices(focus, current());
            Action show = delegate
            {
                var query = search.Text.Trim();
                var rows = choices.Where(r => r.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                list.ItemsSource = rows;
                list.SelectedIndex = rows.Count == 1 ? 0 : -1;
                clear.IsEnabled = list.SelectedItem != null;
                empty.Text = choices.Count > 0 ? "No choices match your search." :
                    focus == null ? "No saved choices." : "No saved choices remain for this file.";
                empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            };
            search.TextChanged += delegate { show(); };
            list.SelectionChanged += delegate { clear.IsEnabled = list.SelectedItem != null; };
            clear.Click += delegate
            {
                var row = list.SelectedItem as KeeperSelections.SavedChoice;
                if (row == null) return;
                string message = row.Path + "\n" + row.Context +
                    "\n\nThis clears only the selected choice. Other choices remain saved. The video stays on disk.";
                if (!ThemeDialogs.ConfirmClearKeeper(dialog, message)) return;
                try
                {
                    if (!keepers.Release(row, save)) return;
                    refresh();
                }
                catch (Exception ex) { ThemeDialogs.Notice(dialog, ex.Message, "Saved choices"); }
                choices = keepers.SavedChoices(focus, current());
                show();
                if (choices.Count == 0) close.Focus();
            };
            show();
            FocusManager.SetFocusedElement(dialog, focus == null ? (IInputElement)search : list);
            dialog.ShowDialog();
        }
    }
}
