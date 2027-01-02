using System;
using System.Collections.Generic;
using System.ComponentModel;
using Newtonsoft.Json.Linq;

namespace Shoko.Server.API.v3.Models.Relocation.Input;

/// <summary>
///   Parameters for starting a server-side relocation preview scan.
/// </summary>
public class StartRelocationPreviewBody
{
    /// <summary>
    ///   Saved preset ID to use. Do not combine with <see cref="ProviderID"/>
    ///   or <see cref="Configuration"/>.
    /// </summary>
    public Guid? PresetID { get; set; }

    /// <summary>
    ///   The provider ID. Omit together with <see cref="PresetID"/> and
    ///   <see cref="Configuration"/> to use the default preset.
    /// </summary>
    public Guid? ProviderID { get; set; }

    /// <summary>
    ///   The configuration to use if the provider requires one.
    /// </summary>
    public JObject? Configuration { get; set; }

    /// <summary>
    ///   Specific file IDs to check. Omit with <see cref="SeriesIDs"/> to scan
    ///   the entire collection.
    /// </summary>
    public IReadOnlyList<int>? FileIDs { get; set; }

    /// <summary>
    ///   Shoko series IDs whose files should be checked. Ignored if
    ///   <see cref="FileIDs"/> is supplied.
    /// </summary>
    public IReadOnlyList<int>? SeriesIDs { get; set; }

    /// <summary>
    ///   Exclude unrecognized files when resolving the scan scope.
    /// </summary>
    [DefaultValue(false)]
    public bool ExcludeUnrecognized { get; set; } = false;

    /// <summary>
    ///   Whether to move files. Leave <c>null</c> to use <c>MoveOnImport</c>.
    /// </summary>
    public bool? Move { get; set; }

    /// <summary>
    ///   Whether to rename files. Leave <c>null</c> to use <c>RenameOnImport</c>.
    /// </summary>
    public bool? Rename { get; set; }

    /// <summary>
    ///   Whether to allow relocating files inside drop destinations. Leave
    ///   <c>null</c> to use <c>AllowRelocationInsideDestinationOnImport</c>.
    /// </summary>
    public bool? AllowRelocationInsideDestination { get; set; }

    /// <summary>
    ///   Include only files that would change or fail. Defaults to <c>true</c>.
    /// </summary>
    [DefaultValue(true)]
    public bool ChangesOnly { get; set; } = true;
}
