using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Service to query the Allocine API using strict matching logic.
    /// </summary>
    public sealed class AllocineService : IAllocineMappingProvider, IAllocineBatchProvider, IDisposable
    {
        private const string Token = "eyJ0eXAiOiJKV1QiLCJhbGciOiJSUzI1NiJ9.eyJpYXQiOjE2NzU0NDA1MzcsImV4cCI6MTgzMzU4MDc5OSwidXNlcm5hbWUiOiJhbm9ueW1vdXMiLCJhcHBsaWNhdGlvbl9uYW1lIjoibW9iaWxlIiwidXVpZCI6ImUwZDMxOGYzLTM0ZjAtNGVkZS05OTg0LWY4NTJiYzk0MDZjMSIsInNjb3BlIjpudWxsfQ.fsZIpQa1L6uhs7qohqOXs6PkV2Jxyz-3vWB7y6_FtqaNtjwkJkZA-vmh1FLVTnS65pWKuwy7bN_RuCq-a7R7TWCtIGE0AEAvsHX4fR0hg8u5n-6qqdmVbMk3iqskwOiuybJnqjBOUHsxsRF2pPQ9KJcvxRCfWOHoBY8qGMbxehEqOe20H-i58fQfW1P7amxoo08w0n9Mq_VxJx5Aa0rH5IHy_OEmaMQcCT7ICWD6wSxM34FyZt_IMh-EMdbuX7ML9t3YHi8f7Fu76RKFDPE3l2QFQ48X2S6hrG5k3_cw6t-JwmxicPK1-EENsEk42nja00-YO-Wk7bfPhZ1BT4VtKP48gLvb8pcFitqpTrCTjacJOMrIWvmzTLK1uUW39Ygjv8yhi9TzDfib1a6EwSChZJ8WzCpucliJW6VVDweNQ0B0CHHlDyopUgVjokHaOdQjz_zV058ZL-kK5Cg4ngfehAJMmg0d6zU6EezsKueJRUGENn6105ymW4HC2ZEN_ANbqMHIcM1dJ2lrbkNgJ8G0xGeW_LZq-d8YF2yHHd6ZwmovtSR9QJ99ZlIBX8jF60GnthkXgukQ5tu9dXcCrV6PzBb3eP5NJoUo-t4tiwgINNEyjmQT11U_mgwHGI36p-RBw7Cx_fScq4cGO2z3X5bRF508uf2nxxf_Adi7vnvwxpA";
        private const string GraphUrl = "https://graph.allocine.fr/v1/mobile/";
        private const string MobileUserAgent = "androidapp/9.10.18";
        private const string WikidataUserAgent = "Jellyfin.Plugin.Allocine/0.7.0 (+https://github.com/charlesbel/Jellyfin.Plugin.Allocine)";
        private const string WikidataSparqlUrl = "https://query.wikidata.org/sparql";
        private const string InstanceOfProperty = "P31";
        private const string ImdbProperty = "P345";
        private const string TmdbMovieProperty = "P4947";
        private const string TmdbSeriesProperty = "P4983";
        private const string AllocineMovieProperty = "P1265";
        private const string AllocineSeriesProperty = "P1267";
        private const int MaxSearchHitsPerLookup = 10;

        /// <summary>
        /// Wikidata identifiers resolved by one SPARQL request. Two per media at most, so one request
        /// covers a 50-item refresh chunk while staying far below the endpoint's limits.
        /// </summary>
        internal const int WikidataLookupBatchSize = 100;

        /// <summary>
        /// Movies fetched by one aliased GraphQL request.
        /// </summary>
        internal const int MovieRatingsBatchSize = 50;

        private const string MovieRatingsSelection = @"stats {
                  userRating { score(base: 5) }
                  pressReview { score(base: 5) }
                }
                flags {
                  isIncontestable
                  isClubApproved
                  isLesIndes
                }";

        private static readonly TimeSpan PrefetchLifetime = TimeSpan.FromMinutes(30);
        private static readonly string[] WikidataFactProperties =
        [
            InstanceOfProperty,
            ImdbProperty,
            TmdbMovieProperty,
            TmdbSeriesProperty,
            AllocineMovieProperty,
            AllocineSeriesProperty,
        ];

        private static readonly CompositeFormat SearchUrlFormat = CompositeFormat.Parse("https://www.allocine.fr/_/autocomplete/{0}");
        private static readonly CompositeFormat WikidataSearchUrlFormat = CompositeFormat.Parse("https://www.wikidata.org/w/api.php?action=query&list=search&srnamespace=0&format=json&srsearch={0}");
        private static readonly CompositeFormat WikidataEntityUrlFormat = CompositeFormat.Parse("https://www.wikidata.org/wiki/Special:EntityData/{0}.json");
        private static readonly HashSet<string> NonCanonicalWorkTypes = new(StringComparer.Ordinal)
        {
            "Q914242",
            "Q20644795",
        };

        private readonly HttpClient _httpClient;
        private readonly AllocineAuthTokenProvider _authTokenProvider;
        private readonly ILogger<AllocineService> _logger;
        private readonly SemaphoreSlim _wikidataGate = new(1, 1);
        private readonly TimeSpan _wikidataPacing;
        private readonly TimeProvider _timeProvider = TimeProvider.System;
        private readonly ConcurrentDictionary<string, PrefetchedLookup> _prefetchedLookups = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, PrefetchedMovieRatings> _prefetchedMovieRatings = new(StringComparer.Ordinal);
        private DateTimeOffset _nextWikidataRequestAt = DateTimeOffset.MinValue;
        private long _remoteRequestCount;

        /// <summary>
        /// Initializes a new instance of the <see cref="AllocineService"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public AllocineService(ILogger<AllocineService> logger)
            : this(logger, new HttpClient(), TimeSpan.FromSeconds(1))
        {
        }

        internal AllocineService(ILogger<AllocineService> logger, HttpClient httpClient)
            : this(logger, httpClient, TimeSpan.Zero)
        {
        }

        internal AllocineService(
            ILogger<AllocineService> logger,
            HttpClient httpClient,
            TimeSpan wikidataPacing)
        {
            _httpClient = httpClient;
            _authTokenProvider = new AllocineAuthTokenProvider(SendRemoteAsync);
            _logger = logger;
            _wikidataPacing = wikidataPacing;
        }

        /// <inheritdoc />
        public long RemoteRequestCount => Interlocked.Read(ref _remoteRequestCount);

        /// <summary>
        /// Gets the ratings for a specific movie title and year.
        /// </summary>
        /// <param name="title">The title of the movie.</param>
        /// <param name="year">The release year of the movie.</param>
        /// <returns>A dictionary containing the ratings, or null if not found.</returns>
        public async Task<Dictionary<string, string>?> GetRatings(string title, int year)
        {
            return await GetRatings(title, null, year, "Movie", null, null, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets ratings using stable external identifiers when available.
        /// </summary>
        /// <param name="title">The localized media title.</param>
        /// <param name="originalTitle">The original media title, when known.</param>
        /// <param name="year">The production year.</param>
        /// <param name="mediaType">The Jellyfin media type, Movie or Series.</param>
        /// <param name="imdbId">The IMDb identifier, when known.</param>
        /// <param name="tmdbId">The TMDb identifier, when known.</param>
        /// <param name="cancellationToken">The request cancellation token.</param>
        /// <returns>A dictionary containing the ratings, or null if no unambiguous match exists.</returns>
        public async Task<Dictionary<string, string>?> GetRatings(
            string title,
            string? originalTitle,
            int year,
            string mediaType,
            string? imdbId,
            string? tmdbId,
            CancellationToken cancellationToken = default)
        {
            var request = new AllocineRatingsRequest(
                string.Empty,
                mediaType,
                title,
                originalTitle,
                year,
                imdbId,
                tmdbId);
            string? allocineId = await ResolveAllocineIdAsync(request, cancellationToken).ConfigureAwait(false);
            return allocineId == null
                ? null
                : await GetRatingsByAllocineIdAsync(allocineId, mediaType, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<string?> ResolveAllocineIdAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            AllocineResolvedIdentity resolved = await ResolveIdentityAsync(
                request,
                allowTitleYearFallback: true,
                cancellationToken).ConfigureAwait(false);
            return resolved.AllocineId;
        }

        /// <inheritdoc />
        public async Task<AllocineResolvedIdentity> ResolveIdentityAsync(
            AllocineRatingsRequest request,
            bool allowTitleYearFallback,
            CancellationToken cancellationToken)
        {
            try
            {
                bool isSeries = request.MediaType.Equals("Series", StringComparison.OrdinalIgnoreCase);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "[Allocine] Resolving {MediaType} '{Title}' ({Year})",
                        isSeries ? "series" : "movie",
                        request.Title,
                        request.Year);
                }

                IdResolution resolution = await ResolveAllocineId(
                    request.ImdbId,
                    request.TmdbId,
                    isSeries,
                    cancellationToken).ConfigureAwait(false);
                if (resolution.IsIncomplete)
                {
                    return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, false, true);
                }

                if (resolution.IsConflict)
                {
                    _logger.LogWarning("[Allocine] Conflicting external identifiers; refusing to select a media.");
                    return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, true);
                }

                if (resolution.Id != null)
                {
                    return new AllocineResolvedIdentity(
                        resolution.Id,
                        AllocineResolutionSource.ExactIdentifiers,
                        false);
                }

                if (!allowTitleYearFallback)
                {
                    return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, false);
                }

                string? allocineId = await SearchMedia(
                    request.Title,
                    request.OriginalTitle,
                    request.Year,
                    isSeries,
                    cancellationToken).ConfigureAwait(false);
                if (allocineId == null)
                {
                    _logger.LogWarning("[Allocine] No valid match found for '{Title}' ({Year})", request.Title, request.Year);
                    return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, false);
                }

                return new AllocineResolvedIdentity(allocineId, AllocineResolutionSource.TitleYear, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Allocine] Error resolving exact AlloCiné identity");
                return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, false, true);
            }
        }

        /// <inheritdoc />
        public async Task<Dictionary<string, string>?> GetRatingsByAllocineIdAsync(
            string allocineId,
            string mediaType,
            CancellationToken cancellationToken)
        {
            try
            {
                if (!Regex.IsMatch(allocineId, "^[1-9][0-9]{0,11}$", RegexOptions.CultureInvariant)
                    || (!mediaType.Equals("Movie", StringComparison.OrdinalIgnoreCase)
                        && !mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                bool isSeries = mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase);
                return isSeries
                    ? await GetStatsFromPublicPage(allocineId, true, cancellationToken).ConfigureAwait(false)
                    : await GetMovieStats(allocineId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Allocine] Error fetching ratings for a validated AlloCiné identity");
                return null;
            }
        }

        /// <inheritdoc />
        public Task<Dictionary<string, string>?> GetRatingsAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            return GetRatings(
                request.Title,
                request.OriginalTitle,
                request.Year,
                request.MediaType,
                request.ImdbId,
                request.TmdbId,
                cancellationToken);
        }

        /// <inheritdoc />
        public async Task PrefetchIdentitiesAsync(
            IReadOnlyCollection<AllocineRatingsRequest> requests,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(requests);
            PruneExpiredPrefetches();
            var pending = new List<(string Property, string Value)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (AllocineRatingsRequest request in requests)
            {
                bool isSeries = request.MediaType.Equals("Series", StringComparison.OrdinalIgnoreCase);
                if (!TryBuildIdentifiers(request.ImdbId, request.TmdbId, isSeries, out List<(string Property, string Value)> identifiers))
                {
                    continue;
                }

                foreach ((string property, string value) in identifiers)
                {
                    if (seen.Add(LookupKey(property, value)) && !TryGetPrefetchedLookup(property, value, out _))
                    {
                        pending.Add((property, value));
                    }
                }
            }

            foreach ((string Property, string Value)[] chunk in pending.Chunk(WikidataLookupBatchSize))
            {
                await PrefetchWikidataChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            }

            if (pending.Count > 0 && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "[Allocine] Prefetched {Count} Wikidata identifiers in {Requests} request(s).",
                    pending.Count,
                    (pending.Count + WikidataLookupBatchSize - 1) / WikidataLookupBatchSize);
            }
        }

        /// <inheritdoc />
        public async Task PrefetchRatingsAsync(
            IReadOnlyCollection<AllocineRatingsRequest> requests,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(requests);
            PruneExpiredPrefetches();
            string[] movieIds = requests
                .Where(request => request.MediaType.Equals("Movie", StringComparison.OrdinalIgnoreCase)
                    && AllocineProviderNames.IsValidId(request.AllocineId))
                .Select(request => request.AllocineId!)
                .Distinct(StringComparer.Ordinal)
                .Where(id => !_prefetchedMovieRatings.ContainsKey(id))
                .ToArray();
            foreach (string[] chunk in movieIds.Chunk(MovieRatingsBatchSize))
            {
                try
                {
                    await PrefetchMovieRatingsChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Allocine] Bulk GraphQL ratings failed; falling back to per-item requests.");
                }
            }
        }

        /// <inheritdoc />
        public AllocineResolvedIdentity? TryResolvePrefetchedIdentity(AllocineRatingsRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            bool isSeries = request.MediaType.Equals("Series", StringComparison.OrdinalIgnoreCase);
            if (!TryBuildIdentifiers(request.ImdbId, request.TmdbId, isSeries, out List<(string Property, string Value)> identifiers))
            {
                return new AllocineResolvedIdentity(null, AllocineResolutionSource.None, true);
            }

            if (identifiers.Count == 0)
            {
                return null;
            }

            var lookups = new List<WikidataLookup>(identifiers.Count);
            foreach ((string property, string value) in identifiers)
            {
                if (!TryGetPrefetchedLookup(property, value, out WikidataLookup? lookup))
                {
                    return null;
                }

                lookups.Add(lookup!);
            }

            IdResolution resolution = EvaluateWikidataLookups(identifiers, lookups, isSeries);
            return resolution.IsConflict
                ? new AllocineResolvedIdentity(null, AllocineResolutionSource.None, true)
                : new AllocineResolvedIdentity(
                    resolution.Id,
                    resolution.Id == null ? AllocineResolutionSource.None : AllocineResolutionSource.ExactIdentifiers,
                    false);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _authTokenProvider.Dispose();
            _httpClient.Dispose();
            _wikidataGate.Dispose();
        }

        private Task<HttpResponseMessage> SendRemoteAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _remoteRequestCount);
            return _httpClient.SendAsync(request, cancellationToken);
        }

        private Task<HttpResponseMessage> SendWikidataGetAsync(
            string url,
            CancellationToken cancellationToken)
        {
            return SendWikidataAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
        }

        private async Task<HttpResponseMessage> SendWikidataAsync(
            Func<HttpRequestMessage> createRequest,
            CancellationToken cancellationToken)
        {
            await _wikidataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    TimeSpan pacingDelay = _nextWikidataRequestAt - DateTimeOffset.UtcNow;
                    if (pacingDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(pacingDelay, cancellationToken).ConfigureAwait(false);
                    }

                    _nextWikidataRequestAt = DateTimeOffset.UtcNow + _wikidataPacing;
                    using HttpRequestMessage request = createRequest();
                    request.Headers.UserAgent.ParseAdd(WikidataUserAgent);
                    HttpResponseMessage response = await SendRemoteAsync(request, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 1)
                    {
                        return response;
                    }

                    TimeSpan retryDelay = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)
                        ?? _wikidataPacing;
                    if (retryDelay < TimeSpan.Zero)
                    {
                        retryDelay = TimeSpan.Zero;
                    }

                    if (retryDelay > TimeSpan.FromMinutes(1))
                    {
                        return response;
                    }

                    response.Dispose();
                    if (retryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _wikidataGate.Release();
            }
        }

        private async Task<IdResolution> ResolveAllocineId(
            string? imdbId,
            string? tmdbId,
            bool isSeries,
            CancellationToken cancellationToken)
        {
            if (!TryBuildIdentifiers(imdbId, tmdbId, isSeries, out List<(string Property, string Value)> identifiers))
            {
                return new IdResolution(null, true);
            }

            var lookups = new List<WikidataLookup>(identifiers.Count);
            foreach ((string property, string value) in identifiers)
            {
                lookups.Add(TryGetPrefetchedLookup(property, value, out WikidataLookup? prefetched)
                    ? prefetched!
                    : await FetchWikidataLookupAsync(property, value, cancellationToken).ConfigureAwait(false));
            }

            return EvaluateWikidataLookups(identifiers, lookups, isSeries);
        }

        private static bool TryBuildIdentifiers(
            string? imdbId,
            string? tmdbId,
            bool isSeries,
            out List<(string Property, string Value)> identifiers)
        {
            identifiers = [];
            bool imdbSupplied = !string.IsNullOrWhiteSpace(imdbId);
            bool tmdbSupplied = !string.IsNullOrWhiteSpace(tmdbId);
            if (imdbSupplied && !Regex.IsMatch(imdbId!, "^tt[0-9]{7,9}$", RegexOptions.CultureInvariant))
            {
                return false;
            }

            if (tmdbSupplied && !Regex.IsMatch(tmdbId!, "^[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant))
            {
                return false;
            }

            if (imdbSupplied)
            {
                identifiers.Add((ImdbProperty, imdbId!));
            }

            if (tmdbSupplied)
            {
                identifiers.Add((isSeries ? TmdbSeriesProperty : TmdbMovieProperty, tmdbId!));
            }

            return true;
        }

        /// <summary>
        /// Looks up one external identifier the way the per-item path always did: a CirrusSearch
        /// statement search, then every matching entity.
        /// </summary>
        private async Task<WikidataLookup> FetchWikidataLookupAsync(
            string property,
            string value,
            CancellationToken cancellationToken)
        {
            var entities = new List<WikidataEntity>();
            try
            {
                string searchExpression = $"haswbstatement:{property}={value}";
                string searchUrl = string.Format(
                    CultureInfo.InvariantCulture,
                    WikidataSearchUrlFormat,
                    Uri.EscapeDataString(searchExpression));
                using HttpResponseMessage searchResponse = await SendWikidataGetAsync(searchUrl, cancellationToken).ConfigureAwait(false);
                searchResponse.EnsureSuccessStatusCode();
                JsonNode? searchData = JsonNode.Parse(await searchResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                bool complete = searchData?["continue"] == null;
                JsonArray? searchResults = searchData?["query"]?["search"]?.AsArray();
                if (searchResults == null)
                {
                    return new WikidataLookup(true, entities);
                }

                foreach (JsonNode? result in searchResults)
                {
                    string entityId = result?["title"]?.ToString() ?? string.Empty;
                    if (!Regex.IsMatch(entityId, "^Q[1-9][0-9]*$", RegexOptions.CultureInvariant))
                    {
                        continue;
                    }

                    string entityUrl = string.Format(CultureInfo.InvariantCulture, WikidataEntityUrlFormat, entityId);
                    using HttpResponseMessage entityResponse = await SendWikidataGetAsync(entityUrl, cancellationToken).ConfigureAwait(false);
                    entityResponse.EnsureSuccessStatusCode();
                    JsonNode? entityData = JsonNode.Parse(await entityResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    entities.Add(new WikidataEntity(entityId, ClaimsFromEntityJson(entityData?["entities"]?[entityId]?["claims"])));
                }

                return new WikidataLookup(complete, entities);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Exact identifier resolution failed for {Property}; trying the next safe strategy.", property);
                return new WikidataLookup(false, entities);
            }
        }

        private IdResolution EvaluateWikidataLookups(
            List<(string Property, string Value)> identifiers,
            IReadOnlyList<WikidataLookup> lookups,
            bool isSeries)
        {
            var resolvedIds = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<(string AllocineId, HashSet<string> InstanceOf)>();
            bool rejectedConflictingClaim = false;
            string allocineProperty = isSeries ? AllocineSeriesProperty : AllocineMovieProperty;
            for (int index = 0; index < identifiers.Count; index++)
            {
                WikidataLookup lookup = lookups[index];
                if (!lookup.IsComplete)
                {
                    return new IdResolution(null, false, true);
                }

                foreach (WikidataEntity entity in lookup.Entities)
                {
                    if (!EntityMatchesSearchIdentifier(entity.Claims, identifiers, identifiers[index].Property, out bool conflictingClaim))
                    {
                        rejectedConflictingClaim |= conflictingClaim;
                        continue;
                    }

                    var instanceOf = new HashSet<string>(ClaimEntityIds(entity.Claims, InstanceOfProperty), StringComparer.Ordinal);
                    foreach (string allocineId in ClaimValues(entity.Claims, allocineProperty))
                    {
                        if (Regex.IsMatch(allocineId, "^[1-9][0-9]{0,11}$", RegexOptions.CultureInvariant))
                        {
                            resolvedIds.Add(allocineId);
                            candidates.Add((allocineId, instanceOf));
                        }
                    }
                }
            }

            if (resolvedIds.Count > 1)
            {
                resolvedIds = PreferCanonicalAllocineIds(candidates);
            }

            if (resolvedIds.Count > 1
                || rejectedConflictingClaim
                || (identifiers.Count == 1 && resolvedIds.Count == 0))
            {
                return new IdResolution(null, true);
            }

            string? exactId = resolvedIds.SingleOrDefault();
            if (exactId != null && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[Allocine] Resolved exact AlloCiné ID {Id} from external identifiers.", exactId);
            }

            return new IdResolution(exactId, false);
        }

        private bool TryGetPrefetchedLookup(string property, string value, out WikidataLookup? lookup)
        {
            lookup = null;
            string key = LookupKey(property, value);
            if (!_prefetchedLookups.TryGetValue(key, out PrefetchedLookup? prefetched))
            {
                return false;
            }

            if (prefetched.ExpiresAt <= _timeProvider.GetUtcNow())
            {
                _prefetchedLookups.TryRemove(key, out _);
                return false;
            }

            lookup = new WikidataLookup(true, prefetched.Entities);
            return true;
        }

        private async Task PrefetchWikidataChunkAsync(
            IReadOnlyList<(string Property, string Value)> lookups,
            CancellationToken cancellationToken)
        {
            string query = BuildWikidataBatchQuery(lookups);
            var byLookup = new Dictionary<string, Dictionary<string, WikidataEntity>>(StringComparer.Ordinal);
            foreach ((string property, string value) in lookups)
            {
                byLookup[LookupKey(property, value)] = new Dictionary<string, WikidataEntity>(StringComparer.Ordinal);
            }

            try
            {
                using HttpResponseMessage response = await SendWikidataAsync(
                    () =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, WikidataSparqlUrl)
                        {
                            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("query", query)]),
                        };
                        request.Headers.Accept.ParseAdd("application/sparql-results+json");
                        return request;
                    },
                    cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                JsonNode? data = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (data?["results"]?["bindings"] is not JsonArray bindings)
                {
                    _logger.LogWarning("[Allocine] Bulk Wikidata lookup returned no result set; falling back to per-item lookups.");
                    return;
                }

                foreach (JsonNode? binding in bindings)
                {
                    string lookupProperty = binding?["lookupProp"]?["value"]?.ToString() ?? string.Empty;
                    string lookupValue = binding?["lookupValue"]?["value"]?.ToString() ?? string.Empty;
                    string property = binding?["prop"]?["value"]?.ToString() ?? string.Empty;
                    string entityId = EntityIdFromUri(binding?["item"]?["value"]?.ToString());
                    if (!byLookup.TryGetValue(LookupKey(lookupProperty, lookupValue), out Dictionary<string, WikidataEntity>? entities)
                        || !Regex.IsMatch(entityId, "^Q[1-9][0-9]*$", RegexOptions.CultureInvariant)
                        || Array.IndexOf(WikidataFactProperties, property) < 0)
                    {
                        continue;
                    }

                    if (!entities.TryGetValue(entityId, out WikidataEntity? entity))
                    {
                        entity = new WikidataEntity(entityId, new Dictionary<string, List<string?>>(StringComparer.Ordinal));
                        entities[entityId] = entity;
                    }

                    if (!entity.Claims.TryGetValue(property, out List<string?>? values))
                    {
                        values = [];
                        entity.Claims[property] = values;
                    }

                    JsonNode? valueNode = binding?["value"];
                    if (valueNode != null)
                    {
                        string? value = valueNode["type"]?.ToString() == "uri"
                            ? EntityIdFromUri(valueNode["value"]?.ToString())
                            : valueNode["value"]?.ToString();
                        if (!values.Contains(value))
                        {
                            values.Add(value);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Bulk Wikidata lookup failed; falling back to per-item lookups.");
                return;
            }

            DateTimeOffset expiresAt = _timeProvider.GetUtcNow() + PrefetchLifetime;
            foreach ((string key, Dictionary<string, WikidataEntity> entities) in byLookup)
            {
                // The per-item search reads one page of ten hits and treats more as incomplete; keep
                // such rare identifiers on that path instead of widening what counts as an answer.
                if (entities.Count <= MaxSearchHitsPerLookup)
                {
                    _prefetchedLookups[key] = new PrefetchedLookup([.. entities.Values], expiresAt);
                }
            }
        }

        /// <summary>
        /// Builds one SPARQL query that finds the items holding any of the identifiers through a
        /// non-deprecated statement (what CirrusSearch's <c>haswbstatement</c> indexes) and returns
        /// every value, of any rank, of the claims the per-item path reads. The lookup property is a
        /// <c>VALUES</c> column rather than a <c>BIND</c>: with a <c>BIND</c> in the union, the query
        /// service plans the claim join first and times out.
        /// </summary>
        /// <param name="lookups">The validated property/value pairs to resolve.</param>
        /// <returns>The SPARQL query text.</returns>
        internal static string BuildWikidataBatchQuery(IReadOnlyList<(string Property, string Value)> lookups)
        {
            var query = new StringBuilder("SELECT ?lookupProp ?lookupValue ?item ?prop ?value WHERE {\n");
            bool first = true;
            foreach (IGrouping<string, (string Property, string Value)> group in lookups.GroupBy(lookup => lookup.Property, StringComparer.Ordinal))
            {
                if (!first)
                {
                    query.Append("  UNION\n");
                }

                first = false;
                query.Append("  { VALUES (?lookupProp ?lookupValue) {");
                foreach ((string property, string value) in group)
                {
                    query.Append(CultureInfo.InvariantCulture, $" (\"{property}\" \"{value}\")");
                }

                query.Append(CultureInfo.InvariantCulture, $" }}\n    ?item p:{group.Key} ?lookup . ?lookup ps:{group.Key} ?lookupValue .\n");
                query.Append("    ?lookup wikibase:rank ?lookupRank . FILTER(?lookupRank != wikibase:DeprecatedRank) }\n");
            }

            query.Append("  VALUES (?prop ?claim ?statementValue) {");
            foreach (string property in WikidataFactProperties)
            {
                query.Append(CultureInfo.InvariantCulture, $" (\"{property}\" p:{property} ps:{property})");
            }

            query.Append(" }\n  ?item ?claim ?statement .\n  OPTIONAL { ?statement ?statementValue ?value . }\n}");
            return query.ToString();
        }

        private static string EntityIdFromUri(string? uri)
        {
            const string EntityPrefix = "http://www.wikidata.org/entity/";
            return uri != null && uri.StartsWith(EntityPrefix, StringComparison.Ordinal)
                ? uri[EntityPrefix.Length..]
                : uri ?? string.Empty;
        }

        private static string LookupKey(string property, string value) => string.Concat(property, "=", value);

        private void PruneExpiredPrefetches()
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            foreach (KeyValuePair<string, PrefetchedLookup> entry in _prefetchedLookups)
            {
                if (entry.Value.ExpiresAt <= now)
                {
                    _prefetchedLookups.TryRemove(entry.Key, out _);
                }
            }

            foreach (KeyValuePair<string, PrefetchedMovieRatings> entry in _prefetchedMovieRatings)
            {
                if (entry.Value.ExpiresAt <= now)
                {
                    _prefetchedMovieRatings.TryRemove(entry.Key, out _);
                }
            }
        }

        private async Task<string?> SearchMedia(
            string targetTitle,
            string? originalTitle,
            int targetYear,
            bool isSeries,
            CancellationToken cancellationToken)
        {
            var exactIds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(originalTitle)
                && !NormalizeTitle(originalTitle).Equals(NormalizeTitle(targetTitle), StringComparison.Ordinal))
            {
                exactIds.UnionWith(await SearchMediaBySingleTitle(originalTitle, targetYear, isSeries, cancellationToken).ConfigureAwait(false));
            }

            exactIds.UnionWith(await SearchMediaBySingleTitle(targetTitle, targetYear, isSeries, cancellationToken).ConfigureAwait(false));
            if (exactIds.Count != 1)
            {
                _logger.LogWarning(
                    "[Allocine] Exact title/year fallback produced {Count} distinct matches; refusing an ambiguous result.",
                    exactIds.Count);
                return null;
            }

            string exactId = exactIds.First();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[Allocine] Selected exact title/year fallback [ID: {Id}]", exactId);
            }

            return exactId;
        }

        private async Task<HashSet<string>> SearchMediaBySingleTitle(
            string targetTitle,
            int targetYear,
            bool isSeries,
            CancellationToken cancellationToken)
        {
            var encodedQuery = Uri.EscapeDataString(targetTitle);
            var url = string.Format(CultureInfo.InvariantCulture, SearchUrlFormat, encodedQuery);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[Allocine] Search URL: {Url}", url);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(MobileUserAgent);
            using HttpResponseMessage response = await SendRemoteAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var data = JsonNode.Parse(json);
            var results = data?["results"]?.AsArray();

            if (results == null)
            {
                _logger.LogWarning("[Allocine] API returned no 'results' array.");
                return [];
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[Allocine] API returned {Count} candidates.", results.Count);
            }

            var exactIds = new HashSet<string>(StringComparer.Ordinal);
            string expectedEntityType = isSeries ? "series" : "movie";
            string normalizedTarget = NormalizeTitle(targetTitle);

            foreach (var item in results)
            {
                if (!expectedEntityType.Equals(item?["entity_type"]?.ToString(), StringComparison.Ordinal))
                {
                    continue;
                }

                var candidateTitle = item["label"]?.ToString() ?? string.Empty;
                var candidateOriginalTitle = item["original_label"]?.ToString() ?? string.Empty;
                var candidateYearStr = item["data"]?["year"]?.ToString() ?? "0";
                var id = item["data"]?["id"]?.ToString();

                if (!int.TryParse(candidateYearStr, out int candidateYear))
                {
                    candidateYear = 0;
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("[Allocine] Evaluating candidate: '{CandidateTitle}' ({CandidateYear}) [ID: {Id}]", candidateTitle, candidateYear, id);
                }

                if (candidateYear != targetYear)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("[Allocine] -> Discarded: Year mismatch (Target: {TargetYear}, Candidate: {CandidateYear})", targetYear, candidateYear);
                    }

                    continue;
                }

                bool exactTitle = normalizedTarget.Equals(NormalizeTitle(candidateTitle), StringComparison.Ordinal)
                    || normalizedTarget.Equals(NormalizeTitle(candidateOriginalTitle), StringComparison.Ordinal);
                if (exactTitle && id != null && Regex.IsMatch(id, "^[1-9][0-9]{0,11}$", RegexOptions.CultureInvariant))
                {
                    exactIds.Add(id);
                }
            }

            return exactIds;
        }

        private async Task<Dictionary<string, string>?> GetMovieStats(string movieId, CancellationToken cancellationToken)
        {
            if (TryTakePrefetchedMovieRatings(movieId, out Dictionary<string, string>? prefetched))
            {
                // A bulk answer without ratings is the same outcome as a per-item GraphQL miss.
                return prefetched ?? await GetStatsFromPublicPage(movieId, false, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                Dictionary<string, string>? graphRatings = await GetMovieStatsFromGraphQl(movieId, cancellationToken).ConfigureAwait(false);
                if (graphRatings != null)
                {
                    return graphRatings;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Authenticated GraphQL ratings failed; trying the public page fallback.");
            }

            return await GetStatsFromPublicPage(movieId, false, cancellationToken).ConfigureAwait(false);
        }

        private async Task<Dictionary<string, string>?> GetMovieStatsFromGraphQl(
            string movieId,
            CancellationToken cancellationToken)
        {
            string query = "query MovieMini($id: String) {\n  movie(id: $id) {\n                "
                + MovieRatingsSelection
                + "\n  }\n}";
            var payload = new
            {
                query,
                variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["id"] = EncodeMovieId(movieId) },
            };

            JsonNode? node = await PostGraphQlAsync(payload, cancellationToken).ConfigureAwait(false);
            if (node == null)
            {
                return null;
            }

            Dictionary<string, string> result = ParseGraphQlMovie(node["data"]?["movie"]);
            return result.Count == 0 ? null : result;
        }

        private async Task PrefetchMovieRatingsChunkAsync(
            string[] movieIds,
            CancellationToken cancellationToken)
        {
            var query = new StringBuilder("query MovieRatingsBatch(");
            var variables = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 0; index < movieIds.Length; index++)
            {
                query.Append(index == 0 ? string.Empty : ", ").Append(CultureInfo.InvariantCulture, $"$id{index}: String");
                variables[string.Create(CultureInfo.InvariantCulture, $"id{index}")] = EncodeMovieId(movieIds[index]);
            }

            query.Append(") {\n");
            for (int index = 0; index < movieIds.Length; index++)
            {
                query.Append(CultureInfo.InvariantCulture, $"  m{index}: movie(id: $id{index}) {{\n                ")
                    .Append(MovieRatingsSelection)
                    .Append("\n  }\n");
            }

            query.Append('}');
            JsonNode? node = await PostGraphQlAsync(new { query = query.ToString(), variables }, cancellationToken).ConfigureAwait(false);
            if (node?["data"] is not JsonObject data)
            {
                _logger.LogWarning("[Allocine] Bulk GraphQL ratings returned no data; falling back to per-item requests.");
                return;
            }

            var erroredAliases = new HashSet<string>(StringComparer.Ordinal);
            if (node["errors"] is JsonArray errors)
            {
                foreach (JsonNode? error in errors)
                {
                    if (error?["path"] is JsonArray path && path.Count > 0)
                    {
                        erroredAliases.Add(path[0]?.ToString() ?? string.Empty);
                    }
                }
            }

            DateTimeOffset expiresAt = _timeProvider.GetUtcNow() + PrefetchLifetime;
            for (int index = 0; index < movieIds.Length; index++)
            {
                string alias = string.Create(CultureInfo.InvariantCulture, $"m{index}");
                if (erroredAliases.Contains(alias) || !data.ContainsKey(alias))
                {
                    continue;
                }

                Dictionary<string, string> ratings = ParseGraphQlMovie(data[alias]);
                _prefetchedMovieRatings[movieIds[index]] = new PrefetchedMovieRatings(
                    ratings.Count == 0 ? null : ratings,
                    expiresAt);
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[Allocine] Prefetched GraphQL ratings for {Count} movies in one request.", movieIds.Length);
            }
        }

        private bool TryTakePrefetchedMovieRatings(string movieId, out Dictionary<string, string>? ratings)
        {
            ratings = null;
            if (!_prefetchedMovieRatings.TryRemove(movieId, out PrefetchedMovieRatings? prefetched)
                || prefetched.ExpiresAt <= _timeProvider.GetUtcNow())
            {
                return false;
            }

            ratings = prefetched.Ratings == null
                ? null
                : new Dictionary<string, string>(prefetched.Ratings, StringComparer.Ordinal);
            return true;
        }

        /// <summary>
        /// Posts one GraphQL document, renewing the anonymous FCM token once when AlloCiné rejects it.
        /// </summary>
        /// <returns>The parsed response, or <see langword="null"/> after an HTTP failure.</returns>
        private async Task<JsonNode?> PostGraphQlAsync(object payload, CancellationToken cancellationToken)
        {
            string body = JsonSerializer.Serialize(payload);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string authToken = await _authTokenProvider
                    .GetTokenAsync(forceRefresh: attempt > 0, cancellationToken)
                    .ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Post, GraphUrl);
                request.Headers.UserAgent.ParseAdd(MobileUserAgent);
                request.Headers.Add("Authorization", $"Bearer {Token}");
                request.Headers.Add("AC-Auth-Token", authToken);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using HttpResponseMessage response = await SendRemoteAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "[Allocine] GraphQL ratings returned HTTP {StatusCode} on attempt {Attempt}.",
                        (int)response.StatusCode,
                        attempt + 1);
                    if (attempt == 0 && IsAuthenticationFailure(response.StatusCode))
                    {
                        continue;
                    }

                    return null;
                }

                string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonNode? node = JsonNode.Parse(json);
                if (attempt == 0 && HasAuthenticationError(node))
                {
                    continue;
                }

                return node;
            }

            return null;
        }

        private static string EncodeMovieId(string movieId)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"Movie:{movieId}"));
        }

        private async Task<Dictionary<string, string>?> GetStatsFromPublicPage(
            string mediaId,
            bool isSeries,
            CancellationToken cancellationToken)
        {
            string url = isSeries
                ? AllocineProviderNames.SeriesUrl(mediaId)
                : AllocineProviderNames.MovieUrl(mediaId);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[Allocine] Using public {MediaType} page for ID {Id}.", isSeries ? "series" : "movie", mediaId);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(MobileUserAgent);
            using HttpResponseMessage response = await SendRemoteAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Dictionary<string, string>? ratings = AllocineRatingsParser.Parse(html);
            if (ratings == null)
            {
                _logger.LogWarning("[Allocine] Public movie page did not contain usable ratings.");
            }

            return ratings;
        }

        /// <summary>
        /// Maps one GraphQL movie to the plugin's rating keys. <c>MovieFlags</c> exposes
        /// <c>isIncontestable</c> (Classiques), <c>isClubApproved</c> (a JSON object whose
        /// <c>club300</c> key is Le club Aime) and <c>isLesIndes</c>. AlloCiné's pages never show the
        /// Les Indés pill next to the Classiques one, so a classic is not reported as Les Indés.
        /// </summary>
        private static Dictionary<string, string> ParseGraphQlMovie(JsonNode? movie)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (movie is not JsonObject)
            {
                return result;
            }

            JsonNode? stats = movie["stats"];
            JsonNode? flags = movie["flags"];
            if (stats?["pressReview"]?["score"] is JsonNode press)
            {
                result["presse"] = press.ToString();
            }

            if (stats?["userRating"]?["score"] is JsonNode user)
            {
                result["public"] = user.ToString();
            }

            JsonObject? clubApproved = flags?["isClubApproved"] as JsonObject;
            bool classiques = IsJsonTrue(flags?["isIncontestable"]);
            bool clubAime = IsJsonTrue(clubApproved?["club300"]);
            bool lesIndes = !classiques && IsJsonTrue(flags?["isLesIndes"]);
            bool clubScream = clubApproved?.Any(entry =>
                entry.Key.Contains("scream", StringComparison.OrdinalIgnoreCase) && IsJsonTrue(entry.Value)) == true;
            if (result.Count == 0 && !classiques && !clubAime && !lesIndes && !clubScream)
            {
                return result;
            }

            AllocineEditorialFlags.Apply(result, classiques, clubAime, lesIndes, clubScream);
            return result;
        }

        private static bool IsJsonTrue(JsonNode? node)
        {
            if (node is not JsonValue value)
            {
                return false;
            }

            if (value.TryGetValue(out bool flag))
            {
                return flag;
            }

            return value.TryGetValue(out string? text)
                && (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1");
        }

        private static bool HasAuthenticationError(JsonNode? node)
        {
            if (node?["errors"] is not JsonArray errors)
            {
                return false;
            }

            foreach (JsonNode? error in errors)
            {
                string message = error?["message"]?.ToString() ?? string.Empty;
                if (message.Contains("token", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("auth", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsAuthenticationFailure(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.BadRequest
                || statusCode == HttpStatusCode.Unauthorized
                || statusCode == HttpStatusCode.Forbidden;
        }

        private static Dictionary<string, List<string?>> ClaimsFromEntityJson(JsonNode? claims)
        {
            var result = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
            foreach (string property in WikidataFactProperties)
            {
                if (claims?[property] is not JsonArray values)
                {
                    continue;
                }

                var converted = new List<string?>(values.Count);
                foreach (JsonNode? value in values)
                {
                    JsonNode? dataValue = value?["mainsnak"]?["datavalue"]?["value"];
                    converted.Add(dataValue is JsonObject entity ? entity["id"]?.ToString() : dataValue?.ToString());
                }

                result[property] = converted;
            }

            return result;
        }

        private static bool ClaimContains(Dictionary<string, List<string?>> claims, string property, string expectedValue)
        {
            return claims.TryGetValue(property, out List<string?>? values)
                && values.Any(value => expectedValue.Equals(value, StringComparison.Ordinal));
        }

        private static bool EntityMatchesSearchIdentifier(
            Dictionary<string, List<string?>> claims,
            List<(string Property, string Value)> identifiers,
            string searchProperty,
            out bool conflictingClaim)
        {
            conflictingClaim = false;
            (string _, string searchValue) = identifiers.First(identifier => identifier.Property == searchProperty);
            if (!ClaimContains(claims, searchProperty, searchValue))
            {
                return false;
            }

            foreach ((string property, string value) in identifiers)
            {
                if (property == searchProperty || !claims.ContainsKey(property))
                {
                    continue;
                }

                if (!ClaimContains(claims, property, value))
                {
                    conflictingClaim = true;
                    return false;
                }
            }

            return true;
        }

        private static IEnumerable<string> ClaimValues(Dictionary<string, List<string?>> claims, string property)
        {
            return claims.TryGetValue(property, out List<string?>? values)
                ? values.OfType<string>()
                : [];
        }

        private static IEnumerable<string> ClaimEntityIds(Dictionary<string, List<string?>> claims, string property)
        {
            return ClaimValues(claims, property)
                .Where(entityId => Regex.IsMatch(entityId, "^Q[1-9][0-9]*$", RegexOptions.CultureInvariant));
        }

        private static HashSet<string> PreferCanonicalAllocineIds(
            List<(string AllocineId, HashSet<string> InstanceOf)> candidates)
        {
            var canonical = new HashSet<string>(StringComparer.Ordinal);
            foreach ((string allocineId, HashSet<string> instanceOf) in candidates)
            {
                if (!instanceOf.Overlaps(NonCanonicalWorkTypes))
                {
                    canonical.Add(allocineId);
                }
            }

            return canonical.Count == 1 ? canonical : [.. candidates.Select(candidate => candidate.AllocineId)];
        }

        private static string NormalizeTitle(string value)
        {
            string decomposed = value.Normalize(NormalizationForm.FormD);
            var builder = new StringBuilder(decomposed.Length);
            foreach (char character in decomposed)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
                if (category != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(character))
                {
                    builder.Append(char.ToLowerInvariant(character));
                }
            }

            return builder.ToString();
        }

        private readonly record struct IdResolution(string? Id, bool IsConflict, bool IsIncomplete = false);

        private sealed record WikidataEntity(string Id, Dictionary<string, List<string?>> Claims);

        private sealed record WikidataLookup(bool IsComplete, IReadOnlyList<WikidataEntity> Entities);

        private sealed record PrefetchedLookup(IReadOnlyList<WikidataEntity> Entities, DateTimeOffset ExpiresAt);

        private sealed record PrefetchedMovieRatings(Dictionary<string, string>? Ratings, DateTimeOffset ExpiresAt);
    }
}
