using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using YMusic.Native;

internal static partial class Program
{
    private static async Task CheckResourceUsage()
    {
        await Run("ResourceUsage: periodic captures reuse only owned immutable metadata", ResourceCheckpoint);
        await Run("ResourceUsage: exact checkpoint byte limit, rejected oversize and short replacement", ResourceCheckpointSize);
        await Run("ResourceUsage: bounded JSON preserves exact bytes across writes and partial final spans", ResourceJson);
        await Run("ResourceUsage: duplicate positions, history snapshots and priority order across batch edits", ResourceQueue);
        await Run("ResourceUsage: multi-block library and playlist checks never trust a timestamp", ResourceIndexes);
        await Run("ResourceUsage: favorite artwork, artist isolation and exact collection readback across accounts", ResourceFavorites);
        await Run("ResourceUsage: fragmented headers, trailing data and exact header limit", ResourceRequests);
        await Run("ResourceUsage: simultaneous reads across a short final block and exact progress", ResourceStream);
        await Run("ResourceUsage: artwork with unknown, matching, short and excessive lengths", ResourceImages);
        await Run("ResourceUsage: meter handles split stereo frames and resets across pooled buffers", ResourceLevels);
        await Run("ResourceUsage: minimizing suspends only the hidden playhead and keeps its native position", ResourceTimelines);
        await Run("ResourceUsage: mini progress retains the like icon, accent and accessible state", ResourceMini);
    }

    private static async Task ResourceCheckpoint()
    {
        var directory = PaDirectory("resource-checkpoint");
        var store = new PlaybackStateStore(directory);
        ArtistReference[] artists = [new("7", "First")];
        var row = new TrackRow { Id = "100", RequestId = "100:2", AlbumId = "2", Artists = artists,
            Artist = "First", PrimaryArtistName = "First", IsOfflineLibraryRow = true,
            LocalSourceRequestId = "100:2", LocalSourceBitrate = 192, LocalSourceCodec = "mp3",
            RestoredLocalSha256 = new string('a', 64), DurationMs = 100000 };
        var queue = PaQueue(Enumerable.Repeat(row, 520), 507);
        PlaybackSnapshot Capture(string uid = "12345") => PlaybackStateStore.Capture(uid, queue, 16);
        var initial = Capture();
        await store.SaveInBackgroundAsync(initial);
        var shortQueue = PaQueue([row, row], 1);
        var small = PlaybackStateStore.Capture("12345", shortQueue, 5);
        Assert(ReferenceEquals(small.Tracks, PlaybackStateStore.Capture("12345", shortQueue, 6).Tracks),
            "a short queue rebuilt metadata on a position-only change");
        shortQueue.Enqueue(PaRow("101"));
        Assert(PlaybackStateStore.Capture("12345", shortQueue, 7).Tracks.Count == 3 && small.Tracks.Count == 2,
            "extending a short queue changed an earlier snapshot");
        row.IsLiked = true;
        row.DownloadedPath = "fixture-only";
        queue.SelectAt(62);
        var moved = Capture();
        Assert(ReferenceEquals(initial.Tracks, moved.Tracks) && moved.CurrentIndex == 62 && initial.CurrentIndex == 507,
            "cursor or badge changes rebuilt immutable tracks or changed an old occurrence");
        Assert(!ReferenceEquals(initial.Tracks, Capture("12346").Tracks), "an account switch reused another owner's capture");
        var previous = Capture();
        Assert(row.SetMissingArtwork(PaCover), "fixture artwork rejected");
        var covered = Capture();
        Assert(covered.Tracks.All(t => t.CoverUri == PaCover) && previous.Tracks.All(t => t.CoverUri is null),
            "restored artwork stale or written into a previous snapshot");
        artists[0] = new("8", "Second");
        var changed = Capture();
        Assert(changed.Tracks[0].Artists[0].Id == "8" && changed.Tracks[0].PrimaryArtistName == "First"
            && initial.Tracks[0].Artists[0].Id == "7" && initial.Tracks[0].PrimaryArtistName is null,
            "artist list was aliased or no longer matched the saved primary name");
        row.OpenedLocalVariant = new("100:5", "mp3", 320, 315, new string('b', 64));
        var selected = Capture();
        row.OpenedLocalVariant = null;
        var restored = Capture();
        Assert(selected.Tracks[0] is { LocalSourceRequestId: "100:5", LocalSourceConfirmedBitrate: 315, ExpectedLocalSourceSha256: null }
            && restored.Tracks[0].LocalSourceRequestId == "100:2" && restored.Tracks[0].ExpectedLocalSourceSha256 == row.RestoredLocalSha256,
            "opened or restored variant was lost");
        await store.SaveInBackgroundAsync(selected);
        artists[0] = new("9", "broken\nname");
        await Throws<JsonException>(() => Task.FromResult(Capture()));
        Assert(store.Load("12345")?.Tracks[0].LocalSourceSha256 == new string('b', 64), "invalid mutation replaced the saved checkpoint");
    }

