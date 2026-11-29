using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Server.Services;
using Shoko.Server.Services.Configuration;
using Shoko.Server.Settings;
using Shoko.Tests.Infrastructure;
using Shoko.Tests.Plugin.WebAOM;
using Xunit;

namespace Shoko.Tests.Services;

/// <summary>
///   Checks that the renamer settings and scripts a migration could not turn
///   into presets are imported once a provider can read them.
/// </summary>
public sealed class RelocationPresetMigrationServiceTests : IDisposable
{
    #region Fixture

    private readonly string _dataPath = Path.Join(Path.GetTempPath(), $"shoko-preset-migration-tests-{Guid.NewGuid():N}");

    private readonly string _failedPath;

    private readonly string _providerDirectory = typeof(WebAOMRenamer).FullName!;

    private readonly List<(string Name, IRelocationProviderConfiguration? Configuration)> _stored = [];

    private readonly RelocationPresetMigrationService _service;

    public RelocationPresetMigrationServiceTests()
    {
        _failedPath = Path.Join(_dataPath, "failed_migrations");

        var applicationPaths = new Mock<IApplicationPaths>(MockBehavior.Loose);
        applicationPaths.SetupGet(paths => paths.DataPath).Returns(_dataPath);
        applicationPaths.SetupGet(paths => paths.ConfigurationsPath).Returns(Path.Join(_dataPath, "configurations"));
        var pluginManager = new Mock<IPluginManager>(MockBehavior.Loose);
        var configurationService = new ConfigurationService(NullLoggerFactory.Instance, applicationPaths.Object, pluginManager.Object);

        // Only the type of the configuration is read on the paths under test.
        var configurationInfo = (ConfigurationInfo)RuntimeHelpers.GetUninitializedObject(typeof(ConfigurationInfo));
        typeof(ConfigurationInfo).GetProperty(nameof(ConfigurationInfo.Type))!.SetValue(configurationInfo, typeof(WebAOMSettings));
        var provider = new RelocationProviderInfo
        {
            ID = Guid.NewGuid(),
            Version = new(1, 0, 0),
            Name = "WebAOM Renamer",
            Description = string.Empty,
            Provider = new WebAOMRenamer(),
            ConfigurationInfo = configurationInfo,
            PluginInfo = PluginTestDoubles.InstalledPluginInfo(typeof(WebAOMPlugin), Guid.NewGuid(), "Shoko.Plugin.WebAOM.dll"),
        };

        var relocationService = new Mock<Shoko.Abstractions.Video.Services.IVideoRelocationService>(MockBehavior.Loose);
        relocationService.Setup(service => service.GetAvailableProviders()).Returns([provider]);

        var presetManager = new Mock<Shoko.Abstractions.Video.Services.IRelocationPresetManager>(MockBehavior.Loose);
        presetManager
            .Setup(manager => manager.StorePreset(
                It.IsAny<IRelocationProvider>(),
                It.IsAny<string>(),
                It.IsAny<IRelocationProviderConfiguration?>(),
                It.IsAny<bool>()
            ))
            .Callback((IRelocationProvider _, string name, IRelocationProviderConfiguration? configuration, bool _) => _stored.Add((name, configuration)));

        var settings = new ServerSettings { Database = { DatabaseBackupDirectory = _dataPath } };
        _service = new(
            relocationService.Object,
            presetManager.Object,
            configurationService,
            new StubSettingsProvider(settings),
            NullLogger<RelocationPresetMigrationService>.Instance
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataPath))
            Directory.Delete(_dataPath, true);
    }

    /// <summary>
    ///   Settings as a plugin of an older version packed them: named by a type
    ///   the plugin no longer has.
    /// </summary>
    private static byte[] PackedSettingsOfAnOlderVersion(string script)
        => MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["$type"] = "Missing.Settings, Missing, Version=5.10.3.0, Culture=neutral, PublicKeyToken=null",
            ["Script"] = script,
        });

    private string Write(string category, string fileName, byte[] bytes)
    {
        var directory = Path.Join(_failedPath, category, _providerDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    #endregion

    [Fact]
    public void ASettingsFile_IsImportedByName_WhateverTheTypeItWasPackedWith()
    {
        var path = Write("RenamerConfig", "Custom.messagepack", PackedSettingsOfAnOlderVersion("-- keep me"));

        _service.MigrateFailedPresets();

        var (name, configuration) = Assert.Single(_stored);
        Assert.Equal("Custom", name);
        Assert.Equal("-- keep me", Assert.IsType<WebAOMSettings>(configuration).Script);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AFileAnEarlierStartMovedAside_IsTriedAgain()
    {
        var path = Write("RenamerConfig", "Custom.error", PackedSettingsOfAnOlderVersion("-- keep me"));

        _service.MigrateFailedPresets();

        var (name, configuration) = Assert.Single(_stored);
        Assert.Equal("Custom", name);
        Assert.Equal("-- keep me", Assert.IsType<WebAOMSettings>(configuration).Script);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AScriptFileAnEarlierStartMovedAside_IsTriedAgain()
    {
        var path = Write("RenamerScript", "Custom.error", Encoding.UTF8.GetBytes("-- keep me"));

        _service.MigrateFailedPresets();

        var (name, configuration) = Assert.Single(_stored);
        Assert.Equal("Custom", name);
        Assert.Equal("-- keep me", Assert.IsType<WebAOMSettings>(configuration).Script);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnUnreadableSettingsFile_IsMovedAside_AndKept()
    {
        var bytes = new byte[] { 0xC1 };
        var path = Write("RenamerConfig", "Custom.messagepack", bytes);

        _service.MigrateFailedPresets();

        Assert.Empty(_stored);
        Assert.False(File.Exists(path));
        Assert.Equal(bytes, File.ReadAllBytes(Path.ChangeExtension(path, ".error")));
    }

    [Fact]
    public void AnUnreadableFileAlreadyMovedAside_StaysWhereItIs()
    {
        var bytes = new byte[] { 0xC1 };
        var path = Write("RenamerConfig", "Custom.error", bytes);

        _service.MigrateFailedPresets();

        Assert.Empty(_stored);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }
    [Fact]
    public void AFileMovedAside_IsSupersededByANewerFileOfTheSameName()
    {
        var path = Write("RenamerConfig", "Custom.messagepack", PackedSettingsOfAnOlderVersion("-- newer"));
        var errorPath = Write("RenamerConfig", "Custom.error", PackedSettingsOfAnOlderVersion("-- older"));

        _service.MigrateFailedPresets();

        var (_, configuration) = Assert.Single(_stored);
        Assert.Equal("-- newer", Assert.IsType<WebAOMSettings>(configuration).Script);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(errorPath));
    }

    [Fact]
    public void SettingsThatAreNotAnObject_AreMovedAside_AndKept()
    {
        var bytes = MessagePackSerializer.Serialize(new object[] { "-- keep me", 5 }, cancellationToken: TestContext.Current.CancellationToken);
        var path = Write("RenamerConfig", "Custom.messagepack", bytes);

        _service.MigrateFailedPresets();

        Assert.Empty(_stored);
        Assert.Equal(bytes, File.ReadAllBytes(Path.ChangeExtension(path, ".error")));
    }

    [Fact]
    public void ImportingTheLastFile_LeavesTheFoldersAboveTheFailedMigrationsAlone()
    {
        Write("RenamerConfig", "Custom.messagepack", PackedSettingsOfAnOlderVersion("-- keep me"));

        _service.MigrateFailedPresets();

        Assert.False(Directory.Exists(_failedPath));
        Assert.True(Directory.Exists(_dataPath));
    }
}
