using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using YMusic.Native;

internal static partial class Program
{
    private static async Task CheckPerformanceRegressions()
    {
        foreach (var mode in new[] { "apply", "logout", "same account", "other account" })
            await Run("Performance: delayed avatar and " + mode, () => PerfAvatar(mode));
        await Run("Performance: bulk selection keeps visible editions, sort, scroll and extended controls", PerfSelection);
        await Run("Performance: row selection promotes exact local and online slots with manual history", PerfPreparedSelection);
        await Run("Performance: another duplicate and stale preparation require a fresh open", PerfPreparedFallback);
        await Run("Performance: expanded shuffle selects the prepared occurrence after a seek", PerfExpandedSelection);
        await Run("Performance: pending output routing and logout cannot promote the old decoder", PerfPendingOutput);
        await Run("Performance: removal handles a late decoder release but preserves a persistently locked file", PerfDelayedDecoderRelease);
        await Run("Performance: skipping stale marks preserves occurrences and rereads the index on the next command", PerfQueueLookup);
        foreach (var mode in new[] { "options", "replacement", "logout", "close", "invalid" })
            await Run("Performance: background restore with " + mode, () => PerfRestore(mode));
        await Run("Performance: parallel lookup preserves mixed local copies, duplicate positions and shuffle priorities", PerfParallelRestore);
        foreach (var mode in new[] { "latest", "logout", "exit", "failed write" })
            await Run("Performance: blocked writer keeps " + mode + " semantics", () => PerfWrite(mode));
        await Run("Performance: encoded queue is byte-identical across seeks and invalidates changed metadata", PerfEncodedTracks);
        await Run("Performance: failed validation, account boundaries and logout cannot leak encoded tracks", PerfEncodedOwnership);
        await Run("Performance: favorite cache skips identical bytes and repairs lost or damaged snapshots", PerfCache);
        await Run("Performance: newest cache request supersedes queued metadata even when already on disk", PerfCacheOrder);
        foreach (var mode in new[] { "edited", "missing", "locked", "explicit", "checkpoint", "new like",
            "held check", "logout during check", "disable during check" })
            await Run("Performance: completed favorites recheck on " + mode, () => PerfAutomaticFiles(mode));
    }

