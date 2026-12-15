using System;
using System.Threading;
using System.Threading.Tasks;
using Feedrion.MediaServer.Core;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Feedrion
{
    /// <summary>Listens to Jellyfin and runs the sync loop.</summary>
    public sealed class FeedrionSyncService : BackgroundService
    {
        private readonly SyncEngine _engine;
        private readonly JellyfinAdapter _adapter;
        private readonly ISessionManager _sessions;
        private readonly IUserDataManager _userData;
        private readonly ILibraryManager _library;
        private readonly ILogger<FeedrionSyncService> _logger;

        public FeedrionSyncService(
            SyncEngine engine, JellyfinAdapter adapter, ISessionManager sessions, IUserDataManager userData,
            ILibraryManager library, ILogger<FeedrionSyncService> logger)
        {
            _engine = engine;
            _adapter = adapter;
            _sessions = sessions;
            _userData = userData;
            _library = library;
            _logger = logger;
        }

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            _sessions.PlaybackStopped += OnPlaybackStopped;
            _userData.UserDataSaved += OnUserDataSaved;
            _library.ItemAdded += OnItemAdded;
            _library.ItemRemoved += OnItemRemoved;
            return base.StartAsync(cancellationToken);
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            _sessions.PlaybackStopped -= OnPlaybackStopped;
            _userData.UserDataSaved -= OnUserDataSaved;
            _library.ItemAdded -= OnItemAdded;
            _library.ItemRemoved -= OnItemRemoved;
            try
            {
                // What a scan reported and the loop has not handed over yet
                // is saved in the queues, not lost with the process.
                _engine.FlushLibraryChanges();
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Feedrion: could not save the last library changes");
            }
            return base.StopAsync(cancellationToken);
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            _engine.RunLoopAsync(
                () => TimeSpan.FromMinutes(Math.Max(5, Plugin.Instance?.Configuration.SyncIntervalMinutes ?? 15)),
                e => _logger.LogWarning(e, "Feedrion: sync pass failed"),
                stoppingToken);

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
        {
            try
            {
                if (e.Item is Movie movie)
                {
                    var film = _adapter.MovieReference(movie);
                    if (film == null) return;
                    var played = Scrobble.PlayedPercent(e.PlaybackPositionTicks, movie.RunTimeTicks);
                    foreach (var user in e.Users)
                        _engine.RecordMoviePlayback(JellyfinAdapter.UserKey(user.Id), film, played, e.PlayedToCompletion);
                    return;
                }
                if (e.Item is not Episode episode) return;
                var reference = _adapter.Reference(episode);
                if (reference == null) return;
                var percent = Scrobble.PlayedPercent(e.PlaybackPositionTicks, episode.RunTimeTicks);
                foreach (var user in e.Users)
                    _engine.RecordPlayback(JellyfinAdapter.UserKey(user.Id), reference, percent, e.PlayedToCompletion);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Feedrion: could not record a playback");
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            // The reader's own « mark played / unplayed », and the server's
            // own « played » at the end of a playback: a stop event can carry
            // no position, or one already reset to 0, and the episode then
            // never reached Feedrion although the server shows it watched.
            var finished = e.SaveReason == UserDataSaveReason.PlaybackFinished;
            if (e.SaveReason != UserDataSaveReason.TogglePlayed && !finished) return;
            if (e.Item is Movie movie)
            {
                try
                {
                    var film = _adapter.MovieReference(movie);
                    if (film == null || e.UserData == null) return;
                    var key = JellyfinAdapter.UserKey(e.UserId);
                    if (finished)
                    {
                        if (e.UserData.Played) _engine.RecordMoviePlayedByServer(key, film);
                        return;
                    }
                    _engine.RecordMoviePlayedToggle(key, film, e.UserData.Played);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Feedrion: could not record a played mark");
                }
                return;
            }
            if (e.Item is not Episode episode) return;
            try
            {
                var reference = _adapter.Reference(episode);
                if (reference == null || e.UserData == null) return;
                if (finished)
                {
                    if (e.UserData.Played)
                        _engine.RecordPlayedByServer(JellyfinAdapter.UserKey(e.UserId), reference);
                    return;
                }
                _engine.RecordPlayedToggle(JellyfinAdapter.UserKey(e.UserId), reference, e.UserData.Played);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Feedrion: could not record a played mark");
            }
        }

        private void OnItemAdded(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item is Movie)
            {
                try
                {
                    var film = _adapter.MovieItem(e.Item);
                    if (film == null) return;
                    _engine.NoteMovieAdded(film);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Feedrion: could not read an added film");
                }
                return;
            }
            LibraryItem? item;
            try
            {
                item = _adapter.Item(e.Item);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Feedrion: could not read an added episode");
                return;
            }
            if (item == null) return;
            _engine.NoteEpisodeAdded(item);
        }

        private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item is Movie)
            {
                _engine.NoteMovieRemoved(e.Item.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            var reference = JellyfinAdapter.ToRef(e.Item);
            if (reference?.TvdbEpisodeId == null) return;
            _engine.NoteEpisodeRemoved(reference.TvdbEpisodeId.Value);
        }
    }
}
