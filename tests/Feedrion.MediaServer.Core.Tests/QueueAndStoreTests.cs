using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Feedrion.MediaServer.Core.Tests
{
    // Unlinking, a change of libraries, an inventory or a reverse sync that
    // runs into something else at the same time, an answer that does not
    // account for what was sent, and the files on disk.
    public sealed partial class CoreTests
    {
        /// <summary>Runs [callback] after each answer, before the engine reads it.</summary>
        private sealed class Hook : DelegatingHandler
        {
            private readonly Func<string, Task> _callback;
            public Hook(HttpMessageHandler inner, Func<string, Task> callback) : base(inner) => _callback = callback;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var response = await base.SendAsync(request, ct);
                await _callback(request.RequestUri!.AbsolutePath);
                return response;
            }
        }

        /// <summary>Answers the events routes with [body], whatever was sent.</summary>
        private sealed class Reply : DelegatingHandler
        {
            private readonly string _body;
            public Reply(HttpMessageHandler inner, string body) : base(inner) => _body = body;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/events")) return await base.SendAsync(request, ct);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_body, System.Text.Encoding.UTF8, "application/json"),
                };
            }
        }

        private SyncEngine EngineOver(LinkStore store, HttpMessageHandler handler, IMediaServerAdapter? adapter = null) =>
            new SyncEngine(adapter ?? _adapter, store, new HttpClient(handler), () => "https://feedrion.example/api", (_, _) => { });

        private SyncEngine Intercept(LinkStore store, Func<string, Task> onResponse) => EngineOver(store, new Hook(_api, onResponse));

        // ── Unlinking ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_unlink_during_a_pass_is_not_undone_by_it(bool movie)
        {
            var (_, store) = Engine();
            SyncEngine engine = null!;
            var unlinked = false;
            engine = Intercept(store, async path =>
            {
                if (!unlinked && path.EndsWith(movie ? "/movies/library" : "/mediaserver/library"))
                {
                    unlinked = true;
                    await engine.UnlinkAsync(UserId, CancellationToken.None);
                }
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.True(unlinked);
            Assert.Null(store.Get(UserId));
            Assert.Null(new LinkStore(_dir).Get(UserId));
            Assert.Empty(Directory.GetFiles(_dir, "link-*"));
        }

        [Fact]
        public async Task A_pairing_cancelled_while_feedrion_answers_links_nothing()
        {
            var (_, store) = Engine(linked: false);
            var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SyncEngine engine = null!;
            engine = Intercept(store, async path =>
            {
                if (!path.EndsWith("/pair/poll")) return;
                await engine.UnlinkAsync(UserId, CancellationToken.None);
                answered.TrySetResult(true);
            });
            _api.PairStatus = "approved";
            await engine.StartLinkAsync(UserId, null, null, CancellationToken.None);
            await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await engine.WaitForWorkAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Null(store.Get(UserId));
            Assert.Null(new LinkStore(_dir).Get(UserId));
            Assert.Null(engine.GetPending(UserId));
        }

        [Fact]
        public void A_detached_link_is_never_written_back()
        {
            var (_, store) = Engine();
            var old = store.Get(UserId)!;
            store.Remove(UserId);
            old.AccessToken = "rotated-after-unlink";
            Assert.False(store.Save(old));
            Assert.Null(new LinkStore(_dir).Get(UserId));
            // A new link for the same user is a new instance, and is saved.
            Assert.True(store.Save(new LinkState { ServerUserId = UserId, RefreshToken = "refresh-new" }));
            Assert.False(store.Save(old));
            Assert.Equal("refresh-new", new LinkStore(_dir).Get(UserId)!.RefreshToken);
        }

        // ── Libraries chosen again while events wait ──────────────────────────

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Events_queued_before_a_change_of_libraries_follow_the_new_choice(bool movie, bool restart)
        {
            var (engine, store) = Engine();
            var kids = new[] { "lib-kids" };
            var shows = new[] { "lib-shows" };
            if (movie)
            {
                engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 12, LibraryIds = kids });
                engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 13, LibraryIds = shows });
            }
            else
            {
                var left = Ep(12); left.LibraryIds = kids;
                var kept = Ep(13); kept.LibraryIds = shows;
                engine.RecordPlayedByServer(UserId, left);
                engine.RecordPlayedByServer(UserId, kept);
            }
            if (restart)
            {
                store = new LinkStore(_dir);
                engine = EngineOver(store, _api);
            }
            engine.UpdateSettings(UserId, null, new LinkSettings { LibraryIds = new List<string> { "lib-shows" } });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Null(store.Get(UserId)!.LastError);
            if (movie)
            {
                Assert.Equal(new int?[] { 13 }, _api.MovieEventBatches.SelectMany(b => b).Select(e => e.TvdbId).ToArray());
            }
            else
            {
                Assert.Equal(new int?[] { 13 }, _api.EventBatches.SelectMany(b => b).Select(e => e.TvdbEpisodeId).ToArray());
            }
        }

        [Fact]
        public async Task The_libraries_kept_with_the_queue_never_leave_the_server()
        {
            var (engine, store) = Engine();
            var ep = Ep(12); ep.LibraryIds = new[] { "lib-shows" };
            engine.RecordPlayedByServer(UserId, ep);
            engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 7, LibraryIds = new[] { "lib-films" } });
            Assert.Contains("lib-shows", File.ReadAllText(Directory.GetFiles(_dir, "link-*.json").Single()));
            await engine.RunOnceAsync(CancellationToken.None);
            var sent = _api.Calls.Where(c => c.Path.EndsWith("/events")).Select(c => c.Body!).ToList();
            Assert.Equal(2, sent.Count);
            Assert.All(sent, body => Assert.DoesNotContain("lib-", body));
            Assert.All(sent, body => Assert.DoesNotContain("library_ids", body));
        }

        [Fact]
        public async Task An_event_of_unknown_library_waits_under_a_choice_until_the_listing_knows_it()
        {
            var (engine, store) = Engine();
            var state = store.Get(UserId)!;
            state.LibraryIds = new List<string> { "lib-shows" };
            // Queued by a version that did not keep the libraries.
            state.Enqueue(new WatchEvent { TvdbSeriesId = 500, TvdbEpisodeId = 21 });
            store.Save(state);
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Empty(_api.EventBatches);
            Assert.Single(store.Get(UserId)!.PendingEvents);
            _adapter.Library.Add(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 21, ItemId = "x", LibraryIds = new[] { "lib-shows" } });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Single(_api.EventBatches);
            Assert.Empty(store.Get(UserId)!.PendingEvents);
        }

        // ── An inventory with changes arriving meanwhile ──────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_change_during_a_full_inventory_is_sent_after_it(bool movie)
        {
            var (_, store) = Engine();
            SyncEngine engine = null!;
            var fired = false;
            _adapter.Library.Add(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 17, ItemId = "ep" });
            _adapter.MovieLibrary.Add(new MovieLibraryItem { TvdbId = 17, ItemId = "item" });
            engine = Intercept(store, path =>
            {
                if (!fired && path.EndsWith(movie ? "/movies/library" : "/mediaserver/library"))
                {
                    fired = true;
                    if (movie)
                    {
                        _adapter.MovieLibrary.Clear();
                        engine.RecordMovieLibraryChange(Array.Empty<MovieLibraryItem>(), new[] { "item" });
                    }
                    else
                    {
                        _adapter.Library.Clear();
                        engine.RecordLibraryChange(Array.Empty<LibraryItem>(), new[] { 17 });
                    }
                }
                return Task.CompletedTask;
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.True(fired);
            Assert.Null(store.Get(UserId)!.LastError);
            if (movie) Assert.Contains(_api.MovieLibraryBatches, b => b.Removed.Contains("item"));
            else Assert.Contains(_api.LibraryBatches, b => b.Removed.Contains(17));
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Empty(saved.PendingLibraryRemoved);
            Assert.Empty(saved.PendingMovieLibraryRemoved);
        }

        [Fact]
        public async Task A_change_of_libraries_during_an_inventory_asks_for_another()
        {
            var (_, store) = Engine();
            SyncEngine engine = null!;
            var fired = false;
            _adapter.Library.Add(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 17, ItemId = "ep", LibraryIds = new[] { "lib-kids" } });
            engine = Intercept(store, path =>
            {
                if (!fired && path.EndsWith("/mediaserver/library"))
                {
                    fired = true;
                    engine.UpdateSettings(UserId, null, new LinkSettings { LibraryIds = new List<string> { "lib-shows" } });
                }
                return Task.CompletedTask;
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.True(fired);
            Assert.Null(store.Get(UserId)!.LibraryFullAt);
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.NotNull(store.Get(UserId)!.LibraryFullAt);
            Assert.Empty(_api.LibraryBatches.Last().Items);
        }

        [Fact]
        public async Task Two_inventories_in_the_same_second_have_different_generations()
        {
            var (engine, store) = Engine();
            var now = DateTimeOffset.UtcNow;
            engine.Clock = () => now;
            await engine.RunOnceAsync(CancellationToken.None);
            await engine.SyncNowAsync(CancellationToken.None);
            var generations = _api.LibraryBatches.Select(b => b.Generation).ToList();
            Assert.Equal(2, generations.Count);
            Assert.NotEqual(generations[0], generations[1]);
            Assert.All(generations, g => Assert.Matches("^[0-9]+$", g!));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_library_queues_are_bounded_departures_included(bool movie)
        {
            var state = new LinkState();
            for (var i = 0; i < LinkState.MaxPendingLibrary; ++i)
            {
                if (movie) state.PendingMovieLibraryRemoved.Add(i.ToString());
                else state.PendingLibraryRemoved.Add(i);
            }
            state.LibraryFullAt = state.MovieLibraryFullAt = DateTimeOffset.UtcNow;
            if (movie) state.EnqueueMovieLibrary(Array.Empty<MovieLibraryItem>(), new[] { "extra" });
            else state.EnqueueLibrary(Array.Empty<LibraryItem>(), new[] { -1 });
            Assert.True(state.PendingMovieLibraryRemoved.Count <= LinkState.MaxPendingLibrary);
            Assert.True(state.PendingLibraryRemoved.Count <= LinkState.MaxPendingLibrary);
            // Too much to send piecemeal: a full inventory instead.
            Assert.Null(movie ? state.MovieLibraryFullAt : state.LibraryFullAt);
        }

        [Fact]
        public void The_last_library_change_about_an_item_wins()
        {
            var state = new LinkState();
            var first = new LibraryItem { TvdbSeriesId = 1, TvdbEpisodeId = 5, ItemId = "a" };
            var again = new LibraryItem { TvdbSeriesId = 1, TvdbEpisodeId = 5, ItemId = "b" };
            state.EnqueueLibrary(new[] { first }, Array.Empty<int>());
            state.EnqueueLibrary(Array.Empty<LibraryItem>(), new[] { 5 });
            Assert.Empty(state.PendingLibraryAdded);
            Assert.Equal(new[] { 5 }, state.PendingLibraryRemoved);
            state.EnqueueLibrary(new[] { again }, Array.Empty<int>());
            Assert.Same(again, Assert.Single(state.PendingLibraryAdded));
            Assert.Empty(state.PendingLibraryRemoved);
        }

        // ── The library changes the server reports ────────────────────────────

        [Fact]
        public async Task A_library_change_wakes_the_loop_and_reaches_the_queue_once_flushed()
        {
            var (engine, store) = Engine();
            Assert.False(engine.HasLibraryChanges);
            engine.NoteEpisodeAdded(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 30, ItemId = "a" });
            engine.NoteEpisodeAdded(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 31, ItemId = "b" });
            engine.NoteEpisodeRemoved(31);
            engine.NoteMovieAdded(new MovieLibraryItem { ItemId = "m", TvdbId = 4 });
            Assert.True(await engine.WaitForWorkAsync(TimeSpan.Zero, CancellationToken.None));
            Assert.True(engine.HasLibraryChanges);
            Assert.True(engine.LibraryChangesDueIn() > TimeSpan.Zero);
            Assert.True(_adapter.Invalidations > 0);
            Assert.Empty(store.Get(UserId)!.PendingLibraryAdded);
            engine.FlushLibraryChanges();
            Assert.False(engine.HasLibraryChanges);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal(new[] { 30 }, saved.PendingLibraryAdded.Select(a => a.TvdbEpisodeId));
            Assert.Equal(new[] { 31 }, saved.PendingLibraryRemoved);
            Assert.Equal(new[] { "m" }, saved.PendingMovieLibraryAdded.Select(a => a.ItemId));
        }

        [Fact]
        public void Removing_one_copy_keeps_the_episode_when_another_covered_copy_remains()
        {
            var (engine, store) = Engine();
            engine.UpdateSettings(UserId, null, new LinkSettings { LibraryIds = new List<string> { "lib-shows" } });
            // The copy in « Kids » went; the one in « Shows » is still there.
            var remaining = new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 40, ItemId = "shows-copy", LibraryIds = new[] { "lib-shows" } };
            _adapter.Library.Add(remaining);
            engine.RecordLibraryChange(Array.Empty<LibraryItem>(), new[] { 40 });
            var state = store.Get(UserId)!;
            Assert.Empty(state.PendingLibraryRemoved);
            Assert.Equal("shows-copy", Assert.Single(state.PendingLibraryAdded).ItemId);
            // No covered copy left: the removal goes.
            _adapter.Library.Clear();
            _adapter.Library.Add(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 40, ItemId = "kids-copy", LibraryIds = new[] { "lib-kids" } });
            engine.RecordLibraryChange(Array.Empty<LibraryItem>(), new[] { 40 });
            state = store.Get(UserId)!;
            Assert.Equal(new[] { 40 }, state.PendingLibraryRemoved);
            Assert.Empty(state.PendingLibraryAdded);
        }

        // ── Reverse sync: a write that fails ──────────────────────────────────

        private sealed class FailingAdapter : IMediaServerAdapter, IMovieAdapter
        {
            private readonly FakeAdapter _inner = new FakeAdapter();
            public int Attempts;
            public string Kind => _inner.Kind;
            public ServerInfo DescribeServer() => _inner.DescribeServer();
            public IReadOnlyList<MediaLibrary> ListLibraries() => _inner.ListLibraries();
            public IReadOnlyList<MediaSeries> ListSeries() => _inner.ListSeries();
            public IReadOnlyList<LibraryItem> ListLibraryEpisodes() => _inner.Library;
            public IReadOnlyList<WatchEvent> ListPlayedEpisodes(string user) => _inner.History;
            public IReadOnlyList<MovieLibraryItem> ListLibraryMovies() => _inner.MovieLibrary;
            public IReadOnlyList<MovieWatchEvent> ListPlayedMovies(string user) => _inner.MovieHistory;
            public LibraryItem? Find(int series, int? id, int? season, int? number) => null;

            public LibraryItem? MarkPlayed(string user, RemoteWatch watch, Func<IReadOnlyList<string>?, bool> covers)
            {
                Attempts++;
                throw new IOException("disk full");
            }

            public MovieLibraryItem? MarkMoviePlayed(string user, RemoteMovieWatch watch, Func<IReadOnlyList<string>?, bool> covers)
            {
                Attempts++;
                throw new IOException("disk full");
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_watch_that_could_not_be_marked_keeps_the_cursor(bool movie)
        {
            var (_, store) = Engine();
            var state = store.Get(UserId)!;
            state.WatchCursor = state.MovieWatchCursor = "before";
            store.Save(state);
            if (movie) _api.MovieWatches.Add(new RemoteMovieWatch { TvdbId = 12 });
            else _api.Watches.Add(new RemoteWatch { TvdbSeriesId = 500, TvdbEpisodeId = 12, Season = 1, Episode = 12 });
            var failing = new FailingAdapter();
            var engine = EngineOver(store, _api, failing);
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Equal(1, failing.Attempts);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal("before", movie ? saved.MovieWatchCursor : saved.WatchCursor);
            Assert.Equal("mark_played_failed", saved.LastError);
        }

        // ── An answer that does not account for the batch ─────────────────────

        [Theory]
        [InlineData(false, "")]
        [InlineData(true, "")]
        [InlineData(false, "{}")]
        [InlineData(true, "{}")]
        [InlineData(false, "{\"accepted\":0,\"ignored\":0}")]
        [InlineData(true, "{\"accepted\":0,\"ignored\":0}")]
        [InlineData(false, "{\"accepted\":-1,\"ignored\":2}")]
        public async Task An_incomplete_acknowledgement_keeps_the_queue(bool movie, string body)
        {
            var (_, store) = Engine();
            var engine = EngineOver(store, new Reply(_api, body));
            if (movie) engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 17 });
            else engine.RecordPlayedByServer(UserId, Ep(17));
            await engine.RunOnceAsync(CancellationToken.None);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal(1, saved.PendingEvents.Count + saved.PendingMovieEvents.Count);
            Assert.Equal("events_not_acknowledged", saved.LastError);
        }

        [Fact]
        public async Task An_event_feedrion_counts_as_ignored_is_acknowledged()
        {
            var (_, store) = Engine();
            var engine = EngineOver(store, new Reply(_api, "{\"accepted\":1,\"ignored\":1,\"extra\":true}"));
            engine.RecordPlayedByServer(UserId, Ep(17));
            engine.RecordPlayedByServer(UserId, Ep(18));
            await engine.RunOnceAsync(CancellationToken.None);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Empty(saved.PendingEvents);
            Assert.Null(saved.LastError);
        }

        // ── The film queue ────────────────────────────────────────────────────

        [Fact]
        public void A_film_that_gained_an_id_is_still_the_same_film_in_the_queue()
        {
            var state = new LinkState();
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt001", Type = WatchEvent.Watched });
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "TT001", TvdbId = 42, Type = WatchEvent.Unwatched });
            var only = Assert.Single(state.PendingMovieEvents);
            Assert.Equal(WatchEvent.Unwatched, only.Type);
            Assert.Equal(42, only.TvdbId);
        }

        [Fact]
        public void Films_whose_ids_disagree_stay_distinct()
        {
            var state = new LinkState();
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt001", Type = WatchEvent.Watched });
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt002", Type = WatchEvent.Watched });
            // Same TheTVDB id, but two IMDb ids that disagree: not merged.
            state.EnqueueMovie(new MovieWatchEvent { TvdbId = 9, ImdbId = "tt003" });
            state.EnqueueMovie(new MovieWatchEvent { TvdbId = 9, ImdbId = "tt004" });
            Assert.Equal(4, state.PendingMovieEvents.Count);
        }

        // ── The queue's cost ──────────────────────────────────────────────────

        private static List<WatchEvent> OneByOne(IEnumerable<WatchEvent> events)
        {
            var queue = new List<WatchEvent>();
            foreach (var e in events)
            {
                queue.RemoveAll(p => p.EpisodeKey == e.EpisodeKey);
                queue.Add(e);
                if (queue.Count > LinkState.MaxPendingEvents) queue.RemoveRange(0, queue.Count - LinkState.MaxPendingEvents);
            }
            return queue;
        }

        [Fact]
        public void Queueing_in_one_go_matches_queueing_one_by_one()
        {
            var random = new Random(42);
            var events = Enumerable.Range(1, 1500).Select(i => new WatchEvent
            {
                TvdbSeriesId = i % 3 + 1,
                TvdbEpisodeId = i % 5 == 0 ? null : random.Next(1, 400),
                Season = 1,
                Episode = i % 20,
                Type = i % 2 == 0 ? WatchEvent.Watched : WatchEvent.Unwatched,
            }).ToArray();
            var single = new LinkState();
            foreach (var e in events) single.Enqueue(e);
            var bulk = new LinkState();
            bulk.EnqueueAll(events);
            var expected = OneByOne(events);
            Assert.Equal(expected, single.PendingEvents);
            Assert.Equal(expected, bulk.PendingEvents);
        }

        [Fact]
        public void A_large_history_is_queued_in_linear_time_and_stays_bounded()
        {
            var state = new LinkState();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            state.EnqueueAll(Enumerable.Range(1, LinkState.MaxPendingEvents + 1)
                .Select(i => new WatchEvent { TvdbSeriesId = 1, TvdbEpisodeId = i }));
            clock.Stop();
            Assert.Equal(LinkState.MaxPendingEvents, state.PendingEvents.Count);
            Assert.Equal(2, state.PendingEvents.First().TvdbEpisodeId);
            Assert.Equal(LinkState.MaxPendingEvents + 1, state.PendingEvents.Last().TvdbEpisodeId);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        }

        // ── The files on disk ─────────────────────────────────────────────────

        [Theory]
        [InlineData("{\"server_user_id\":null}")]
        [InlineData("{\"server_user_id\":\"\"}")]
        [InlineData("{\"server_user_id\":\"invalid\",\"pending_events\":[null,{\"tvdb_series_id\":1}],\"pending_library_removed\":null}")]
        [InlineData("[]")]
        [InlineData("null")]
        public void A_damaged_or_odd_file_never_stops_the_start(string content)
        {
            Engine();
            File.WriteAllText(Path.Combine(_dir, "link-invalid.json"), content);
            var store = new LinkStore(_dir);
            Assert.NotNull(store.Get(UserId));
            var odd = store.Get("invalid");
            if (odd != null)
            {
                Assert.NotNull(odd.PendingLibraryRemoved);
                Assert.All(odd.PendingEvents, e => Assert.NotNull(e));
            }
            else
            {
                Assert.Contains("link-invalid.json", store.DamagedFiles);
            }
        }

        [Fact]
        public void A_write_interrupted_before_the_swap_leaves_the_previous_file()
        {
            var (_, store) = Engine();
            var path = Directory.GetFiles(_dir, "link-*.json").Single();
            File.WriteAllText(path + ".tmp", "{\"server_user_id\":\"" + UserId + "\",\"refr");
            var reloaded = new LinkStore(_dir);
            Assert.Equal(_api.ValidRefresh, reloaded.Get(UserId)!.RefreshToken);
            Assert.False(File.Exists(path + ".tmp"));
        }

        [Fact]
        public void A_file_left_only_as_its_temp_copy_is_recovered()
        {
            var (_, store) = Engine();
            var path = Directory.GetFiles(_dir, "link-*.json").Single();
            File.Move(path, path + ".tmp");
            var reloaded = new LinkStore(_dir);
            Assert.Equal(_api.ValidRefresh, reloaded.Get(UserId)!.RefreshToken);
            Assert.True(File.Exists(path));
        }
    }
}
