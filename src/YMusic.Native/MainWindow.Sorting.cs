using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace YMusic.Native;

public partial class MainWindow
{
    private ListSourceOrder? _trackOrder, _catalogOrder, _downloadOrder;
    private ListSortStore? _listSortStore;
    private Dictionary<string, ListSortRule> _listSorts = [];
    private readonly Dictionary<string, ListSortRule> _unsavedListSorts = [];
    private bool _sortingReady, _syncSortUi;
    private bool _downloadedSortRefreshPending;
    private DateTime _lastDownloadSortRefresh;
    private string SortContext => _section == "download-center" ? "downloads" : _catalogShowing
        ? _section == "search" ? "catalog:search:" + (_collectionsSearch ? "collections" : _searchType) : "catalog:" + _section
        : "tracks:" + _section;
    private ListSortRule CurrentListSort => _listSorts.GetValueOrDefault(SortContext) ?? new();
    private static readonly ListSortOption[] TrackSortOptions = [new(ListSortField.Original, "Исходный порядок"), new(ListSortField.Title, "По названию"),
        new(ListSortField.Artist, "По исполнителю"), new(ListSortField.Album, "По альбому"), new(ListSortField.Duration, "По длительности"), new(ListSortField.Downloaded, "По скачиванию")];
    private static readonly ListSortOption[] NameSortOptions = [TrackSortOptions[0], TrackSortOptions[1]];
    private static readonly ListSortOption[] AlbumSortOptions = [TrackSortOptions[0], TrackSortOptions[1], TrackSortOptions[2]];
    private static readonly ListSortOption[] DownloadSortOptions = [TrackSortOptions[0], TrackSortOptions[1], TrackSortOptions[2],
        new(ListSortField.State, "По состоянию"), new(ListSortField.Progress, "По прогрессу"), new(ListSortField.Size, "По размеру"), new(ListSortField.Error, "По причине ошибки")];
    private ListSortOption[] CurrentSortOptions => _section == "download-center" ? DownloadSortOptions : !_catalogShowing ? TrackSortOptions
        : _section == "albums" || _section == "search" && _searchType == "album" && !_collectionsSearch ? AlbumSortOptions
        : _section == "search" && !_collectionsSearch && _searchType is "all" or "track" ? TrackSortOptions : NameSortOptions;

    private void InitializeSortingSources()
    {
        _trackOrder = new(_tracks); _catalogOrder = new(_catalogItems); _downloadOrder = new(_downloadQueue.Entries);
    }
    private void InitializeSorting()
    {
        if (_restore && !_demo) { _listSortStore = new(_diagnosticsDirectory); _listSorts = _listSortStore.Load(); }
        _sortingReady = true; ApplyListSorting(false);
    }

    // WPF resolves a bulk selection in display order. A playlist can have a
    // different, deliberate selection order (including the primary row for Play).
    // Reorder the view only when necessary, never the source or playback queue.
    private void RestoreOrderedTrackSelection(TrackRow[] selected)
    {
        if (TracksList.SelectedItems.Count != 0) TracksList.UnselectAll();
        if (selected.Length == 0) return;
        if (selected.Length == 1) { TracksList.SelectedItem = selected[0]; return; }
        var view = (ListCollectionView)_view;
        var ranks = new Dictionary<TrackRow, int>(selected.Length, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < selected.Length; i++) ranks.TryAdd(selected[i], i);
        var inOrder = view.Cast<TrackRow>().Where(ranks.ContainsKey).SequenceEqual(selected);
        var sort = view.CustomSort;
        try
        {
            if (!inOrder)
                view.CustomSort = Comparer<TrackRow>.Create((left, right) =>
                    ranks.GetValueOrDefault(left, int.MaxValue).CompareTo(ranks.GetValueOrDefault(right, int.MaxValue)));
            if (selected.Length == view.Count && ranks.Count == view.Count) TracksList.SelectAll();
            else TracksList.ReplaceSelection(selected);
        }
        finally { if (!inOrder) view.CustomSort = sort; }
    }

