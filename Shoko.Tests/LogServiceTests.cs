using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NLog;
using NLog.Config;
using NLog.Targets;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Services;
using Shoko.Server.Settings;
using Shoko.Tests.Infrastructure;
using Xunit;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Shoko.Tests;

public class LogServiceTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), $"shoko-logservice-tests-{Guid.NewGuid():N}");
    private readonly LoggingConfiguration? _previousNlogConfiguration;

    public LogServiceTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        _previousNlogConfiguration = LogManager.Configuration;
        var config = new LoggingConfiguration();
        var fileTarget = new FileTarget("file")
        {
            FileName = Path.Combine(_tempDirectory, "current.jsonl"),
        };
        config.AddRuleForAllLevels(fileTarget);
        LogManager.Configuration = config;
    }

    [Theory]
    [InlineData("file")]
    [InlineData("console")]
    [InlineData("signalr")]
    public void ApplyLoggingSettings_ShouldApplyAChangedDefaultLevelOnItsOwn(string targetName)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(a => a.LogsPath).Returns(_tempDirectory);
        LogService.InitLogger(paths.Object);
        try
        {
            LogService.ApplyLoggingSettings(new()
            {
                DefaultFileLogLevel = targetName is "file" ? LogLevel.Error : null,
                DefaultConsoleLogLevel = targetName is "console" ? LogLevel.Error : null,
                DefaultSignalRLogLevel = targetName is "signalr" ? LogLevel.Error : null,
            });

            var rule = LogManager.Configuration!.LoggingRules.Single(a => a.LoggerNamePattern == "*" && a.Targets.Any(t => t.Name == targetName));
            Assert.False(rule.IsLoggingEnabledForLevel(NLog.LogLevel.Warn));
            Assert.True(rule.IsLoggingEnabledForLevel(NLog.LogLevel.Error));
        }
        finally
        {
            // The applied levels are kept in statics, so put them back for the other tests.
            LogService.ApplyLoggingSettings(new());
        }
    }

    [Theory]
    [InlineData(false, new[] { "a", "b", "c" }, "b")]
    [InlineData(true, new[] { "one", "two" }, "two")]
    public void ReadLogFile_ShouldApplyOffsetAndLimit(bool compressed, string[] messages, string expectedMessage)
    {
        var lines = messages
            .Select((message, index) => MakeLine(message, DateTime.UtcNow.AddMinutes(index - messages.Length)))
            .ToArray();
        var path = WriteLogFile(compressed, lines);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 1, Limit = 1 });

        Assert.Single(result.Entries);
        Assert.Equal(expectedMessage, result.Entries[0].Message);
        Assert.Equal<uint?>(2, result.NextOffset);
    }

    [Theory]
    [InlineData(false, new[] { "a", "b", "c" })]
    [InlineData(true, new[] { "one", "two", "three" })]
    public void ReadLogFile_ShouldReturnDescending(bool compressed, string[] messages)
    {
        var lines = messages
            .Select((message, index) => MakeLine(message, DateTime.UtcNow.AddMinutes(index - messages.Length)))
            .ToArray();
        var path = WriteLogFile(compressed, lines);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 0, Limit = 0, Descending = true });

        Assert.Equal(Enumerable.Reverse(messages).ToArray(), result.Entries.Select(entry => entry.Message).ToArray());
    }

    [Fact]
    public void ReadLogFile_ShouldHandleMixedNewlines_WhenDescending()
    {
        var t1 = DateTime.UtcNow.AddMinutes(-3);
        var t2 = DateTime.UtcNow.AddMinutes(-2);
        var t3 = DateTime.UtcNow.AddMinutes(-1);
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        var content = $"{MakeLine("first", t1)}\r\n{MakeLine("second", t2)}\n{MakeLine("third", t3)}";
        File.WriteAllText(path, content);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 0, Limit = 0, Descending = true });

        Assert.Equal(new[] { "third", "second", "first" }, result.Entries.Select(entry => entry.Message).ToArray());
    }

    [Theory]
    [InlineData(true, "new middle old")]
    [InlineData(false, "old middle new")]
    public void ReadRange_ShouldOrderEntriesByDescending(bool descending, string expectedOrder)
    {
        var t1 = DateTime.UtcNow.AddHours(-3);
        var t2 = DateTime.UtcNow.AddHours(-2);
        var t3 = DateTime.UtcNow.AddHours(-1);

        var plainPath = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(plainPath,
        [
            MakeLine("old", t1),
            MakeLine("middle", t2),
        ]);
        File.SetLastWriteTimeUtc(plainPath, t2);

        var compressedPath = Path.Combine(_tempDirectory, "2020-01-02.jsonl.gz");
        using (var stream = File.Open(compressedPath, FileMode.Create))
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gzip))
        {
            writer.WriteLine(MakeLine("new", t3));
        }
        File.SetLastWriteTimeUtc(compressedPath, t3);

        var service = CreateService();
        var result = service.ReadRange(new()
        {
            From = t1.AddMinutes(-1),
            To = t3.AddMinutes(1),
            Offset = 0,
            Limit = 0,
            Descending = descending,
        });

        Assert.Equal(expectedOrder, string.Join(' ', result.Entries.Select(entry => entry.Message)));
    }

    [Fact]
    public void ReadLogFile_ShouldRestrictEntries_ByFromAndTo_Inclusive()
    {
        var t1 = DateTime.UtcNow.AddMinutes(-3);
        var t2 = DateTime.UtcNow.AddMinutes(-2);
        var t3 = DateTime.UtcNow.AddMinutes(-1);
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("a", t1),
            MakeLine("b", t2),
            MakeLine("c", t3),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new()
        {
            From = t2,
            To = t2,
            Offset = 0,
            Limit = 10,
        });

        Assert.Single(result.Entries);
        Assert.Equal("b", result.Entries[0].Message);
    }

    [Fact]
    public void ReadLogFile_ShouldFilter_ByLevelAndMessage()
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("keep", t, "Info"),
            MakeLine("drop", t, "Error"),
            MakeLine("also-keep", t, "Info"),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new()
        {
            Offset = 0,
            Limit = 10,
            Levels = [LogLevel.Information],
            Message = "keep",
        });

        Assert.Equal(new[] { "keep", "also-keep" }, result.Entries.Select(e => e.Message).ToArray());
    }

    [Fact]
    public void ReadLogFile_ShouldFilter_ByProcessAndThreadId()
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("a", t, processId: 10, threadId: 20),
            MakeLine("b", t, processId: 99, threadId: 20),
            MakeLine("c", t, processId: 10, threadId: 21),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new()
        {
            Offset = 0,
            Limit = 10,
            ProcessID = 10,
            ThreadID = 20,
        });

        Assert.Single(result.Entries);
        Assert.Equal("a", result.Entries[0].Message);
    }

    [Theory]
    [InlineData(new[] { "alpha", "alphabravo" }, "c!:bravo", new[] { "alpha" })] // negated contains
    [InlineData(new[] { "keep-a", "drop", "keep-b" }, "=!:drop", new[] { "keep-a", "keep-b" })] // not equals
    [InlineData(new[] { "unrelated", "network timeout contacting upstream" }, "~:timeout", new[] { "network timeout contacting upstream" })] // fuzzy mode
    [InlineData(new[] { "quiet", "ERR loud" }, "*:/err/i", new[] { "ERR loud" })] // regex with the ignore-case flag
    [InlineData(new[] { "x", "a   b" }, "   ", new[] { "a   b" })] // a whitespace-only DSL is a contains literal
    public void ReadLogFile_ShouldFilter_ByMessageDsl(string[] messages, string messageDsl, string[] expectedMessages)
    {
        var path = WriteLogFile(false, messages.Select(message => MakeLine(message, DateTime.UtcNow)).ToArray());

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 0, Limit = 10, Message = messageDsl });

        Assert.Equal(expectedMessages, result.Entries.Select(e => e.Message).ToArray());
    }

    [Fact]
    public void ReadLogFile_ShouldFilter_CallerStartsWith_CaseInsensitiveHash()
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("one", t, caller: "get /api"),
            MakeLine("two", t, caller: "POST /api"),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 0, Limit = 10, Caller = "^#:GET" });

        Assert.Single(result.Entries);
        Assert.Equal("one", result.Entries[0].Message);
    }

    [Fact]
    public void ReadLogFile_ShouldFilter_CallerNegatedStartsWith_ModifierOrdersEquivalent()
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("ok", t, caller: "POST /x"),
            MakeLine("no", t, caller: "GET /x"),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var a = service.ReadLogFile(file, new() { Offset = 0, Limit = 10, Caller = "^!#:GET" });
        var b = service.ReadLogFile(file, new() { Offset = 0, Limit = 10, Caller = "^#!:GET" });

        Assert.Equal(new[] { "ok" }, a.Entries.Select(e => e.Message).ToArray());
        Assert.Equal(new[] { "ok" }, b.Entries.Select(e => e.Message).ToArray());
    }

    [Theory]
    [InlineData("=:", new[] { "no-prop", "empty-prop" })] // equals empty matches a missing and an empty property
    [InlineData("=!:", new[] { "has-text" })] // not equals empty matches when exception text is present
    public void ReadLogFile_ShouldFilter_ByExceptionDsl(string exceptionDsl, string[] expectedMessages)
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path,
        [
            MakeLine("no-prop", t),
            MakeLine("empty-prop", t, includeException: true, exceptionValue: string.Empty),
            MakeLine("has-text", t, includeException: true, exceptionValue: "boom"),
        ]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        var result = service.ReadLogFile(file, new() { Offset = 0, Limit = 10, Exception = exceptionDsl });

        Assert.Equal(expectedMessages, result.Entries.Select(e => e.Message).ToArray());
    }

    [Fact]
    public void ReadLogFile_InvalidFilterDsl_ThrowsGenericValidationException()
    {
        var t = DateTime.UtcNow;
        var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
        File.WriteAllLines(path, [MakeLine("x", t)]);

        var service = CreateService();
        var file = GetFileByPath(service, path);
        Assert.Throws<GenericValidationException>(() => service.ReadLogFile(file, new()
        {
            Offset = 0,
            Limit = 10,
            Message = "*:[(",
        }));
    }

    [Fact]
    public void MergeLogLevelRules_LetsPluginsThenCustomRulesReplaceEarlierRulesInPlace()
    {
        var plugin = Guid.NewGuid();
        var merged = LogService.MergeLogLevelRules(
            [
                PluginRule(plugin, "microsoft.entityframeworkcore.*", maxLevel: LogLevel.Warning),
                PluginRule(plugin, "ModelContextProtocol.*", maxLevel: LogLevel.Debug),
            ],
            [new() { LoggerNamePattern = "ModelContextProtocol.*", MaxLevel = LogLevel.None }]);

        var efCore = Assert.Single(merged, rule => rule.Rule.LoggerNamePattern == "microsoft.entityframeworkcore.*");
        Assert.Equal((LogLevelRuleSource.Plugin, LogLevelRuleSource.Core, plugin), (efCore.Source, efCore.Replaces!.Source, efCore.Plugin!.ID));
        Assert.Equal(1, merged.ToList().IndexOf(efCore));
        var mcp = merged[^1];
        Assert.Equal(("ModelContextProtocol.*", LogLevelRuleSource.Custom, LogLevelRuleSource.Plugin), (mcp.Rule.LoggerNamePattern, mcp.Source, mcp.Replaces!.Source));
        Assert.Equal(LogLevel.None, mcp.Rule.MaxLevel);
        Assert.Equal(LogLevel.Debug, mcp.Replaces.Rule.MaxLevel);
        Assert.Equal(LogLevel.Information, efCore.Replaces.Rule.MaxLevel);
    }

    [Fact]
    public void ApplyLoggingSettings_DropsUpToTheMaxLevelAndWritesFromTheMinLevelOnce()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(a => a.LogsPath).Returns(_tempDirectory);
        LogService.InitLogger(paths.Object);
        try
        {
            LogService.ApplyLoggingSettings(new()
            {
                DefaultFileLogLevel = LogLevel.Information,
                DefaultConsoleLogLevel = LogLevel.Information,
                LogLevelRules =
                [
                    new() { LoggerNamePattern = "Noisy.*", MaxLevel = LogLevel.Information },
                    new() { LoggerNamePattern = "Chatty.*", MinLevel = LogLevel.Debug, MaxLevel = null },
                ],
            });

            Assert.Equal(["void"], TargetsFor("Noisy.Client", NLog.LogLevel.Info));
            Assert.Contains("file", TargetsFor("Noisy.Client", NLog.LogLevel.Warn));
            Assert.Equal(["console", "file"], TargetsFor("Chatty.Client", NLog.LogLevel.Debug).Where(name => name is "file" or "console").Order());
            Assert.Equal(["console", "file"], TargetsFor("Chatty.Client", NLog.LogLevel.Info).Where(name => name is "file" or "console").Order());
            Assert.DoesNotContain("file", TargetsFor("Chatty.Client", NLog.LogLevel.Trace));
            Assert.DoesNotContain("file", TargetsFor("Quiet.Client", NLog.LogLevel.Debug));
        }
        finally
        {
            LogService.ApplyLoggingSettings(new());
        }
    }

    [Fact]
    public void SetPluginLogLevelRules_AppliesThePluginsRulesAndListsThem()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(a => a.LogsPath).Returns(_tempDirectory);
        LogService.InitLogger(paths.Object);
        var plugin = Guid.NewGuid();
        try
        {
            LogService.ApplyLoggingSettings(new() { DefaultFileLogLevel = LogLevel.Information });
            LogService.SetPluginLogLevelRules([PluginRule(plugin, "ModelContextProtocol.*", maxLevel: LogLevel.Information)]);

            Assert.Equal(["void"], TargetsFor("ModelContextProtocol.Server", NLog.LogLevel.Info));
            var listed = Assert.Single(CreateService().GetLogLevelRules(), rule => rule.Source is LogLevelRuleSource.Plugin);
            Assert.Equal(plugin, listed.Plugin!.ID);
        }
        finally
        {
            LogService.SetPluginLogLevelRules([]);
            LogService.ApplyLoggingSettings(new());
        }
    }

    [Fact]
    public void SetCustomLogLevelRule_ReplacesTheRuleForThePatternInPlaceAndRemoveDropsIt()
    {
        var service = CreateService();
        service.SetCustomLogLevelRule(new() { LoggerNamePattern = "Noisy.*", MaxLevel = LogLevel.Information });
        service.SetCustomLogLevelRule(new() { LoggerNamePattern = "Chatty.*", MinLevel = LogLevel.Debug });
        service.SetCustomLogLevelRule(new() { LoggerNamePattern = "noisy.*", MaxLevel = LogLevel.Warning });

        Assert.Equal([("noisy.*", (LogLevel?)LogLevel.Warning), ("Chatty.*", null)], service.GetCustomLogLevelRules().Select(rule => (rule.LoggerNamePattern, rule.MaxLevel)));
        Assert.True(service.RemoveCustomLogLevelRule("NOISY.*"));
        Assert.False(service.RemoveCustomLogLevelRule("Noisy.*"));
        Assert.Equal(["Chatty.*"], service.GetCustomLogLevelRules().Select(rule => rule.LoggerNamePattern));
        Assert.Throws<ArgumentException>(() => service.SetCustomLogLevelRule(new() { LoggerNamePattern = "Both.*", MinLevel = LogLevel.Debug, MaxLevel = LogLevel.Debug }));
    }

    [Fact]
    public void MergeLogLevelRules_KeepsTheFieldsALaterRuleLeavesOut()
    {
        var plugin = Guid.NewGuid();
        var merged = LogService.MergeLogLevelRules(
            [PluginRule(plugin, "Relay.*", maxLevel: LogLevel.Debug, destination: "relay.requests")],
            [
                new() { LoggerNamePattern = "relay.*", MinLevel = null, MaxLevel = LogLevel.Information },
                new() { LoggerNamePattern = "Chatty.*", MinLevel = LogLevel.Debug, MaxLevel = null },
            ]);

        var relay = Assert.Single(merged, rule => rule.Rule.LoggerNamePattern == "relay.*");
        Assert.Equal(((LogLevel?)LogLevel.Information, "relay.requests"), (relay.Rule.MaxLevel, relay.Rule.Destination));
        Assert.Null(relay.DeclaredRule!.Destination);
        Assert.Equal(LogLevel.Debug, relay.Replaces!.Rule.MaxLevel);
        var chatty = Assert.Single(merged, rule => rule.Rule.LoggerNamePattern == "Chatty.*");
        Assert.Equal(LogDestination.Default, chatty.Rule.Destination);
        Assert.Null(chatty.DeclaredRule!.Destination);
    }

    [Theory]
    [InlineData(new string[0], "default")]
    [InlineData(new[] { "*" }, "default,kaname.encode,kaname.preview,relay")]
    [InlineData(new[] { "kaname.*" }, "kaname.encode,kaname.preview")]
    [InlineData(new[] { "kaname.*", "!kaname.encode" }, "kaname.preview")]
    [InlineData(new[] { "!kaname.encode" }, "default,kaname.preview,relay")]
    [InlineData(new[] { "!default", "!kaname.*" }, "relay")]
    [InlineData(new[] { "relay", "!relay" }, "")]
    [InlineData(new[] { "d*", "re*y" }, "default,relay")]
    public void ResolveDestinations_IncludesMatchesLessExclusions(string[] patterns, string expected)
    {
        var reads = LogService.ResolveDestinations(patterns);
        Assert.Equal(expected, string.Join(',', new[] { "default", "kaname.encode", "kaname.preview", "relay" }.Where(reads)));
    }

    [Theory]
    [InlineData("!")]
    [InlineData("Kaname.*")]
    [InlineData("kaname encode")]
    [InlineData("")]
    public void ResolveDestinations_RefusesAnInvalidPattern(string pattern)
        => Assert.Throws<GenericValidationException>(() => LogService.ResolveDestinations([pattern]));

    [Fact]
    public void MergeByTime_InterleavesEachStreamInOrderAndBreaksTiesByStream()
    {
        var start = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        LogEntry Entry(int seconds, string destination)
            => new() { TimeStamp = start.AddSeconds(seconds), Level = LogLevel.Information, Logger = "A", Caller = "A", ThreadID = 1, ProcessID = 1, Message = $"{destination}{seconds}", Destination = destination };

        var ascending = LogService.MergeByTime([[Entry(1, "a"), Entry(3, "a"), Entry(5, "a")], [Entry(2, "b"), Entry(3, "b"), Entry(6, "b")]], descending: false);
        Assert.Equal(["a1", "b2", "a3", "b3", "a5", "b6"], ascending.Select(entry => entry.Message));

        var descending = LogService.MergeByTime([[Entry(5, "a"), Entry(3, "a")], [Entry(6, "b"), Entry(3, "b"), Entry(1, "b")]], descending: true);
        Assert.Equal(["b6", "a5", "a3", "b3", "b1"], descending.Select(entry => entry.Message));
    }

    [Fact]
    public void InheritLogLevelRule_DropsAnInheritedLevelTheNewOneContradictsAndNoneClearsOne()
    {
        var earlier = new LogLevelRule { LoggerNamePattern = "A.*", MinLevel = LogLevel.Debug, MaxLevel = null, Destination = "a" };

        var raised = LogService.InheritLogLevelRule(new() { LoggerNamePattern = "A.*", MaxLevel = LogLevel.Information }, earlier);
        Assert.Equal(((LogLevel?)null, (LogLevel?)LogLevel.Information, "a"), (raised.MinLevel, raised.MaxLevel, raised.Destination));

        var cleared = LogService.InheritLogLevelRule(new() { LoggerNamePattern = "A.*", MinLevel = LogLevel.None, Destination = LogDestination.Default }, earlier);
        Assert.Equal(((LogLevel?)LogLevel.None, LogDestination.Default), (cleared.MinLevel, cleared.Destination));

        var off = LogService.InheritLogLevelRule(new() { LoggerNamePattern = "A.*", IsEnabled = false }, earlier);
        Assert.False(off.IsEnabled);
        Assert.Null(off.Destination);
    }

    [Fact]
    public void ApplyLoggingSettings_SendsADestinationsMessagesToItsOwnFileOnly()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(a => a.LogsPath).Returns(_tempDirectory);
        LogService.InitLogger(paths.Object);
        try
        {
            LogService.ApplyLoggingSettings(new()
            {
                DefaultFileLogLevel = LogLevel.Information,
                LogLevelRules =
                [
                    new() { LoggerNamePattern = "Relay.*", MinLevel = LogLevel.Debug, MaxLevel = LogLevel.Trace, Destination = "relay" },
                    new() { LoggerNamePattern = "Off.*", MaxLevel = LogLevel.Information, IsEnabled = false },
                ],
            });

            Assert.Equal(["file:relay", "signalr:relay", "void"], TargetsFor("Relay.Client", NLog.LogLevel.Debug).Where(name => name is not "console" and not "otlp:relay").Order());
            Assert.Equal(["void"], TargetsFor("Relay.Client", NLog.LogLevel.Trace));
            Assert.DoesNotContain("file", TargetsFor("Relay.Client", NLog.LogLevel.Error));
            Assert.Contains("file", TargetsFor("Off.Client", NLog.LogLevel.Info));

            LogManager.GetLogger("Relay.Client").Info("hello");
            LogManager.Flush();
            var service = CreateService();
            var file = service.GetCurrentLogFile("relay");
            Assert.NotNull(file);
            Assert.Equal("relay", file.Destination);
            Assert.Equal(Path.Combine(_tempDirectory, "relay"), Path.GetDirectoryName(file.FullPath));
            var entry = Assert.Single(service.ReadRange(new() { Destinations = ["relay"] }).Entries);
            Assert.Equal(("hello", "relay"), (entry.Message, entry.Destination));
            Assert.Equal(LogDestination.Default, service.GetLogDestinations()[0].Name);
            Assert.Contains(service.GetLogDestinations(), destination => destination is { Name: "relay", IsUsed: true });

            LogManager.GetLogger("Other.Client").Info("main hello");
            LogManager.Flush();
            Assert.Equal([(LogDestination.Default, "main hello")], service.ReadRange(new()).Entries.Where(e => e.Message.Contains("hello")).Select(e => (e.Destination, e.Message)));
            Assert.Equal(
                [(LogDestination.Default, "main hello"), ("relay", "hello")],
                service.ReadRange(new() { Destinations = [LogDestination.All] }).Entries.Where(e => e.Message.Contains("hello")).Select(e => (e.Destination, e.Message)).Order());
            Assert.Equal(
                service.ReadRange(new() { Destinations = [LogDestination.All] }).Entries.Select(e => (e.Destination, e.Message)),
                service.ReadRange(new() { Destinations = ["relay", LogDestination.Default] }).Entries.Select(e => (e.Destination, e.Message)));
            Assert.Equal(
                [(LogDestination.Default, "main hello")],
                service.ReadRange(new() { Destinations = ["!relay"] }).Entries.Where(e => e.Message.Contains("hello")).Select(e => (e.Destination, e.Message)));
        }
        finally
        {
            LogService.ApplyLoggingSettings(new());
        }
    }

    [Fact]
    public void MigrateLogLevelRulesWithNeitherLevelToDisabled_DisablesOnlyRulesWithBothLevelsNull()
    {
        var migrated = Newtonsoft.Json.Linq.JObject.Parse(SettingsMigrations.MigrateLogLevelRulesWithNeitherLevelToDisabled(
            """{"Logging":{"LogLevelRules":[{"LoggerNamePattern":"A.*","MinLevel":null,"MaxLevel":null},{"LoggerNamePattern":"B.*","MinLevel":null,"MaxLevel":"Debug"}]}}"""));

        Assert.False(migrated["Logging"]!["LogLevelRules"]![0]!["IsEnabled"]!.ToObject<bool>());
        Assert.Null(migrated["Logging"]!["LogLevelRules"]![1]!["IsEnabled"]);
    }

    [Theory]
    [InlineData("aspnet", true)]
    [InlineData("relay.vfs-generation", true)]
    [InlineData("default", false)]
    [InlineData("Relay", false)]
    [InlineData("a.b.c", false)]
    [InlineData("a..b", false)]
    [InlineData("", false)]
    public void IsValidName_TakesOneOrTwoLowercaseSegments(string name, bool expected)
        => Assert.Equal(expected, LogDestination.IsValidName(name));

    [Fact]
    public void Validate_RefusesAMinLevelNotAboveTheMaxLevel()
    {
        var result = LogLevelRuleConfiguration.Validate(
            new() { LoggerNamePattern = "Noisy.*", MinLevel = LogLevel.Debug, MaxLevel = LogLevel.Information },
            Mock.Of<Shoko.Abstractions.Config.Services.IConfigurationService>(),
            Mock.Of<IPluginManager>());

        Assert.Contains(nameof(LogLevelRuleConfiguration.MinLevel), result.ValidationErrors!.Keys);
    }

    private static LogLevelRuleInfo PluginRule(Guid pluginID, string pattern, LogLevel? minLevel = null, LogLevel? maxLevel = null, string? destination = null)
        => new()
        {
            Rule = new() { LoggerNamePattern = pattern, MinLevel = minLevel, MaxLevel = maxLevel, Destination = destination },
            Source = LogLevelRuleSource.Plugin,
            Plugin = PluginTestDoubles.InstalledPluginInfo(typeof(PluginTestDoubles.TestPlugin), pluginID),
        };

    /// <summary>
    ///   The targets a message reaches, as NLog walks the rules: in order,
    ///   stopping after a final rule that took it.
    /// </summary>
    private static string[] TargetsFor(string loggerName, NLog.LogLevel level)
    {
        var names = new System.Collections.Generic.List<string>();
        foreach (var rule in LogManager.Configuration!.LoggingRules)
        {
            if (!rule.NameMatches(loggerName) || !rule.IsLoggingEnabledForLevel(level))
                continue;
            names.AddRange(rule.Targets.Select(target => target.Name));
            if (rule.Final)
                break;
        }

        return [.. names];
    }

    [Fact]
    public void RunRotationMaintenance_ShouldLeaveTodaysArchivesAndCompressPastDays()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var todaysArchive = Path.Combine(_tempDirectory, $"{today}_1.jsonl");
        File.WriteAllText(todaysArchive, "today");
        var pastArchive = Path.Combine(_tempDirectory, "2020-01-01_1.jsonl");
        File.WriteAllText(pastArchive, "past");

        CreateService(compress: true).RunRotationMaintenance();

        Assert.True(File.Exists(todaysArchive));
        Assert.False(File.Exists(todaysArchive + ".gz"));
        Assert.False(File.Exists(pastArchive));
        Assert.Equal("past", ReadCompressed(pastArchive + ".gz"));
    }

    [Fact]
    public void RunRotationMaintenance_ShouldKeepAnOlderCompressedLogOfTheSameName()
    {
        var olderCompressed = Path.Combine(_tempDirectory, "2020-01-01_1.jsonl.gz");
        using (var gzip = new GZipStream(File.Create(olderCompressed), CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gzip))
            writer.Write("morning");
        File.SetLastWriteTimeUtc(olderCompressed, DateTime.UtcNow.AddHours(-2));
        var archive = Path.Combine(_tempDirectory, "2020-01-01_1.jsonl");
        File.WriteAllText(archive, "evening");

        CreateService(compress: true).RunRotationMaintenance();

        Assert.False(File.Exists(archive));
        Assert.Equal("morning", ReadCompressed(olderCompressed));
        Assert.Equal("evening", ReadCompressed(Path.Combine(_tempDirectory, "2020-01-01_1-2.jsonl.gz")));
    }

    private static string ReadCompressed(string path)
    {
        using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunRotationMaintenance_ShouldLeaveAnUnreadableZipAndConvertTheRest(bool truncatedZip)
    {
        var badPath = Path.Combine(_tempDirectory, "2020-01-01.zip");
        if (truncatedZip)
        {
            var bytes = CreateZip("2020-01-01.log", new string('x', 4096));
            File.WriteAllBytes(badPath, bytes[..(bytes.Length / 2)]);
        }
        else
        {
            File.WriteAllText(badPath, "not a zip archive");
        }

        var goodPath = Path.Combine(_tempDirectory, "2020-01-02.zip");
        File.WriteAllBytes(goodPath, CreateZip("2020-01-02.log", "a line"));

        var service = CreateService(compress: true);
        service.RunRotationMaintenance();

        Assert.True(File.Exists(badPath));
        Assert.False(File.Exists(Path.Combine(_tempDirectory, "2020-01-01.log.gz")));
        Assert.False(File.Exists(goodPath));
        using var gzip = new GZipStream(File.OpenRead(Path.Combine(_tempDirectory, "2020-01-02.log.gz")), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        Assert.Equal("a line", reader.ReadToEnd());
    }

    [Theory]
    [InlineData("2020-01-01.log")]
    [InlineData("2020-01-01.log.gz")]
    [InlineData("2020-01-01.zip")]
    public void GetAllLogFiles_ShouldListLegacyLogs(string fileName)
    {
        var path = Path.Combine(_tempDirectory, fileName);
        File.WriteAllText(path, string.Empty);

        var file = GetFileByPath(CreateService(), path);

        Assert.Equal("2020-01-01.log", file.FileName);
        Assert.Equal(new DateOnly(2020, 1, 1), file.Date);
        Assert.Equal(LogFileFormat.Legacy, file.Format);
    }

    private static byte[] CreateZip(string entryName, string content)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
            writer.Write(content);
        }

        return memory.ToArray();
    }

    public void Dispose()
    {
        LogManager.Configuration = _previousNlogConfiguration;
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, true);
    }

    private LogService CreateService(bool compress = false)
    {
        var settings = new ServerSettings();
        settings.Logging.RotationEnabled = false;
        settings.Logging.RotationCompress = compress;
        settings.Logging.RotationDeleteEnabled = false;

        var settingsProvider = new Mock<ISettingsProvider>();
        settingsProvider.Setup(provider => provider.GetSettings(It.IsAny<bool>())).Returns(settings);
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.SetupGet(paths => paths.LogsPath).Returns(_tempDirectory);

        return new LogService(NullLogger<LogService>.Instance, appPaths.Object, settingsProvider.Object);
    }

    private string WriteLogFile(bool compressed, string[] lines)
    {
        if (!compressed)
        {
            var path = Path.Combine(_tempDirectory, "2020-01-01.jsonl");
            File.WriteAllLines(path, lines);
            return path;
        }

        var gzipPath = Path.Combine(_tempDirectory, "2020-01-01.jsonl.gz");
        using var stream = File.Open(gzipPath, FileMode.Create);
        using var gzip = new GZipStream(stream, CompressionLevel.Optimal);
        using var writer = new StreamWriter(gzip);
        foreach (var line in lines)
            writer.WriteLine(line);
        return gzipPath;
    }

    private static string JsonEscape(string s)
        => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string MakeLine(
        string message,
        DateTime timestamp,
        string nlogLevel = "Info",
        int processId = 1,
        int threadId = 1,
        string logger = "Test",
        string caller = "Test::Method",
        bool includeException = false,
        string exceptionValue = "")
    {
        var exc = includeException
            ? ",\"exception\":\"" + JsonEscape(exceptionValue) + "\""
            : string.Empty;
        return "{\"timestamp\":\"" + timestamp.ToUniversalTime().ToString("O") +
               "\",\"level\":\"" + nlogLevel + "\",\"logger\":\"" + JsonEscape(logger) + "\",\"caller\":\"" +
               JsonEscape(caller) + "\",\"threadId\":\"" + threadId +
               "\",\"processId\":\"" + processId + "\",\"message\":\"" + JsonEscape(message) + "\"" + exc +
               ",\"context\":{\"source\":\"test\"}}";
    }

    private static LogFileInfo GetFileByPath(LogService service, string path)
        => Assert.Single(service.GetAllLogFiles(), file => string.Equals(file.FullPath, path, StringComparison.OrdinalIgnoreCase));
}
