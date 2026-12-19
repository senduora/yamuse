using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using YMusic.Native;

internal static partial class Program
{
    private static async Task CheckFrontendLoad()
    {
        await Run("Frontend: short favorites do not wait for a writer and publish verified marks", FrontendBusyIndex);
        await Run("Frontend: signing out under a held index never schedules a signed-out favorites lookup", FrontendBusySignOut);
        await Run("Frontend: a changed large index is read off the dispatcher even for a single row", FrontendLargeIndex);
        await Run("Frontend: grouped search appends one last row without losing marks or selection", FrontendCatalogPages);
        await Run("Frontend: Back restores the filter before selection and cancels stale input", FrontendBack);
        await Run("Frontend: playlist and queue restore thousands of selected rows in batches", FrontendSelection);
        await Run("Frontend: download batches keep subscriptions and the visible selection", FrontendDownloads);
        await Run("Frontend: queue capture keeps validation boundaries and detached playlist metadata", FrontendQueueSnapshot);
        await Run("Frontend: playlist and audio writes enter storage off the dispatcher", FrontendDownloadStorage);
        await Run("Frontend: a busy recovery probe does not trap navigation or replace the newer page", FrontendOfflineNavigation);
        await Run("Frontend: unrelated concurrent saves retain their own incremental badges", FrontendConcurrentBadges);
        await Run("Frontend: new controls and rows do not flash before their first interaction", FrontendFirstFrame);
        await Run("Frontend: repeated layout keeps artwork and recycling invalidates the old request", FrontendArtwork);
        await Run("Frontend: late preload responses recheck a busy index without blocking sign-out or input", FrontendPreloadResponse);
        await Run("Frontend: an optional quality lookup yields to the dispatcher and honors cancellation", FrontendQualityLookup);
        await Run("Frontend: a blocked preload probe cannot stall controls or revive the previous queue", FrontendPreload);
        await Run("Frontend: rapid search cover clicks choose only the last visible track under load", FrontendCoverInput);
        await Run("Frontend: artist buttons recover local availability without playing across navigation", FrontendArtistInput);
        await Run("Frontend: a delayed search opens the saved edition only while its page remains current", FrontendCatalogInput);
        await Run("Frontend: rapid track clicks wait off the dispatcher and only the latest selection starts", FrontendTrackInput);
        await Run("Frontend: Next stays responsive and reuses the prepared decoder while the index is held", FrontendNextInput);
        await Run("Frontend: the latest row or Next wins across regular and expanded queue input", FrontendTransportOrder);
        await Run("Frontend: a delayed Wave preflight cannot cross sign-out", FrontendWaveInput);
        await Run("Frontend: an offline click survives a passive refresh only for the same indexed file", FrontendRefreshedRow);
        await Run("Frontend: automatic end and overlap keep input responsive and respect pause, seek and manual choices", FrontendAutomaticInput);
        await Run("Frontend: removing the current queue occurrence waits off the dispatcher for its replacement", FrontendQueueRemoval);
        await Run("Frontend: queue numbers follow exact occurrences across sort, filter, moves and return to the album", FrontendQueueNumbers);
        await Run("Frontend: a pending sign-in remains visible across local navigation until explicit cancellation", FrontendLoginPanel);
        await Run("Frontend: the signed-out queue, history and offline playlist show their own state and filter", FrontendLocalViews);
    }

