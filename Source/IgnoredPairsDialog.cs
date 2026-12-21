using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace FrameTwins
{
    internal static class IgnoredPairsDialog
    {
        internal static void Show(Window owner, Func<List<IgnoredPair>> entries, Action<string> restore)
        {
            var dialog = new Window
            {
                Title = "Ignored pairs — FrameTwins", Owner = owner, ShowInTaskbar = false,
                Width = 720, Height = 435, MinWidth = 350, MinHeight = 200,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = owner.FontFamily, FontSize = 14, UseLayoutRounding = true
            };
            NameScope.SetNameScope(dialog, new NameScope());
            dialog.Resources.MergedDictionaries.Add(owner.Resources);
            dialog.SetResourceReference(Control.BackgroundProperty, "WindowBg");
            dialog.SetResourceReference(Control.ForegroundProperty, "TextMain");
            dialog.SourceInitialized += delegate
            {
                var toggle = owner.FindName("DarkMode") as CheckBox;
                ThemeDialogs.SetTitleBar(dialog, toggle != null && toggle.IsChecked == true);
            };

            var panel = new DockPanel { Margin = new Thickness(16) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);

            var restoreButton = new Button
            {
                Name = "RestorePair", Content = "Restore pair", Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "Show this pair in match results again"
            };
            restoreButton.SetResourceReference(FrameworkElement.StyleProperty, "Action");
            var close = new Button { Name = "ClosePairs", Content = "Close", MinWidth = 80, IsDefault = true, IsCancel = true };
            close.SetResourceReference(FrameworkElement.StyleProperty, "Action");
            actions.Children.Add(restoreButton);
            actions.Children.Add(close);

            var list = new ListBox
            {
                Name = "IgnoredPairList", BorderThickness = new Thickness(0),
                ItemTemplate = (DataTemplate)owner.FindResource("IgnoredPairPaths"),
                ItemContainerStyle = (Style)owner.FindResource("IgnoredPairRow")
            };
            list.SetResourceReference(Control.BackgroundProperty, "SurfaceBg");
            list.SetResourceReference(Control.ForegroundProperty, "TextMain");
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            AutomationProperties.SetName(list, "Ignored video pairs");
            var empty = new TextBlock
            {
                Name = "EmptyIgnoredPairs", Text = "No ignored pairs.",
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var content = new Grid();
            content.Children.Add(list);
            content.Children.Add(empty);
            var surface = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(4), BorderThickness = new Thickness(1), Child = content };
            surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBg");
            surface.SetResourceReference(Border.BorderBrushProperty, "BorderTone");
            panel.Children.Add(surface);
            dialog.Content = panel;
            foreach (FrameworkElement control in new FrameworkElement[] { list, restoreButton, close, empty })
                dialog.RegisterName(control.Name, control);

            Action<int> reload = delegate(int index)
            {
                var pairs = entries();
                list.ItemsSource = pairs;
                list.SelectedIndex = Math.Min(index, pairs.Count - 1);
                bool hasPairs = pairs.Count > 0;
                list.Visibility = hasPairs ? Visibility.Visible : Visibility.Collapsed;
                empty.Visibility = hasPairs ? Visibility.Collapsed : Visibility.Visible;
                restoreButton.IsEnabled = list.SelectedItem != null;
                if (hasPairs) list.ScrollIntoView(list.SelectedItem);
            };
            list.SelectionChanged += delegate { restoreButton.IsEnabled = list.SelectedItem != null; };
            restoreButton.Click += delegate
            {
                var pair = list.SelectedItem as IgnoredPair;
                if (pair == null) return;
                int index = list.SelectedIndex;
                try { restore(pair.Key); }
                catch (Exception ex) { ThemeDialogs.Notice(dialog, ex.Message, "Could not restore pair"); return; }
                reload(index);
                if (list.Items.Count == 0) close.Focus();
            };
            reload(0);
            FocusManager.SetFocusedElement(dialog, list.Items.Count > 0 ? (IInputElement)list : close);
            dialog.ShowDialog();
        }
    }
}
