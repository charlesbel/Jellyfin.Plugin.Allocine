using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Warms and refreshes the private AlloCiné rating database.
    /// </summary>
    public sealed class AllocineRefreshTask : IScheduledTask
    {
        /// <summary>
        /// Items handled per chunk: identities and ratings of a chunk are prefetched in bulk.
        /// </summary>
        internal const int RefreshBatchSize = 50;

        private readonly TimeSpan _requestPacing;
        private readonly ILibraryManager _libraryManager;
        private readonly AllocineRatingCacheService _cacheService;
        private readonly ILogger<AllocineRefreshTask> _logger;
        private readonly PluginConfiguration? _configuration;

        /// <summary>
        /// Initializes a new instance of the <see cref="AllocineRefreshTask"/> class.
        /// </summary>
        /// <param name="libraryManager">Jellyfin's supported library abstraction.</param>
        /// <param name="cacheService">The cache-first rating service.</param>
        /// <param name="logger">The logger.</param>
        public AllocineRefreshTask(
            ILibraryManager libraryManager,
            AllocineRatingCacheService cacheService,
            ILogger<AllocineRefreshTask> logger)
            : this(libraryManager, cacheService, logger, TimeSpan.FromSeconds(1))
        {
        }

        internal AllocineRefreshTask(
            ILibraryManager libraryManager,
            AllocineRatingCacheService cacheService,
            ILogger<AllocineRefreshTask> logger,
            TimeSpan requestPacing,
            PluginConfiguration? configuration = null)
        {
            _libraryManager = libraryManager;
            _cacheService = cacheService;
            _logger = logger;
            _requestPacing = requestPacing;
            _configuration = configuration;
        }

        /// <inheritdoc />
        public string Name => "Actualiser les notes AlloCiné";

        /// <inheritdoc />
        public string Key => "AllocineRatingsRefresh";

        /// <inheritdoc />
        public string Description =>
            "Récupère les notes AlloCiné des films et séries dans la base privée du plugin, et aligne l'identifiant natif Jellyfin lorsqu'une correspondance exacte est prouvée.";

        /// <inheritdoc />
        public string Category => "Allociné Ratings";

        private PluginConfiguration Configuration =>
            _configuration ?? Plugin.Instance?.Configuration ?? new PluginConfiguration();

        /// <inheritdoc />
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => DefaultTriggers();

        internal static IEnumerable<TaskTriggerInfo> DefaultTriggers()
        {
            yield return new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.DailyTrigger,
                TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
            };
        }

        /// <inheritdoc />
        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            List<BaseItem> items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
                IsVirtualItem = false,
                Recursive = true,
            }).ToList();

            IAllocineBatchProvider? batchProvider = _cacheService.BatchProvider;
            var counters = new RefreshCounters();
            foreach (BaseItem[] chunk in items.Chunk(RefreshBatchSize))
            {
                var requests = new List<(BaseItem Item, AllocineRatingsRequest Request)>(chunk.Length);
                foreach (BaseItem item in chunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryCreateScheduledRequest(item, out AllocineRatingsRequest request)
                        && !AllocineLibraryExclusion.IsExcluded(_libraryManager, Configuration, item))
                    {
                        requests.Add((item, request));
                    }
                    else
                    {
                        counters.Skipped++;
                        ReportProgress(progress, ++counters.Completed, items.Count);
                    }
                }

                if (batchProvider != null)
                {
                    await PrefetchIdentitiesAsync(batchProvider, requests, cancellationToken).ConfigureAwait(false);
                }

                List<DueRefresh> due = await SyncChunkAsync(requests, counters, progress, items.Count, cancellationToken).ConfigureAwait(false);
                if (batchProvider != null && due.Count > 0)
                {
                    await PrefetchRatingsAsync(batchProvider, due, cancellationToken).ConfigureAwait(false);
                }

                foreach (DueRefresh refresh in due)
                {
                    await RefreshDueItemAsync(refresh, batchProvider, counters, cancellationToken).ConfigureAwait(false);
                    ReportProgress(progress, ++counters.Completed, items.Count);
                }
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "[Allocine] Scheduled refresh complete: {Refreshed} refreshed, {Failed} failed/backed off, {Skipped} skipped, {Total} examined.",
                    counters.Refreshed,
                    counters.Failed,
                    counters.Skipped,
                    items.Count);
            }

            progress.Report(100);
        }

        private async Task<List<DueRefresh>> SyncChunkAsync(
            List<(BaseItem Item, AllocineRatingsRequest Request)> requests,
            RefreshCounters counters,
            IProgress<double> progress,
            int total,
            CancellationToken cancellationToken)
        {
            var due = new List<DueRefresh>();
            foreach ((BaseItem item, AllocineRatingsRequest original) in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AllocineRatingsRequest request = original;
                try
                {
                    bool nativeChanged = await TrySyncNativeIdAsync(item, request, cancellationToken).ConfigureAwait(false);
                    if (nativeChanged)
                    {
                        string? current = item.GetProviderId(AllocineProviderNames.Key);
                        if (AllocineProviderNames.IsValidId(current))
                        {
                            request = request with { AllocineId = current };
                        }
                    }

                    if (await _cacheService.NeedsRefreshAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        // Counted and reported once its refresh has run.
                        due.Add(new DueRefresh(item, request, nativeChanged));
                        continue;
                    }

                    if (nativeChanged)
                    {
                        counters.Refreshed++;
                    }
                    else
                    {
                        counters.Skipped++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    counters.Failed++;
                    LogItemFailure(ex, item);
                }

                ReportProgress(progress, ++counters.Completed, total);
            }

            return due;
        }

        private async Task RefreshDueItemAsync(
            DueRefresh refresh,
            IAllocineBatchProvider? batchProvider,
            RefreshCounters counters,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                long remoteRequestsBefore = batchProvider?.RemoteRequestCount ?? 0;
                AllocineRefreshOutcome outcome = await _cacheService
                    .RefreshIfNeededAsync(refresh.Request, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome.Result == AllocineRefreshResult.Updated)
                {
                    counters.Refreshed++;
                }
                else if (outcome.Result == AllocineRefreshResult.Failed)
                {
                    counters.Failed++;
                }
                else if (!refresh.NativeChanged)
                {
                    counters.Skipped++;
                }
                else
                {
                    counters.Refreshed++;
                }

                // Answers served from a bulk prefetch made no request, so they need no pacing.
                if (batchProvider == null || batchProvider.RemoteRequestCount != remoteRequestsBefore)
                {
                    await Task.Delay(_requestPacing, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                counters.Failed++;
                LogItemFailure(ex, refresh.Item);
            }
        }

        private async Task PrefetchIdentitiesAsync(
            IAllocineBatchProvider batchProvider,
            List<(BaseItem Item, AllocineRatingsRequest Request)> requests,
            CancellationToken cancellationToken)
        {
            try
            {
                var candidates = new List<AllocineRatingsRequest>();
                foreach ((BaseItem _, AllocineRatingsRequest request) in requests)
                {
                    if (await _cacheService.MayResolveIdentityRemotelyAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        candidates.Add(request);
                    }
                }

                if (candidates.Count > 0)
                {
                    await batchProvider.PrefetchIdentitiesAsync(candidates, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Bulk identity prefetch failed; items will be resolved one by one.");
            }
        }

        private async Task PrefetchRatingsAsync(
            IAllocineBatchProvider batchProvider,
            List<DueRefresh> due,
            CancellationToken cancellationToken)
        {
            try
            {
                var known = new List<AllocineRatingsRequest>(due.Count);
                foreach (DueRefresh refresh in due)
                {
                    string? allocineId = await _cacheService
                        .PeekRatingsAllocineIdAsync(refresh.Request, cancellationToken)
                        .ConfigureAwait(false);
                    if (allocineId != null)
                    {
                        known.Add(refresh.Request with { AllocineId = allocineId });
                    }
                }

                if (known.Count > 0)
                {
                    await batchProvider.PrefetchRatingsAsync(known, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Allocine] Bulk ratings prefetch failed; items will be refreshed one by one.");
            }
        }

        private void LogItemFailure(Exception ex, BaseItem item)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "[Allocine] Scheduled refresh failed for item {ItemId}; continuing.", item.Id);
            }
        }

        internal static bool TryCreateRequest(BaseItem item, out AllocineRatingsRequest request)
        {
            string? mediaType = item switch
            {
                Movie => BaseItemKind.Movie.ToString(),
                Series => BaseItemKind.Series.ToString(),
                _ => null,
            };
            if (mediaType == null
                || string.IsNullOrWhiteSpace(item.Name)
                || item.ProductionYear is not int year)
            {
                request = null!;
                return false;
            }

            request = new AllocineRatingsRequest(
                item.Id.ToString("N"),
                mediaType,
                item.Name,
                item.OriginalTitle,
                year,
                item.GetProviderId(MetadataProvider.Imdb),
                item.GetProviderId(MetadataProvider.Tmdb),
                item.GetProviderId(AllocineProviderNames.Key));
            return true;
        }

        internal static bool TryCreateScheduledRequest(BaseItem item, out AllocineRatingsRequest request)
        {
            if (!TryCreateRequest(item, out request))
            {
                return false;
            }

            return !string.IsNullOrWhiteSpace(request.ImdbId)
                || !string.IsNullOrWhiteSpace(request.TmdbId);
        }

        private async Task<bool> TrySyncNativeIdAsync(
            BaseItem item,
            AllocineRatingsRequest request,
            CancellationToken cancellationToken)
        {
            if (item.IsLocked || !Configuration.WriteNativeAllocineIds)
            {
                return false;
            }

            if (AllocineProviderNames.IsValidId(item.GetProviderId(AllocineProviderNames.Key)))
            {
                return false;
            }

            string? exactId = await _cacheService
                .GetExactAllocineIdAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (exactId == null)
            {
                return false;
            }

            string? previous = item.GetProviderId(AllocineProviderNames.Key);
            if (!await _cacheService
                    .TryWriteNativeIdAsync(item, request, exactId, cancellationToken, recordProvenance: false)
                    .ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                await _libraryManager
                    .UpdateItemAsync(item, item, ItemUpdateType.MetadataImport, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                RestoreNativeId(item, previous);
                throw;
            }

            await _cacheService.RecordNativeWriteAsync(request, exactId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        private static void RestoreNativeId(BaseItem item, string? previous)
        {
            if (string.IsNullOrWhiteSpace(previous))
            {
                item.ProviderIds.Remove(AllocineProviderNames.Key);
                return;
            }

            item.TrySetProviderId(AllocineProviderNames.Key, previous);
        }

        private static void ReportProgress(IProgress<double> progress, int completed, int total)
        {
            progress.Report(total == 0 ? 100 : (double)completed / total * 100);
        }

        private sealed record DueRefresh(BaseItem Item, AllocineRatingsRequest Request, bool NativeChanged);

        private sealed class RefreshCounters
        {
            public int Completed { get; set; }

            public int Refreshed { get; set; }

            public int Failed { get; set; }

            public int Skipped { get; set; }
        }
    }
}
