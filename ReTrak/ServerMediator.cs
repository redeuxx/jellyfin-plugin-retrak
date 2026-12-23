using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReTrak.Api;
using ReTrak.Helpers;
using ReTrak.Model;
using ReTrak.Model.Enums;

namespace ReTrak;

/// <summary>
/// All communication between the server and the plugins server instance should occur in this class.
/// </summary>
public class ServerMediator : IHostedService, IDisposable
{
    private static readonly TimeSpan _stoppedGracePeriod = TimeSpan.FromSeconds(30);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ServerMediator> _logger;
    private readonly ISessionManager _sessionManager;
    private readonly LibraryManagerEventsHelper _libraryManagerEventsHelper;
    private readonly ReTrakApi _retrakApi;
    private readonly ConcurrentDictionary<Guid, PlaybackState> _playbackState;

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerMediator"/> class.
    /// </summary>
    /// <param name="sessionManager">The <see cref="ISessionManager"/>.</param>
    /// <param name="libraryManager">The <see cref="ILibraryManager"/>.</param>
    /// <param name="loggerFactory">The <see cref="ILoggerFactory"/>.</param>
    /// <param name="httpClientFactory">The <see cref="IHttpClientFactory"/>.</param>
    /// <param name="appHost">The <see cref="IServerApplicationHost"/>.</param>
    /// <param name="userManager">The <see cref="IUserManager"/>.</param>
    public ServerMediator(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        IHttpClientFactory httpClientFactory,
        IServerApplicationHost appHost,
        IUserManager userManager)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;

        _logger = loggerFactory.CreateLogger<ServerMediator>();
        _playbackState = new ConcurrentDictionary<Guid, PlaybackState>();

