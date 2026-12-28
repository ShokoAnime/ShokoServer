using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Plugin;
using Shoko.Server.Services.Configuration;
using Shoko.Server.Settings;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Services.Configuration;

/// <summary>
///   Coverage for a validation hook loading its own configuration while that
///   configuration is first read: it gets the instance it judges.
/// </summary>
[Collection(ConfigurationSchemaCollection.Name)]
public class ConfigurationReentrantLoadTests : IDisposable
{
    private readonly string _path = Path.Join(Path.GetTempPath(), $"shoko-configuration-reentrant-{Guid.NewGuid():N}");

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Directory.Exists(_path))
            Directory.Delete(_path, true);
    }

    [Fact]
    public void Load_GivesAHookLoadingItselfTheStoredInstanceBeingRead()
    {
        Directory.CreateDirectory(_path);
        File.WriteAllText(Path.Join(_path, "reentrant.json"), """{"Value":3}""");
        var service = CreateService();

        var config = service.Load<SelfLoadingConfiguration>();

        Assert.Equal(3, config.Value);
        Assert.NotEmpty(SelfLoadingConfiguration.Seen);
        Assert.All(SelfLoadingConfiguration.Seen, seen => Assert.True(seen.SameInstance));
    }

    [Fact]
    public void Load_GivesAHookLoadingItselfTheDefaultsBeingSaved()
    {
        var service = CreateService();

        var config = service.Load<SelfLoadingConfiguration>();

        Assert.Equal(0, config.Value);
        Assert.NotEmpty(SelfLoadingConfiguration.Seen);
        Assert.All(SelfLoadingConfiguration.Seen, seen => Assert.True(seen.SameInstance));
    }

    [Fact]
    public async Task Load_GivesAHookWaitingOnATaskLoadingItselfTheInstanceBeingRead()
    {
        Directory.CreateDirectory(_path);
        File.WriteAllText(Path.Join(_path, "offloading.json"), """{"Value":4}""");
        var service = CreateService();

        // Waiting on the load's own lock would never end, so the test gives up instead of hanging.
        var config = await Task.Run(() => service.Load<OffloadingConfiguration>(), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(4, config.Value);
        Assert.NotEmpty(OffloadingConfiguration.Seen);
        Assert.All(OffloadingConfiguration.Seen, sameInstance => Assert.True(sameInstance));
    }

    private ConfigurationService CreateService()
    {
        SelfLoadingConfiguration.Seen.Clear();
        OffloadingConfiguration.Seen.Clear();
        var applicationPaths = new Mock<IApplicationPaths>();
        applicationPaths.SetupGet(x => x.DataPath).Returns(_path);
        applicationPaths.SetupGet(x => x.ConfigurationsPath).Returns(Path.Join(_path, "configurations"));
        var core = PluginTestDoubles.InstalledPluginInfo(typeof(CorePlugin), Guid.NewGuid());
        var pluginManager = new Mock<IPluginManager>();
        pluginManager.Setup(x => x.GetPluginInfo(It.IsAny<Assembly>())).Returns(core);
        pluginManager.Setup(x => x.GetPluginInfo<CorePlugin>()).Returns(core);
        var service = new ConfigurationService(NullLoggerFactory.Instance, applicationPaths.Object, pluginManager.Object);
        service.Load<ServerSettings>();
        service.AddParts(
            [
                (typeof(SelfLoadingConfiguration), PluginTestDoubles.InstalledPluginInfo(typeof(CorePlugin), Guid.NewGuid())),
                (typeof(OffloadingConfiguration), PluginTestDoubles.InstalledPluginInfo(typeof(CorePlugin), Guid.NewGuid())),
            ],
            (_, ex) => throw ex
        );
        return service;
    }

    /// <summary>A configuration whose validation reads the stored settings, as a plugin comparing against them does.</summary>
    [StorageLocation(RelativePath = "reentrant")]
    public sealed class SelfLoadingConfiguration : IPluginConfiguration, IConfigurationWithCustomValidation<SelfLoadingConfiguration>
    {
        /// <summary>What each validation was given, and whether loading gave it the same instance.</summary>
        public static readonly List<(SelfLoadingConfiguration Config, bool SameInstance)> Seen = [];

        /// <summary>A value.</summary>
        public int Value { get; set; }

        /// <inheritdoc/>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(SelfLoadingConfiguration config, IConfigurationService configurationService, IPluginManager pluginManager)
        {
            var stored = configurationService.Load<SelfLoadingConfiguration>();
            Seen.Add((config, ReferenceEquals(config, stored)));
            return new Dictionary<string, IReadOnlyList<string>>();
        }
    }

    /// <summary>A configuration whose validation reads the stored settings in a task it waits on.</summary>
    [StorageLocation(RelativePath = "offloading")]
    public sealed class OffloadingConfiguration : IPluginConfiguration, IConfigurationWithCustomValidation<OffloadingConfiguration>
    {
        /// <summary>Whether each validation was given the instance loading gave the task.</summary>
        public static readonly List<bool> Seen = [];

        /// <summary>A value.</summary>
        public int Value { get; set; }

        /// <inheritdoc/>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(OffloadingConfiguration config, IConfigurationService configurationService, IPluginManager pluginManager)
        {
            var stored = Task.Run(() => configurationService.Load<OffloadingConfiguration>()).GetAwaiter().GetResult();
            Seen.Add(ReferenceEquals(config, stored));
            return new Dictionary<string, IReadOnlyList<string>>();
        }
    }
}
