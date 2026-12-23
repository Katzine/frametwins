using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FrameTwins
{
    internal sealed class ComparisonList : ListBox
    {
        private sealed class Row : ListBoxItem
        {
            public ComparisonEntry Entry;
            public CancellationTokenSource Preview;

            public void Release()
            {
                if (Preview != null)
                {
                    Preview.Cancel();
                    Preview.Dispose();
                    Preview = null;
                }
                Entry = null;
                Content = null;
            }
        }

        private readonly HashSet<Row> realized = new HashSet<Row>();
        private Func<ComparisonEntry, CancellationToken, FrameworkElement> build;
        private ScrollViewer viewer;
        private int generation;

        internal ComparisonList()
        {
            SetResourceReference(TemplateProperty, "ComparisonListTemplate");
            SetResourceReference(BackgroundProperty, "WindowBg");
            BorderThickness = new Thickness(0);
            Padding = new Thickness(0);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(this, "Compare with");
            ScrollViewer.SetVerticalScrollBarVisibility(this, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
            ScrollViewer.SetCanContentScroll(this, true);
            ScrollViewer.SetPanningMode(this, PanningMode.VerticalOnly);
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
            VirtualizingPanel.SetCacheLengthUnit(this, VirtualizationCacheLengthUnit.Page);
            VirtualizingPanel.SetCacheLength(this, new VirtualizationCacheLength(.25, .25));
            ItemContainerStyle = MakeRowStyle();
        }

        private static Style MakeRowStyle()
        {
            var border = new FrameworkElementFactory(typeof(Border), "RowBorder");
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
            var focus = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Accent"), "RowBorder"));
            template.Triggers.Add(focus);
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(TemplateProperty, template));
            style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, 2, 6)));
            return style;
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            viewer = FindViewer(this);
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            if (e.Handled || viewer == null) return;
            // A wrapped, selectable path has its own TextBox scroll viewer. The wheel
            // anywhere on a comparison row belongs to the list, including over that path.
            e.Handled = true;
            viewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent
            });
        }

        private static ScrollViewer FindViewer(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var found = child as ScrollViewer ?? FindViewer(child);
                if (found != null) return found;
            }
            return null;
        }

        protected override DependencyObject GetContainerForItemOverride() { return new Row(); }

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            var row = (Row)element;
            row.Release();
            var entry = item as ComparisonEntry;
            if (entry == null || build == null) return;
            row.Entry = entry;
            row.Preview = new CancellationTokenSource();
            realized.Add(row);
            AutomationProperties.SetName(row, entry.File.Path);
            row.Content = build(entry, row.Preview.Token);
        }

        protected override void ClearContainerForItemOverride(DependencyObject element, object item)
        {
            var row = (Row)element;
            realized.Remove(row);
            row.Release();
            base.ClearContainerForItemOverride(element, item);
        }

        private Row TopRow()
        {
            if (viewer == null) return null;
            Row first = null;
            double closest = double.PositiveInfinity;
            foreach (var row in realized)
            {
                if (row.Entry == null || row.ActualHeight <= 0 || !viewer.IsAncestorOf(row)) continue;
                double y = RowY(row);
                if (y < closest && y < viewer.ViewportHeight && y + row.ActualHeight > 0)
                {
                    closest = y;
                    first = row;
                }
            }
            return first;
        }

        private double RowY(Row row) { return row.TransformToAncestor(viewer).Transform(new Point()).Y; }
        internal string TopPath { get { var row = TopRow(); return row == null ? null : row.Entry.File.Path; } }
        internal double Offset { get { return viewer == null ? 0 : viewer.VerticalOffset; } }

        internal void ClearFiles()
        {
            generation++;
            build = null;
            foreach (var row in realized.ToArray()) row.Release();
            realized.Clear();
            ItemsSource = null;
        }

        internal void ShowFiles(IList<ComparisonEntry> files, Func<ComparisonEntry, CancellationToken, FrameworkElement> buildRow,
            string anchorPath, double fallbackOffset, MatchGroup active)
        {
            var oldTop = TopRow();
            var oldGroup = oldTop == null ? null : oldTop.Entry.Group;
            double inside = oldTop != null && String.Equals(oldTop.Entry.File.Path, anchorPath, StringComparison.OrdinalIgnoreCase)
                ? -RowY(oldTop) : 0;
            ClearFiles();
            build = buildRow;
            ItemsSource = files;
            int current = generation;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
            {
                if (generation != current) return;
                ApplyTemplate();
                if (viewer == null) return;
                var anchor = anchorPath == null ? null : files.Where(f =>
                    String.Equals(f.File.Path, anchorPath, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.Group == oldGroup)
                    .ThenByDescending(f => f.Group == active).FirstOrDefault();
                viewer.ScrollToVerticalOffset(Math.Max(0, fallbackOffset));
                if (anchor == null) return;
                UpdateLayout();
                ScrollIntoView(anchor);
                UpdateLayout();
                var row = ItemContainerGenerator.ContainerFromItem(anchor) as Row;
                if (row != null && viewer.IsAncestorOf(row))
                    viewer.ScrollToVerticalOffset(viewer.VerticalOffset + RowY(row) + inside);
            }));
        }
    }
}
