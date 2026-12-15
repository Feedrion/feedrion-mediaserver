using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Feedrion.MediaServer.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Feedrion
{
    /// <summary>Listens to Emby and runs the sync loop — the twin of the Jellyfin
    /// plugin's hosted service.</summary>
    public sealed class FeedrionEntryPoint : IServerEntryPoint
    {
        private static readonly object StartGate = new object();

        private readonly ISessionManager _sessions;
        private readonly IUserDataManager _userData;
        private readonly ILibraryManager _library;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private HttpClient? _http;
        private bool _hooked;

        // Takes its dependencies and nothing else: a constructor that throws is
        // dropped by Emby without a word, and the plugin then never starts.
        public FeedrionEntryPoint(
            ISessionManager sessions, IUserDataManager userData, ILibraryManager library,
            IUserManager users, IServerApplicationHost host, ILogManager logs)
        {
            _sessions = sessions;
            _userData = userData;
            _library = library;
            _logger = logs.GetLogger("Feedrion");
            Users = users;
            Host = host;
        }

        /// <summary>The running instance, for the REST service (Emby resolves
        /// services and entry points separately).</summary>
        public static FeedrionEntryPoint? Instance { get; private set; }

        /// <summary>Why the last start failed, for the configuration page.</summary>
        public static string? StartupError { get; private set; }

        public SyncEngine Engine { get; private set; } = null!;
        public EmbyAdapter Adapter { get; private set; } = null!;
        public IUserManager Users { get; }
        public IServerApplicationHost Host { get; }

        /// <summary>The running instance, started here if Emby never ran its
        /// entry point — the plugin must not depend on that alone (seen on
        /// Emby 4.11: the page answered, the engine did not exist).</summary>
        public static FeedrionEntryPoint Ensure(
            ISessionManager sessions, IUserDataManager userData, ILibraryManager library,
            IUserManager users, IServerApplicationHost host, ILogManager logs)
        {
            var running = Instance;
            if (running != null) return running;
            new FeedrionEntryPoint(sessions, userData, library, users, host, logs).Run();
            return Instance ?? throw new InvalidOperationException(
                "Feedrion could not start: " + (StartupError ?? "unknown error") + ".");
        }

        public void Run()
        {
            lock (StartGate)
            {
                if (Instance != null) return;
                try
                {
                    var plugin = Plugin.Instance ?? throw new InvalidOperationException("Feedrion plugin not loaded.");
                    _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                    _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                        "Feedrion-Emby/" + typeof(Plugin).Assembly.GetName().Version?.ToString(3));
                    Adapter = new EmbyAdapter(_library, Users, _userData, Host);
                    Engine = new SyncEngine(
                        Adapter,
                        new LinkStore(Path.Combine(plugin.DataFolderPath, "links")),
                        _http,
                        () => plugin.Configuration.ApiBaseUrl,
                        (message, error) => _logger.ErrorException(message, error ?? new Exception(message)))
                    {
                        IgnoredSeries = () => plugin.Configuration.IgnoredTvdbSeriesIds ?? Array.Empty<int>(),
                    };
                    _sessions.PlaybackStopped += OnPlaybackStopped;
                    _userData.UserDataSaved += OnUserDataSaved;
                    _library.ItemAdded += OnItemAdded;
                    _library.ItemRemoved += OnItemRemoved;
                    _hooked = true;
                    Instance = this;
                    StartupError = null;
                    _logger.Info("Feedrion: started");
                }
                catch (Exception e)
                {
                    StartupError = e.GetType().Name + ": " + e.Message;
                    _logger.ErrorException("Feedrion: could not start", e);
                    _http?.Dispose();
                    return;
                }
            }
            _ = Task.Run(() => LoopAsync(_stop.Token));
        }

        public void Dispose()
        {
            if (_hooked)
            {
                _sessions.PlaybackStopped -= OnPlaybackStopped;
                _userData.UserDataSaved -= OnUserDataSaved;
                _library.ItemAdded -= OnItemAdded;
                _library.ItemRemoved -= OnItemRemoved;
                _hooked = false;
                try
                {
                    // What a scan reported and the loop has not handed over yet
                    // is saved in the queues, not lost with the process.
                    Engine.FlushLibraryChanges();
                }
                catch (Exception e)
                {
                    _logger.ErrorException("Feedrion: could not save the last library changes", e);
                }
            }
            if (Instance == this) Instance = null;
            _stop.Cancel();
            _http?.Dispose();
        }

        private Task LoopAsync(CancellationToken ct) =>
            Engine.RunLoopAsync(
                () => TimeSpan.FromMinutes(Math.Max(5, Plugin.Instance?.Configuration.SyncIntervalMinutes ?? 15)),
                e => _logger.ErrorException("Feedrion: sync pass failed", e),
                ct);

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
        {
            try
            {
                if (e.Item is Movie movie)
                {
                    var film = Adapter.MovieReference(movie);
                    if (film == null) return;
                    var played = Scrobble.PlayedPercent(e.PlaybackPositionTicks, movie.RunTimeTicks);
                    foreach (var user in e.Users)
                        Engine.RecordMoviePlayback(EmbyAdapter.UserKey(user), film, played, e.PlayedToCompletion);
                    return;
                }
                if (!(e.Item is Episode episode)) return;
                var reference = Adapter.Reference(episode);
                if (reference == null) return;
                var percent = Scrobble.PlayedPercent(e.PlaybackPositionTicks, episode.RunTimeTicks);
                foreach (var user in e.Users)
                    Engine.RecordPlayback(EmbyAdapter.UserKey(user), reference, percent, e.PlayedToCompletion);
            }
            catch (Exception ex)
            {
                _logger.ErrorException("Feedrion: could not record a playback", ex);
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            // The reader's own « mark played / unplayed », and Emby's own
            // « played » at the end of a playback — a stop event can carry no
            // position, or one Emby already reset to 0 (owner, 01/11/2026:
            // « j'ai regardé un épisode sur Emby et pourtant ça n'a pas envoyé
            // le vu ; le marquer non vu puis vu l'a fait »).
            var finished = e.SaveReason == UserDataSaveReason.PlaybackFinished;
            if ((e.SaveReason != UserDataSaveReason.TogglePlayed && !finished) || e.User == null) return;
            if (e.Item is Movie movie)
            {
                try
                {
                    var film = Adapter.MovieReference(movie);
                    if (film == null || e.UserData == null) return;
                    var key = EmbyAdapter.UserKey(e.User);
                    if (finished)
                    {
                        if (e.UserData.Played) Engine.RecordMoviePlayedByServer(key, film);
                        return;
                    }
                    Engine.RecordMoviePlayedToggle(key, film, e.UserData.Played);
                }
                catch (Exception ex)
                {
                    _logger.ErrorException("Feedrion: could not record a played mark", ex);
                }
                return;
            }
            if (!(e.Item is Episode episode)) return;
            try
            {
                var reference = Adapter.Reference(episode);
                if (reference == null || e.UserData == null) return;
                if (finished)
                {
                    if (e.UserData.Played) Engine.RecordPlayedByServer(EmbyAdapter.UserKey(e.User), reference);
                    return;
                }
                Engine.RecordPlayedToggle(EmbyAdapter.UserKey(e.User), reference, e.UserData.Played);
            }
            catch (Exception ex)
            {
                _logger.ErrorException("Feedrion: could not record a played mark", ex);
            }
        }

        private void OnItemAdded(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item is Movie)
            {
                try
                {
                    var film = Adapter.MovieItem(e.Item);
                    if (film == null) return;
                    Engine.NoteMovieAdded(film);
                }
                catch (Exception ex)
                {
                    _logger.ErrorException("Feedrion: could not read an added film", ex);
                }
                return;
            }
            LibraryItem? item;
            try
            {
                item = Adapter.Item(e.Item);
            }
            catch (Exception ex)
            {
                _logger.ErrorException("Feedrion: could not read an added episode", ex);
                return;
            }
            if (item == null) return;
            Engine.NoteEpisodeAdded(item);
        }

        private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item is Movie)
            {
                Engine.NoteMovieRemoved(e.Item.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            var reference = EmbyAdapter.ToRef(e.Item);
            if (reference?.TvdbEpisodeId == null) return;
            Engine.NoteEpisodeRemoved(reference.TvdbEpisodeId.Value);
        }
    }
}
