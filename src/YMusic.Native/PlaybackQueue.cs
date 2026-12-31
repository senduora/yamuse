namespace YMusic.Native;

internal enum RepeatMode { Off, All, One }

// An in-memory navigation model. Own it on the WPF dispatcher; it does not play audio,
// change TrackRow.IsPlaying, persist data, or send listening/feedback requests.
internal sealed partial class PlaybackQueue
{
    // Each occurrence has its own identity, even for the same TrackRow. Its
    // position changes only when Touch publishes a new ordered Items snapshot.
    private sealed class Entry(long token, TrackRow track)
    {
        public long Token { get; } = token;
        public TrackRow Track { get; } = track;
        public int Index { get; set; }
    }
    private readonly Random _random;
    private readonly List<Entry> _entries = [];
    private readonly List<Entry> _past = [];
    private readonly List<Entry> _future = [];
    private readonly List<Entry> _shuffleBag = [];
    private readonly List<Entry> _playNext = [];
    private List<Entry>? _reservedShuffleCycle;
    private readonly HashSet<long> _cycleVisited = [];
    private readonly HashSet<long> _presentTokens = [];
    private const int NavigationHistoryLimit = 1000;
    private IReadOnlyList<TrackRow> _items = Array.AsReadOnly(Array.Empty<TrackRow>());
    private IReadOnlyList<TrackRow>? _history;
    private Entry? _current;
    private long _nextToken;
    private bool _shuffle;
    private RepeatMode _repeat;

    public PlaybackQueue(Random? random = null) => _random = random ?? Random.Shared;

