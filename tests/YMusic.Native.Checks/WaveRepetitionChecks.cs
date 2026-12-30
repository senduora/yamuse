using System.Text.Json;
using System.Windows.Controls;
using YMusic.Native;

internal static partial class Program
{
    private static async Task CheckWaveRepetition()
    {
        await Run("WaveRepetition: tentative pages retain the bounded server queue and cannot cross accounts or resets", async () =>
        {
            var replies = new Queue<string>([
                TwBatch("candidate", "first", 801, 21),
                Recommendations("candidate", "aliases", "801:92", "821"),
                TwBatch("candidate", "fresh", 901)
            ]);
            var handler = new FakeHandler((_, _) => Task.FromResult(Json(replies.Dequeue())));
            using var api = new MusicApi(handler);
            var pending = await api.RequestWaveAsync(FakeSession, default, WaveMode.Personal, null, null);
            await Throws<OperationCanceledException>(() => api.ContinueWaveCandidateAsync(FakeSession with { }, pending, default));
            var next = await api.ContinueWaveCandidateAsync(FakeSession, pending, default);
            var batch = api.AcceptWave(next, default);
            await api.MoreWaveAsync(FakeSession, batch, default);
            using var sent = JsonDocument.Parse(handler.Seen[^1].Body);
            Assert(handler.Seen.Count == 3 && handler.Seen.Skip(1).All(call => call.Uri.AbsolutePath == "/rotor/session/candidate/tracks")
                && sent.RootElement.GetProperty("queue").EnumerateArray().Select(item => item.GetString())
                    .SequenceEqual(Enumerable.Range(803, 18).Select(i => i + ":91").Concat(["801:92", "821:91"])),
                "local filtering changed the server queue or a different account sent a request");
            api.ResetWaveState();
            await Throws<OperationCanceledException>(() => api.ContinueWaveCandidateAsync(FakeSession, next, default));
            Assert(handler.Seen.Count == 3, "a stale candidate fetched tracks after reset");
        });

        foreach (var mode in new[] { WaveMode.Personal, WaveMode.Collection })
        {
            await Run($"WaveRepetition: {mode} skips overlaps before playback and reports the correct batch", async () =>
            {
                using var f = new TwFixture("overlap-" + mode);
                var w = f.Window;
                f.Player.SetCrossfade(0);
                f.WaveReplies.Enqueue(Recommendations("tw-1", "start", "801", "802", "801:92", "803", "804"));
                f.WaveReplies.Enqueue(Recommendations("tw-1", "more", "802:99", "804", "805", "805", "806", "807"));
                await Call(w, "OpenWaveAsync", mode);
                var q = SaField<PlaybackQueue>(w, "_playbackQueue");
                await Call(w, "ExtendWaveQueueAsync");
                var ids = q.Items.Select(t => t.Id).ToArray();
                Assert(ids.SequenceEqual(["801", "802", "803", "804", "805", "806", "807"])
                    && SaField<List<TrackRow>>(w, "_waveTracks").Select(t => t.Id).SequenceEqual(ids),
                    "Wave accepted overlapping recommendations: " + string.Join(", ", ids));
                for (var i = 0; i < 4; i++) await Call(w, "AdvanceAsync", 1, false);
                await SaField<Task>(w, "_feedbackTail");
                Assert(f.Feedback.Where(e => e.Type == "trackStarted").Select(e => e.Track)
                    .SequenceEqual(["801", "802", "803", "804", "805"])
                    && f.FeedbackSources.Contains(("tw-1", "more", "trackStarted", "805"))
                    && f.Feedback.Count(e => e.Type == "skip") == 4 && q.Current?.Id == "805" && f.Player.IsPlaying,
                    "filtered tracks produced feedback or changed the actual playback order");
            });

            await Run($"WaveRepetition: {mode} skips duplicate batches across session renewal", async () =>
            {
                using var f = new TwFixture("renew-duplicates-" + mode);
                var w = f.Window;
                await Call(w, "OpenWaveAsync", mode);
                var q = SaField<PlaybackQueue>(w, "_playbackQueue");
                f.RenewMore = true;
                f.WaveReplies.Enqueue(TwBatch("tw-2", "renewed", 801));
                f.WaveReplies.Enqueue(TwBatch("tw-2", "same-again", 801));
                f.WaveReplies.Enqueue(TwBatch("tw-2", "fresh", 803));
                await Call(w, "ExtendWaveQueueAsync");
                await SaField<Task>(w, "_feedbackTail");
                Assert(f.MoreSessions.SequenceEqual(["tw-1", "tw-2", "tw-2"])
                    && f.Seeds.Count == 2 && f.Seeds[0] == f.Seeds[1]
                    && q.Items.Select(t => t.Id).SequenceEqual(["801", "802", "803", "804", "805", "806"])
                    && f.Feedback.Count(e => e.Type == "trackStarted") == 1
                    && f.Feedback.Count(e => e.Type == "radioStarted") == 2,
                    $"renewed station appended duplicates or stopped early: {f.MoreRequests} requests, {q.Items.Count} queued");
            });
        }

        await Run("WaveRepetition: repeated tracks with new batch IDs are bounded and a later fresh reply still works", async () =>
        {
            using var f = new TwFixture("no-progress");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Collection);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            var version = q.Version;
            var token = q.CurrentOccurrenceToken;
            for (var i = 0; i < 3; i++) f.WaveReplies.Enqueue(TwBatch("tw-1", "repeat-" + i, 801));
            await Call(w, "ExtendWaveQueueAsync");
            SaInvoke(w, "UpdateControls");
            Assert(f.MoreRequests == 3 && version == q.Version && q.CurrentOccurrenceToken == token && f.Player.IsPlaying
                && SaField<List<TrackRow>>(w, "_waveTracks").Count == 4, "stalled recommendations grew the queue or displaced the source");
            await Call(w, "ExtendWaveQueueAsync");
            Assert(f.MoreRequests == 4 && q.Items.Count == 8 && q.Items[4].Id == "901", "station did not recover");
        });

