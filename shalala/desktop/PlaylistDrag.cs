using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shalala;

public partial class MainWindow
{
    private (Playlist List, int Index)? dragging;
    private Border? insertion;
    private const string PlaylistDrag = "Shalala.Playlist.Row";

    private void EnableReorder(DockPanel row, Playlist list, int index)
    {
        row.Background = Brushes.Transparent;
        row.AllowDrop = true;
        var grip = Label("⠿", 21, Brush("#ce9faa"));
        grip.Cursor = Cursors.SizeAll;
        grip.ToolTip = "Перетащите трек на новое место";
        grip.Margin = new Thickness(6, 0, 11, 0);
        DockPanel.SetDock(grip, Dock.Left);
        row.Children.Add(grip);
        var mark = new Border { BorderBrush = Brush("#ff4768"), Child = row, Padding = new Thickness(0, 2, 0, 2) };
        row.Margin = new Thickness(0);
        CatalogRows.Children.Add(mark);
        Point? start = null;
        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = null;
            if (writingList || list.Items.Length < 2) return;
            if (e.GetPosition(row).X >= row.ActualWidth - 80) return;
            start = e.GetPosition(row);
            if (start.Value.X < 33 || e.OriginalSource == row) row.CaptureMouse();
        };
        row.PreviewMouseLeftButtonUp += (_, _) =>
        {
            start = null;
            if (row.IsMouseCaptured) row.ReleaseMouseCapture();
        };
        row.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) { start = null; return; }
            if (start is not Point origin || dragging != null || writingList) return;
            var delta = e.GetPosition(row) - origin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            e.Handled = true;
            Mouse.Capture(null);
            dragging = (list, index);
            row.Opacity = .45;
            try { DragDrop.DoDragDrop(row, new DataObject(PlaylistDrag, index.ToString()), DragDropEffects.Move); }
            finally { row.Opacity = 1; dragging = null; ClearInsertion(); }
        };
        row.DragLeave += (_, _) => { if (insertion == mark) ClearInsertion(); };
        row.DragOver += (_, e) =>
        {
            if (dragging is not { } drag || drag.List != list || !e.Data.GetDataPresent(PlaylistDrag)) return;
            e.Handled = true;
            e.Effects = DragDropEffects.Move;
            var y = e.GetPosition(MainScroll).Y;
            if (y < 55) MainScroll.ScrollToVerticalOffset(MainScroll.VerticalOffset - 13);
            if (y > MainScroll.ActualHeight - 55) MainScroll.ScrollToVerticalOffset(MainScroll.VerticalOffset + 13);
            if (insertion != mark) ClearInsertion();
            insertion = mark;
            bool upper = e.GetPosition(row).Y < row.ActualHeight / 2;
            mark.BorderThickness = new Thickness(0, upper ? 2 : 0, 0, upper ? 0 : 2);
            mark.Padding = new Thickness(0, upper ? 0 : 2, 0, upper ? 2 : 0);
        };
        row.Drop += (_, e) =>
        {
            if (dragging is not { } drag || drag.List != list || !e.Data.GetDataPresent(PlaylistDrag)) return;
            e.Handled = true;
            e.Effects = DragDropEffects.Move;
            int slot = index + (e.GetPosition(row).Y >= row.ActualHeight / 2 ? 1 : 0);
            int to = slot > drag.Index ? slot - 1 : slot;
            if (to == drag.Index) return;
            var item = list.Items[drag.Index];
            restoreOffset = MainScroll.VerticalOffset;
            _ = EditList(new { op = "move", id = list.Id, item.Track, item.Audio, start = drag.Index, to, count = list.Items.Length });
        };
    }

    private void ClearInsertion()
    {
        if (insertion == null) return;
        insertion.BorderThickness = new Thickness(0);
        insertion.Padding = new Thickness(0, 2, 0, 2);
        insertion = null;
    }
}
