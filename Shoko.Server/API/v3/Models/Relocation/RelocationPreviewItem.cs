using System.ComponentModel.DataAnnotations;
using FileDto = Shoko.Server.API.v3.Models.Shoko.File;

namespace Shoko.Server.API.v3.Models.Relocation;

/// <summary>
///   A single file paired with its preview relocation result.
/// </summary>
public class RelocationPreviewItem
{
    [Required]
    public FileDto File { get; init; } = null!;

    [Required]
    public RelocationResult Result { get; init; } = null!;
}
