using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Services;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
///   Covers the ordering of the releases in a manifest, each compared by the
///   list it sits in.
/// </summary>
public class ReleaseManifestReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Join(Path.GetTempPath(), $"shoko-manifest-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
        => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ADevZeroEntrySortsBelowItsReleaseAndLaterPrereleases()
    {
        await File.WriteAllTextAsync(Path.Join(_root, "manifest.json"), """
            {
                "Stable": [{ "version": "2.6.0" }, { "version": "2.6.1" }],
                "Dev": [{ "version": "2.6.1-dev.0" }, { "version": "2.6.1-dev.1" }]
            }
            """, TestContext.Current.CancellationToken);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(applicationPaths => applicationPaths.DataPath).Returns(_root);
        var reader = new ReleaseManifestReader(NullLogger<ReleaseManifestReader>.Instance, Mock.Of<IHttpClientFactory>(), paths.Object);

        var releases = await reader.FetchManifestAsync("http://manifest.test/", "manifest.json", false, TestContext.Current.CancellationToken);

        Assert.Equal(["2.6.1", "2.6.1-dev.1", "2.6.1-dev.0", "2.6.0"], releases.Select(release => release.Entry.Version));
    }
}