        _retrakApi = new ReTrakApi(loggerFactory.CreateLogger<ReTrakApi>(), httpClientFactory, appHost, userManager);
        _libraryManagerEventsHelper = new LibraryManagerEventsHelper(loggerFactory.CreateLogger<LibraryManagerEventsHelper>(), _retrakApi);
    }

    /// <summary>
    /// Library item was removed.
    /// Let ReTrak know which item was removed from the user's library.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="itemChangeEventArgs">The <see cref="ItemChangeEventArgs"/>.</param>
    private void LibraryManagerItemRemoved(object sender, ItemChangeEventArgs itemChangeEventArgs)
    {
        if (itemChangeEventArgs.Item is not Movie and not Episode and not Series)
        {
            return;
        }

        if (itemChangeEventArgs.Item.LocationType == LocationType.Virtual)
        {
            return;
        }

        _libraryManagerEventsHelper.QueueItem(itemChangeEventArgs.Item, EventType.Remove);
    }

    /// <summary>
    /// Library item was added.
    /// Let ReTrak know which item was added to the user's library.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="itemChangeEventArgs">The <see cref="ItemChangeEventArgs"/>.</param>
    private void LibraryManagerItemAdded(object sender, ItemChangeEventArgs itemChangeEventArgs)
    {
        // Don't do anything if it's not a supported media type
        if (itemChangeEventArgs.Item is not Movie and not Episode and not Series)
        {
            return;
        }

        if (itemChangeEventArgs.Item.LocationType == LocationType.Virtual)
        {
            return;
        }

        _libraryManagerEventsHelper.QueueItem(itemChangeEventArgs.Item, EventType.Add);
    }

    /// <summary>
    /// Library item was updated.
    /// Let ReTrak know which item was updated in the user's library.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="itemChangeEventArgs">The <see cref="ItemChangeEventArgs"/>.</param>
    private void LibraryManagerItemUpdated(object sender, ItemChangeEventArgs itemChangeEventArgs)
    {
        // Don't do anything if it's not a supported media type
        if (itemChangeEventArgs.Item is not Movie and not Episode and not Series)
        {
            return;
        }

        if (itemChangeEventArgs.Item.LocationType == LocationType.Virtual)
        {
            return;
        }

        _libraryManagerEventsHelper.QueueItem(itemChangeEventArgs.Item, EventType.Update);
    }

    /// <summary>
    /// Media playback has started.
    /// Let ReTrak know that the user has started playback.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="playbackProgressEventArgs">The <see cref="PlaybackProgressEventArgs"/>.</param>
    private async void KernelPlaybackStart(object sender, PlaybackProgressEventArgs playbackProgressEventArgs)
        => await HandlePlaybackEvent(playbackProgressEventArgs, OnPlaybackStart).ConfigureAwait(false);

    /// <summary>
    /// Media playback has progressed.
    /// Let ReTrak know that the user has progressed in playback.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="playbackProgressEventArgs">The <see cref="PlaybackProgressEventArgs"/>.</param>
    private async void KernelPlaybackProgress(object sender, PlaybackProgressEventArgs playbackProgressEventArgs)
        => await HandlePlaybackEvent(playbackProgressEventArgs, OnPlaybackProgress).ConfigureAwait(false);

    /// <summary>
    /// Media playback has stopped.
    /// Depending on playback progress, let ReTrak know the user has completed watching the item.
    /// </summary>
    /// <param name="sender">The sending entity.</param>
    /// <param name="playbackStoppedEventArgs">The <see cref="PlaybackStopEventArgs"/>.</param>
    private async void KernelPlaybackStopped(object sender, PlaybackStopEventArgs playbackStoppedEventArgs)
        => await HandlePlaybackEvent(
            playbackStoppedEventArgs,
            (video, retrakUser, args) => OnPlaybackStopped(video, retrakUser, args, playbackStoppedEventArgs.PlayedToCompletion)).ConfigureAwait(false);

    /// <summary>
    /// Runs a playback handler for every user of the event that scrobbles to ReTrak.
    /// Never throws, as the callers are async void and an escaping exception would take the server down.
    /// </summary>
    private async Task HandlePlaybackEvent(PlaybackProgressEventArgs args, Func<Video, ReTrakUser, PlaybackProgressEventArgs, Task> handler)
    {
        if (args.Users == null || args.Users.Count == 0 || args.Item == null)
        {
            _logger.LogError("Event details incomplete. Cannot process current media");
            return;
        }

        if (args.Item is not Video video || video is not (Movie or Episode))
        {
            _logger.LogDebug("Syncing playback of {Item} is not supported by ReTrak.", args.Item.Path);
            return;
        }

        foreach (var user in args.Users)
        {
            try
            {
                var retrakUser = UserHelper.GetReTrakUser(user, true);

                if (retrakUser == null)
                {
                    _logger.LogDebug("Could not match user {User} with any stored ReTrak credentials.", user.Username);
                    continue;
                }

                if (!retrakUser.Scrobble)
                {
                    _logger.LogDebug("User {User} disabled scrobbling to ReTrak.", user.Username);
                    continue;
                }

                if (!_retrakApi.CanSync(video, retrakUser))
                {
                    _logger.LogDebug("Syncing playback of {Item} is forbidden for user {User}.", video.Path, user.Username);
                    continue;
                }

                await handler(video, retrakUser, args).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception occurred while sending a playback status update to ReTrak for user {User}.", user.Username);
            }
        }
    }

    private Task OnPlaybackStart(Video video, ReTrakUser retrakUser, PlaybackProgressEventArgs args)
    {
        _playbackState[retrakUser.LinkedMbUserId] = new PlaybackState
        {
            IsPaused = false,
            PlaybackPositionTicks = args.PlaybackPositionTicks ?? 0L,
            PlaybackTime = DateTime.UtcNow
        };

        return SendStatusUpdate(video, MediaStatus.Watching, retrakUser, GetProgressPercent(video, args.PlaybackPositionTicks));
    }

    private Task OnPlaybackProgress(Video video, ReTrakUser retrakUser, PlaybackProgressEventArgs args)
    {
        if (!_playbackState.TryGetValue(retrakUser.LinkedMbUserId, out var state) || state.StoppedItemId.HasValue)
        {
            // A late progress report must not restart the item that was just stopped
            if (state?.StoppedItemId == video.Id && DateTime.UtcNow - state.PlaybackTime < _stoppedGracePeriod)
            {
                return Task.CompletedTask;
            }

            _logger.LogDebug("Received playback progress but initial state was never set - sending start now");
            return OnPlaybackStart(video, retrakUser, args);
        }

        var playbackPositionTicks = args.PlaybackPositionTicks ?? 0L;
        var realTimeDifferenceInSeconds = Math.Round((DateTime.UtcNow - state.PlaybackTime).TotalSeconds);
        var tickDifferenceInSeconds = Math.Round(TimeSpan.FromTicks(playbackPositionTicks - state.PlaybackPositionTicks).TotalSeconds);

        state.PlaybackPositionTicks = playbackPositionTicks;
        state.PlaybackTime = DateTime.UtcNow;

        // Mark as skipped if tick difference is less than -10 seconds
        // or tick difference is ahead of real time difference by more than 10 seconds.
        var playbackSkipped = tickDifferenceInSeconds < -10 || tickDifferenceInSeconds > realTimeDifferenceInSeconds + 10;
        if (args.IsPaused == state.IsPaused && !playbackSkipped)
        {
            return Task.CompletedTask;
        }

        state.IsPaused = args.IsPaused;
        return SendStatusUpdate(
            video,
            state.IsPaused ? MediaStatus.Paused : MediaStatus.Watching,
            retrakUser,
            GetProgressPercent(video, playbackPositionTicks));
    }

    private Task OnPlaybackStopped(Video video, ReTrakUser retrakUser, PlaybackProgressEventArgs args, bool playedToCompletion)
    {
        // Update the state before sending, so a failed or slow request can't clobber the next playback
        _playbackState[retrakUser.LinkedMbUserId] = new PlaybackState { StoppedItemId = video.Id };

        var progressPercent = playedToCompletion ? 100f : GetProgressPercent(video, args.PlaybackPositionTicks);

        // Below the scrobble threshold the item is only paused on ReTrak
        return SendStatusUpdate(video, progressPercent >= 80f ? MediaStatus.Stop : MediaStatus.Paused, retrakUser, progressPercent);
    }

    /// <summary>
    /// Gets the playback progress, limited to the 0 - 100 range ReTrak accepts.
    /// </summary>
    /// <param name="video">The <see cref="Video"/>.</param>
    /// <param name="playbackPositionTicks">The playback position.</param>
    /// <returns>The progress percentage.</returns>
    internal static float GetProgressPercent(Video video, long? playbackPositionTicks)
        => video.RunTimeTicks is > 0
            ? Math.Clamp((float)(playbackPositionTicks ?? 0L) / video.RunTimeTicks.Value * 100.0f, 0f, 100f)
            : 0f;

    private Task SendStatusUpdate(Video video, MediaStatus status, ReTrakUser retrakUser, float progressPercent)
    {
        _logger.LogDebug("Sending playback status {Status} ({Progress}%) for {Item} to ReTrak", status, progressPercent, video.Path);

        return video switch
        {
            Movie movie => _retrakApi.SendMovieStatusUpdateAsync(movie, status, retrakUser, progressPercent),
            Episode episode => _retrakApi.SendEpisodeStatusUpdateAsync(episode, status, retrakUser, progressPercent),
            _ => Task.CompletedTask
        };
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += KernelPlaybackStart;
        _sessionManager.PlaybackProgress += KernelPlaybackProgress;
        _sessionManager.PlaybackStopped += KernelPlaybackStopped;
        _libraryManager.ItemAdded += LibraryManagerItemAdded;
        _libraryManager.ItemUpdated += LibraryManagerItemUpdated;
        _libraryManager.ItemRemoved += LibraryManagerItemRemoved;

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= KernelPlaybackStart;
        _sessionManager.PlaybackStopped -= KernelPlaybackStopped;
        _sessionManager.PlaybackProgress -= KernelPlaybackProgress;
        _libraryManager.ItemAdded -= LibraryManagerItemAdded;
        _libraryManager.ItemUpdated -= LibraryManagerItemUpdated;
        _libraryManager.ItemRemoved -= LibraryManagerItemRemoved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Dispose.
    /// </summary>
    /// <param name="disposing">Whether to dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _libraryManagerEventsHelper?.Dispose();
        }
    }
}
