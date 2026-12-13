using System;
using System.Collections.Generic;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Stub;
using Shoko.Abstractions.Metadata.Text;
using Shoko.Server.Repositories.Cached.Metadata.Text;
using Shoko.Server.Services;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
/// Covers the title an entry is sorted by: which stored sort title wins for the entry's preferred
/// title, the one made from that title when there is none, the user's own typed one, and that a
/// sort title is never preferred as a name.
/// </summary>
public class SortTitleTests
{
    #region Helpers

    private static readonly MetadataGuid _series = new(TestSources.Plugin, MetadataEntityType.Series, "sort-1");

    private static MetadataTextManager Manager()
        => TestTextManager.Build(new MetadataTextStore(new TextCache(), new CacheOnlyRowWriter()));

    private static TitleStub English(string value)
        => new() { Source = TestSources.Plugin, Value = value, Language = TitleLanguage.English, LanguageCode = "en", Type = TitleType.Main };

    private static ITitle AddSort(MetadataTextManager manager, string value, TitleLanguage language, string code, TextPreference preference = TextPreference.None)
        => (ITitle)manager.AddText(_series, new TextData
        {
            Kind = TextKind.Title,
            Value = value,
            Language = language,
            LanguageCode = code,
            TitleType = TitleType.Sort,
            Preference = preference,
        });

    /// <summary>
    /// An entry called by one title, sorted through the manager.
    /// </summary>
    private sealed class Entry(MetadataTextManager manager, ITitle preferred) : IMetadata, IWithTitles
    {
        public MetadataGuid ID => _series;

        public string Title => preferred.Value;

        public ITitle DefaultTitle => preferred;

        public ITitle? PreferredTitle => preferred;

        public ITitle SortTitle => manager.GetSortTitle(this);

        public IReadOnlyList<ITitle> Titles => [preferred];

        public string? OriginalLanguageCode => null;

        public string? OriginalCountryCode => null;

        public TitleLanguage? OriginalLanguage => null;

        public ITitle? OriginalTitle => null;
    }

    #endregion

    [Fact]
    public void ASortTitleInThePreferredTitlesLanguageBeatsOneInNoKnownLanguage()
    {
        var manager = Manager();
        var entry = new Entry(manager, English("The Show"));
        AddSort(manager, "German", TitleLanguage.German, "de");
        AddSort(manager, "Unknown", TitleLanguage.Unknown, "unk");
        Assert.Equal("Unknown", entry.SortTitle.Value);

        AddSort(manager, "English", TitleLanguage.English, "en");
        Assert.Equal("English", entry.SortTitle.Value);
    }

    [Fact]
    public void APreferredSortTitleWinsATieAndTheLowestIDAfterThat()
    {
        var manager = Manager();
        var entry = new Entry(manager, English("The Show"));
        AddSort(manager, "First", TitleLanguage.Unknown, "unk");
        var picked = AddSort(manager, "Second", TitleLanguage.Unknown, "unk", TextPreference.Overall);
        Assert.Equal("Second", entry.SortTitle.Value);

        // A sort title preferred overall still never names the entry.
        Assert.Null(manager.GetPreferredTitle(_series));

        manager.UnsetPreferredText(picked);
        Assert.Equal("First", entry.SortTitle.Value);
    }

    [Fact]
    public void WithoutASortTitleOneIsMadeFromThePreferredTitle()
    {
        var sortTitle = new Entry(Manager(), English("The Show")).SortTitle;

        Assert.Equal(
            (TitleType.Sort, true, "Show", TitleLanguage.English, (int?)null),
            (sortTitle.Type, sortTitle.IsSynthesized, sortTitle.Value, sortTitle.Language, sortTitle.ID)
        );
    }

    [Fact]
    public void AUsersTypedSortTitleIsChangedInPlaceAndRemovedWhenBlank()
    {
        var manager = Manager();
        var entry = new Entry(manager, English("The Show"));

        Assert.True(manager.SetCustomSortTitle(_series, "Typed"));
        var id = entry.SortTitle.ID;
        Assert.False(manager.SetCustomSortTitle(_series, "Typed"));
        Assert.True(manager.SetCustomSortTitle(_series, "Retyped"));
        Assert.Equal(("Retyped", id), (entry.SortTitle.Value, entry.SortTitle.ID));

        Assert.True(manager.SetCustomSortTitle(_series, "  "));
        Assert.True(entry.SortTitle.IsSynthesized);
    }

    [Fact]
    public void ASortTitleCannotBePreferredAsTheEntrysName()
    {
        var manager = Manager();
        var sortTitle = AddSort(manager, "Sorted", TitleLanguage.English, "en");

        Assert.Throws<ArgumentException>(() => manager.SetPreferredTitle(_series, sortTitle));
    }
}
