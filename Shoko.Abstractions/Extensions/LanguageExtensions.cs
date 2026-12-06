using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Utilities;

namespace Shoko.Abstractions.Extensions;

/// <summary>
/// Extensions for the <see cref="TitleLanguage"/> enum.
/// </summary>
public static partial class LanguageExtensions
{
    /// <summary>
    /// Invoked the first time per session that a language string is encountered
    /// that cannot be mapped to any <see cref="TitleLanguage"/> value. Use this
    /// to surface missing mappings (e.g. log an error so the string can be added).
    /// </summary>
    public static Action<string>? OnUnknownLanguage;

    private static readonly ConcurrentDictionary<string, byte> _reportedUnknowns = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> _knownUnknowns = new(StringComparer.OrdinalIgnoreCase)
    {
        "unk", "x-unk", "x-other", "und", "zxx", "mul", "mis", "map", "unknown", "sh", "hbs",
        "undefined", "undefined / undefined", "keine angabe", "instrumental",
        // AniDB's label for an unnamed track language in the UDP FILE response.
        "other",
        // Subtitles for the deaf and hard of hearing, as track metadata uses it; not Southern Kurdish.
        "sdh",
    };

    [GeneratedRegex(
        @"^(?<lang>[^()]+?)\s*(?:\((?:[^)]*\b(?:Audio|Subs?|Subtitles?)\b[^)]*|\s*(?:\d+(?:\.\d+)?[\s-]*ch|\d\.\d)\s*)\)|\b(?:Audio|Subs?|Subtitles?)\b.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexUtility.MatchTimeoutMilliseconds)]
    private static partial Regex StreamTitle();

    /// <summary>
    /// Convert a language code and country code to a <see cref="TitleLanguage"/>.
    /// </summary>
    /// <param name="languageCode">The language code.</param>
    /// <param name="countryCode">The country code.</param>
    /// <returns>The <see cref="TitleLanguage"/> or <see cref="TitleLanguage.Unknown"/> if not found.</returns>
    public static TitleLanguage GetTitleLanguage(this string languageCode, string countryCode)
        => GetTitleLanguage($"{languageCode}-{countryCode}".ToUpperInvariant());

    /// <summary>
    /// Convert a language code to a <see cref="TitleLanguage"/>.
    /// </summary>
    /// <param name="lang">The language code or name.</param>
    /// <returns>The <see cref="TitleLanguage"/> or <see cref="TitleLanguage.Unknown"/> if not found.</returns>
    /// <remarks>This method may be paired with <see cref="GetString(TitleLanguage)"/> for conversion.<br/>
    /// This method is used to convert persisted strings from several DB tables</remarks>
    public static TitleLanguage GetTitleLanguage(this string lang)
        => GetTitleLanguage(lang, reportUnknown: true);

    /// <summary>
    /// Try to resolve a language code or english language name without
    /// reporting an unrecognised string, for probing text that may or may
    /// not be a language at all.
    /// </summary>
    /// <param name="lang">Language code or name.</param>
    /// <param name="language">The resolved language.</param>
    /// <returns><c>true</c> if the string names a language.</returns>
    public static bool TryGetTitleLanguage(this string lang, out TitleLanguage language)
    {
        language = GetTitleLanguage(lang, reportUnknown: false);
        return language is not (TitleLanguage.None or TitleLanguage.Unknown);
    }

    private static TitleLanguage GetTitleLanguage(string lang, bool reportUnknown)
    {
        if (!string.IsNullOrEmpty(lang) && lang.Length >= 5 && lang[2] == '-')
        {
            try
            {
                var cultureInfo = CultureInfo.GetCultureInfo(lang);
                var ietfResult = cultureInfo.IetfLanguageTag.ToUpperInvariant() switch
                {
                    "EN-US" => TitleLanguage.EnglishAmerican,
                    "EN-GB" => TitleLanguage.EnglishBritish,
                    "EN-AU" => TitleLanguage.EnglishAustralian,
                    "EN-CA" => TitleLanguage.EnglishCanadian,
                    "EN-IN" => TitleLanguage.EnglishIndia,
                    "EN-NZ" => TitleLanguage.EnglishNewZealand,
                    "FR-CA" => TitleLanguage.FrenchCanadian,
                    "PT-BR" => TitleLanguage.BrazilianPortuguese,

                    "ZH-HANS" or "ZH-CN" or "ZH-SG" => TitleLanguage.ChineseSimplified,
                    "ZH-HANT" or "ZH-TW" or "ZH-HK" or "ZH-MO" => TitleLanguage.ChineseTraditional,
                    "ZH-NAN" or "NAN" => TitleLanguage.MinNanChinese,
                    _ => TitleLanguage.None,
                };
                if (ietfResult is not TitleLanguage.None)
                    return ietfResult;

                lang = string.IsNullOrWhiteSpace(cultureInfo.TwoLetterISOLanguageName) ? lang : cultureInfo.TwoLetterISOLanguageName;
            }
            catch (CultureNotFoundException)
            {
            }
        }

        var result = lang.ToUpperInvariant() switch
        {
            "EN" or "ENG" => TitleLanguage.English,
            "JA" or "JPN" => TitleLanguage.Japanese,
            "AR" or "ARA" => TitleLanguage.Arabic,
            "BN" or "BEN" => TitleLanguage.Bengali,
            "BG" or "BUL" => TitleLanguage.Bulgarian,
            "CS" or "CES" or "CZE" => TitleLanguage.Czech,
            "DA" or "DAN" => TitleLanguage.Danish,
            "DE" or "DEU" or "GER" => TitleLanguage.German,
            "EL" or "ELL" or "GRE" or "GRC" => TitleLanguage.Greek,
            "ES" or "SPA" => TitleLanguage.Spanish,
            "ET" or "EST" or "EKK" => TitleLanguage.Estonian,
            "FI" or "FIN" => TitleLanguage.Finnish,
            "FR" or "FRA" or "FRE" => TitleLanguage.French,
            "GL" or "GLG" => TitleLanguage.Galician,
            "HE" or "HEB" => TitleLanguage.Hebrew,
            "HU" or "HUN" => TitleLanguage.Hungarian,
            "IT" or "ITA" => TitleLanguage.Italian,
            "KO" or "KOR" => TitleLanguage.Korean,
            "LT" or "LIT" => TitleLanguage.Lithuanian,
            "MN" or "MON" => TitleLanguage.Mongolian,
            "MS" or "MSA" or "MAY" => TitleLanguage.Malaysian,
            "NL" or "NLD" or "DUT" => TitleLanguage.Dutch,
            "NO" or "NOR" => TitleLanguage.Norwegian,
            "NB" or "NOB" => TitleLanguage.NorwegianBokmal,
            "NN" or "NNO" => TitleLanguage.NorwegianNynorsk,
            "PL" or "POL" => TitleLanguage.Polish,
            "PT" or "POR" => TitleLanguage.Portuguese,
            "RO" or "RON" or "RUM" or "MO" or "MOL" => TitleLanguage.Romanian,
            "RU" or "RUS" => TitleLanguage.Russian,
            "SK" or "SLK" or "SLO" => TitleLanguage.Slovak,
            "SL" or "SLV" => TitleLanguage.Slovenian,
            "SR" or "SRP" => TitleLanguage.Serbian,
            "SV" or "SWE" => TitleLanguage.Swedish,
            "TH" or "THA" => TitleLanguage.Thai,
            "TR" or "TUR" => TitleLanguage.Turkish,
            "UK" or "UKR" => TitleLanguage.Ukrainian,
            "VI" or "VIE" => TitleLanguage.Vietnamese,
            "ZH" or "ZHO" or "CHI" or "CMN" => TitleLanguage.Chinese,
            "ZH-NAN" or "NAN" or "X-NAN" => TitleLanguage.MinNanChinese,
            "AF" or "AFR" => TitleLanguage.Afrikaans,
            "SQ" or "ALB" or "SQI" => TitleLanguage.Albanian,
            "AM" or "AMH" => TitleLanguage.Amharic,
            "HY" or "HYE" or "ARM" => TitleLanguage.Armenian,
            "AZ" or "AZE" => TitleLanguage.Azerbaijani,
            "EU" or "EUS" or "BAQ" => TitleLanguage.Basque,
            "BE" or "BEL" => TitleLanguage.Belarusian,
            "BS" or "BOS" => TitleLanguage.Bosnian,
            "CA" or "CAT" => TitleLanguage.Catalan,
            "NY" or "NYA" => TitleLanguage.Chichewa,
            "CO" or "COS" => TitleLanguage.Corsican,
            "HR" or "HRV" => TitleLanguage.Croatian,
            "DV" or "DIV" => TitleLanguage.Divehi,
            "EO" or "EPO" => TitleLanguage.Esperanto,
            "TL" or "TGL" or "FIL" => TitleLanguage.Filipino,
            "FJ" or "FIJ" => TitleLanguage.Fijian,
            "KA" or "KAT" or "GEO" => TitleLanguage.Georgian,
            "GU" or "GUJ" => TitleLanguage.Gujarati,
            "HT" or "HAT" => TitleLanguage.HaitianCreole,
            "HA" or "HAU" => TitleLanguage.Hausa,
            "HI" or "HIN" => TitleLanguage.Hindi,
            "IS" or "ISL" or "ICE" => TitleLanguage.Icelandic,
            "IG" or "IBO" => TitleLanguage.Igbo,
            "ID" or "IND" => TitleLanguage.Indonesian,
            "GA" or "GLE" => TitleLanguage.Irish,
            "JV" or "JAV" => TitleLanguage.Javanese,
            "KN" or "KAN" => TitleLanguage.Kannada,
            "KK" or "KAZ" => TitleLanguage.Kazakh,
            "KM" or "KHM" => TitleLanguage.Khmer,
            "KU" or "KUR" => TitleLanguage.Kurdish,
            "KY" or "KIR" => TitleLanguage.Kyrgyz,
            "LO" or "LAO" => TitleLanguage.Lao,
            "LA" or "LAT" => TitleLanguage.Latin,
            "LV" or "LAV" => TitleLanguage.Latvian,
            "LB" or "LTZ" => TitleLanguage.Luxembourgish,
            "MK" or "MKD" or "MAC" => TitleLanguage.Macedonian,
            "MG" or "MLG" => TitleLanguage.Malagasy,
            /*"ML" or */
            "MAL" => TitleLanguage.Malayalam, // Dutch was incorrectly mapped to ML in the DB
            "MT" or "MLT" => TitleLanguage.Maltese,
            "MI" or "MRI" or "MAO" => TitleLanguage.Maori,
            "MR" or "MAR" => TitleLanguage.Marathi,
            "MY" or "MYA" or "BUR" => TitleLanguage.MyanmarBurmese,
            "NE" or "NEP" => TitleLanguage.Nepali,
            "OR" or "ORI" => TitleLanguage.Oriya,
            "PS" or "PUS" => TitleLanguage.Pashto,
            "FA" or "FAS" or "PER" => TitleLanguage.Persian,
            "PA" or "PAN" => TitleLanguage.Punjabi,
            "QU" or "QUE" => TitleLanguage.Quechua,
            "SM" or "SMO" => TitleLanguage.Samoan,
            "GD" or "GLA" => TitleLanguage.ScotsGaelic,
            "ST" or "SOT" => TitleLanguage.Sesotho,
            "SN" or "SNA" => TitleLanguage.Shona,
            "SD" or "SND" => TitleLanguage.Sindhi,
            "SI" or "SIN" => TitleLanguage.Sinhala,
            "SO" or "SOM" => TitleLanguage.Somali,
            "SW" or "SWA" => TitleLanguage.Swahili,
            "TG" or "TGK" => TitleLanguage.Tajik,
            "TA" or "TAM" => TitleLanguage.Tamil,
            "TT" or "TAT" => TitleLanguage.Tatar,
            "TE" or "TEL" => TitleLanguage.Telugu,
            "TK" or "TUK" => TitleLanguage.Turkmen,
            "UG" or "UIG" => TitleLanguage.Uighur,
            "UZ" or "UZB" => TitleLanguage.Uzbek,
            "CY" or "CYM" or "WEL" => TitleLanguage.Welsh,
            "XH" or "XHO" => TitleLanguage.Xhosa,
            "YI" or "YID" => TitleLanguage.Yiddish,
            "YO" or "YOR" => TitleLanguage.Yoruba,
            "ZU" or "ZUL" => TitleLanguage.Zulu,
            "UR" or "URD" => TitleLanguage.Urdu,
            "FO" or "FAO" => TitleLanguage.Faroese,
            "TW" or "TWI" => TitleLanguage.Twi,
            "CH" or "CHA" => TitleLanguage.Chamorro,
            "NA" or "NAU" => TitleLanguage.Nauruan,
            "OS" or "OSS" => TitleLanguage.Ossetian,
            "IA" or "INA" => TitleLanguage.Interlingua,
            "HZ" or "HER" => TitleLanguage.Herero,
            "EE" or "EWE" => TitleLanguage.Ewe,
            "IE" or "ILE" => TitleLanguage.Interlingue,
            "KR" or "KAU" => TitleLanguage.Kanuri,
            "NG" or "NDO" => TitleLanguage.Ndonga,
            "ENM" => TitleLanguage.MiddleEnglish,
            "CU" or "CHU" => TitleLanguage.ChurchSlavic,
            "LG" or "LUG" => TitleLanguage.Ganda,
            "CV" or "CHV" => TitleLanguage.Chuvash,
            "AN" or "ARG" => TitleLanguage.Aragonese,
            "BO" or "BOD" or "TIB" => TitleLanguage.Tibetan,
            "BR" or "BRE" => TitleLanguage.Breton,
            "IO" or "IDO" => TitleLanguage.Ido,
            "KL" or "KAL" => TitleLanguage.Kalaallisut,
            "LI" or "LIM" => TitleLanguage.Limburgish,
            "ND" or "NDE" => TitleLanguage.NorthNdebele,
            "SS" or "SSW" => TitleLanguage.Swati,
            "NDS" => TitleLanguage.LowGerman,
            "AK" or "AKA" => TitleLanguage.Akan,
            "RM" or "ROH" => TitleLanguage.Romansh,
            "TO" or "TON" => TitleLanguage.Tongan,
            "NEW" => TitleLanguage.Newari,
            "YAP" => TitleLanguage.Yapese,
            "PI" or "PLI" => TitleLanguage.Pali,
            "AA" or "AAR" => TitleLanguage.Afar,
            "AB" or "ABK" => TitleLanguage.Abkhazian,
            "SA" or "SAN" => TitleLanguage.Sanskrit,
            "AV" or "AVA" => TitleLanguage.Avaric,
            "SG" or "SAG" => TitleLanguage.Sango,
            "NR" or "NBL" => TitleLanguage.SouthNdebele,
            "NV" or "NAV" => TitleLanguage.Navajo,
            "OJ" or "OJI" => TitleLanguage.Ojibwa,
            "VO" or "VOL" => TitleLanguage.Volapuk,
            "TI" or "TIR" => TitleLanguage.Tigrinya,
            "OM" or "ORM" => TitleLanguage.Oromo,
            "KV" or "KOM" => TitleLanguage.Komi,
            "OC" or "OCI" => TitleLanguage.Occitan,
            "SU" or "SUN" => TitleLanguage.Sundanese,
            "KJ" or "KUA" => TitleLanguage.Kuanyama,
            "WO" or "WOL" => TitleLanguage.Wolof,
            "RW" or "KIN" => TitleLanguage.Kinyarwanda,
            "VE" or "VEN" => TitleLanguage.Venda,
            "GV" or "GLV" => TitleLanguage.Manx,
            "BI" or "BIS" => TitleLanguage.Bislama,
            "CR" or "CRE" => TitleLanguage.Cree,
            "FY" or "FRY" => TitleLanguage.Frisian,
            "HO" or "HMO" => TitleLanguage.HiriMotu,
            "IU" or "IKU" => TitleLanguage.Inuktitut,
            "MH" or "MAH" => TitleLanguage.Marshallese,
            "ZA" or "ZHA" => TitleLanguage.Zhuang,
            "KS" or "KAS" => TitleLanguage.Kashmiri,
            "TS" or "TSO" => TitleLanguage.Tsonga,
            "DZ" or "DZO" => TitleLanguage.Dzongkha,
            "II" or "III" => TitleLanguage.SichuanYi,
            "FRS" => TitleLanguage.EastFrisian,
            "KAA" => TitleLanguage.KaraKalpak,
            "ROM" => TitleLanguage.Romany,
            "ACE" => TitleLanguage.Acehnese,

            "X-JAT" => TitleLanguage.Romaji,
            "X-ZHT" => TitleLanguage.Pinyin,
            "X-KOT" => TitleLanguage.KoreanTranscription,
            "X-THT" => TitleLanguage.ThaiTranscription,

            #region Backwards Compat

            "CZ" => TitleLanguage.Czech,
            "ML" => TitleLanguage.Dutch,
            "GR" => TitleLanguage.Greek,
            "SE" => TitleLanguage.Swedish,
            "UA" => TitleLanguage.Ukrainian,
            "BD" => TitleLanguage.Bengali,
            "X-THA" => TitleLanguage.ThaiTranscription,
            "GREEK (ANCIENT)" => TitleLanguage.Greek,
            "AL" => TitleLanguage.Albanian,
            "JAVANESE" or "MALAY" => TitleLanguage.Malaysian,
            "INDONESIAN" => TitleLanguage.Indonesian,
            "PORTUGUESE (BRAZILIAN)" => TitleLanguage.BrazilianPortuguese,
            "THAI (TRANSCRIPTION)" => TitleLanguage.ThaiTranscription,
            "CHINESE (SIMPLIFIED)" => TitleLanguage.ChineseSimplified,
            "CHINESE (TRADITIONAL)" => TitleLanguage.ChineseTraditional,
            "CHINESE (CANTONESE)" or "CHINESE (MANDARIN)" or
                "CHINESE (UNSPECIFIED)" or "TAIWANESE" => TitleLanguage.Chinese,
            "CHINESE (TRANSCRIPTION)" => TitleLanguage.Pinyin,
            "JAPANESE (TRANSCRIPTION)" => TitleLanguage.Romaji,
            "CATALAN" or "SPANISH (LATIN AMERICAN)" => TitleLanguage.Spanish,
            "SPANISH (CATALAN)" => TitleLanguage.Catalan,
            "SPANISH (GALICIAN)" => TitleLanguage.Galician,
            "SPANISH (BASQUE)" => TitleLanguage.Basque,
            "KOREAN (TRANSCRIPTION)" => TitleLanguage.KoreanTranscription,
            "FILIPINO (TAGALOG)" => TitleLanguage.Filipino,
            "NORWEGIAN (BOKMAL)" => TitleLanguage.NorwegianBokmal,
            "NORWEGIAN (NYNORSK)" => TitleLanguage.NorwegianNynorsk,

            #endregion

            #region Language names

            // English language names as reported by e.g. AniList for its staff. Most
            // resolve through the enum-name fallback below; these are the ones that don't.
            "TAGALOG" => TitleLanguage.Filipino,
            "MANDARIN" or "CANTONESE" or "YUE" => TitleLanguage.Chinese,
            "LOW GERMAN" => TitleLanguage.LowGerman,
            "SOUTH NDEBELE" => TitleLanguage.SouthNdebele,
            "HIRI MOTU" => TitleLanguage.HiriMotu,
            "SICHUAN YI" => TitleLanguage.SichuanYi,
            "EAST FRISIAN" => TitleLanguage.EastFrisian,
            "KARA-KALPAK" => TitleLanguage.KaraKalpak,

            "BURMESE" => TitleLanguage.MyanmarBurmese,

            "JAP" => TitleLanguage.Japanese,
            "DEUTSCH" => TitleLanguage.German,
            "BRAZILIAN PORTUGUESE" or "PORTUGUESE (BRAZIL)" => TitleLanguage.BrazilianPortuguese,

            #endregion

            "X-MAIN" => TitleLanguage.Main,
            "X-UNK" or "X-OTHER" => TitleLanguage.Unknown,
            null or "" => TitleLanguage.None,
            _ => Enum.TryParse<TitleLanguage>(lang.ToLowerInvariant(), true, out var titleLanguage)
                ? titleLanguage
                : TitleLanguage.Unknown,
        };

        // Not a 2-letter+2-letter IETF tag (handled above) but still an
        // unrecognised "xxx-XX"-shaped tag, e.g. "cmn-CN" — retry on the
        // language part alone before giving up.
        var dashIndex = lang.IndexOf('-');
        if (result is TitleLanguage.Unknown && dashIndex > 0 && dashIndex < lang.Length - 1 && lang[..dashIndex].TryGetTitleLanguage(out var stripped))
            return stripped;

        if (result is TitleLanguage.Unknown && TryResolveStreamTitle(lang, out var fromTitle))
            return fromTitle;

        return result is TitleLanguage.Unknown && reportUnknown ? ReportAndReturnUnknown(lang) : result;
    }

    private static bool TryResolveStreamTitle(string lang, out TitleLanguage language)
    {
        language = TitleLanguage.Unknown;
        try
        {
            // Short prefixes are codes ("No Subs" is not Norwegian), and digits or commas would parse as enum values.
            return StreamTitle().Match(lang) is { Success: true } match
                && match.Groups["lang"].Value.Trim() is { Length: >= 4 } name
                && name.All(c => char.IsLetter(c) || c == ' ')
                && name.TryGetTitleLanguage(out language)
                && language is not TitleLanguage.Main;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static TitleLanguage ReportAndReturnUnknown(string lang)
    {
        // These are known to mean an unknown language: the ISO 639-2 special codes ("und", "zxx", "mul", "mis", "map"),
        // "unk", "x-unk" and "x-other", and the labels some tools write for "not specified" or "no vocals".
        if (!string.IsNullOrWhiteSpace(lang) && !_knownUnknowns.Contains(lang) && _reportedUnknowns.TryAdd(lang, 0))
            OnUnknownLanguage?.Invoke(lang);
        return TitleLanguage.Unknown;
    }

    /// <summary>
    /// Get a user friendly description of a <see cref="TitleLanguage"/>.
    /// </summary>
    /// <param name="lang">Language value.</param>
    /// <returns>The friendly description.</returns>
    public static string GetDescription(this TitleLanguage lang)
        => lang switch
        {
            TitleLanguage.English => "English (Any)",
            TitleLanguage.EnglishAmerican => "English (American)",
            TitleLanguage.EnglishBritish => "English (British)",
            TitleLanguage.EnglishAustralian => "English (Australian)",
            TitleLanguage.EnglishCanadian => "English (Canadian)",
            TitleLanguage.EnglishIndia => "English (India)",
            TitleLanguage.EnglishNewZealand => "English (New Zealand)",
            TitleLanguage.Romaji => "Japanese (Romaji / Transcription)",
            TitleLanguage.Japanese => "Japanese (Kanji)",
            TitleLanguage.FrenchCanadian => "Canadian-French",
            TitleLanguage.BrazilianPortuguese => "Brazilian Portuguese",
            TitleLanguage.Chinese => "Chinese (any)",
            TitleLanguage.ChineseSimplified => "Chinese (Simplified)",
            TitleLanguage.ChineseTraditional => "Chinese (Traditional)",
            TitleLanguage.Pinyin => "Chinese (Pinyin / Transcription)",
            TitleLanguage.MinNanChinese => "Chinese (Min Nan / Hokkien)",
            TitleLanguage.KoreanTranscription => "Korean (Transcription)",
            TitleLanguage.ThaiTranscription => "Thai (Transcription)",
            TitleLanguage.NorwegianBokmal => "Norwegian (Bokmal)",
            TitleLanguage.NorwegianNynorsk => "Norwegian (Nynorsk)",
            TitleLanguage.MiddleEnglish => "Middle English",
            TitleLanguage.ChurchSlavic => "Church Slavic",
            TitleLanguage.NorthNdebele => "North Ndebele",
            TitleLanguage.LowGerman => "Low German",
            TitleLanguage.SouthNdebele => "South Ndebele",
            TitleLanguage.HiriMotu => "Hiri Motu",
            TitleLanguage.SichuanYi => "Sichuan Yi",
            TitleLanguage.EastFrisian => "East Frisian",
            TitleLanguage.KaraKalpak => "Kara-Kalpak",
            _ => lang.ToString(),
        };

    /// <summary>
    /// Get the preferred language-code for a <see cref="TitleLanguage"/>.
    /// </summary>
    /// <param name="lang">Language value.</param>
    /// <returns>The preferred language-code.</returns>
    /// <remarks>This method may be paired with <see cref="GetTitleLanguage(string)"/> for conversion.<br/>
    /// Several DB tables persist the results of this method.</remarks>
    public static string GetString(this TitleLanguage lang)
        => lang switch
        {
            TitleLanguage.Main => "x-main",
            TitleLanguage.None => "none",
            TitleLanguage.English => "en",
            TitleLanguage.Romaji => "x-jat",
            TitleLanguage.Japanese => "ja",
            TitleLanguage.Arabic => "ar",
            TitleLanguage.Bulgarian => "bg",
            TitleLanguage.FrenchCanadian => "fr-CA",
            TitleLanguage.Czech => "cs",
            TitleLanguage.Danish => "da",
            TitleLanguage.German => "de",
            TitleLanguage.Greek => "gr",
            TitleLanguage.Spanish => "es",
            TitleLanguage.Estonian => "et",
            TitleLanguage.Finnish => "fi",
            TitleLanguage.French => "fr",
            TitleLanguage.Galician => "gl",
            TitleLanguage.Hebrew => "he",
            TitleLanguage.Hungarian => "hu",
            TitleLanguage.Italian => "it",
            TitleLanguage.Korean => "ko",
            TitleLanguage.KoreanTranscription => "x-kot",
            TitleLanguage.Lithuanian => "lt",
            TitleLanguage.Mongolian => "mn",
            TitleLanguage.Malaysian => "ms",
            TitleLanguage.Dutch => "nl",
            TitleLanguage.Norwegian => "no",
            TitleLanguage.Polish => "pl",
            TitleLanguage.Portuguese => "pt",
            TitleLanguage.BrazilianPortuguese => "pt-BR",
            TitleLanguage.Romanian => "ro",
            TitleLanguage.Russian => "ru",
            TitleLanguage.Slovak => "sk",
            TitleLanguage.Slovenian => "sl",
            TitleLanguage.Serbian => "sr",
            TitleLanguage.Swedish => "sv",
            TitleLanguage.Thai => "th",
            TitleLanguage.ThaiTranscription => "x-tht",
            TitleLanguage.Turkish => "tr",
            TitleLanguage.Ukrainian => "uk",
            TitleLanguage.Vietnamese => "vi",
            TitleLanguage.Chinese => "zh",
            TitleLanguage.Pinyin => "x-zht",
            TitleLanguage.ChineseSimplified => "zh-hans",
            TitleLanguage.ChineseTraditional => "zh-hant",
            TitleLanguage.MinNanChinese => "nan",
            TitleLanguage.Afrikaans => "af",
            TitleLanguage.Albanian => "sq",
            TitleLanguage.Amharic => "am",
            TitleLanguage.Armenian => "hy",
            TitleLanguage.Azerbaijani => "az",
            TitleLanguage.Basque => "eu",
            TitleLanguage.Belarusian => "be",
            TitleLanguage.Bengali => "bn",
            TitleLanguage.Bosnian => "bs",
            TitleLanguage.Catalan => "ca",
            TitleLanguage.Chichewa => "ny",
            TitleLanguage.Corsican => "co",
            TitleLanguage.Croatian => "hr",
            TitleLanguage.Divehi => "dv",
            TitleLanguage.Esperanto => "eo",
            TitleLanguage.Filipino => "tl",
            TitleLanguage.Fijian => "fj",
            TitleLanguage.Georgian => "ka",
            TitleLanguage.Gujarati => "gu",
            TitleLanguage.HaitianCreole => "ht",
            TitleLanguage.Hausa => "ha",
            TitleLanguage.Hindi => "hi",
            TitleLanguage.Icelandic => "is",
            TitleLanguage.Igbo => "ig",
            TitleLanguage.Indonesian => "id",
            TitleLanguage.Irish => "ga",
            TitleLanguage.Javanese => "jv",
            TitleLanguage.Kannada => "kn",
            TitleLanguage.Kazakh => "kk",
            TitleLanguage.Khmer => "km",
            TitleLanguage.Kurdish => "ku",
            TitleLanguage.Kyrgyz => "ky",
            TitleLanguage.Lao => "lo",
            TitleLanguage.Latin => "la",
            TitleLanguage.Latvian => "lv",
            TitleLanguage.Luxembourgish => "lb",
            TitleLanguage.Macedonian => "mk",
            TitleLanguage.Malagasy => "mg",
            TitleLanguage.Malayalam => "ml",
            TitleLanguage.Maltese => "mt",
            TitleLanguage.Maori => "mi",
            TitleLanguage.Marathi => "mr",
            TitleLanguage.MyanmarBurmese => "my",
            TitleLanguage.Nepali => "ne",
            TitleLanguage.Oriya => "or",
            TitleLanguage.Pashto => "ps",
            TitleLanguage.Persian => "fa",
            TitleLanguage.Punjabi => "pa",
            TitleLanguage.Quechua => "qu",
            TitleLanguage.Samoan => "sm",
            TitleLanguage.ScotsGaelic => "gd",
            TitleLanguage.Sesotho => "st",
            TitleLanguage.Shona => "sn",
            TitleLanguage.Sindhi => "sd",
            TitleLanguage.Sinhala => "si",
            TitleLanguage.Somali => "so",
            TitleLanguage.Swahili => "sw",
            TitleLanguage.Tajik => "tg",
            TitleLanguage.Tamil => "ta",
            TitleLanguage.Tatar => "tt",
            TitleLanguage.Telugu => "te",
            TitleLanguage.Turkmen => "tk",
            TitleLanguage.Uighur => "ug",
            TitleLanguage.Uzbek => "uz",
            TitleLanguage.Urdu => "ur",
            TitleLanguage.Welsh => "cy",
            TitleLanguage.Xhosa => "xh",
            TitleLanguage.Yiddish => "yi",
            TitleLanguage.Yoruba => "yo",
            TitleLanguage.Zulu => "zu",
            TitleLanguage.EnglishAmerican => "en-US",
            TitleLanguage.EnglishBritish => "en-GB",
            TitleLanguage.EnglishAustralian => "en-AU",
            TitleLanguage.EnglishCanadian => "en-CA",
            TitleLanguage.EnglishIndia => "en-IN",
            TitleLanguage.EnglishNewZealand => "en-NZ",
            TitleLanguage.NorwegianBokmal => "nb",
            TitleLanguage.NorwegianNynorsk => "nn",
            TitleLanguage.Faroese => "fo",
            TitleLanguage.Twi => "tw",
            TitleLanguage.Chamorro => "ch",
            TitleLanguage.Nauruan => "na",
            TitleLanguage.Ossetian => "os",
            TitleLanguage.Interlingua => "ia",
            TitleLanguage.Herero => "hz",
            TitleLanguage.Ewe => "ee",
            TitleLanguage.Interlingue => "ie",
            TitleLanguage.Kanuri => "kr",
            TitleLanguage.Ndonga => "ng",
            TitleLanguage.MiddleEnglish => "enm",
            TitleLanguage.ChurchSlavic => "cu",
            TitleLanguage.Ganda => "lg",
            TitleLanguage.Chuvash => "cv",
            TitleLanguage.Aragonese => "an",
            TitleLanguage.Tibetan => "bo",
            TitleLanguage.Ido => "io",
            TitleLanguage.Kalaallisut => "kl",
            TitleLanguage.Limburgish => "li",
            TitleLanguage.NorthNdebele => "nd",
            TitleLanguage.Swati => "ss",
            TitleLanguage.LowGerman => "nds",
            TitleLanguage.Akan => "ak",
            TitleLanguage.Romansh => "rm",
            TitleLanguage.Tongan => "to",
            TitleLanguage.Newari => "new",
            TitleLanguage.Yapese => "yap",
            TitleLanguage.Pali => "pi",
            TitleLanguage.Afar => "aa",
            TitleLanguage.Abkhazian => "ab",
            TitleLanguage.Sanskrit => "sa",
            TitleLanguage.Avaric => "av",
            TitleLanguage.Sango => "sg",
            TitleLanguage.SouthNdebele => "nr",
            TitleLanguage.Navajo => "nv",
            TitleLanguage.Ojibwa => "oj",
            TitleLanguage.Volapuk => "vo",
            TitleLanguage.Tigrinya => "ti",
            TitleLanguage.Oromo => "om",
            TitleLanguage.Komi => "kv",
            TitleLanguage.Occitan => "oc",
            TitleLanguage.Sundanese => "su",
            TitleLanguage.Kuanyama => "kj",
            TitleLanguage.Wolof => "wo",
            TitleLanguage.Kinyarwanda => "rw",
            TitleLanguage.Venda => "ve",
            TitleLanguage.Manx => "gv",
            TitleLanguage.Bislama => "bi",
            TitleLanguage.Cree => "cr",
            TitleLanguage.Frisian => "fy",
            TitleLanguage.HiriMotu => "ho",
            TitleLanguage.Inuktitut => "iu",
            TitleLanguage.Marshallese => "mh",
            TitleLanguage.Zhuang => "za",
            TitleLanguage.Kashmiri => "ks",
            TitleLanguage.Tsonga => "ts",
            TitleLanguage.Dzongkha => "dz",
            TitleLanguage.SichuanYi => "ii",
            TitleLanguage.EastFrisian => "frs",
            TitleLanguage.KaraKalpak => "kaa",
            TitleLanguage.Romany => "rom",
            TitleLanguage.Acehnese => "ace",
            TitleLanguage.Breton => "br",
            _ => "unk",
        };

    /// <summary>
    /// Get the language and country code for a <see cref="TitleLanguage"/>.
    /// </summary>
    /// <param name="lang">Language value.</param>
    public static (string languageCode, string? countryCode) GetLanguageAndCountryCode(this TitleLanguage lang)
        => lang.GetString() is { Length: 5 } l && l[2] == '-' ? (l.Substring(0, 2), l.Substring(3)) : (lang.GetString(), null);

    /// <summary>
    /// Get the text form of a title language.
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    public static string GetString(this TitleType type)
        => type.ToString().ToLowerInvariant();

    /// <summary>
    /// Get the spoken language behind a title language, so a transcription
    /// (romaji, pinyin, …) resolves to the language it transcribes. Every
    /// other language is returned as-is.
    /// </summary>
    /// <param name="language">The title language.</param>
    /// <returns>The spoken language.</returns>
    public static TitleLanguage GetSpokenLanguage(this TitleLanguage language)
        => language switch
        {
            TitleLanguage.Romaji => TitleLanguage.Japanese,
            TitleLanguage.Pinyin => TitleLanguage.Chinese,
            TitleLanguage.KoreanTranscription => TitleLanguage.Korean,
            TitleLanguage.ThaiTranscription => TitleLanguage.Thai,
            _ => language,
        };

    /// <summary>
    /// Convert from a string to a <see cref="TitleType"/>.
    /// </summary>
    /// <param name="name">Name or value.</param>
    /// <returns>The parse <see cref="TitleType"/> or <see cref="TitleType.None"/> if not found.</returns>
    public static TitleType GetTitleType(this string name)
        => name.ToLowerInvariant() switch
        {
            "syn" => TitleType.Synonym,
            "card" => TitleType.TitleCard,
            "kana" => TitleType.KanjiReading,
            "kanareading" => TitleType.KanjiReading,
            _ => Enum.TryParse<TitleType>(name, true, out var type) ? type : TitleType.None,
        };

    /// <summary>
    ///   Country names the BCL's regions do not answer to, as sources such as
    ///   TMDB write them, and their ISO 3166 alpha-2 codes.
    /// </summary>
    private static readonly Dictionary<string, string> _countryNameAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USA"] = "US",
        ["U.S.A."] = "US",
        ["United States of America"] = "US",
        ["America"] = "US",
        ["UK"] = "GB",
        ["England"] = "GB",
        ["Scotland"] = "GB",
        ["Wales"] = "GB",
        ["Northern Ireland"] = "GB",
        ["South Korea"] = "KR",
        ["Republic of Korea"] = "KR",
        ["Korea"] = "KR",
        ["Hong Kong"] = "HK",
        ["Macau"] = "MO",
        ["Macao"] = "MO",
        ["Viet Nam"] = "VN",
        ["People's Republic of China"] = "CN",
        ["Russia"] = "RU",
        ["Taiwan"] = "TW",
    };

    /// <summary>
    ///   Every region name the BCL knows, in English, in the current UI
    ///   language and in its own, with its ISO 3166 alpha-2 code. Built once.
    /// </summary>
    private static readonly Lazy<Dictionary<string, string>> _countryNames = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            RegionInfo region;
            try
            {
                region = new(culture.Name);
            }
            catch (ArgumentException)
            {
                continue;
            }

            foreach (var name in new[] { region.EnglishName, region.DisplayName, region.NativeName })
                if (!string.IsNullOrWhiteSpace(name))
                    names.TryAdd(name.Trim(), region.TwoLetterISORegionName);
        }

        return names;
    });

