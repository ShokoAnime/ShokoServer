using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Locator;
using Microsoft.Build.Logging;

namespace Shoko.BuildTools;

internal static class BuildCommand
{
    public static async Task<int> RunAsync(
        string? manifestPath,
        int? pruneCount,
        string pruneMethod,
        string downloadUrl,
        string outputZip,
        string? channel,
        string? tagOverride,
        string? releaseNotes,
        PluginMetadataInput metadataInput,
        string[] forwardArgs)
    {
        var heldCollections = new List<ProjectCollection>();
        try
        {
            // Where the build was started from; the project's own folder is project.DirectoryPath.
            var workingDir = Directory.GetCurrentDirectory();
            var manifestFullPath = manifestPath is not null
                ? Path.GetFullPath(manifestPath, workingDir)
                : LookForManifestNearby(workingDir);

            // ── Discover the project to build ─────────────────────────
            var projectFile = ResolveProjectFile(workingDir, forwardArgs);
            if (projectFile is null)
            {
                Console.Error.WriteLine("No project file (.csproj) found.");
                return 1;
            }

            // ── Read manifest for metadata ────────────────────────────
            var manifest = manifestFullPath is not null && File.Exists(manifestFullPath)
                ? ManifestManager.Load(manifestFullPath)
                : null;

            // ── Gather git metadata ───────────────────────────────────
            var releaseDate = (await RunGitAsync("log -1 --format=%aI")).Trim();
            var sourceRevision = (await RunGitAsync("rev-parse HEAD")).Trim();
            var releaseTag = !string.IsNullOrWhiteSpace(tagOverride)
                ? tagOverride.Trim()
                : (await RunGitAsync("describe --exact-match --tags --match \"v[0-9]*.[0-9]*.[0-9]*\"")).Trim();

            // ── Register MSBuild ──────────────────────────────────────
            if (!MSBuildLocator.IsRegistered)
                MSBuildLocator.RegisterDefaults();

            // ── Load .csproj and modify in memory ─────────────────────
            var targets = new List<string> { "Build" };
            var restore = true;
            var properties = CollectForwardArgs(forwardArgs, targets, ref restore);

            var projectCollection = new ProjectCollection(properties);
            var project = new Project(projectFile, properties, null, projectCollection);

            // ── Release channel ───────────────────────────────────────
            var propertyChannel = project.GetPropertyValue("ReleaseChannel");
            var resolvedChannel = (ReleaseChannel?)null;

            if (!string.IsNullOrWhiteSpace(channel))
            {
                if (ParseChannel(channel) is not { } parsed)
                {
                    Console.Error.WriteLine($"Unknown --channel '{channel}'. Expected one of: {string.Join(", ", Enum.GetNames<ReleaseChannel>())}.");
                    return 1;
                }

                resolvedChannel = parsed;
            }
            else if (!string.IsNullOrWhiteSpace(propertyChannel))
            {
                if (ParseChannel(propertyChannel) is not { } parsed)
                {
                    Console.Error.WriteLine($"Unknown ReleaseChannel '{propertyChannel}'. Expected one of: {string.Join(", ", Enum.GetNames<ReleaseChannel>())}.");
                    return 1;
                }

                resolvedChannel = parsed;
            }

            if (resolvedChannel is not null)
            {
                // The assembly carries the channel the manifest gets, so the server reads it without the manifest.
                properties["ReleaseChannel"] = resolvedChannel.Value.ToString();
                Console.WriteLine($"Release channel: {resolvedChannel}");
            }

            // ── Plugin metadata ───────────────────────────────────────
            // A flag beats the matching MSBuild property, which beats the
            // manifest. The dependencies come from the flag, the property or
            // the project's PluginDependency items, never from the manifest.
            // A stated list replaces the others; never merged.
            var pluginId = manifest?.ID;
            if (Stated(metadataInput.ID, "--id", project, "PluginID") is { } statedId)
            {
                if (!Guid.TryParse(statedId.Value, out var parsedId))
                {
                    Console.Error.WriteLine($"{statedId.Source} '{statedId.Value}' is not a GUID.");
                    return 1;
                }

                // The manifest gets this build's release, so it has to be the
                // manifest of the plugin being built.
                if (manifest is not null && parsedId != manifest.ID)
                {
                    Console.Error.WriteLine(
                        $"{statedId.Source} '{parsedId:D}' does not match the id of {manifestFullPath}, '{manifest.ID:D}'.");
                    return 1;
                }

                pluginId = parsedId;
            }

            var statedName = Stated(metadataInput.Name, "--name", project, "PluginName");
            var pluginName = statedName?.Value.Trim() ?? manifest?.Name;
            var statedOverview = Stated(metadataInput.Overview, "--overview", project, "PluginOverview");
            var pluginOverview = statedOverview?.Value.Trim() ?? manifest?.Overview;
            var statedNamespace = Stated(metadataInput.Namespace, "--namespace", project, "PluginNamespace");
            var pluginNamespace = statedNamespace?.Value ?? (string.IsNullOrWhiteSpace(manifest?.Namespace) ? null : manifest.Namespace);
            if (pluginNamespace is not null && PluginNamespaceRules.Validate(pluginNamespace) is { } namespaceError)
            {
                Console.Error.WriteLine($"The plugin namespace '{pluginNamespace}' from {statedNamespace?.Source ?? manifestFullPath} is not valid: {namespaceError}.");
                return 1;
            }

            var statedDocsUrl = Stated(metadataInput.DocsUrl, "--docs-url", project, "PluginDocsUrl");
            var docsUrl = statedDocsUrl?.Value ?? (string.IsNullOrWhiteSpace(manifest?.DocsUrl) ? null : manifest.DocsUrl);
            var statedIssuesUrl = Stated(metadataInput.IssuesUrl, "--issues-url", project, "PluginIssuesUrl");
            var issuesUrl = statedIssuesUrl?.Value ?? (string.IsNullOrWhiteSpace(manifest?.IssuesUrl) ? null : manifest.IssuesUrl);

            var statedTags = Stated(metadataInput.Tags, "--tags", project, "PluginTags");
            var tags = statedTags is { } stated
                ? stated.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : manifest?.Tags?.ToList();

            List<PluginDependencyEntry> dependencies;
            string dependencySource;
            var dependencyItems = project.GetItems("PluginDependency");
            if (Stated(metadataInput.Dependencies, "--dependencies", project, "PluginDependencies") is { } statedDependencies)
            {
                if (dependencyItems.Count > 0)
                    Console.Error.WriteLine($"Warning: {statedDependencies.Source} replaces the project's PluginDependency items.");

                dependencySource = statedDependencies.Source;
                dependencies = PluginDependencyList.Parse(statedDependencies.Value, out var parseErrors);
                if (parseErrors.Count > 0)
                {
                    Console.Error.WriteLine($"Invalid {dependencySource}:");
                    foreach (var error in parseErrors)
                        Console.Error.WriteLine($"  {error}");
                    return 1;
                }
            }
            else if (dependencyItems.Count > 0)
            {
                dependencySource = $"PluginDependency items in {Path.GetFileName(projectFile)}";
                var items = dependencyItems.Select(item => (
                    item.EvaluatedInclude,
                    (string?)item.GetMetadataValue("Version"),
                    (string?)item.GetMetadataValue("Optional")
                ));
                dependencies = PluginDependencyList.ParseItems(items, out var parseErrors);
                if (parseErrors.Count > 0)
                {
                    Console.Error.WriteLine($"Invalid {dependencySource}:");
                    foreach (var error in parseErrors)
                        Console.Error.WriteLine($"  {error}");
                    return 1;
                }
            }
            else
            {
                dependencySource = "dependencies";
                dependencies = [];
            }

            if (manifest?.Extra?.ContainsKey("dependencies") is true)
                Console.Error.WriteLine($"Warning: {manifestFullPath} lists top-level dependencies, which a build does not read. State them in the project as PluginDependency items.");

            var dependencyErrors = PluginDependencyList.Validate(dependencies);
            if (dependencyErrors.Count > 0)
            {
                Console.Error.WriteLine($"Invalid {dependencySource}:");
                foreach (var error in dependencyErrors)
                    Console.Error.WriteLine($"  {error}");
                return 1;
            }

            // Determine which RIDs to build. If RuntimeIdentifiers is set
            // (semicolon-separated), build each one. Otherwise use the
            // single RuntimeIdentifier, or build portable and record "any".
            var ridListRaw = project.GetPropertyValue("RuntimeIdentifiers");
            var rids = !string.IsNullOrEmpty(ridListRaw)
                ? ridListRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : [];

            var portable = false;
            if (rids.Count == 0)
            {
                var single = project.GetPropertyValue("RuntimeIdentifier");
                if (string.IsNullOrEmpty(single))
                {
                    portable = true;
                    rids = ["any"];
                }
                else
                {
                    rids = [single];
                }
            }

            // ── Source probe: auto-detect tags ────────────────────────
            var existingTagSet = tags?.ToHashSet() ?? [];
            var autoTags = SourceProbe.DiscoverTags(project, existingTagSet);

            if (autoTags.Count > 0)
            {
                tags ??= [];
                foreach (var tag in autoTags)
                {
                    if (!tags.Contains(tag))
                        tags.Insert(0, tag);
                }

                Console.WriteLine($"Discovered tags: {string.Join(", ", autoTags)}");

                if (manifest is not null)
                {
                    manifest.Tags ??= [];
                    foreach (var tag in autoTags)
                    {
                        if (!manifest.Tags.Contains(tag))
                            manifest.Tags.Insert(0, tag);
                    }
                }
            }

            // ── Generate and write targets file (shared across RIDs) ──
            // Next to the project, wherever the build was started from.
            var objDir = Path.Combine(project.DirectoryPath, "obj", "Shoko.BuildTools");
            Directory.CreateDirectory(objDir);
            var targetsFile = Path.Combine(objDir, "Shoko.BuildTools.targets");
            await WriteTargetsFileAsync(targetsFile);

            var templateName = pluginName?.Replace(" ", "") ?? "plugin";

            var completed = new List<string>();
            // The releases this run recorded an archive in, by their manifest key, for the release hooks.
            var recordedReleases = new Dictionary<string, (string Version, List<string> Runtimes)>();
            var verbosity = ParseVerbosity(Environment.GetEnvironmentVariable("SHOKO_BUILD_VERBOSITY"))
                ?? LoggerVerbosity.Minimal;

            foreach (var rid in rids)
            {
                Console.WriteLine($"Building for {rid}...");

                var ridProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
                {
                    ["EnableDynamicLoading"] = "true",
                };

                // The namespace the flag, the project or the manifest gave, so
                // targets reading `PluginNamespace` during the build see it too.
                if (pluginNamespace is not null)
                    ridProperties["PluginNamespace"] = pluginNamespace;

                // "any" is not a RID; a portable build passes none at all.
                if (!portable)
                    ridProperties["RuntimeIdentifier"] = rid;

                // The assets file is per-RID, so a matrix restores per RID.
                if (restore && !RunRestore(projectFile, ridProperties, verbosity))
                {
                    Console.Error.WriteLine($"Restore failed for {rid}.");
                    continue;
                }

                // Fresh project instance per RID to pick up the correct properties
                var ridCollection = new ProjectCollection(ridProperties);
                var ridProject = new Project(projectFile, ridProperties, null, ridCollection);

                // Generate assembly info with this RID
                var assemblyInfoFile = Path.Combine(objDir, $"Shoko.Build.AssemblyInfo.{SanitizeRid(rid)}.cs");
                AssemblyInfoGenerator.WriteAssemblyInfo(
                    assemblyInfoFile,
                    rid,
                    releaseDate,
                    releaseTag,
                    sourceRevision,
                    dependencies,
                    tags,
                    pluginId,
                    pluginName,
                    pluginOverview,
                    pluginNamespace,
                    docsUrl,
                    issuesUrl);

                ridProject.SetProperty("ShokoBuildAssemblyInfoFile", assemblyInfoFile);
                ridProject.Xml.AddImport(targetsFile);

                var instance = ridProject.CreateProjectInstance();

                var buildParams = new BuildParameters
                {
                    Loggers = [new ConsoleLogger(verbosity)],
                };
                var requestData = new BuildRequestData(instance, [.. targets]);

                var result = BuildManager.DefaultBuildManager.Build(buildParams, requestData);

                // Kept until the end, so the manifest hooks can run on the built instance.
                heldCollections.Add(ridCollection);

                if (result.OverallResult != BuildResultCode.Success)
                {
                    Console.Error.WriteLine($"Build failed for {rid}.");
                    continue;
                }

                // ── Post-build: pack zip, checksum, update manifest ───
                var builtDll = FindBuiltDll(instance.Directory, instance);
                if (builtDll is null)
                {
                    Console.Error.WriteLine($"No plugin DLL found for {rid}.");
                    continue;
                }

                AssemblyMetadata metadata;
                try
                {
                    metadata = AssemblyInfoGenerator.ReadAssemblyMetadata(builtDll);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        $"Could not read metadata from the assembly built for {rid}: {ex.Message}");
                    continue;
                }

                var stampedRids = metadata.RuntimeIdentifiers
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var disagreeing = stampedRids
                    .Where(r => !string.Equals(r, rid, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (disagreeing.Count > 0)
                {
                    Console.Error.WriteLine(
                        $"Runtime identifier disagreement for {rid}: the built assembly is stamped " +
                        $"{string.Join(", ", stampedRids.Select(r => $"'{r}'"))}. Something in the build " +
                        $"set a RuntimeIdentifier other than the one being built. Not recording this archive.");
                    continue;
                }

                var versionStr = $"{metadata.Version.Major}.{metadata.Version.Minor}.{metadata.Version.Build}";
                if (metadata.Version.Revision > 0)
                    versionStr += $".{metadata.Version.Revision}";
                var abstractionStr = $"{metadata.AbstractionVersion.Major}.{metadata.AbstractionVersion.Minor}.{metadata.AbstractionVersion.Build}";

                // Resolve output path with template substitution
                var releaseTagOrVersion = !string.IsNullOrEmpty(releaseTag) ? releaseTag : $"v{versionStr}";
                var subst = new Dictionary<string, string>
                {
                    ["runtime"] = rid,
                    ["version"] = versionStr,
                    ["name"] = templateName,
                    ["abstraction"] = abstractionStr,
                    ["tag"] = releaseTagOrVersion,
                };
                var zipPath = Path.GetFullPath(Substitute(outputZip, subst), workingDir);

                // Pack the build output into a zip
                var binDir = Path.GetDirectoryName(builtDll)!;
                var publishDir = Path.Combine(binDir, "publish");
                var sourceDir = Directory.Exists(publishDir) ? publishDir : binDir;

                var zipDir = Path.GetDirectoryName(zipPath);
                if (!string.IsNullOrEmpty(zipDir))
                    Directory.CreateDirectory(zipDir);

                if (File.Exists(zipPath))
                    File.Delete(zipPath);

                var entryCount = PackDirectory(sourceDir, zipPath, Path.GetFileName(builtDll));

                // Compute SHA256 checksum
                string checksum;
                await using (var stream = File.OpenRead(zipPath))
                {
                    var hash = await SHA256.HashDataAsync(stream);
                    checksum = $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
                }

                var packedSize = new FileInfo(zipPath).Length;
                long unpackedSize;
                using (var packed = ZipFile.OpenRead(zipPath))
                    unpackedSize = packed.Entries.Sum(entry => entry.Length);
                Console.WriteLine($"Packed: {zipPath}");
                Console.WriteLine($"  {entryCount} entries, {packedSize:N0} bytes, {unpackedSize:N0} bytes unpacked");
                Console.WriteLine($"  Checksum: {checksum}");

                var archiveUrl = Substitute(downloadUrl, subst);

                // Update manifest with archive entry
                if (manifest is not null && manifestFullPath is not null)
                {
                    var assetHook = ManifestHooks.IsAttached(instance, ManifestHooks.BeforeAssetWrite);

                    // A runtime whose hook fails leaves the manifest as it was.
                    var updated = assetHook ? ManifestManager.Clone(manifest) : manifest;
                    var release = ManifestManager.UpdateOrAddRelease(
                        updated,
                        metadata.Version,
                        metadata.AbstractionVersion,
                        rid,
                        metadata.Dependencies,
                        metadata.IsMeta,
                        archiveUrl,
                        checksum,
                        resolvedChannel,
                        releaseTagOrVersion,
                        releaseNotes,
                        packedSize,
                        unpackedSize);
                    var releaseVersion = metadata.Version.Revision > 0
                        ? $"{metadata.Version.Major}.{metadata.Version.Minor}.{metadata.Version.Build}-dev.{metadata.Version.Revision}"
                        : release.Version;

                    if (assetHook)
                    {
                        var archive = release.Archives!.Single(a => a.Runtime == rid);
                        var pendingPath = Path.Combine(objDir, $"pending-asset.{SanitizeRid(rid)}.json");
                        ManifestHooks.WritePendingAsset(archive, pendingPath);
                        var assetProperties = new Dictionary<string, string>
                        {
                            ["ShokoManifestPath"] = manifestFullPath,
                            ["ShokoPendingAssetPath"] = pendingPath,
                            ["ShokoReleaseKey"] = release.Version,
                            ["ShokoReleaseVersion"] = releaseVersion,
                            ["ShokoReleaseChannel"] = release.Channel.ToString(),
                            ["ShokoReleaseRuntime"] = rid,
                            ["ShokoAssetName"] = Path.GetFileName(zipPath),
                            ["ShokoAssetPath"] = zipPath,
                            ["ShokoAssetUrl"] = archiveUrl,
                            ["ShokoAssetSize"] = packedSize.ToString(CultureInfo.InvariantCulture),
                            ["ShokoAssetUnpackedSize"] = unpackedSize.ToString(CultureInfo.InvariantCulture),
                            ["ShokoAssetChecksum"] = checksum,
                        };

                        if (!ManifestHooks.Run(instance, ManifestHooks.BeforeAssetWrite, assetProperties, verbosity))
                        {
                            Console.Error.WriteLine($"{ManifestHooks.BeforeAssetWrite} failed for {rid}. Not recording this archive.");
                            continue;
                        }

                        if (ManifestHooks.MergePendingAsset(archive, pendingPath) is { } mergeError)
                        {
                            Console.Error.WriteLine(
                                $"The pending archive {pendingPath} a {ManifestHooks.BeforeAssetWrite} hook left for {rid} " +
                                $"could not be read back: {mergeError}. Not recording this archive.");
                            continue;
                        }

                        File.Delete(pendingPath);
                        manifest = updated;
                    }

                    if (!recordedReleases.TryGetValue(release.Version, out var recorded))
                        recordedReleases[release.Version] = recorded = (releaseVersion, []);
                    recorded.Runtimes.Add(rid);
                }

                completed.Add(rid);
            }

            // ── Save manifest once after all RIDs ─────────────────────
            if (manifest is not null && manifestFullPath is not null && completed.Count > 0)
            {
                // The project is the truth for the plugin's identity: what it states replaces the manifest's.
                SyncIdentity(manifest, statedName, pluginName, statedOverview, pluginOverview, statedNamespace, pluginNamespace, statedTags, tags);
                SyncLinks(manifest, statedDocsUrl, docsUrl, statedIssuesUrl, issuesUrl);

                if (pruneCount.HasValue)
                {
                    var pruned = ManifestManager.PruneReleases(manifest, pruneCount.Value, pruneMethod);
                    if (pruned.Count > 0)
                    {
                        var scope = pruneMethod == "global" ? "in total" : "per channel";
                        Console.WriteLine($"Pruned {pruned.Count} releases, keeping {pruneCount.Value} {scope}:");
                        foreach (var release in pruned)
                            Console.WriteLine($"  {release.Version} ({release.Channel})");
                    }
                }

                // The release hooks run on the project as evaluated for the whole
                // build, without a runtime, since a release spans them all.
                ProjectInstance? releaseInstance = null;
                var releaseHooks = new List<(ManifestRelease Release, Dictionary<string, string> Properties)>();
                var beforeReleaseHook = false;
                var afterReleaseHook = false;
                if (recordedReleases.Count > 0)
                {
                    var releaseProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
                    {
                        ["EnableDynamicLoading"] = "true",
                    };
                    if (pluginNamespace is not null)
                        releaseProperties["PluginNamespace"] = pluginNamespace;

                    var releaseCollection = new ProjectCollection(releaseProperties);
                    heldCollections.Add(releaseCollection);
                    var releaseProject = new Project(projectFile, releaseProperties, null, releaseCollection);
                    releaseProject.Xml.AddImport(targetsFile);
                    releaseInstance = releaseProject.CreateProjectInstance();
                    beforeReleaseHook = ManifestHooks.IsAttached(releaseInstance, ManifestHooks.BeforeReleaseWrite);
                    afterReleaseHook = ManifestHooks.IsAttached(releaseInstance, ManifestHooks.AfterReleaseWrite);
                }

                if (beforeReleaseHook || afterReleaseHook)
                {
                    foreach (var (key, (version, runtimes)) in recordedReleases)
                    {
                        // Pruned away; nothing of it gets written.
                        if (manifest.Releases?.FirstOrDefault(r => r.Version == key) is not { } release)
                            continue;

                        releaseHooks.Add((release, new Dictionary<string, string>
                        {
                            ["ShokoManifestPath"] = manifestFullPath,
                            ["ShokoPendingReleasePath"] = "",
                            ["ShokoReleaseKey"] = key,
                            ["ShokoReleaseVersion"] = version,
                            ["ShokoReleaseChannel"] = release.Channel.ToString(),
                            ["ShokoReleaseRuntimes"] = string.Join(';', runtimes),
                        }));
                    }
                }

                if (beforeReleaseHook)
                {
                    foreach (var (release, releaseProperties) in releaseHooks)
                    {
                        var pendingPath = Path.Combine(objDir, $"pending-release.{SanitizeRid(release.Version)}.json");
                        ManifestHooks.WritePendingRelease(release, pendingPath);
                        var beforeProperties = new Dictionary<string, string>(releaseProperties)
                        {
                            ["ShokoPendingReleasePath"] = pendingPath,
                        };

                        if (!ManifestHooks.Run(releaseInstance!, ManifestHooks.BeforeReleaseWrite, beforeProperties, verbosity))
                        {
                            Console.Error.WriteLine($"{ManifestHooks.BeforeReleaseWrite} failed for {release.Version}. Not writing the manifest.");
                            return 1;
                        }

                        if (ManifestHooks.MergePendingRelease(release, pendingPath) is { } mergeError)
                        {
                            Console.Error.WriteLine(
                                $"The pending release {pendingPath} a {ManifestHooks.BeforeReleaseWrite} hook left for {release.Version} " +
                                $"could not be read back: {mergeError}. Not writing the manifest.");
                            return 1;
                        }

                        File.Delete(pendingPath);
                    }
                }

                ManifestManager.SyncIsMeta(manifest);
                ManifestManager.Save(manifest, manifestFullPath);
                Console.WriteLine($"Updated manifest: {manifestFullPath}");

                if (afterReleaseHook)
                {
                    foreach (var (release, releaseProperties) in releaseHooks)
                    {
                        if (!ManifestHooks.Run(releaseInstance!, ManifestHooks.AfterReleaseWrite, releaseProperties, verbosity))
                        {
                            Console.Error.WriteLine($"{ManifestHooks.AfterReleaseWrite} failed for {release.Version}.");
                            return 1;
                        }
                    }
                }
            }

            var missing = rids.Where(r => !completed.Contains(r)).ToList();
            if (missing.Count > 0)
            {
                Console.Error.WriteLine(
                    $"Did not produce an archive for: {string.Join(", ", missing)}.");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Build failed: {ex.Message}");
            return 1;
        }
        finally
        {
            foreach (var collection in heldCollections)
            {
                collection.UnloadAllProjects();
                collection.Dispose();
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    /// <summary>
    ///   Pack <paramref name="sourceDir" /> into <paramref name="zipPath" />,
    ///   skipping the archive itself, a leftover <c>publish/</c>, and any
    ///   other build's output directory. Returns the number of entries.
    /// </summary>
    private static int PackDirectory(string sourceDir, string zipPath, string assemblyFileName)
    {
        var root = Path.GetFullPath(sourceDir);
        var archiveFullPath = Path.GetFullPath(zipPath);
        var entries = 0;

        using var stream = File.Create(zipPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        foreach (var file in EnumeratePayload(root, root))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
            entries++;
        }

        return entries;

        IEnumerable<string> EnumeratePayload(string directory, string topLevel)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (string.Equals(Path.GetFullPath(file), archiveFullPath, StringComparison.Ordinal))
                    continue;

                yield return file;
            }

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);

                if (string.Equals(name, "publish", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(directory, topLevel, StringComparison.Ordinal))
                    continue;

                // A second copy of our assembly means another build's output.
                if (File.Exists(Path.Combine(child, assemblyFileName)))
                    continue;

                foreach (var file in EnumeratePayload(child, topLevel))
                    yield return file;
            }
        }
    }

    private static string Substitute(string template, Dictionary<string, string> values)
    {
        var result = template;
        foreach (var (key, value) in values)
            result = result.Replace($"{{{key}}}", value);
        return result;
    }

    private static string SanitizeRid(string rid)
        => rid.Replace('-', '_').Replace('.', '_');

    /// <summary>
    ///   Parse a release channel name, case-insensitively. Null when empty
    ///   or unrecognised; the caller distinguishes the two.
    /// </summary>
    private static ReleaseChannel? ParseChannel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return Enum.TryParse<ReleaseChannel>(value.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    ///   Parse an MSBuild logger verbosity name, case-insensitively.
    /// </summary>
    private static LoggerVerbosity? ParseVerbosity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return Enum.TryParse<LoggerVerbosity>(value.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    ///   The trimmed value of <paramref name="flagName" />, else of the MSBuild
    ///   property <paramref name="propertyName" />, with which of the two it
    ///   came from. Null when neither is set.
    /// </summary>
    /// <summary>
    ///   Writes the name, overview, namespace and tags the project or the
    ///   flags state into the manifest, so it matches what the build stamped,
    ///   and says what changed. What nothing states is left as the manifest has it.
    /// </summary>
    /// <param name="manifest">The manifest to update.</param>
    /// <param name="statedName">The stated name, if any.</param>
    /// <param name="name">The name stamped.</param>
    /// <param name="statedOverview">The stated overview, if any.</param>
    /// <param name="overview">The overview stamped.</param>
    /// <param name="statedNamespace">The stated namespace, if any.</param>
    /// <param name="namespace">The namespace stamped.</param>
    /// <param name="statedTags">The stated tags, if any.</param>
    /// <param name="tags">The tags stamped, the discovered ones included.</param>
    internal static void SyncIdentity(
        Manifest manifest,
        (string Value, string Source)? statedName,
        string? name,
        (string Value, string Source)? statedOverview,
        string? overview,
        (string Value, string Source)? statedNamespace,
        string? pluginNamespace,
        (string Value, string Source)? statedTags,
        IReadOnlyList<string>? tags
    )
    {
        if (statedName is { } nameSource && name is { Length: > 0 } && manifest.Name != name)
        {
            Console.WriteLine($"Manifest name: '{manifest.Name}' to '{name}' (from {nameSource.Source}).");
            manifest.Name = name;
        }

        if (statedOverview is { } overviewSource && manifest.Overview != overview)
        {
            Console.WriteLine($"Manifest overview updated (from {overviewSource.Source}).");
            manifest.Overview = overview;
        }

        if (statedNamespace is { } namespaceSource && manifest.Namespace != pluginNamespace)
        {
            Console.WriteLine($"Manifest namespace: '{manifest.Namespace}' to '{pluginNamespace}' (from {namespaceSource.Source}).");
            manifest.Namespace = pluginNamespace;
        }

        if (statedTags is { } tagsSource && !(manifest.Tags ?? []).SequenceEqual(tags ?? []))
        {
            Console.WriteLine($"Manifest tags: [{string.Join(", ", manifest.Tags ?? [])}] to [{string.Join(", ", tags ?? [])}] (from {tagsSource.Source}).");
            manifest.Tags = [.. tags ?? []];
        }
    }

    /// <summary>
    ///   Writes the documentation and issues URLs the project or the flags
    ///   state into the manifest, as <see cref="SyncIdentity" /> does for the
    ///   identity. What nothing states is left as the manifest has it.
    /// </summary>
    /// <param name="manifest">The manifest to update.</param>
    /// <param name="statedDocsUrl">The stated documentation URL, if any.</param>
    /// <param name="docsUrl">The documentation URL stamped.</param>
    /// <param name="statedIssuesUrl">The stated issues URL, if any.</param>
    /// <param name="issuesUrl">The issues URL stamped.</param>
    internal static void SyncLinks(
        Manifest manifest,
        (string Value, string Source)? statedDocsUrl,
        string? docsUrl,
        (string Value, string Source)? statedIssuesUrl,
        string? issuesUrl
    )
    {
        if (statedDocsUrl is { } docsSource && manifest.DocsUrl != docsUrl)
        {
            Console.WriteLine($"Manifest docs URL: '{manifest.DocsUrl}' to '{docsUrl}' (from {docsSource.Source}).");
            manifest.DocsUrl = docsUrl;
        }

        if (statedIssuesUrl is { } issuesSource && manifest.IssuesUrl != issuesUrl)
        {
            Console.WriteLine($"Manifest issues URL: '{manifest.IssuesUrl}' to '{issuesUrl}' (from {issuesSource.Source}).");
            manifest.IssuesUrl = issuesUrl;
        }
    }

    private static (string Value, string Source)? Stated(string? flagValue, string flagName, Project project, string propertyName)
    {
        if (!string.IsNullOrWhiteSpace(flagValue))
            return (flagValue.Trim(), flagName);

        var propertyValue = project.GetPropertyValue(propertyName);
        return !string.IsNullOrWhiteSpace(propertyValue) ? (propertyValue.Trim(), propertyName) : null;
    }

    private static string? LookForManifestNearby(string projectDir)
    {
        var cwd = Directory.GetCurrentDirectory();
        var cwdManifest = Path.Combine(cwd, "manifest.json");
        if (File.Exists(cwdManifest))
            return cwdManifest;

        if (!string.Equals(cwd, projectDir, StringComparison.Ordinal))
        {
            var dirManifest = Path.Combine(projectDir, "manifest.json");
            if (File.Exists(dirManifest))
                return dirManifest;
        }

        var parentDir = Path.GetDirectoryName(projectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (parentDir is not null && !string.Equals(parentDir, cwd, StringComparison.Ordinal))
        {
            var parentManifest = Path.Combine(parentDir, "manifest.json");
            if (File.Exists(parentManifest))
                return parentManifest;
        }

        return null;
    }

    private static string? ResolveProjectFile(string projectDir, string[] forwardArgs)
    {
        foreach (var arg in forwardArgs)
        {
            if (arg.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(arg, projectDir);
            if (arg.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(arg, projectDir);
        }

        var csprojFiles = Directory.GetFiles(projectDir, "*.csproj");
        if (csprojFiles.Length == 1)
            return csprojFiles[0];

        return null;
    }

    /// <summary>
    ///   Translate the arguments meant for <c>dotnet build</c> into MSBuild
    ///   global properties, adjusting <paramref name="targets" /> and
    ///   <paramref name="restore" /> for the arguments that are not
    ///   properties at all.
    /// </summary>
    private static Dictionary<string, string> CollectForwardArgs(
        string[] forwardArgs,
        List<string> targets,
        ref bool restore)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < forwardArgs.Length; i++)
        {
            var arg = forwardArgs[i];

            if (arg.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                arg.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                continue;

            if ((arg.StartsWith("-p:") || arg.StartsWith("/p:")) && arg.Contains('='))
            {
                var eq = arg.IndexOf('=');
                properties[arg[3..eq]] = arg[(eq + 1)..];
                continue;
            }

            if (arg.Equals("build", StringComparison.OrdinalIgnoreCase)) continue;
            if (arg.Equals("rebuild", StringComparison.OrdinalIgnoreCase))
            {
                targets.Clear(); targets.Add("Rebuild");
                continue;
            }
            if (arg.Equals("clean", StringComparison.OrdinalIgnoreCase))
            {
                targets.Clear(); targets.Add("Clean");
                continue;
            }

            if ((arg is "-c" or "--configuration") && i + 1 < forwardArgs.Length)
            { properties["Configuration"] = forwardArgs[++i]; continue; }

            if ((arg is "-f" or "--framework") && i + 1 < forwardArgs.Length)
            { properties["TargetFramework"] = forwardArgs[++i]; continue; }

            if ((arg is "-r" or "--runtime") && i + 1 < forwardArgs.Length)
            { properties["RuntimeIdentifier"] = forwardArgs[++i]; continue; }

            if (arg is "--no-restore")
            { restore = false; continue; }

            if (arg is "--no-build")
            { properties["BuildProject"] = "false"; continue; }

            if (arg is "--no-dependencies")
            { properties["BuildProjectReferences"] = "false"; continue; }
        }

        return properties;
    }

    /// <summary>
    ///   Run the <c>Restore</c> target for one set of properties, in its own
    ///   build submission and restore session the way MSBuild's
    ///   <c>-restore</c> switch does it.
    /// </summary>
    private static bool RunRestore(
        string projectFile,
        Dictionary<string, string> properties,
        LoggerVerbosity verbosity)
    {
        var restoreProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildRestoreSessionId"] = Guid.NewGuid().ToString("D"),
            ["ExcludeRestorePackageImports"] = "true",
        };

        using var collection = new ProjectCollection(restoreProperties);
        var project = new Project(projectFile, restoreProperties, null, collection);
        var parameters = new BuildParameters
        {
            Loggers = [new ConsoleLogger(verbosity)],
        };

        var result = BuildManager.DefaultBuildManager.Build(
            parameters,
            new BuildRequestData(project.CreateProjectInstance(), ["Restore"]));

        collection.UnloadAllProjects();
        return result.OverallResult == BuildResultCode.Success;
    }

    private static async Task<string> RunGitAsync(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("git", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return "";
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            return output.Trim();
        }
        catch { return ""; }
    }

    private static string? FindBuiltDll(string projectDir, ProjectInstance instance)
    {
        // TargetPath is this project's own output assembly; the heuristics
        // below only guess, and are kept as a fallback.
        var targetPath = instance.GetPropertyValue("TargetPath");
        if (!string.IsNullOrEmpty(targetPath) && File.Exists(targetPath))
            return targetPath;

        var config = instance.GetPropertyValue("Configuration");
        if (string.IsNullOrEmpty(config)) config = "Debug";

        var tfm = instance.GetPropertyValue("TargetFramework");
        if (string.IsNullOrEmpty(tfm)) tfm = "net10.0";

        var rid = instance.GetPropertyValue("RuntimeIdentifier");

        // Try RID-specific bin dir first, then fall back
        var candidates = new List<string>();
        var outputPath = instance.GetPropertyValue("OutputPath");
        if (!string.IsNullOrEmpty(outputPath))
            candidates.Add(Path.GetFullPath(outputPath, projectDir));

        if (!string.IsNullOrEmpty(rid) && rid != "any")
            candidates.Add(Path.Combine(projectDir, "bin", config, tfm, rid));

        candidates.Add(Path.Combine(projectDir, "bin", config, tfm));

        foreach (var dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;
            var dll = Directory.GetFiles(dir, "*.dll")
                .Where(dll =>
                {
                    var name = Path.GetFileNameWithoutExtension(dll);
                    return !name.StartsWith("System") &&
                           !name.StartsWith("Microsoft") &&
                           !name.StartsWith("Shoko.Abstractions") &&
                           !name.StartsWith("Shoko.QueueProcessor") &&
                           !name.StartsWith("Shoko.Server");
                })
                .MaxBy(dll => new FileInfo(dll).Length);
            if (dll is not null) return dll;
        }

        return null;
    }

    private static async Task WriteTargetsFileAsync(string path)
    {
        var assembly = Assembly.GetExecutingAssembly();
        const string resourceName = "Shoko.BuildTools.PluginAssemblyInfo.targets";

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            using var reader = new StreamReader(stream);
            var content = await reader.ReadToEndAsync();
            await File.WriteAllTextAsync(path, content);
            return;
        }

        var repoRoot = Path.GetFullPath(
            Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "..", "..", "..", ".."));
        var sourcePath = Path.Combine(repoRoot, "Shoko.BuildTools", "PluginAssemblyInfo.targets");
        if (File.Exists(sourcePath))
        {
            var content = await File.ReadAllTextAsync(sourcePath);
            await File.WriteAllTextAsync(path, content);
        }
    }
}

/// <summary>
///   Plugin metadata from the command line, as typed. Each value replaces
///   the matching MSBuild property and manifest field.
/// </summary>
internal sealed record PluginMetadataInput(string? ID, string? Name, string? Overview, string? Namespace, string? Tags, string? Dependencies)
{
    /// <summary>
    ///   <c>--docs-url</c>, where the plugin's documentation is.
    /// </summary>
    public string? DocsUrl { get; init; }

    /// <summary>
    ///   <c>--issues-url</c>, where to report the plugin's issues.
    /// </summary>
    public string? IssuesUrl { get; init; }
}
