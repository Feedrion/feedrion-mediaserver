using System;
using System.Collections.Generic;
using System.Linq;

namespace Feedrion.MediaServer.Core
{
    /// <summary>The episodes and films of the last library listing, by every
    /// key they answer to. A key may name several copies (the same episode in
    /// two libraries): all are kept, in a stable order, so the choice of copy
    /// can follow a link's libraries. Shared by both adapters.</summary>
    public sealed class LibraryIndex
    {
        public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

        private readonly Dictionary<string, List<LibraryItem>> _episodes;
        private readonly Dictionary<string, List<MovieLibraryItem>> _movies;

        private LibraryIndex(Dictionary<string, List<LibraryItem>> episodes, Dictionary<string, List<MovieLibraryItem>> movies)
        {
            _episodes = episodes;
            _movies = movies;
        }

        public static LibraryIndex Episodes(IEnumerable<LibraryItem> items)
        {
            var index = new Dictionary<string, List<LibraryItem>>(StringComparer.Ordinal);
            foreach (var item in items.OrderBy(i => i.ItemId, StringComparer.Ordinal))
            {
                Add(index, "e" + item.TvdbEpisodeId, item);
                if (item.Season.HasValue && item.Number.HasValue)
                    Add(index, "s" + item.TvdbSeriesId + ":" + item.Season + ":" + item.Number, item);
            }
            return new LibraryIndex(index, new Dictionary<string, List<MovieLibraryItem>>());
        }

        public static LibraryIndex Movies(IEnumerable<MovieLibraryItem> items)
        {
            var index = new Dictionary<string, List<MovieLibraryItem>>(StringComparer.Ordinal);
            foreach (var item in items.OrderBy(i => i.ItemId, StringComparer.Ordinal))
                foreach (var key in MovieIds.AllKeys(item.TvdbId, item.ImdbId, item.TmdbId))
                    Add(index, key, item);
            return new LibraryIndex(new Dictionary<string, List<LibraryItem>>(), index);
        }

        private static void Add<T>(Dictionary<string, List<T>> index, string key, T item)
        {
            if (!index.TryGetValue(key, out var list)) index[key] = list = new List<T>(1);
            list.Add(item);
        }

        /// <summary>Every copy of an episode: by its TheTVDB id when it has
        /// one the listing knows, else by series, season and number.</summary>
        public IReadOnlyList<LibraryItem> EpisodeCopies(int tvdbSeriesId, int? tvdbEpisodeId, int? season, int? number)
        {
            if (tvdbEpisodeId.HasValue && _episodes.TryGetValue("e" + tvdbEpisodeId.Value, out var byId)) return byId;
            if (season.HasValue && number.HasValue
                && _episodes.TryGetValue("s" + tvdbSeriesId + ":" + season + ":" + number, out var byNumber)) return byNumber;
            return Array.Empty<LibraryItem>();
        }

        /// <summary>Every copy of a film, under any of its ids; a copy whose
        /// ids disagree with the watch's is not the same film.</summary>
        public IReadOnlyList<MovieLibraryItem> MovieCopies(int? tvdb, string? imdb, string? tmdb)
        {
            var found = new List<MovieLibraryItem>();
            foreach (var key in MovieIds.AllKeys(tvdb, imdb, tmdb))
            {
                if (!_movies.TryGetValue(key, out var list)) continue;
                foreach (var item in list)
                    if (!found.Contains(item) && MovieIds.SameFilm(item.TvdbId, item.ImdbId, item.TmdbId, tvdb, imdb, tmdb))
                        found.Add(item);
            }
            return found.OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList();
        }

        /// <summary>The copies [covers] accepts, in a stable order: the ones
        /// the reverse sync may touch. None when no copy is in the link's
        /// libraries — never a copy outside them.</summary>
        public static IReadOnlyList<T> Covered<T>(IEnumerable<T> copies, Func<T, IReadOnlyList<string>?> libraries, Func<IReadOnlyList<string>?, bool> covers) =>
            copies.Where(c => covers(libraries(c))).ToList();
    }
}
