using System;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Server.Services;

namespace Shoko.Server.API.v3.Models.Relocation;

/// <summary>
///   Status of a server-side relocation preview scan.
/// </summary>
public class RelocationPreviewStatus(RelocationPreviewStatusSnapshot snapshot)
{
    [Required]
    public Guid ScanID { get; init; } = snapshot.ScanID;

    [Required]
    [JsonConverter(typeof(StringEnumConverter))]
    public RelocationPreviewState State { get; init; } = snapshot.State;

    [Required]
    public int CheckedCount { get; init; } = snapshot.CheckedCount;

    [Required]
    public int TotalCount { get; init; } = snapshot.TotalCount;

    [Required]
    public int ChangedCount { get; init; } = snapshot.ChangedCount;

    [Required]
    public int ErrorCount { get; init; } = snapshot.ErrorCount;

    [Required]
    [JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime StartedAt { get; init; } = snapshot.StartedAt;

    [JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime? EndedAt { get; init; } = snapshot.EndedAt;

    public string? ErrorMessage { get; init; } = snapshot.ErrorMessage;
}
