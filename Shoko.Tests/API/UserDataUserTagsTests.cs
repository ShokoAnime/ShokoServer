using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using Shoko.Server.API.Resolvers;
using Shoko.Server.API.v3.Models.Shoko;
using Xunit;

namespace Shoko.Tests.API;

/// <summary>
/// Covers the user data bodies of files, episodes, series and groups taking a left out or <c>null</c> <c>UserTags</c> as empty.
/// </summary>
public class UserDataUserTagsTests
{
    // The settings the API reads bodies with.
    private static readonly JsonSerializerSettings _apiSettings = new()
    {
        ContractResolver = new ApiContractResolver(),
        NullValueHandling = NullValueHandling.Include,
        DefaultValueHandling = DefaultValueHandling.Populate,
    };

    // Left out, the tags keep their empty initializer; sent as null, they pass validation and are saved as empty.
    public static TheoryData<string> Bodies => ["{}", """{"UserTags":null}"""];

    private static void AssertEmptyAndValid(object body, IReadOnlyList<string>? userTags)
    {
        Assert.Empty(userTags ?? []);
        Assert.True(Validator.TryValidateObject(body, new ValidationContext(body), null, validateAllProperties: true));
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void AFileBodyWithoutTagsHasNone(string json)
    {
        var body = JsonConvert.DeserializeObject<File.FileUserData>(json, _apiSettings)!;
        AssertEmptyAndValid(body, body.UserTags);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void AnEpisodeBodyWithoutTagsHasNone(string json)
    {
        var body = JsonConvert.DeserializeObject<Episode.EpisodeUserData>(json, _apiSettings)!;
        AssertEmptyAndValid(body, body.UserTags);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void ASeriesBodyWithoutTagsHasNone(string json)
    {
        var body = JsonConvert.DeserializeObject<Series.SeriesUserData>(json, _apiSettings)!;
        AssertEmptyAndValid(body, body.UserTags);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void AGroupBodyWithoutTagsHasNone(string json)
    {
        var body = JsonConvert.DeserializeObject<Group.GroupUserData>(json, _apiSettings)!;
        AssertEmptyAndValid(body, body.UserTags);
    }
}
