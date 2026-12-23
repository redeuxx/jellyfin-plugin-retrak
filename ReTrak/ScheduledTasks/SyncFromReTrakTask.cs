using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using ReTrak.Api;
using ReTrak.Api.DataContracts.BaseModel;
using ReTrak.Api.DataContracts.Sync.History;
using ReTrak.Api.DataContracts.Users.Playback;
using ReTrak.Api.DataContracts.Users.Watched;
using ReTrak.Helpers;
using ReTrak.Model;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;

namespace ReTrak.ScheduledTasks;

/// <summary>
/// Task that will Sync each users ReTrak profile with their local library. This task will only include
/// watched states.
/// </summary>
public class SyncFromReTrakTask : IScheduledTask
{
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SyncFromReTrakTask> _logger;
    private readonly ReTrakApi _retrakApi;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncFromReTrakTask"/> class.
    /// </summary>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    public SyncFromReTrakTask(
        ILoggerFactory loggerFactory,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IHttpClientFactory httpClientFactory,
        IServerApplicationHost appHost,
        ILibraryManager libraryManager)
    {
        _userManager = userManager;
        _userDataManager = userDataManager;
        _libraryManager = libraryManager;
        _logger = loggerFactory.CreateLogger<SyncFromReTrakTask>();
        _retrakApi = new ReTrakApi(loggerFactory.CreateLogger<ReTrakApi>(), httpClientFactory, appHost, userManager);
    }

    /// <inheritdoc />
    public string Key => "ReTrakSyncFromReTrakTask";

    /// <inheritdoc />
    public string Name => "Import watched states and playback progress from ReTrak";

    /// <inheritdoc />
    public string Description => "Imports each user's watched/unwatched status and playback progress from ReTrak to all items in the user's ReTrak monitored locations";

    /// <inheritdoc />
    public string Category => "ReTrak";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Enumerable.Empty<TaskTriggerInfo>();

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var users = _userManager.GetUsers().Where(user => UserHelper.GetReTrakUser(user, true) != null).ToList();

        // No point going further if we don't have users.
        if (users.Count == 0)
        {
            _logger.LogDebug("No Users returned");
            return;
        }

        // Purely for progress reporting
        var percentPerUser = 100d / users.Count;
        double currentProgress = 0;
        var numComplete = 0;

        foreach (var user in users)
        {
            try
            {
                await SyncReTrakDataForUser(user, currentProgress, progress, percentPerUser, cancellationToken).ConfigureAwait(false);

                numComplete++;
                currentProgress = percentPerUser * numComplete;
                progress.Report(currentProgress);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error syncing ReTrak data for user {UserName}", user.Username);
            }
        }
    }

    private async Task SyncReTrakDataForUser(User user, double currentProgress, IProgress<double> progress, double percentPerUser, CancellationToken cancellationToken)
    {
        var retrakUser = UserHelper.GetReTrakUser(user, true);

        if (retrakUser.SkipUnwatchedImportFromReTrak
            && retrakUser.SkipWatchedImportFromReTrak
            && retrakUser.SkipPlaybackProgressImportFromReTrak)
        {
            _logger.LogDebug("User {Name} disabled (un)watched and playback syncing.", user.Username);
            return;
        }

        List<ReTrakMovieWatched> retrakWatchedMovies = new List<ReTrakMovieWatched>();
        List<ReTrakShowWatched> retrakWatchedShows = new List<ReTrakShowWatched>();
        List<ReTrakMoviePaused> retrakPausedMovies = new List<ReTrakMoviePaused>();
        List<ReTrakEpisodePaused> retrakPausedEpisodes = new List<ReTrakEpisodePaused>();

        try
        {
            /*
             * ReTrak exposes watched movies and per-episode play state nested under watched shows.
             * Episode import uses that nested data. The paginated history is only fetched
             * when an episode can't be found by its number, as it also has the provider ids.
             */
            if (!(retrakUser.SkipUnwatchedImportFromReTrak && retrakUser.SkipWatchedImportFromReTrak))
            {
                retrakWatchedMovies.AddRange(await _retrakApi.SendGetAllWatchedMoviesRequest(retrakUser, cancellationToken).ConfigureAwait(false));
                retrakWatchedShows.AddRange(await _retrakApi.SendGetWatchedShowsRequest(retrakUser, cancellationToken).ConfigureAwait(false));
            }

            if (!retrakUser.SkipPlaybackProgressImportFromReTrak)
            {
                retrakPausedMovies.AddRange(await _retrakApi.SendGetAllPausedMoviesRequest(retrakUser, cancellationToken).ConfigureAwait(false));
                retrakPausedEpisodes.AddRange(await _retrakApi.SendGetPausedEpisodesRequest(retrakUser, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception handled");
            throw;
        }

        _logger.LogInformation("ReTrak watched movies for user {User}: {Count}", user.Username, retrakWatchedMovies.Count);
        _logger.LogInformation("ReTrak paused movies for user {User}: {Count}", user.Username, retrakPausedMovies.Count);
        _logger.LogInformation("ReTrak watched shows for user {User}: {Count}", user.Username, retrakWatchedShows.Count);
        _logger.LogInformation("ReTrak paused episodes for user {User}: {Count}", user.Username, retrakPausedEpisodes.Count);

        var baseQuery = new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[]
            {
                BaseItemKind.Movie,
                BaseItemKind.Episode
            },
            IsVirtualItem = false,
            OrderBy = new[]
            {
                (ItemSortBy.SeriesSortName, SortOrder.Ascending),
                (ItemSortBy.SortName, SortOrder.Ascending)
            }
        };

        var totalCount = _libraryManager.GetCount(baseQuery);

        Dictionary<string, (ReTrakEpisodeId Ids, ReTrakEpisodeWatched Watched)> watchedByProviderId = null;
        var watchedHistoryComplete = false;

        const int Limit = 100;
        int offset = 0, previousCount;

        // Purely for progress reporting
        var percentPerItem = percentPerUser / Math.Max(totalCount, 1);

        do
        {
            baseQuery.Limit = Limit;
            baseQuery.StartIndex = offset;

            var mediaItems = _libraryManager.GetItemList(baseQuery);

            previousCount = mediaItems.Count;
            offset += Limit;

            mediaItems = mediaItems.Where(i => _retrakApi.CanSync(i, retrakUser)).ToList();

            foreach (var movie in mediaItems.OfType<Movie>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matchedWatchedMovie = Extensions.FindMatch(movie, retrakWatchedMovies);
                var matchedPausedMovie = Extensions.FindMatch(movie, retrakPausedMovies);
                var userData = _userDataManager.GetUserData(user, movie);
                bool changed = false;

                if (matchedWatchedMovie != null)
                {
                    _logger.LogDebug("Movie is in watched list of user {User}: {Name}", user.Username, movie.Name);

                    if (!retrakUser.SkipWatchedImportFromReTrak)
                    {
                        DateTime? tLastPlayed = null;
                        if (Extensions.TryParseUtc(matchedWatchedMovie.LastWatchedAt, out var value))
                        {
                            tLastPlayed = value;
                        }

                        // Set movie as watched
                        if (!userData.Played)
                        {
                            // Only change LastPlayedDate if not set or the local and remote are more than 10 minutes apart
                            _logger.LogDebug("Marking movie as watched for user {User} locally: {Name}", user.Username, movie.Name);
                            if (tLastPlayed == null && userData.LastPlayedDate == null)
                            {
                                _logger.LogDebug("Movie's local and remote last played date are missing, falling back to the current time for user {User} locally: {Name}", user.Username, movie.Name);
                                userData.LastPlayedDate = DateTime.UtcNow;
                            }

                            if (tLastPlayed != null
                                && userData.LastPlayedDate != null
                                && (tLastPlayed.Value - userData.LastPlayedDate.Value).Duration() > TimeSpan.FromMinutes(10)
                                && userData.LastPlayedDate < tLastPlayed)
                            {
                                _logger.LogDebug("Setting movie's last played date to remote which is more than 10 minutes more recent than local (remote: {Remote} | local: {Local}) for user {User} locally: {Name}", tLastPlayed, userData.LastPlayedDate, user.Username, movie.Name);
                                userData.LastPlayedDate = tLastPlayed;
                            }

                            userData.Played = true;
                            changed = true;
                        }

                        // Keep the highest play count
                        if (userData.PlayCount < matchedWatchedMovie.Plays)
                        {
                            _logger.LogDebug("Adjusting movie's play count to match a higher remote value (remote: {Remote} | local: {Local}) for user {User} locally: {Name}", matchedWatchedMovie.Plays, userData.PlayCount, user.Username, movie.Name);
                            userData.PlayCount = matchedWatchedMovie.Plays;
                            changed = true;
                        }

                        // Update last played if remote time is more recent
                        if (tLastPlayed != null && (userData.LastPlayedDate == null || userData.LastPlayedDate < tLastPlayed))
                        {
                            _logger.LogDebug("Adjusting movie's last played date to match a more recent remote last played date (remote: {Remote} | local: {Local}) for user {User} locally: {Name}", tLastPlayed, userData.LastPlayedDate, user.Username, movie.Name);
                            userData.LastPlayedDate = tLastPlayed;
                            changed = true;
                        }
                    }
                }
                else if (!retrakUser.SkipUnwatchedImportFromReTrak)
                {
                    _logger.LogDebug("Movie is not in watched list: {Name}", movie.Name);

                    // Set movie as unwatched
                    if (userData.Played)
                    {
                        _logger.LogDebug("Marking movie as unwatched for user {User} locally: {Name}", user.Username, movie.Name);
                        userData.Played = false;
                        changed = true;
                    }
                }

                if (!retrakUser.SkipPlaybackProgressImportFromReTrak && matchedPausedMovie != null)
                {
                    _logger.LogDebug("Movie is in paused list of user {User}: {Name}", user.Username, movie.Name);

                    var lastPlayed = userData.LastPlayedDate;
                    DateTime? paused = null;
                    if (Extensions.TryParseUtc(matchedPausedMovie.PausedAt, out var value))
                    {
                        paused = value;
                    }

                    if (lastPlayed == null || (paused != null && lastPlayed < paused))
                    {
                        _logger.LogDebug("Local last played date is missing or remote has more recent paused at date (remote: {Remote} | local: {Local}). Setting playback progress of movie for user {User} locally to {Progress}%: {Data}", paused, lastPlayed, user.Username, matchedPausedMovie.Progress, movie.Name);

                        var runtimeTicks = movie.GetRunTimeTicksForPlayState();
                        var retrakPlaybackTicks = runtimeTicks != 0
                            ? (long)(matchedPausedMovie.Progress * runtimeTicks / 100d)
                            : 0;

                        userData.PlaybackPositionTicks = retrakPlaybackTicks;
                        changed = true;
                    }
                }

                // Only process if there's a change
                if (changed)
                {
                    _userDataManager.SaveUserData(
                        user,
                        movie,
                        userData,
                        UserDataSaveReason.Import,
                        cancellationToken);
                }

                // Purely for progress reporting
                currentProgress += percentPerItem;
                progress.Report(currentProgress);
            }

            foreach (var episode in mediaItems.OfType<Episode>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matchedWatchedShow = Extensions.FindMatch(episode.Series, retrakWatchedShows);
                var matchedPausedEpisode = Extensions.FindMatch(episode, retrakPausedEpisodes);
                var userData = _userDataManager.GetUserData(user, episode);
                bool changed = false;
                bool episodeWatched = false;
                bool seasonTracked = false;
                bool watchedStateUnknown = false;

                if (matchedWatchedShow != null)
                {
                    DateTime? tLastReset = null;
                    if (Extensions.TryParseUtc(matchedWatchedShow.ResetAt, out var resetValue))
                    {
                        tLastReset = resetValue;
                    }

                    var matchedSeason = matchedWatchedShow.Seasons?
                        .FirstOrDefault(season => season.Number == episode.GetSeasonNumber());

                    seasonTracked = matchedSeason != null;
                    var matchedWatchedEpisode = matchedSeason?.Episodes?
                        .FirstOrDefault(
                            watchedEpisode => episode.IndexNumber.HasValue
                                && episode.ContainsEpisodeNumber(watchedEpisode.Number)
                                && watchedEpisode.Plays > 0);

                    // The local numbering can differ from ReTrak's (e.g. absolute numbering), so try the provider ids too
                    if (matchedWatchedEpisode == null && _retrakApi.HasAnyProviderTvIds(episode))
                    {
                        if (watchedByProviderId == null)
                        {
                            var history = await FetchEpisodeHistory(retrakUser, user, cancellationToken).ConfigureAwait(false);
                            watchedByProviderId = Extensions.IndexByProviderId(history);

                            // Entries can go missing between pages when the history changes while it is fetched
                            watchedHistoryComplete = history.Count >= retrakWatchedShows.Sum(show => show.Plays);
                        }

                        matchedWatchedEpisode = Extensions.FindMatch(episode, watchedByProviderId);
                        watchedStateUnknown = matchedWatchedEpisode == null && !watchedHistoryComplete;
                    }

                    if (matchedWatchedEpisode != null)
                    {
                        DateTime? tLastPlayed = null;
                        if (Extensions.TryParseUtc(matchedWatchedEpisode.LastWatchedAt, out var lastWatchedValue))
                        {
                            tLastPlayed = lastWatchedValue;
                        }

                        if (tLastReset == null
                            || tLastPlayed == null
                            || tLastPlayed >= tLastReset)
                        {
                            _logger.LogDebug("Episode is in watched list of user {User}: {Data}", user.Username, GetVerboseEpisodeData(episode));

                            episodeWatched = true;

                            if (!retrakUser.SkipWatchedImportFromReTrak && !userData.Played)
                            {
                                _logger.LogDebug("Marking episode as watched for user {User} locally: {Data}", user.Username, GetVerboseEpisodeData(episode));
                                if (tLastPlayed == null && userData.LastPlayedDate == null)
                                {
                                    _logger.LogDebug("Episode's local and remote last played date are missing, falling back to the current time for user {User} locally: {Data}", user.Username, GetVerboseEpisodeData(episode));
                                    userData.LastPlayedDate = DateTime.UtcNow;
                                }

                                if (tLastPlayed != null
                                    && userData.LastPlayedDate != null
                                    && (tLastPlayed.Value - userData.LastPlayedDate.Value).Duration() > TimeSpan.FromMinutes(10)
                                    && userData.LastPlayedDate < tLastPlayed)
                                {
                                    _logger.LogDebug("Setting episode's last played date to remote which is more than 10 minutes more recent than local (remote: {Remote} | local: {Local}) for user {User} locally: {Data}", tLastPlayed, userData.LastPlayedDate, user.Username, GetVerboseEpisodeData(episode));
                                    userData.LastPlayedDate = tLastPlayed;
                                }

                                userData.Played = true;
                                changed = true;
                            }

                            if (!retrakUser.SkipWatchedImportFromReTrak && tLastPlayed != null && (userData.LastPlayedDate == null || userData.LastPlayedDate < tLastPlayed))
                            {
                                _logger.LogDebug("Adjusting episode's last played date to match a more recent remote last played date (remote: {Remote} | local: {Local}) for user {User} locally: {Name}", tLastPlayed, userData.LastPlayedDate, user.Username, episode.Name);
                                userData.LastPlayedDate = tLastPlayed;
                                changed = true;
                            }

                            if (!retrakUser.SkipWatchedImportFromReTrak && userData.PlayCount < matchedWatchedEpisode.Plays)
                            {
                                _logger.LogDebug("Adjusting episode's play count to match a higher remote value (remote: {Remote} | local: {Local}) for user {User} locally: {Data}", matchedWatchedEpisode.Plays, userData.PlayCount, user.Username, GetVerboseEpisodeData(episode));
                                userData.PlayCount = matchedWatchedEpisode.Plays;
                                changed = true;
                            }
                        }
                    }
                }
                else
                {
                    _logger.LogDebug("No show data found for user {User} for {Data}", user.Username, GetVerboseEpisodeData(episode));
                }

                if (!retrakUser.SkipUnwatchedImportFromReTrak && seasonTracked && !episodeWatched && !watchedStateUnknown && episode.IndexNumber.HasValue)
                {
                    _logger.LogDebug("Episode not in watched list of user {User}: {Data}", user.Username, GetVerboseEpisodeData(episode));
                    if (userData.Played)
                    {
                        _logger.LogDebug("Marking episode as unwatched for user {User} locally: {Data}", user.Username, GetVerboseEpisodeData(episode));
                        userData.Played = false;
                        changed = true;
                    }
                }

                if (!retrakUser.SkipPlaybackProgressImportFromReTrak && matchedPausedEpisode != null)
                {
                    _logger.LogDebug("Episode is in paused list of user {User}: {Data}", user.Username, GetVerboseEpisodeData(episode));

                    var lastPlayed = userData.LastPlayedDate;
                    DateTime? paused = null;
                    if (Extensions.TryParseUtc(matchedPausedEpisode.PausedAt, out var value))
                    {
                        paused = value;
                    }

                    if (lastPlayed == null || (paused != null && lastPlayed < paused))
                    {
                        _logger.LogDebug("Local last played date is missing or remote has more recent paused at date (remote: {Remote} | local: {Local}). Setting playback progress of episode for user {User} locally to {Progress}%: {Data}", paused, lastPlayed, user.Username, matchedPausedEpisode.Progress, GetVerboseEpisodeData(episode));

                        var runtimeTicks = episode.GetRunTimeTicksForPlayState();
                        var retrakPlaybackTicks = runtimeTicks != 0
                            ? (long)(matchedPausedEpisode.Progress * runtimeTicks / 100d)
                            : 0;

                        userData.PlaybackPositionTicks = retrakPlaybackTicks;
                        changed = true;
                    }
                }

                // Only process if changed
                if (changed)
                {
                    _userDataManager.SaveUserData(
                        user,
                        episode,
                        userData,
                        UserDataSaveReason.Import,
                        cancellationToken);
                }

                // Purely for progress reporting
                currentProgress += percentPerItem;
                progress.Report(currentProgress);
            }
        }
        while (previousCount != 0);
    }

    /// <summary>
    /// Fetches the episode watch history without duplicate entries.
    /// </summary>
    /// <returns>The history, empty if it is unavailable.</returns>
    private async Task<IReadOnlyList<ReTrakEpisodeWatchedHistory>> FetchEpisodeHistory(ReTrakUser retrakUser, User user, CancellationToken cancellationToken)
    {
        try
        {
            var history = await _retrakApi.SendGetWatchedEpisodesHistoryRequest(retrakUser, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("ReTrak episode history entries for user {User}: {Count}", user.Username, history.Count);
            return history.DistinctBy(entry => entry.Id).ToList();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to fetch the episode history of user {User} - episodes not found by number keep their local watched state", user.Username);
            return Array.Empty<ReTrakEpisodeWatchedHistory>();
        }
    }

    private static string GetVerboseEpisodeData(Episode episode)
    {
        var episodeString = new StringBuilder()
            .Append("Episode: ")
            .Append(episode.GetSeasonNumber().ToString(CultureInfo.InvariantCulture))
            .Append('x')
            .Append(episode.IndexNumber != null ? episode.IndexNumber : "null")
            .Append(" '").Append(episode.Name).Append("' ")
            .Append("Series: '")
            .Append(episode.Series != null
                ? !string.IsNullOrWhiteSpace(episode.Series.Name)
                    ? episode.Series.Name
                    : "null property"
                : "null class")
            .Append("' ")
            .Append("Tvdb id: ")
            .Append(episode.GetProviderId(MetadataProvider.Tvdb) ?? "null").Append(' ')
            .Append("Tmdb id: ")
            .Append(episode.GetProviderId(MetadataProvider.Tmdb) ?? "null").Append(' ')
            .Append("Imdb id: ")
            .Append(episode.GetProviderId(MetadataProvider.Imdb) ?? "null").Append(' ')
            .Append("TvRage id: ")
            .Append(episode.GetProviderId(MetadataProvider.TvRage) ?? "null");

        return episodeString.ToString();
    }
}
