using System.Collections.Generic;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Server.Settings;

public class ConnectivitySettings
{
    /// <summary>
    /// The list of connectivity monitor definitions used for WAN availability checks.
    /// Empty or <c>null</c>, the default, means the server makes no WAN requests
    /// for its verdict: it reads the local interfaces only. An admin who wants a
    /// WAN verdict adds monitors of their own.
    /// </summary>
    [List(ListType = DisplayListType.ComplexInline)]
    public List<ConnectivityMonitorDefinition>? MonitorDefinitions { get; set; }
}
