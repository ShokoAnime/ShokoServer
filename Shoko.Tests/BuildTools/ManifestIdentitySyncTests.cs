using System;
using Shoko.BuildTools;
using Xunit;

namespace Shoko.Tests.BuildTools;

/// <summary>
/// The project is the truth for a plugin's identity: what it states is written
/// into the manifest, and what it does not state is left alone.
/// </summary>
public class ManifestIdentitySyncTests
{
    private static Manifest Manifest()
        => new() { ID = Guid.NewGuid(), Name = "Old Name", Overview = "Old overview.", Namespace = "old-name", Tags = ["old"] };

    [Fact]
    public void StatedIdentity_ReplacesTheManifests()
    {
        var manifest = Manifest();

        BuildCommand.SyncIdentity(
            manifest,
            ("New Name", "PluginName"),
            "New Name",
            ("New overview.", "PluginOverview"),
            "New overview.",
            ("new-name", "PluginNamespace"),
            "new-name",
            ("new,tags", "PluginTags"),
            ["discovered", "new", "tags"]
        );

        Assert.Equal("New Name", manifest.Name);
        Assert.Equal("New overview.", manifest.Overview);
        Assert.Equal("new-name", manifest.Namespace);
        Assert.Equal(["discovered", "new", "tags"], manifest.Tags);
    }

    [Fact]
    public void StatedLinks_ReplaceTheManifestsAndUnstatedOnesAreLeftAlone()
    {
        var manifest = Manifest();
        manifest.DocsUrl = "https://old.test/docs";
        manifest.IssuesUrl = "https://old.test/issues";

        BuildCommand.SyncLinks(manifest, ("https://new.test/docs", "PluginDocsUrl"), "https://new.test/docs", null, "https://old.test/issues");

        Assert.Equal("https://new.test/docs", manifest.DocsUrl);
        Assert.Equal("https://old.test/issues", manifest.IssuesUrl);
    }

    [Fact]
    public void UnstatedIdentity_IsLeftAlone()
    {
        var manifest = Manifest();

        BuildCommand.SyncIdentity(manifest, null, "Old Name", null, "Old overview.", null, "old-name", null, ["old", "discovered"]);

        Assert.Equal("Old Name", manifest.Name);
        Assert.Equal("Old overview.", manifest.Overview);
        Assert.Equal("old-name", manifest.Namespace);
        Assert.Equal(["old"], manifest.Tags);
    }
}
