using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using ReTrak.Api.DataContracts;
using ReTrak.Api.DataContracts.BaseModel;
using ReTrak.Api.DataContracts.Scrobble;
using ReTrak.Api.DataContracts.Sync;
using ReTrak.Api.DataContracts.Sync.Collection;
using ReTrak.Model;
using ReTrak.Model.Enums;
using ReTrakEpisodeCollected = ReTrak.Api.DataContracts.Sync.Collection.ReTrakEpisodeCollected;
using ReTrakMovieCollected = ReTrak.Api.DataContracts.Sync.Collection.ReTrakMovieCollected;
using ReTrakShowCollected = ReTrak.Api.DataContracts.Sync.Collection.ReTrakShowCollected;

namespace ReTrak.Api;

/// <summary>
/// ReTrak API client class.
/// </summary>
public class ReTrakApi
{
    private const int MaxAttempts = 3;
    private const int MaxConsecutiveMisses = 5;

    private static readonly SemaphoreSlim _retrakResourcePool = new SemaphoreSlim(1, 1);
    private static readonly TimeSpan _tooManyRequestDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(60);

    private readonly ILogger<ReTrakApi> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServerApplicationHost _appHost;
    private readonly IUserManager _userManager;
    private readonly JsonSerializerOptions _jsonOptions = JsonDefaults.Options;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReTrakApi"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="httpClientFactory">The <see cref="IHttpClientFactory"/>.</param>
    /// <param name="appHost">The <see cref="IServerApplicationHost"/>.</param>
    /// <param name="userManager">The <see cref="IUserManager"/>.</param>
    public ReTrakApi(
        ILogger<ReTrakApi> logger,
        IHttpClientFactory httpClientFactory,
        IServerApplicationHost appHost,
        IUserManager userManager)
    {
        _httpClientFactory = httpClientFactory;
        _appHost = appHost;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets or sets the wait before retrying after a server failure.
    /// </summary>
    internal static TimeSpan ServerErrorDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Checks whether it's possible/allowed to sync a <see cref="BaseItem"/> for a <see cref="ReTrakUser"/>.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <param name="retrakUser">The ReTrak user to check for.</param>
    /// <returns><see cref="bool"/> indicating if it's possible/allowed to sync this item.</returns>
    public bool CanSync(BaseItem item, ReTrakUser retrakUser)
    {
        if (item.Path == null || item.LocationType == LocationType.Virtual)
        {
            return false;
        }

        if (retrakUser.LocationsExcluded != null
            && retrakUser.LocationsExcluded.Any(directory => IsInDirectory(item.Path, directory)))
        {
            return false;
        }

        if (item is Movie movie)
        {
            return movie.HasProviderId(MetadataProvider.Imdb)
                || movie.HasProviderId(MetadataProvider.Tmdb);
        }

        if (item is Episode episode
            && episode.Series != null
            && !episode.IsMissingEpisode
            && (episode.IndexNumber.HasValue
                || HasAnyProviderTvIds(episode)
            ))
        {
            var series = episode.Series;

            return HasAnyProviderTvIds(series);
        }

        return false;
    }

    /// <summary>
    /// Checks whether a path is a directory or lies inside it. Sibling directories sharing a prefix do not match.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <param name="directory">The directory.</param>
    /// <returns><see cref="bool"/> indicating if the path is inside the directory.</returns>
    internal static bool IsInDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        var root = directory.TrimEnd('/', '\\');
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && (path.Length == root.Length || path[root.Length] is '/' or '\\');
    }

