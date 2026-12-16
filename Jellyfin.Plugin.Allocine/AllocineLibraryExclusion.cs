using System;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Decides whether an item belongs to a library the administrator keeps away from AlloCiné.
    /// Every entry point that may reach a remote service asks here first.
    /// </summary>
    internal static class AllocineLibraryExclusion
    {
        /// <summary>
        /// Returns whether one of the item's libraries is excluded. An item that also sits in an
        /// allowed library stays excluded: its title must not leave the server.
        /// </summary>
        /// <param name="libraryManager">Jellyfin's supported library abstraction.</param>
        /// <param name="configuration">The plugin configuration.</param>
        /// <param name="item">The movie or series.</param>
        /// <returns><c>true</c> when the item must be ignored.</returns>
        internal static bool IsExcluded(ILibraryManager libraryManager, PluginConfiguration configuration, BaseItem item)
        {
            string[]? excluded = configuration.ExcludedLibraryIds;
            if (excluded == null || excluded.Length == 0)
            {
                return false;
            }

            return libraryManager
                .GetCollectionFolders(item)
                .Any(library => excluded.Any(id => Guid.TryParse(id, out Guid libraryId) && libraryId == library.Id));
        }
    }
}