    private static async Task FrontendCoverInput()
    {
        using var f = new PreloadIntegrationFixture("front-search-covers", signedIn: false);
        var w = f.Window;
        var first = f.Row("first", false);
        var last = f.Row("last", false);
        await f.Save(first);
        var saved = await f.Save(last);
        SaInvoke(w, "SetSection", "search", "Поиск");
        SaInvoke(w, "ShowCatalogItems", new[] { new CatalogItem(first.Id, "track", first.Title, "", Track: first),
            new CatalogItem(last.Id, "track", last.Title, "", Track: last) }, false);
        await Large015Complete(Large015Pending(w));
        w.UpdateLayout();
        var catalog = Control<ListBox>(w, "CatalogList");
        Button Cover(TrackRow row) => SaVisuals<Button>(catalog)
            .Single(b => b.Name == "TrackCoverPlayButton" && ReferenceEquals(b.DataContext, row));
        Assert(Cover(first).IsEnabled && Cover(last).IsEnabled, "downloaded search covers were unavailable");
        using var hold = await Large015IndexHold.Acquire(f.Library);
        SaClick(Cover(first));
        SaClick(Cover(last));
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && f.Queue.Items.Count == 0 && !f.Player.HasSource, "search blocked or started an earlier click");
        hold.Release();
        await Until(() => f.Player.IsPlaying && !SaField<bool>(w, "_loadingStream"));
        Assert(ReferenceEquals(last, f.Queue.Current) && f.Queue.Items.SequenceEqual([first, last])
            && f.Player.SourceLocalPath == f.Library.ResolvePath(saved.FileName)
            && f.ResolveCalls == 0 && f.MediaCalls == 0, "wrong cover, queue or source after the wait");
    }

    private static async Task FrontendArtistInput()
    {
        using var f = new PreloadIntegrationFixture("front-artist", signedIn: false);
        var w = f.Window;
        var saved = await f.Save(f.Row("saved", false));
        var play = Control<Button>(w, "ArtistPlayButton");
        foreach (var leave in new[] { true, false })
        {
            // Each API reply starts without marks. The previous object can
            // legitimately retain the download badge in browse history.
            var row = f.Row("saved", false);
            var artist = new ArtistDetails("881", "Исполнитель", null, null, [row], [], [], "");
            PaInvoke(w, "SetSection", "artist-detail", "Исполнитель");
            using var hold = await Large015IndexHold.Acquire(f.Library);
            PaInvoke(w, "ShowArtistDetails", artist);
            var marks = Large015Pending(w);
            var choose = Call(w, "PlayArtistTopAsync", row);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && !choose.IsCompleted && !play.IsEnabled && f.Queue.Items.Count == 0,
                $"unexpected artist lookup state, leave={leave}, held={hold.IsHeld}, completed={choose.IsCompleted}, " +
                $"enabled={play.IsEnabled}, downloaded={row.IsDownloaded}, queued={f.Queue.Items.Count}");
            if (leave) PaInvoke(w, "SetSection", "albums", "Альбомы");
            hold.Release();
            await Large015Complete(marks.Append(choose));
            if (leave) Assert(!f.Player.HasSource && f.Queue.Items.Count == 0, "late artist click crossed navigation");
            else Assert(play.IsEnabled && row.IsDownloaded && f.Player.IsPlaying && ReferenceEquals(row, f.Queue.Current)
                && f.Player.SourceLocalPath == f.Library.ResolvePath(saved.FileName) && f.ResolveCalls == 0 && f.MediaCalls == 0,
                "artist did not enable and play the only downloaded track");
        }
    }

    private static async Task FrontendCatalogInput()
    {
        using var f = new SaFixture("front-track");
        var w = f.Window;
        FcSet(w, "_session", FakeSession);
        FcSet(w, "_account", new Account("12345", "Тест", true));
        var offline = SaField<OfflineLibrary>(w, "_offline");
        using var writer = new OfflineLibrary(offline.DirectoryPath, new AudioBuffer(Path.Combine(
            Path.GetDirectoryName(offline.DirectoryPath)!, "writer"), new FakeHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(SilentMp3Seconds(12)) }))));
        var track = new TrackRow { Id = "735", RequestId = "735:1", Title = "Трек", DurationMs = 12000, Available = false };
        var saved = await writer.SaveAsync(track, new AudioDescriptor(new Uri("https://s1.vlx.yandex.net/front.mp3"), "mp3", 320), default);
        f.RespondOverride = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath == "/tracks"
            ? Json("""{"result":[{"id":"735","title":"Трек","durationMs":12000,"available":false,"albums":[{"id":"1"}]}]}""")
            : null);
        var item = new CatalogItem("735", "track", "Трек", "", AlbumId: "1");
        var list = Control<ListView>(w, "TracksList");
        foreach (var leave in new[] { true, false })
        {
            using var hold = await Large015IndexHold.Acquire(offline);
            var load = Call(w, "OpenCatalogAsync", item, true);
            await Until(() => list.Items.Count == 1 || load.IsCompleted);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && !load.IsCompleted && !f.Player.HasSource && list.Items[0] is TrackRow { CanPlay: false },
                "search played or rejected an unresolved download before its mark arrived");
            var pending = Large015Pending(w);
            if (leave) PaInvoke(w, "SetSection", "albums", "Альбомы");
            hold.Release();
            await Large015Complete(pending.Append(load));
            if (leave) Assert(!f.Player.HasSource, "late search result started playing in another view");
            else Assert(f.Player.IsPlaying && f.Player.SourceLocalPath == offline.ResolvePath(saved.FileName)
                && list.Items[0] is TrackRow { Available: false, IsDownloaded: true },
                "search did not start the saved edition after the index was released");
        }
    }

    private static async Task FrontendAutomaticInput()
    {
        foreach (var action in new[] { "end", "pause", "row", "next", "fade", "seek" })
        {
            using var f = new PreloadIntegrationFixture("front-auto-" + action, signedIn: false);
            var w = f.Window;
            var next = f.Row("next", false);
            await f.Save(next);
            PreloadInvoke(w, "ApplyOfflineStates", (object)new[] { next });
            await f.Play(f.Local("first"), next, f.Local("chosen"));
            if (action == "row") PaInvoke(w, "ShowQueue");
            await PreloadAwaitPrepared(w);
            SaField<DispatcherTimer>(w, "_progressTimer").Stop();
            var current = PreloadSlot(f.Player, "_current");
            var prepared = PreloadSlot(f.Player, "_prepared");
            var fade = action is "fade" or "seek";
            if (fade)
            {
                f.Player.SetCrossfade(4);
                Assert(f.Player.Seek(TimeSpan.FromSeconds(9)), "seek before overlap");
                await Until(() => f.Player.Position.TotalSeconds >= 8.5);
            }
            using var hold = await Large015IndexHold.Acquire(f.Library);
            if (fade) PaInvoke(w, "TryAutomaticTransition");
            else PlaybackOptionsInvoke(f.Player, "OnMediaEnded", PreloadGet<object>(f.Player, "_current"));
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && f.Queue.CurrentIndex == 0 && f.Player.IsPlaying == fade
                && ReferenceEquals(current, PreloadSlot(f.Player, "_current")), action + " blocked or changed the current player");
            var index = SaField<Task>(w, "_playbackIndexPreparation");
            var command = Task.CompletedTask;
            switch (action)
            {
                case "pause": await w.HandleDesktopMediaCommandAsync(DesktopMediaAction.Pause); break;
                case "row": command = Call(w, "ActivateTrackRowAsync", 2); break;
                case "next": command = Call(w, "AdvanceAsync", 1, false); break;
                case "seek": PaInvoke(w, "CommitSeek", 1.0); break;
            }
            Assert(hold.IsHeld && !index.IsCompleted, action + " lost the busy index");
            hold.Release();
            await Task.WhenAll(index, command).WaitAsync(TimeSpan.FromSeconds(8));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (action is "pause" or "seek")
            {
                Assert(f.Queue.CurrentIndex == 0 && f.Player.IsPlaying == fade
                    && ReferenceEquals(current, PreloadSlot(f.Player, "_current"))
                    && (!fade || f.Player.Position.TotalSeconds < 5) && f.Player.FadingLocalPath is null,
                    action + " was overwritten after index release");
            }
            else
            {
                var wanted = action == "row" ? 2 : 1;
                await Until(() => f.Player.IsPlaying && f.Queue.CurrentIndex == wanted);
                Assert(fade == (f.Player.FadingLocalPath is not null) && (wanted != 1 || prepared is not null
                    && ReferenceEquals(prepared, PreloadSlot(f.Player, "_current"))), action + " lost the prepared transition");
            }
            Assert(!hold.TimedOut && f.MediaCalls == 0 && f.ResolveCalls == 0, action + " needed a timeout or network");
        }
    }

    private static async Task FrontendQueueRemoval()
    {
        using var f = new PreloadIntegrationFixture("front-removal", signedIn: false);
        var next = f.Row("queued", false);
        var item = await f.Save(next);
        PreloadInvoke(f.Window, "ApplyOfflineStates", (object)new[] { next });
        await f.Play(f.Local("first"), next);
        await PreloadAwaitPrepared(f.Window);
        PaInvoke(f.Window, "ShowQueue");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var list = Control<ListView>(f.Window, "TracksList");
        list.SelectedIndex = 0;
        using var hold = await Large015IndexHold.Acquire(f.Library);
        var removal = Call(f.Window, "RemoveSelectedQueueAsync");
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && !removal.IsCompleted && f.Player.IsPlaying && f.Queue.Items.Count == 2,
            "removing a playing row blocked the window or committed before checking the replacement");
        hold.Release();
        await removal.WaitAsync(TimeSpan.FromSeconds(8));
        Assert(!hold.TimedOut && f.Queue.Items.Count == 1 && ReferenceEquals(next, f.Queue.Current)
            && f.Player.SourceLocalPath == f.Library.ResolvePath(item.FileName) && f.Player.IsPlaying,
            "removal did not play the checked replacement");
    }

    private static async Task FrontendFirstFrame()
    {
        using var f = new PreloadIntegrationFixture("front-first-frame", signedIn: false);
        var w = f.Window;
        f.Queue.SetItemsAt(Enumerable.Range(0, 400).Select(i => f.Row($"song-{i}")).ToArray(), 0);
        PaInvoke(w, "ShowQueue");
        w.UpdateLayout();
        var layers = SaVisuals<FrameworkElement>(w)
            .Where(e => e.IsVisible && e.Name is "ButtonHover" or "RowHover" or "TrackCoverPlayGlyph")
            .Where(e => e.ActualWidth > 0 && e.ActualHeight > 0 && Motion.GetOpacity(e) == 0).ToArray();
        Assert(layers.Any(e => e.Name == "ButtonHover") && layers.Any(e => e.Name == "RowHover")
            && layers.Any(e => e.Name == "TrackCoverPlayGlyph"), "initial controls were not realized");
        foreach (var layer in layers)
            Assert(layer.Opacity == 0 && !layer.HasAnimatedProperties, $"initial hover fade on {layer.Name} at {layer.Opacity}");
        await Cr040Idle(w);
        var sample = layers.First(e => e.Name == "ButtonHover" && e.IsVisible && e.ActualWidth > 0 && e.ActualHeight > 0);
        Motion.SetOpacity(sample, .065);
        // A clock can be attached before the first tick contributes an animated value.
        Assert(!Motion.CanAnimate || sample.HasAnimatedProperties,
            $"missing transition: visible={sample.IsVisible}, size={sample.RenderSize}, opacity={sample.Opacity}");
        await Until(() => Math.Abs(sample.Opacity - .065) < .0001);
        Motion.SetOpacity(sample, 0);
        await Until(() => sample.Opacity == 0);
    }

    private static async Task FrontendQueueNumbers()
    {
        using var f = new PreloadIntegrationFixture("front-numbers", signedIn: false);
        var w = f.Window;
        var list = Control<ListView>(w, "TracksList");
        TrackRow Make(string id, string title, int number) => new()
            { Id = id, RequestId = id + ":1", Title = title, Number = number, DurationMs = 12000, Available = true };
        var repeated = Make("repeat", "Я повтор", 42);
        var first = Make("first", "А первый", 42);
        var mid = Make("last", "М середина", 7);
        f.Queue.SetItemsAt([repeated, first, repeated, mid], 2);
        var occurrence = f.Queue.CurrentOccurrenceToken;
        PaInvoke(w, "ShowQueue");
        async Task Expect(params int[] numbers)
        {
            await Cr040Idle(w);
            Assert(list.Items.Count == numbers.Length, "wrong row count");
            for (var i = 0; i < numbers.Length; i++)
            {
                var item = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(i);
                var label = SaVisuals<TextBlock>(item).Single(tb => tb.Name == "TrackRowNumber");
                Assert(label.Text == numbers[i].ToString(), $"row {i} expected {numbers[i]}, got '{label.Text}'");
            }
        }
        await Expect(1, 2, 3, 4);
        PaInvoke(w, "ChangeListSort", new ListSortRule(ListSortField.Title, false));
        await Expect(2, 4, 1, 3);
        var filter = Control<TextBox>(w, "FilterBox");
        filter.Text = "повтор";
        await Until(() => list.Items.Count == 2);
        await Expect(1, 3);
        Assert((int)PaInvoke(w, "VisibleQueueIndex", 2)! == 1, "the second occurrence lost its index");
        filter.Clear();
        await Until(() => list.Items.Count == 4);
        PaInvoke(w, "ChangeListSort", new ListSortRule());
        await Expect(1, 2, 3, 4);
        list.SelectedIndex = 3;
        PaInvoke(w, "MoveSelectedQueue", -1);
        await Expect(1, 2, 3, 4);
        Assert(f.Queue.Items[2] == mid && f.Queue.CurrentOccurrenceToken == occurrence, "move lost the playing occurrence");
        PaInvoke(w, "SetSection", "album-detail", "Альбом");
        PaInvoke(w, "ShowRows", (object)new[] { repeated, first, mid });
        await Expect(42, 42, 7);
    }

    private static async Task FrontendLoginPanel()
    {
        var poll = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var f = new OAuthScopesUiFixture("front-login-navigation", null, (request, token) =>
            request.RequestUri!.AbsolutePath switch
            {
                "/device/code" => Task.FromResult(Json(OAuthDeviceReply)),
                "/token" => poll.Task.WaitAsync(token),
                _ => throw new InvalidOperationException("unexpected login fixture route")
            });
        var w = f.Window;
        var intro = Control<Border>(w, "LoginPanel");
        var codePanel = Control<Grid>(w, "CodePanel");
        var code = Control<TextBox>(w, "CodeText");
        var button = Control<Button>(w, "LoginButton");
        PaInvoke(w, "SetSection", "offline", "Скачанное");
        PaInvoke(w, "SetSettingsVisible", true);
        var login = w.StartLoginAsync();
        await Until(() => codePanel.Visibility == Visibility.Visible || login.IsCompleted);
        var pending = SaField<CancellationTokenSource>(w, "_authCts");
        var issued = code.Text;
        Assert(!login.IsCompleted && issued.Length > 0 && Control<Grid>(w, "ContentGrid").Visibility == Visibility.Visible,
            "sign-in was hidden behind settings");
        foreach (var section in new[] { "download-center", "queue", "offline", "favorites", "download-center" })
        {
            PaInvoke(w, "SetSection", section, section);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(intro.Visibility == Visibility.Visible && codePanel.Visibility == Visibility.Visible && code.Text == issued
                && ReferenceEquals(pending, SaField<CancellationTokenSource?>(w, "_authCts")) && !login.IsCompleted,
                "navigation hid or restarted an active sign-in");
        }
        SaClick(button);
        await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(codePanel.Visibility == Visibility.Collapsed && code.Text.Length == 0 && intro.Visibility == Visibility.Collapsed
            && f.Store.Load() is null && f.Http.Seen.Count(item => item.Uri.AbsolutePath == "/device/code") == 1,
            "cancellation left stale sign-in UI or repeated the request");
        PaInvoke(w, "SetSection", "favorites", "Мне нравится");
        Assert(intro.Visibility == Visibility.Visible && button.Visibility == Visibility.Visible, "missing login after returning");
        PaInvoke(w, "ShowPlayerLoginRequired");
        PaInvoke(w, "ShowQueue");
        Assert(intro.Visibility == Visibility.Visible && codePanel.Visibility == Visibility.Collapsed,
            "a local list hid a required account notice");
    }

    private static async Task FrontendLocalViews()
    {
        using var f = new PreloadIntegrationFixture("front-local", signedIn: false);
        var w = f.Window;
        var count = Control<TextBlock>(w, "CountText");
        var title = Control<TextBlock>(w, "EmptyTitle");
        var filter = Control<TextBox>(w, "FilterBox");
        PaInvoke(w, "ShowQueue");
        var hint = Control<Border>(w, "LoginPanel");
        Assert(title.Text == "Очередь пуста" && filter.IsEnabled && !count.Text.Contains("аккаунта")
            && hint.Visibility == Visibility.Collapsed && Control<Button>(w, "LoginButton").IsVisible,
            "signed-out queue shows favorites");
        f.Queue.SetItemsAt([f.Local("one"), f.Local("two")], 0);
        PaInvoke(w, "ShowQueue");
        Assert(count.Text.StartsWith("2 из 2", StringComparison.Ordinal), "wrong signed-out count");
        filter.Text = "two";
        await Until(() => Control<ListView>(w, "TracksList").Items.Count == 1);
        Assert(count.Text.StartsWith("Найдено 1", StringComparison.Ordinal), "local queue search ignored");
        PaInvoke(w, "History_Click", w, new RoutedEventArgs());
        Assert(filter.IsEnabled && title.Text == "История очереди пуста" && !count.Text.Contains("аккаунта"), "wrong history");
        PaInvoke(w, "SetSection", "offline-playlist-detail", "Скачанный плейлист");
        PaInvoke(w, "ShowRows", (object)Array.Empty<TrackRow>());
        Assert(!count.Text.Contains("аккаунта") && title.Text == "В плейлисте пока нет треков"
            && hint.Visibility == Visibility.Collapsed, "offline playlist shows favorites");
        PaInvoke(w, "SetSection", "favorites", "Мне нравится");
        Assert(hint.Visibility == Visibility.Visible, "returning to favorites lost the login hint");
    }

    private static async Task FrontendRefreshedRow()
    {
        using var f = new PreloadIntegrationFixture("front-refresh", signedIn: false);
        await f.Save(f.Row("one", false));
        await f.Save(f.Row("two", false));
        await Call(f.Window, "ShowOffline");
        var list = Control<ListView>(f.Window, "TracksList");
        foreach (var replace in new[] { true, false })
        {
            var pressed = (TrackRow)list.Items[0];
            var rows = f.Library.Tracks().OrderBy(row => row.Id == pressed.Id ? 0 : 1).ToArray();
            if (replace) Array.Reverse(rows);
            Assert(!ReferenceEquals(pressed, rows[0]) && (pressed.Id != rows[0].Id) == replace, "invalid passive refresh");
            using var hold = await Large015IndexHold.Acquire(f.Library);
            var command = Call(f.Window, "ActivateTrackRowAsync", 0);
            PaInvoke(f.Window, "RefreshOfflineRows", rows, false);
            Assert(hold.IsHeld && !command.IsCompleted && !f.Player.HasSource, "offline input blocked the refresh");
            hold.Release();
            await command.WaitAsync(TimeSpan.FromSeconds(8));
            Assert(!hold.TimedOut && (replace ? !f.Player.HasSource : f.Player.IsPlaying
                && f.Player.SourceLocalPath == pressed.LocalPath && ReferenceEquals(f.Queue.Current, rows[0])),
                "activation ignored the exact file or selected a different row after refresh");
        }
    }

    private static async Task FrontendWaveInput()
    {
        using var f = new TwFixture("front-input");
        var window = f.Window;
        using var hold = await Large015IndexHold.Acquire(SaField<OfflineLibrary>(window, "_offline"));
        var start = Call(window, "OpenTrackWaveAsync", TwSeed("1234", "Волна", true));
        await Until(() => SaField<Task?>(window, "_playbackIndexPreparation") is { IsCompleted: false });
        var pending = SaField<Task>(window, "_playbackIndexPreparation");
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && !start.IsCompleted && f.Seeds.Count == 1 && !f.Player.HasSource, "Wave startup held the dispatcher");
        window.SignOut();
        Assert(hold.IsHeld, "sign-out blocked behind pending Wave lookup");
        hold.Release();
        await Task.WhenAll(pending, start).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!hold.TimedOut && !f.Player.HasSource && f.Feedback.Count == 0
            && SaField<RadioBatch?>(window, "_waveBatch") is null, "a cancelled station was published");
    }

    private static async Task FrontendTransportOrder()
    {
        foreach (var rowLast in new[] { true, false })
        {
            using var f = new PreloadIntegrationFixture("front-order-" + rowLast, signedIn: false);
            var w = f.Window;
            await f.Play(f.Local("current"), f.Local("next"), f.Local("row"));
            PaInvoke(w, "ShowQueue");
            await PreloadAwaitPrepared(w);
            if (rowLast)
            {
                EpOpen(w);
                EpInvoke(w, "SetExpandedQueueVisible", true, false);
            }
            Task Row() => rowLast ? Call(w, "PlayExpandedQueueRowAsync", SaField<Array>(w, "_expandedQueueRows").GetValue(2)!)
                : Call(w, "ActivateTrackRowAsync", 2);
            Task Next() => Call(w, "AdvanceAsync", 1, false);
            using var hold = await Large015IndexHold.Acquire(f.Library);
            var a = rowLast ? Next() : Row();
            var b = rowLast ? Row() : Next();
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && !b.IsCompleted && f.Queue.CurrentIndex == 0, "mixed commands blocked input");
            hold.Release();
            await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(8));
            Assert(!hold.TimedOut && f.Player.IsPlaying && f.Queue.CurrentIndex == (rowLast ? 2 : 1)
                && f.Player.SourceLocalPath == f.Queue.Current!.LocalPath, "an older input overrode the latest command");
        }
    }

    private static async Task FrontendTrackInput()
    {
        using var f = new PreloadIntegrationFixture("front-rows", signedIn: false);
        var one = f.Row("first", false);
        var two = f.Row("second", false);
        await f.Save(one);
        await f.Save(two);
        SaInvoke(f.Window, "SetSection", "album-detail", "Альбом");
        SaInvoke(f.Window, "ShowRows", (object)new[] { one, two });
        await Large015Complete(Large015Pending(f.Window));
        Assert(one.CanPlay && two.CanPlay, "missing saved tracks");
        var opens = new List<TrackRow>();
        var title = Control<TextBlock>(f.Window, "TrackTitle");
        var change = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
        void Changed(object? sender, EventArgs args)
        {
            if (SaField<TrackRow?>(f.Window, "_current") is { } current) opens.Add(current);
        }
        change.AddValueChanged(title, Changed);
        try
        {
            using var hold = await Large015IndexHold.Acquire(f.Library);
            var first = Call(f.Window, "ActivateTrackRowAsync", 0);
            var last = Call(f.Window, "ActivateTrackRowAsync", 1);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && !last.IsCompleted && !f.Player.HasSource && opens.Count == 0,
                "WPF blocked on a busy library or changed playback before the probe");
            hold.Release();
            await Task.WhenAll(first, last).WaitAsync(TimeSpan.FromSeconds(8));
            Assert(!hold.TimedOut && f.Player.IsPlaying && ReferenceEquals(f.Queue.Current, two)
                && opens.SequenceEqual([two]) && f.ResolveCalls == 0 && f.MediaCalls == 0, "stale row won the click race");

            using var blocked = await Large015IndexHold.Acquire(f.Library);
            var late = Call(f.Window, "ActivateTrackRowAsync", 0);
            f.Window.SignOut();
            Assert(blocked.IsHeld && f.Queue.Items.Count == 0, "sign-out waited for the selection probe");
            blocked.Release();
            await late.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!f.Player.HasSource && f.Queue.Items.Count == 0 && !opens.Contains(one), "late row revived a signed-out player");
        }
        finally { change.RemoveValueChanged(title, Changed); }
    }

    private static async Task FrontendNextInput()
    {
        using var f = new PreloadIntegrationFixture("front-next", signedIn: false);
        var next = f.Row("next", false);
        await f.Save(next);
        PreloadInvoke(f.Window, "ApplyOfflineStates", (object)new[] { next });
        Assert(next.IsDownloaded && next.CanPlayInQueue, "the offline-only occurrence is not yet eligible for preloading");
        await f.Play(f.Local("first"), next);
        await PreloadAwaitPrepared(f.Window);
        var slot = PreloadSlot(f.Player, "_prepared");
        using var hold = await Large015IndexHold.Acquire(f.Library);
        var command = Call(f.Window, "AdvanceAsync", 1, false);
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && !command.IsCompleted && f.Player.IsPlaying && f.Queue.CurrentIndex == 0,
            "Next blocked the window or replaced the playing source during a busy read");
        hold.Release();
        await command.WaitAsync(TimeSpan.FromSeconds(8));
        Assert(f.Player.IsPlaying && f.Queue.CurrentIndex == 1 && !hold.TimedOut && slot is not null
            && ReferenceEquals(slot, PreloadSlot(f.Player, "_current")), "Next lost its prepared occurrence");
    }

    private static Task FrontendQueueSnapshot()
    {
        static bool Accepts(string id, string request, string text = "Трек") => DownloadQueueStore.CanAdmit("fixture",
            [new DownloadEntry(new TrackRow { Id = id, RequestId = request, Title = text, Available = true })],
            "Скачивание", AudioQuality.Excellent, false, false, null);
        var key = new string('a', 510) + "-_";
        var title = new string('я', 4096);
        Assert(Accepts(key, key + ":" + key, title) && Accepts("1", "1")
            && !Accepts(key + "a", key + "a") && !Accepts("1", "1:" + key + "a")
            && !Accepts("1", "1:") && !Accepts("1", "1:а") && !Accepts("1", "2:1")
            && !Accepts("1", "1:2:3") && !Accepts("1", "1", title + "я") && !Accepts("1", "1", "a\u0085b"),
            "large queue admission changed the accepted IDs, editions or text");

        ArtistReference[] artists = [new("17", "Группа")];
        var row = new TrackRow { Id = "1", RequestId = "1", Artists = artists, Available = true,
            CoverUri = "https://avatars.yandex.net/get-music-content/1/repeated/%%" };
        var queue = new DownloadQueueState();
        queue.Replace([row], "Скачивание");
        var playlist = new PlaylistDetails("fixture", "23", "Плейлист", "", 1, [row, row]);
        var saved = DownloadQueueStore.Capture("fixture", queue, AudioQuality.Excellent, false, playlist);
        artists[0] = new("99", "Изменено");
        Assert(saved.Entries.Single().Track.Artists.Single().Id == "17"
            && saved.Playlist?.Occurrences is { Count: 2 } covers && covers.All(item => item.CoverUri == row.CoverUri)
            && covers.Select(item => item.Position).SequenceEqual([0, 1]), "artist list or first repeat was not preserved");
        return Task.CompletedTask;
    }

    private static async Task FrontendOfflineNavigation()
    {
        var ui = Environment.CurrentManagedThreadId;
        var armed = 0;
        var timedOut = false;
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        using var f = new DownloadCenterFixture("front-nav", 1, beforeRecoveryProbeForChecks: () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            entered.TrySetResult(Environment.CurrentManagedThreadId);
            if (Environment.CurrentManagedThreadId != ui) timedOut = !release.Wait(TimeSpan.FromSeconds(10));
        });
        var w = f.Window;
        Volatile.Write(ref armed, 1);
        var opening = Call(w, "ShowOffline");
        try
        {
            Assert(await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)) != ui, "recovery held the dispatcher");
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(!opening.IsCompleted && !timedOut, "the probe did not stay active during input");
            SaInvoke(w, "SetSection", "albums", "Альбомы");
            Assert(SaField<string>(w, "_section") == "albums" && !timedOut, "navigation blocked behind a recovery probe");
        }
        finally { release.Set(); }
        await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!timedOut && SaField<string>(w, "_section") == "albums", "stale offline page replaced the user's selection");
        await Call(w, "ShowOffline").WaitAsync(TimeSpan.FromSeconds(5));
        Assert(SaField<string>(w, "_section") == "offline", "next offline navigation was lost");
    }

    private static async Task FrontendDownloadStorage()
    {
        var ui = Environment.CurrentManagedThreadId;
        var record = false;
        var probes = 0;
        var onUi = 0;
        // One worker keeps the gates uncontended so all four probes run.
        using var f = new DownloadCenterFixture("front-io", 1, beforeRecoveryProbeForChecks: () =>
        {
            if (!Volatile.Read(ref record)) return;
            Interlocked.Increment(ref probes);
            if (Environment.CurrentManagedThreadId == ui) Interlocked.Increment(ref onUi);
        });
        var tracks = new[] { DcTrack("front-a"), DcTrack("front-b") };
        var playlist = new PlaylistDetails("fixture", "23", "Тестовый плейлист", "", 1, tracks);
        Volatile.Write(ref record, true);
        await Call(f.Window, "StartDownloadBatchAsync", tracks, "Скачивание", playlist, false)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Volatile.Write(ref record, false);
        Assert(probes >= 4 && onUi == 0 && f.Library.Read().Count == 2 && f.Library.GetPlaylists().Count == 1
            && f.Queue.Entries.All(item => item.State == DownloadEntryState.Completed),
            $"expected background preflight, playlist and audio writes, probes={probes} UI={onUi}");
    }

    private static async Task FrontendConcurrentBadges()
    {
        using var f = await Large015Fixture.Create("front-marks", 12);
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        var first = Call(f.Window, "RefreshSavedOfflineMarksAsync", f.Rows[0].Id);
        FcSet(f.Window, "_offlineSaveRevision", 1);
        var second = Call(f.Window, "RefreshSavedOfflineMarksAsync", f.Rows[1].Id);
        Assert(hold.IsHeld && !first.IsCompleted && !second.IsCompleted, "a transfer waited on the UI");
        hold.Release();
        await Large015Complete([first, second]);
        Assert(f.Rows.Take(2).All(r => r.IsDownloaded) && f.Rows.Skip(2).All(r => !r.IsDownloaded),
            "one transfer suppressed the other track's badge until the end of the batch");
    }

    private static async Task FrontendBusySignOut()
    {
        using var f = await Large015Fixture.Create("front-signout", 14);
        var w = f.Window;
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        SaInvoke(w, "Favorites_Click", w, new RoutedEventArgs());
        var original = Large015Pending(w);
        Assert(original.Length == 2 && original.All(t => !t.IsCompleted), "did not hold the signed-in scans");
        w.SignOut();
        await Dispatcher.Yield(DispatcherPriority.Input);
        var after = Large015Pending(w);
        var hasPending = SaField<object?>(w, "_playlistStatusPending") is not null;
        Assert(hold.IsHeld, "sign-out waited for storage");
        hold.Release();
        await Large015Complete(original.Concat(after));
        Assert(!hasPending && SaField<object?>(w, "_playlistStatusCache") is null
            && SaField<Session?>(w, "_session") is null && f.List.Items.Count == 0
            && Control<TextBlock>(w, "PlaylistDownloadText").Text == ""
            && Control<Button>(w, "DownloadPlaylistButton").Visibility == Visibility.Collapsed && f.Requests == 0,
            "a signed-out favorites lookup populated the status cache or controls");
    }

    private static async Task FrontendPreloadResponse()
    {
        foreach (var cancel in new[] { true, false })
        {
            using var f = new PreloadIntegrationFixture("front-preload-response-" + cancel);
            var w = f.Window;
            f.BlockResolve();
            var next = f.Row("waiting");
            await f.Play(f.Local("playing"), next);
            await f.ResolveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var request = SaField<Task>(w, "_preloadTask");
            using var hold = await Large015IndexHold.Acquire(f.Library);
            f.ReleaseResolve();
            await Until(() => SaField<Task?>(w, "_playbackIndexPreparation") is { IsCompleted: false }
                || request.IsCompleted || !hold.IsHeld);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert(hold.IsHeld && !request.IsCompleted && f.Player.IsPlaying && f.MediaCalls == 0,
                "the response blocked WPF on the second lookup or prepared an unverified source");
            var index = SaField<Task>(w, "_playbackIndexPreparation");
            if (cancel)
            {
                w.SignOut();
                await request.WaitAsync(TimeSpan.FromSeconds(3));
                Assert(hold.IsHeld && !f.Player.HasSource, "the preload kept sign-out waiting for storage");
            }
            hold.Release();
            await Task.WhenAll(index, request).WaitAsync(TimeSpan.FromSeconds(8));
            if (cancel) Assert(!f.Player.HasPrepared && f.MediaCalls == 0, "the canceled response reopened a source");
            else
            {
                await PreloadAwaitPrepared(w);
                Assert(ReferenceEquals(PreloadPreparedTrack(w), next) && f.ResolveCalls == 1 && f.MediaCalls == 1,
                    "the delayed response downloaded twice or prepared a stale track");
            }
        }
    }

    private static async Task FrontendQualityLookup()
    {
        using var f = new PreloadIntegrationFixture("front-quality-lookup");
        var row = f.Row("saved");
        var saved = await f.Save(row);
        using var cts = new CancellationTokenSource();
        using var hold = await Large015IndexHold.Acquire(f.Library);
        var probe = Call(f.Window, "TryResolveOfflineUpgradeAsync", row, f.Library.ResolvePath(saved.FileName),
            AudioQuality.Excellent, cts.Token);
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && !probe.IsCompleted && f.ResolveCalls == 0, "optional quality check blocked WPF or contacted the API");
        cts.Cancel();
        hold.Release();
        try { await probe.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        Assert(probe.IsCanceled && !hold.TimedOut && f.ResolveCalls == 0 && f.MediaCalls == 0, "canceled quality check continued to a stream");
    }

    private static async Task FrontendPreload()
    {
        using var f = new PreloadIntegrationFixture("front-preload");
        var current = f.Local("playing");
        var stale = f.Row("obsolete");
        var next = f.Row("current");
        await f.Save(next);
        await f.Play(current);
        using var hold = await Large015IndexHold.Acquire(f.Library);
        f.Queue.SetItems([current, stale], current);
        SaInvoke(f.Window, "UpdateControls");
        var pending = SaField<Task>(f.Window, "_preloadTask");
        for (var i = 0; i < 10; i++) SaInvoke(f.Window, "UpdateControls");
        Assert(hold.IsHeld && !pending.IsCompleted && ReferenceEquals(pending, SaField<Task>(f.Window, "_preloadTask")),
            "controls waited on storage or created competing lookups");
        f.Queue.SetItems([current, next], current);
        SaInvoke(f.Window, "UpdateControls");
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && !ReferenceEquals(pending, SaField<Task>(f.Window, "_preloadTask"))
            && f.Player.IsPlaying && f.ResolveCalls == 0, "a superseded probe blocked input or started a stream");
        hold.Release();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await PreloadAwaitPrepared(f.Window);
        Assert(ReferenceEquals(PreloadPreparedTrack(f.Window), next) && next.IsDownloaded && !stale.IsDownloaded
            && !hold.TimedOut && f.ResolveCalls == 0 && f.MediaCalls == 0, "wrong queue occurrence won the preload race");
    }

    private static async Task FrontendArtwork()
    {
        const string source = "https://avatars.yandex.net/get-music-content/1/repeated/%%";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pixels = HomeArtworkPng(System.Windows.Media.Colors.CadetBlue);
        using var cache = new ArtworkCache(Path.Combine(_directory, "front-artwork"), new FakeHandler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return HomeArtworkResponse(pixels);
        }));
        var previous = Artwork.Cache;
        var image = new Image();
        var window = new Window { Left = -16000, Width = 200, Height = 200, ShowActivated = false,
            ShowInTaskbar = false, Content = image };
        var sourceProperty = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image))!;
        var changes = 0;
        void Changed(object? sender, EventArgs args) => changes++;
        sourceProperty.AddValueChanged(image, Changed);
        Artwork.Cache = cache;
        try
        {
            window.Show();
            Artwork.SetSourceUri(image, source);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 10; i++) image.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            release.SetResult();
            await Until(() => Artwork.GetLoadStatus(image) == ArtworkLoadStatus.Ready);
            image.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert(calls == 1 && changes == 1 && image.Source is not null, "duplicate load interrupted the request or blanked its bitmap");
            Artwork.SetPixelSize(image, 512);
            await Until(() => calls == 2 && Artwork.GetLoadStatus(image) == ArtworkLoadStatus.Ready);
            image.Visibility = Visibility.Collapsed;
            Assert(image.Source is null, "a recycled hidden image kept its bitmap");
            Artwork.SetSourceUri(image, null);
            image.Visibility = Visibility.Visible;
            Assert(image.Source is null && Artwork.GetLoadStatus(image) == ArtworkLoadStatus.None, "old artwork leaked to another row");
        }
        finally
        {
            release.TrySetResult();
            sourceProperty.RemoveValueChanged(image, Changed);
            window.Close();
            Artwork.Cache = previous;
        }
    }

    private static async Task FrontendBusyIndex()
    {
        using var f = await Large015Fixture.Create("front-busy", 12);
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        SaInvoke(f.Window, "Favorites_Click", f.Window, new RoutedEventArgs());
        var pending = Large015Pending(f.Window);
        await Dispatcher.Yield(DispatcherPriority.Input);
        Assert(hold.IsHeld && pending.Length == 2 && pending.All(t => !t.IsCompleted)
            && f.List.Items.Count == f.Rows.Length, "opening a short list waited on storage");
        hold.Release();
        await Large015Complete(pending);
        Assert(f.Rows.Count(row => row.IsDownloaded) == 2
            && Control<TextBlock>(f.Window, "PlaylistDownloadText").Text == "Скачано 2 из 12"
            && !hold.TimedOut && f.Requests == 0, "deferred status was not published");
    }

    private static async Task FrontendLargeIndex()
    {
        using var f = await Large015Fixture.Create("front-changed", 4);
        _ = f.Offline.Read();
        var path = Path.Combine(f.Offline.DirectoryPath, "library.index.json");
        await File.AppendAllTextAsync(path, new string(' ', 300 * 1024));
        SaInvoke(f.Window, "SetSection", "album-detail", "Альбом");
        SaInvoke(f.Window, "ShowRows", (object)f.Rows[..1]);
        var pending = Large015Pending(f.Window);
        Assert(pending.Length > 0 && !f.Rows[0].IsDownloaded, "a short view reparsed the entire changed index synchronously");
        await Large015Complete(pending);
        Assert(f.Rows[0].IsDownloaded && f.Requests == 0, "first row missed the deferred lookup");
        await File.WriteAllTextAsync(path, "[]" + new string(' ', 300 * 1024));
        SaInvoke(f.Window, "ShowRows", (object)f.Rows[..1]);
        await Large015Complete(Large015Pending(f.Window));
        Assert(!f.Rows[0].IsDownloaded, "previously cached badge survived an external edit");
    }

    private static async Task FrontendCatalogPages()
    {
        using var f = await Large015Fixture.Create("front-search", 520);
        var w = f.Window;
        SaInvoke(w, "SetSection", "search", "Поиск");
        var cards = f.Rows.Select((r, i) => new CatalogItem(r.Id, i % 2 == 0 || i == 1 ? "track" : "album",
            r.Title, r.Artist, Track: i % 2 == 0 || i == 1 ? r : null)).ToArray();
        var catalog = Control<ListBox>(w, "CatalogList");
        var changes = 0;
        ((INotifyCollectionChanged)SaField<object>(w, "_catalogItems")).CollectionChanged += (_, _) => changes++;
        using var hold = await Large015IndexHold.Acquire(f.Offline);
        SaInvoke(w, "ShowCatalogItems", cards.Where(c => c != cards[1]).ToArray(), false);
        SortChoose(w, ListSortField.Title);
        catalog.SelectedItem = cards[0];
        var first = Large015Pending(w);
        SaInvoke(w, "ShowCatalogItems", new[] { cards[1] }, true);
        Assert(hold.IsHeld && changes == 2 && catalog.Items.Count == cards.Length
            && ReferenceEquals(catalog.SelectedItem, cards[0]), "page append lost selection, stalled or published row-by-row");
        hold.Release();
        await Large015Complete(first.Concat(Large015Pending(w)));
        Assert(f.Rows.Take(2).All(row => row.IsDownloaded) && !hold.TimedOut && f.Requests == 0,
            "page append canceled the only scan for earlier tracks");
    }

    private static async Task FrontendBack()
    {
        using var f = await Large015Fixture.Create("front-back", 215);
        var w = f.Window;
        var filter = Control<TextBox>(w, "FilterBox");
        var timer = SaField<DispatcherTimer>(w, "_filterTimer");
        foreach (var playlist in new[] { false, true })
        {
            if (playlist) SaInvoke(w, "ShowPlaylist", new PlaylistDetails("test", "12", "Плейлист", "", 1, f.Rows));
            else
            {
                SaInvoke(w, "SetSection", "album-detail", "Альбом");
                SaInvoke(w, "ShowRows", (object)f.Rows);
            }
            filter.Text = "  фильтр-метка ";
            await Large015Until(() => f.List.Items.Count == 2);
            f.List.SelectedIndex = 1;
            var saved = PaInvoke(w, "CaptureBrowseView")!;
            filter.Text = "другой запрос";
            SaInvoke(w, "SetSection", "albums", "Альбомы");
            Assert(!timer.IsEnabled, "obsolete filter was still scheduled after navigation");
            SaInvoke(w, "RestoreBrowseView", saved, false);
            Assert(!timer.IsEnabled && f.List.Items.Count == 2 && filter.Text == "  фильтр-метка "
                && ReferenceEquals(f.List.SelectedItem, f.Rows[197]), "filter/selection restored against unfiltered rows");
            filter.Text = "другой запрос";
            filter.Text = "фильтр-метка";
            Assert(!timer.IsEnabled, "undoing pending input still refreshed the view");
        }
        Assert(f.Requests == 0, "history used the network");
    }

    private static async Task FrontendSelection()
    {
        using var f = await Large015Fixture.Create("front-selection", 2400);
        var w = f.Window;
        var playlist = new PlaylistDetails("test", "12", "Плейлист", "", 1, f.Rows);
        SaInvoke(w, "ShowPlaylist", playlist);
        f.List.SelectAll();
        var events = 0;
        f.List.SelectionChanged += (_, _) => events++;
        var updated = f.Rows.Select(r => r.CopyForQueueOccurrence()).ToArray();
        SaInvoke(w, "ShowPlaylist", playlist with { Tracks = updated, Revision = 2 });
        Assert(events <= 3 && f.List.SelectedItems.Cast<TrackRow>().SequenceEqual(updated),
            "playlist selection caused a per-row event or lost its order");
        f.List.UnselectAll();
        SortChoose(w, ListSortField.Title);
        var chosen = new[] { updated[125], updated[12], updated[450] };
        SaInvoke(w, "RestoreOrderedTrackSelection", (object)chosen);
        Assert(f.List.SelectedItems.Cast<TrackRow>().SequenceEqual(chosen) && ReferenceEquals(f.List.SelectedItem, chosen[0]),
            "bulk selection changed the primary row or user order");
        f.List.UnselectAll();
        var queue = SaField<PlaybackQueue>(w, "_playbackQueue");
        queue.SetItemsAt(f.Rows, 129);
        SaInvoke(w, "ShowQueue");
        f.List.UnselectAll();
        var expected = Enumerable.Range(0, f.Rows.Length).Where(i => i % 2 == 0).ToArray();
        events = 0;
        SaInvoke(w, "RestoreQueueSelection", (object)expected.Select(queue.OccurrenceTokenAt).ToArray());
        Assert(events == 1 && f.List.SelectedItems.Cast<TrackRow>().SequenceEqual(expected.Select(i => f.Rows[i]))
            && queue.Current == f.Rows[129], "queue selection changed current occurrence or generated per-row events");
        await Large015Complete(Large015Pending(w));
    }

    private static async Task FrontendDownloads()
    {
        using var f = await Large015Fixture.Create("front-downloads", 1200);
        var q = SaField<DownloadQueueState>(f.Window, "_downloadQueue");
        var changes = 0;
        q.Entries.CollectionChanged += (_, _) => changes++;
        q.Replace(f.Rows[..400], "Скачивание");
        var first = q.Entries[0];
        var list = new ListView { ItemsSource = q.Entries, SelectedItem = first };
        q.AppendAutomaticFavorites(f.Rows[400..], AudioQuality.Excellent);
        Assert(changes == 2 && q.Entries.Count == f.Rows.Length && ReferenceEquals(list.SelectedItem, first),
            "download batches lost selection or published per-track changes");
        Assert(q.DiscardUnstartedAutomaticFavorites() && changes == 3 && q.Entries.Count == 400
            && ReferenceEquals(list.SelectedItem, first), "discard disrupted the manual entries");
        var notifications = 0;
        q.StateChanged += () => notifications++;
        first.Begin();
        Assert(notifications > 0, "retained entry no longer notifies the queue");
        first.Progress(new(1, null));
        notifications = 0;
        var changesToPercent = 0;
        first.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(DownloadEntry.Percent)) changesToPercent++; };
        using var operation = new CompactDownloadOperation([first], null, 1, () => { });
        first.Progress(new(32, 64));
        first.Progress(new(32, 64));
        Assert(notifications == 0 && changesToPercent == 1 && !first.Indeterminate && operation.Percent == 50,
            "byte-only progress rewrote a checkpoint, missed the ring or rebound identical values");
        first.SetState(DownloadEntryState.Paused);
        Assert(notifications > 0 && operation.Paused == 1, "pause did not publish persistent state and terminal counts");
        q.Replace(f.Rows[1..3], "Ещё");
        notifications = 0;
        first.Complete(64);
        Assert(notifications == 0 && list.SelectedItem is null, "detached entry still affected the new queue");
    }
}
