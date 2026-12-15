using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using YMusic.Native;

internal static partial class Program
{
    private static async Task CheckLargeCollection015()
    {
        await Run("Large015: bulk replacement emits one Reset and preserves duplicate references and source ranks", Large015Replacement);
        await Run("CollectionCost: large offline marks share the index and see changes on the next read", LargeOfflineMarkBatch);
        await Run("CollectionCost: restoring a queue resolves saved audio and artwork in one batch", LargeQueueRestore);
        await Run("CollectionCost: repeated snapshots reuse checked artwork but see new covers and positions", CoveredQueueCapture);
        await Run("CollectionCost: snapshots require 64 hex digits for both verified and expected audio digests", QueueCaptureDigests);
        await Run("CollectionCost: offline playlist cards share both indexes and reflect removed tracks", OfflinePlaylistBatch);
        await Run("CollectionCost: long local filenames do not allocate a character table per letter", LongOfflineFileNames);
        await Run("CollectionCost: a Unicode filename can be opened again when a pair crosses the length limit", OfflineNameBoundary);
        await Run("CollectionCost: highlighting changes only the affected rows", LargeHighlightNotifications);
        await Run("CollectionCost: moving within the same sorted queue keeps the view and exact duplicate", LargeQueueCursor);
        await Run("CollectionCost: durations include elapsed hours in the list and player", ElapsedDuration);
        await Run("CollectionCost: long durations fit the track column and playback timeline", LongDurationLayout);
        await Run("Large015: 3920 cached favorites render while index IO is blocked and retain a Settings draft on completion", () => Large015Favorites(3920));
        await Run("Large015: 257-row boundary dispatches both marks and playlist IO while 256 remains synchronous", Large015Boundary);
        await Run("Large015: large sorted and filtered views preserve the active queue and exact duplicate occurrence", Large015SortingAndQueue);
        await Run("CollectionCost: download storage never blocks startup or navigation on index IO", DownloadStorageOnDemand);
        await Run("Large015: superseded and epoch-invalidated workers cannot apply late offline marks or playlist status", Large015ViewRaces);
        await Run("Large015: sign-out and lifetime cancellation reject late workers without account or network access", Large015AccountRaces);
    }

    private static Task Large015Replacement()
    {
        var a = SortTrack("large-a", "A", "", "", 1000); var b = SortTrack("large-b", "B", "", "", 2000);
        var rows = new TrackRows(); using var order = new ListSourceOrder(rows);
        var notifications = new List<NotifyCollectionChangedAction>(); var properties = new List<string?>();
        rows.CollectionChanged += (_, e) => notifications.Add(e.Action);
        ((INotifyPropertyChanged)rows).PropertyChanged += (_, e) => properties.Add(e.PropertyName);
        rows.ReplaceAll([a, b, a]);
        Assert(notifications.SequenceEqual([NotifyCollectionChangedAction.Reset]) && properties.SequenceEqual(["Count", "Item[]"]), "bulk replacement emitted per-row notifications");
        Assert(rows.SequenceEqual([a, b, a]) && ReferenceEquals(rows[0], rows[2]) && order.Rank(b) == 1, "replacement lost occurrences or rebuilt incorrect ranks");
        notifications.Clear(); properties.Clear(); rows.ReplaceAll([a, b, a]); rows.ReplaceAll(rows);
        Assert(notifications.Count == 0 && properties.Count == 0, "unchanged row identities still reset the collection");
        rows.ReplaceAll([b, a, a]);
        Assert(notifications.SequenceEqual([NotifyCollectionChangedAction.Reset]) && order.Rank(b) == 0 && order.Rank(a) == 1, "reordered duplicate references left stale source ranks");
        return Task.CompletedTask;
    }

