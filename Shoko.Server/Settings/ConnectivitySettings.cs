using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Server.Settings;

public class ConnectivitySettings
{
    /// <summary>
    /// Whether the WAN availability is checked against the monitor
    /// definitions. When off, no request is made and a local gateway is
    /// reported as partial internet access, so jobs needing the network run
    /// whether or not the internet is reachable.
    /// </summary>
    [Display(Name = "Is WAN Connectivity Check Enabled")]
    [DefaultValue(true)]
    [EnvironmentVariable("SHOKO_CONNECTIVITY_WAN_CHECK_ENABLED")]
    public bool IsWanConnectivityCheckEnabled { get; set; } = true;

    /// <summary>
    /// The list of connectivity monitor definitions used for WAN availability checks.
    /// When <c>null</c> or empty, the built-in defaults are used.
    /// </summary>
    [List(ListType = DisplayListType.ComplexInline)]
    public List<ConnectivityMonitorDefinition>? MonitorDefinitions { get; set; }
}
