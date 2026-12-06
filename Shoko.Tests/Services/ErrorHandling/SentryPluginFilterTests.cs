using System;
using System.Collections.Generic;
using Shoko.Server.Services.ErrorHandling;
using Xunit;

namespace Shoko.Tests.Services.ErrorHandling;

/// <summary>
///   Which failures reach Sentry by where they were thrown: the server, its
///   dependencies and first-party plugins are reported, third-party plugins
///   are not, and the runtime's own frames never decide.
/// </summary>
public class SentryPluginFilterTests
{
    private static readonly Guid ThirdParty = Guid.Parse("0f8a1c2e-1111-2222-3333-444455556666");

    private static readonly Guid Tmdb = Guid.Parse("85d0c34f-240f-4da3-8512-d0b45118a9f4");

    [Fact]
    public void AThirdPartyPluginThrowingThroughTheRuntime_IsNotReported()
        => Assert.False(SentryInit.DecideFromFrames([("System.Linq", null), ("CulturedRenamer", ThirdParty), ("Shoko.Server", null)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void AFirstPartyPluginsOwnDependency_IsReported()
        => Assert.True(SentryInit.DecideFromFrames([("System.Net.Http", null), ("TMDbLib", Tmdb), ("Shoko.Plugin.Tmdb", Tmdb)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void TheServerCallingAThirdPartyPlugin_IsReported()
        => Assert.True(SentryInit.DecideFromFrames([("System.Private.CoreLib", null), ("Shoko.Server", null), ("ShokoRelay", ThirdParty)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void AServerDependency_IsReportedUntilAPluginFrameDecides()
    {
        Assert.True(SentryInit.DecideFromFrames([("NHibernate", null), ("Shoko.Server", null)], SentryInit.FirstPartyPluginIDs));
        Assert.False(SentryInit.DecideFromFrames([("Newtonsoft.Json", null), ("ShokoRelay", ThirdParty)], SentryInit.FirstPartyPluginIDs));
        Assert.True(SentryInit.DecideFromFrames([("NHibernate", null)], SentryInit.FirstPartyPluginIDs));
    }

    [Fact]
    public void AnEmptyPluginList_ReportsEveryPlugin()
        => Assert.True(SentryInit.DecideFromFrames([("System.Linq", null), ("CulturedRenamer", ThirdParty)], new HashSet<Guid>()));

    [Fact]
    public void OnlyRuntimeFrames_DecideNothing()
        => Assert.Null(SentryInit.DecideFromFrames([("System.Private.CoreLib", null), ("Microsoft.AspNetCore.Mvc.Core", null)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void ALoggerOfAThirdPartyPluginsAssembly_IsNotReported()
        => Assert.False(SentryInit.DecideFromLogger("Kotoha.Plugin.Shoko.Shaping.ResolverErrors", [("Kotoha.Plugin.Shoko", ThirdParty), ("Shoko.Plugin.Tmdb", Tmdb)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void ALoggerOfAFirstPartyPluginsAssembly_IsReported()
        => Assert.True(SentryInit.DecideFromLogger("Shoko.Plugin.Tmdb.Services.TmdbClient", [("Shoko.Plugin.Tmdb", Tmdb), ("Shoko.Plugin", ThirdParty)], SentryInit.FirstPartyPluginIDs));

    [Fact]
    public void ALoggerNamingNoPluginAssembly_DecidesNothing()
    {
        Assert.Null(SentryInit.DecideFromLogger("Shoko.Server.Services.VideoRelocationService", [("Kotoha.Plugin.Shoko", ThirdParty)], SentryInit.FirstPartyPluginIDs));
        Assert.Null(SentryInit.DecideFromLogger("Kotoha.Plugin.ShokoExtra", [("Kotoha.Plugin.Shoko", ThirdParty)], SentryInit.FirstPartyPluginIDs));
        Assert.Null(SentryInit.DecideFromLogger(null, [("Kotoha.Plugin.Shoko", ThirdParty)], SentryInit.FirstPartyPluginIDs));
    }

    [Fact]
    public void AFailureThrownByTheServersOwnCode_IsReported()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("from the tests");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Assert.True(SentryInit.ThrownByReportedCode(new AggregateException(thrown), SentryInit.FirstPartyPluginIDs));
    }
}
