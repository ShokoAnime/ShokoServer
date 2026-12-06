using System;
using System.IO;
using Microsoft.Build.Framework;
using Moq;
using Shoko.BuildTools.Tasks;
using Xunit;

namespace Shoko.Tests.BuildTools;

/// <summary>
///   Covers how <c>Shoko.BuildTools.Targets</c> stamps a plugin's
///   documentation and issues URLs.
/// </summary>
public class TargetsPluginLinksTests : IDisposable
{
    private readonly string _projectDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"shoko-targets-links-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
        => Directory.Delete(_projectDir, recursive: true);

    private string OutputPath => Path.Combine(_projectDir, "ManifestInfo.cs");

    private string RunManifestTask(string? docsProperty)
    {
        File.WriteAllText(
            Path.Combine(_projectDir, "manifest.json"),
            """{ "id": "0f8a1c2e-1111-2222-3333-444455556666", "name": "Example", "docs_url": "https://manifest.test/docs", "issues_url": "https://manifest.test/issues" }""");
        var task = new ReadPluginManifest
        {
            BuildEngine = new Mock<IBuildEngine>().Object,
            ProjectDir = _projectDir,
            OutputPath = OutputPath,
            PluginDocsUrl = docsProperty,
        };
        Assert.True(task.Execute());
        return File.ReadAllText(OutputPath);
    }

    [Fact]
    public void StampsTheManifestLinks()
    {
        var output = RunManifestTask(null);

        Assert.Contains("[assembly: AssemblyMetadata(\"PackageDocsUrl\", \"https://manifest.test/docs\")]", output);
        Assert.Contains("[assembly: AssemblyMetadata(\"PackageIssuesUrl\", \"https://manifest.test/issues\")]", output);
    }

    [Fact]
    public void ThePropertyWinsOverTheManifest()
    {
        var output = RunManifestTask("https://project.test/docs");

        Assert.Contains("[assembly: AssemblyMetadata(\"PackageDocsUrl\", \"https://project.test/docs\")]", output);
        Assert.Contains("[assembly: AssemblyMetadata(\"PackageIssuesUrl\", \"https://manifest.test/issues\")]", output);
    }
}
