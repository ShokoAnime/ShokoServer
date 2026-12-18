using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Namotion.Reflection;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Services.Configuration;
using Xunit;

namespace Shoko.Tests.Services.Configuration;

/// <summary>
///   Coverage for reading a configuration still being edited: an empty
///   metadata identifier is one not picked yet, while saving still refuses it.
/// </summary>
[Collection(ConfigurationSchemaCollection.Name)]
public class ConfigurationDraftReadingTests
{
    [Theory]
    [InlineData(typeof(NewtonsoftDraftConfiguration))]
    [InlineData(typeof(SystemTextJsonDraftConfiguration))]
    public void Deserialize_ReadsAnEmptyIdentifierAsNotPicked(Type type)
    {
        var (service, info) = Create(type);

        var config = (IDraftConfiguration)service.Deserialize(info, """{"Picked":"","Rows":[{"Name":"a","Group":""},{"Name":"b","Group":"anidb://release-group/1"}]}""");

        Assert.Null(config.Picked);
        Assert.Equal([null, MetadataGuid.Parse("anidb://release-group/1")], config.GetRowGroups());
    }

    [Theory]
    [InlineData(typeof(NewtonsoftDraftConfiguration))]
    [InlineData(typeof(SystemTextJsonDraftConfiguration))]
    public void Deserialize_NamesThePathOfWhatItCanNotRead(Type type)
    {
        var (service, info) = Create(type);

        var ex = Assert.Throws<ConfigurationValidationException>(() => service.Deserialize(info, """{"Rows":[{"Name":"a","Group":"nope"}]}"""));

        Assert.Equal("Rows[0].Group", Assert.Single(ex.ValidationErrors).Key);
    }

    [Theory]
    [InlineData(typeof(NewtonsoftDraftConfiguration))]
    [InlineData(typeof(SystemTextJsonDraftConfiguration))]
    public void Validate_StillRefusesAnEmptyIdentifier(Type type)
    {
        var (service, info) = Create(type);

        var errors = service.Validate(info, """{"Rows":[{"Name":"a","Group":""}]}""");

        Assert.Equal("Rows[0].Group", Assert.Single(errors).Key);
    }

    private static (ConfigurationService Service, ConfigurationInfo Info) Create(Type type)
    {
        var applicationPaths = new Mock<IApplicationPaths>();
        applicationPaths.SetupGet(x => x.DataPath).Returns(Path.GetTempPath());
        applicationPaths.SetupGet(x => x.ConfigurationsPath).Returns(Path.GetTempPath());
        var service = new ConfigurationService(NullLoggerFactory.Instance, applicationPaths.Object, Mock.Of<IPluginManager>());
        var info = new ConfigurationInfo(service)
        {
            ID = Guid.NewGuid(),
            Path = null,
            Name = "Draft",
            Description = string.Empty,
            HasCustomActions = false,
            HasCustomNewFactory = false,
            HasCustomValidation = false,
            HasCustomSave = false,
            HasCustomLoad = false,
            HasLiveEdit = false,
            Type = type,
            ContextualType = type.ToContextualType(),
            Schema = TestSchemaGenerator.Create().GetSchemaForType(type).Schema,
            PluginInfo = null!,
        };
        return (service, info);
    }

    public interface IDraftConfiguration
    {
        MetadataGuid? Picked { get; }

        IEnumerable<MetadataGuid?> GetRowGroups();
    }

    public class NewtonsoftDraftConfiguration : INewtonsoftJsonConfiguration, IDraftConfiguration
    {
        public MetadataGuid? Picked { get; set; }

        public List<Row> Rows { get; set; } = [];

        public IEnumerable<MetadataGuid?> GetRowGroups()
            => Rows.ConvertAll(row => row.Group);
    }

    public class SystemTextJsonDraftConfiguration : IConfiguration, IDraftConfiguration
    {
        public MetadataGuid? Picked { get; set; }

        public List<Row> Rows { get; set; } = [];

        public IEnumerable<MetadataGuid?> GetRowGroups()
            => Rows.ConvertAll(row => row.Group);
    }

    public class Row
    {
        [Key]
        public string Name { get; set; } = string.Empty;

        public MetadataGuid Group { get; set; } = null!;
    }
}
