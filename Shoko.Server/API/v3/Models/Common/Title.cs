using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;

namespace Shoko.Server.API.v3.Models.Common;

/// <summary>
/// APIv3 Title Data Transfer Object (DTO)
/// </summary>
public class Title
{
    /// <summary>
    /// The title.
    /// </summary>
    [Required]
    public string Name { get; init; }

    /// <summary>
    /// convert to AniDB style (x-jat is the special one, but most are standard 3-digit short names)
    /// </summary>
    [Required]
    public string Language { get; init; }

    /// <summary>
    /// Title Type
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public TitleType Type { get; init; }

    /// <summary>
    /// Indicates this is the default title for the entity.
    /// </summary>
    public bool Default { get; init; }

    /// <summary>
    /// Indicates this is the user preferred title.
    /// </summary>
    /// <value></value>
    public bool Preferred { get; init; }

    /// <summary>
    /// AniDB, TMDB, AniList, etc.
    /// </summary>
    [Required]
    public string Source { get; init; }

    /// <summary>
    /// Set when the title was synthesized for an episode with no title of its
    /// own, rather than given by a source. Left out otherwise.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public bool? Synthesized { get; init; }

    /// <summary>
    ///   Makes the DTO of a title.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <param name="mainTitle">The entry's default title, marked as <see cref="Default"/>.</param>
    /// <param name="preferredTitle">The entry's preferred title, marked as <see cref="Preferred"/>.</param>
    /// <param name="englishIsMain">
    ///   Whether only the American English title may be the default one, and
    ///   the main one, with every other title of no type, as for a TMDB entry.
    /// </param>
    public Title(ITitle title, string? mainTitle = null, ITitle? preferredTitle = null, bool englishIsMain = false)
    {
        // A sort title is never the name, even when it reads the same, and stays one.
        var isSort = title.Type is TitleType.Sort;
        Name = title.Value;
        Language = title.Language.GetString();
        Default = !isSort && (!englishIsMain || title.Language is TitleLanguage.EnglishAmerican) &&
            !string.IsNullOrEmpty(mainTitle) && string.Equals(title.Value, mainTitle);
        Type = englishIsMain && !isSort ? Default ? TitleType.Main : TitleType.None : title.Type;
        Preferred = title.Equals(preferredTitle);
        Source = title.Source.Name;
    }
}