        await Run("WaveRepetition: identical prefetch waits for playback and manual Next can retry at the tail", async () =>
        {
            using var f = new TwFixture("identical-prefetch");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            for (var i = 0; i < 3; i++) f.WaveReplies.Enqueue(TwBatch("tw-1", "first-1", 801));
            await w.PlayTrackAsync(q.Items[^1]);
            await Until(() => !SaField<bool>(w, "_advancingWave") && f.MoreRequests > 0);
            SaInvoke(w, "UpdateControls");
            Assert(f.MoreRequests == 1 && q.Items.Count == 4 && q.Current?.Id == "804" && f.Player.IsPlaying,
                "background prefetch polled an unchanged batch or restarted a song");
            await Call(w, "AdvanceAsync", 1, false);
            Assert(f.MoreRequests == 4 && q.Items.Count == 8 && q.Current?.Id == "901" && f.Player.IsPlaying,
                "explicit Next did not reach fresh recommendations through two identical replies");
        });

        await Run("WaveRepetition: returning from another queue resumes unheard recommendations", async () =>
        {
            using var f = new TwFixture("resume-unheard");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            await Call(w, "AdvanceAsync", 1, false);
            await w.PlayTrackAsync(TwSeed("10000", "Другая очередь", true));
            Assert(SaField<TrackRow>(w, "_waveHeroTrack").Id == "803", "the Wave cover showed the already played prefix");
            SaInvoke(w, "WavePlay_Click", null!, null!);
            await Until(() => !SaField<bool>(w, "_waveStarting") && !SaField<bool>(w, "_loadingStream"));
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            Assert(q.Current?.Id == "803" && q.Items.All(t => t.Id is not ("801" or "802"))
                && f.Seeds.Count == 1 && f.Player.IsPlaying, "cached Wave restarted the heard prefix");
        });

