using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Feedrion.MediaServer.Core
{
    // The library changes the server reports (a scan raises one per episode)
    // and the loop both plugins run: one place, so Jellyfin and Emby behave
    // alike. A change wakes the loop at once; the changes of the next
    // [LibraryBatchWindow] go together.
    public sealed partial class SyncEngine
    {
        /// <summary>Changes are gathered this long after the first one.</summary>
        public static readonly TimeSpan LibraryBatchWindow = TimeSpan.FromSeconds(30);
        /// <summary>A playback that just stopped is sent within this.</summary>
        public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

        private readonly object _changesGate = new object();
        // The last word about an item wins, as in the queues.
        private readonly Dictionary<int, LibraryItem?> _episodeChanges = new Dictionary<int, LibraryItem?>();
        private readonly Dictionary<string, MovieLibraryItem?> _movieChanges = new Dictionary<string, MovieLibraryItem?>(StringComparer.Ordinal);
        private DateTimeOffset? _changesSince;

        public void NoteEpisodeAdded(LibraryItem item) => Note(() => _episodeChanges[item.TvdbEpisodeId] = item);

        public void NoteEpisodeRemoved(int tvdbEpisodeId) => Note(() => _episodeChanges[tvdbEpisodeId] = null);

        public void NoteMovieAdded(MovieLibraryItem item) => Note(() => _movieChanges[item.ItemId] = item);

        public void NoteMovieRemoved(string itemId) => Note(() => _movieChanges[itemId] = null);

        private void Note(Action change)
        {
            bool first;
            lock (_changesGate)
            {
                change();
                first = _changesSince == null;
                if (first) _changesSince = Clock();
            }
            (_adapter as ILibraryCopies)?.InvalidateIndex();
            if (first) Wake();
        }

        /// <summary>Whether library changes wait to be handed to the queues.</summary>
        public bool HasLibraryChanges
        {
            get { lock (_changesGate) return _changesSince != null; }
        }

        /// <summary>How long the changes gathered so far still wait; zero when
        /// they are due, null when there are none.</summary>
        public TimeSpan? LibraryChangesDueIn()
        {
            lock (_changesGate)
            {
                if (_changesSince == null) return null;
                var left = LibraryBatchWindow - (Clock() - _changesSince.Value);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }

        /// <summary>Hand the gathered changes to every link's queue, saved on
        /// disk. They leave memory only once saved: a failure keeps them for
        /// the next call (and a stop calls this too).</summary>
        public void FlushLibraryChanges()
        {
            Dictionary<int, LibraryItem?> episodes;
            Dictionary<string, MovieLibraryItem?> movies;
            lock (_changesGate)
            {
                if (_changesSince == null) return;
                episodes = new Dictionary<int, LibraryItem?>(_episodeChanges);
                movies = new Dictionary<string, MovieLibraryItem?>(_movieChanges, StringComparer.Ordinal);
                _episodeChanges.Clear();
                _movieChanges.Clear();
                _changesSince = null;
            }
            try
            {
                RecordLibraryChange(
                    episodes.Values.Where(v => v != null).Select(v => v!).ToList(),
                    episodes.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList(),
                    wake: false);
                RecordMovieLibraryChange(
                    movies.Values.Where(v => v != null).Select(v => v!).ToList(),
                    movies.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList(),
                    wake: false);
            }
            catch (Exception)
            {
                lock (_changesGate)
                {
                    // Back, unless something newer about the same item came.
                    foreach (var kv in episodes)
                        if (!_episodeChanges.ContainsKey(kv.Key)) _episodeChanges[kv.Key] = kv.Value;
                    foreach (var kv in movies)
                        if (!_movieChanges.ContainsKey(kv.Key)) _movieChanges[kv.Key] = kv.Value;
                    if (_changesSince == null) _changesSince = Clock();
                }
                throw;
            }
        }

        /// <summary>The plugin's background loop: a pass now and then, sooner
        /// when something was queued; library changes are flushed before each
        /// pass. Returns when [ct] is cancelled.</summary>
        public async Task RunLoopAsync(Func<TimeSpan> interval, Action<Exception> onError, CancellationToken ct)
        {
            try
            {
                // Let the server finish starting before the first pass.
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        FlushLibraryChanges();
                        await RunOnceAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        onError(e);
                    }
                    var woken = await WaitForWorkAsync(interval(), ct).ConfigureAwait(false);
                    if (woken) await Task.Delay(Debounce, ct).ConfigureAwait(false);
                    var due = LibraryChangesDueIn();
                    if (due.HasValue && due.Value > TimeSpan.Zero) await Task.Delay(due.Value, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Server shutting down.
            }
        }
    }
}
