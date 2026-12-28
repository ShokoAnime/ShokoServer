using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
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
///   Coverage for two threads loading a configuration not cached yet: it is
///   read once, and both get the instance that read cached.
/// </summary>
[Collection(ConfigurationSchemaCollection.Name)]
public class ConfigurationConcurrentLoadTests : IDisposable
{
    private readonly string _path = Path.Join(Path.GetTempPath(), $"shoko-configuration-concurrent-{Guid.NewGuid():N}");

    /// <inheritdoc/>
    public void Dispose()
    {
        BlockingConfiguration.Release.Set();
        if (Directory.Exists(_path))
            Directory.Delete(_path, true);
    }

    [Fact]
    public async Task Load_ReadsOnceForTwoThreads()
    {
        Directory.CreateDirectory(_path);
        File.WriteAllText(Path.Join(_path, "concurrent.json"), """{"Value":5}""");
        var service = CreateService();

        var first = Task.Run(() => service.Load<BlockingConfiguration>(), TestContext.Current.CancellationToken);
        Assert.True(BlockingConfiguration.Entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var second = Task.Run(() => service.Load<BlockingConfiguration>(), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        BlockingConfiguration.Release.Set();

        var configs = await Task.WhenAll(first, second);

        Assert.Same(configs[0], configs[1]);
        Assert.Equal(5, configs[0].Value);
        Assert.Equal(1, BlockingConfiguration.Validations);
    }

    private ConfigurationService CreateService()
    {
        BlockingConfiguration.Reset();
        var applicationPaths = new Mock<IApplicationPaths>();
        applicationPaths.SetupGet(x => x.DataPath).Returns(_path);
        applicationPaths.SetupGet(x => x.ConfigurationsPath).Returns(Path.Join(_path, "configurations"));
        var core = PluginTestDoubles.InstalledPluginInfo(typeof(CorePlugin), Guid.NewGuid());
        var pluginManager = new Mock<IPluginManager>();
        pluginManager.Setup(x => x.GetPluginInfo(It.IsAny<Assembly>())).Returns(core);
        pluginManager.Setup(x => x.GetPluginInfo<CorePlugin>()).Returns(core);
        var service = new ConfigurationService(NullLoggerFactory.Instance, applicationPaths.Object, pluginManager.Object);
        service.Load<ServerSettings>();
        service.AddParts([(typeof(BlockingConfiguration), PluginTestDoubles.InstalledPluginInfo(typeof(CorePlugin), Guid.NewGuid()))], (_, ex) => throw ex);
        return service;
    }

    /// <summary>A configuration whose validation holds until the test lets it go.</summary>
    [StorageLocation(RelativePath = "concurrent")]
    public sealed class BlockingConfiguration : IPluginConfiguration, IConfigurationWithCustomValidation<BlockingConfiguration>
    {
        private static int _validations;

        /// <summary>Set once a validation has started.</summary>
        public static ManualResetEventSlim Entered { get; private set; } = new();

        /// <summary>Lets the validations finish.</summary>
        public static ManualResetEventSlim Release { get; private set; } = new();

        /// <summary>How many validations ran.</summary>
        public static int Validations => Volatile.Read(ref _validations);

        /// <summary>A value.</summary>
        public int Value { get; set; }

        /// <summary>Starts over for a new test.</summary>
        public static void Reset()
        {
            _validations = 0;
            Entered = new();
            Release = new();
        }

        /// <inheritdoc/>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(BlockingConfiguration config, IConfigurationService configurationService, IPluginManager pluginManager)
        {
            Interlocked.Increment(ref _validations);
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
            return new Dictionary<string, IReadOnlyList<string>>();
        }
    }
}