    /// <summary>
    ///   Finds the ISO 3166 alpha-2 code of a country by its name, as the
    ///   BCL's regions name it in English or natively, or as a few sources
    ///   write it. Case is ignored.
    /// </summary>
    /// <param name="countryName">The country's name, e.g. <c>Japan</c>.</param>
    /// <param name="countryCode">The code, e.g. <c>JP</c>, when found.</param>
    /// <returns><c>true</c> when the name is a known country's.</returns>
    public static bool TryGetCountryCodeFromName(string? countryName, out string countryCode)
    {
        countryCode = string.Empty;
        var name = countryName?.Trim();
        if (string.IsNullOrEmpty(name))
            return false;

        if (_countryNameAliases.TryGetValue(name, out var alias) || _countryNames.Value.TryGetValue(name, out alias))
        {
            countryCode = alias;
            return true;
        }

        return false;
    }

    /// <summary>
    ///   Finds the country a place is in, from free text such as
    ///   <c>Osaka, Osaka Prefecture, Japan</c>: its last comma-separated
    ///   part, without a bracketed tail, as <see cref="TryGetCountryCodeFromName"/>
    ///   reads it.
    /// </summary>
    /// <param name="place">The place, e.g. a person's place of birth.</param>
    /// <param name="countryCode">The ISO 3166 alpha-2 code, e.g. <c>JP</c>, when found.</param>
    /// <returns><c>true</c> when the place ends in a known country.</returns>
    public static bool TryGetCountryCodeFromPlace(string? place, out string countryCode)
    {
        countryCode = string.Empty;
        if (string.IsNullOrWhiteSpace(place))
            return false;

        var country = place[(place.LastIndexOf(',') + 1)..].Trim();
        var bracket = country.IndexOfAny(['(', '[', '（', '【']);
        if (bracket > 0)
            country = country[..bracket].Trim();

        return TryGetCountryCodeFromName(country, out countryCode);
    }

