using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using ReTrak.Api;
using ReTrak.Model;
using ReTrak.Model.Enums;
using Xunit;

namespace ReTrak.Tests;

public class ReTrakApiTests
{
    private static readonly ReTrakUser _user = new() { AccessToken = "key", LinkedMbUserId = Guid.NewGuid() };

    [Theory]
    [InlineData("start", MediaStatus.Watching)]
    [InlineData("pause", MediaStatus.Paused)]
    [InlineData("stop", MediaStatus.Stop)]
    public async Task ScrobbleResponsesAreParsed(string action, MediaStatus status)
    {
        var handler = new FakeHandler((_, _) => Json($$"""{"id":7,"action":"{{action}}","progress":100.0,"item_type":"movie","item_id":1,"recorded":true}"""));

        var response = await handler.CreateApi().SendMovieStatusUpdateAsync(NewMovie(1), status, _user, 100f);

        Assert.Equal(action, response.Action.ToString());
        Assert.EndsWith("/scrobble/" + action, Assert.Single(handler.Requests).Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingWatchedEndpointThrowsInsteadOfReturningNoItems()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.CreateApi().SendGetAllWatchedMoviesRequest(_user, CancellationToken.None));
    }

    [Fact]
    public async Task NetworkFailureIsRetriedThenSurfaced()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("down"));

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.CreateApi().SendGetAllWatchedMoviesRequest(_user, CancellationToken.None));

        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ServerErrorIsRetriedOnlyWhenReading()
    {
        ReTrakApi.ServerErrorDelay = TimeSpan.Zero;
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.CreateApi().SendGetWatchedShowsRequest(_user, CancellationToken.None));
        Assert.Equal(3, handler.Requests.Count);

        handler.Requests.Clear();
        await Assert.ThrowsAsync<HttpRequestException>(() => handler.CreateApi().SendMovieStatusUpdateAsync(NewMovie(1), MediaStatus.Paused, _user, 10f));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task EpisodeWithDifferentNumberingIsFoundByProviderId()
    {
        var handler = new FakeHandler((_, _) => Json("""
            [
              {"watched_at":"2026-01-01T00:00:00.000Z","episode":{"season":3,"number":17,"ids":{"tmdb":5,"tvdb":"6"}}},
              {"watched_at":"2026-03-01T00:00:00.000Z","episode":{"season":3,"number":17,"ids":{"tmdb":5,"tvdb":"6"}}},
              {"watched_at":"2026-02-01T00:00:00.000Z","episode":{"season":3,"number":18,"ids":{"tmdb":6}}},
              {"watched_at":"2026-02-01T00:00:00.000Z","episode":{"season":3,"number":19,"ids":{}}}
            ]
            """));
        var index = Extensions.IndexByProviderId(await handler.CreateApi().SendGetWatchedEpisodesHistoryRequest(_user, CancellationToken.None));
        var episode = new Episode { ParentIndexNumber = 1, IndexNumber = 67 };

        Assert.Null(Extensions.FindMatch(episode, index));
        episode.SetProviderId(MetadataProvider.Tvdb, "6");
        var match = Extensions.FindMatch(episode, index);

        Assert.Equal(2, match.Plays);
        Assert.Equal("2026-03-01T00:00:00.000Z", match.LastWatchedAt);
        episode.SetProviderId(MetadataProvider.Tvdb, "5");
        Assert.Null(Extensions.FindMatch(episode, index));
    }

    [Fact]
    public void SharedImdbIdDoesNotMatchTheOtherPartOfASplitEpisode()
    {
        var index = Extensions.IndexByProviderId(
        [
            new() { Episode = new() { Number = 1, Ids = new() { Tvdb = 1, Imdb = "tt1" } } }
        ]);
        var episode = new Episode();
        episode.SetProviderId(MetadataProvider.Imdb, "tt1");
        Assert.NotNull(Extensions.FindMatch(episode, index));

        episode.SetProviderId(MetadataProvider.Tvdb, "2");
        Assert.Null(Extensions.FindMatch(episode, index));
    }

    [Fact]
    public async Task UnknownMovieDoesNotBlockTheRestOfTheBatch()
    {
        var synced = new List<int>();
        var handler = new FakeHandler((_, body) =>
        {
            var ids = body.RootElement.GetProperty("movies").EnumerateArray()
                .Select(m => m.GetProperty("ids").GetProperty("tmdb").GetInt32()).ToList();
            if (ids.Contains(4))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            synced.AddRange(ids);
            return Json("{}");
        });

        BaseItem.MediaSourceManager = Stub<IMediaSourceManager>.Create((_, _) => new List<MediaStream>());
        await handler.CreateApi().SendLibraryUpdateAsync(
            Enumerable.Range(1, 7).Select(NewMovie).ToList(), _user, EventType.Add, CancellationToken.None);

        Assert.Equal([1, 2, 3, 5, 6, 7], synced.Order());
    }

    [Fact]
    public async Task SplittingStopsWhenNothingResolves()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        BaseItem.MediaSourceManager = Stub<IMediaSourceManager>.Create((_, _) => new List<MediaStream>());
        await handler.CreateApi().SendLibraryUpdateAsync(
            Enumerable.Range(1, 100).Select(NewMovie).ToList(), _user, EventType.Add, CancellationToken.None);

        Assert.InRange(handler.Requests.Count, 1, 20);
    }

    [Fact]
    public async Task UnknownImdbOnlyMoviesDoNotStopTheBatch()
    {
        var movies = Enumerable.Range(1, 6).Select(i =>
        {
            var movie = new Movie { Id = Guid.NewGuid(), Name = "Imdb " + i };
            movie.SetProviderId(MetadataProvider.Imdb, "tt" + i);
            return movie;
        }).Append(NewMovie(42)).ToList();
        var handler = new FakeHandler((_, body) => body.RootElement.GetRawText().Contains("Imdb", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json("{}"));

        BaseItem.MediaSourceManager = Stub<IMediaSourceManager>.Create((_, _) => new List<MediaStream>());
        var responses = await handler.CreateApi().SendLibraryUpdateAsync(movies, _user, EventType.Add, CancellationToken.None);

        Assert.Single(responses);
    }

    [Theory]
    [InlineData(MediaStatus.Stop, 1)]
    [InlineData(MediaStatus.Paused, 3)]
    public async Task TimedOutStopIsNotRepeated(MediaStatus status, int expectedRequests)
    {
        var handler = new FakeHandler((_, _) => throw new TaskCanceledException("timeout"));

        await Assert.ThrowsAsync<TaskCanceledException>(() => handler.CreateApi().SendMovieStatusUpdateAsync(NewMovie(1), status, _user, 100f));

        Assert.Equal(expectedRequests, handler.Requests.Count);
    }

    [Fact]
    public async Task MultiEpisodeFileScrobblesEachEpisodeOnce()
    {
        var series = new Series { Id = Guid.NewGuid(), Name = "Show" };
        series.SetProviderId(MetadataProvider.Tmdb, "10");
        BaseItem.LibraryManager = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetItemById" ? series : null);
        var episode = new Episode { Name = "Double", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, IndexNumberEnd = 2 };
        episode.SetProviderId(MetadataProvider.Tmdb, "11");
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        await handler.CreateApi().SendEpisodeStatusUpdateAsync(episode, MediaStatus.Stop, _user, 100f);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("/media/tv/show/a.mkv", "/media/tv", true)]
    [InlineData("/media/tv/show/a.mkv", "/media/tv/", true)]
    [InlineData("/media/tv-kids/a.mkv", "/media/tv", false)]
    [InlineData("/backup/media/tv/a.mkv", "/media/tv", false)]
    [InlineData(@"D:\TV\a.mkv", @"d:\tv", true)]
    [InlineData("/media/a.mkv", "/", true)]
    [InlineData("/media/a.mkv", "", false)]
    public void ExcludedDirectoriesMatchWholeSegments(string path, string directory, bool expected)
        => Assert.Equal(expected, ReTrakApi.IsInDirectory(path, directory));

    [Theory]
    [InlineData(100L, 50L, 50f)]
    [InlineData(100L, 120L, 100f)]
    [InlineData(100L, null, 0f)]
    [InlineData(null, 50L, 0f)]
    public void ProgressStaysWithinRange(long? runtime, long? position, float expected)
        => Assert.Equal(expected, ServerMediator.GetProgressPercent(new Movie { RunTimeTicks = runtime }, position));

    [Fact]
    public void TimestampsAreParsedAsUtc()
    {
        Assert.True(Extensions.TryParseUtc("2026-01-02T03:04:05.000Z", out var value));
        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), value);
        Assert.False(Extensions.TryParseUtc(null, out _));
    }

    private static Movie NewMovie(int tmdb)
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Movie " + tmdb };
        movie.SetProviderId(MetadataProvider.Tmdb, tmdb.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return movie;
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<string, JsonDocument, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Url, string Body)> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false);

        public ReTrakApi CreateApi()
            => new(NullLogger<ReTrakApi>.Instance, this, Stub<IServerApplicationHost>.Create((_, _) => null), null);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri.ToString(), body));
            return respond(request.RequestUri.ToString(), body is null ? null : JsonDocument.Parse(body));
        }
    }

    public class Stub<T> : DispatchProxy
        where T : class
    {
        private Func<MethodInfo, object[], object> _handler;

        public static T Create(Func<MethodInfo, object[], object> handler)
        {
            var proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args) => _handler(targetMethod, args);
    }
}
