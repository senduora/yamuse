using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace YMusic.Native;

public partial class MainWindow
{
    private long _currentTrackRevealRequest;
    private ListBox? _currentTrackRevealOwner;
    private bool _trackRevealInputAttached;

    // Explicit navigation only. Resolve the index again after layout so a Next/
    // Previous commit between the click and the dispatcher uses the live cursor.
    private void RequestCurrentTrackReveal(ListBox list, Func<int> currentIndex, Func<bool> valid, Action? revealed = null)
    {
        if (ReferenceEquals(list, TracksList)) ObserveTrackRevealInput(list);
        var request = ++_currentTrackRevealRequest;
        _currentTrackRevealOwner = list;
        var account = _accountGeneration; var uid = _account?.Uid;
        void Apply(bool final)
        {
            if (_closed || request != _currentTrackRevealRequest || account != _accountGeneration
                || uid != _account?.Uid || !valid()) return;
            var index = currentIndex();
            if (index < 0 || index >= list.Items.Count) return;
            list.UpdateLayout();
            if (list.ActualWidth <= 0 || list.ActualHeight <= 0) return;
            var viewer = FindViewer(list);
            if (viewer is not null) SmoothScroll.CancelAnimation(viewer);
            var viewport = VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Pixel
                ? viewer?.Template?.FindName("PART_ScrollContentPresenter", viewer) as ScrollContentPresenter : null;
            // The main list has fixed-height rows. Jump directly to the target
            // viewport instead of realizing two sets of covers at the edge and
            // then the center. WPF's extent includes actual DPI rounding.
            if (ReferenceEquals(list, TracksList) && viewer is { ScrollableHeight: > 0 } && viewport is { ActualHeight: > 0 }
                && list.ItemContainerGenerator.ContainerFromIndex(index) is null)
            {
                var pitch = viewer.ExtentHeight / list.Items.Count;
                viewer.ScrollToVerticalOffset((index + 0.5) * pitch - viewport.ActualHeight / 2);
                list.UpdateLayout();
            }
            // Always resolve by index. The extent may still be settling, and
            // ScrollIntoView(item) would find the first repeated occurrence.
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement
                && CurrentTrackItemsHost(list) is { } host)
            {
                host.BringIndexIntoViewPublic(index);
                list.UpdateLayout();
            }
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row) return;
            if (viewer is not null && viewport is not null && row.IsDescendantOf(viewport))
            {
                var bounds = row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize));
                var offset = Math.Clamp(viewer.VerticalOffset + bounds.Top - (viewport.ActualHeight - bounds.Height) / 2,
                    0, viewer.ScrollableHeight);
                if (Math.Abs(offset - viewer.VerticalOffset) > 0.5)
                {
                    viewer.ScrollToVerticalOffset(offset);
                    list.UpdateLayout();
                }
            }
            else
            {
                row.BringIntoView();
                list.UpdateLayout();
            }
            if (final && request == _currentTrackRevealRequest)
            {
                _currentTrackRevealOwner = null;
                revealed?.Invoke();
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => Apply(false)));
        // Runs after Browse's stored-offset callback and WPF's deferred measure.
        // This bounded second pass also handles a cursor changed during layout.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => Apply(true)));
    }

    private void ObserveTrackRevealInput(ListBox list)
    {
        if (_trackRevealInputAttached) return;
        _trackRevealInputAttached = true;
        list.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler((_, _) => Cancel()), true);
        list.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => Cancel()), true);
        list.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (IsTrackRevealNavigationKey(args.Key)) Cancel();
        }), true);

        void Cancel()
        {
            if (!ReferenceEquals(_currentTrackRevealOwner, list)) return;
            _currentTrackRevealOwner = null;
            _currentTrackRevealRequest++;
        }
    }

    private static bool IsTrackRevealNavigationKey(Key key) => key is Key.Up or Key.Down or Key.Left or Key.Right
        or Key.PageUp or Key.PageDown or Key.Home or Key.End;

    private static VirtualizingPanel? CurrentTrackItemsHost(DependencyObject root)
    {
        if (root is VirtualizingPanel { IsItemsHost: true } panel) return panel;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (CurrentTrackItemsHost(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }
}