    /// <summary>
    ///   The main language of a country, as a plain language code such as
    ///   <c>ja</c>, by <see cref="FromIso3166ToIso639"/> without its region
    ///   or script, which the country code carries.
    /// </summary>
    /// <param name="countryCode">The ISO 3166 alpha-2 or alpha-3 code.</param>
    /// <returns>The language code, or <c>null</c> when the country is unknown.</returns>
    public static string? GetLanguageCodeFromCountryCode(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return null;

        var code = countryCode.Trim().ToUpperInvariant();
        // The lookup hands back a code it does not know, which for most countries is also their language's.
        var language = code.FromIso3166ToIso639();
        if (language == code && !_countryNames.Value.ContainsValue(code) && !_countryNameAliases.ContainsValue(code))
            return null;

        return language.Split('-')[0].ToLowerInvariant();
    }

    /// <summary>
    ///   An entry's original language from its language and country codes:
    ///   the language the pair names, such as <c>pt-BR</c>, else the one the
    ///   language code names alone.
    /// </summary>
    /// <param name="languageCode">The plain language code, such as <c>pt</c>.</param>
    /// <param name="countryCode">The ISO 3166 two-letter code, such as <c>BR</c>, when known.</param>
    /// <returns>The language, or <c>null</c> without a language code or when the code names none.</returns>
    public static TitleLanguage? GetOriginalLanguage(string? languageCode, string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
            return null;

        var language = languageCode.Trim();
        if (!string.IsNullOrWhiteSpace(countryCode) && $"{language}-{countryCode.Trim()}".TryGetTitleLanguage(out var regional))
            return regional;

        return language.TryGetTitleLanguage(out var plain) ? plain : null;
    }

