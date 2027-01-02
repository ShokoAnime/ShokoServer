using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Server.Services;

namespace Shoko.Server.API.SignalR.Models;

/// <summary>
///   Progress and state of a server-side relocation preview scan.
/// </summary>
public class RelocationPreviewStatusSignalRModel(RelocationPreviewStatusSnapshot snapshot)
{
    public Guid ScanID { get; } = snapshot.ScanID;

    [JsonConverter(typeof(StringEnumConverter))]
    public RelocationPreviewState State { get; } = snapshot.State;

    public int CheckedCount { get; } = snapshot.CheckedCount;

    public int TotalCount { get; } = snapshot.TotalCount;

    public int ChangedCount { get; } = snapshot.ChangedCount;

    public int ErrorCount { get; } = snapshot.ErrorCount;

    [JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime StartedAt { get; } = snapshot.StartedAt;

    [JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime? EndedAt { get; } = snapshot.EndedAt;

    public string? ErrorMessage { get; } = snapshot.ErrorMessage;
}