    private static async Task PerfAvatar(string mode)
    {
        const string uid = "12345";
        var directory = PaDirectory("perf-avatar-" + mode);
        var row = FcRow(1);
        await new FavoritesCacheStore(directory).SaveInBackgroundAsync(FavoritesCacheStore.Capture(uid, [row], DateTimeOffset.UtcNow));
        new PlaybackStateStore(directory).Save(PlaybackStateStore.Capture(uid, PaQueue([PaRow("101", PaCover)], 0), 8));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profiles = 0;
        var laterUid = mode == "same account" ? uid : "67890";
        using var f = new PaFixture(directory, "window", async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/account/status":
                    if (Interlocked.Increment(ref profiles) == 1) return Json(Profile);
                    return Json(JsonSerializer.Serialize(new { result = new { account = new { uid = laterUid, displayName = "New", avatarId = "77/new" } } }));
                case "/account/about":
                    entered.TrySetResult();
                    try
                    {
                        await release.Task.WaitAsync(token);
                        return Json("""{"result":{"uid":"12345","avatarId":"54321/local-avatar"}}""");
                    }
                    finally { finished.TrySetResult(); }
                case "/users/12345/likes/tracks":
                    return Json("""{"result":{"library":{"tracks":[{"id":"fc-1","albumId":"91"}]}}}""");
                case "/users/67890/likes/tracks":
                    return Json("""{"result":{"library":{"tracks":[]}}}""");
                default: throw new InvalidOperationException("unexpected profile fixture request");
            }
        });
        var w = f.Window;
        w.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        PaSet(w, "_restore", true);
        PaInvoke(w, "InitializePlaybackPersistence");
        Task Activate() => Call(w, "ActivateSessionAsync", FakeSession, CancellationToken.None, true, false);
        try
        {
            var activation = Activate();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await activation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(!finished.Task.IsCompleted && PaField<Account>(w, "_account").AvatarUri is null
                && f.Queue.Current?.Id == "101" && !f.Player.HasSource && PaField<TrackRows>(w, "_tracks").Single().RequestId == row.RequestId,
                "queue or cached likes waited for the portrait, or music started");
            if (mode == "logout") w.SignOut();
            else if (mode != "apply") await Activate();
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (mode == "apply") await Until(() => PaField<Account>(w, "_account").AvatarUri == ClAvatar);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var account = PaField<Account?>(w, "_account");
            Assert(ReferenceEquals(Control<TextBlock>(w, "AccountText").DataContext, account)
                && (mode switch
                {
                    "apply" => account?.AvatarUri == ClAvatar,
                    "logout" => account is null,
                    _ => account?.Uid == laterUid && account.AvatarUri?.Contains("/77/new/") == true
                }) && f.ApiHandler.Seen.Count(entry => entry.Uri.AbsolutePath == "/account/about") == 1,
                "a delayed avatar reached a newer account or replaced a supplied image");
            await Call(w, "DrainFavoritesCacheWritesAsync");
        }
        finally { release.TrySetResult(); PaSet(w, "_restore", false); }
    }

    private static async Task PerfSelection()
    {
        using var f = await FcFixture.Create("perf-selection", 1200);
        await f.Window.RefreshLibraryAsync();
        await f.Saved();
        SortChoose(f.Window, ListSortField.Title);
        Control<TextBox>(f.Window, "FilterBox").Text = "match";
        await FcUntil(() => f.List.Items.Count == 400);
        f.List.SelectAll();
        var ids = f.List.SelectedItems.Cast<TrackRow>().Select(track => track.RequestId).ToHashSet();
        var scroll = SaVisuals<ScrollViewer>(f.List).First();
        SmoothScroll.CancelAnimation(scroll);
        scroll.ScrollToVerticalOffset(1400);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var offset = scroll.VerticalOffset;
        var changes = 0;
        f.List.SelectionChanged += (_, _) => changes++;
        var rows = Enumerable.Range(0, 1200).Reverse().Select(i => i == 3 ? FcRow(i, "92")
            : i == 6 ? new TrackRow { Id = "fc-6", RequestId = "fc-6:91", Title = "Hidden" } : FcRow(i)).ToArray();
        ids.Remove("fc-3:91");
        ids.Remove("fc-6:91");
        PaInvoke(f.Window, "ApplyFavoritesSnapshot", rows, false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var selected = f.List.SelectedItems.Cast<TrackRow>().ToArray();
        Assert(changes is > 0 and <= 2, $"bulk selection emitted {changes} changes");
        Assert(offset > 100 && Math.Abs(scroll.VerticalOffset - offset) <= 1, $"scroll moved from {offset} to {scroll.VerticalOffset}");
        Assert(selected.Length == 398 && ids.SetEquals(selected.Select(row => row.RequestId)),
            $"wrong filtered editions, {selected.Length} selected, expected {ids.Count} from {f.List.Items.Count} visible");
        var expected = rows.Where(row => ids.Contains(row.RequestId)).ToArray();
        Assert(selected.SequenceEqual(expected) && ReferenceEquals(f.List.SelectedItem, expected[0]),
            $"selection order changed from {expected[0].RequestId} to {selected[0].RequestId}");
        var visible = f.List.Items.Cast<TrackRow>().ToArray();
        Assert(visible.All(row => row.Matches("match")) && visible.SequenceEqual(visible.OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase))
            && f.List.SelectionMode == SelectionMode.Extended, "filter or extended selection was lost");
        f.List.UnselectAll();
        f.List.SelectAll();
        Assert(f.List.SelectedItems.Count == 399 && f.List.SelectedItems.Contains(rows.Single(row => row.RequestId == "fc-3:92")),
            "extended selection was not usable after the bulk update");
        await f.Saved();
    }

    private static async Task PerfPreparedSelection()
    {
        foreach (var online in new[] { false, true })
        {
            using var f = new PreloadIntegrationFixture("perf-row-" + online, signedIn: online);
            var first = f.Local("first");
            var next = online ? f.Row("next") : f.Local("next");
            f.Player.SetCrossfade(online ? 0 : 3);
            await f.Play(first, next);
            PaInvoke(f.Window, "ShowQueue");
            await PreloadAwaitPrepared(f.Window);
            var slot = PreloadSlot(f.Player, "_prepared");
            var version = f.Queue.ReplacementVersion;
            var occurrence = f.Queue.OccurrenceTokenAt(1);
            if (!online) await Call(f.Window, "TogglePlaybackAsync");
            await Call(f.Window, "ActivateTrackRowAsync", 1);
            Assert(slot is not null && ReferenceEquals(slot, PreloadSlot(f.Player, "_current")) && f.Player.IsPlaying
                && f.Queue.CurrentOccurrenceToken == occurrence && version == f.Queue.ReplacementVersion
                && ReferenceEquals(f.Queue.PeekPrevious(), first) && f.ResolveCalls == (online ? 1 : 0)
                && f.MediaCalls == (online ? 1 : 0), "row reopened a ready decoder or lost manual navigation");
        }
    }

    private static async Task PerfPreparedFallback()
    {
        foreach (var stale in new[] { false, true })
        {
            using var f = new PreloadIntegrationFixture("perf-duplicate-" + stale, signedIn: false);
            f.Player.SetCrossfade(0);
            var repeated = f.Local("repeated");
            await f.Play(f.Local("first"), repeated, repeated);
            PaInvoke(f.Window, "ShowQueue");
            await PreloadAwaitPrepared(f.Window);
            var old = PreloadSlot(f.Player, "_prepared");
            var target = stale ? 1 : 2;
            var token = f.Queue.OccurrenceTokenAt(target);
            if (stale) f.Queue.Repeat = RepeatMode.All;
            await Call(f.Window, "ActivateTrackRowAsync", target);
            Assert(old is not null && !ReferenceEquals(old, PreloadSlot(f.Player, "_current"))
                && f.Queue.CurrentOccurrenceToken == token && f.Player.IsPlaying && f.Player.SourceLocalPath == repeated.LocalPath,
                "wrong duplicate or stale queue accepted the prepared decoder");
        }
    }

    private static async Task PerfExpandedSelection()
    {
        using var f = new PreloadIntegrationFixture("perf-expanded", signedIn: false);
        f.Player.SetCrossfade(3);
        var first = f.Local("first");
        var repeated = f.Local("twice");
        f.Queue.Shuffle = true;
        await f.Play(first, repeated, repeated, f.Local("other"));
        EpOpen(f.Window);
        EpInvoke(f.Window, "SetExpandedQueueVisible", true, false);
        await PreloadAwaitPrepared(f.Window);
        var token = f.Queue.PeekNextOccurrenceToken(true);
        var index = Enumerable.Range(0, f.Queue.Items.Count).Single(i => f.Queue.OccurrenceTokenAt(i) == token);
        var decoder = PreloadSlot(f.Player, "_prepared");
        var list = PaField<ListBox>(f.Window, "_expandedQueueList");
        PaInvoke(f.Window, "CommitSeek", 2d);
        await Eq0317PlayRow(f.Window, list.Items[index]);
        Assert(decoder is not null && ReferenceEquals(decoder, PreloadSlot(f.Player, "_current"))
            && f.Queue.Shuffle && f.Queue.CurrentOccurrenceToken == token && ReferenceEquals(f.Queue.PeekPrevious(), first)
            && PaField<double?>(f.Window, "_pendingSeek") is null && f.Player.IsPlaying && f.MediaCalls == 0,
            "expanded row lost the prepared shuffle occurrence, playback history or a prior seek");
        await Until(() => f.Player.FadingLocalPath is null);
        Assert(f.Player.SourceLocalPath == f.Queue.Current!.LocalPath && f.Player.IsPlaying, "manual transition lost the new source");
    }

    private static async Task PerfPendingOutput()
    {
        using var f = new PreloadIntegrationFixture("perf-routing", signedIn: false);
        await f.Play(f.Local("first"), f.Local("second"));
        PaInvoke(f.Window, "ShowQueue");
        await PreloadAwaitPrepared(f.Window);
        var routing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PaSet(f.Window, "_activeAudioOutputChange", routing.Task);
        try
        {
            var command = Call(f.Window, "ActivateTrackRowAsync", 1);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(!command.IsCompleted && !f.Player.HasPrepared && !f.Player.IsPlaying,
                "row accepted a prepared decoder while changing output");
            f.Window.SignOut();
            routing.TrySetResult();
            await FcComplete(command);
            Assert(!f.Player.HasSource && f.Queue.Items.Count == 0, "completed output routing revived a signed-out row");
        }
        finally { routing.TrySetResult(); }
    }

    private static async Task PerfDelayedDecoderRelease()
    {
        using var f = new PreloadIntegrationFixture("perf-decoder-release", signedIn: false);
        var a = f.Row("current", false); var b = f.Row("prepared", false); var c = f.Row("locked", false);
        var current = f.Library.ResolvePath((await f.Save(a)).FileName);
        var prepared = f.Library.ResolvePath((await f.Save(b)).FileName);
        var locked = f.Library.ResolvePath((await f.Save(c)).FileName);
        PreloadInvoke(f.Window, "ApplyOfflineStates", (object)new[] { a, b, c });
        await f.Play(a, b); await PreloadAwaitPrepared(f.Window);
        Task? release = null;
        f.Player.AfterDecoderCloseForChecks = uri =>
        {
            if (uri != PlaybackInput.FileUri(prepared)) return;
            var reader = File.Open(prepared, FileMode.Open, FileAccess.Read, FileShare.Read);
            release = Task.Run(async () => { using (reader) await Task.Delay(55); });
        };
        await PreloadDelete(f.Window, b, [a, b, c]);
        await (release ?? throw new InvalidOperationException("prepared decoder was not closed"));
        Assert(!File.Exists(prepared) && f.Library.Read().All(i => i.Id != b.Id) && f.Player.IsPlaying
            && f.Player.SourceLocalPath == current, "transient decoder lock left a prepared file or stopped playback");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            await PreloadDelete(f.Window, c, [a, b, c]);
        Assert(File.Exists(locked) && f.Library.Read().Any(i => i.Id == c.Id) && f.Player.IsPlaying
            && f.Player.SourceLocalPath == current, "persistent lock lost the file, its index entry or playback");
    }

    private static async Task PerfQueueLookup()
    {
        using var f = new PreloadIntegrationFixture("perf-lookup", signedIn: false);
        var one = await f.Save(f.Row("one", false));
        var two = await f.Save(f.Row("two", false));
        var three = await f.Save(f.Row("three", false));
        var tracks = f.Library.Tracks().ToDictionary(t => t.Id);
        var a = tracks[one.Id]; var b = tracks[two.Id]; var c = tracks[three.Id];
        var missing = Enumerable.Range(0, 32).Select(i =>
        {
            var path = Path.Combine(f.Library.DirectoryPath, $"missing-{i}.mp3");
            return new TrackRow { Id = $"old-{i}", RequestId = $"old-{i}:1", IsOfflineLibraryRow = true,
                LocalSourceRequestId = $"old-{i}:1", LocalSourceCodec = "mp3", LocalSourceBitrate = 320,
                LocalPath = path, DownloadedPath = path };
        }).ToArray();
        f.Queue.SetItemsAt([a, .. missing, b, c], 0);
        var occurrence = f.Queue.CurrentOccurrenceToken;
        Assert(ReferenceEquals(PreloadInvoke(f.Window, "PeekPlayableNext", false, null), b)
            && occurrence == f.Queue.CurrentOccurrenceToken && f.Queue.History.Count == 0 && missing.All(t => !t.IsDownloaded),
            "stale marks advanced the queue, changed history or hid a valid target");
        Assert(f.Queue.SelectAt(missing.Length + 1) && f.Queue.SelectAt(missing.Length + 2), "could not seed navigation history");
        var path = f.Library.ResolvePath(two.FileName);
        File.WriteAllText(Path.Combine(f.Library.DirectoryPath, "library.index.json"), JsonSerializer.Serialize(new[] { one, three }));
        Assert(File.Exists(path) && ReferenceEquals(PreloadInvoke(f.Window, "PeekPlayablePrevious"), a)
            && !b.IsDownloaded && ReferenceEquals(f.Queue.Current, c) && f.Queue.History.SequenceEqual([a, b]),
            "previous command reused the old index or consumed history");
        b.DownloadedPath = path;
        f.Queue.SetItemsAt([a, b, c], 0);
        Assert(ReferenceEquals(PreloadInvoke(f.Window, "PeekPlayableNext", false, null), c) && !b.IsDownloaded
            && f.ResolveCalls == 0 && f.MediaCalls == 0, "next command trusted an unindexed file or hit the network");
    }

    private static async Task PerfBlockedStore(PlaybackStateStore store, Func<Action, Task> test)
        => await PerfBlockedGate(PreloadGet<object>(store, "_gate"), test);

    private static async Task PerfBlockedGate(object gate, Func<Action, Task> test)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var owner = Task.Run(() =>
        {
            lock (gate)
            {
                entered.TrySetResult();
                Assert(release.Wait(TimeSpan.FromSeconds(10)), "the dispatcher waited for a storage lock");
            }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await test(release.Set);
        }
        finally { release.Set(); await owner; }
    }

    private static async Task PerfRestore(string mode)
    {
        const string uid = "12345";
        var directory = PaDirectory("perf-restore-" + mode);
        var store = new PlaybackStateStore(directory);
        var path = Path.Combine(directory, PlaybackStateStore.FileName);
        store.Save(PlaybackStateStore.Capture(uid, PaQueue([PaRow("101", PaCover), PaRow("102", PaCover)], 1), 61));
        if (mode == "invalid") File.WriteAllText(path, "{");
        using var f = new PaFixture(directory, "window");
        var w = f.Window;
        w.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        PaSet(w, "_restore", true);
        PaSet(w, "_account", new Account(uid, "Fixture", true));
        PaSet(w, "_playbackStateStore", store);
        await PerfBlockedStore(store, async release =>
        {
            var restoring = Call(w, "RestorePlaybackStateAsync", uid);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(!restoring.IsCompleted && f.Queue.Items.Count == 0 && !f.Player.HasSource
                && ReferenceEquals(restoring, Call(w, "RestorePlaybackStateAsync", uid)), "restore blocked input or requested a second read");
            Assert(PaInvoke(w, "SavePlaybackState") is false, "an early checkpoint overwrote an unread file");
            if (mode == "replacement") f.Queue.SetItems([PaRow("999", PaCover)]);
            if (mode == "options")
            {
                PaInvoke(w, "Shuffle_Click", w, new RoutedEventArgs());
                PaInvoke(w, "Repeat_Click", w, new RoutedEventArgs());
            }
            var shuffle = f.Queue.Shuffle;
            var repeat = f.Queue.Repeat;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (mode == "close")
            {
                w.Closed += (_, _) => closed.TrySetResult();
                w.CloseSaveFailurePrompt = _ => MessageBoxResult.Cancel;
                w.Close();
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert(!closed.Task.IsCompleted && PaField<bool>(w, "_closeCommitInProgress"), "exit bypassed the unread checkpoint");
            }
            release();
            if (mode == "logout") w.SignOut();
            await FcComplete(restoring);
            await f.WaitSave();
            Assert(!f.Player.IsPlaying && f.MediaRequests == 0, "restore auto-started media");
            switch (mode)
            {
                case "replacement":
                    Assert(f.Queue.Current?.Id == "999" && store.Load(uid)?.Tracks.Single().Id == "999", "old queue displaced a newer choice");
                    break;
                case "options":
                    Assert(f.Queue.CurrentIndex == 1 && f.Queue.Current?.Id == "102" && f.Queue.Shuffle == shuffle && f.Queue.Repeat == repeat
                        && PaField<double?>(w, "_restoredPlaybackSeconds") == 61, "late restore lost options or occurrence");
                    break;
                case "logout":
                    Assert(f.Queue.Items.Count == 0 && store.Load(uid) is null && PaField<Account?>(w, "_account") is null, "logout revived an old queue");
                    break;
                case "close":
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(store.Load(uid) is { PositionSeconds: 61, CurrentIndex: 1, Tracks.Count: 2 }, "close saved the startup placeholder");
                    break;
                case "invalid":
                    Assert(f.Queue.Items.Count == 0 && PaInvoke(w, "TrySavePlaybackStateForExit") is false
                        && File.ReadAllText(path) == "{", "background restore overwrote a damaged checkpoint");
                    break;
            }
        });
    }

    private static async Task PerfParallelRestore()
    {
        var directory = PaDirectory("perf-parallel-restore");
        using var f = new PaFixture(directory, "window");
        var library = PaField<OfflineLibrary>(f.Window, "_offline");
        Directory.CreateDirectory(library.DirectoryPath);
        var rows = Enumerable.Range(0, 1024).Select(i => PaRow((1000 + i % 720).ToString(), PaCover)).ToArray();
        var bytes = new byte[16];
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var items = rows.Take(600).Select((row, i) => PaOffline(row.Id, $"media-{i}.mp3", PaCover) with
            { Bytes = bytes.Length, Sha256 = digest }).ToArray();
        foreach (var item in items.Where((_, i) => i % 3 != 0))
            File.WriteAllBytes(Path.Combine(library.DirectoryPath, item.FileName), bytes);
        File.WriteAllText(Path.Combine(library.DirectoryPath, "library.index.json"), JsonSerializer.Serialize(items));
        var queue = PaQueue(rows, 731);
        queue.Enqueue(rows[11], playNext: true);
        var snapshot = PlaybackStateStore.Capture("12345", queue, 39);
        var serial = await Task.Run(() => PlaybackStateStore.RestoreQueue(snapshot, library));
        var parallel = await Task.Run(() => PlaybackStateStore.RestoreQueueCore(snapshot, library, false, true, default));
        static (int, string, string?, string?) Entry(TrackRow row) => (row.Number, row.RequestId, row.DownloadedPath, row.CoverUri);
        Assert(serial.Tracks.Select(Entry).SequenceEqual(parallel.Tracks.Select(Entry)) && parallel.Tracks.Any(row => row.IsDownloaded)
            && parallel.Tracks.Any(row => !row.IsDownloaded) && parallel.CurrentIndex == 731 && parallel.PositionSeconds == 39
            && !ReferenceEquals(parallel.Tracks[11], parallel.Tracks[731])
            && parallel.PlayNextIndices is { Count: 1 } next && next.SequenceEqual(snapshot.PlayNextIndices!)
            && f.MediaRequests == 0, "parallel mapping skipped a row, changed an occurrence, or lost play-next order");
        await Throws<OperationCanceledException>(() => Task.Run(() =>
            PlaybackStateStore.RestoreQueueCore(snapshot, library, false, true, new CancellationToken(canceled: true))));
    }

    private static async Task PerfWrite(string mode)
    {
        const string uid = "12345";
        var directory = PaDirectory("perf-write-" + mode);
        var store = new PlaybackStateStore(directory);
        store.Save(PlaybackStateStore.Capture(uid, PaQueue([PaRow("201", PaCover)], 0), 8));
        using var f = new PaFixture(directory, "window");
        await f.OpenAndRestore(session: false);
        var w = f.Window;
        void Queue(double seconds)
        {
            PaSet(w, "_restoredPlaybackSeconds", seconds);
            PaInvoke(w, "QueuePlaybackStateSave", true);
        }
        if (mode == "failed write")
        {
            using (File.Open(Path.Combine(directory, PlaybackStateStore.FileName), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Queue(29);
                await f.WaitSave();
            }
            Assert(store.Load(uid)?.PositionSeconds == 8
                && PaField<YMusic.Native.Diagnostics>(w, "_diagnostics").LastErrorType?.StartsWith("PlaybackSave:") == true,
                "a failed write damaged the old checkpoint or lost its diagnostic");
            Queue(32);
            await f.WaitSave();
            Assert(store.Load(uid)?.PositionSeconds == 32, "a failed write blocked a later save");
            return;
        }
        await PerfBlockedStore(store, async release =>
        {
            Queue(10);
            var writer = PaField<Task>(w, "_playbackStateWriteTask");
            for (var i = 11; i <= 50; i++) Queue(i);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(!writer.IsCompleted && ReferenceEquals(writer, PaField<Task>(w, "_playbackStateWriteTask"))
                && PaField<PlaybackSnapshot?>(w, "_pendingPlaybackStateSave")?.PositionSeconds == 50,
                "transport blocked on disk, lost the latest position or spawned competing writers");
            release();
            if (mode == "logout") w.SignOut();
            if (mode == "exit")
            {
                PaSet(w, "_restoredPlaybackSeconds", 78d);
                Assert(PaInvoke(w, "TrySavePlaybackStateForExit") is true, "final synchronous checkpoint failed");
            }
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
            var saved = store.Load(uid);
            Assert((mode == "logout" ? saved is null : saved?.PositionSeconds == (mode == "exit" ? 78 : 50))
                && PaField<PlaybackSnapshot?>(w, "_pendingPlaybackStateSave") is null,
                "an older writer overwrote a newer checkpoint or recreated the logout file");
        });
    }

    private static async Task PerfEncodedTracks()
    {
        var directory = PaDirectory("perf-encoded-tracks");
        var store = new PlaybackStateStore(directory);
        var path = Path.Combine(directory, PlaybackStateStore.FileName);
        var queue = PaQueue(Enumerable.Range(0, 640).Select(i => PaRow((i % 511).ToString(), PaCover)), 574);
        var snapshot = PlaybackStateStore.Capture("12345", queue, 27.25);
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        async Task<object> Check(PlaybackSnapshot value)
        {
            await store.SaveInBackgroundAsync(value);
            Assert(File.ReadAllBytes(path).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value, json)),
                "cached queue bytes differ from the original format");
            return PreloadGet<object?>(store, "_encodedTracks") ?? throw new InvalidOperationException("large queue not cached");
        }
        var cached = await Check(snapshot);
        var moved = PlaybackStateStore.Capture("12345", queue, 51.75) with
        { CurrentIndex = 63, Repeat = RepeatMode.All, PlayNextIndices = [33, 44], PositionDurationMs = 192000 };
        Assert(ReferenceEquals(cached, await Check(moved)), "position or priority change encoded identical tracks again");
        var rows = moved.Tracks.ToArray();
        rows[0] = rows[0] with { Artists = [new("302", "Another artist")] };
        var changed = await Check(moved with { Tracks = rows });
        Assert(!ReferenceEquals(changed, cached), "nested artist change reused stale bytes");
        rows[1] = rows[1] with { RequestId = "1:92", AlbumId = "92", CoverUri = PaOtherCover };
        await Check(moved with { Tracks = rows });
        rows[1] = rows[1] with { OfflineOnly = true, LocalSourceRequestId = "1:92", LocalSourceCodec = "mp3",
            LocalSourceBitrate = 320, LocalSourceSha256 = new string('b', 64) };
        await Check(moved with { Tracks = rows });
        Array.Reverse(rows);
        await Check(moved with { Tracks = rows });
    }

    private static async Task PerfEncodedOwnership()
    {
        var directory = PaDirectory("perf-encoded-owners");
        var store = new PlaybackStateStore(directory);
        var path = Path.Combine(directory, PlaybackStateStore.FileName);
        var original = PlaybackStateStore.Capture("12345", PaQueue(Enumerable.Repeat(PaRow("201"), 512), 511), 4);
        await store.SaveInBackgroundAsync(original);
        var prior = PreloadGet<object>(store, "_encodedTracks");
        var disk = File.ReadAllBytes(path);
        var rows = original.Tracks.ToArray();
        rows[0] = rows[0] with { Title = "bad\nmetadata" };
        await Throws<JsonException>(() => store.SaveInBackgroundAsync(original with { Tracks = rows }));
        Assert(ReferenceEquals(prior, PreloadGet<object>(store, "_encodedTracks")) && File.ReadAllBytes(path).SequenceEqual(disk),
            "invalid metadata was published or evicted the last good encoding");
        await store.SaveInBackgroundAsync(original with { AccountUid = "67890" });
        Assert(!ReferenceEquals(prior, PreloadGet<object>(store, "_encodedTracks")) && store.Load("12345") is null
            && store.Load("67890")?.Tracks.Count == 512, "another owner reused the prior account's cached queue");
        store.Clear("67890", out var pending);
        Assert(pending is null && PreloadGet<object?>(store, "_encodedTracks") is null && store.Load("67890") is null,
            "logout retained the cached track metadata");
    }

    private static async Task PerfCache()
    {
        const string uid = "12345";
        var directory = PaDirectory("perf-cache");
        var commits = 0;
        var store = new FavoritesCacheStore(directory, action => Task.Run(action), () => Interlocked.Increment(ref commits));
        var rows = new[] { PaRow("100", PaCover), PaRow("101", PaOtherCover) };
        var utc = DateTimeOffset.UtcNow;
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        var path = store.FilePath(uid);
        var original = File.ReadAllBytes(path);
        var duplicate = FavoritesCacheStore.Restore(store.Load(uid)!);
        duplicate[0].IsPlaying = true;
        duplicate[1].IsLiked = true;
        await store.SaveRowsInBackgroundAsync(uid, duplicate, utc);
        Assert(commits == 1, "unchanged content or display-only flags caused a rewrite");
        var time = File.GetLastWriteTimeUtc(path);
        var damaged = original.ToArray();
        damaged[0] ^= 1;
        File.WriteAllBytes(path, damaged);
        File.SetLastWriteTimeUtc(path, time);
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        Assert(commits == 2 && original.SequenceEqual(File.ReadAllBytes(path)), "equal length/time masked damaged metadata");
        File.Delete(path);
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        Assert(commits == 3 && original.SequenceEqual(File.ReadAllBytes(path)), "missing cache was not repaired");
        Array.Reverse(rows);
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        rows[0] = PaRow("101", PaCover, albumId: "92");
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        rows[0] = PaRow("101", PaOtherCover, albumId: "92");
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        var later = utc.AddMinutes(1);
        await store.SaveRowsInBackgroundAsync(uid, rows, later);
        await store.SaveRowsInBackgroundAsync("67890", rows, later);
        Assert(commits == 8 && store.Load(uid) is { } saved && saved.SavedUtc == later && saved.Tracks[0].RequestId == "101:92"
            && saved.Tracks[0].CoverUri == PaOtherCover && store.Load("67890") is { } other
            && other.AccountHash == FavoritesCacheStore.AccountHash("67890") && other.AccountHash != saved.AccountHash,
            "cache skipped a different owner, order, edition, artwork or metadata timestamp");
        var failed = new FavoritesCacheStore(directory, action => Task.Run(action), () => throw new IOException("write blocked"));
        await Throws<IOException>(() => failed.SaveRowsInBackgroundAsync(uid, rows, utc));
        await store.SaveRowsInBackgroundAsync(uid, rows, utc);
        Assert(commits == 9 && store.Load(uid)?.SavedUtc == utc, "a failed write was counted as published");
    }

    private static async Task PerfCacheOrder()
    {
        var pending = new FcPendingWriters();
        var directory = PaDirectory("perf-cache-order");
        var store = new FavoritesCacheStore(directory, pending.Schedule);
        var utc = DateTimeOffset.UtcNow;
        var seed = store.SaveRowsInBackgroundAsync("12345", [PaRow("101", PaCover)], utc);
        pending.Execute(0); await seed;
        var older = store.SaveRowsInBackgroundAsync("12345", [PaRow("102", PaCover)], utc);
        var latest = store.SaveRowsInBackgroundAsync("12345", [PaRow("101", PaCover)], utc);
        pending.Execute(2); pending.Execute(1);
        await Task.WhenAll(older, latest);
        Assert(store.Load("12345")?.Tracks.Single().Id == "101", "a stale worker overwrote the newest identical cache");
    }

    private static async Task PerfAutomaticFiles(string mode)
    {
        using var f = new Af060Fixture("perf-warm-" + mode);
        var directory = Path.Combine(f.DirectoryPath, "diagnostics");
        var store = new DownloadQueueStore(directory);
        PaSet(f.Window, "_downloadQueueStore", store);
        var row = Af060Row("801");
        f.AddServerFavorite(row.Id);
        var bytes = new byte[4096];
        Directory.CreateDirectory(f.Library.DirectoryPath);
        var path = Path.Combine(f.Library.DirectoryPath, "cached.flac");
        File.WriteAllBytes(path, bytes);
        var item = new OfflineItem(row.Id, row.RequestId, row.Title, row.Artist, row.Album, row.DurationMs,
            "cached.flac", "flac", 0, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(f.Library.DirectoryPath, "library.index.json"), JsonSerializer.Serialize(new[] { item }));
        var checks = 0;
        f.Library.BeforeVerifySavedAudioForChecks = _ => Interlocked.Increment(ref checks);
        f.RefreshReleased.TrySetResult();
        async Task Refresh(bool force = false)
        {
            await f.Window.RefreshLibraryAsync(refreshMetadata: force);
            await Af061DownloadsIdle(f);
            Assert(!PaField<bool>(f.Window, "_favoritesRefreshFailed"), "failed to refresh fixture membership");
        }
        await Refresh();
        var revision = PaField<long>(f.Window, "_downloadQueueAdmissionRevision");
        Assert(checks == 1 && f.Queue.Entries.Single().State == DownloadEntryState.Completed
            && store.Load("12345")?.Entries.Count == 1, "first automatic batch skipped the integrity check or checkpoint");
        await Refresh();
        Assert(checks == 1 && PaField<long>(f.Window, "_downloadQueueAdmissionRevision") == revision && f.Downloads.IsEmpty,
            "an identical completed collection repeated the batch or rehashed its audio");
        if (mode is "held check" or "logout during check" or "disable during check")
        {
            await PerfBlockedGate(PreloadGet<object>(store, "_state"), async release =>
            {
                await f.Window.RefreshLibraryAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Dispatcher.Yield(DispatcherPriority.Background);
                var pending = PaField<Task?>(f.Window, "_downloadTask");
                Assert(pending is { IsCompleted: false } && Control<Button>(f.Window, "RefreshButton").IsEnabled
                    && PaField<CancellationTokenSource?>(f.Window, "_libraryCts") is null
                    && PaField<CancellationTokenSource?>(f.Window, "_downloadCts") is null,
                    "an idle metadata check delayed the list or started a transfer");
                await f.Window.RefreshLibraryAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(ReferenceEquals(pending, PaField<Task?>(f.Window, "_downloadTask")), "reopen duplicated the pending disk check");
                File.Delete(path);
                if (mode == "disable during check") PaInvoke(f.Window, "ApplyAutoFavoritesPreference", false);
                release();
                if (mode == "logout during check") f.Window.SignOut();
                await pending!.WaitAsync(TimeSpan.FromSeconds(5));
            });
            if (mode == "held check")
            {
                await Af061DownloadsIdle(f);
                Assert(f.Downloads.GetValueOrDefault("801") == 1 && f.Queue.Entries.Single().State == DownloadEntryState.Completed,
                    "a missing track was not repaired after the disk check");
            }
            else Assert(f.Downloads.IsEmpty && f.Resolves.IsEmpty && PaField<Task?>(f.Window, "_downloadTask") is null,
                "late disk check started a transfer after logout or disabling automatic downloads");
            return;
        }
        if (mode == "edited")
        {
            var time = File.GetLastWriteTimeUtc(path);
            bytes[2000] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, time);
        }
        if (mode == "missing") File.Delete(path);
        if (mode == "checkpoint") File.Delete(Path.Combine(directory, DownloadQueueStore.FileName));
        if (mode == "new like") f.AddServerFavorite("802");
        using (mode == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            await Refresh(mode == "explicit");
        Assert(PaField<long>(f.Window, "_downloadQueueAdmissionRevision") != revision
            && (mode == "missing" || checks > 1), "changed or inaccessible files incorrectly skipped verification");
        if (mode == "missing") Assert(f.Downloads.GetValueOrDefault("801") == 1, "deleted favorite was not downloaded again");
        if (mode == "locked") Assert(f.Downloads.IsEmpty && f.Queue.CanRetry, "locked media was overwritten or marked complete");
        if (mode == "edited") Assert(!f.Resolves.IsEmpty || f.Queue.CanRetry, "same-size corruption was accepted as ready");
        if (mode == "new like") Assert(f.Downloads.GetValueOrDefault("802") == 1 && f.Downloads.Count == 1, "new like was delayed or existing music was downloaded again");
        if (mode == "checkpoint") Assert(store.Load("12345")?.Entries.Count == 1, "deleted queue checkpoint was not restored");
    }
}
