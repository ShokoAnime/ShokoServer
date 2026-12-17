using Shoko.Server.Databases;
using Xunit;

namespace Shoko.Tests.Databases;

/// <summary>
/// Checks which MySQL and MariaDB servers the schema steps refuse to run on.
/// </summary>
public class MySQLServerVersionTests
{
    [Theory]
    [InlineData("10.5.13-MariaDB-1:10.5.13+maria~focal")]
    [InlineData("5.5.5-10.5.13-MariaDB")]
    [InlineData("5.7.44")]
    [InlineData("8.0.3-rc-log")]
    public void Refuses_OldServers(string serverVersion)
        => Assert.NotNull(MySQL.GetUnsupportedServerReason(serverVersion));

    [Theory]
    [InlineData("10.6.0-MariaDB")]
    [InlineData("5.5.5-11.4.4-MariaDB-ubu2404")]
    [InlineData("8.0.4")]
    [InlineData("8.4.3")]
    [InlineData("9.1.0")]
    public void Accepts_SupportedServers(string serverVersion)
        => Assert.Null(MySQL.GetUnsupportedServerReason(serverVersion));
}
