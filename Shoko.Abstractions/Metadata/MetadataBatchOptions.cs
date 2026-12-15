using Shoko.Abstractions.Metadata.Enums;

namespace Shoko.Abstractions.Metadata;

/// <summary>
///   How a batch begun with
///   <see cref="Services.IMetadataService.BeginBatch(MetadataBatchOptions?)"/>
///   tells of its writes. An option left <c>null</c> is taken from the outer
///   batch or the flow; a batch begun inside another gives the outer one any
///   option it left <c>null</c>, and leaves the ones it set alone.
/// </summary>
public sealed class MetadataBatchOptions
{
    /// <summary>
    ///   Why the links written in the batch were written, or <c>null</c> for
    ///   the reason set for the flow, else
    ///   <see cref="MetadataLinkChangeReason.Other"/>.
    /// </summary>
    public MetadataLinkChangeReason? LinkChangeReason { get; init; }
}
