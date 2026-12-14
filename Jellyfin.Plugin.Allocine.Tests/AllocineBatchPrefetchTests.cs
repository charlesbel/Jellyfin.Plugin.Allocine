using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Match = System.Text.RegularExpressions.Match;

namespace Jellyfin.Plugin.Allocine.Tests;

public sealed class AllocineBatchPrefetchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"allocine-batch-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task ScheduledRefreshResolvesAndRatesAWholeLibraryWithAFewBulkRequests()
    {
        const int movieCount = 120;
        var server = new FakeRemoteServer();
        List<Movie> movies = Enumerable.Range(1, movieCount).Select(CreateMovie).ToList();
        (AllocineRefreshTask task, AllocineRatingStore store) = CreateTask(server, movies, TimeSpan.FromSeconds(30));

        Stopwatch elapsed = Stopwatch.StartNew();
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        elapsed.Stop();

        // 120 movies = 3 chunks: one SPARQL and one aliased GraphQL request each, plus the FCM token.
        Assert.Equal(3, server.Count("query.wikidata.org"));
        Assert.Equal(3, server.Count("graph.allocine.fr"));
        Assert.Equal(2, server.Count("android.clients.google.com"));
        Assert.Equal(0, server.Count("www.wikidata.org"));
        Assert.Equal(0, server.Count("www.allocine.fr"));
        Assert.Equal(8, server.Requests.Count);

        // Answers served from the prefetch made no request, so the 30 s per-item pacing never ran.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(20), $"Refresh took {elapsed.Elapsed}.");
        foreach (Movie movie in movies)
        {
            int number = int.Parse(movie.GetProviderId(MetadataProvider.Tmdb)!, CultureInfo.InvariantCulture) - 100;
            Assert.Equal(AllocineId(number), movie.GetProviderId(AllocineProviderNames.Key));
            AllocineRatingsRequest request = Request(movie);
            AllocineCacheEntry? cached = await store.ReadAsync(request, CancellationToken.None);
            Assert.NotNull(cached);
            Assert.True(cached!.Found);
            Assert.Equal(AllocineId(number), cached.AllocineId);
            Assert.Equal("4.1", cached.Ratings!["public"]);
            Assert.Equal("3.2", cached.Ratings["presse"]);
        }

        Assert.Contains(server.Bodies("graph.allocine.fr"), body => body.Contains("m49: movie(id: $id49)", StringComparison.Ordinal));
        Assert.Contains(server.Bodies("query.wikidata.org"), body => body.Contains("tt1000050", StringComparison.Ordinal));

        int before = server.Requests.Count;
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(before, server.Requests.Count);
    }

    [Fact]
    public async Task ScheduledRefreshFallsBackToPerItemLookupsWhenTheBulkEndpointsFail()
    {
        var server = new FakeRemoteServer { SparqlStatus = HttpStatusCode.ServiceUnavailable, BatchGraphQlStatus = HttpStatusCode.BadGateway };
        List<Movie> movies = [CreateMovie(7), CreateMovie(8)];
        (AllocineRefreshTask task, AllocineRatingStore store) = CreateTask(server, movies, TimeSpan.Zero);

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, server.Count("query.wikidata.org"));
        Assert.Equal(8, server.Count("www.wikidata.org"));
        Assert.Equal(3, server.Count("graph.allocine.fr"));
        foreach (Movie movie in movies)
        {
            AllocineCacheEntry? cached = await store.ReadAsync(Request(movie), CancellationToken.None);
            Assert.Equal("4.1", cached?.Ratings?["public"]);
        }

        Assert.Equal(AllocineId(7), movies[0].GetProviderId(AllocineProviderNames.Key));
        Assert.Equal(AllocineId(8), movies[1].GetProviderId(AllocineProviderNames.Key));
    }

    [Fact]
    public async Task PrefetchedIdentitiesFollowTheExactPerItemRules()
    {
        const string sparql = """
            {"results":{"bindings":[
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt1111111"},"item":{"value":"http://www.wikidata.org/entity/Q1"},"prop":{"value":"P345"},"value":{"type":"literal","value":"tt1111111"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt1111111"},"item":{"value":"http://www.wikidata.org/entity/Q1"},"prop":{"value":"P4947"},"value":{"type":"literal","value":"999"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt1111111"},"item":{"value":"http://www.wikidata.org/entity/Q1"},"prop":{"value":"P1265"},"value":{"type":"literal","value":"101"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q2"},"prop":{"value":"P345"},"value":{"type":"literal","value":"tt2222222"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q2"},"prop":{"value":"P1265"},"value":{"type":"literal","value":"202"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q2"},"prop":{"value":"P31"},"value":{"type":"uri","value":"http://www.wikidata.org/entity/Q11424"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q3"},"prop":{"value":"P345"},"value":{"type":"literal","value":"tt2222222"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q3"},"prop":{"value":"P1265"},"value":{"type":"literal","value":"203"}},
              {"lookupProp":{"value":"P345"},"lookupValue":{"value":"tt2222222"},"item":{"value":"http://www.wikidata.org/entity/Q3"},"prop":{"value":"P31"},"value":{"type":"uri","value":"http://www.wikidata.org/entity/Q20644795"}}
            ]}}
            """;
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, sparql));
        using var httpClient = new HttpClient(handler);
        using var service = new AllocineService(NullLogger<AllocineService>.Instance, httpClient);
        AllocineRatingsRequest conflicting = new("a", "Movie", "A", null, 2020, "tt1111111", "123");
        AllocineRatingsRequest canonical = new("b", "Movie", "B", null, 2020, "tt2222222", null);
        AllocineRatingsRequest unknown = new("c", "Movie", "C", null, 2020, "tt3333333", null);

        await service.PrefetchIdentitiesAsync([conflicting, canonical, unknown], CancellationToken.None);
        AllocineResolvedIdentity conflictResult = await service.ResolveIdentityAsync(conflicting with { TmdbId = null }, false, CancellationToken.None);
        AllocineResolvedIdentity canonicalResult = await service.ResolveIdentityAsync(canonical, false, CancellationToken.None);
        AllocineResolvedIdentity unknownResult = await service.ResolveIdentityAsync(unknown, false, CancellationToken.None);

        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Contains("+https://github.com/charlesbel/Jellyfin.Plugin.Allocine", handler.Requests[0].UserAgent, StringComparison.Ordinal);
        Assert.Equal("101", conflictResult.AllocineId);
        Assert.Equal("202", canonicalResult.AllocineId);
        Assert.Equal(AllocineResolutionSource.ExactIdentifiers, canonicalResult.Source);
        Assert.True(unknownResult.IsConflict);
        Assert.Null(unknownResult.AllocineId);

        // The TMDb lookup of the first request was prefetched too, and its claim contradicts it.
        Assert.Null(service.TryResolvePrefetchedIdentity(conflicting with { ImdbId = "tt9999999" }));
        AllocineResolvedIdentity? contradicted = service.TryResolvePrefetchedIdentity(conflicting);
        Assert.NotNull(contradicted);
        Assert.True(contradicted!.IsConflict);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PrefetchedRatingsServeHitsMissesAndErroredAliasesLikePerItemRequests()
    {
        const string batch = """
            {"data":{
              "m0":{"stats":{"userRating":{"score":4.2},"pressReview":{"score":3.9}},"flags":{"isIncontestable":true,"isClubApproved":{},"isLesIndes":true}},
              "m1":null,
              "m2":null},
             "errors":[{"message":"internal","path":["m2"]}]}
            """;
        const string single = """{"data":{"movie":{"stats":{"userRating":{"score":2.5},"pressReview":null},"flags":{"isIncontestable":false,"isClubApproved":{"club300":true,"scream":true},"isLesIndes":true}}}}""";
        const string page = """
            <div class="rating-item-content"><span class="rating-title"> Spectateurs </span>
            <span class="stareval-note">3,0</span></div>
            """;
        var responses = new Queue<HttpResponseMessage>(
        [
            Checkin(),
            Text("token=fcm-token"),
            Json(HttpStatusCode.OK, batch),
            Text(page),
            Json(HttpStatusCode.OK, single),
        ]);
        var handler = new RecordingHandler(_ => responses.Dequeue());
        using var httpClient = new HttpClient(handler);
        using var service = new AllocineService(NullLogger<AllocineService>.Instance, httpClient);

        await service.PrefetchRatingsAsync(
            [Rated("1"), Rated("2"), Rated("3"), Rated("3"), new AllocineRatingsRequest("s", "Series", "S", null, 2020, null, null, "4")],
            CancellationToken.None);
        long afterPrefetch = service.RemoteRequestCount;
        Dictionary<string, string>? hit = await service.GetRatingsByAllocineIdAsync("1", "Movie", CancellationToken.None);
        Assert.Equal(afterPrefetch, service.RemoteRequestCount);
        Dictionary<string, string>? miss = await service.GetRatingsByAllocineIdAsync("2", "Movie", CancellationToken.None);
        Dictionary<string, string>? errored = await service.GetRatingsByAllocineIdAsync("3", "Movie", CancellationToken.None);

        Assert.Equal(3, afterPrefetch);
        Assert.Equal(5, service.RemoteRequestCount);
        Assert.Equal("4.2", hit!["public"]);
        Assert.Equal("1", hit["classiques"]);
        Assert.Equal("0", hit["lesIndes"]);
        Assert.Equal("3", miss!["public"]);
        Assert.Equal("www.allocine.fr", handler.Requests[3].RequestUri!.Host);
        Assert.Equal("2.5", errored!["public"]);
        Assert.Equal("1", errored["clubAime"]);
        Assert.Equal("1", errored["clubScream"]);
        Assert.Equal("1", errored["lesIndes"]);
        string batchBody = handler.Requests[2].Body;
        Assert.Contains("m2: movie(id: $id2)", batchBody, StringComparison.Ordinal);
        Assert.DoesNotContain("$id3", batchBody, StringComparison.Ordinal);

        // A consumed answer is not served twice: the next read is a fresh per-item request.
        responses.Enqueue(Json(HttpStatusCode.OK, single));
        await service.GetRatingsByAllocineIdAsync("1", "Movie", CancellationToken.None);
        Assert.Equal("graph.allocine.fr", handler.Requests[^1].RequestUri!.Host);
    }

    [Fact]
    public async Task BulkGraphQlRenewsARejectedTokenOnce()
    {
        var responses = new Queue<HttpResponseMessage>(
        [
            Checkin(),
            Text("token=first"),
            Json(HttpStatusCode.Unauthorized, "{}"),
            Checkin(),
            Text("token=second"),
            Json(HttpStatusCode.OK, """{"data":{"m0":{"stats":{"userRating":{"score":3.3}},"flags":{}}}}"""),
        ]);
        var handler = new RecordingHandler(_ => responses.Dequeue());
        using var httpClient = new HttpClient(handler);
        using var service = new AllocineService(NullLogger<AllocineService>.Instance, httpClient);

        await service.PrefetchRatingsAsync([Rated("9")], CancellationToken.None);
        Dictionary<string, string>? ratings = await service.GetRatingsByAllocineIdAsync("9", "Movie", CancellationToken.None);

        Assert.Equal("3.3", ratings!["public"]);
        Assert.Equal(6, handler.Requests.Count);
        Assert.Equal("second", handler.Requests[^1].AllocineAuthToken);
    }

    [Fact]
    public void BulkWikidataQueryMatchesNonDeprecatedStatementsAndReadsEveryNeededClaim()
    {
        string query = AllocineService.BuildWikidataBatchQuery(
            [("P345", "tt0111161"), ("P4947", "278"), ("P345", "tt0068646"), ("P4983", "1396")]);

        Assert.Contains("VALUES (?lookupProp ?lookupValue) { (\"P345\" \"tt0111161\") (\"P345\" \"tt0068646\") }", query, StringComparison.Ordinal);
        Assert.Contains("?item p:P4947 ?lookup . ?lookup ps:P4947 ?lookupValue .", query, StringComparison.Ordinal);
        Assert.Contains("(\"P4983\" \"1396\")", query, StringComparison.Ordinal);

        // A BIND inside the union makes the query service plan the claim join first and time out.
        Assert.DoesNotContain("BIND", query, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(query, "wikibase:DeprecatedRank").Count);
        foreach (string property in new[] { "P31", "P345", "P4947", "P4983", "P1265", "P1267" })
        {
            Assert.Contains($"(\"{property}\" p:{property} ps:{property})", query, StringComparison.Ordinal);
        }
    }

    private (AllocineRefreshTask Task, AllocineRatingStore Store) CreateTask(
        FakeRemoteServer server,
        List<Movie> movies,
        TimeSpan pacing)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(movies.Cast<BaseItem>().ToList());
        var httpClient = new HttpClient(server);
        var service = new AllocineService(NullLogger<AllocineService>.Instance, httpClient);
        var store = new AllocineRatingStore(Path.Combine(_directory, "ratings.db"), NullLogger<AllocineRatingStore>.Instance);
        var cache = new AllocineRatingCacheService(store, service, NullLogger<AllocineRatingCacheService>.Instance);
        var task = new AllocineRefreshTask(
            library.Object,
            cache,
            NullLogger<AllocineRefreshTask>.Instance,
            pacing,
            new PluginConfiguration());
        return (task, store);
    }

    private static Movie CreateMovie(int number)
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = $"Film {number}",
            OriginalTitle = $"Movie {number}",
            ProductionYear = 2015,
        };
        movie.SetProviderId(MetadataProvider.Imdb, Imdb(number));
        movie.SetProviderId(MetadataProvider.Tmdb, (number + 100).ToString(CultureInfo.InvariantCulture));
        return movie;
    }

    private static AllocineRatingsRequest Request(Movie movie)
    {
        Assert.True(AllocineRefreshTask.TryCreateRequest(movie, out AllocineRatingsRequest request));
        return request;
    }

    private static AllocineRatingsRequest Rated(string allocineId) =>
        new($"item-{allocineId}", "Movie", "T", null, 2020, null, null, allocineId);

    private static string Imdb(int number) => string.Create(CultureInfo.InvariantCulture, $"tt{1000000 + number}");

    private static string AllocineId(int number) => (5000 + number).ToString(CultureInfo.InvariantCulture);

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string content) =>
        new(statusCode) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string content) =>
        new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage Checkin()
    {
        byte[] content = new byte[18];
        content[0] = 0x39;
        BinaryPrimitives.WriteUInt64LittleEndian(content.AsSpan(1, 8), 1);
        content[9] = 0x41;
        BinaryPrimitives.WriteUInt64LittleEndian(content.AsSpan(10, 8), 2);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri? RequestUri, string? AllocineAuthToken, string UserAgent, string Body);

    private class RecordingHandler(Func<CapturedRequest, HttpResponseMessage>? respond = null) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.Headers.TryGetValues("AC-Auth-Token", out IEnumerable<string>? token);
            var captured = new CapturedRequest(
                request.Method,
                request.RequestUri,
                token?.SingleOrDefault(),
                request.Headers.UserAgent.ToString(),
                request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            lock (Requests)
            {
                Requests.Add(captured);
            }

            return Respond(captured);
        }

        protected virtual HttpResponseMessage Respond(CapturedRequest request) => respond!(request);
    }

    /// <summary>
    /// Emulates Wikidata (SPARQL, search and entity endpoints), the FCM registration and AlloCiné's
    /// GraphQL endpoint for movies numbered n: IMDb tt(1000000+n), TMDb n+100, Wikidata Q(900000+n)
    /// and AlloCiné 5000+n.
    /// </summary>
    private sealed class FakeRemoteServer : RecordingHandler
    {
        public HttpStatusCode SparqlStatus { get; init; } = HttpStatusCode.OK;

        public HttpStatusCode BatchGraphQlStatus { get; init; } = HttpStatusCode.OK;

        public int Count(string host) => Requests.Count(request => request.RequestUri?.Host == host);

        public IEnumerable<string> Bodies(string host) =>
            Requests.Where(request => request.RequestUri?.Host == host).Select(request => request.Body);

        protected override HttpResponseMessage Respond(CapturedRequest request)
        {
            string host = request.RequestUri!.Host;
            if (host == "android.clients.google.com")
            {
                return request.RequestUri.AbsolutePath.EndsWith("checkin", StringComparison.Ordinal)
                    ? Checkin()
                    : Text("token=fcm-token");
            }

            if (host == "query.wikidata.org")
            {
                return SparqlStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, SparqlResponse(WebUtility.UrlDecode(request.Body["query=".Length..])))
                    : Json(SparqlStatus, "{}");
            }

            if (host == "www.wikidata.org")
            {
                return WikidataApiResponse(request.RequestUri);
            }

            if (host == "graph.allocine.fr")
            {
                JsonNode body = JsonNode.Parse(request.Body)!;
                JsonObject variables = body["variables"]!.AsObject();
                if (variables.Count > 1 && BatchGraphQlStatus != HttpStatusCode.OK)
                {
                    return Json(BatchGraphQlStatus, "{}");
                }

                var data = new JsonObject();
                foreach ((string name, JsonNode? value) in variables)
                {
                    string alias = variables.Count == 1 && body["query"]!.ToString().Contains("movie(id: $id)", StringComparison.Ordinal)
                        ? "movie"
                        : "m" + name[2..];
                    Assert.StartsWith("Movie:", Encoding.UTF8.GetString(Convert.FromBase64String(value!.ToString())), StringComparison.Ordinal);
                    data[alias] = JsonNode.Parse("""{"stats":{"userRating":{"score":4.1},"pressReview":{"score":3.2}},"flags":{"isIncontestable":false,"isClubApproved":{},"isLesIndes":false}}""");
                }

                return Json(HttpStatusCode.OK, new JsonObject { ["data"] = data }.ToJsonString());
            }

            return Json(HttpStatusCode.NotFound, "{}");
        }

        private static string SparqlResponse(string query)
        {
            var bindings = new JsonArray();
            foreach (Match group in Regex.Matches(query, @"VALUES \(\?lookupProp \?lookupValue\) \{([^}]*)\}\s*\?item p:(P\d+)"))
            {
                string property = group.Groups[2].Value;
                foreach (Match literal in Regex.Matches(group.Groups[1].Value, "\\(\"P\\d+\" \"([^\"]+)\"\\)"))
                {
                    string value = literal.Groups[1].Value;
                    int number = property == "P345"
                        ? int.Parse(value[2..], CultureInfo.InvariantCulture) - 1000000
                        : int.Parse(value, CultureInfo.InvariantCulture) - 100;
                    foreach ((string claim, string claimValue, string type) in Claims(number))
                    {
                        bindings.Add(new JsonObject
                        {
                            ["lookupProp"] = new JsonObject { ["value"] = property },
                            ["lookupValue"] = new JsonObject { ["value"] = value },
                            ["item"] = new JsonObject { ["value"] = $"http://www.wikidata.org/entity/Q{900000 + number}" },
                            ["prop"] = new JsonObject { ["value"] = claim },
                            ["value"] = new JsonObject { ["type"] = type, ["value"] = claimValue },
                        });
                    }
                }
            }

            return new JsonObject { ["results"] = new JsonObject { ["bindings"] = bindings } }.ToJsonString();
        }

        private static HttpResponseMessage WikidataApiResponse(Uri uri)
        {
            string decoded = Uri.UnescapeDataString(uri.Query);
            Match search = Regex.Match(decoded, @"haswbstatement:(P\d+)=(\w+)");
            if (search.Success)
            {
                string value = search.Groups[2].Value;
                int number = search.Groups[1].Value == "P345"
                    ? int.Parse(value[2..], CultureInfo.InvariantCulture) - 1000000
                    : int.Parse(value, CultureInfo.InvariantCulture) - 100;
                return Json(HttpStatusCode.OK, $$$"""{"query":{"search":[{"title":"Q{{{900000 + number}}}"}]}}""");
            }

            Match entity = Regex.Match(uri.AbsolutePath, @"EntityData/Q(\d+)\.json");
            int entityNumber = int.Parse(entity.Groups[1].Value, CultureInfo.InvariantCulture) - 900000;
            var claims = new JsonObject();
            foreach ((string claim, string claimValue, string type) in Claims(entityNumber))
            {
                JsonNode value = type == "uri"
                    ? new JsonObject { ["id"] = claimValue[(claimValue.LastIndexOf('/') + 1)..] }
                    : JsonValue.Create(claimValue);
                claims[claim] = new JsonArray(new JsonObject { ["mainsnak"] = new JsonObject { ["datavalue"] = new JsonObject { ["value"] = value } } });
            }

            var entities = new JsonObject { [$"Q{900000 + entityNumber}"] = new JsonObject { ["claims"] = claims } };
            return Json(HttpStatusCode.OK, new JsonObject { ["entities"] = entities }.ToJsonString());
        }

        private static IEnumerable<(string Claim, string Value, string Type)> Claims(int number)
        {
            yield return ("P31", "http://www.wikidata.org/entity/Q11424", "uri");
            yield return ("P345", Imdb(number), "literal");
            yield return ("P4947", (number + 100).ToString(CultureInfo.InvariantCulture), "literal");
            yield return ("P1265", AllocineId(number), "literal");
        }
    }
}
