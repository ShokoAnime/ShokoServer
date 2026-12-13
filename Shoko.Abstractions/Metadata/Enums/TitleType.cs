using System.Text.Json.Serialization;
using System.Xml.Serialization;
using Newtonsoft.Json.Converters;

namespace Shoko.Abstractions.Metadata.Enums;

/// <summary>
/// Represents the type of a title.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum TitleType : byte
{
    /// <summary>
    /// No type specified.
    /// </summary>
    [XmlEnum("none")]
    None = 0,

    /// <summary>
    /// Main title.
    /// </summary>
    [XmlEnum("main")]
    Main = 1,

    /// <summary>
    /// Official title.
    /// </summary>
    [XmlEnum("official")]
    Official = 2,

    /// <summary>
    /// Short title.
    /// </summary>
    [XmlEnum("short")]
    Short = 3,

    /// <summary>
    /// Synonym title.
    /// </summary>
    [XmlEnum("syn")]
    Synonym = 4,

    /// <summary>
    /// Title card.
    /// </summary>
    [XmlEnum("card")]
    TitleCard = 5,

    /// <summary>
    /// Kana reading of the kanji title.
    /// </summary>
    [XmlEnum("kana")]
    KanjiReading = 6,

    /// <summary>
    /// A title used only to sort the entry, never shown as its name.
    /// </summary>
    [XmlEnum("sort")]
    Sort = 7,
}

