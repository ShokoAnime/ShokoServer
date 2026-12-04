using System;
using System.IO;
using System.Linq;
using Moq;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Plugin;
using Xunit;

namespace Shoko.Tests.Plugin;

/// <summary>
///   What the reader the start-up upgrade plans against counts as installed.
/// </summary>
public class InstalledPluginReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Join(Path.GetTempPath(), $"shoko-installed-plugin-reader-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
        => Directory.Delete(_root, recursive: true);

    // A plugin requiring the core must be plannable before the scan: without the
    // core among the installed plugins, its upgrade was refused as missing from
    // every repository.
    [Fact]
    public void TheCoreCountsAsInstalled_PinnedSoItIsNeverUpgraded()
    {
        var manager = TestPluginManager.Create(Mock.Of<IApplicationPaths>(paths => paths.PluginsPath == _root));

        var core = Assert.Single(((IInstalledPluginReader)manager).ReadInstalledPlugins(), plugin => plugin.ID == CorePlugin.StaticID);

        Assert.True(core.IsEnabled);
        Assert.True(core.IsPinned);
        Assert.True(core.IsBundled);
    }
}
