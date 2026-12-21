using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace FrameTwins
{
    internal static class ThemeDialogs
    {
        private const int ImmersiveDarkMode = 20;
        private const int CaptionColor = 35;
        private const int CaptionTextColor = 36;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        internal static void SetTitleBar(Window window, bool dark)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || SystemParameters.HighContrast) return;
            int enabled = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, ImmersiveDarkMode, ref enabled, sizeof(int));
            // Windows 11 supports explicit caption colors. Earlier versions ignore these attributes.
            SetCaptionColor(hwnd, CaptionColor, window.TryFindResource("WindowBg") as SolidColorBrush);
            SetCaptionColor(hwnd, CaptionTextColor, window.TryFindResource("TextMain") as SolidColorBrush);
        }

        private static void SetCaptionColor(IntPtr hwnd, int attribute, SolidColorBrush brush)
        {
            if (brush == null) return;
            Color color = brush.Color;
            int colorRef = color.R | (color.G << 8) | (color.B << 16);
            DwmSetWindowAttribute(hwnd, attribute, ref colorRef, sizeof(int));
        }

        internal static void Notice(Window owner, string message, string title)
        {
            Show(owner, title, message, "OK");
        }

        internal static bool ConfirmDelete(Window owner, string message, bool recycle)
        {
            if (recycle) return Show(owner, "Recycle this video?", message, "Cancel", "Move to Recycle Bin");
            return Show(owner, "Delete video permanently?", message, "Cancel", "Delete permanently");
        }

        internal static bool ConfirmDeleteEntireGroup(Window owner, string message, bool recycle)
        {
            if (recycle) return Show(owner, "Recycle this entire group?", message, "Cancel", "Recycle entire group", true);
            return Show(owner, "Permanently delete this entire group?", message, "Cancel", "Delete entire group", true);
        }

        internal static bool ConfirmDeleteOthers(Window owner, string message, bool recycle)
        {
            if (recycle) return Show(owner, "Recycle the other files?", message, "Cancel", "Recycle other files", true);
            return Show(owner, "Permanently delete the other files?", message, "Cancel", "Delete other files permanently", true);
        }

        internal static bool ConfirmRemoveFolders(Window owner, string message, bool recycle)
        {
            return recycle ? Show(owner, "Recycle empty folders?", message, "Cancel", "Move to Recycle Bin", true) :
                Show(owner, "Permanently delete empty folders?", message, "Cancel", "Delete permanently", true);
        }

        internal static bool ConfirmClearKeeper(Window owner, string message)
        {
            return Show(owner, "Clear this saved choice?", message, "Cancel", "Clear choice", true);
        }

        internal static void MatchOwnerTitleBar(Window window)
        {
            for (var owner = window.Owner; owner != null; owner = owner.Owner)
            {
                var toggle = owner.FindName("DarkMode") as CheckBox;
                if (toggle != null) { SetTitleBar(window, toggle.IsChecked == true); return; }
            }
        }

        internal static void Notes(Window owner, string text)
        {
            Show(owner, "Scan notes", text, "Close", expanded: true);
        }

        private static bool Show(Window owner, string title, string message, string dismissText, string confirmText = null, bool expanded = false)
        {
            var dialog = new Window
            {
                Title = title + " — FrameTwins", Owner = owner, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = owner.FontFamily, UseLayoutRounding = true,
                Width = expanded ? 660 : 530, Height = expanded ? 400 : 245,
                MinWidth = 320, MinHeight = 180
            };
            // A modal window has a separate WPF resource scope. Share the owner's
            // palette and control styles so its buttons and scroll bars use the same theme.
            dialog.Resources.MergedDictionaries.Add(owner.Resources);
            dialog.SetResourceReference(Control.BackgroundProperty, "WindowBg");
            dialog.SetResourceReference(Control.ForegroundProperty, "TextMain");
            dialog.SourceInitialized += delegate { MatchOwnerTitleBar(dialog); };

            var panel = new DockPanel { Margin = new Thickness(16) };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            if (confirmText != null)
            {
                var delete = ButtonFor(confirmText);
                delete.SetResourceReference(Control.ForegroundProperty, "Danger");
                delete.Margin = new Thickness(0, 0, 8, 0);
                delete.Click += delegate { dialog.DialogResult = true; };
                actions.Children.Add(delete);
            }
            var close = ButtonFor(dismissText);
            close.IsDefault = true;
            close.IsCancel = true;
            actions.Children.Add(close);

            var body = new TextBox
            {
                Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                FontSize = 14, Padding = new Thickness(10)
            };
            body.SetResourceReference(Control.ForegroundProperty, "TextMain");
            AutomationProperties.SetName(body, title);
            var surface = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = body };
            surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBg");
            surface.SetResourceReference(Border.BorderBrushProperty, "BorderTone");
            panel.Children.Add(surface);
            dialog.Content = panel;
            FocusManager.SetFocusedElement(dialog, expanded && confirmText == null ? (IInputElement)body : close);
            return dialog.ShowDialog() == true;
        }

        private static Button ButtonFor(string text)
        {
            var button = new Button { Content = text, MinWidth = 80 };
            button.SetResourceReference(FrameworkElement.StyleProperty, "Action");
            return button;
        }
    }
}