    public IReadOnlyList<TrackRow> Items => _items;
    // Up to 1000 prior navigation steps, oldest first, excluding Current. Previous/
    // Next can replay that path; this is not the service's persistent listening history.
    public IReadOnlyList<TrackRow> History => _history ??= Array.AsReadOnly(_past.Select(e => e.Track).ToArray());
    public TrackRow? Current => _current?.Track;
    public long? CurrentOccurrenceToken => _current?.Token;
    public int CurrentIndex => _current?.Index ?? -1;
    public long Version { get; private set; }
    internal long ItemsVersion { get; private set; }
    // A queue replacement starts a new source; edits keep the existing source.
    public long ReplacementVersion { get; private set; }
    public bool CanPrevious => Current is not null || _past.Any(IsPlayable);
    public bool CanNext => _future.Any(IsPlayable)
        || (_shuffle ? _playNext.Any(IsPlayable) || _shuffleBag.Any(IsPlayable) || _repeat == RepeatMode.All && _entries.Any(IsPlayable)
            : FindSequential(_current is null ? 0 : CurrentIndex + 1, _repeat == RepeatMode.All) is not null);

    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (_shuffle == value) return;
            _shuffle = value;
            _shuffleBag.Clear();
            _playNext.Clear();
            _shuffleCycle++;
            _cycleVisited.Clear();
            if (_current is not null) _cycleVisited.Add(_current.Token);
            if (value) BuildShuffleBag();
            Touch();
        }
    }

    public RepeatMode Repeat
    {
        get => _repeat;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (_repeat == value) return;
            _repeat = value;
            Touch();
        }
    }

    public void SetItems(IEnumerable<TrackRow> tracks, TrackRow? selected = null)
    {
        var rows = Materialize(tracks);
        var selectedIndex = selected is null ? 0 : Array.FindIndex(rows, row => ReferenceEquals(row, selected));
        if (selected is not null && selectedIndex < 0)
            throw new ArgumentException("Выбранного экземпляра трека нет в новой очереди.", nameof(selected));
        ReplaceItems(rows, selectedIndex);
    }

    internal void SetItemsAt(TrackRow[] rows, int selectedIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(selectedIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(selectedIndex, rows.Length);
        ReplaceItems(rows, selectedIndex);
    }

    private void ReplaceItems(TrackRow[] rows, int selectedIndex)
    {
        _removalUndo = null;
        _entries.Clear();
        _presentTokens.Clear();
        _past.Clear();
        _future.Clear();
        _shuffleBag.Clear();
        _playNext.Clear();
        _cycleVisited.Clear();
        foreach (var row in rows) _entries.Add(NewEntry(row));
        // An unavailable selected row is skipped forward, with one bounded wrap to
        // find the first playable row. All unavailable rows remain visible in Items.
        _current = FindSequential(selectedIndex, wrap: true);
        MarkVisited(_current);
        if (_shuffle) BuildShuffleBag();
        ReplacementVersion++;
        Touch(itemsChanged: true);
    }

    // Restore an exact occurrence without playing, skipping an unavailable current
    // row, or treating equal IDs as the same entry. Navigation history is ephemeral.
    public void RestoreItems(IEnumerable<TrackRow> tracks, int currentIndex, bool shuffle, RepeatMode repeat,
        IReadOnlyList<int>? playNextIndices = null)
    {
        var rows = Materialize(tracks);
        if (currentIndex < -1 || currentIndex >= rows.Length) throw new ArgumentOutOfRangeException(nameof(currentIndex));
        if (!Enum.IsDefined(repeat)) throw new ArgumentOutOfRangeException(nameof(repeat));
        if (playNextIndices is { Count: > 0 } && (!shuffle || playNextIndices.Any(index => index < 0 || index >= rows.Length || index == currentIndex)
            || playNextIndices.Distinct().Count() != playNextIndices.Count))
            throw new ArgumentException("Некорректная очерёдность следующих треков.", nameof(playNextIndices));
        _removalUndo = null;
        _entries.Clear(); _presentTokens.Clear(); _past.Clear(); _future.Clear();
        _shuffleBag.Clear(); _playNext.Clear(); _cycleVisited.Clear();
        foreach (var row in rows) _entries.Add(NewEntry(row));
        _current = currentIndex < 0 ? null : _entries[currentIndex];
        _shuffle = shuffle; _repeat = repeat;
        MarkVisited(_current);
        if (_shuffle)
        {
            if (playNextIndices is not null) _playNext.AddRange(playNextIndices.Select(index => _entries[index]));
            BuildShuffleBag();
        }
        ReplacementVersion++;
        Touch(itemsChanged: true);
    }

    internal int[]? CapturePlayNextIndices()
    {
        if (_playNext.Count == 0) return null;
        return _playNext.Select(entry => entry.Index).ToArray();
    }

    public bool Select(TrackRow track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var index = IndexOfReference(track);
        if (index < 0) throw new ArgumentException("Экземпляра трека нет в очереди.", nameof(track));
        return SelectAt(index);
    }

    public bool SelectAt(int index)
    {
        ValidateIndex(index);
        var entry = _entries[index];
        if (!IsPlayable(entry)) return false;
        if (ReferenceEquals(_current, entry)) return true;
        _future.Clear();
        Transition(entry);
        Touch();
        return true;
    }

    public void Enqueue(TrackRow track, bool playNext = false)
    {
        ArgumentNullException.ThrowIfNull(track);
        var entry = NewEntry(track);
        if (playNext)
        {
            _entries.Insert(_current is null ? 0 : CurrentIndex + 1, entry);
            _future.Clear();
            if (_shuffle) _playNext.Insert(0, entry);
        }
        else
        {
            _entries.Add(entry);
            AddToShuffleBag(entry);
        }
        if (_current is null && IsPlayable(entry))
        {
            _current = entry;
            MarkVisited(entry);
        }
        Touch(itemsChanged: true);
    }

    // Returns Current after removal. Removing a non-current entry does not move it.
    // Removing Current selects the next playable occurrence in the active playback
    // order; if none exists, Current becomes null. The caller updates/stops the player.
    public TrackRow? Remove(TrackRow track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var index = IndexOfReference(track);
        if (index < 0) throw new ArgumentException("Экземпляра трека нет в очереди.", nameof(track));
        return RemoveAt(index);
    }

    public TrackRow? RemoveAt(int index)
    {
        ValidateIndex(index);
        _removalUndo = null;
        var removed = _entries[index];
        var wasCurrent = ReferenceEquals(removed, _current);
        _entries.RemoveAt(index);
        Forget(removed);
        if (wasCurrent)
        {
            _current = null;
            var replacement = PopPlayable(_future)
                ?? (_shuffle ? TakeShuffle(_repeat == RepeatMode.All, avoidFirst: null)
                    : FindSequential(index, _repeat == RepeatMode.All));
            _current = replacement;
            MarkVisited(replacement);
        }
        Touch(itemsChanged: true);
        return Current;
    }

    // to is the final zero-based index after removal/insertion, not an insertion gap.
    // Move never reselects Current, rewrites history, or reseeds a shuffle pass.
    public void Move(int from, int to)
    {
        ValidateIndex(from);
        ValidateIndex(to);
        if (from == to) return;
        var entry = _entries[from];
        _entries.RemoveAt(from);
        _entries.Insert(to, entry);
        Touch(itemsChanged: true);
    }

    // Does not navigate, change Version/history, or deduplicate equal TrackRows.
    // A shuffle repeat boundary reserves the next cycle for the following Next.
    public TrackRow? PeekNext(bool naturalEnd = false, IReadOnlySet<long>? excluded = null) => PeekNextEntry(naturalEnd, excluded)?.Track;
    public long? PeekNextOccurrenceToken(bool naturalEnd = false, IReadOnlySet<long>? excluded = null) => PeekNextEntry(naturalEnd, excluded)?.Token;

    private Entry? PeekNextEntry(bool naturalEnd, IReadOnlySet<long>? excluded)
    {
        bool Eligible(Entry entry) => IsPlayable(entry) && excluded?.Contains(entry.Token) != true;
        if (naturalEnd && _repeat == RepeatMode.One && _current is not null && Eligible(_current)) return _current;
        var future = _future.LastOrDefault(Eligible);
        if (future is not null) return future;
        if (!_shuffle) return FindSequential(_current is null ? 0 : CurrentIndex + 1, _repeat == RepeatMode.All, Eligible);
        var next = _playNext.FirstOrDefault(Eligible) ?? _shuffleBag.FirstOrDefault(Eligible);
        if (next is not null || _repeat != RepeatMode.All) return next;
        return ReservedShuffleCycle(_current).FirstOrDefault(Eligible);
    }

    public TrackRow? Next(bool naturalEnd = false, IReadOnlySet<long>? excluded = null)
    {
        bool Eligible(Entry entry) => IsPlayable(entry) && excluded?.Contains(entry.Token) != true;
        if (naturalEnd && _repeat == RepeatMode.One && _current is not null && Eligible(_current))
            return Current;
        var next = PopPlayable(_future, Eligible, deferred: excluded)
            ?? (_shuffle ? TakeShuffle(_repeat == RepeatMode.All, _current, Eligible)
                : FindSequential(_current is null ? 0 : CurrentIndex + 1, _repeat == RepeatMode.All, Eligible));
        // Off/explicit Next under Repeat.One: preserve the final Current so a wave
        // can append to its tail. null means stop/obtain more, not a fabricated track.
        if (next is null) return null;
        Transition(next);
        Touch();
        return Current;
    }

    private Entry? PeekPreviousEntry() => _past.LastOrDefault(IsPlayable) ?? _current;
    internal TrackRow? PeekPrevious() => PeekPreviousEntry()?.Track;
    internal long? PeekPreviousOccurrenceToken() => PeekPreviousEntry()?.Token;

    public TrackRow? Previous(double positionSeconds = 0)
    {
        if (!double.IsFinite(positionSeconds) || positionSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(positionSeconds));
        if (positionSeconds > 3 && _current is not null) return Current;
        var previousIndex = _past.FindLastIndex(IsPlayable);
        if (previousIndex < 0) return Current; // Restart first; do not consume history on a restart.
        var previous = _past[previousIndex];
        _past.RemoveRange(previousIndex, _past.Count - previousIndex);
        if (_current is not null) _future.Add(_current);
        _current = previous;
        MarkVisited(previous);
        Touch();
        return Current;
    }

    // Intended for wave continuation. Keep at most 20 previous navigation steps and
    // at most 300 queue occurrences. Never silently discard an unplayed/future item
    // or part of an incoming batch: capacity failure leaves the entire model unchanged.
    public void Append(IEnumerable<TrackRow> tracks)
    {
        var rows = Materialize(tracks);
        var keepPast = _past.TakeLast(20).ToArray();
        var protectedTokens = keepPast.Select(e => e.Token).Concat(_future.Select(e => e.Token)).ToHashSet();
        if (_current is not null) protectedTokens.Add(_current.Token);
        if (_shuffle)
            foreach (var entry in _shuffleBag.Concat(_playNext)) protectedTokens.Add(entry.Token);
        else
            foreach (var entry in _entries.Skip(CurrentIndex + 1)) protectedTokens.Add(entry.Token);
        var evict = _past.Take(Math.Max(0, _past.Count - 20)).Select(e => e.Token)
            .Where(token => !protectedTokens.Contains(token)).ToHashSet();
        var survivingCount = _entries.Count(e => !evict.Contains(e.Token));
        if ((long)survivingCount + rows.Length > 300)
            throw new InvalidOperationException("Продолжение не помещается в очередь из 300 элементов без потери ожидающих треков. Новая партия не добавлена.");
        _entries.RemoveAll(e => evict.Contains(e.Token));
        _presentTokens.RemoveWhere(evict.Contains);
        _shuffleBag.RemoveAll(e => evict.Contains(e.Token));
        _playNext.RemoveAll(e => evict.Contains(e.Token));
        _cycleVisited.RemoveWhere(evict.Contains);
        _past.Clear();
        _past.AddRange(keepPast);
        Entry? firstNewPlayable = null;
        foreach (var row in rows)
        {
            var entry = NewEntry(row);
            _entries.Add(entry);
            AddToShuffleBag(entry);
            if (firstNewPlayable is null && IsPlayable(entry)) firstNewPlayable = entry;
        }
        if (_current is null && firstNewPlayable is not null)
        {
            _current = firstNewPlayable;
            MarkVisited(firstNewPlayable);
        }
        Touch(itemsChanged: true);
    }

    private Entry NewEntry(TrackRow track)
    {
        var entry = new Entry(++_nextToken, track);
        _presentTokens.Add(entry.Token);
        return entry;
    }

    private void Transition(Entry next)
    {
        if (_current is not null && !ReferenceEquals(_current, next))
        {
            _past.Add(_current);
            if (_past.Count > NavigationHistoryLimit) _past.RemoveRange(0, _past.Count - NavigationHistoryLimit);
        }
        _current = next;
        MarkVisited(next);
    }

    private void MarkVisited(Entry? entry)
    {
        if (entry is null) return;
        _cycleVisited.Add(entry.Token);
        _shuffleBag.RemoveAll(e => e.Token == entry.Token);
        _playNext.RemoveAll(e => e.Token == entry.Token);
    }

    private Entry? FindSequential(int start, bool wrap, Predicate<Entry>? eligible = null)
    {
        if (_entries.Count == 0) return null;
        for (var step = 0; step < _entries.Count; step++)
        {
            var index = start + step;
            if (index >= _entries.Count)
            {
                if (!wrap) return null;
                index %= _entries.Count;
            }
            var entry = _entries[index];
            if (eligible?.Invoke(entry) ?? IsPlayable(entry)) return entry;
        }
        return null;
    }

    private Entry? TakeShuffle(bool allowNewCycle, Entry? avoidFirst, Predicate<Entry>? eligible = null)
    {
        var next = ShiftPlayable(_playNext, eligible) ?? ShiftPlayable(_shuffleBag, eligible);
        if (next is not null || !allowNewCycle) return next;
        _shuffleCycle++;
        _cycleVisited.Clear();
        _shuffleBag.Clear();
        _shuffleBag.AddRange(ReservedShuffleCycle(avoidFirst));
        // Unavailable rows may become playable later in this cycle.
        var deferredPriorities = _playNext.ToHashSet();
        _shuffleBag.AddRange(_entries.Where(entry => !IsPlayable(entry) && !deferredPriorities.Contains(entry)));
        _reservedShuffleCycle = null;
        return ShiftPlayable(_shuffleBag, eligible);
    }

    private List<Entry> ReservedShuffleCycle(Entry? avoidFirst)
    {
        // TrackRow.CanPlay can change after an offline download without queue
        // navigation. Do not retain a reservation made for different playable rows.
        if (_reservedShuffleCycle is null || !_reservedShuffleCycle.Select(e => e.Token).ToHashSet()
            .SetEquals(_entries.Where(IsPlayable).Select(e => e.Token)))
            _reservedShuffleCycle = NewShuffleCycle(avoidFirst);
        return _reservedShuffleCycle;
    }

    private List<Entry> NewShuffleCycle(Entry? avoidFirst)
    {
        var cycle = _entries.Where(IsPlayable).ToList();
        for (var i = cycle.Count - 1; i > 0; i--)
        {
            var swap = _random.Next(i + 1);
            (cycle[i], cycle[swap]) = (cycle[swap], cycle[i]);
        }
        // At a repeat-all boundary avoid an immediate duplicate when another
        // playable occurrence exists; occurrences of the same TrackRow still differ.
        if (cycle.Count > 1 && ReferenceEquals(cycle[0], avoidFirst))
        {
            var swap = 1 + _random.Next(cycle.Count - 1);
            (cycle[0], cycle[swap]) = (cycle[swap], cycle[0]);
        }
        return cycle;
    }

    private void BuildShuffleBag()
    {
        _shuffleBag.Clear();
        var priority = _playNext.Select(entry => entry.Token).ToHashSet();
        _shuffleBag.AddRange(_entries.Where(e => !_cycleVisited.Contains(e.Token) && !priority.Contains(e.Token)));
        for (var i = _shuffleBag.Count - 1; i > 0; i--)
        {
            var swap = _random.Next(i + 1);
            (_shuffleBag[i], _shuffleBag[swap]) = (_shuffleBag[swap], _shuffleBag[i]);
        }
    }

    private void AddToShuffleBag(Entry entry)
    {
        if (_shuffle) _shuffleBag.Insert(_random.Next(_shuffleBag.Count + 1), entry);
    }

    private Entry? PopPlayable(List<Entry> stack, Predicate<Entry>? eligible = null, IReadOnlySet<long>? deferred = null)
    {
        for (var index = stack.Count - 1; index >= 0; index--)
        {
            var entry = stack[index];
            if (deferred?.Contains(entry.Token) == true) continue;
            stack.RemoveAt(index);
            if (eligible?.Invoke(entry) ?? IsPlayable(entry)) return entry;
        }
        return null;
    }

    private Entry? ShiftPlayable(List<Entry> list, Predicate<Entry>? eligible = null)
    {
        var index = list.FindIndex(eligible ?? IsPlayable);
        if (index < 0) return null;
        var entry = list[index];
        list.RemoveAt(index);
        return entry;
    }

    private bool IsPlayable(Entry entry) => entry.Track.CanPlayInQueue && _presentTokens.Contains(entry.Token);

    private int IndexOfReference(TrackRow track)
    {
        // Reference identity, not RequestId. Duplicate occurrences have separate tokens.
        if (_current is not null && ReferenceEquals(_current.Track, track)) return CurrentIndex;
        return _entries.FindIndex(e => ReferenceEquals(e.Track, track));
    }

    private void Forget(Entry entry)
    {
        _presentTokens.Remove(entry.Token);
        _past.RemoveAll(e => e.Token == entry.Token);
        _future.RemoveAll(e => e.Token == entry.Token);
        _shuffleBag.RemoveAll(e => e.Token == entry.Token);
        _playNext.RemoveAll(e => e.Token == entry.Token);
        _cycleVisited.Remove(entry.Token);
    }

    private static TrackRow[] Materialize(IEnumerable<TrackRow> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var rows = tracks.ToArray();
        if (rows.Any(row => row is null)) throw new ArgumentException("Очередь не может содержать null вместо трека.", nameof(tracks));
        return rows;
    }
    private void ValidateIndex(int index)
    { if (index < 0 || index >= _entries.Count) throw new ArgumentOutOfRangeException(nameof(index)); }
    private void Touch(bool itemsChanged = false)
    {
        _reservedShuffleCycle = null;
        if (itemsChanged)
        {
            var rows = new TrackRow[_entries.Count];
            for (var i = 0; i < rows.Length; i++)
            {
                var entry = _entries[i];
                entry.Index = i;
                rows[i] = entry.Track;
            }
            _items = Array.AsReadOnly(rows);
            ItemsVersion++;
        }
        // Only the history view needs a stable copy of the navigation stack.
        _history = null;
        Version++;
    }
}