    /// <summary>
    /// Report to ReTrak that a movie is being watched or has been watched.
    /// </summary>
    /// <param name="movie">The movie being watched/scrobbled.</param>
    /// <param name="mediaStatus">The <see cref="MediaStatus"/> indicating whether a movie is being watched or scrobbled.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/> who's watch progress is being updated.</param>
    /// <param name="progressPercent">The progress percentage.</param>
    /// <returns>A standard ReTrak response data contract.</returns>
    public async Task<ReTrakScrobbleResponse> SendMovieStatusUpdateAsync(Movie movie, MediaStatus mediaStatus, ReTrakUser retrakUser, float progressPercent)
    {
        var movieData = new ReTrakScrobbleMovie
        {
            AppDate = DateTimeOffset.Now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            AppVersion = _appHost.ApplicationVersionString,
            Progress = progressPercent,
            Movie = new ReTrakMovie
            {
                Title = movie.Name,
                Year = movie.ProductionYear,
                Ids = GetReTrakIMDBTMDBIds<Movie, ReTrakMovieId>(movie)
            }
        };

        string url;
        switch (mediaStatus)
        {
            case MediaStatus.Watching:
                url = ReTrakUris.ScrobbleStart;
                break;
            case MediaStatus.Paused:
                url = ReTrakUris.ScrobblePause;
                break;
            default:
                url = ReTrakUris.ScrobbleStop;
                break;
        }

        return await PostToReTrak<ReTrakScrobbleResponse>(url, movieData, retrakUser, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports to ReTrak that an episode is being watched or has been watched.
    /// </summary>
    /// <param name="episode">The <see cref="Episode"/> being watched.</param>
    /// <param name="mediaStatus">The <see cref="MediaStatus"/> indicating whether an episode is being watched or scrobbled.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/> who's watch progress is being updated.</param>
    /// <param name="progressPercent">The progress percentage.</param>
    /// <param name="useProviderIds"><see cref="bool"/> specifying if provider ids should be used for lookup or not.</param>
    /// <returns>Task{List{ReTrakScrobbleResponse}}.</returns>
    public async Task<List<ReTrakScrobbleResponse>> SendEpisodeStatusUpdateAsync(Episode episode, MediaStatus mediaStatus, ReTrakUser retrakUser, float progressPercent, bool useProviderIds = true)
    {
        var episodeDatas = new List<ReTrakScrobbleEpisode>();

        if (useProviderIds
            && episode.Series != null
            && HasAnyProviderTvIds(episode)
            && (!episode.IndexNumber.HasValue
                || !episode.IndexNumberEnd.HasValue
                || episode.IndexNumberEnd <= episode.IndexNumber))
        {
            var retrakEpisode = new ReTrakEpisode
            {
                Ids = GetReTrakTvIds<Episode, ReTrakEpisodeId>(episode)
            };

            if (episode.IndexNumber.HasValue)
            {
                retrakEpisode.Season = episode.GetSeasonNumber();
                retrakEpisode.Number = episode.IndexNumber.Value;
            }

            episodeDatas.Add(new ReTrakScrobbleEpisode
            {
                AppDate = DateTimeOffset.Now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                AppVersion = _appHost.ApplicationVersionString,
                Progress = progressPercent,
                Episode = retrakEpisode,
                Show = new ReTrakShow
                {
                    Title = episode.Series.Name,
                    Year = episode.Series.ProductionYear,
                    Ids = GetReTrakTvIds<Series, ReTrakShowId>(episode.Series)
                }
            });
        }
        else if (episode.IndexNumber.HasValue)
        {
            var indexNumber = episode.IndexNumber.Value;
            var finalNumber = (episode.IndexNumberEnd ?? episode.IndexNumber).Value;

            for (var number = indexNumber; number <= finalNumber; number++)
            {
                episodeDatas.Add(new ReTrakScrobbleEpisode
                {
                    AppDate = DateTimeOffset.Now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    AppVersion = _appHost.ApplicationVersionString,
                    Progress = progressPercent,
                    Episode = new ReTrakEpisode
                    {
                        Season = episode.GetSeasonNumber(),
                        Number = number
                    },
                    Show = new ReTrakShow
                    {
                        Title = episode.Series.Name,
                        Year = episode.Series.ProductionYear,
                        Ids = GetReTrakTvIds<Series, ReTrakShowId>(episode.Series)
                    }
                });
            }
        }

        string url;
        switch (mediaStatus)
        {
            case MediaStatus.Watching:
                url = ReTrakUris.ScrobbleStart;
                break;
            case MediaStatus.Paused:
                url = ReTrakUris.ScrobblePause;
                break;
            default:
                url = ReTrakUris.ScrobbleStop;
                break;
        }

        var responses = new List<ReTrakScrobbleResponse>();
        foreach (var retrakScrobbleEpisode in episodeDatas)
        {
            var response = await PostToReTrak<ReTrakScrobbleResponse>(url, retrakScrobbleEpisode, retrakUser, CancellationToken.None).ConfigureAwait(false);
            // Response can be empty if episode not found
            if (response is not null)
            {
                responses.Add(response);
            }
            else if (retrakScrobbleEpisode.Episode.Ids is not null)
            {
                // Try scrobbling without ids
                _logger.LogDebug("Resend episode status update, without episode ids");
                responses = await SendEpisodeStatusUpdateAsync(episode, mediaStatus, retrakUser, progressPercent, false).ConfigureAwait(false);
            }
        }

        return responses;
    }

    /// <summary>
    /// Add or remove a list of movies to/from the user's ReTrak library.
    /// </summary>
    /// <param name="movies">The movies to add or remove.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/> who's library is being updated.</param>
    /// <param name="eventType">The <see cref="EventType"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task with ReTrak sync response data contracts.</returns>
    public async Task<IReadOnlyList<ReTrakSyncResponse>> SendLibraryUpdateAsync(
        ICollection<Movie> movies,
        ReTrakUser retrakUser,
        EventType eventType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(movies);
        ArgumentOutOfRangeException.ThrowIfZero(movies.Count);
        ArgumentNullException.ThrowIfNull(retrakUser);

        var moviesPayload = movies.Select(m =>
        {
            var audioStream = m.GetMediaStreams().FirstOrDefault(x => x.Type == MediaStreamType.Audio);
            var retrakMovieCollected = new ReTrakMovieCollected
            {
                CollectedAt = m.DateCreated.ToISO8601(),
                Title = m.Name,
                Year = m.ProductionYear,
                Ids = GetReTrakIMDBTMDBIds<Movie, ReTrakMovieId>(m)
            };

            if (retrakUser.ExportMediaInfo)
            {
                var defaultVideoStream = m.GetDefaultVideoStream();
                retrakMovieCollected.AudioChannels = audioStream?.GetAudioChannels();
                retrakMovieCollected.Audio = audioStream?.GetCodecRepresetation();
                retrakMovieCollected.Resolution = defaultVideoStream?.GetResolution();
                retrakMovieCollected.Is3D = m.Is3D;
                retrakMovieCollected.Hdr = defaultVideoStream?.GetHdr();
                retrakMovieCollected.MediaType = Enums.ReTrakMediaType.digital;
            }

            return retrakMovieCollected;
        });

        var url = (eventType == EventType.Add || eventType == EventType.Update) ? ReTrakUris.SyncCollectionAdd : ReTrakUris.SyncCollectionRemove;
        var responses = new List<ReTrakSyncResponse>();
        foreach (var chunk in moviesPayload.Chunk(100))
        {
            await SendMovieChunkAsync(url, chunk, retrakUser, responses, 0, cancellationToken).ConfigureAwait(false);
        }

        return responses;
    }

    /// <summary>
    /// ReTrak rejects a whole batch with a 404 when a single movie can't be resolved,
    /// so a rejected batch is halved until only the unknown movies are left out.
    /// ReTrak also responds with a 404 when its metadata source is down, so splitting stops after a run of misses.
    /// </summary>
    /// <returns>The number of consecutive movies that were not found.</returns>
    private async Task<int> SendMovieChunkAsync(
        string url,
        ReTrakMovieCollected[] movies,
        ReTrakUser retrakUser,
        List<ReTrakSyncResponse> responses,
        int misses,
        CancellationToken cancellationToken)
    {
        var data = new ReTrakSyncCollected { Movies = movies };
        var response = await PostToReTrak<ReTrakSyncResponse>(url, data, retrakUser, cancellationToken).ConfigureAwait(false);
        if (response is not null)
        {
            responses.Add(response);
            return 0;
        }

        if (movies.Length == 1)
        {
            _logger.LogWarning("ReTrak could not resolve movie: {Title} ({Year})", movies[0].Title, movies[0].Year);

            // Movies without a TMDB id are only looked up in ReTrak's own catalog, so they say nothing about an outage
            if (movies[0].Ids.Tmdb is null)
            {
                return misses;
            }

            misses++;
            if (misses == MaxConsecutiveMisses)
            {
                _logger.LogWarning("ReTrak could not resolve {Count} movies in a row, skipping the rest of this batch", misses);
            }

            return misses;
        }

        var half = movies.Length / 2;
        misses = await SendMovieChunkAsync(url, movies[..half], retrakUser, responses, misses, cancellationToken).ConfigureAwait(false);
        return misses >= MaxConsecutiveMisses
            ? misses
            : await SendMovieChunkAsync(url, movies[half..], retrakUser, responses, misses, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Add or remove a list of episodes to/from the user's ReTrak library.
    /// </summary>
    /// <param name="episodes">The episodes to add or remove.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/> who's library is being updated.</param>
    /// <param name="eventType">The <see cref="EventType"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{IEnumerable{ReTrakSyncResponse}}.</returns>
    public async Task<IEnumerable<ReTrakSyncResponse>> SendLibraryUpdateAsync(
        ICollection<Episode> episodes,
        ReTrakUser retrakUser,
        EventType eventType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(episodes);
        ArgumentOutOfRangeException.ThrowIfZero(episodes.Count);
        ArgumentNullException.ThrowIfNull(retrakUser);

        var responses = new List<ReTrakSyncResponse>();
        var chunks = episodes.Chunk(100);
        foreach (var chunk in chunks)
        {
            var response = await SendLibraryUpdateInternalAsync(chunk, retrakUser, eventType, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                responses.Add(response);
            }
        }

        return responses;
    }

    private async Task<ReTrakSyncResponse> SendLibraryUpdateInternalAsync(
        IReadOnlyList<Episode> episodes,
        ReTrakUser retrakUser,
        EventType eventType,
        CancellationToken cancellationToken,
        bool useProviderIds = true)
    {
        var episodesPayload = new List<ReTrakEpisodeCollected>();
        var showPayload = new List<ReTrakShowCollected>();
        foreach (Episode episode in episodes)
        {
            var audioStream = episode.GetMediaStreams().FirstOrDefault(stream => stream.Type == MediaStreamType.Audio);
            var defaultVideoStream = episode.GetDefaultVideoStream();
            if (useProviderIds
                && HasAnyProviderTvIds(episode)
                && (!episode.IndexNumber.HasValue
                    || !episode.IndexNumberEnd.HasValue
                    || episode.IndexNumberEnd <= episode.IndexNumber))
            {
                var retrakEpisodeCollected = new ReTrakEpisodeCollected
                {
                    CollectedAt = episode.DateCreated.ToISO8601(),
                    Ids = GetReTrakTvIds<Episode, ReTrakEpisodeId>(episode)
                };

                if (retrakUser.ExportMediaInfo)
                {
                    retrakEpisodeCollected.AudioChannels = audioStream?.GetAudioChannels();
                    retrakEpisodeCollected.Audio = audioStream?.GetCodecRepresetation();
                    retrakEpisodeCollected.Resolution = defaultVideoStream?.GetResolution();
                    retrakEpisodeCollected.Is3D = episode.Is3D;
                    retrakEpisodeCollected.Hdr = defaultVideoStream?.GetHdr();
                    retrakEpisodeCollected.MediaType = Enums.ReTrakMediaType.digital;
                }

                episodesPayload.Add(retrakEpisodeCollected);
            }
            else if (episode.IndexNumber.HasValue)
            {
                var indexNumber = episode.IndexNumber.Value;
                var finalNumber = (episode.IndexNumberEnd ?? episode.IndexNumber).Value;
                var syncShow = FindShow(showPayload, episode.Series);
                if (syncShow == null)
                {
                    syncShow = new ReTrakShowCollected
                    {
                        Ids = GetReTrakTvIds<Series, ReTrakShowId>(episode.Series),
                        Seasons = new List<ReTrakSeasonCollected>()
                    };

                    showPayload.Add(syncShow);
                }

                var syncSeason = syncShow.Seasons.FirstOrDefault(season => season.Number == episode.GetSeasonNumber());
                if (syncSeason == null)
                {
                    syncSeason = new ReTrakSeasonCollected
                    {
                        Number = episode.GetSeasonNumber(),
                        Episodes = new List<ReTrakEpisodeCollected>()
                    };

                    syncShow.Seasons.Add(syncSeason);
                }

                for (var number = indexNumber; number <= finalNumber; number++)
                {
                    var ids = new ReTrakEpisodeId();

                    if (number == indexNumber)
                    {
                        // Omit this from the rest because then we end up attaching the provider ids of the first episode to the subsequent ones
                        ids = GetReTrakTvIds<Episode, ReTrakEpisodeId>(episode);
                    }

                    var retrakEpisodeCollected = new ReTrakEpisodeCollected
                    {
                        Number = number,
                        CollectedAt = episode.DateCreated.ToISO8601(),
                        Ids = ids
                    };

                    if (retrakUser.ExportMediaInfo)
                    {
                        retrakEpisodeCollected.AudioChannels = audioStream?.GetAudioChannels();
                        retrakEpisodeCollected.Audio = audioStream?.GetCodecRepresetation();
                        retrakEpisodeCollected.Resolution = defaultVideoStream?.GetResolution();
                        retrakEpisodeCollected.Is3D = episode.Is3D;
                        retrakEpisodeCollected.Hdr = defaultVideoStream?.GetHdr();
                        retrakEpisodeCollected.MediaType = Enums.ReTrakMediaType.digital;
                    }

                    syncSeason.Episodes.Add(retrakEpisodeCollected);
                }
            }
        }

        var data = new ReTrakSyncCollected
        {
            Episodes = episodesPayload,
            Shows = showPayload
        };

        var url = (eventType == EventType.Add || eventType == EventType.Update) ? ReTrakUris.SyncCollectionAdd : ReTrakUris.SyncCollectionRemove;
        var response = await PostToReTrak<ReTrakSyncResponse>(url, data, retrakUser, cancellationToken).ConfigureAwait(false);
        if (useProviderIds && response?.NotFound?.Episodes?.Count > 0)
        {
            // Send subset of episodes back to ReTrak to try without ids
            var notFoundEpisodes = FindNotFoundEpisodes(episodes, response);
            if (notFoundEpisodes.Count > 0)
            {
                _logger.LogDebug("Resend episodes Library update, without episode ids");
                await SendLibraryUpdateInternalAsync(notFoundEpisodes, retrakUser, eventType, cancellationToken, false).ConfigureAwait(false);
            }
        }

        return response;
    }

    /// <summary>
    /// Add or remove a show/series to/from the user's ReTrak library.
    /// </summary>
    /// <param name="show">The show/series to add or remove.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/> who's library is being updated.</param>
    /// <param name="eventType">The <see cref="EventType"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{ReTrakSyncResponse}.</returns>
    public async Task<ReTrakSyncResponse> SendLibraryUpdateAsync(
        Series show,
        ReTrakUser retrakUser,
        EventType eventType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(retrakUser);

        var showPayload = new List<ReTrakShowCollected>
        {
            new ReTrakShowCollected
            {
                Title = show.Name,
                Year = show.ProductionYear,
                Ids = GetReTrakTvIds<Series, ReTrakShowId>(show)
            }
        };

        var data = new ReTrakSyncCollected
        {
            Shows = showPayload
        };

        var url = (eventType == EventType.Add || eventType == EventType.Update) ? ReTrakUris.SyncCollectionAdd : ReTrakUris.SyncCollectionRemove;
        return await PostToReTrak<ReTrakSyncResponse>(url, data, retrakUser, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Get all watched movies.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Watched.ReTrakMovieWatched}}.</returns>
    public async Task<List<DataContracts.Users.Watched.ReTrakMovieWatched>> SendGetAllWatchedMoviesRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Watched.ReTrakMovieWatched>>(ReTrakUris.WatchedMovies, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Users.Watched.ReTrakMovieWatched>();
    }

    /// <summary>
    /// Get watched shows.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Watched.ReTrakShowWatched}}.</returns>
    public async Task<List<DataContracts.Users.Watched.ReTrakShowWatched>> SendGetWatchedShowsRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Watched.ReTrakShowWatched>>(ReTrakUris.WatchedShows, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Users.Watched.ReTrakShowWatched>();
    }

    /// <summary>
    /// Get watched movies history.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Sync.History.ReTrakMovieWatchedHistory}}.</returns>
    public async Task<List<DataContracts.Sync.History.ReTrakMovieWatchedHistory>> SendGetWatchedMoviesHistoryRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrakWithPaging<DataContracts.Sync.History.ReTrakMovieWatchedHistory>(ReTrakUris.SyncWatchedMoviesHistory, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Sync.History.ReTrakMovieWatchedHistory>();
    }

    /// <summary>
    /// Get watched episodes history.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Sync.History.ReTrakEpisodeWatchedHistory}}.</returns>
    public async Task<List<DataContracts.Sync.History.ReTrakEpisodeWatchedHistory>> SendGetWatchedEpisodesHistoryRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrakWithPaging<DataContracts.Sync.History.ReTrakEpisodeWatchedHistory>(ReTrakUris.SyncWatchedEpisodesHistory, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Sync.History.ReTrakEpisodeWatchedHistory>();
    }

    /// <summary>
    /// Get all paused movies.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Playback.ReTrakMoviePaused}}.</returns>
    public async Task<List<DataContracts.Users.Playback.ReTrakMoviePaused>> SendGetAllPausedMoviesRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Playback.ReTrakMoviePaused>>(ReTrakUris.PausedMovies, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Users.Playback.ReTrakMoviePaused>();
    }

    /// <summary>
    /// Get paused episodes.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Playback.ReTrakEpisodePaused}}.</returns>
    public async Task<List<DataContracts.Users.Playback.ReTrakEpisodePaused>> SendGetPausedEpisodesRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Playback.ReTrakEpisodePaused>>(ReTrakUris.PausedEpisodes, retrakUser, cancellationToken).ConfigureAwait(false)
            ?? new List<DataContracts.Users.Playback.ReTrakEpisodePaused>();
    }

    /// <summary>
    /// Get collected movies.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Collection.ReTrakMovieCollected}}.</returns>
    public async Task<List<DataContracts.Users.Collection.ReTrakMovieCollected>> SendGetAllCollectedMoviesRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Collection.ReTrakMovieCollected>>(ReTrakUris.CollectedMovies, retrakUser, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Get collected shows.
    /// </summary>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    /// <returns>Task{List{DataContracts.Users.Collection.ReTrakShowCollected}}.</returns>
    public async Task<List<DataContracts.Users.Collection.ReTrakShowCollected>> SendGetCollectedShowsRequest(ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        return await GetFromReTrak<List<DataContracts.Users.Collection.ReTrakShowCollected>>(ReTrakUris.CollectedShows, retrakUser, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> GetFromReTrak<T>(string url, ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        var httpClient = GetHttpClient();

        if (retrakUser != null)
        {
            await SetRequestHeaders(httpClient, retrakUser).ConfigureAwait(false);
        }

        await _retrakResourcePool.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var response = await RetryHttpRequest(() => httpClient.GetAsync(url, cancellationToken), cancellationToken, retryServerError: true).ConfigureAwait(false);

            // A missing endpoint must not look like an empty list: the import would mark everything as unwatched
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _retrakResourcePool.Release();
        }
    }

    private async Task<List<T>> GetFromReTrakWithPaging<T>(string url, ReTrakUser retrakUser, CancellationToken cancellationToken)
    {
        var httpClient = GetHttpClient();
        var page = 1;
        var result = new List<T>();

        if (retrakUser != null)
        {
            await SetRequestHeaders(httpClient, retrakUser).ConfigureAwait(false);
        }

        await _retrakResourcePool.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            while (true)
            {
                var urlWithPage = url.Replace("{page}", page.ToString(CultureInfo.InvariantCulture), StringComparison.InvariantCulture);
                using var response = await RetryHttpRequest(() => httpClient.GetAsync(urlWithPage, cancellationToken), cancellationToken, retryServerError: true).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var tmpResult = await response.Content.ReadFromJsonAsync<List<T>>(_jsonOptions, cancellationToken).ConfigureAwait(false);
                if (tmpResult != null && tmpResult.Count > 0)
                {
                    result.AddRange(tmpResult);
                }

                var pageCount = GetPaginationPageCount(response, page);
                if (tmpResult == null || tmpResult.Count == 0 || page >= pageCount)
                {
                    break;
                }

                page++;
            }

            return result;
        }
        finally
        {
            _retrakResourcePool.Release();
        }
    }

    /// <summary>
    /// Posts data to url, authenticating with <see cref="ReTrakUser"/>.
    /// </summary>
    /// <param name="url">The URL.</param>
    /// <param name="data">The data object.</param>
    /// <param name="retrakUser">The <see cref="ReTrakUser"/>.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
    private async Task<T> PostToReTrak<T>(
        string url,
        object data,
        ReTrakUser retrakUser,
        CancellationToken cancellationToken)
    {
        if (retrakUser != null && retrakUser.ExtraLogging)
        {
            _logger.LogDebug("{@JsonData}", data);
        }

        var httpClient = GetHttpClient();

        if (retrakUser != null)
        {
            await SetRequestHeaders(httpClient, retrakUser).ConfigureAwait(false);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, _jsonOptions);
        using var content = new ByteArrayContent(bytes);
        content.Headers.Add(HeaderNames.ContentType, MediaTypeNames.Application.Json);

        await _retrakResourcePool.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var response = await RetryHttpRequest(
                () => httpClient.PostAsync(url, content, cancellationToken),
                cancellationToken,
                retryTimeouts: url != ReTrakUris.ScrobbleStop).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return default(T);
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception handled in PostToReTrak");
            throw;
        }
        finally
        {
            _retrakResourcePool.Release();
        }
    }

    /// <summary>
    /// Sends a request, retrying transient failures.
    /// A request that timed out may still have been processed, so timeouts must not be retried when repeating it adds a play.
    /// The same goes for a plain server error, which is only retried when reading.
    /// </summary>
    private async Task<HttpResponseMessage> RetryHttpRequest(
        Func<Task<HttpResponseMessage>> function,
        CancellationToken cancellationToken,
        bool retryTimeouts = true,
        bool retryServerError = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await function().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts
                && !cancellationToken.IsCancellationRequested
                && (retryTimeouts || ex is not OperationCanceledException))
            {
                _logger.LogDebug(ex, "Request to ReTrak failed - retrying");
                continue;
            }

            TimeSpan delay;
            switch (response.StatusCode)
            {
                case HttpStatusCode.TooManyRequests:
                    delay = response.Headers.RetryAfter?.Delta ?? _tooManyRequestDelay;
                    delay = delay > _maxRetryDelay ? _maxRetryDelay : delay;
                    break;
                case HttpStatusCode.BadGateway:
                case HttpStatusCode.ServiceUnavailable:
                case HttpStatusCode.GatewayTimeout when retryTimeouts:
                case HttpStatusCode.InternalServerError when retryServerError:
                    delay = ServerErrorDelay;
                    break;
                default:
                    return response;
            }

            if (attempt == MaxAttempts)
            {
                return response;
            }

            _logger.LogDebug("ReTrak responded with {StatusCode} - waiting {Time}s", response.StatusCode, delay.TotalSeconds);
            response.Dispose();
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static int GetPaginationPageCount(HttpResponseMessage response, int currentPage)
    {
        if (response.Headers.TryGetValues("X-Pagination-Page-Count", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pageCount))
        {
            return pageCount;
        }

        return currentPage;
    }

    private HttpClient GetHttpClient()
    {
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        client.DefaultRequestHeaders.Add("retrak-api-version", "2");
        client.DefaultRequestHeaders.Add("retrak-api-key", ReTrakUris.Id);
        return client;
    }

    private Task SetRequestHeaders(HttpClient httpClient, ReTrakUser retrakUser)
    {
        if (!string.IsNullOrEmpty(retrakUser.AccessToken))
        {
            httpClient.DefaultRequestHeaders.Add(HeaderNames.Authorization, "Bearer " + retrakUser.AccessToken);
        }

        return Task.CompletedTask;
    }

    private static TReturn GetReTrakIMDBTMDBIds<TInput, TReturn>(TInput mediaObject)
        where TInput : IHasProviderIds
        where TReturn : ReTrakIMDBandTMDBId, new()
    {
        return new TReturn
        {
            Imdb = mediaObject.GetProviderId(MetadataProvider.Imdb),
            Tmdb = mediaObject.GetProviderId(MetadataProvider.Tmdb).ConvertToInt()
        };
    }

    private static TReturn GetReTrakTvIds<TInput, TReturn>(TInput mediaObject)
        where TInput : IHasProviderIds
        where TReturn : ReTrakTVId, new()
    {
        TReturn retval = GetReTrakIMDBTMDBIds<TInput, TReturn>(mediaObject);
        retval.Tvdb = mediaObject.GetProviderId(MetadataProvider.Tvdb).ConvertToInt();
        retval.Tvrage = mediaObject.GetProviderId(MetadataProvider.TvRage).ConvertToInt();
        return retval;
    }

    private static TReTrakShow FindShow<TReTrakShow>(ICollection<TReTrakShow> shows, Series series)
        where TReTrakShow : ReTrakShow
    {
        return shows.FirstOrDefault(
            sre => sre.Ids != null
                   && sre.Ids.Imdb == series.GetProviderId(MetadataProvider.Imdb)
                   && sre.Ids.Tmdb == series.GetProviderId(MetadataProvider.Tmdb).ConvertToInt()
                   && sre.Ids.Tvdb == series.GetProviderId(MetadataProvider.Tvdb).ConvertToInt()
                   && sre.Ids.Tvrage == series.GetProviderId(MetadataProvider.TvRage).ConvertToInt());
    }

    internal bool HasAnyProviderTvIds(BaseItem item)
    {
        return item.HasProviderId(MetadataProvider.Imdb)
               || item.HasProviderId(MetadataProvider.Tmdb)
               || item.HasProviderId(MetadataProvider.Tvdb)
               || item.HasProviderId(MetadataProvider.TvRage);
    }

    private bool HasAnyProviderTvIds(ReTrakTVId item)
    {
        return !string.IsNullOrEmpty(item.Imdb)
               || item.Tmdb.HasValue
               || item.Tvdb.HasValue
               || item.Tvrage.HasValue;
    }

    private List<Episode> FindNotFoundEpisodes(IReadOnlyList<Episode> episodeChunk, ReTrakSyncResponse retrakSyncResponse)
    {
        var episodes = new List<Episode>();
        foreach (ReTrakEpisode retrakEpisode in retrakSyncResponse.NotFound.Episodes.Where(episode => episode.Ids is not null && HasAnyProviderTvIds(episode.Ids)))
        {
            var notFoundEpisode = episodeChunk.FirstOrDefault(episode =>
                (episode.TryGetProviderId(MetadataProvider.Imdb, out var imdbId)
                 && imdbId == retrakEpisode.Ids.Imdb)
                || (episode.TryGetProviderId(MetadataProvider.Tmdb, out var tmdbId)
                    && tmdbId == retrakEpisode.Ids.Tmdb?.ToString(CultureInfo.InvariantCulture))
                || (episode.TryGetProviderId(MetadataProvider.Tvdb, out var tvdbId)
                    && tvdbId == retrakEpisode.Ids.Tvdb?.ToString(CultureInfo.InvariantCulture))
                || (episode.TryGetProviderId(MetadataProvider.TvRage, out var tvRageId)
                    && tvRageId == retrakEpisode.Ids.Tvrage?.ToString(CultureInfo.InvariantCulture)));

            if (notFoundEpisode != null)
            {
                episodes.Add(notFoundEpisode);
            }
        }

        return episodes;
    }
}