    private static async Task ResourceCheckpointSize()
    {
        var directory = PaDirectory("resource-limit");
        var store = new PlaybackStateStore(directory);
        var path = Path.Combine(directory, PlaybackStateStore.FileName);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var value = PlaybackStateStore.Capture("12345", PaQueue([PaRow("21")], 0), 10);
        var track = value.Tracks[0] with { Title = new string('x', 4096) };
        var rowSize = JsonSerializer.SerializeToUtf8Bytes(track, options).Length + 1;
        var room = PlaybackStateStore.MaximumBytes - JsonSerializer.SerializeToUtf8Bytes(value with { Tracks = Array.Empty<PlaybackTrackState>() }, options).Length + 1;
        var tracks = Enumerable.Repeat(track, (room + rowSize - 1) / rowSize).ToArray();
        var padding = tracks.Length * rowSize - room;
        // Spread the unused bytes across two rows to leave space for the one-byte overflow.
        tracks[0] = track with { Title = new string('x', 4096 - (padding + 1) / 2) };
        tracks[1] = track with { Title = new string('x', 4096 - padding / 2) };
        var full = value with { Tracks = tracks };
        var expected = JsonSerializer.SerializeToUtf8Bytes(full, options);
        Assert(expected.Length == PlaybackStateStore.MaximumBytes, "fixture did not reach the exact byte limit");
        await store.SaveInBackgroundAsync(full);
        await store.SaveInBackgroundAsync(full);
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected), "exact-limit save changed serialized data");
        tracks[0] = tracks[0] with { Album = tracks[0].Album + "x" };
        await Throws<JsonException>(() => store.SaveInBackgroundAsync(full));
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected), "an extra byte replaced the last valid file");
        await store.SaveInBackgroundAsync(value);
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value, options)),
            "a shorter snapshot retained bytes from an older write");
    }

    private static async Task ResourceJson()
    {
        const int limit = 8192;
        using var buffer = new PooledJsonBuffer(limit, 0);
        var options = new JsonSerializerOptions { WriteIndented = true, IndentSize = 3, NewLine = "\n" };
        var title = new string('x', limit - 2);
        buffer.Write(title, options);
        Assert(buffer.Written.Length == limit && buffer.Written.Span.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(title, options)),
            "a writer size hint rejected an exactly fitting string");
        await Throws<JsonException>(() => { buffer.Write(title + "x", options); return Task.CompletedTask; });
        Assert(buffer.LimitExceeded, "overflow was not reported");
        var list = Enumerable.Range(1, 75).Select(i => new { id = i, name = $"Трек \"{i}\"" }).ToArray();
        buffer.Write(list, options);
        Assert(!buffer.LimitExceeded && buffer.Written.Span.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(list, options)),
            "Unicode, line breaks or indentation differed after a rejected write");
        buffer.Write(1, options);
        buffer.GetSpan(limit - 5)[..(limit - 5)].Fill(2);
        buffer.Advance(limit - 5);
        buffer.GetMemory(4096).Span[..4].Fill(3);
        buffer.Advance(4);
        Assert(buffer.Written.Length == limit && buffer.Written.Span[0] == '1' && buffer.Written.Span[^5] == 2
            && buffer.Written.Span[^4..].SequenceEqual(new byte[] { 3, 3, 3, 3 }), "the final partial span corrupted previous bytes");
    }

    private static Task ResourceQueue()
    {
        var shared = PaRow("701");
        var rows = Enumerable.Range(0, 3920).Select(i => i % 3 == 0 ? shared : PaRow((i + 2000).ToString())).ToArray();
        var queue = new PlaybackQueue(new Random(14));
        queue.RestoreItems(rows, 3003, true, RepeatMode.All, [10, 28, 39, 119]);
        var tokens = Enumerable.Range(0, rows.Length).Select(queue.OccurrenceTokenAt).ToArray();
        var first = queue.CurrentOccurrenceToken;
        var before = queue.History;
        queue.SelectAt(3009);
        var history = queue.History;
        queue.RemoveMany(Enumerable.Range(0, 1960).Select(i => i * 2));
        Assert(queue.CurrentIndex == 1504 && queue.CurrentOccurrenceToken == tokens[3009]
            && queue.CapturePlayNextIndices()!.SequenceEqual([19, 59]), "batch changed the wrong occurrence or priority indices");
        queue.Next();
        var at = queue.CurrentOccurrenceToken;
        Assert(at == tokens[39] && queue.UndoRemoval() && queue.CurrentOccurrenceToken == at && queue.CurrentIndex == 39
            && queue.CapturePlayNextIndices()!.SequenceEqual([10, 28, 119])
            && Enumerable.Range(0, rows.Length).Select(queue.OccurrenceTokenAt).SequenceEqual(tokens), "undo lost priorities or rewound");
        Assert(before.Count == 0 && history.Count == 1 && history[0] == shared && queue.History.Count == 2,
            "navigation mutated a published history snapshot");
        queue.MoveMany([10, 28, 39], 0);
        Assert(queue.CurrentIndex == 2 && queue.CurrentOccurrenceToken == at && queue.CapturePlayNextIndices()!.SequenceEqual([0, 1, 119]),
            "bulk move left stale occurrence positions");
        queue.RemoveMany([0, 1]);
        queue.Enqueue(PaRow("702"), playNext: true);
        queue.Move(0, 3);
        Assert(queue.UndoRemoval() && queue.CurrentIndex == 5 && queue.OccurrenceTokenAt(3) == tokens[10]
            && queue.OccurrenceTokenAt(4) == tokens[28] && queue.PeekNext()?.Id == "702" && queue.Items.Count == 3921,
            "undo overwrote later edits or lost a moved anchor");
        Assert(queue.Previous() == shared && queue.Previous() == shared && queue.CurrentOccurrenceToken == first
            && queue.Items[queue.CurrentIndex] == shared, "history no longer identified the exact duplicate");
        return Task.CompletedTask;
    }

    private static async Task ResourceIndexes()
    {
        var directory = PaDirectory("resource-index");
        var path = Path.Combine(directory, "library.index.json");
        var playlistPath = Path.Combine(directory, "playlists.index.json");
        var items = Enumerable.Range(1000, 512).Select(i => PaOffline(i.ToString(), $"local{i}.mp3", PaCover)).ToArray();
        var options = new JsonSerializerOptions { WriteIndented = true };
        var original = JsonSerializer.SerializeToUtf8Bytes(items, options);
        File.WriteAllBytes(path, original);
        using var lib = new OfflineLibrary(directory, new AudioBuffer(Path.Combine(directory, "buffer")));
        await lib.RecoverPendingAsync(default);
        var before = lib.Read();
        Assert(original.Length > 128 * 1024 && ReferenceEquals(before, lib.Read()), "multi-block fixture did not reuse the parsed index");
        static void Replace(string file, byte[] bytes)
        {
            var time = File.GetLastWriteTimeUtc(file);
            Assert(bytes.Length == new FileInfo(file).Length, "replacement did not preserve length");
            File.WriteAllBytes(file, bytes);
            File.SetLastWriteTimeUtc(file, time);
        }
        items[^1] = items[^1] with { Title = "Changed 1511" };
        var revised = JsonSerializer.SerializeToUtf8Bytes(items, options);
        Replace(path, revised);
        var after = lib.Read();
        Assert(before[^1].Title == "Indexed 1511" && after[^1].Title == "Changed 1511" && ReferenceEquals(after, lib.Read()),
            "same-size edit beyond the first block was not isolated");
        var corrupt = revised.ToArray();
        corrupt[corrupt.AsSpan().LastIndexOf("Changed"u8)] = 0xff;
        Replace(path, corrupt);
        await Throws<MusicException>(() => Task.FromResult(lib.Read()));
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(corrupt), "invalid UTF-8 was silently overwritten");
        foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
        {
            File.WriteAllText(path, Encoding.UTF8.GetString(revised), encoding);
            Assert(lib.Read()[^1].Title == "Changed 1511", "legacy encoding failed: " + encoding.WebName);
        }
        var rows = items.Select(i => PaRow(i.Id, PaCover)).ToArray();
        var saved = await lib.RememberPlaylistAsync(new PlaylistDetails("12345", "67", "Список", "", 1, rows), AudioQuality.Optimal, default);
        var playlistOptions = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var expected = JsonSerializer.SerializeToUtf8Bytes(new OfflinePlaylistIndex(1, [saved]), playlistOptions);
        Assert(expected.Length > 128 * 1024 && File.ReadAllBytes(playlistPath).AsSpan().SequenceEqual(expected),
            "playlist format or bytes changed after publication");
        var lists = lib.GetPlaylists();
        Assert(ReferenceEquals(lists, lib.GetPlaylists()), "unchanged playlist was reparsed");
        var offset = expected.AsSpan().LastIndexOf("Saved 1511"u8);
        Assert(offset > 128 * 1024, "missing final playlist row");
        expected[offset] = (byte)'W';
        Replace(playlistPath, expected);
        Assert(lists.Single().Tracks[^1].Title == "Saved 1511" && lib.GetPlaylists().Single().Tracks[^1].Title == "Waved 1511",
            "same-size playlist edit reused stale metadata");
    }

    private static async Task ResourceFavorites()
    {
        const string uid = "12345", other = "34567";
        var store = new FavoritesCacheStore(PaDirectory("resource-favorites"));
        var when = DateTimeOffset.UnixEpoch.AddDays(5);
        ArtistReference[] artists = [new("21", "First")];
        var rows = Enumerable.Range(0, 600).Select(i => new TrackRow
        {
            Id = (1000 + i).ToString(), RequestId = (1000 + i) + ":21", AlbumId = "21", Artists = artists,
            Artist = "First", Title = $"Песня {i}", Available = true, CoverUri = new string(PaCover.ToCharArray())
        }).ToArray();
        var frozen = FavoritesCacheStore.Capture(uid, rows, when);
        var expected = JsonSerializer.SerializeToUtf8Bytes(frozen, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var save = store.SaveRowsInBackgroundAsync(uid, rows, when);
        artists[0] = new("31", "Updated");
        await save;
        Assert(File.ReadAllBytes(store.FilePath(uid)).AsSpan().SequenceEqual(expected)
            && store.Load(uid)!.Tracks.All(t => t.Artists[0].Name == "First" && t.CoverUri == PaCover), "favorite metadata was aliased");
        await store.SaveRowsInBackgroundAsync(other, rows, when);
        Assert(store.Load(other)!.Tracks[0].Artists[0].Id == "31" && store.Load(uid)!.Tracks[0].Artists[0].Id == "21",
            "previous owner inherited a changed artist");
        await store.SaveRowsInBackgroundAsync(uid, rows, when);
        Assert(store.Load(uid)!.Tracks[^1].Artists[0].Id == "31", "same-time changed list skipped persistence");
        var safe = File.ReadAllBytes(store.FilePath(uid));
        var tracks = frozen.Tracks.ToArray();
        tracks[^1] = tracks[^1] with { CoverUri = PaCover + "?invalid" };
        await Throws<JsonException>(() => store.SaveInBackgroundAsync(frozen with { Tracks = tracks }));
        tracks[^1] = frozen.Tracks[^1] with { RequestId = "1001:21" };
        await Throws<JsonException>(() => store.SaveInBackgroundAsync(frozen with { Tracks = tracks }));
        Assert(File.ReadAllBytes(store.FilePath(uid)).AsSpan().SequenceEqual(safe), "invalid metadata overwrote a complete collection");
    }

    private static async Task ResourceRequests()
    {
        var data = new byte[ProgressiveAudio.ChunkBytes + 1];
        new Random(7).NextBytes(data);
        var requests = new ConcurrentBag<long>();
        using var buffer = new AudioBuffer(PaDirectory("resource-headers"),
            new FakeHandler((request, _) => Task.FromResult(ProgressiveResponse(request, data, requests))));
        using var input = await buffer.OpenPlaybackAsync(new AudioDescriptor(new Uri("https://s1.vlx.yandex.net/test.mp3"), "mp3", 192), default);
        Assert(input.Progressive && input.Uri.IsLoopback, "missing local reader");
        async Task<string> Send(string text, int split = 0)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, input.Uri.Port, timeout.Token);
            using var stream = client.GetStream();
            var bytes = Encoding.ASCII.GetBytes(text);
            if (split > 0)
            {
                await stream.WriteAsync(bytes.AsMemory(0, split), timeout.Token);
                await Task.Delay(10, timeout.Token);
            }
            await stream.WriteAsync(bytes.AsMemory(split), timeout.Token);
            using var result = new MemoryStream();
            await stream.CopyToAsync(result, timeout.Token);
            return Encoding.ASCII.GetString(result.ToArray());
        }
        var prefix = $"HEAD {input.Uri.AbsolutePath} HTTP/1.1\r\nHost: {input.Uri.Authority}\r\nRange: bytes=123-127\r\n";
        var header = prefix + "\r\n";
        for (var i = 1; i <= 3; i++)
        {
            var result = await Send(header + "ignored", header.Length - i);
            Assert(result.StartsWith("HTTP/1.1 206 ", StringComparison.Ordinal) && result.Contains("Content-Length: 5\r\n")
                && result.EndsWith("\r\n\r\n", StringComparison.Ordinal), "split HEAD did not end at the first delimiter");
        }
        string Padded(int length) => (prefix + "Padding: ").PadRight(length - 4, 'x') + "\r\n\r\n";
        Assert((await Send(Padded(16383))).StartsWith("HTTP/1.1 206 ", StringComparison.Ordinal)
            && (await Send(Padded(16384))).StartsWith("HTTP/1.1 431 ", StringComparison.Ordinal), "request header boundary drifted");
        Assert((await Send(prefix + $"Host: {input.Uri.Authority}\r\n\r\n")).StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal)
            && (await Send(prefix + "Range: bytes=0-1\r\n\r\n")).StartsWith("HTTP/1.1 416 ", StringComparison.Ordinal), "duplicate headers accepted");
        await input.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class ResourceProgress : IProgress<AudioProgress>
    {
        internal readonly ConcurrentBag<AudioProgress> Reports = new();
        public void Report(AudioProgress value) => Reports.Add(value);
    }

    private static async Task ResourceStream()
    {
        const int chunk = ProgressiveAudio.ChunkBytes;
        var data = new byte[chunk * 5 + 37];
        new Random(987).NextBytes(data);
        var requests = new ConcurrentBag<long>();
        var progress = new ResourceProgress();
        using var buffer = new AudioBuffer(PaDirectory("resource-stream"),
            new FakeHandler((request, _) => Task.FromResult(ProgressiveResponse(request, data, requests))));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var input = await buffer.OpenPlaybackAsync(new AudioDescriptor(new Uri("https://s1.vlx.yandex.net/test.mp3"), "mp3", 192), default, progress);
        var reads = new[] { (0, 70001), (chunk - 5, 55), (chunk * 2 - 123, chunk + 500), (chunk * 4 - 1, 222),
            (chunk * 5 - 10, 47), (chunk * 5, 37) };
        await Task.WhenAll(reads.Select(async range =>
        {
            var bytes = await ReadProgressiveFixtureRangeAsync(http, input, range.Item1, range.Item2);
            Assert(bytes.AsSpan().SequenceEqual(data.AsSpan(range.Item1, range.Item2)), "a range leaked stale or adjacent bytes");
        }));
        await input.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(requests.Order().SequenceEqual(Enumerable.Range(0, 6).Select(i => (long)i * chunk))
            && progress.Reports.All(r => r.Total == data.Length && r.Bytes <= data.Length)
            && progress.Reports.Count(r => r.Bytes == data.Length) == 1, "overlapping fetches or pooled capacity distorted progress");
        using var stream = File.Open(input.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var actual = new byte[data.Length];
        await stream.ReadExactlyAsync(actual);
        Assert(stream.Length == data.Length && actual.AsSpan().SequenceEqual(data), "sealed audio changed size or contents");
    }

    private static async Task ResourceImages()
    {
        var png = HomeArtworkPng(Colors.Gold);
        var directory = PaDirectory("resource-images");
        using var cache = new ArtworkCache(directory, new FakeHandler((request, _) =>
        {
            var response = HomeArtworkResponse(png);
            response.Content.Headers.ContentLength = request.RequestUri!.Segments[^1] switch
            {
                "short" => png.Length - 1, "long" => png.Length + 1, "unknown" => null, _ => png.Length
            };
            return Task.FromResult(response);
        }));
        const string source = "https://avatars.yandex.net/get-music-content/1/resources/";
        foreach (var mode in new[] { "short", "long" })
            Assert(await cache.GetAsync(source + mode, 256, default) is null, "a mismatched length reached the decoder");
        foreach (var mode in new[] { "complete", "unknown" })
            Assert(await cache.GetAsync(source + mode, 256, default) is { IsFrozen: true }, "a complete image was lost");
        var files = Directory.GetFiles(directory, "*.img");
        Assert(files.Length == 2 && files.All(f => File.ReadAllBytes(f).AsSpan().SequenceEqual(png)), "wrong disk image contents");
        using var disk = new ArtworkCache(directory, new FakeHandler((_, _) => throw new InvalidOperationException("disk image missed")));
        Assert(await disk.GetAsync(source + "complete", 256, default) is { IsFrozen: true }, "disk readback failed");
    }

    private static Task ResourceLevels()
    {
        var type = typeof(LoudnessAnalysis).GetNestedType("Meter", BindingFlags.NonPublic)!;
        LoudnessResult? Analyze(float[] samples, int step)
        {
            using var meter = (IDisposable)Activator.CreateInstance(type, 2)!;
            var add = type.GetMethod("Add")!.CreateDelegate<Func<float[], int, bool>>(meter);
            var boundary = type.GetProperty("AtFrameBoundary")!;
            var block = new float[step];
            for (var i = 0; i < samples.Length; i += step)
            {
                var count = Math.Min(step, samples.Length - i);
                samples.AsSpan(i, count).CopyTo(block);
                Assert(add(block, count) && (bool)boundary.GetValue(meter)! == ((i + count) % 2 == 0), "stereo framing changed");
            }
            return (LoudnessResult?)type.GetMethod("Result")!.Invoke(meter, null);
        }
        var random = new Random(18);
        var samples = Enumerable.Range(0, 96000).Select(_ => random.NextSingle() - .5f).ToArray();
        var full = Analyze(samples, samples.Length);
        Assert(full is { Peak: > .49 } && Analyze(samples, 377) == full, "chunk boundaries changed the measured gain");
        Assert(Analyze(new float[samples.Length], 211) is null && Analyze(samples[..38398], 547) is null
            && Analyze(samples[..38400], 97) is not null && Analyze(samples[..^1], 4095) is null,
            "old sample energy, incomplete initial block or partial stereo frame was accepted");
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 32.01f, -32.01f })
        {
            using var meter = (IDisposable)Activator.CreateInstance(type, 2)!;
            var add = type.GetMethod("Add")!.CreateDelegate<Func<float[], int, bool>>(meter);
            Assert(add([.1f], 1) && !add([bad], 1), "invalid sample passed through an incomplete frame");
        }
        return Task.CompletedTask;
    }

    private static async Task ResourceTimelines()
    {
        using var f = new Pc016Fixture("resources");
        await f.Play();
        f.Views();
        var main = Control<Slider>(f.Window, "SeekSlider");
        var mini = f.Mini!.SeekSlider;
        async Task CheckMiniOnly()
        {
            SaInvoke(f.Window, "UpdateProgress");
            // WPF activates a newly attached clock on the next render tick.
            // Observe actual movement between the decoder's 500-ms samples.
            var values = new HashSet<double>();
            for (var i = 0; i < 7; i++)
            {
                await Task.Delay(35);
                Assert(!Pc016Animated(main), "an invisible playhead was animated");
                if (Pc016Animated(mini)) values.Add(Math.Round(mini.Value, 3));
            }
            Assert(values.Count >= 3 && Math.Abs(mini.Value - f.Player.Position.TotalSeconds) < .8,
                $"visible mini lost its playhead, samples={values.Count}, visible={mini.IsVisible}, " +
                $"window={f.Mini.WindowState}, seek={mini.IsEnabled}, running={f.Player.IsCurrentAudioAdvancing}");
        }
        await Until(() => Pc016Animated(main) && Pc016Animated(mini) && f.Player.Position.TotalSeconds > .15);
        var start = f.Player.Position;
        f.Window.WindowState = WindowState.Minimized;
        await Until(() => !Pc016Animated(main));
        await Task.Delay(650);
        await CheckMiniOnly();
        Assert(f.Player.IsPlaying && f.Player.Position > start, $"minimized audio stopped at {f.Player.Position} after {start}");
        Assert(f.Window.WindowState == WindowState.Minimized && !Pc016Animated(main),
            $"hidden playhead restarted in {f.Window.WindowState} state, visible={main.IsVisible}");
        f.Window.WindowState = WindowState.Normal;
        await Until(() => Pc016Animated(main));
        Assert(Math.Abs(main.Value - f.Player.Position.TotalSeconds) < .65, "restored view lost the native position");
        f.Window.Hide();
        await Until(() => !Pc016Animated(main));
        await CheckMiniOnly();
        f.Window.Show();
        await Until(() => Pc016Animated(main));
        await Call(f.Window, "TogglePlaybackAsync");
        f.Window.WindowState = WindowState.Minimized;
        f.Window.WindowState = WindowState.Normal;
        Assert(!Pc016Animated(main) && !Pc016Animated(mini) && !f.Player.IsPlaying, "restoring a paused window resumed playback");
    }

    private static Task ResourceMini()
    {
        var mini = MiniFixtureWindow();
        try
        {
            mini.Update("Title", "Artist", true, true, true, true);
            var button = mini.LikeButton;
            var icon = (TextBlock)button.Content;
            for (var i = 0; i < 32; i++)
            {
                var liked = i is >= 7 and < 24;
                var enabled = i % 3 != 0;
                mini.UpdateDetails(null, i * .5, 180, true, liked, enabled, 40, "test", advancePlayhead: true);
                var label = liked ? "Убрать из Мне нравится" : "Добавить в Мне нравится";
                Assert(ReferenceEquals(button.Content, icon) && icon.Text == (liked ? "\uEB52" : "\uEB51")
                    && button.IsEnabled == enabled && Equals(button.ToolTip, label)
                    && System.Windows.Automation.AutomationProperties.GetName(button) == label
                    && ReferenceEquals(button.Foreground, liked ? button.FindResource("AccentTextBrush") : mini.Foreground),
                    "progress changed button identity, style, enabled state or label");
            }
        }
        finally { mini.Close(); }
        return Task.CompletedTask;
    }
}