    private void ApplyListSorting(bool preserveSelection)
    {
        if (!_sortingReady) return;
        var options = CurrentSortOptions;
        var rule = CurrentListSort;
        if (!options.Any(o => o.Field == rule.Field)) rule = new();
        _syncSortUi = true;
        try
        {
            ListSortCombo.ItemsSource = options; ListSortCombo.SelectedValue = rule.Field;
            SortDirectionButton.IsEnabled = rule.Field != ListSortField.Original;
            SortDirectionButton.Content = rule.Descending ? "↓" : "↑";
            SortDirectionButton.ToolTip = rule.Descending ? "По убыванию · переключить по возрастанию" : "По возрастанию · переключить по убыванию";
            AutomationProperties.SetName(SortDirectionButton, (string)SortDirectionButton.ToolTip);
            ListSortControls.Visibility = ListSortStore.ValidContext(SortContext) ? Visibility.Visible : Visibility.Collapsed;
            ListSortControls.ToolTip = _section == "queue" ? "Сортировка списка сохраняет порядок воспроизведения. Его можно менять кнопками выше списка." : "Сортировка сохраняется для этого раздела. Исходный порядок возвращает порядок сервиса.";
        }
        finally { _syncSortUi = false; }
        if (_section == "download-center")
        {
            var view = (ListCollectionView)CollectionViewSource.GetDefaultView(_downloadQueue.Entries);
            view.CustomSort = rule.Field == ListSortField.Original ? null : new StableListComparer(rule, _downloadOrder!);
            UpdateDownloadSortHeaders(rule);
            return;
        }
        if (_catalogShowing)
        {
            var selected = preserveSelection ? CatalogList.SelectedItem : null;
            var view = (ListCollectionView)CollectionViewSource.GetDefaultView(_catalogItems);
            Dictionary<string, int>? groups = view.GroupDescriptions.Count == 0 ? null
                : _catalogItems.Select(item => item.Kind).Distinct().Select((kind, index) => (kind, index)).ToDictionary(p => p.kind, p => p.index);
            view.CustomSort = rule.Field == ListSortField.Original ? null : new StableListComparer(rule, _catalogOrder!, groups);
            if (selected is not null) CatalogList.SelectedItem = selected;
        }
        else
        {
            var view = (ListCollectionView)_view;
            if (_section == "queue")
            {
                // Queue rows are ordered by occurrence before they enter the shared view.
                if (!preserveSelection || view.CustomSort is not null) view.CustomSort = null;
                if (preserveSelection) SortVisibleQueue(rule);
            }
            else
            {
                // WPF retains selected rows on Reset when their objects and filter remain the same.
                view.CustomSort = rule.Field == ListSortField.Original ? null : new StableListComparer(rule, _trackOrder!);
            }
        }
        UpdateSortHeaders(rule);
    }
    private void UpdateSortHeaders(ListSortRule rule)
    {
        if (TracksList.View is not GridView grid) return;
        foreach (var column in grid.Columns)
            if (column.Header is GridViewColumnHeader { Tag: string key } header && Enum.TryParse<ListSortField>(key, out var field))
            {
                var label = field switch { ListSortField.Title => "НАЗВАНИЕ", ListSortField.Artist => "ИСПОЛНИТЕЛЬ", ListSortField.Album => "АЛЬБОМ", ListSortField.Duration => "ВРЕМЯ", ListSortField.Downloaded => "↓", _ => "#" };
                header.Content = label + (rule.Field == field && field != ListSortField.Original ? rule.Descending ? " ↓" : " ↑" : "");
                header.ToolTip = field == ListSortField.Original ? "Вернуть исходный порядок" : field == ListSortField.Downloaded
                    ? "Сортировать по наличию скачанного файла" : "Сортировать: " + label.ToLower(System.Globalization.CultureInfo.CurrentCulture);
                AutomationProperties.SetName(header, (string)header.ToolTip);
            }
    }
    private void ChangeListSort(ListSortRule rule)
    {
        var context = SortContext;
        if (!_sortingReady || _syncSortUi || !ListSortStore.ValidContext(context)) return;
        _listSorts[context] = rule;
        ApplyListSorting(true);
        if (IsPlaybackContextView())
        {
            _playbackContextSort = rule;
        }
        if (_section == "offline" || IsPlaybackContextView()) UpdateQueuePlayingIndex();
        if (_listSortStore is not null) _unsavedListSorts[context] = rule;
        if (!TryFlushUnsavedListSorts())
        {
            SetStatus("Сортировка применена, но её не удалось сохранить на диске.", true);
            return;
        }
        if (_section == "queue") SetStatus("Список отсортирован · порядок воспроизведения сохранён");
    }