    /// <summary>
    /// Convert from an ISO3166 Alpha-2 or Alpha-3 country code to an ISO639-1
    /// language code.
    /// </summary>
    /// <remarks>
    /// This conversion list was compiled using
    /// https://github.com/annexare/Countries as a base, since it was the most
    /// complete library i could find that contained some kind of mapping
    /// between countries and languages, and with some minor modifications
    /// afterwards.
    /// </remarks>
    /// <param name="countryCode">Alpha-2 or Alpha-3 country code.</param>
    /// <returns></returns>
    public static string FromIso3166ToIso639(this string? countryCode)
        => countryCode?.ToUpper() switch
        {
            "AD" or "AND" => "CA",
            "AE" or "ARE" => "AR",
            "AF" or "AFG" => "PS",
            "AG" or "ATG" => "EN",
            "AI" or "AIA" => "EN",
            "AL" or "ALB" => "SQ",
            "AM" or "ARM" => "HY",
            "AO" or "AGO" => "PT",
            "AQ" or "ATA" => "EN",
            "AR" or "ARG" => "ES",
            "AS" or "ASM" => "EN",
            "AT" or "AUT" => "DE",
            "AU" or "AUS" => "EN-AU",
            "AW" or "ABW" => "NL",
            "AX" or "ALA" => "SV",
            "AZ" or "AZE" => "AZ",
            "BA" or "BIH" => "BS",
            "BB" or "BRB" => "EN",
            "BD" or "BGD" => "BN",
            "BE" or "BEL" => "NL",
            "BF" or "BFA" => "FR",
            "BG" or "BGR" => "BG",
            "BH" or "BHR" => "AR",
            "BI" or "BDI" => "FR",
            "BJ" or "BEN" => "FR",
            "BL" or "BLM" => "FR",
            "BM" or "BMU" => "EN",
            "BN" or "BRN" => "MS",
            "BO" or "BOL" => "ES",
            "BQ" or "BES" => "NL",
            "BR" or "BRA" => "PT-BR",
            "BS" or "BHS" => "EN",
            "BT" or "BTN" => "DZ",
            "BV" or "BVT" => "NO",
            "BW" or "BWA" => "EN",
            "BY" or "BLR" => "BE",
            "BZ" or "BLZ" => "EN",
            "CA" or "CAN" => "EN-CA",
            "CC" or "CCK" => "EN",
            "CD" or "COD" => "FR",
            "CF" or "CAF" => "FR",
            "CG" or "COG" => "FR",
            "CH" or "CHE" => "DE",
            "CI" or "CIV" => "FR",
            "CK" or "COK" => "EN",
            "CL" or "CHL" => "ES",
            "CM" or "CMR" => "EN",
            "CN" or "CHN" => "ZH-HANS",
            "CO" or "COL" => "ES",
            "CR" or "CRI" => "ES",
            "CU" or "CUB" => "ES",
            "CV" or "CPV" => "PT",
            "CW" or "CUW" => "NL",
            "CX" or "CXR" => "EN",
            "CY" or "CYP" => "EL",
            "CZ" or "CZE" => "CS",
            "DE" or "DEU" => "DE",
            "DJ" or "DJI" => "FR",
            "DK" or "DNK" => "DA",
            "DM" or "DMA" => "EN",
            "DO" or "DOM" => "ES",
            "DZ" or "DZA" => "AR",
            "EC" or "ECU" => "ES",
            "EE" or "EST" => "ET",
            "EG" or "EGY" => "AR",
            "EH" or "ESH" => "ES",
            "ER" or "ERI" => "TI",
            "ES" or "ESP" => "ES",
            "ET" or "ETH" => "AM",
            "FI" or "FIN" => "FI",
            "FJ" or "FJI" => "EN",
            "FK" or "FLK" => "EN",
            "FM" or "FSM" => "EN",
            "FO" or "FRO" => "FO",
            "FR" or "FRA" => "FR",
            "GA" or "GAB" => "FR",
            "GB" or "GBR" => "EN-GB",
            "GD" or "GRD" => "EN",
            "GE" or "GEO" => "KA",
            "GF" or "GUF" => "FR",
            "GG" or "GGY" => "EN",
            "GH" or "GHA" => "EN",
            "GI" or "GIB" => "EN",
            "GL" or "GRL" => "KL",
            "GM" or "GMB" => "EN",
            "GN" or "GIN" => "FR",
            "GP" or "GLP" => "FR",
            "GQ" or "GNQ" => "ES",
            "GR" or "GRC" => "EL",
            "GS" or "SGS" => "EN",
            "GT" or "GTM" => "ES",
            "GU" or "GUM" => "EN",
            "GW" or "GNB" => "PT",
            "GY" or "GUY" => "EN",
            "HK" or "HKG" => "ZH-HANT",
            "HM" or "HMD" => "EN",
            "HN" or "HND" => "ES",
            "HR" or "HRV" => "HR",
            "HT" or "HTI" => "FR",
            "HU" or "HUN" => "HU",
            "ID" or "IDN" => "ID",
            "IE" or "IRL" => "GA",
            "IL" or "ISR" => "HE",
            "IM" or "IMN" => "EN",
            "IN" or "IND" => "EN-IN",
            "IO" or "IOT" => "EN",
            "IQ" or "IRQ" => "AR",
            "IR" or "IRN" => "FA",
            "IS" or "ISL" => "IS",
            "IT" or "ITA" => "IT",
            "JE" or "JEY" => "EN",
            "JM" or "JAM" => "EN",
            "JO" or "JOR" => "AR",
            "JP" or "JPN" => "JA",
            "KE" or "KEN" => "EN",
            "KG" or "KGZ" => "KY",
            "KH" or "KHM" => "KM",
            "KI" or "KIR" => "EN",
            "KM" or "COM" => "AR",
            "KN" or "KNA" => "EN",
            "KP" or "PRK" => "KO",
            "KR" or "KOR" => "KO",
            "KW" or "KWT" => "AR",
            "KY" or "CYM" => "EN",
            "KZ" or "KAZ" => "KK",
            "LA" or "LAO" => "LO",
            "LB" or "LBN" => "AR",
            "LC" or "LCA" => "EN",
            "LI" or "LIE" => "DE",
            "LK" or "LKA" => "SI",
            "LR" or "LBR" => "EN",
            "LS" or "LSO" => "EN",
            "LT" or "LTU" => "LT",
            "LU" or "LUX" => "FR",
            "LV" or "LVA" => "LV",
            "LY" or "LBY" => "AR",
            "MA" or "MAR" => "AR",
            "MC" or "MCO" => "FR",
            "MD" or "MDA" => "RO",
            "ME" or "MNE" => "SR",
            "MF" or "MAF" => "EN",
            "MG" or "MDG" => "FR",
            "MH" or "MHL" => "EN",
            "MK" or "MKD" => "MK",
            "ML" or "MLI" => "FR",
            "MM" or "MMR" => "MY",
            "MN" or "MNG" => "MN",
            "MO" or "MAC" => "ZH",
            "MP" or "MNP" => "EN",
            "MQ" or "MTQ" => "FR",
            "MR" or "MRT" => "AR",
            "MS" or "MSR" => "EN",
            "MT" or "MLT" => "MT",
            "MU" or "MUS" => "EN",
            "MV" or "MDV" => "DV",
            "MW" or "MWI" => "EN",
            "MX" or "MEX" => "ES",
            "MY" or "MYS" => "MS",
            "MZ" or "MOZ" => "PT",
            "NA" or "NAM" => "EN",
            "NC" or "NCL" => "FR",
            "NE" or "NER" => "FR",
            "NF" or "NFK" => "EN",
            "NG" or "NGA" => "EN",
            "NI" or "NIC" => "ES",
            "NL" or "NLD" => "NL",
            "NO" or "NOR" => "NO",
            "NP" or "NPL" => "NE",
            "NR" or "NRU" => "EN",
            "NU" or "NIU" => "EN",
            "NZ" or "NZL" => "EN-NZ",
            "OM" or "OMN" => "AR",
            "PA" or "PAN" => "ES",
            "PE" or "PER" => "ES",
            "PF" or "PYF" => "FR",
            "PG" or "PNG" => "EN",
            "PH" or "PHL" => "EN",
            "PK" or "PAK" => "EN",
            "PL" or "POL" => "PL",
            "PM" or "SPM" => "FR",
            "PN" or "PCN" => "EN",
            "PR" or "PRI" => "ES",
            "PS" or "PSE" => "AR",
            "PT" or "PRT" => "PT",
            "PW" or "PLW" => "EN",
            "PY" or "PRY" => "ES",
            "QA" or "QAT" => "AR",
            "RE" or "REU" => "FR",
            "RO" or "ROU" => "RO",
            "RS" or "SRB" => "SR",
            "RU" or "RUS" => "RU",
            "RW" or "RWA" => "RW",
            "SA" or "SAU" => "AR",
            "SB" or "SLB" => "EN",
            "SC" or "SYC" => "FR",
            "SD" or "SDN" => "AR",
            "SE" or "SWE" => "SV",
            "SG" or "SGP" => "EN",
            "SH" or "SHN" => "EN",
            "SI" or "SVN" => "SL",
            "SJ" or "SJM" => "NO",
            "SK" or "SVK" => "SK",
            "SL" or "SLE" => "EN",
            "SM" or "SMR" => "IT",
            "SN" or "SEN" => "FR",
            "SO" or "SOM" => "SO",
            "SR" or "SUR" => "NL",
            "SS" or "SSD" => "EN",
            "ST" or "STP" => "PT",
            "SV" or "SLV" => "ES",
            "SX" or "SXM" => "NL",
            "SY" or "SYR" => "AR",
            "SZ" or "SWZ" => "EN",
            "TC" or "TCA" => "EN",
            "TD" or "TCD" => "FR",
            "TF" or "ATF" => "FR",
            "TG" or "TGO" => "FR",
            "TH" or "THA" => "TH",
            "TJ" or "TJK" => "TG",
            "TK" or "TKL" => "EN",
            "TL" or "TLS" => "PT",
            "TM" or "TKM" => "TK",
            "TN" or "TUN" => "AR",
            "TO" or "TON" => "EN",
            "TR" or "TUR" => "TR",
            "TT" or "TTO" => "EN",
            "TV" or "TUV" => "EN",
            "TW" or "TWN" => "ZH-HANT",
            "TZ" or "TZA" => "SW",
            "UA" or "UKR" => "UK",
            "UG" or "UGA" => "EN",
            "UM" or "UMI" => "EN",
            "US" or "USA" => "EN-US",
            "UY" or "URY" => "ES",
            "UZ" or "UZB" => "UZ",
            "VA" or "VAT" => "IT",
            "VC" or "VCT" => "EN",
            "VE" or "VEN" => "ES",
            "VG" or "VGB" => "EN",
            "VI" or "VIR" => "EN",
            "VN" or "VNM" => "VI",
            "VU" or "VUT" => "BI",
            "WF" or "WLF" => "FR",
            "WS" or "WSM" => "SM",
            "XK" or "XKX" => "SQ",
            "YE" or "YEM" => "AR",
            "YT" or "MYT" => "FR",
            "ZA" or "ZAF" => "AF",
            "ZM" or "ZMB" => "EN",
            "ZW" or "ZWE" => "EN",
            _ => countryCode?.ToUpper() ?? "UNK",
        };
}
