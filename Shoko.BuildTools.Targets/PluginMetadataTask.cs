using System.Text;
using Microsoft.Build.Framework;

namespace Shoko.BuildTools.Tasks;

/// <summary>
///   Base for the tasks that stamp the plugin's identity, links, tags and
///   dependencies. Whatever a task finds on its own is replaced by the
///   matching <c>Plugin*</c> property when that is set. The dependencies come
///   from the project alone: <c>$(PluginDependencies)</c>, else its
///   <c>PluginDependency</c> items. Lists are never merged.
/// </summary>
public abstract class PluginMetadataTask : Microsoft.Build.Utilities.Task
{
    [Required]
    public string ProjectDir { get; set; } = string.Empty;

    [Required]
    public string OutputPath { get; set; } = string.Empty;

    /// <summary>
    ///   <c>$(PluginID)</c>. Must be a GUID.
    /// </summary>
    public string? PluginID { get; set; }

    /// <summary>
    ///   <c>$(PluginName)</c>.
    /// </summary>
    public string? PluginName { get; set; }

    /// <summary>
    ///   <c>$(PluginOverview)</c>.
    /// </summary>
    public string? PluginOverview { get; set; }

    /// <summary>
    ///   <c>$(PluginNamespace)</c>. Must follow <see cref="PluginNamespaceRules" />.
    /// </summary>
    public string? PluginNamespace { get; set; }

    /// <summary>
    ///   <c>$(PluginTags)</c>, comma-separated.
    /// </summary>
    public string? PluginTags { get; set; }

    /// <summary>
    ///   <c>$(PluginDocsUrl)</c>, the plugin's documentation.
    /// </summary>
    public string? PluginDocsUrl { get; set; }

    /// <summary>
    ///   <c>$(PluginIssuesUrl)</c>, where to report the plugin's issues.
    /// </summary>
    public string? PluginIssuesUrl { get; set; }

    /// <summary>
    ///   <c>$(PluginDependencies)</c>, in the format
    ///   <see cref="PluginDependencyList" /> reads.
    /// </summary>
    public string? PluginDependencies { get; set; }

    /// <summary>
    ///   <c>@(PluginDependency)</c>: each item's <c>Include</c> is a plugin
    ///   ID, its <c>Version</c> the version range, and its <c>Optional</c>
    ///   <c>true</c> or <c>false</c>. <c>$(PluginDependencies)</c> wins when
    ///   both are set.
    /// </summary>
    public ITaskItem[]? PluginDependencyItems { get; set; }

    /// <summary>
    ///   Apply the <c>Plugin*</c> properties over what the task found, check
    ///   the result, and write it to <see cref="OutputPath" />. Logs every
    ///   problem and returns <c>false</c> if there is any.
    /// </summary>
    private protected bool WriteMetadata(
        string generatorName,
        Guid? id,
        string? name,
        string? overview,
        string? pluginNamespace,
        string namespaceSource,
        IReadOnlyList<string>? tags,
        IReadOnlyList<PluginDependencyEntry>? dependencies,
        string dependencySource,
        string? docsUrl = null,
        string? issuesUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(PluginID))
        {
            if (!Guid.TryParse(PluginID.Trim(), out var parsedId))
            {
                Log.LogError("PluginID '{0}' is not a GUID.", PluginID);
                return false;
            }

            id = parsedId;
        }

        if (!string.IsNullOrWhiteSpace(PluginName))
            name = PluginName.Trim();

        if (!string.IsNullOrWhiteSpace(PluginOverview))
            overview = PluginOverview.Trim();

        if (!string.IsNullOrWhiteSpace(PluginNamespace))
        {
            pluginNamespace = PluginNamespace.Trim();
            namespaceSource = "PluginNamespace";
        }

        if (!string.IsNullOrWhiteSpace(pluginNamespace) && PluginNamespaceRules.Validate(pluginNamespace) is { } namespaceError)
        {
            Log.LogError("The plugin namespace '{0}' from {1} is not valid: {2}.", pluginNamespace, namespaceSource, namespaceError);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(PluginDocsUrl))
            docsUrl = PluginDocsUrl.Trim();

        if (!string.IsNullOrWhiteSpace(PluginIssuesUrl))
            issuesUrl = PluginIssuesUrl.Trim();

        if (!string.IsNullOrWhiteSpace(PluginTags))
            tags = PluginTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var items = PluginDependencyItems ?? [];
        if (!string.IsNullOrWhiteSpace(PluginDependencies))
        {
            if (items.Length > 0)
                Log.LogWarning("Both PluginDependencies and PluginDependency items are set; PluginDependencies wins, and the items are ignored.");

            dependencies = PluginDependencyList.Parse(PluginDependencies, out var parseErrors);
            dependencySource = "PluginDependencies";
            foreach (var error in parseErrors)
                Log.LogError("Invalid {0}: {1}", dependencySource, error);

            if (parseErrors.Count > 0)
                return false;
        }
        else if (items.Length > 0)
        {
            var entries = items.Select(item => (item.ItemSpec, (string?)item.GetMetadata("Version"), (string?)item.GetMetadata("Optional")));
            dependencies = PluginDependencyList.ParseItems(entries, out var parseErrors);
            dependencySource = "PluginDependency items";
            foreach (var error in parseErrors)
                Log.LogError("Invalid {0}: {1}", dependencySource, error);

            if (parseErrors.Count > 0)
                return false;
        }

        if (dependencies is { Count: > 0 })
        {
            var errors = PluginDependencyList.Validate(dependencies);
            foreach (var error in errors)
                Log.LogError("Invalid {0}: {1}", dependencySource, error);

            if (errors.Count > 0)
                return false;
        }

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Generated by Shoko.BuildTools.Tasks.{generatorName}");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("using System.Reflection;");
        sb.AppendLine();

        if (id.HasValue)
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageID\", \"{id.Value:D}\")]");

        if (!string.IsNullOrEmpty(name))
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageName\", \"{Escape(name)}\")]");

        if (!string.IsNullOrEmpty(overview))
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageOverview\", \"{Escape(overview)}\")]");

        if (!string.IsNullOrWhiteSpace(pluginNamespace))
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageNamespace\", \"{pluginNamespace}\")]");

        if (tags is { Count: > 0 })
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageTags\", \"{Escape(string.Join(",", tags))}\")]");

        if (!string.IsNullOrWhiteSpace(docsUrl))
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageDocsUrl\", \"{Escape(docsUrl)}\")]");

        if (!string.IsNullOrWhiteSpace(issuesUrl))
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageIssuesUrl\", \"{Escape(issuesUrl)}\")]");

        if (dependencies is { Count: > 0 })
            sb.AppendLine($"[assembly: AssemblyMetadata(\"PackageDependencies\", \"{Escape(PluginDependencyList.Format(dependencies))}\")]");

        var written = GeneratedFile.Write(OutputPath, sb.ToString());
        Log.LogMessage(MessageImportance.Normal, written ? "Generated: {0}" : "Unchanged: {0}", OutputPath);
        return true;
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
}