    private static async Task LargeOfflineMarkBatch()
    {
        using var f = await Large015Fixture.Create("mark-batch", 3920);
        var index = Path.Combine(f.Offline.DirectoryPath, "library.index.json");
        var sample = f.Offline.Read()[0];
        var copies = f.Rows.Select(row => sample with { Id = row.Id, RequestId = row.RequestId }).ToArray();
        File.WriteAllText(index, JsonSerializer.Serialize(copies));
        var indexBytes = new FileInfo(index).Length;
        var saved = f.Offline.Tracks();
        var read = typeof(MainWindow).GetMethod("ReadOfflineMarks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object Read(IReadOnlyList<TrackRow> rows) => read.Invoke(f.Window, [rows, CancellationToken.None, null])!;

        // Warm the metadata cache, then measure the synchronous work of the same reader
        // used for list updates on the dispatcher and larger batches on a worker.
        _ = Read([f.Rows[0], saved[0]]);
        var costs = new List<object>();
        long Measure(IReadOnlyList<TrackRow> rows)
        {
            var start = Stopwatch.GetTimestamp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var marks = Read(rows);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            costs.Add(new { rows = rows.Count, allocated, elapsedMs });
            EpInvoke(f.Window, "ApplyOfflineMarks", marks);
            Assert(rows.All(row => row.IsDownloaded), "a valid copy lost its badge");
            return allocated;
        }
        Measure(f.Rows[..256]);
        var catalogBytes = Measure(f.Rows);
        var savedBytes = Measure(saved);
        File.WriteAllText(Path.Combine(f.Directory, "facts.json"), JsonSerializer.Serialize(new { indexBytes, costs }));
        File.WriteAllText(index, JsonSerializer.Serialize(copies.Skip(1)));
        EpInvoke(f.Window, "ApplyOfflineMarks", Read([f.Rows[0], saved[0], f.Rows[1], saved[1]]));
        Assert(!f.Rows[0].IsDownloaded && !saved[0].IsDownloaded && f.Rows[1].IsDownloaded && saved[1].IsDownloaded,
            "a batch reused the obsolete catalog or exact-copy index");
        File.WriteAllBytes(Path.Combine(f.Offline.DirectoryPath, sample.FileName), new byte[1]);
        EpInvoke(f.Window, "ApplyOfflineMarks", Read([f.Rows[1], saved[1]]));
        Assert(!f.Rows[1].IsDownloaded && !saved[1].IsDownloaded && f.Requests == 0, "a truncated copy was marked playable");
        // Leave room for all per-row objects, but never allocate a complete index per row.
        Assert(catalogBytes < 32 * indexBytes && savedBytes < 32 * indexBytes,
            $"batch allocation grew with rows times index size ({catalogBytes}, {savedBytes} for {indexBytes} bytes)");
    }

    private static async Task OfflinePlaylistBatch()
    {
        using var f = await Large015Fixture.Create("playlist-batch", 3920);
        var music = f.Offline.DirectoryPath;
        var index = Path.Combine(music, "library.index.json");
        var playlists = Path.Combine(music, "playlists.index.json");
        // Fix the fractional timestamp width to keep serialized sizes comparable across runs.
        var stamp = DateTimeOffset.UnixEpoch.AddTicks(1234567);
        var sample = f.Offline.Read().First() with { SavedUtc = stamp };
        var copies = f.Rows.Select(row => sample with { Id = row.Id, RequestId = row.RequestId }).ToArray();
        File.WriteAllText(index, JsonSerializer.Serialize(copies));
        var all = f.Offline.GetPlaylists().Single() with { UpdatedUtc = stamp };
        var parts = all.Tracks.Chunk(98).Select((tracks, i) => all with { Kind = $"part-{i}", Tracks = tracks });
        var cards = parts.Prepend(all).ToArray();
        File.WriteAllText(playlists, JsonSerializer.Serialize(new OfflinePlaylistIndex(1, cards),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
        var bytes = new FileInfo(index).Length + new FileInfo(playlists).Length;
        var read = typeof(MainWindow).GetMethod("ReadOfflinePlaylists", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CatalogItem[] Read() => (CatalogItem[])read.Invoke(f.Window, [CancellationToken.None, null])!;
        var detail = typeof(MainWindow).GetMethod("ReadOfflinePlaylist", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object Open() => detail.Invoke(f.Window, [all.Owner, all.Kind, "Fallback", CancellationToken.None, null])!;
        _ = f.Offline.Read(); _ = f.Offline.GetPlaylists();
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var catalog = Read();
        var cardBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var cardMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Assert(catalog.Length == 41 && catalog.Select(item => item.PlaylistKind).SequenceEqual(cards.Select(card => card.Kind))
            && catalog.All(item => item.Subtitle.Contains('✓')), "playlist order or complete state changed");
        start = Stopwatch.GetTimestamp();
        before = GC.GetAllocatedBytesForCurrentThread();
        var view = Open();
        var detailBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var detailMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        File.WriteAllText(Path.Combine(f.Directory, "facts.json"),
            JsonSerializer.Serialize(new { bytes, cardBytes, cardMs, detailBytes, detailMs }));
        void CheckDetail(object value, int expected)
        {
            var type = value.GetType();
            var rows = (IReadOnlyList<TrackRow>)type.GetProperty("Rows")!.GetValue(value)!;
            var status = (OfflinePlaylistStatus)type.GetProperty("Status")!.GetValue(value)!;
            Assert(rows.Count == 3920 && rows.Count(row => row.IsDownloaded) == expected && status.Downloaded == expected
                && status.Total == rows.Count && status.Complete == (expected == rows.Count), "playlist rows and status diverged");
        }
        CheckDetail(view, 3920);
        File.WriteAllText(index, JsonSerializer.Serialize(copies.Skip(1)));
        var changed = Read();
        Assert(changed.Take(2).All(item => !item.Subtitle.Contains('✓')) && changed.Skip(2).All(item => item.Subtitle.Contains('✓')),
            "removed audio did not affect exactly the two referencing playlists");
        CheckDetail(Open(), 3919);
        Assert(f.Requests == 0 && cardBytes < bytes * 12, $"the card list read both indexes repeatedly ({cardBytes} for {bytes})");
        Assert(detailBytes < bytes * 4, $"opening a single playlist repeated the index scans ({detailBytes} for {bytes})");
    }

    private static Task LongOfflineFileNames()
    {
        using var library = new OfflineLibrary(Path.Combine(_directory, "long-names"));
        var name = new string('я', 90) + " 🎵.flac";
        var path = library.ResolvePath(name);
        Assert(Path.GetFileName(path) == name, "a valid file name changed");
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) _ = library.ResolvePath(name);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        File.WriteAllText(Path.Combine(_directory, "filename-cost.json"), JsonSerializer.Serialize(new { allocated, elapsedMs }));
        Assert(allocated < 4_000_000, $"repeated character tables allocated {allocated} bytes for 1000 names");
        foreach (var invalid in new[] { "bad?.mp3", "bad\u0085.mp3", "bad*.mp3", "bad.mp3 " })
        {
            try { library.ResolvePath(invalid); throw new InvalidOperationException("invalid filename was accepted"); }
            catch (MusicException) { }
        }
        return Task.CompletedTask;
    }

    private static async Task OfflineNameBoundary()
    {
        var root = Path.Combine(_directory, "unicode-name");
        var music = Path.Combine(root, "music");
        foreach (var prefixLength in new[] { 88, 89 })
        {
            var media = SecurityOfflineSaveMedia();
            var id = prefixLength.ToString();
            var track = new TrackRow { Id = id, RequestId = id, Artist = "A", Available = true,
                Title = new string('я', prefixLength - "A — ".Length) + "🎵 tail" };
            OfflineItem saved;
            using (var library = new OfflineLibrary(music, new AudioBuffer(Path.Combine(root, "buffer"), media)))
                saved = await library.SaveAsync(track, SecurityOfflineSaveAudio(), default);

            using var reopened = new OfflineLibrary(music, new AudioBuffer(Path.Combine(root, "reopen"),
                new FakeHandler((_, _) => throw new InvalidOperationException("Unexpected request after reopening"))));
            var expected = "A — " + new string('я', prefixLength - "A — ".Length) + (prefixLength == 88 ? "🎵" : "");
            Assert(reopened.Find(track)?.FileName == saved.FileName && saved.FileName.StartsWith(expected + " [", StringComparison.Ordinal)
                && saved.Title == track.Title && File.Exists(reopened.ResolvePath(saved.FileName)), "invalid file name or lost local copy after restart");
        }
    }

    private static Task CoveredQueueCapture()
    {
        var rows = Enumerable.Range(0, 3920).Select(i => new TrackRow
        {
            Id = $"item-{i}", RequestId = $"item-{i}:42", AlbumId = "42", Available = true,
            Title = $"Track {i}", Artist = "Artist", Artists = [new("artist-1", "Artist")], Album = "Album",
            CoverUri = i switch { 0 => null, 1 => "https://example.invalid/cover/%%", _ => $"avatars.yandex.net/fixture/{i}/%%" }
        }).ToArray();
        var queue = new PlaybackQueue();
        queue.SetItems(rows); queue.SelectAt(123);
        var initial = PlaybackStateStore.Capture("12345", queue, 0);
        Assert(initial.Tracks[0].CoverUri is null && initial.Tracks[1].CoverUri is null
            && initial.Tracks[2].CoverUri == "https://avatars.yandex.net/fixture/2/%%", "incorrect initial cover metadata");
        Assert(rows[0].SetMissingArtwork("avatars.yandex.net/fixture/new/%%"), "could not fill a missing cover");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var current = PlaybackStateStore.Capture("12345", queue, 10);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert(current.Tracks[0].CoverUri == "https://avatars.yandex.net/fixture/new/%%" && initial.Tracks[0].CoverUri is null
            && current.Tracks[1].CoverUri is null && current.Tracks[^1].CoverUri == "https://avatars.yandex.net/fixture/3919/%%"
            && current.PositionSeconds == 10 && current.CurrentIndex == 123, "a checkpoint lost a new cover or reused a stale snapshot");
        Assert(PlaybackStateStore.ValidRequestId("item-1:42", "item-1")
            && !PlaybackStateStore.ValidRequestId("item-10:42", "item-1") && !PlaybackStateStore.ValidRequestId("item-1:", "item-1")
            && !PlaybackStateStore.ValidRequestId("item-1:4:2", "item-1") && !PlaybackStateStore.ValidRequestId("item-1:" + new string('a', 513), "item-1"),
            "album id validation changed");
        File.WriteAllText(Path.Combine(_directory, "covered-queue-cost.json"), JsonSerializer.Serialize(new { rows = rows.Length, allocated }));
        Assert(allocated < 4_000_000, $"repeated metadata processing allocated {allocated} bytes");
        return Task.CompletedTask;
    }

    private static Task QueueCaptureDigests()
    {
        var queue = new PlaybackQueue();
        foreach (var opened in new[] { true, false })
        {
            PlaybackTrackState Capture(string digest)
            {
                queue.SetItems([new TrackRow
                {
                    Id = "one", RequestId = "one:42", IsOfflineLibraryRow = true, LocalSourceRequestId = "one:42",
                    LocalSourceBitrate = 320, LocalSourceCodec = "mp3", LocalSourceSha256 = opened ? digest : null,
                    RestoredLocalSha256 = opened ? null : digest
                }]);
                return PlaybackStateStore.Capture("12345", queue, 0).Tracks.Single();
            }
            var valid = string.Concat(Enumerable.Repeat("0123456789AbCdEf", 4));
            var item = Capture(valid);
            Assert((opened ? item.LocalSourceSha256 : item.ExpectedLocalSourceSha256) == valid, "a valid digest changed");
            foreach (var bad in new[] { valid[1..], valid + "1", "g" + valid[1..], valid[..63] + " ", valid[..63] + "１" })
            {
                try { Capture(bad); throw new InvalidOperationException("invalid saved digest accepted"); }
                catch (JsonException) { }
            }
        }
        return Task.CompletedTask;
    }

    private static async Task LargeQueueRestore()
    {
        using var f = await Large015Fixture.Create("restore-batch", 3920);
        var index = Path.Combine(f.Offline.DirectoryPath, "library.index.json");
        var sample = f.Offline.Read()[0];
        var copies = f.Rows.Select(row => sample with { Id = row.Id, RequestId = row.Id + ":9", AlbumId = "9" }).ToArray();
        File.WriteAllText(index, JsonSerializer.Serialize(copies));
        var indexBytes = new FileInfo(index).Length;
        var queue = new PlaybackQueue();
        queue.SetItems(f.Offline.Tracks());
        queue.SelectAt(123);
        var state = PlaybackStateStore.Capture("12345", queue, 17);
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var restored = PlaybackStateStore.RestoreQueue(state, f.Offline);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        File.WriteAllText(Path.Combine(f.Directory, "facts.json"), JsonSerializer.Serialize(new
            { rows = restored.Tracks.Count, indexBytes, allocated, elapsedMs }));
        Assert(restored.Tracks.Count == copies.Length && restored.Tracks.All(row => row.IsDownloaded && row.IsOfflineLibraryRow)
            && restored.CurrentIndex == 123 && restored.PositionSeconds == 17 && f.Requests == 0, "restored queue changed");
        File.WriteAllText(index, "[]");
        Assert(PlaybackStateStore.RestoreQueue(state, f.Offline, localOnly: true).Tracks.Count == 0,
            "a later restore trusted the previous batch");
        Assert(allocated < 32 * indexBytes, $"restoring the queue reallocated the audio index ({allocated} for {indexBytes} bytes)");
    }

    private static async Task LargeQueueCursor()
    {
        using var f = await Large015Fixture.Create("cursor", 3920);
        var queue = SaField<PlaybackQueue>(f.Window, "_playbackQueue");
        var rows = f.Rows.ToArray();
        rows[^1] = rows[17];
        queue.SetItems(rows);
        SaInvoke(f.Window, "ShowQueue");
        await Large015Complete(Large015Pending(f.Window));
        SortChoose(f.Window, ListSortField.Title);
        var resets = 0;
        SaField<ICollectionView>(f.Window, "_view").CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resets++;
        };
        foreach (var index in new[] { 17, rows.Length - 1, 10 })
        {
            queue.SelectAt(index);
            SaInvoke(f.Window, "RefreshPlaybackView");
            Assert((int)SaInvokeResult(f.Window, "SelectedQueueIndex")! == index, "selected another sorted occurrence");
        }
        await Large015Complete(Large015Pending(f.Window));
        Assert(resets == 0 && f.Requests == 0, $"moving the playback cursor reset the list {resets} times");
        queue.Enqueue(SortTrack("appended", "Appended", "", "", 1000));
        SaInvoke(f.Window, "RefreshPlaybackView");
        await Large015Complete(Large015Pending(f.Window));
        Assert(f.List.Items.Count == rows.Length + 1 && (int)SaInvokeResult(f.Window, "SelectedQueueIndex")! == 10,
            "the cursor shortcut hid an appended row or changed the selection");
    }

    private static async Task LargeHighlightNotifications()
    {
        using var f = await Large015Fixture.Create("highlight", 3920);
        SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs());
        await Large015Complete(Large015Pending(f.Window));
        var changes = 0;
        foreach (var row in f.Rows)
            row.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(TrackRow.IsPlaying)) changes++; };
        void Highlight(TrackRow? row) => EpInvoke(f.Window, "HighlightTrack", row);
        Highlight(f.Rows[0]);
        Highlight(f.Rows[0]);
        Highlight(f.Rows[^1]);
        Assert(!f.Rows[0].IsPlaying && f.Rows[^1].IsPlaying, "the active highlight did not move");
        Highlight(null);
        var initialChanges = changes;
        changes = 0;
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) Highlight(f.Rows[i]);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        File.WriteAllText(Path.Combine(f.Directory, "facts.json"), JsonSerializer.Serialize(new
            { rows = f.Rows.Length, initialChanges, changes, allocated, elapsedMs }));
        Assert(initialChanges == 4 && changes == 199 && f.Rows.Single(row => row.IsPlaying) == f.Rows[99],
            $"redundant playback notifications ({initialChanges} on start/repeat/change/stop, {changes} on 100 highlights)");
    }

    private static Task ElapsedDuration()
    {
        var format = typeof(MainWindow).GetMethod("FormatTime", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var (ms, expected) in new[] { (999L, "0:00"), (3599999, "59:59"), (3600000, "1:00:00"),
            (3907000, "1:05:07"), (90061000, "25:01:01") })
        {
            var row = new TrackRow { DurationMs = ms };
            Assert(row.Duration == expected && (string)format.Invoke(null, [TimeSpan.FromMilliseconds(ms)])! == expected,
                $"duration {ms} displayed as {row.Duration} in list or differently in player");
        }
        Assert(new TrackRow().Duration == "—", "unknown duration became a known zero");
        return Task.CompletedTask;
    }

    private static async Task LongDurationLayout()
    {
        using var f = await Large015Fixture.Create("time-layout", 2);
        var row = SortTrack("long", "Long", "", "", PlaybackStateStore.MaximumDurationMs);
        SaInvoke(f.Window, "ShowRows", (object)new[] { row });
        var position = Control<TextBlock>(f.Window, "PositionText");
        var duration = Control<TextBlock>(f.Window, "DurationText");
        foreach (var width in new[] { 1050, 1280 })
        {
            f.Window.Width = width;
            f.Window.UpdateLayout();
            position.Text = duration.Text = row.Duration;
            f.Window.UpdateLayout();
            var item = (ListViewItem)f.List.ItemContainerGenerator.ContainerFromIndex(0);
            var label = SaVisuals<TextBlock>(item).Single(t => t.Text == row.Duration);
            foreach (var text in new[] { label, position, duration })
            {
                var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(text);
                var available = Math.Min(text.ActualWidth, slot.Width - text.Margin.Left - text.Margin.Right);
                var required = Ui015NaturalWidth(text);
                Assert(text.Text == row.Duration && available + 1 >= required,
                    $"clipped {row.Duration} at width {width} ({text.Name}, {available} of {required})");
            }
        }
    }

    private static async Task Large015Favorites(int count)
    {
        using var f = await Large015Fixture.Create("favorites-" + count, count);
        var source = SaField<TrackRows>(f.Window, "_tracks"); var notifications = new List<NotifyCollectionChangedAction>();
        source.CollectionChanged += (_, e) => notifications.Add(e.Action);
        var ui = Environment.CurrentManagedThreadId; var wrongThread = false;
        foreach (var row in f.Rows) row.PropertyChanged += (_, _) => wrongThread |= Environment.CurrentManagedThreadId != ui;
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        var clock = Stopwatch.StartNew(); SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs()); clock.Stop();
        Assert(hold.IsHeld && !hold.TimedOut, "opening cached favorites waited for index IO on the dispatcher");
        Assert(source.Count == count && f.List.Items.Count == count && notifications.SequenceEqual([NotifyCollectionChangedAction.Reset]), "large favorites did not publish all rows with one Reset");
        var pending = Large015Pending(f.Window);
        Assert(pending.Length == 2 && pending.All(task => !task.IsCompleted) && !f.Rows[0].IsDownloaded,
            "marks or playlist status performed inline IO, or the blocked fixture was not exercised");
        var firstStatusTask = SaField<Task?>(f.Window, "_playlistStatusTask");
        SaInvoke(f.Window, "UpdatePlaylistDownloadedStatus");
        Assert(ReferenceEquals(firstStatusTask, SaField<Task?>(f.Window, "_playlistStatusTask")), "an unchanged pending status spawned another full scan");
        f.Window.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.Render);
        Assert(f.List.ItemContainerGenerator.ContainerFromIndex(0) is ListViewItem && hold.IsHeld && !hold.TimedOut,
            "first visible rows could not render while offline IO was blocked");
        var sentinel = false;
        await f.Window.Dispatcher.InvokeAsync(() => sentinel = true, DispatcherPriority.Background).Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(sentinel && hold.IsHeld && !hold.TimedOut, "dispatcher could not service unrelated work during offline IO");
        // Opening the draft is independent of delayed offline completion.
        f.OpenSettingsDraft(); var preferencesBefore = File.ReadAllBytes(f.Preferences.FilePath);
        hold.Release(); await Large015Complete(pending); f.Window.UpdateLayout();
        Assert(!wrongThread && f.Rows.Take(2).All(row => row.IsDownloaded) && f.Rows.Skip(2).All(row => !row.IsDownloaded), "completed marks were stale or changed properties outside the dispatcher");
        Assert(Control<TextBlock>(f.Window, "PlaylistDownloadText").Text == $"Скачано 2 из {count}"
            && Control<Button>(f.Window, "DownloadPlaylistButton").Content!.ToString() == $"↓ Докачать · 2/{count}", "completed playlist status did not match actual managed files");
        Assert(Control<Grid>(f.Window, "SettingsPanel").IsVisible && Control<Slider>(f.Window, "CrossfadeSetting").Value == 7.5
            && (int)Control<ComboBox>(f.Window, "SettingsDownloads").SelectedItem == 7
            && preferencesBefore.SequenceEqual(File.ReadAllBytes(f.Preferences.FilePath)), "offline completion closed, reset or saved the Settings draft");
        using (var warmHold = await Large015IndexHold.Acquire(f.Offline))
        {
            SaInvoke(f.Window, "UpdatePlaylistDownloadedStatus");
            Assert(warmHold.IsHeld && !warmHold.TimedOut && ReferenceEquals(firstStatusTask, SaField<Task?>(f.Window, "_playlistStatusTask")), "cached playlist status repeated IO for an unchanged view");
        }
        SaClick(Control<Button>(f.Window, "SettingsBackButton"));
        notifications.Clear(); SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs());
        Assert(notifications.Count == 0, "opening identical cached rows caused a redundant source Reset");
        await Large015Complete(Large015Pending(f.Window));
        Assert(f.Requests == 0, "cached collection test accessed account, audio or network data");
        File.WriteAllText(Path.Combine(f.Directory, "facts.json"), JsonSerializer.Serialize(new
        {
            count, sourceNotifications = 1, repeatedSourceNotifications = notifications.Count, handlerMs = clock.Elapsed.TotalMilliseconds,
            renderedWhileIndexHeld = true, dispatcherSentinelWhileIndexHeld = true, downloaded = f.Rows.Count(row => row.IsDownloaded),
            offlinePropertyChangesOnDispatcher = !wrongThread, settingsDraftPreserved = true, requests = f.Requests
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task Large015Boundary()
    {
        await Large015Favorites(257);
        using var f = await Large015Fixture.Create("small-256", 256);
        SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs());
        Assert(f.Rows.Take(2).All(row => row.IsDownloaded) && SaField<Task?>(f.Window, "_offlineMarksTask") is null
            && SaField<Task?>(f.Window, "_playlistStatusTask") is null
            && Control<TextBlock>(f.Window, "PlaylistDownloadText").Text == "Скачано 2 из 256", "small-list immediate mark/status semantics changed");
        Assert(f.Requests == 0, "small-list check accessed network");
    }

    private static async Task DownloadStorageOnDemand()
    {
        using var f = await Large015Fixture.Create("storage", 2);
        var cache = typeof(OfflineLibrary).GetField("_libraryCache", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var readAtStartup = cache.GetValue(f.Offline) is not null;
        var button = SaField<Button>(f.Window, "_downloadStorageButton");
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        SaInvoke(f.Window, "DownloadCenter_Click", f.Window, new RoutedEventArgs());
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert(hold.IsHeld && !hold.TimedOut && !readAtStartup,
            $"storage inspected the index on startup ({readAtStartup}) or blocked the dispatcher ({hold.TimedOut})");
        hold.Release();
        await Large015Until(() => button.Content.ToString()!.Contains(DownloadEntry.FormatBytes(128)));
        File.WriteAllText(Path.Combine(f.Offline.DirectoryPath, "library.index.json"), "[]");
        SaClick(button);
        await Large015Until(() => button.Content.ToString()!.Contains(DownloadEntry.FormatBytes(0)));
        Assert(f.Requests == 0, "refreshing local sizes used the network");
    }

    private static async Task Large015SortingAndQueue()
    {
        using var f = await Large015Fixture.Create("sorting-queue", 3920); var w = f.Window;
        SaInvoke(w, "Favorites_Click", w, new RoutedEventArgs()); await Large015Complete(Large015Pending(w));
        SortChoose(w, ListSortField.Duration);
        Assert(f.List.Items.Cast<TrackRow>().SequenceEqual(f.Rows.OrderBy(row => row.DurationMs)), "bulk Reset broke numeric sorting");
        Control<TextBox>(w, "FilterBox").Text = "фильтр-метка";
        var expected = f.Rows.Where(row => row.Matches("фильтр-метка")).OrderBy(row => row.DurationMs).ToArray();
        await Large015Until(() => f.List.Items.Count == expected.Length);
        Assert(f.List.Items.Cast<TrackRow>().SequenceEqual(expected), "filter and active sort disagree after bulk replacement");
        Control<TextBox>(w, "FilterBox").Clear(); await Large015Until(() => f.List.Items.Count == f.Rows.Length);
        var duplicate = f.Rows[17]; var queueRows = f.Rows.ToArray(); queueRows[^1] = duplicate;
        var queue = SaField<PlaybackQueue>(w, "_playbackQueue"); queue.SetItems(queueRows); queue.SelectAt(queueRows.Length - 1);
        Large015Set(w, "_current", duplicate); var version = queue.Version; var token = queue.CurrentOccurrenceToken;
        SaInvoke(w, "ShowQueue"); await Large015Complete(Large015Pending(w));
        Assert(f.List.Items.Count == queueRows.Length && f.List.SelectedIndex == queueRows.Length - 1, "large queue lost its second duplicate occurrence");
        SortChoose(w, ListSortField.Title);
        Assert((int)SaInvokeResult(w, "SelectedQueueIndex")! == queueRows.Length - 1 && queue.Version == version
            && queue.CurrentOccurrenceToken == token && queue.Items.SequenceEqual(queueRows), "view sort changed current queue occurrence or scheduling order");
        SaInvoke(w, "Favorites_Click", w, new RoutedEventArgs()); await Large015Complete(Large015Pending(w));
        Assert(queue.Version == version && queue.CurrentOccurrenceToken == token && queue.Items.SequenceEqual(queueRows)
            && ReferenceEquals(SaField<TrackRow?>(w, "_current"), duplicate) && !f.Player.HasSource && f.Requests == 0,
            "large collection navigation changed playback/current queue or attempted playback");
    }

    private static async Task Large015ViewRaces()
    {
        foreach (var mode in new[] { "supersede", "epoch" })
        {
            using var f = await Large015Fixture.Create("race-" + mode, 257);
            f.Rows[0].DownloadedPath = "fixture-current-" + mode;
            using var hold = await Large015IndexHold.Acquire(f.Offline);
            SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs()); var old = Large015Pending(f.Window);
            Assert(hold.IsHeld && old.Length == 2 && old.All(task => !task.IsCompleted), "late-worker race was not established");
            if (mode == "supersede")
            {
                var replacement = f.Rows.Select((row, index) => SortTrack("replacement-" + index, row.Title, "", "", 1000)).ToArray();
                SaInvoke(f.Window, "ShowRows", (object)replacement);
                var next = Large015Pending(f.Window); hold.Release(); await Large015Complete(old.Concat(next));
                Assert(f.List.Items.Cast<TrackRow>().SequenceEqual(replacement) && replacement.All(row => !row.IsDownloaded), "superseded marks changed the new view");
            }
            else
            {
                SaInvoke(f.Window, "InvalidateOfflineViewState");
                Control<TextBlock>(f.Window, "PlaylistDownloadText").Text = "fixture-current-epoch";
                hold.Release(); await Large015Complete(old);
                Assert(SaField<object?>(f.Window, "_playlistStatusCache") is null
                    && Control<TextBlock>(f.Window, "PlaylistDownloadText").Text == "fixture-current-epoch", "old epoch repopulated cached status or its UI");
            }
            Assert(f.Rows[0].DownloadedPath == "fixture-current-" + mode && !hold.TimedOut && f.Requests == 0, "canceled marks mutated the old row or fixture escaped its paths");
        }
    }

    private static async Task Large015AccountRaces()
    {
        foreach (var mode in new[] { "signout", "lifetime" })
        {
            using var f = await Large015Fixture.Create("race-" + mode, 257);
            f.Rows[0].DownloadedPath = "fixture-current-" + mode;
            using var hold = await Large015IndexHold.Acquire(f.Offline);
            SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs()); var old = Large015Pending(f.Window);
            Assert(hold.IsHeld && old.Length == 2 && old.All(task => !task.IsCompleted), "account/lifetime race was not established");
            // Release IO and cancel in this same dispatcher turn, before an
            // awaited worker continuation can apply its former view/account.
            hold.Release();
            if (mode == "signout") f.Window.SignOut(); else f.Window.Close();
            await Large015Complete(old);
            Assert(f.Rows[0].DownloadedPath == "fixture-current-" + mode && !hold.TimedOut && f.Requests == 0, "late account/lifetime worker applied stale marks");
            if (mode == "signout")
                Assert(f.List.Items.Count == 0 && SaField<Session?>(f.Window, "_session") is null
                    && SaField<object?>(f.Window, "_playlistStatusCache") is null, "late status restored signed-out collection state");
        }
    }

    private static Task[] Large015Pending(MainWindow w) => new[] { SaField<Task?>(w, "_offlineMarksTask"), SaField<Task?>(w, "_playlistStatusTask") }.OfType<Task>().Distinct().ToArray();
    private static async Task Large015Complete(IEnumerable<Task> tasks) => await Task.WhenAll(tasks.Distinct()).WaitAsync(TimeSpan.FromSeconds(10));
    private static async Task Large015Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(4)) throw new InvalidOperationException("Expected collection state did not arrive.");
            await Task.Delay(10);
        }
    }
    private static void Large015Set(MainWindow w, string field, object? value) => typeof(MainWindow).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(w, value);

    // The independent release watchdog makes a dispatcher regression fail
    // without leaving the test runner blocked on its injected cache lock.
    private sealed class Large015IndexHold : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _holder;
        private int _held, _timedOut;
        internal bool IsHeld => Volatile.Read(ref _held) == 1;
        internal bool TimedOut => Volatile.Read(ref _timedOut) == 1;
        private Large015IndexHold(OfflineLibrary offline)
        {
            var cacheLock = typeof(OfflineLibrary).GetField("_cacheLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(offline)!;
            _holder = Task.Run(() =>
            {
                lock (cacheLock)
                {
                    Volatile.Write(ref _held, 1); _entered.TrySetResult();
                    if (!_release.Wait(TimeSpan.FromSeconds(8))) Volatile.Write(ref _timedOut, 1);
                    Volatile.Write(ref _held, 0);
                }
            });
        }
        internal static async Task<Large015IndexHold> Acquire(OfflineLibrary offline)
        {
            var hold = new Large015IndexHold(offline);
            try { await hold._entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); return hold; }
            catch { hold.Release(); throw; }
        }
        internal void Release() => _release.Set();
        public void Dispose() { Release(); _holder.GetAwaiter().GetResult(); _release.Dispose(); }
    }

    private sealed class Large015Fixture : IDisposable
    {
        internal string Directory { get; }
        internal MainWindow Window { get; }
        internal OfflineLibrary Offline { get; }
        internal NativePlayer Player { get; }
        internal PreferencesStore Preferences { get; }
        internal TrackRow[] Rows { get; }
        internal ListView List => Control<ListView>(Window, "TracksList");
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);
        private Large015Fixture(string name, int count)
        {
            Directory = Path.Combine(_directory, "large015-" + name); System.IO.Directory.CreateDirectory(Directory);
            Rows = Enumerable.Range(0, count).Select(index => SortTrack("large-" + index,
                (index % 197 == 0 ? "фильтр-метка " : "Композиция ") + (count - index).ToString("D5"), "Исполнитель", "Альбом", (count - index) * 1000L)).ToArray();
            FakeHandler NoNetwork() => new((_, _) => { Interlocked.Increment(ref _requests); throw new InvalidOperationException("Large collection fixture attempted network access."); });
            var music = Path.Combine(Directory, "music"); System.IO.Directory.CreateDirectory(music);
            var bytes = new byte[64]; var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var items = Rows.Take(2).Select(row => new OfflineItem(row.Id, row.RequestId, row.Title, row.Artist, row.Album, row.DurationMs,
                row.Id + ".mp3", "mp3", 320, bytes.Length, hash, DateTimeOffset.UtcNow)).ToArray();
            foreach (var item in items) File.WriteAllBytes(Path.Combine(music, item.FileName), bytes);
            File.WriteAllText(Path.Combine(music, "library.index.json"), JsonSerializer.Serialize(items));
            Offline = new OfflineLibrary(music, new AudioBuffer(Path.Combine(Directory, "downloads"), NoNetwork()));
            Player = new NativePlayer(new AudioBuffer(Path.Combine(Directory, "audio"), NoNetwork()));
            Preferences = new PreferencesStore(Path.Combine(Directory, "preferences")); Preferences.Save(new PlayerPreferences { Volume = 0 });
            Window = new MainWindow(api: new MusicApi(NoNetwork()), store: new SessionStore(Path.Combine(Directory, "session")), restore: false,
                diagnosticsDirectory: Directory, offline: Offline, player: Player, preferences: Preferences)
            { Left = -16000, Top = 0, Width = 1280, Height = 860, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
            Window.Show(); Large015Set(Window, "_session", FakeSession); Large015Set(Window, "_favoritesSnapshotReady", true);
            Control<FrameworkElement>(Window, "LoginPanel").Visibility = Visibility.Collapsed;
            SaField<List<TrackRow>>(Window, "_favoritesCache").AddRange(Rows);
            Control<ContentControl>(Window, "SettingsUpdates").Content = new Border();
        }
        internal static async Task<Large015Fixture> Create(string name, int count)
        {
            var f = new Large015Fixture(name, count);
            try
            {
                await f.Offline.RememberPlaylistAsync(new PlaylistDetails("local:favorites", "liked", "Мне нравится", "", 0, f.Rows), AudioQuality.Excellent, default);
                return f;
            }
            catch { f.Dispose(); throw; }
        }
        internal void OpenSettingsDraft()
        {
            SaClick(Control<Button>(Window, "SettingsButton"));
            Control<Slider>(Window, "CrossfadeSetting").Value = 7.5;
            Control<ComboBox>(Window, "SettingsDownloads").SelectedItem = 7;
            Window.UpdateLayout();
        }
        public void Dispose() { Window.Close(); Player.Dispose(); }
    }
}