        await Run("WaveRepetition: switching modes excludes played tracks but not unheard prefetch", async () =>
        {
            using var f = new TwFixture("switch-unheard");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Collection);
            await Call(w, "AdvanceAsync", 1, false);
            f.WaveReplies.Enqueue(TwBatch("tw-2", "overlap", 801, 6));
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            Assert(q.Items.Select(t => t.Id).SequenceEqual(["803", "804", "805", "806"]) && q.Current?.Id == "803"
                && f.Seeds.SequenceEqual(["personal:collection", "user:onyourwave"]), "played tracks returned or untouched tracks were lost");
        });

        await Run("WaveRepetition: natural ends bypass repeats and Previous and repeat-one still work", async () =>
        {
            using var f = new TwFixture("natural");
            var w = f.Window;
            f.Player.SetCrossfade(0);
            await Call(w, "OpenWaveAsync", WaveMode.Collection);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            f.WaveReplies.Enqueue(TwBatch("tw-1", "replayed", 801));
            f.WaveReplies.Enqueue(TwBatch("tw-1", "mixed", 803, 5));
            for (var id = 802; id <= 805; id++)
            {
                PlaybackOptionsInvoke(f.Player, "OnMediaEnded", PreloadGet<object>(f.Player, "_current"));
                await Until(() => q.Current?.Id == id.ToString() && f.Player.IsPlaying
                    && !SaField<bool>(w, "_advancingPlayback") && !SaField<bool>(w, "_loadingStream"));
            }
            await SaField<Task>(w, "_feedbackTail");
            Assert(f.Feedback.Where(e => e.Type == "trackFinished").Select(e => e.Track)
                .SequenceEqual(["801", "802", "803", "804"]) && f.Feedback.All(e => e.Type != "skip")
                && f.FeedbackSources.Contains(("tw-1", "mixed", "trackStarted", "805")),
                "an automatic transition skipped or misattributed a track");
            await Call(w, "AdvanceAsync", -1, false);
            var token = q.CurrentOccurrenceToken;
            Assert(q.Current?.Id == "804", "Previous could not return to a played track");
            q.Repeat = RepeatMode.One;
            PlaybackOptionsInvoke(f.Player, "OnMediaEnded", PreloadGet<object>(f.Player, "_current"));
            await Until(() => f.Feedback.Count(e => e == ("trackStarted", "804")) == 3);
            Assert(q.CurrentOccurrenceToken == token && f.Player.IsPlaying, "repeat-one lost the explicit occurrence");
        });

        await Run("WaveRepetition: a new station can skip entire heard pages without premature feedback", async () =>
        {
            using var f = new TwFixture("new-pages");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            f.WaveReplies.Enqueue(TwBatch("tw-2", "replay", 801, 1));
            f.WaveReplies.Enqueue(Recommendations("tw-2", "again", "801:999"));
            f.WaveReplies.Enqueue(TwBatch("tw-2", "fresh", 801, 5));
            await Call(w, "StartWaveViewAsync", true);
            await SaField<Task>(w, "_feedbackTail");
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            Assert(q.Current?.Id == "802" && f.MoreSessions.SequenceEqual(["tw-2", "tw-2"]) && f.Player.IsPlaying
                && f.FeedbackSources.Where(e => e.Session == "tw-2").Select(e => (e.Batch, e.Type))
                    .SequenceEqual([("fresh", "radioStarted"), ("fresh", "trackStarted")]),
                "tentative pages replaced the old station or generated listening events");
        });

        await Run("WaveRepetition: abandoned or exhausted candidate leaves the playing station intact", async () =>
        {
            foreach (var cancel in new[] { true, false })
            {
                using var f = new TwFixture("reject-pages-" + cancel) { HoldMore = cancel };
                var w = f.Window;
                await Call(w, "OpenWaveAsync", WaveMode.Collection);
                var q = SaField<PlaybackQueue>(w, "_playbackQueue");
                var current = q.CurrentOccurrenceToken;
                var old = SaField<RadioBatch>(w, "_waveBatch");
                var version = q.Version;
                f.WaveReplies.Enqueue(TwBatch("tw-2", "heard", 801, 1));
                f.WaveReplies.Enqueue(TwBatch("tw-2", "second", cancel ? 1100 : 801, cancel ? 4 : 1));
                if (!cancel) f.WaveReplies.Enqueue(TwBatch("tw-2", "third", 801, 1));
                var pending = Call(w, "StartWaveViewAsync", true);
                if (cancel)
                {
                    await f.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    SaInvoke(w, "ShowQueueCore", false);
                    f.Release.TrySetResult();
                }
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                await SaField<Task>(w, "_feedbackTail");
                Assert(q.CurrentOccurrenceToken == current && q.Version == version && f.Player.IsPlaying
                    && ReferenceEquals(SaField<RadioBatch>(w, "_waveBatch"), old)
                    && f.MoreRequests == (cancel ? 1 : 2) && f.FeedbackSources.All(e => e.Session == "tw-1"),
                    "a canceled or all-repeated start changed the active Wave");
                await Call(w, "ExtendWaveQueueAsync");
                Assert(f.MoreSessions[^1] == "tw-1" && q.Items[^1].Id == "904", "previous station lost its continuation");
            }
        });

        await Run("WaveRepetition: actual starts survive queue and view trimming and are forgotten on sign-out", async () =>
        {
            using var f = new TwFixture("trim-account");
            var w = f.Window;
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            for (var i = 0; i < 3; i++)
            {
                f.WaveReplies.Enqueue(TwBatch("tw-1", "long-" + i, 1100 + i * 100, 100));
                await Call(w, "ExtendWaveQueueAsync");
                while (q.CanNext) q.Next(true);
                UlSet(w, "_current", q.Current);
            }
            Assert(q.Items.All(t => t.Id != "801") && SaField<List<TrackRow>>(w, "_waveTracks").All(t => t.Id != "801"),
                "the fixture did not trim the first track");
            f.WaveReplies.Enqueue(Recommendations("tw-1", "late", "801:98", "801", "1400", "1401", "1402"));
            await Call(w, "ExtendWaveQueueAsync");
            Assert(q.PeekNext(true)?.Id == "1400" && q.Items.Count <= 300, "forgot actual listening after trimming both lists");
            w.SignOut();
            UlSet(w, "_session", FakeSession with { AccessToken = "other-test-account" });
            UlSet(w, "_account", new Account("23456", "Other fixture", true));
            f.WaveReplies.Enqueue(TwBatch("tw-2", "other", 801));
            await Call(w, "OpenWaveAsync", WaveMode.Collection);
            Assert(q.Current?.Id == "801" && f.Player.IsPlaying && q.Items.Count == 4, "another account inherited the old history");
        });

        await Run("WaveRepetition: a stalled tail explains exhaustion and recovers without a replay", async () =>
        {
            using var f = new TwFixture("stalled-tail");
            var w = f.Window;
            f.Player.SetCrossfade(0);
            await Call(w, "OpenWaveAsync", WaveMode.Personal);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            for (var i = 0; i < 4; i++) f.WaveReplies.Enqueue(TwBatch("tw-1", "first-1", 801));
            await w.PlayTrackAsync(q.Items[^1]);
            await Until(() => !SaField<bool>(w, "_advancingWave") && f.MoreRequests == 1);
            var token = q.CurrentOccurrenceToken;
            PlaybackOptionsInvoke(f.Player, "OnMediaEnded", PreloadGet<object>(f.Player, "_current"));
            await Until(() => !f.Player.HasSource && !SaField<bool>(w, "_advancingPlayback"));
            Assert(q.CurrentOccurrenceToken == token && q.Items.Count == 4 && f.MoreRequests == 4
                && Control<TextBlock>(w, "WaveStatus").Text.Contains("нет новых доступных треков", StringComparison.Ordinal),
                "stalled Wave looped, silently stopped or polled past the retry limit");
            await Call(w, "AdvanceAsync", 1, false);
            await SaField<Task>(w, "_feedbackTail");
            Assert(f.Player.IsPlaying && q.Current?.Id == "901"
                && f.Feedback.Where(e => e.Type == "trackStarted").Select(e => e.Track).SequenceEqual(["801", "804", "901"]),
                "Next replayed old music after an exhausted station");
        });

        await Run("WaveRepetition: 48 consecutive starts across Next, natural ends, New Wave and mode changes", async () =>
        {
            using var f = new TwFixture("continuous");
            var w = f.Window;
            f.Player.SetCrossfade(0);
            var q = SaField<PlaybackQueue>(w, "_playbackQueue");
            var modes = new[] { WaveMode.Personal, WaveMode.Personal, WaveMode.Collection, WaveMode.Personal };
            for (var round = 0; round < modes.Length; round++)
            {
                var session = "tw-" + (round + 1);
                var first = 1000 + 12 * round;
                var overlap = round == 0 ? 0 : 3;
                f.WaveReplies.Enqueue(TwBatch(session, "start", first - overlap, 6 + overlap));
                f.WaveReplies.Enqueue(Recommendations(session, "repeats", "1000", "1000:92", first.ToString(), (first + 5).ToString()));
                f.WaveReplies.Enqueue(TwBatch(session, "mixed", first + 4, 10));
                if (round == 1) await Call(w, "StartWaveViewAsync", true);
                else await Call(w, "OpenWaveAsync", modes[round]);
                for (var i = 0; i < 12; i++)
                {
                    if (i % 2 == 1)
                    {
                        PlaybackOptionsInvoke(f.Player, "OnMediaEnded", PreloadGet<object>(f.Player, "_current"));
                        await Until(() => !SaField<bool>(w, "_advancingPlayback") && f.Player.IsPlaying);
                    }
                    else if (i > 0) await Call(w, "AdvanceAsync", 1, false);
                    await Until(() => !SaField<bool>(w, "_loadingStream") && !SaField<bool>(w, "_advancingWave"));
                    await SaField<Task>(w, "_feedbackTail");
                    Assert(f.Player.IsPlaying && q.Current?.Id == (first + i).ToString(),
                        $"round {round + 1}, start {i + 1}: expected {first + i}, got {q.Current?.Id}");
                }
            }
            Assert(f.Feedback.Where(e => e.Type == "trackStarted").Select(e => e.Track)
                .SequenceEqual(Enumerable.Range(1000, 48).Select(id => id.ToString()))
                && f.Feedback.Count(e => e.Type == "trackFinished") == 24
                && f.Feedback.Count(e => e.Type == "skip") == 23
                && f.Feedback.Count(e => e.Type == "radioStarted") == 4
                && f.MoreRequests == 8 && f.WaveReplies.Count == 0,
                "the long playback run repeated a track, sent spurious feedback or requested extra batches");
        });
    }

    private static string Recommendations(string session, string batch, params string[] ids) => JsonSerializer.Serialize(new
    {
        result = new { radioSessionId = session, batchId = batch, sequence = ids.Select(id => new
        {
            type = "track", track = new { id, title = "Тестовая запись", available = true, durationMs = 30000,
                artists = new[] { new { name = "Исполнитель" } }, albums = new[] { new { id = "91", title = "Альбом" } } }
        }) }
    });
}
