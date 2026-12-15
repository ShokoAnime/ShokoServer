namespace Shoko.Server.Repositories.Cached.Metadata.Text;

/// <summary>
///   What a write did to one stored text.
/// </summary>
internal enum TextRowChange : byte
{
    /// <summary>
    ///   The text was not stored before.
    /// </summary>
    Added = 1,

    /// <summary>
    ///   The stored text was changed.
    /// </summary>
    Updated = 2,

    /// <summary>
    ///   The stored text was removed.
    /// </summary>
    Removed = 3,
}
