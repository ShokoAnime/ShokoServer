using Shoko.Server.Databases;
using Xunit;

namespace Shoko.Tests.Databases;

/// <summary>
/// Checks which SQL Server servers and databases the schema steps refuse to run on.
/// </summary>
public class SQLServerServerVersionTests
{
    [Theory]
    [InlineData(13, 3, 130)] // SQL Server 2016
    [InlineData(15, 3, 120)] // SQL Server 2019 with a database kept at 2014's level
    [InlineData(12, 5, 120)] // Azure SQL Database at 2014's level
    public void Refuses_OldServersAndDatabases(int majorVersion, int engineEdition, int compatibilityLevel)
        => Assert.NotNull(SQLServer.GetUnsupportedServerReason(majorVersion, engineEdition, compatibilityLevel, "ShokoServer"));

    [Theory]
    [InlineData(14, 3, 140)] // SQL Server 2017
    [InlineData(16, 2, 130)] // SQL Server 2022 with a database at 2016's level
    [InlineData(12, 5, 160)] // Azure SQL Database
    [InlineData(16, 8, 160)] // Azure SQL Managed Instance
    public void Accepts_SupportedServersAndDatabases(int majorVersion, int engineEdition, int compatibilityLevel)
        => Assert.Null(SQLServer.GetUnsupportedServerReason(majorVersion, engineEdition, compatibilityLevel, "ShokoServer"));
}
