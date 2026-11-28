using System;
using Shoko.Server.Extensions;
using Xunit;

namespace Shoko.Tests.Extensions;

/// <summary>
/// Covers how timestamps move between the database's local and UTC columns and
/// the UTC the abstractions promise.
/// </summary>
public class DateTimeKindsTests
{
    private static readonly DateTime _wallClock = new(2026, 7, 14, 18, 30, 0);

    private static DateTime LocalToUtc(DateTime value)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeZoneInfo.Local);

    private static DateTime UtcToLocal(DateTime value)
        => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeZoneInfo.Local);

    #region From a local column

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    public void FromALocalColumn_AKindlessOrLocalValueIsReadAsLocal(DateTimeKind kind)
    {
        var value = DateTime.SpecifyKind(_wallClock, kind).FromLocalColumn();

        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(LocalToUtc(_wallClock), value);
    }

    [Fact]
    public void FromALocalColumn_AUtcValueIsKept()
    {
        var value = DateTime.SpecifyKind(_wallClock, DateTimeKind.Utc).FromLocalColumn();

        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(_wallClock, value);
    }

    #endregion

    #region From a UTC column

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void FromAUtcColumn_AKindlessOrUtcValueIsReadAsUtc(DateTimeKind kind)
    {
        var value = DateTime.SpecifyKind(_wallClock, kind).FromUtcColumn();

        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(_wallClock, value);
    }

    [Fact]
    public void FromAUtcColumn_ALocalValueIsConverted()
    {
        var value = DateTime.SpecifyKind(_wallClock, DateTimeKind.Local).FromUtcColumn();

        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(LocalToUtc(_wallClock), value);
    }

    #endregion

    #region To a local column

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void ToALocalColumn_AKindlessOrUtcValueIsReadAsUtc(DateTimeKind kind)
    {
        var value = DateTime.SpecifyKind(_wallClock, kind).ToLocalColumn();

        Assert.Equal(DateTimeKind.Local, value.Kind);
        Assert.Equal(UtcToLocal(_wallClock), value);
    }

    [Fact]
    public void ToALocalColumn_ALocalValueIsKept()
    {
        var value = DateTime.SpecifyKind(_wallClock, DateTimeKind.Local).ToLocalColumn();

        Assert.Equal(DateTimeKind.Local, value.Kind);
        Assert.Equal(_wallClock, value);
    }

    [Fact]
    public void ALocalValue_RoundTripsThroughTheAbstractions()
    {
        var stored = DateTime.SpecifyKind(_wallClock, DateTimeKind.Unspecified);

        Assert.Equal(stored, stored.FromLocalColumn().ToLocalColumn());
    }

    #endregion

    #region Nullable

    [Fact]
    public void ANull_StaysNullEveryWay()
    {
        DateTime? value = null;

        Assert.Null(value.FromLocalColumn());
        Assert.Null(value.FromUtcColumn());
        Assert.Null(value.ToLocalColumn());
    }

    [Fact]
    public void AValue_IsConvertedAsItsNonNullableSelf()
    {
        DateTime? value = DateTime.SpecifyKind(_wallClock, DateTimeKind.Unspecified);

        Assert.Equal(value.Value.FromLocalColumn(), value.FromLocalColumn());
        Assert.Equal(DateTimeKind.Utc, value.FromLocalColumn()?.Kind);
        Assert.Equal(value.Value.FromUtcColumn(), value.FromUtcColumn());
        Assert.Equal(DateTimeKind.Utc, value.FromUtcColumn()?.Kind);
        Assert.Equal(value.Value.ToLocalColumn(), value.ToLocalColumn());
        Assert.Equal(DateTimeKind.Local, value.ToLocalColumn()?.Kind);
    }

    #endregion
}
