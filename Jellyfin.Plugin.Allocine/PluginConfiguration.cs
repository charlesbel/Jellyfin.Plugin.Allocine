using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Allocine
{
    /// <summary>
    /// Plugin configuration.
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
        /// </summary>
        public PluginConfiguration()
        {
            WriteNativeAllocineIds = true;
            ExcludedLibraryIds = [];
        }

        /// <summary>
        /// Gets or sets a value indicating whether the plugin may write
        /// <c>ProviderIds["Allocine"]</c> after an exact IMDb or TMDb match.
        /// </summary>
        public bool WriteNativeAllocineIds { get; set; }

        /// <summary>
        /// Gets or sets the identifiers of the libraries the plugin ignores: their titles are
        /// never sent to AlloCiné or Wikidata, and their items get no score, badge, or ID.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Serialized by Jellyfin as XML and JSON.")]
        public string[] ExcludedLibraryIds { get; set; }
    }
}
