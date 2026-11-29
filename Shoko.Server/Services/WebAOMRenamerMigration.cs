using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Plugin;

namespace Shoko.Server.Services;

/// <summary>
///   What the core still knows of the WebAOM renamer, which moved to its own
///   bundled plugin: the provider's IDs before and after the move, and how a
///   preset's settings from an older version are carried over.
/// </summary>
internal static class WebAOMRenamerMigration
{
    #region IDs

    /// <summary>
    ///   The ID of the bundled WebAOM plugin.
    /// </summary>
    public static readonly Guid PluginID = new("8c8d75f2-cd0c-5c0b-9a9e-8c2c6d3e5f1a");

    /// <summary>
    ///   The full name of the renamer's type in the plugin.
    /// </summary>
    public const string ProviderTypeName = "Shoko.Plugin.WebAOM.WebAOMRenamer";

    /// <summary>
    ///   The full name the renamer's type had while the core shipped it.
    /// </summary>
    public const string LegacyProviderTypeName = "Shoko.Server.Renamer.WebAOMRenamer";

    /// <summary>
    ///   The renamer's ID in the plugin.
    /// </summary>
    public static readonly Guid ProviderID = VideoRelocationService.GetProviderID(ProviderTypeName, PluginID);

    /// <summary>
    ///   The ID the renamer had while the core shipped it, which presets saved
    ///   before the move still point to.
    /// </summary>
    public static readonly Guid LegacyProviderID = VideoRelocationService.GetProviderID(LegacyProviderTypeName, CorePlugin.StaticID);

    #endregion

    #region Presets

    /// <summary>
    ///   Points the presets of the renamer the core shipped to the renamer in
    ///   the plugin, keeping their settings as they are.
    /// </summary>
    /// <param name="presets">The stored presets.</param>
    /// <returns>The presets that were changed, to be saved.</returns>
    public static IReadOnlyList<StoredRelocationPreset> RepointPresets(IEnumerable<StoredRelocationPreset> presets)
    {
        var changed = presets.Where(preset => preset.ProviderID == LegacyProviderID).ToList();
        foreach (var preset in changed)
            preset.ProviderID = ProviderID;

        return changed;
    }

    #endregion
}