    private bool TryFlushUnsavedListSorts()
    {
        if (_listSortStore is not { } store || _unsavedListSorts.Count == 0) return true;
        try
        {
            _listSorts = store.SaveChanges(_unsavedListSorts);
            _unsavedListSorts.Clear();
            return true;
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            _diagnostics.LastErrorType = "ListSortSave:" + error.GetType().Name;
            return false;
        }
    }
    private void ListSort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_sortingReady || _syncSortUi || ListSortCombo.SelectedItem is not ListSortOption option) return;
        ChangeListSort(new(option.Field, option.Field == ListSortField.Downloaded));
    }
    private void SortDirection_Click(object sender, RoutedEventArgs e)
    { if (CurrentListSort.Field != ListSortField.Original) ChangeListSort(CurrentListSort with { Descending = !CurrentListSort.Descending }); }
    private void TrackSort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader { Tag: string key } || !Enum.TryParse<ListSortField>(key, out var field)) return;
        e.Handled = true;
        var current = CurrentListSort;
        var firstDescending = field == ListSortField.Downloaded;
        ChangeListSort(field == ListSortField.Original ? new() : current.Field == field
            ? current.Descending != firstDescending ? new() : current with { Descending = !current.Descending } : new(field, firstDescending));
    }
    private void QueueDownloadedSortRefresh()
    {
        if (!_sortingReady || _downloadedSortRefreshPending || CurrentListSort.Field != ListSortField.Downloaded) return;
        _downloadedSortRefreshPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _downloadedSortRefreshPending = false;
            if (!_closed && CurrentListSort.Field == ListSortField.Downloaded) ApplyListSorting(true);
        }));
    }
    private void RefreshDownloadSort(bool force)
    {
        if (_section != "download-center" || CurrentListSort.Field is not (ListSortField.State or ListSortField.Progress or ListSortField.Size or ListSortField.Error)
            || !force && DateTime.UtcNow - _lastDownloadSortRefresh < TimeSpan.FromSeconds(1)) return;
        _lastDownloadSortRefresh = DateTime.UtcNow;
        CollectionViewSource.GetDefaultView(_downloadQueue.Entries).Refresh();
    }
    private GridViewColumnHeader DownloadSortHeader(string title, ListSortField field)
    {
        var header = new GridViewColumnHeader { Content = title, Tag = field, ToolTip = "Сортировать: " + title.ToLower(System.Globalization.CultureInfo.CurrentCulture), Cursor = System.Windows.Input.Cursors.Hand };
        header.Click += (_, e) =>
        {
            e.Handled = true;
            var rule = CurrentListSort;
            ChangeListSort(rule.Field == field ? rule.Descending ? new() : rule with { Descending = true } : new(field));
        };
        return header;
    }
    private void UpdateDownloadSortHeaders(ListSortRule rule)
    {
        if (_downloadCenterView?.Children.OfType<ListView>().SingleOrDefault()?.View is not GridView grid) return;
        foreach (var column in grid.Columns)
            if (column.Header is GridViewColumnHeader { Tag: ListSortField field } header)
            {
                var title = field switch { ListSortField.Title => "Трек / исполнитель", ListSortField.State => "Состояние", ListSortField.Progress => "Прогресс", ListSortField.Size => "Получено / размер", _ => "Причина ошибки" };
                header.Content = title + (rule.Field == field ? rule.Descending ? " ↓" : " ↑" : "");
            }
    }
    private void CloseSorting()
    { _trackOrder?.Dispose(); _catalogOrder?.Dispose(); _downloadOrder?.Dispose(); }
}
