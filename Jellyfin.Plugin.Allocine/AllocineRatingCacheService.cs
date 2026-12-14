using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Serves cached ratings immediately and coalesces due remote refreshes.
    /// </summary>
    public sealed class AllocineRatingCacheService
    {
        private readonly AllocineRatingStore _store;
        private readonly IAllocineRatingProvider _provider;
        private readonly ILogger<AllocineRatingCacheService> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _inFlight = new(StringComparer.Ordinal);

        /// <summary>
        /// Initializes a new instance of the <see cref="AllocineRatingCacheService"/> class.
        /// </summary>
        /// <param name="store">The private plugin store.</param>
        /// <param name="provider">The remote rating provider.</param>
        /// <param name="logger">The logger.</param>
        public AllocineRatingCacheService(
            AllocineRatingStore store,
            IAllocineRatingProvider provider,
            ILogger<AllocineRatingCacheService> logger)
            : this(store, provider, logger, TimeProvider.System)
        {
        }

        internal AllocineRatingCacheService(
            AllocineRatingStore store,
            IAllocineRatingProvider provider,
            ILogger<AllocineRatingCacheService> logger,
            TimeProvider timeProvider)
        {
            _store = store;
            _provider = provider;
            _logger = logger;
            _timeProvider = timeProvider;
        }

        /// <summary>
        /// Gets the provider's bulk capability, when it has one.
        /// </summary>
        internal IAllocineBatchProvider? BatchProvider => _provider as IAllocineBatchProvider;

        /// <summary>
        /// Returns any valid cached rating immediately. A remote lookup is performed only when no
        /// displayable rating exists and the retry backoff permits it.
        /// </summary>
        /// <param name="request">The exact media identity.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The cached or fetched ratings, or <see langword="null"/>.</returns>
        public async Task<Dictionary<string, string>?> GetRatingsAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            request = await BindKnownAllocineIdAsync(request, cancellationToken).ConfigureAwait(false);
            AllocineCacheEntry? cached = await TryReadAsync(request, cancellationToken).ConfigureAwait(false);
            if (HasValidRatings(cached, request) && AllocineEditorialFlags.HasKeys(cached!.Ratings))
            {
                return CopyRatings(cached);
            }

            AllocineRefreshOutcome outcome = await RefreshIfNeededAsync(request, cancellationToken).ConfigureAwait(false);
            return outcome.Ratings;
        }

        /// <summary>
        /// Determines whether a scheduled refresh is due without making a network call.
        /// </summary>
        /// <param name="request">The exact media identity.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see langword="true"/> when a retry is due.</returns>
        public async Task<bool> NeedsRefreshAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            request = await BindKnownAllocineIdAsync(request, cancellationToken).ConfigureAwait(false);
            AllocineCacheEntry? cached = await TryReadAsync(request, cancellationToken).ConfigureAwait(false);
            return !IsFresh(cached, request) && IsRetryDue(cached, request);
        }

        internal async Task<AllocineRefreshOutcome> RefreshIfNeededAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            request = await BindKnownAllocineIdAsync(request, cancellationToken).ConfigureAwait(false);
            string key = AllocineRatingStore.CacheKey(request);
            SemaphoreSlim gate = _inFlight.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                AllocineCacheEntry? cached = await TryReadAsync(request, cancellationToken).ConfigureAwait(false);
                if ((IsFresh(cached, request) && AllocineEditorialFlags.HasKeys(cached?.Ratings))
                    || !IsRetryDue(cached, request))
                {
                    if (!await ShouldRetryAfterResolvedIdentityAsync(cached, request, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        return new AllocineRefreshOutcome(AllocineRefreshResult.Skipped, CopyRatings(cached));
                    }
                }

                Dictionary<string, string>? fetched;
                string? resolvedAllocineId = request.AllocineId;
                try
                {
                    (fetched, resolvedAllocineId) = await FetchRatingsAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Allocine] Remote rating refresh failed for Jellyfin item {ItemId}", request.ItemId);
                    await TryRecordFailureAsync(
                        request with { AllocineId = resolvedAllocineId ?? request.AllocineId },
                        cancellationToken).ConfigureAwait(false);
                    return new AllocineRefreshOutcome(AllocineRefreshResult.Failed, CopyRatings(cached));
                }

                if (fetched is not { Count: > 0 })
                {
                    await TryRecordFailureAsync(
                        request with { AllocineId = resolvedAllocineId ?? request.AllocineId },
                        cancellationToken).ConfigureAwait(false);
                    return new AllocineRefreshOutcome(AllocineRefreshResult.Failed, CopyRatings(cached));
                }

                try
                {
                    AllocineRatingsRequest persisted = request with
                    {
                        AllocineId = resolvedAllocineId ?? request.AllocineId,
                    };
                    await _store.WriteAsync(persisted, fetched, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                    return new AllocineRefreshOutcome(AllocineRefreshResult.Updated, fetched);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Allocine] Failed to persist ratings for Jellyfin item {ItemId}", request.ItemId);
                    return new AllocineRefreshOutcome(AllocineRefreshResult.Failed, fetched);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Tells, without any network call, whether resolving this media may need Wikidata: no
        /// native AlloCiné ID, a stable external ID, and no fresh mapping that settles it.
        /// </summary>
        /// <param name="request">The exact media identity.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see langword="true"/> when a bulk identity prefetch is worthwhile.</returns>
        internal async Task<bool> MayResolveIdentityRemotelyAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (AllocineProviderNames.IsValidId(request.AllocineId)
                || (string.IsNullOrWhiteSpace(request.ImdbId) && string.IsNullOrWhiteSpace(request.TmdbId)))
            {
                return false;
            }

            AllocineMappingEntry? mapping = await TryReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
            return !IsFreshMapping(mapping, request) || mapping!.Source == AllocineResolutionSource.Unknown;
        }

        /// <summary>
        /// Predicts, without any network call, which AlloCiné ID a refresh will fetch ratings for.
        /// A wrong or missing guess only costs a prefetch slot: refreshes still resolve the ID themselves.
        /// </summary>
        /// <param name="request">The exact media identity.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The expected AlloCiné ID, or <see langword="null"/>.</returns>
        internal async Task<string?> PeekRatingsAllocineIdAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            request = await BindKnownAllocineIdAsync(request, cancellationToken).ConfigureAwait(false);
            if (AllocineProviderNames.IsValidId(request.AllocineId))
            {
                return request.AllocineId;
            }

            AllocineResolvedIdentity? prefetched = BatchProvider?.TryResolvePrefetchedIdentity(request);
            return prefetched is { Source: AllocineResolutionSource.ExactIdentifiers }
                && AllocineProviderNames.IsValidId(prefetched.AllocineId)
                ? prefetched.AllocineId
                : null;
        }

        internal static TimeSpan FreshnessFor(AllocineRatingsRequest request, DateTimeOffset now)
        {
            int ageInYears = now.Year - request.Year;
            if (ageInYears <= 0)
            {
                return TimeSpan.FromDays(1);
            }

            if (ageInYears == 1)
            {
                return TimeSpan.FromDays(3);
            }

            if (request.MediaType.Equals("Series", StringComparison.OrdinalIgnoreCase))
            {
                return TimeSpan.FromDays(14);
            }

            return ageInYears <= 4 ? TimeSpan.FromDays(30) : TimeSpan.FromDays(90);
        }

        private async Task<AllocineRatingsRequest> BindKnownAllocineIdAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (AllocineProviderNames.IsValidId(request.AllocineId))
            {
                return request;
            }

            AllocineMappingEntry? mapping = await TryReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
            if (IsFreshMapping(mapping, request) && AllocineProviderNames.IsValidId(mapping!.AllocineId))
            {
                return request with { AllocineId = mapping.AllocineId };
            }

            return request;
        }

        private static Dictionary<string, string>? CopyRatings(AllocineCacheEntry? entry)
        {
            return entry is { Found: true, Ratings: not null }
                ? new Dictionary<string, string>(entry.Ratings, StringComparer.Ordinal)
                : null;
        }

        private static bool IdentityMatches(AllocineCacheEntry? entry, AllocineRatingsRequest request)
        {
            if (entry == null)
            {
                return false;
            }

            if (AllocineProviderNames.IsValidId(request.AllocineId))
            {
                return string.Equals(entry.AllocineId, request.AllocineId, StringComparison.Ordinal);
            }

            return string.Equals(entry.IdentityKey, AllocineRatingStore.IdentityKey(request), StringComparison.Ordinal)
                && !AllocineProviderNames.IsValidId(entry.AllocineId);
        }

        private static bool HasValidRatings(AllocineCacheEntry? entry, AllocineRatingsRequest request)
        {
            return IdentityMatches(entry, request)
                && entry is { Found: true, Ratings.Count: > 0 };
        }

        private bool IsFresh(AllocineCacheEntry? entry, AllocineRatingsRequest request)
        {
            if (!HasValidRatings(entry, request))
            {
                return false;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            TimeSpan age = now - entry!.FetchedAt;
            return age >= TimeSpan.Zero && age <= FreshnessFor(request, now);
        }

        private bool IsRetryDue(AllocineCacheEntry? entry, AllocineRatingsRequest request)
        {
            if (!IdentityMatches(entry, request)
                || entry!.ConsecutiveFailures <= 0
                || entry.LastAttemptAt == null
                || HasNewlyResolvedAllocineId(entry, request))
            {
                return true;
            }

            TimeSpan backoff = entry.ConsecutiveFailures switch
            {
                1 => TimeSpan.FromHours(6),
                2 => TimeSpan.FromDays(1),
                3 => TimeSpan.FromDays(3),
                4 => TimeSpan.FromDays(7),
                _ => TimeSpan.FromDays(14),
            };
            TimeSpan elapsed = _timeProvider.GetUtcNow() - entry.LastAttemptAt.Value;
            return elapsed >= backoff;
        }

        private static bool HasNewlyResolvedAllocineId(AllocineCacheEntry entry, AllocineRatingsRequest request)
        {
            return AllocineProviderNames.IsValidId(request.AllocineId)
                && !string.Equals(entry.AllocineId, request.AllocineId, StringComparison.Ordinal);
        }

        private async Task<bool> ShouldRetryAfterResolvedIdentityAsync(
            AllocineCacheEntry? cached,
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (cached is not { Found: false } || AllocineProviderNames.IsValidId(cached.AllocineId))
            {
                return false;
            }

            AllocineMappingEntry? mapping = await TryReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
            return IsFreshMapping(mapping, request);
        }

        internal async Task<string?> GetExactAllocineIdAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.ImdbId) && string.IsNullOrWhiteSpace(request.TmdbId))
            {
                return null;
            }

            string key = AllocineRatingStore.CacheKey(request);
            SemaphoreSlim gate = _inFlight.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                AllocineMappingEntry? mapping = await TryReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
                if (IsFreshExactMapping(mapping, request)
                    || IsFreshTitleYearMapping(mapping, request))
                {
                    return mapping!.AllocineId;
                }

                if (mapping != null
                    && IsFreshMapping(mapping, request)
                    && mapping.Source != AllocineResolutionSource.Unknown)
                {
                    return null;
                }

                if (_provider is not IAllocineMappingProvider mappingProvider)
                {
                    return null;
                }

                AllocineResolvedIdentity resolved = await mappingProvider
                    .ResolveIdentityAsync(request, allowTitleYearFallback: false, cancellationToken)
                    .ConfigureAwait(false);
                if (resolved.IsTransient)
                {
                    return mapping is { Source: AllocineResolutionSource.ExactIdentifiers }
                        && AllocineProviderNames.IsValidId(mapping.AllocineId)
                        ? mapping.AllocineId
                        : null;
                }

                if (resolved.Source == AllocineResolutionSource.ExactIdentifiers
                    && AllocineProviderNames.IsValidId(resolved.AllocineId))
                {
                    await TryWriteIdentityMappingAsync(
                        request,
                        resolved.AllocineId!,
                        AllocineResolutionSource.ExactIdentifiers,
                        cancellationToken).ConfigureAwait(false);
                    return resolved.AllocineId;
                }

                if (mapping is { Source: AllocineResolutionSource.ExactIdentifiers }
                    && AllocineProviderNames.IsValidId(mapping.AllocineId))
                {
                    await TryPreserveExactMappingAsync(request, mapping, cancellationToken).ConfigureAwait(false);
                    return mapping.AllocineId;
                }

                bool hasBothStableIds = !string.IsNullOrWhiteSpace(request.ImdbId)
                    && !string.IsNullOrWhiteSpace(request.TmdbId);
                if (!resolved.IsConflict && hasBothStableIds)
                {
                    AllocineResolvedIdentity titleYear = await mappingProvider
                        .ResolveIdentityAsync(request, allowTitleYearFallback: true, cancellationToken)
                        .ConfigureAwait(false);
                    if (titleYear.IsTransient)
                    {
                        return null;
                    }

                    if (AllocineProviderNames.IsValidId(titleYear.AllocineId)
                        && (titleYear.Source == AllocineResolutionSource.TitleYear
                            || titleYear.Source == AllocineResolutionSource.ExactIdentifiers))
                    {
                        await TryWriteIdentityMappingAsync(
                            request,
                            titleYear.AllocineId!,
                            titleYear.Source,
                            cancellationToken).ConfigureAwait(false);
                        return titleYear.AllocineId;
                    }
                }

                await TryRememberExactMissAsync(request, mapping, cancellationToken).ConfigureAwait(false);
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        internal async Task<bool> TryWriteNativeIdAsync(
            BaseItem item,
            AllocineRatingsRequest request,
            string exactId,
            CancellationToken cancellationToken,
            bool recordProvenance = true)
        {
            string? current = item.GetProviderId(AllocineProviderNames.Key);
            if (AllocineProviderNames.IsValidId(current))
            {
                return false;
            }

            if (!item.TrySetProviderId(AllocineProviderNames.Key, exactId))
            {
                return false;
            }

            if (recordProvenance)
            {
                await RecordNativeWriteAsync(request, exactId, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }

        internal Task RecordNativeWriteAsync(
            AllocineRatingsRequest request,
            string allocineId,
            CancellationToken cancellationToken)
        {
            return _store.RecordNativeWriteAsync(
                request.ItemId,
                allocineId,
                AllocineRatingStore.IdentityKey(request),
                _timeProvider.GetUtcNow(),
                cancellationToken);
        }

        private async Task TryPreserveExactMappingAsync(
            AllocineRatingsRequest request,
            AllocineMappingEntry mapping,
            CancellationToken cancellationToken)
        {
            await TryWriteIdentityMappingAsync(
                request,
                mapping.AllocineId,
                AllocineResolutionSource.ExactIdentifiers,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task TryWriteIdentityMappingAsync(
            AllocineRatingsRequest request,
            string allocineId,
            AllocineResolutionSource source,
            CancellationToken cancellationToken)
        {
            try
            {
                await _store.WriteMappingAsync(
                    request,
                    allocineId,
                    _timeProvider.GetUtcNow(),
                    source,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Failed to persist identity mapping for item {ItemId}", request.ItemId);
            }
        }

        private async Task TryRememberExactMissAsync(
            AllocineRatingsRequest request,
            AllocineMappingEntry? mapping,
            CancellationToken cancellationToken)
        {
            if (mapping == null
                || mapping.Source == AllocineResolutionSource.ExactIdentifiers
                || !AllocineProviderNames.IsValidId(mapping.AllocineId))
            {
                return;
            }

            try
            {
                await _store.WriteMappingAsync(
                    request,
                    mapping.AllocineId,
                    _timeProvider.GetUtcNow(),
                    AllocineResolutionSource.ExactMiss,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Failed to persist exact-miss mapping for item {ItemId}", request.ItemId);
            }
        }

        private async Task<(Dictionary<string, string>? Ratings, string? AllocineId)> FetchRatingsAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (_provider is not IAllocineMappingProvider mappingProvider)
            {
                Dictionary<string, string>? ratings = await _provider
                    .GetRatingsAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                return (ratings, request.AllocineId);
            }

            string? allocineId = null;
            AllocineResolutionSource source = AllocineResolutionSource.None;
            AllocineMappingEntry? mapping = null;
            if (AllocineProviderNames.IsValidId(request.AllocineId))
            {
                allocineId = request.AllocineId;
                source = AllocineResolutionSource.ExactIdentifiers;
            }
            else
            {
                mapping = await TryReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
                if (IsFreshMapping(mapping, request))
                {
                    allocineId = mapping!.AllocineId;
                    source = mapping.Source;
                }
            }

            if (allocineId == null)
            {
                bool preserveExact = mapping is { Source: AllocineResolutionSource.ExactIdentifiers }
                    && AllocineProviderNames.IsValidId(mapping.AllocineId);
                AllocineResolvedIdentity resolved = await ResolveRatingsIdentityAsync(
                    mappingProvider,
                    request,
                    allowTitleYearFallback: !preserveExact,
                    cancellationToken).ConfigureAwait(false);
                if (resolved.IsTransient)
                {
                    return (null, null);
                }

                if (preserveExact
                    && (resolved.Source != AllocineResolutionSource.ExactIdentifiers
                        || !AllocineProviderNames.IsValidId(resolved.AllocineId)))
                {
                    await TryPreserveExactMappingAsync(request, mapping!, cancellationToken).ConfigureAwait(false);
                    allocineId = mapping!.AllocineId;
                    source = AllocineResolutionSource.ExactIdentifiers;
                }
                else if (resolved.IsConflict || !AllocineProviderNames.IsValidId(resolved.AllocineId))
                {
                    return (null, null);
                }
                else
                {
                    allocineId = resolved.AllocineId;
                    source = resolved.Source;
                    try
                    {
                        await _store.WriteMappingAsync(
                            request,
                            allocineId!,
                            _timeProvider.GetUtcNow(),
                            source,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Allocine] Failed to persist identity mapping for item {ItemId}", request.ItemId);
                    }
                }
            }

            Dictionary<string, string>? fetched = await mappingProvider
                .GetRatingsByAllocineIdAsync(allocineId!, request.MediaType, cancellationToken)
                .ConfigureAwait(false);
            return (fetched, allocineId);
        }

        private static async Task<AllocineResolvedIdentity> ResolveRatingsIdentityAsync(
            IAllocineMappingProvider mappingProvider,
            AllocineRatingsRequest request,
            bool allowTitleYearFallback,
            CancellationToken cancellationToken)
        {
            bool hasStableIds = !string.IsNullOrWhiteSpace(request.ImdbId) || !string.IsNullOrWhiteSpace(request.TmdbId);
            if (hasStableIds)
            {
                AllocineResolvedIdentity exact = await mappingProvider
                    .ResolveIdentityAsync(request, allowTitleYearFallback: false, cancellationToken)
                    .ConfigureAwait(false);
                if (exact.IsTransient || exact.IsConflict || AllocineProviderNames.IsValidId(exact.AllocineId) || !allowTitleYearFallback)
                {
                    return exact;
                }
            }

            return await mappingProvider
                .ResolveIdentityAsync(request, allowTitleYearFallback: true, cancellationToken)
                .ConfigureAwait(false);
        }

        private bool IsFreshExactMapping(AllocineMappingEntry? mapping, AllocineRatingsRequest request)
        {
            return IsFreshMapping(mapping, request)
                && mapping!.Source == AllocineResolutionSource.ExactIdentifiers;
        }

        private bool IsFreshTitleYearMapping(AllocineMappingEntry? mapping, AllocineRatingsRequest request)
        {
            return IsFreshMapping(mapping, request)
                && mapping!.Source == AllocineResolutionSource.TitleYear;
        }

        private bool IsFreshMapping(AllocineMappingEntry? mapping, AllocineRatingsRequest request)
        {
            if (mapping == null
                || !string.Equals(mapping.IdentityKey, AllocineRatingStore.IdentityKey(request), StringComparison.Ordinal)
                || !AllocineProviderNames.IsValidId(mapping.AllocineId))
            {
                return false;
            }

            TimeSpan lifetime = mapping.Source == AllocineResolutionSource.TitleYear
                ? TimeSpan.FromDays(30)
                : TimeSpan.FromDays(180);
            TimeSpan age = _timeProvider.GetUtcNow() - mapping.ResolvedAt;
            return age >= TimeSpan.Zero && age <= lifetime;
        }

        private async Task<AllocineMappingEntry?> TryReadMappingAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                return await _store.ReadMappingAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Failed to read the private identity mapping cache for item {ItemId}", request.ItemId);
                return null;
            }
        }

        private async Task<AllocineCacheEntry?> TryReadAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                return await _store.ReadAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Allocine] Failed to read the private rating cache for item {ItemId}", request.ItemId);
                return null;
            }
        }

        private async Task TryRecordFailureAsync(
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                await _store.RecordFailureAsync(request, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Allocine] Failed to persist refresh backoff for Jellyfin item {ItemId}", request.ItemId);
            }
        }
    }
}
