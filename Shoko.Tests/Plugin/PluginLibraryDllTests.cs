using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shoko.Abstractions.Plugin;
using Shoko.Server.Plugin;
using Shoko.Server.Settings;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Plugin;

/// <summary>
///   A DLL that references the abstractions without defining a plugin, such
///   as a plugin's own library left loose in the plugins folder, is passed
///   over rather than failed as a plugin.
/// </summary>
public class PluginLibraryDllTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Join(Path.GetTempPath(), $"shoko-plugin-library-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
        => TemporaryDirectory.Delete(_root);

    private string Compile(string assemblyName, string body, params string[] extraReferences)
    {
        var source = $$"""
            using System;
            using Shoko.Abstractions.Plugin;

            [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

            namespace {{assemblyName}};

            {{body}}
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(typeof(IPlugin).Assembly.Location)
            .Concat(extraReferences)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        var directory = Directory.CreateDirectory(Path.Join(_root, assemblyName)).FullName;
        var path = Path.Join(directory, $"{assemblyName}.dll");
        using (var stream = File.Create(path))
        {
            var result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        }

        return path;
    }

    // A library the DLL under test derives from, compiled apart so it can be left out of the plugins folder.
    private string CompileMissingDependency()
        => Compile("MissingDependency", "public class Base { }");

    private string PluginBody(string interfaceName)
        => $$"""
            public class Plugin : {{interfaceName}}
            {
                public Guid ID => new("{{Guid.NewGuid()}}");

                public string Name => "Plugin";
            }
            """;

    [Fact]
    public void DefinesPluginType_ReadsADirectImplementation()
        => Assert.True(PluginManager.DefinesPluginType(Compile("DirectPlugin", PluginBody("IPlugin"))));

    [Fact]
    public void DefinesPluginType_ReadsTheGenericInterface()
    {
        var path = Compile("GenericPlugin", $$"""
            public sealed class Configuration : Shoko.Abstractions.Config.IPluginConfiguration { }

            {{PluginBody("IPlugin<Configuration>")}}
            """);

        Assert.True(PluginManager.DefinesPluginType(path));
    }

    [Fact]
    public void DefinesPluginType_ReadsAnInterfaceOfItsOwnExtendingIPlugin()
    {
        var path = Compile("OwnInterfacePlugin", $$"""
            public interface IMyPlugin : IPlugin { }

            {{PluginBody("IMyPlugin")}}
            """);

        Assert.True(PluginManager.DefinesPluginType(path));
    }

    [Fact]
    public void DefinesPluginType_IsFalseForALibraryUsingTheAbstractions()
        => Assert.False(PluginManager.DefinesPluginType(Compile("Library", "public class Helper { public string Describe(IPlugin plugin) => plugin.Name; }")));

    [Fact]
    public void DefinesPluginType_TreatsAnUnreadableFileAsAPlugin()
    {
        var path = Path.Join(_root, "Broken.dll");
        File.WriteAllText(path, "not a portable executable");

        Assert.True(PluginManager.DefinesPluginType(path));
    }

    [Fact]
    public void PassesOverALibraryWhoseTypesCannotBeRead()
    {
        var dependency = CompileMissingDependency();
        var path = Compile(
            "LooseLibrary",
            "public class Sandbox : MissingDependency.Base { public string Describe(IPlugin plugin) => plugin.Name; }",
            dependency
        );
        var settings = new ServerSettings();
        var settingsChanged = false;

        var info = TestPluginManager.Create().LoadInternalPluginInfo(null, [path], false, settings, ref settingsChanged);

        Assert.Null(info);
        Assert.False(settings.Plugins.EnabledPlugins.ContainsKey("LooseLibrary"));
    }

    // A stand-in for the 5.x abstractions, whose renamers needed no IPlugin.
    private string CompileLegacyAbstractions()
        => Compile("Shoko.Plugin.Abstractions", """
            public interface IBaseRenamer { }

            public interface IRenamer : IBaseRenamer { }

            public interface IRenamer<T> : IBaseRenamer where T : class { }
            """);

    [Theory]
    [InlineData("Shoko.Plugin.Abstractions.IRenamer")]
    [InlineData("Shoko.Plugin.Abstractions.IRenamer<Settings>")]
    public void FailsALegacyRenamerWithoutAnIPlugin(string interfaceName)
    {
        var legacy = CompileLegacyAbstractions();
        var path = Compile("LegacyRenamer", $"public class Settings {{ }} public class Renamer : {interfaceName} {{ }}", legacy);
        var settings = new ServerSettings();
        var settingsChanged = false;

        var info = TestPluginManager.Create().LoadInternalPluginInfo(null, [path], false, settings, ref settingsChanged);

        Assert.NotNull(info);
        Assert.True(info.IsLegacy);
        Assert.False(info.CanLoad);
    }

    [Fact]
    public void StillFailsAPluginWhoseTypesCannotBeRead()
    {
        var dependency = CompileMissingDependency();
        var path = Compile(
            "BrokenPlugin",
            $$"""
                public class Sandbox : MissingDependency.Base { }

                {{PluginBody("IPlugin")}}
                """,
            dependency
        );
        var settings = new ServerSettings();
        var settingsChanged = false;

        var info = TestPluginManager.Create().LoadInternalPluginInfo(null, [path], false, settings, ref settingsChanged);

        Assert.NotNull(info);
        Assert.False(info.CanLoad);
        Assert.True(settings.Plugins.EnabledPlugins.ContainsKey("BrokenPlugin"));
    }
}
