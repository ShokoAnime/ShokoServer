using System;
using System.Linq;
using Newtonsoft.Json;
using Shoko.Abstractions.Filtering.Expressions.Containers;
using Shoko.Abstractions.Filtering.Expressions.Converters;
using Shoko.Abstractions.Metadata.Enums;

namespace Shoko.Abstractions.Filtering.Expressions.Info;

/// <summary>
/// This condition passes if the filterable has a character with the specified appearance.
/// </summary>
public class HasCharacterWithAppearanceExpression : FilterExpression<bool>, IWithStringParameter, IWithSecondStringParameter
{
    /// <inheritdoc/>
    public HasCharacterWithAppearanceExpression(string characterID, CastRoleType appearance)
        => (CharacterID, Appearance) = (characterID, appearance);

    /// <inheritdoc/>
    public HasCharacterWithAppearanceExpression() { }

    /// <summary>
    /// The AniDB ID of the character to look for, kept as the parameter.
    /// </summary>
    public string? CharacterID { get; set; }

    /// <summary>
    /// How the character has to appear, kept as the second parameter, or <c>null</c> when it is not set.
    /// </summary>
    [JsonConverter(typeof(LenientEnumNewtonsoftJsonConverter))]
    public CastRoleType? Appearance { get; set; }

    /// <inheritdoc/>
    public override bool IsApplicable => CharacterID is not null && Appearance is not null;

    /// <inheritdoc/>
    public override string HelpDescription => "This condition passes if the series or group has a character with the specified appearance.";

    /// <inheritdoc/>
    public override string HelpParameterName => "AniDB Character ID";

    /// <inheritdoc/>
    public override string HelpSecondParameterName => "Appearance";

    /// <summary>
    /// The appearances to pick from, main characters first. <see cref="CastRoleType.None"/>
    /// is left out, as it only marks an appearance AniDB did not classify.
    /// </summary>
    public override string[] HelpPossibleSecondParameters
        => Enum.GetValues<CastRoleType>().Where(x => x is not CastRoleType.None).Select(x => x.ToString()).ToArray();

    string? IWithStringParameter.Parameter
    {
        get => CharacterID;
        set => CharacterID = value;
    }

    string? IWithSecondStringParameter.SecondParameter
    {
        get => Appearance?.ToString();
        set => Appearance = value is null ? null : Enum.Parse<CastRoleType>(value, ignoreCase: true);
    }

    /// <inheritdoc/>
    public override bool Evaluate(IFilterableInfo filterable, IFilterableUserInfo? userInfo, DateTime? time)
    {
        return CharacterID is not null && Appearance is { } appearance && filterable.CharacterAppearances.TryGetValue(appearance, out var appearances) && appearances.Contains(CharacterID);
    }

    /// <inheritdoc cref="Equals(object)"/>
    protected bool Equals(HasCharacterWithAppearanceExpression other)
    {
        return base.Equals(other) && CharacterID == other.CharacterID && Appearance == other.Appearance;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        if (obj is null)
            return false;

        if (ReferenceEquals(this, obj))
            return true;

        if (obj.GetType() != GetType())
            return false;

        return Equals((HasCharacterWithAppearanceExpression)obj);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HashCode.Combine(base.GetHashCode(), CharacterID, Appearance);
    }
}
