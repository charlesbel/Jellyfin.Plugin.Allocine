using System.Runtime.CompilerServices;

namespace Jellyfin.Plugin.Allocine.Tests;

public class PluginPackageTests
{
    /// <summary>
    /// Jellyfin removes the previous version of a plugin only when the installed package and the loaded plugin
    /// have the same name. With two names, both versions stay installed and the old settings page can be served.
    /// </summary>
    [Fact]
    public void PackageHasTheSameNameAsThePlugin()
    {
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        string build = File.ReadAllText(Path.Combine(RepositoryRoot(), "build.yaml"));

        Assert.Contains($"name: \"{plugin.Name}\"", build.ReplaceLineEndings("\n").Split('\n'));
    }

    private static string RepositoryRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));
}
