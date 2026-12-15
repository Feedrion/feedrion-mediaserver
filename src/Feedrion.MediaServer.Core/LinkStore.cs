using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Feedrion.MediaServer.Core
{
    /// <summary>One server user linked to one Feedrion account.</summary>
    public sealed class LinkState
    {
        public const int MaxPendingEvents = 20000;
        public const int MaxPendingLibrary = 20000;

        [JsonPropertyName("server_user_id")] public string ServerUserId { get; set; } = "";
        [JsonPropertyName("server_user_name")] public string? ServerUserName { get; set; }
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("family_id")] public string? FamilyId { get; set; }
        [JsonPropertyName("linked_at")] public DateTimeOffset? LinkedAt { get; set; }

        // What the last pass learnt.
        [JsonPropertyName("feedrion_name")] public string? FeedrionName { get; set; }
        [JsonPropertyName("premium")] public bool? Premium { get; set; }
        [JsonPropertyName("pricing_url")] public string? PricingUrl { get; set; }
        [JsonPropertyName("last_sync_at")] public DateTimeOffset? LastSyncAt { get; set; }
        [JsonPropertyName("last_error")] public string? LastError { get; set; }

        // The reader's settings, as Feedrion holds them (the app owns them).
        [JsonPropertyName("scrobble_percent")] public int ScrobblePercent { get; set; } = Scrobble.DefaultThresholdPercent;
        [JsonPropertyName("follow_library")] public bool FollowLibrary { get; set; }

        // Set by the server's administrator on the configuration page.
        /// <summary>Whether a watch of a series the Feedrion account does not
        /// follow yet makes it follow it. Off by default: a server user shared
        /// with the family would otherwise fill « Mes séries » with what the
        /// others watch.</summary>
        [JsonPropertyName("add_new_shows")] public bool AddNewShows { get; set; }

        /// <summary>The libraries this link covers; null for all of them.</summary>
        [JsonPropertyName("library_ids")] public List<string>? LibraryIds { get; set; }

        /// <summary>An episode marked unplayed here is never reported as
        /// unwatched to Feedrion. On by default: a « vu » given in Feedrion is
        /// not undone by a server whose profile someone else uses.</summary>
        [JsonPropertyName("never_unwatch")] public bool NeverUnwatch { get; set; } = true;

        /// <summary>Whether a watch of a film the account does not follow yet
        /// adds it to « Films ». Off by default, for the same reason as the
        /// shows.</summary>
        [JsonPropertyName("add_new_movies")] public bool AddNewMovies { get; set; }

        // Progress.
        [JsonPropertyName("watch_cursor")] public string? WatchCursor { get; set; }
        [JsonPropertyName("import_done")] public bool ImportDone { get; set; }
        [JsonPropertyName("server_info")] public string? ServerInfoSent { get; set; }
        [JsonPropertyName("library_full_at")] public DateTimeOffset? LibraryFullAt { get; set; }

        // What is still to send — kept across restarts, and across a lapse in
        // the account's Premium: nothing a 402 answers is dropped.
        [JsonPropertyName("pending_events")] public List<WatchEvent> PendingEvents { get; set; } = new List<WatchEvent>();
        [JsonPropertyName("pending_library_added")] public List<LibraryItem> PendingLibraryAdded { get; set; } = new List<LibraryItem>();
        [JsonPropertyName("pending_library_removed")] public List<int> PendingLibraryRemoved { get; set; } = new List<int>();

        // Films (Feedrion's « Films » extension): the same progress and
        // queues as the episodes, kept apart so neither waits on the other.
        [JsonPropertyName("movie_watch_cursor")] public string? MovieWatchCursor { get; set; }
        [JsonPropertyName("movie_import_done")] public bool MovieImportDone { get; set; }
        [JsonPropertyName("movie_library_full_at")] public DateTimeOffset? MovieLibraryFullAt { get; set; }
        /// <summary>An API from before films answered 404: films wait a day
        /// before being tried again, and nothing queued is dropped.</summary>
        [JsonPropertyName("movies_unsupported_at")] public DateTimeOffset? MoviesUnsupportedAt { get; set; }
        [JsonPropertyName("pending_movie_events")] public List<MovieWatchEvent> PendingMovieEvents { get; set; } = new List<MovieWatchEvent>();
        [JsonPropertyName("pending_movie_library_added")] public List<MovieLibraryItem> PendingMovieLibraryAdded { get; set; } = new List<MovieLibraryItem>();
        [JsonPropertyName("pending_movie_library_removed")] public List<string> PendingMovieLibraryRemoved { get; set; } = new List<string>();

        // The serial of the last full inventory, so two in the same second
        // still differ.
        [JsonPropertyName("library_generation")] public long? LibraryGeneration { get; set; }
        [JsonPropertyName("movie_library_generation")] public long? MovieLibraryGeneration { get; set; }

        [JsonIgnore] public bool IsLinked => !string.IsNullOrEmpty(RefreshToken);

        /// <summary>Removed from the store (unlinked): a pass still holding
        /// this instance can no longer write it back, tokens included.</summary>
        [JsonIgnore] public bool Detached { get; internal set; }

        // Bumped whenever a full inventory is asked for: one that was running
        // meanwhile does not count as done.
        [JsonIgnore] internal int LibraryRevision { get; private set; }
        [JsonIgnore] internal int MovieLibraryRevision { get; private set; }

        /// <summary>Send the whole episode inventory again at the next pass;
        /// the piecemeal changes queued so far are part of it.</summary>
        public void ResetLibrary()
        {
            LibraryFullAt = null;
            LibraryRevision++;
            PendingLibraryAdded.Clear();
            PendingLibraryRemoved.Clear();
        }

        /// <summary>[ResetLibrary], for the films.</summary>
        public void ResetMovieLibrary()
        {
            MovieLibraryFullAt = null;
            MovieLibraryRevision++;
            PendingMovieLibraryAdded.Clear();
            PendingMovieLibraryRemoved.Clear();
        }

        /// <summary>Whether an episode in [libraries] is this link's business.
        /// With a choice made, an episode whose library is unknown is not.</summary>
        public bool Covers(IReadOnlyList<string>? libraries)
        {
            if (LibraryIds == null) return true;
            if (libraries == null) return false;
            foreach (var id in libraries)
                if (LibraryIds.Contains(id, StringComparer.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Queue an event; a newer event about the same episode
        /// replaces the older one (the last word decides).</summary>
        public void Enqueue(WatchEvent e) => EnqueueAll(new[] { e });

        /// <summary>Queue events in order, in one go (a history import holds
        /// thousands): the last word about an episode decides, and the queue
        /// keeps its newest [MaxPendingEvents].</summary>
        public void EnqueueAll(IEnumerable<WatchEvent> events) =>
            PendingEvents = LastWordWins(PendingEvents.Concat(events), e => new[] { e.EpisodeKey }, (a, b) => true, MaxPendingEvents);

        /// <summary>Queue a film event; the last word about a film decides —
        /// the same film even when it came back with one more id.</summary>
        public void EnqueueMovie(MovieWatchEvent e) => EnqueueMovies(new[] { e });

        public void EnqueueMovies(IEnumerable<MovieWatchEvent> events) =>
            PendingMovieEvents = LastWordWins(
                PendingMovieEvents.Concat(events),
                e => MovieIds.AllKeys(e.TvdbId, e.ImdbId, e.TmdbId),
                (a, b) => MovieIds.SameFilm(a.TvdbId, a.ImdbId, a.TmdbId, b.TvdbId, b.ImdbId, b.TmdbId),
                MaxPendingEvents);

        /// <summary>Keep, of [items] in order, those no LATER item replaces
        /// (sharing a key, and [same] agreeing), then the newest [max]. The
        /// same result as replacing one by one, in linear time.</summary>
        private static List<T> LastWordWins<T>(IEnumerable<T> items, Func<T, IEnumerable<string>> keys, Func<T, T, bool> same, int max)
            where T : class
        {
            var all = items.ToList();
            var later = new Dictionary<string, List<T>>(StringComparer.Ordinal);
            var kept = new List<T>();
            for (var i = all.Count - 1; i >= 0; i--)
            {
                var item = all[i];
                var itemKeys = keys(item).ToList();
                var replaced = false;
                foreach (var key in itemKeys)
                {
                    if (!later.TryGetValue(key, out var newer)) continue;
                    foreach (var n in newer)
                        if (same(item, n)) { replaced = true; break; }
                    if (replaced) break;
                }
                foreach (var key in itemKeys)
                {
                    if (!later.TryGetValue(key, out var list)) later[key] = list = new List<T>(1);
                    list.Add(item);
                }
                if (!replaced) kept.Add(item);
            }
            kept.Reverse();
            if (kept.Count > max) kept.RemoveRange(0, kept.Count - max);
            return kept;
        }

        public void EnqueueMovieLibrary(IEnumerable<MovieLibraryItem> added, IEnumerable<string> removed)
        {
            var (keptAdded, keptRemoved) = MergeLibrary(
                PendingMovieLibraryAdded, PendingMovieLibraryRemoved, added, removed, a => a.ItemId, StringComparer.Ordinal);
            PendingMovieLibraryAdded = keptAdded;
            PendingMovieLibraryRemoved = keptRemoved;
            if (PendingMovieLibraryAdded.Count + PendingMovieLibraryRemoved.Count > MaxPendingLibrary)
                ResetMovieLibrary();
        }

        public void EnqueueLibrary(IEnumerable<LibraryItem> added, IEnumerable<int> removed)
        {
            var (keptAdded, keptRemoved) = MergeLibrary(
                PendingLibraryAdded, PendingLibraryRemoved, added, removed, a => a.TvdbEpisodeId, EqualityComparer<int>.Default);
            PendingLibraryAdded = keptAdded;
            PendingLibraryRemoved = keptRemoved;
            // Too much to send piecemeal (arrivals and departures alike): the
            // next full re-send covers it.
            if (PendingLibraryAdded.Count + PendingLibraryRemoved.Count > MaxPendingLibrary)
                ResetLibrary();
        }

        /// <summary>The last change about an item wins: an arrival cancels a
        /// queued departure and the other way round; [removed] is applied
        /// after [added], as the caller hands them over.</summary>
        private static (List<TItem>, List<TKey>) MergeLibrary<TItem, TKey>(
            List<TItem> pendingAdded, List<TKey> pendingRemoved,
            IEnumerable<TItem> added, IEnumerable<TKey> removed,
            Func<TItem, TKey> key, IEqualityComparer<TKey> comparer)
        {
            var newAdded = new List<TItem>();
            var addedKeys = new HashSet<TKey>(comparer);
            foreach (var item in added.Reverse())
                if (addedKeys.Add(key(item))) newAdded.Add(item);
            newAdded.Reverse();
            var newRemoved = new List<TKey>();
            var removedKeys = new HashSet<TKey>(comparer);
            foreach (var id in removed)
                if (removedKeys.Add(id)) newRemoved.Add(id);

            var keptAdded = pendingAdded
                .Where(a => !addedKeys.Contains(key(a)) && !removedKeys.Contains(key(a)))
                .Concat(newAdded.Where(a => !removedKeys.Contains(key(a))))
                .ToList();
            var stillRemoved = new HashSet<TKey>(comparer);
            var keptRemoved = new List<TKey>();
            foreach (var id in pendingRemoved)
                if ((!addedKeys.Contains(id) || removedKeys.Contains(id)) && stillRemoved.Add(id)) keptRemoved.Add(id);
            foreach (var id in newRemoved)
                if (stillRemoved.Add(id)) keptRemoved.Add(id);
            return (keptAdded, keptRemoved);
        }

        /// <summary>A file read back may lack a list (written by hand, or by a
        /// version that left it out): never a null collection afterwards.</summary>
        internal void Normalize()
        {
            PendingEvents = (PendingEvents ?? new List<WatchEvent>()).Where(e => e != null).ToList();
            PendingLibraryAdded = (PendingLibraryAdded ?? new List<LibraryItem>()).Where(e => e != null).ToList();
            PendingLibraryRemoved = PendingLibraryRemoved ?? new List<int>();
            PendingMovieEvents = (PendingMovieEvents ?? new List<MovieWatchEvent>()).Where(e => e != null).ToList();
            PendingMovieLibraryAdded = (PendingMovieLibraryAdded ?? new List<MovieLibraryItem>()).Where(e => e != null).ToList();
            PendingMovieLibraryRemoved = (PendingMovieLibraryRemoved ?? new List<string>()).Where(e => e != null).ToList();
            if (LibraryIds != null) LibraryIds = LibraryIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        }
    }

    /// <summary>The links, one JSON file each in the plugin's data folder,
    /// written atomically (temp file, flushed, then swapped in).</summary>
    public sealed class LinkStore
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly string _dir;
        private readonly object _gate = new object();
        private readonly Dictionary<string, LinkState> _links;
        private readonly List<string> _damaged = new List<string>();

        public string DirectoryPath => _dir;

        /// <summary>The files skipped at start (name only, never content).</summary>
        public IReadOnlyList<string> DamagedFiles
        {
            get { lock (_gate) return _damaged.ToList(); }
        }

        public LinkStore(string directory)
        {
            _dir = directory;
            Directory.CreateDirectory(_dir);
            _links = new Dictionary<string, LinkState>(StringComparer.OrdinalIgnoreCase);
            // A write interrupted by an older version could leave only its
            // temp file: it is the latest state, adopted if it reads well.
            foreach (var temp in Directory.GetFiles(_dir, "link-*.json" + AtomicFile.TempSuffix))
            {
                var path = temp.Substring(0, temp.Length - AtomicFile.TempSuffix.Length);
                try
                {
                    if (File.Exists(path) || Read(temp, path) == null) File.Delete(temp);
                    else File.Move(temp, path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Left there; the next save overwrites it.
                }
            }
            foreach (var path in Directory.GetFiles(_dir, "link-*.json"))
            {
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var state = Read(path, path);
                if (state == null)
                {
                    // A damaged file is skipped, never fatal: that user re-links.
                    _damaged.Add(Path.GetFileName(path));
                    continue;
                }
                _links[state.ServerUserId] = state;
            }
        }

        /// <summary>The link in [path], meant to be [target]; null when it does
        /// not read as one (no user id, or another user's file name).</summary>
        private static LinkState? Read(string path, string target)
        {
            try
            {
                var state = JsonSerializer.Deserialize<LinkState>(File.ReadAllText(path, Encoding.UTF8), Json);
                if (state == null || string.IsNullOrWhiteSpace(state.ServerUserId)) return null;
                if (!string.Equals("link-" + SafeName(state.ServerUserId) + ".json", Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
                    return null;
                state.Normalize();
                return state;
            }
            catch (Exception e) when (e is IOException || e is JsonException || e is UnauthorizedAccessException
                || e is NotSupportedException || e is InvalidOperationException || e is ArgumentException)
            {
                return null;
            }
        }

        public IReadOnlyList<LinkState> All()
        {
            lock (_gate) return _links.Values.ToList();
        }

        public LinkState? Get(string serverUserId)
        {
            lock (_gate) return _links.TryGetValue(serverUserId, out var s) ? s : null;
        }

        /// <summary>Write [state]. Refused (false) for an instance this store no
        /// longer holds — removed, or replaced by a newer link: a pass that
        /// was running when the user was unlinked cannot bring the link back.</summary>
        public bool Save(LinkState state)
        {
            lock (_gate)
            {
                if (state.Detached) return false;
                if (_links.TryGetValue(state.ServerUserId, out var current) && !ReferenceEquals(current, state)) return false;
                var path = PathFor(state.ServerUserId);
                AtomicFile.WriteAllText(path, JsonSerializer.Serialize(state, Json));
                _links[state.ServerUserId] = state;
                return true;
            }
        }

        public void Remove(string serverUserId)
        {
            lock (_gate)
            {
                if (_links.TryGetValue(serverUserId, out var current)) current.Detached = true;
                _links.Remove(serverUserId);
                AtomicFile.Delete(PathFor(serverUserId));
            }
        }

        private static string SafeName(string serverUserId) =>
            new string(serverUserId.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());

        private string PathFor(string serverUserId)
        {
            var safe = SafeName(serverUserId);
            if (safe.Length == 0) throw new ArgumentException("Invalid server user id.", nameof(serverUserId));
            return Path.Combine(_dir, "link-" + safe + ".json");
        }
    }

    /// <summary>A link's tokens, as the API client sees them.</summary>
    internal sealed class LinkSession : ISessionStore
    {
        private readonly LinkState _state;
        private readonly LinkStore _store;

        public LinkSession(LinkState state, LinkStore store)
        {
            _state = state;
            _store = store;
        }

        public string? AccessToken => _state.AccessToken;
        public string? RefreshToken => _state.RefreshToken;

        public void SaveTokens(string accessToken, string refreshToken)
        {
            // An unlinked user's rotated session is not kept anywhere.
            if (_state.Detached) return;
            _state.AccessToken = accessToken;
            if (refreshToken.Length > 0) _state.RefreshToken = refreshToken;
            _store.Save(_state);
        }

        public void Forget()
        {
            if (_state.Detached) return;
            _state.AccessToken = null;
            _state.RefreshToken = null;
            _state.LastError = "revoked";
            _store.Save(_state);
        }
    }
}
