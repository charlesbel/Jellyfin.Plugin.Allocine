using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Optional bulk capability of a rating provider: warms short-lived answers for many media with a
    /// handful of remote requests, so the per-item pipeline can consume them instead of calling out once
    /// per media. Prefetching is only an optimization: a missing or failed prefetch leaves the per-item
    /// path unchanged.
    /// </summary>
    public interface IAllocineBatchProvider
    {
        /// <summary>
        /// Gets the number of remote HTTP requests issued so far, used to pace only real network work.
        /// </summary>
        long RemoteRequestCount { get; }

        /// <summary>
        /// Resolves the IMDb and TMDb identifiers of many media against Wikidata in bulk.
        /// </summary>
        /// <param name="requests">The media identities.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the answers are cached; it never fails except on cancellation.</returns>
        Task PrefetchIdentitiesAsync(
            IReadOnlyCollection<AllocineRatingsRequest> requests,
            CancellationToken cancellationToken);

        /// <summary>
        /// Fetches the ratings of many AlloCiné identifiers in bulk.
        /// </summary>
        /// <param name="requests">Media identities whose <see cref="AllocineRatingsRequest.AllocineId"/> is set.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the answers are cached; it never fails except on cancellation.</returns>
        Task PrefetchRatingsAsync(
            IReadOnlyCollection<AllocineRatingsRequest> requests,
            CancellationToken cancellationToken);

        /// <summary>
        /// Resolves one media identity from prefetched answers only, without any network call.
        /// </summary>
        /// <param name="request">The media identity.</param>
        /// <returns>The exact-identifier resolution, or <see langword="null"/> when nothing was prefetched for it.</returns>
        AllocineResolvedIdentity? TryResolvePrefetchedIdentity(AllocineRatingsRequest request);
    }
}
