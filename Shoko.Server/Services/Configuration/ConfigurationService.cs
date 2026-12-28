using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Force.DeepCloner;
using Microsoft.Extensions.Logging;
using Namotion.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.Validation;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.Config.Enums;
using Shoko.Abstractions.Config.Events;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.UI;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Utilities;
using Shoko.Server.Extensions;
using Shoko.Server.Plugin;
using Shoko.Server.Settings;

using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Shoko.Server.Services.Configuration;

public partial class ConfigurationService : IConfigurationService
{
    private const string SecretFingerprintKeyFileName = "configuration-secrets.key";

    private const int SecretFingerprintKeyLength = 32;

    private readonly ILogger<ConfigurationService> _logger;

    private readonly ILoggerFactory _loggerFactory;

    private readonly IApplicationPaths _applicationPaths;

    private readonly IPluginManager _pluginManager;

    private readonly JsonSerializerSettings _newtonsoftJsonSerializerSettings;

    private readonly JsonSerializerOptions _systemTextJsonSerializerOptions;

    /// <summary>
    ///   The settings a configuration still being edited is read with.
    /// </summary>
    private readonly JsonSerializerSettings _draftNewtonsoftJsonSerializerSettings;

    /// <summary>
    ///   The options a configuration still being edited is read with.
    /// </summary>
    private readonly JsonSerializerOptions _draftSystemTextJsonSerializerOptions;

    private readonly ShokoJsonSchemaGenerator _jsonSchemaGenerator;

    private readonly ReadOnlyConfigurationProperties _readOnlyProperties;

    private readonly ConcurrentDictionary<Guid, ConfigurationInfo> _configurationTypes = [];

    private readonly UiDefinitionBuilder _uiDefinitionBuilder;

    private readonly ConcurrentDictionary<ConfigurationInfo, string> _serializedSchemas = [];

    private readonly ConcurrentDictionary<Guid, WrappedJsonSchema> _wrappedSchemas = [];

    private readonly ConcurrentDictionary<Guid, IConfiguration> _loadedConfigurations = [];

    /// <summary>
    /// The configurations the current flow is reading from storage. It flows
    /// into the tasks a hook starts, so one of them asking for the
    /// configuration being read gets the instance being validated instead of
    /// waiting on the lock its own flow holds.
    /// </summary>
    private static readonly AsyncLocal<LoadScope?> _loadScope = new();

    private readonly ConcurrentDictionary<Guid, string> _savedMemoryConfigurations = [];

    /// <summary>
    ///   Each configuration type's ID, once its plugin is known, as looking
    ///   the plugin up walks every type in the assembly.
    /// </summary>
    private readonly ConcurrentDictionary<Type, Guid> _ids = [];

    private readonly Lazy<byte[]> _secretFingerprintKey;

    private bool _loaded = false;

    internal readonly Dictionary<Guid, Dictionary<string, string?>> InternalRestartPendingFor = [];

    internal readonly Dictionary<Guid, Dictionary<string, (string Override, string? Original)>> InternalLoadedEnvironmentVariables = [];

    public IReadOnlyDictionary<Guid, IReadOnlySet<string>> RestartPendingFor
    {
        get
        {
            // Saves on other threads replace entries while this is read.
            lock (InternalRestartPendingFor)
                return InternalRestartPendingFor.ToDictionary(a => a.Key, a => a.Value.Keys.ToHashSet() as IReadOnlySet<string>);
        }
    }

    public IReadOnlyDictionary<Guid, IReadOnlySet<string>> LoadedEnvironmentVariables => InternalLoadedEnvironmentVariables.ToDictionary(a => a.Key, a => a.Value.Keys.ToHashSet() as IReadOnlySet<string>);

    public event EventHandler<ConfigurationSavedEventArgs>? Saved;

    public event EventHandler<ConfigurationRequiresRestartEventArgs>? RequiresRestart;

    /// <summary>
    ///   The paths of a configuration's saved values that wait on a restart.
    /// </summary>
    /// <param name="configurationID">The configuration.</param>
    /// <returns>The paths, as the restart tracking keeps them.</returns>
    internal IReadOnlySet<string> GetRestartPendingPaths(Guid configurationID)
    {
        lock (InternalRestartPendingFor)
            return InternalRestartPendingFor.TryGetValue(configurationID, out var pending) ? pending.Keys.ToHashSet() : [];
    }

    /// <summary>
    ///   Forgets that saved values of a configuration wait on a restart, for
    ///   values the server applied in the same start it saved them.
    /// </summary>
    /// <param name="configurationID">The configuration.</param>
    /// <param name="paths">The values' paths, as the restart tracking keeps them.</param>
    internal void ForgetRestartPending(Guid configurationID, IEnumerable<string> paths)
    {
        bool hadPending, needsRestart;
        lock (InternalRestartPendingFor)
        {
            hadPending = InternalRestartPendingFor.Count > 0;
            if (InternalRestartPendingFor.TryGetValue(configurationID, out var pending))
            {
                foreach (var path in paths)
                    pending.Remove(path);
                if (pending.Count is 0)
                    InternalRestartPendingFor.Remove(configurationID);
            }

            needsRestart = InternalRestartPendingFor.Count > 0;
        }

        if (hadPending && !needsRestart)
            Task.Run(() => RequiresRestart?.Invoke(this, new() { RequiresRestart = false }));
    }

    public ConfigurationService(ILoggerFactory loggerFactory, IApplicationPaths applicationPaths, IPluginManager pluginManager)
    {
        _logger = loggerFactory.CreateLogger<ConfigurationService>();
        _loggerFactory = loggerFactory;
        _applicationPaths = applicationPaths;
        _pluginManager = pluginManager;
        _secretFingerprintKey = new(LoadOrCreateSecretFingerprintKey);
        _newtonsoftJsonSerializerSettings = ShokoJsonSerializers.CreateNewtonsoftSettings();
        _systemTextJsonSerializerOptions = ShokoJsonSerializers.CreateSystemTextJsonOptions();
        _draftNewtonsoftJsonSerializerSettings = ShokoJsonSerializers.CreateNewtonsoftSettings();
        _draftNewtonsoftJsonSerializerSettings.ContractResolver = DraftContractResolver.Instance;
        _draftSystemTextJsonSerializerOptions = ShokoJsonSerializers.CreateSystemTextJsonOptions();
        _draftSystemTextJsonSerializerOptions.Converters.Insert(0, new DraftMetadataGuidSystemTextJsonConverter());
        _jsonSchemaGenerator = new(_newtonsoftJsonSerializerSettings, _systemTextJsonSerializerOptions);
        _readOnlyProperties = new(_newtonsoftJsonSerializerSettings, _systemTextJsonSerializerOptions);
        _uiDefinitionBuilder = new(loggerFactory.CreateLogger<UiDefinitionBuilder>());

        var wrappedSchema = _jsonSchemaGenerator.GetSchemaForType(typeof(ServerSettings));
        wrappedSchema.Schema.Id = GetID(typeof(ServerSettings)).ToString();
        _wrappedSchemas[Guid.Empty] = wrappedSchema;
        _configurationTypes[Guid.Empty] = new(this)
        {
            // We first map the server settings to the empty guid because the id
            // namespace depends on the plugin info which is not available yet.
            ID = Guid.Empty,
            Path = Path.Join(_applicationPaths.DataPath, typeof(ServerSettings).GetCustomAttribute<StorageLocationAttribute>()!.RelativePath),
            Name = wrappedSchema.Schema.Title!,
            Description = string.Empty,
            HasCustomNewFactory = wrappedSchema.HasCustomNewFactory,
            HasCustomValidation = wrappedSchema.HasCustomValidation,
            HasCustomActions = wrappedSchema.HasCustomActions,
            HasCustomLoad = wrappedSchema.HasCustomLoad,
            HasCustomSave = wrappedSchema.HasCustomSave,
            HasLiveEdit = wrappedSchema.HasLiveEdit,
            Type = typeof(ServerSettings),
            ContextualType = typeof(ServerSettings).ToContextualType(),
            Schema = wrappedSchema.Schema,
            // We're not going to be using this before .AddParts is called.
            PluginInfo = null!,
        };
    }

    #region Configuration Info

    /// <summary>
    ///   Takes the configuration types of every loaded plugin, each tied to
    ///   the plugin of its assembly. A plugin's type that cannot be
    ///   registered is left out and reported, and so is every configuration
    ///   sharing its file with another.
    /// </summary>
    /// <param name="configurationTypes">The configuration types.</param>
    /// <param name="onFailure">Told the plugin and the error for each type left out.</param>
    public void AddParts(IEnumerable<Type> configurationTypes, Action<LocalPluginInfo, Exception> onFailure)
    {
        ArgumentNullException.ThrowIfNull(configurationTypes);
        AddParts(configurationTypes.Select(type => (type, _pluginManager.GetPluginInfo(type.Assembly)!)), onFailure);
    }

    /// <summary>
    ///   Takes the configuration types of every loaded plugin, each with the
    ///   plugin it belongs to. A plugin's type that cannot be registered is
    ///   left out and reported, and so is every configuration sharing its
    ///   file with another.
    /// </summary>
    /// <param name="configurationTypes">The configuration types, with their plugins.</param>
    /// <param name="onFailure">Told the plugin and the error for each type left out.</param>
    public void AddParts(IEnumerable<(Type ConfigurationType, LocalPluginInfo PluginInfo)> configurationTypes, Action<LocalPluginInfo, Exception> onFailure)
    {
        if (_loaded) return;
        _loaded = true;

        ArgumentNullException.ThrowIfNull(configurationTypes);

        _logger.LogInformation("Initializing service.");

        // Set the server settings to the proper ID before trying to enumerate the config type and definitions.
        var serverSettingsID = GetID(typeof(ServerSettings));
        var serverSettingsInfo = _configurationTypes[Guid.Empty];
        _configurationTypes[serverSettingsID] = new(this)
        {
            ID = serverSettingsID,
            Path = serverSettingsInfo.Path,
            Name = serverSettingsInfo.Name,
            Description = serverSettingsInfo.Description,
            HasCustomNewFactory = serverSettingsInfo.HasCustomNewFactory,
            HasCustomValidation = serverSettingsInfo.HasCustomValidation,
            HasCustomActions = serverSettingsInfo.HasCustomActions,
            HasCustomLoad = serverSettingsInfo.HasCustomLoad,
            HasCustomSave = serverSettingsInfo.HasCustomSave,
            HasLiveEdit = serverSettingsInfo.HasLiveEdit,
            Type = serverSettingsInfo.Type,
            ContextualType = serverSettingsInfo.ContextualType,
            Schema = serverSettingsInfo.Schema,
            PluginInfo = _pluginManager.GetPluginInfo<CorePlugin>()!,
        };
        _configurationTypes.TryRemove(Guid.Empty, out _);
        _serializedSchemas[_configurationTypes[serverSettingsID]] = _serializedSchemas[serverSettingsInfo];
        _serializedSchemas.TryRemove(serverSettingsInfo, out _);
        _wrappedSchemas[serverSettingsID] = _wrappedSchemas[Guid.Empty];
        _wrappedSchemas.TryRemove(Guid.Empty, out _);
        _loadedConfigurations[serverSettingsID] = _loadedConfigurations[Guid.Empty];
        _loadedConfigurations.TryRemove(Guid.Empty, out _);
        if (InternalLoadedEnvironmentVariables.TryGetValue(Guid.Empty, out var envVarDict))
        {
            InternalLoadedEnvironmentVariables[serverSettingsID] = envVarDict;
            InternalLoadedEnvironmentVariables.Remove(Guid.Empty, out _);
        }

        // Server settings saved before now were saved before the web host and the plugins read
        // them, so they already apply and are not waiting on a restart.
        lock (InternalRestartPendingFor)
            InternalRestartPendingFor.Remove(Guid.Empty);

        foreach (var (configurationType, pluginInfo) in configurationTypes)
        {
            if (configurationType == typeof(ServerSettings))
                continue;

            try
            {
                var id = GetID(configurationType, pluginInfo);
                _ids[configurationType] = id;
                var contextualType = configurationType.ToContextualType();
                var wrappedSchema = _jsonSchemaGenerator.GetSchemaForType(configurationType);
                wrappedSchema.Schema.Id = id.ToString();
                _wrappedSchemas[id] = wrappedSchema;
                var description = TypeReflectionExtensions.GetDescription(contextualType);
                var name = wrappedSchema.Schema.Title!;
                string? path = null;
                // If it's a base config then it should not have a path as it cannot be loaded or saved.
                if (!configurationType.IsAssignableTo(typeof(IBaseConfiguration)))
                {
                    if (contextualType.GetAttribute<StorageLocationAttribute>(false) is { } storageLocationAttribute)
                    {
                        if (storageLocationAttribute.InMemoryOnly)
                        {
                            path = null;
                        }
                        else if (!string.IsNullOrWhiteSpace(storageLocationAttribute.RelativePath))
                        {
                            var relativePath = storageLocationAttribute.RelativePath;
                            if (!relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                                relativePath += ".json";
                            path = Path.Join(_applicationPaths.DataPath, relativePath);
                        }
                        else if (!string.IsNullOrWhiteSpace(storageLocationAttribute.FileName))
                        {
                            var fileName = storageLocationAttribute.FileName;
                            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                                fileName += ".json";
                            path = Path.Join(PluginPathRules.GetConfigurationsPath(_applicationPaths, pluginInfo.ID), fileName);
                        }
                        else
                        {
                            var fileName = name
                                .RemoveInvalidPathCharacters()
                                .Replace(' ', '-')
                                .ToLower();
                            path = Path.Join(PluginPathRules.GetConfigurationsPath(_applicationPaths, pluginInfo.ID), fileName + ".json");
                        }
                    }
                    else
                    {
                        var fileName = name
                            .RemoveInvalidPathCharacters()
                            .Replace(' ', '-')
                            .ToLower();
                        path = Path.Join(PluginPathRules.GetConfigurationsPath(_applicationPaths, pluginInfo.ID), fileName + ".json");
                    }
                }

                _configurationTypes[id] = new(this)
                {
                    ID = id,
                    Path = path,
                    Name = name,
                    Description = description,
                    Type = configurationType,
                    ContextualType = contextualType,
                    HasCustomNewFactory = wrappedSchema.HasCustomNewFactory,
                    HasCustomValidation = wrappedSchema.HasCustomValidation,
                    HasCustomActions = wrappedSchema.HasCustomActions,
                    HasCustomLoad = wrappedSchema.HasCustomLoad,
                    HasCustomSave = wrappedSchema.HasCustomSave,
                    HasLiveEdit = wrappedSchema.HasLiveEdit,
                    Schema = wrappedSchema.Schema,
                    PluginInfo = pluginInfo,
                };

                if (IsMainConfiguration(pluginInfo, configurationType))
                    pluginInfo.ConfigurationInfo = _configurationTypes[id];
            }
            // The core's own types failing is not a plugin's failure to isolate.
            catch (Exception ex) when (pluginInfo.PluginType != typeof(CorePlugin))
            {
                onFailure(pluginInfo, ex);
            }
        }

        RemoveSharedFiles(onFailure);

        _logger.LogTrace("Loaded {ConfigurationCount} configurations.", _configurationTypes.Count);
    }

    /// <summary>
    ///   Leaves out every configuration whose file another configuration also
    ///   uses, compared ignoring case, and fails the plugins involved, each
    ///   told the others. Two configurations sharing a file would overwrite
    ///   each other.
    /// </summary>
    /// <param name="onFailure">Told the plugin and the error for each configuration left out.</param>
    /// <exception cref="InvalidOperationException">Only the core's own configurations share a file.</exception>
    private void RemoveSharedFiles(Action<LocalPluginInfo, Exception> onFailure)
    {
        var shared = _configurationTypes.Values
            .Where(info => info.Path is not null)
            .GroupBy(info => Path.GetFullPath(info.Path!), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToList();
        foreach (var group in shared)
        {
            var infos = group.ToList();
            var plugins = infos.Where(info => info.PluginInfo is { } pluginInfo && pluginInfo.PluginType != typeof(CorePlugin)).ToList();
            if (plugins.Count is 0)
                throw new InvalidOperationException($"The configurations {string.Join(", ", infos.Select(info => $"\"{info.Name}\""))} share the file \"{group.Key}\".");

            foreach (var info in plugins)
            {
                var others = infos.Where(other => other != info).Select(other => other.PluginInfo is { } otherPlugin ? $"\"{other.Name}\" of \"{otherPlugin.Name}\"" : $"\"{other.Name}\"");
                _configurationTypes.TryRemove(info.ID, out _);
                _wrappedSchemas.TryRemove(info.ID, out _);
                if (info.PluginInfo!.ConfigurationInfo == info)
                    info.PluginInfo.ConfigurationInfo = null;
                onFailure(info.PluginInfo, new InvalidOperationException($"The configuration \"{info.Name}\" shares its file \"{group.Key}\" with {string.Join(", ", others)}."));
            }
        }
    }

    /// <summary>
    ///   Checks whether the plugin declares the configuration type as its main
    ///   configuration through <see cref="IPlugin{TConfiguration}"/>.
    /// </summary>
    /// <param name="pluginInfo">The plugin owning the configuration type.</param>
    /// <param name="configurationType">The configuration type.</param>
    /// <returns><c>true</c> if it is the plugin's main configuration.</returns>
    private static bool IsMainConfiguration(LocalPluginInfo pluginInfo, Type configurationType)
        => pluginInfo.PluginType?.GetInterfaces()
            .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IPlugin<>) && i.GenericTypeArguments[0] == configurationType) ?? false;

    public ConfigurationProvider<TConfig> CreateProvider<TConfig>() where TConfig : class, IConfiguration, new()
        => new(this);

    public IEnumerable<ConfigurationInfo> GetAllConfigurationInfos()
        => _configurationTypes.Values
            .OrderByDescending(p => typeof(CorePlugin) == p.PluginInfo.PluginType)
            .ThenBy(p => p.PluginInfo.Name)
            .ThenBy(p => p.Name)
            .ThenBy(p => p.ID);

    public IReadOnlyList<ConfigurationInfo> GetConfigurationInfo(IPlugin plugin)
        => _configurationTypes.Values
            .Where(info => info.PluginInfo.ID == plugin.ID)
            .OrderBy(info => info.Name)
            .ThenBy(info => info.ID)
            .ToList();

    public ConfigurationInfo GetConfigurationInfo(Type type)
        => GetConfigurationInfo(GetID(type))!;

    public ConfigurationInfo GetConfigurationInfo<TConfig>() where TConfig : class, IConfiguration, new()
        => GetConfigurationInfo(GetID(typeof(TConfig)))!;

    public ConfigurationInfo? GetConfigurationInfo(Guid configurationId)
        => _configurationTypes.TryGetValue(configurationId, out var configInfo) ? configInfo : null;

    #endregion

    #region Validation

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(ConfigurationInfo info, string json)
    {
        // Validating a masked document has to judge the values that would
        // actually be stored, not the sentinels standing in for them. A secret
        // that cannot be restored is itself a validation error, so it is
        // reported rather than thrown here.
        if (ConfigurationSecrets.ContainsSecrets(info.Type))
        {
            var (restored, secretErrors) = RestoreMaskedSecrets(JToken.Parse(json), GetCurrentToken(info), info.Type);
            if (secretErrors.Count > 0)
                return secretErrors;
            json = restored.ToJson();
        }

        try
        {
            var (_, errors) = ((JToken, Dictionary<string, IReadOnlyList<string>>))typeof(ConfigurationService)
                .GetMethod(nameof(ValidateInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, json, null, false, false])!;
            return errors;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(ConfigurationInfo info, IConfiguration config)
    {
        var json = Serialize(config);
        try
        {
            var (_, errors) = ((JToken, Dictionary<string, IReadOnlyList<string>>))typeof(ConfigurationService)
                .GetMethod(nameof(ValidateInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, json, config, false, false])!;
            return errors;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Validate<TConfig>(TConfig config) where TConfig : class, IConfiguration, new()
        => ValidateInternal(GetConfigurationInfo<TConfig>(), SerializeInternal(config), config).Errors;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(string json, JsonSchema schema)
    {
        var (token, results) = new JsonSchemaValidatorBase().Validate(json, schema);
        var errorDict = new Dictionary<string, List<string>>();
        foreach (var error in GetAllValidationErrorsForCollection(results))
        {
            // Ignore the "$schema" property at the root of the document if it is present.
            if (error is { Path: "#/$schema", Property: "$schema", Kind: ValidationErrorKind.NoAdditionalPropertiesAllowed })
                continue;

            var path = string.IsNullOrEmpty(error.Path) ? string.Empty : error.Path.StartsWith("#/") ? error.Path[2..] : error.Path;
            if (!errorDict.TryGetValue(path, out var errorList))
                errorDict[path] = errorList = [];

            errorList.Add(GetErrorMessage(error));
        }
        return errorDict.Select(a => KeyValuePair.Create(a.Key, (IReadOnlyList<string>)a.Value)).ToDictionary();
    }

    private (JToken Token, Dictionary<string, IReadOnlyList<string>> Errors) ValidateInternal<TConfig>(ConfigurationInfo info, string json, TConfig? config, bool saveValidation = false, bool loadValidation = false) where TConfig : class, IConfiguration, new()
    {
        var (token, results) = new ShokoJsonSchemaValidator<TConfig>(this._logger, this, info, _loadedConfigurations.TryGetValue(info.ID, out var config0) ? (config0 as TConfig) ?? config : config, saveValidation, loadValidation).Validate(json);
        if (loadValidation)
            json = token.ToJson();

        var errorDict = new Dictionary<string, List<string>>();
        foreach (var error in GetAllValidationErrorsForCollection(results))
        {
            // Ignore the "$schema" property at the root of the document if it is present.
            if (error is { Path: "#/$schema", Property: "$schema", Kind: ValidationErrorKind.NoAdditionalPropertiesAllowed })
                continue;

            var path = string.IsNullOrEmpty(error.Path) ? string.Empty : error.Path.StartsWith("#/") ? error.Path[2..] : error.Path;
            if (!errorDict.TryGetValue(path, out var errorList))
                errorDict[path] = errorList = [];

            errorList.Add(GetErrorMessage(error));
        }

        // The schema only checks the shape of the document, so a value it lets
        // through, such as an unknown metadata source, may still fail to read.
        if (errorDict.Count is 0 && config is null)
        {
            config = TryDeserializeInternal<TConfig>(json, out var errorPath, out var errorMessage);
            if (config is null)
                errorDict[errorPath] = [errorMessage];
        }

        if (errorDict.Count is 0 && typeof(TConfig).IsAssignableTo(typeof(IConfigurationWithCustomValidation<TConfig>)))
        {
            // A hook loading the configuration its flow is reading gets the instance it judges.
            if (_loadScope.Value is { IsClosed: false } scope && scope.Loading.ContainsKey(info.ID))
                scope.Loading[info.ID] = config;

            try
            {
                errorDict = ((IReadOnlyDictionary<string, IReadOnlyList<string>>)typeof(TConfig)
                    .GetMethod(nameof(IConfigurationWithCustomValidation<TConfig>.Validate), BindingFlags.Public | BindingFlags.Static)!
                    .Invoke(null, [config, this, _pluginManager])!).ToDictionary(a => a.Key, a => a.Value.ToList());
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }

        // The Validate hook judges every document about to be stored, so a
        // Save hook or a plain save never sees one it would refuse.
        if (errorDict.Count is 0 && !loadValidation && info.HasCustomValidation && config is not null)
        {
            var result = PerformReactiveActionInternal(
                _loggerFactory,
                _pluginManager,
                this,
                info,
                config,
                string.Empty,
                ConfigurationActionType.Validate,
                ReactiveEventType.All,
                null,
                null
            );
            if (result.ValidationErrors is { Count: > 0 } hookErrors)
                errorDict = hookErrors.ToDictionary(a => a.Key, a => a.Value.ToList());
        }

        if (errorDict.Count > 0)
        {
            _logger.LogTrace("Configuration validation failed for {Type} with {ErrorCount} errors.", info.Name, errorDict.Sum(a => a.Value.Count));
            foreach (var (path, messages) in errorDict)
                _logger.LogError("Configuration validation failed for {Type} at \"{Path}\": {Message}", info.Name, path, string.Join(", ", messages));
        }

        return (token, errorDict.Select(a => KeyValuePair.Create(a.Key, (IReadOnlyList<string>)a.Value)).ToDictionary());
    }

    private static IEnumerable<ValidationError> GetAllValidationErrorsForCollection(ICollection<ValidationError> errors)
    {
        foreach (var error in errors)
        {

            switch (error)
            {
                case MultiTypeValidationError multiTypeValidationError:
                {
                    yield return error;
                    foreach (var (type, collection) in multiTypeValidationError.Errors)
                        foreach (var subError in GetAllValidationErrorsForCollection(collection))
                            yield return subError;
                    break;
                }

                case ChildSchemaValidationError childSchemaValidationError:
                {
                    // Only emit the error if it's not 'not one of' and the inner error is not a 'null expected'.
                    var childErrors = childSchemaValidationError.Errors.ToDictionary();
                    if (childSchemaValidationError.Kind is ValidationErrorKind.NotOneOf && childErrors.Count > 1 && childErrors.FirstOrDefault(kp => kp.Value.Count == 1 && kp.Value.First().Kind is ValidationErrorKind.NullExpected).Key is { } errorSchema)
                        childErrors.Remove(errorSchema);
                    else
                        yield return error;
                    foreach (var (schema, collection) in childErrors)
                        foreach (var subError in GetAllValidationErrorsForCollection(collection))
                            yield return subError;
                    break;
                }

                default:
                {
                    yield return error;
                    break;
                }
            }
        }
    }

    private static string GetErrorMessage(ValidationError validationError)
    {
        return validationError.Kind switch
        {
            (ValidationErrorKind)1_003 => "Unable to load environment variables multiple times for the same configuration.",
            (ValidationErrorKind)1_002 => "Failed to parse environment variable.",
            (ValidationErrorKind)1_001 => "Unable to set value when an environment variable override is in use.",
            _ => TypeReflectionExtensions.GetDisplayName(validationError.Kind.ToString()),
        };
    }

    #endregion

    #region Actions

    public ConfigurationActionResult PerformCustomAction(ConfigurationInfo info, IConfiguration configuration, string path, string actionID, IUser? user = null, Uri? uri = null)
    {
        try
        {
            return (ConfigurationActionResult)typeof(ConfigurationService)
                .GetMethod(nameof(PerformCustomActionInternal), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(configuration.GetType())
                .Invoke(this, [_loggerFactory, _pluginManager, this, info, configuration, path, actionID, user, uri])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public ConfigurationActionResult PerformCustomAction<TConfig>(TConfig configuration, string path, string actionID, IUser? user = null, Uri? uri = null) where TConfig : class, IConfiguration, new()
        => PerformCustomActionInternal(_loggerFactory, _pluginManager, this, GetConfigurationInfo<TConfig>(), configuration, path, actionID, user, uri);

    private static ConfigurationActionResult PerformCustomActionInternal<TConfig>(
        ILoggerFactory loggerFactory,
        IPluginManager pluginManager,
        IConfigurationService configurationService,
        ConfigurationInfo info,
        TConfig configuration,
        string path,
        string actionID,
        IUser? user,
        Uri? uri
    ) where TConfig : class, IConfiguration, new()
    {
        var (type, schema, target, methodInfo, _) = GetContextualTypeForConfigurationInfo(info, path, configuration, actionID: actionID);
        if (target is null || methodInfo is null)
            return new($"Unable to find action with ID \"{actionID}\" for configuration \"{info.Name}\"", DisplayColorTheme.Warning);

        return RunAction(loggerFactory, pluginManager, configurationService, info, configuration, path, target, methodInfo, schema, type, ReactiveEventType.All, user, uri);
    }

    public Task<IReadOnlyList<UiOption>> GetOptionsAsync(
        ConfigurationInfo info,
        IConfiguration configuration,
        string path,
        IUser? user = null,
        Uri? uri = null
    )
    {
        try
        {
            return (Task<IReadOnlyList<UiOption>>)typeof(ConfigurationService)
                .GetMethod(nameof(GetOptionsInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(configuration.GetType())
                .Invoke(this, [info, configuration, path, user, uri])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public Task<IReadOnlyList<UiOption>> GetOptionsAsync<TConfig>(
        TConfig configuration,
        string path,
        IUser? user = null,
        Uri? uri = null
    ) where TConfig : class, IConfiguration, new()
        => GetOptionsInternal(GetConfigurationInfo<TConfig>(), configuration, path, user, uri);

    private Task<IReadOnlyList<UiOption>> GetOptionsInternal<TConfig>(
        ConfigurationInfo info,
        TConfig configuration,
        string path,
        IUser? user,
        Uri? uri
    ) where TConfig : class, IConfiguration, new()
    {
        var request = UiOptionsProvider.Resolve(configuration, path, info.Type.IsAssignableTo(typeof(INewtonsoftJsonConfiguration)));

        // The provider is handed what a custom action is, so one written for
        // either reads the same.
        var logger = _loggerFactory.CreateLogger<TConfig>();
        var context = new ConfigurationActionContext<TConfig>
        {
            Logger = logger,
            Configuration = configuration,
            Info = info,
            ConfigurationService = this,
            PluginManager = _pluginManager,
            Path = path,
            ReactiveEventType = ReactiveEventType.All,
            Schema = info.Schema,
            Type = request.Owner.GetType().ToContextualType(),
            User = user,
            Uri = uri,
        };
        Func<object?, JToken?> convert = _wrappedSchemas.TryGetValue(info.ID, out var wrapped) && wrapped.EmitContext is { } emitContext
            ? emitContext.ConvertToken
            : value => value is null ? null : JToken.FromObject(value);
        return UiOptionsProvider.InvokeAsync(
            request.Method,
            _pluginManager,
            request.Owner,
            [logger, path, info, configuration, context, user, uri],
            convert,
            request.Key
        );
    }

    public ConfigurationActionResult PerformReactiveAction(ConfigurationInfo info, IConfiguration configuration, string path, ConfigurationActionType actionType, ReactiveEventType reactiveEventType = ReactiveEventType.All, IUser? user = null, Uri? uri = null)
    {
        try
        {
            return (ConfigurationActionResult)typeof(ConfigurationService)
                .GetMethod(nameof(PerformReactiveActionInternal), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(configuration.GetType())
                .Invoke(this, [_loggerFactory, _pluginManager, this, info, configuration, path, actionType, reactiveEventType, user, uri])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public ConfigurationActionResult PerformReactiveAction<TConfig>(TConfig configuration, string path, ConfigurationActionType actionType, ReactiveEventType reactiveEventType = ReactiveEventType.All, IUser? user = null, Uri? uri = null) where TConfig : class, IConfiguration, new()
        => PerformReactiveActionInternal(_loggerFactory, _pluginManager, this, GetConfigurationInfo<TConfig>(), configuration, path, actionType, reactiveEventType, user, uri);

    private static ConfigurationActionResult PerformReactiveActionInternal<TConfig>(
        ILoggerFactory loggerFactory,
        IPluginManager pluginManager,
        IConfigurationService configurationService,
        ConfigurationInfo info,
        TConfig configuration,
        string path,
        ConfigurationActionType actionType,
        ReactiveEventType reactiveEventType,
        IUser? user,
        Uri? uri
    ) where TConfig : class, IConfiguration, new()
    {
        List<ReactiveTarget> chain;
        try
        {
            chain = GetContextualTypeForConfigurationInfo(info, path, configuration, actionType: actionType, reactiveEventType: reactiveEventType).Chain;
        }
        catch (InvalidConfigurationActionException) when (actionType is ConfigurationActionType.LiveEdit)
        {
            // A live edit is raised by the client's draft, which legitimately
            // runs ahead of the document it posted: a row being composed is not
            // in it yet. Nothing to react to is not an error, the same as having
            // no handler at all.
            return new();
        }

        // In case we're unable to find the reactive action requested, silently return as to not spam the client UI as we do for custom actions.
        if (chain.Count is 0)
            return new();

        // Innermost first, so the handler nearest the edit computes and the ones
        // around it see what it decided. They all hold the same configuration
        // instance, so the document merges itself; only what each one says about
        // it has to be collected.
        var results = new List<ConfigurationActionResult>();
        var result = new ConfigurationActionResult();
        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var handler = chain[index];
            result = RunAction(
                loggerFactory,
                pluginManager,
                configurationService,
                info,
                configuration,
                path,
                handler.Value,
                handler.Method,
                handler.Schema,
                handler.Type,
                reactiveEventType,
                user,
                uri,
                result
            );
            results.Add(result);
        }

        return results.Count is 1 ? results[0] : Combine(results);
    }

    #region Actions | Internals

    [GeneratedRegex(@"(?<!\\)\.")]
    private static partial Regex SplitPathToPartsRegex();

    [GeneratedRegex(@"(?<!\\)""")]
    private static partial Regex InvalidQuoteRegex();

    [GeneratedRegex(@"(?<=\w|\]|^)\[", RegexOptions.Compiled | RegexOptions.ECMAScript)]
    private static partial Regex IndexNotationFixRegex();

    /// <summary>
    ///   Splits a member path into its parts: member names, list indices such
    ///   as <c>[0]</c> and dictionary keys such as <c>["Key"]</c>.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The parts, in order.</returns>
    internal static string[] SplitPath(string path)
        => path.Replace(IndexNotationFixRegex(), ".[").Split(SplitPathToPartsRegex(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    ///   Finds the handler a class declares for a lifecycle hook.
    /// </summary>
    /// <remarks>
    ///   Only <see cref="ConfigurationActionType.LiveEdit"/> is raised by an
    ///   event, so it is the only hook an event type narrows.
    /// </remarks>
    /// <param name="type">The class to search.</param>
    /// <param name="actionType">The hook being run.</param>
    /// <param name="reactiveEventType">The event that raised it.</param>
    /// <returns>The handler, or <c>null</c> when the class declares none.</returns>
    internal static MethodInfo? FindHookHandler(ContextualType type, ConfigurationActionType actionType, ReactiveEventType reactiveEventType)
    {
        if (actionType is not ConfigurationActionType.LiveEdit)
            return FindHandler(type, actionType, null);

        // A handler that named the event wins, and one that named none stands
        // in for it.
        return FindHandler(type, actionType, reactiveEventType) ??
            (reactiveEventType is ReactiveEventType.All ? null : FindHandler(type, actionType, ReactiveEventType.All));
    }

    private static MethodInfo? FindHandler(ContextualType type, ConfigurationActionType actionType, ReactiveEventType? reactiveEventType)
        => type.Methods
            .FirstOrDefault(method => method.GetAttribute<ConfigurationActionAttribute>(false) is { } attribute &&
                attribute.ActionType == actionType &&
                (reactiveEventType is not { } eventType || Handles(attribute, eventType)))
            ?.MethodInfo;

    /// <summary>
    ///   Whether a handler named the event, where naming none stands for all of
    ///   them.
    /// </summary>
    private static bool Handles(ConfigurationActionAttribute attribute, ReactiveEventType eventType)
        => attribute.Events is not { Length: > 0 } events
            ? eventType is ReactiveEventType.All
            : events.Contains(eventType);

    /// <summary>
    ///   One handler the edited path passes through, with the instance it is
    ///   declared on.
    /// </summary>
    /// <param name="Value">The instance to invoke it on.</param>
    /// <param name="Method">The handler.</param>
    /// <param name="Type">The type it is declared on.</param>
    /// <param name="Schema">That type's schema node.</param>
    private sealed record ReactiveTarget(object Value, MethodInfo Method, ContextualType Type, JsonSchema Schema);

    /// <summary>
    ///   Collects what every handler in the chain said about the edit.
    /// </summary>
    /// <remarks>
    ///   They share the configuration instance, so the document is already
    ///   whatever they left it as; what needs collecting is everything each one
    ///   said alongside it. Messages keep the order they were produced in, and
    ///   a handler that returned a fresh result loses nothing it added.
    /// </remarks>
    /// <param name="results">The results, innermost first.</param>
    /// <returns>The combined result.</returns>
    private static ConfigurationActionResult Combine(IReadOnlyList<ConfigurationActionResult> results)
    {
        var validationErrors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var errors in results.Select(x => x.ValidationErrors).OfType<IReadOnlyDictionary<string, IReadOnlyList<string>>>())
        {
            foreach (var (key, messages) in errors)
                validationErrors[key] = validationErrors.TryGetValue(key, out var existing) ? [.. existing, .. messages] : messages;
        }

        return new()
        {
            Configuration = results.Select(x => x.Configuration).LastOrDefault(x => x is not null),
            Messages = [.. results.SelectMany(x => x.Messages)],
            ValidationErrors = validationErrors.Count > 0 ? validationErrors : null,
            KeepExistingValidationErrors = results.Any(x => x.KeepExistingValidationErrors),
            Redirect = results.Select(x => x.Redirect).FirstOrDefault(x => x is not null),
            Refresh = results.Any(x => x.Refresh),
            ShowSaveMessage = results.Any(x => x.ShowSaveMessage),
        };
    }

    /// <summary>
    ///   Whether a handler declared an interest in the member the path goes on
    ///   to name.
    /// </summary>
    /// <remarks>
    ///   A handler that named no members watches everything below it, and one
    ///   whose path ends here is kept: the request stopped at this type without
    ///   saying which of its members changed, so there is nothing to filter on.
    /// </remarks>
    private static bool Watches(ContextualType type, MethodInfo method, string[] remainingParts, bool isNewtonsoftJson)
    {
        if (method.GetCustomAttribute<ConfigurationActionAttribute>(false) is not { ReactiveMembers: { Length: > 0 } watched })
            return true;
        if (remainingParts.Length is 0)
            return true;

        return watched.Any(member => Covers(type, member, remainingParts, isNewtonsoftJson));
    }

    /// <summary>
    ///   Whether one watched member name, which may descend into a nested
    ///   class, lines up with the path still to be walked.
    /// </summary>
    private static bool Covers(ContextualType type, string member, string[] remainingParts, bool isNewtonsoftJson)
    {
        var current = type;
        var segments = member.Split('.');
        for (var index = 0; index < segments.Length; index++)
        {
            // The path ran out before the name did, so the edit is somewhere
            // inside what this handler watches.
            if (index >= remainingParts.Length)
                return true;
            if (current.Properties.FirstOrDefault(x => string.Equals(x.Name, segments[index], StringComparison.Ordinal)) is not { } property)
                return false;
            if (!string.Equals(GetJsonName(property, isNewtonsoftJson), remainingParts[index], StringComparison.Ordinal))
                return false;

            current = property.PropertyType;
        }

        return true;
    }

    private static (ContextualType Type, JsonSchema Schema, object? Target, MethodInfo? Method, List<ReactiveTarget> Chain) GetContextualTypeForConfigurationInfo(ConfigurationInfo info, string path, object config, ConfigurationActionType? actionType = null, string? actionID = null, ReactiveEventType reactiveEventType = ReactiveEventType.All)
    {
        var schema = info.Schema;
        var type = info.ContextualType;
        var value = config;
        var innovationValue = (object?)null;
        var innovationMethodInfo = (MethodInfo?)null;
        var chain = new List<ReactiveTarget>();
        var isNewtonsoftJson = info.Type.IsAssignableTo(typeof(INewtonsoftJsonConfiguration));
        var parts = SplitPath(path);
        if (actionType is { } rootActionType && reactiveEventType is not ReactiveEventType.NewValue &&
            FindHookHandler(type, rootActionType, reactiveEventType) is { } rootMethod &&
            Watches(type, rootMethod, parts, isNewtonsoftJson))
        {
            innovationValue = value;
            innovationMethodInfo = rootMethod;
            chain.Add(new(value, rootMethod, type, schema));
        }

        while (parts.Length > 0)
        {
            // `part` can be in the format 'Part', '[0]', or '["Part"]', where
            // the first is a property name, the second is an array index, and
            // the third is a dictionary key.
            var part = parts[0];
            parts = parts[1..];
            if (part[0] == '[')
            {
                if (part[^1] != ']' || part.Length < 3 || part[^2] == '\\')
                    throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));

                // Dictionary
                if (part[1] == '"')
                {
                    // Make sure the dictionary key is a valid string
                    if (part[^2] != '"' || path.Length < 5 || path[^3] == '\\' || InvalidQuoteRegex().IsMatch(part[2..^2]))
                        throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));

                    if (schema.AdditionalItemsSchema is null || !(type.IsAssignableToTypeName("IReadOnlyDictionary", TypeNameStyle.Name) || type.IsAssignableToTypeName("IDictionary", TypeNameStyle.Name)))
                        throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));


                    schema = schema.AdditionalItemsSchema.Reference is { } referencedSchema2
                        ? referencedSchema2 : schema.AdditionalItemsSchema;
                    type = type.GenericArguments[1];

                    var key = part[2..^2];
                    if (value is IReadOnlyDictionary<string, object> dictionary)
                        value = dictionary[key];
                    else if (value is IDictionary<string, object> dictionary2)
                        value = dictionary2[key];
                    else
                        throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));
                }
                // Array
                else
                {
                    if (
                        schema.Item is null ||
                        type.GenericArguments.Length == 0 ||
                        !type.IsAssignableToTypeName("IEnumerable", TypeNameStyle.Name)
                    )
                        throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));

                    schema = schema.Item.Reference is { } referencedSchema1 ? referencedSchema1 : schema.Item;
                    type = type.GenericArguments[0];
                    if (value is IEnumerable<object> enumerable)
                    {
                        try
                        {
                            value = enumerable.ElementAt(int.Parse(part[1..^1]));
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));
                        }
                    }
                    else
                    {
                        throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));
                    }
                }
            }
            // Classes
            else
            {
                schema = schema.Properties.TryGetValue(part, out var propertySchema)
                    ? propertySchema.Reference is { } referencedSchema0 ? referencedSchema0 : propertySchema
                    : throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));
                var propertyInfo = type.Properties.FirstOrDefault(x => GetJsonName(x, isNewtonsoftJson) == part) ??
                    throw new InvalidConfigurationActionException($"Invalid path \"{path}\"", nameof(path));
                value = propertyInfo.GetValue(value);
                type = propertyInfo.PropertyType;
            }

            if (actionType is ConfigurationActionType.LiveEdit && reactiveEventType is not ReactiveEventType.NewValue &&
                FindHookHandler(type, ConfigurationActionType.LiveEdit, reactiveEventType) is { } nestedMethod &&
                value is not null && Watches(type, nestedMethod, parts, isNewtonsoftJson))
            {
                innovationValue = value;
                innovationMethodInfo = nestedMethod;
                chain.Add(new(value, nestedMethod, type, schema));
            }
        }

        if (!actionType.HasValue)
        {
            if (string.IsNullOrEmpty(actionID))
                throw new InvalidConfigurationActionException($"Invalid action with ID \"{actionID}\" for path \"{path}\"", nameof(actionID));
            // Only a method registered as a custom action can be invoked as
            // one; any other method of the same name is the class's own.
            var method = type.Methods
                .FirstOrDefault(method => string.Equals(method.Name, actionID, StringComparison.Ordinal) &&
                    method.GetAttribute<CustomActionAttribute>(false) is not null);
            if (method is not null)
            {
                innovationValue = value;
                innovationMethodInfo = method.MethodInfo;
            }
        }
        else if (actionType is ConfigurationActionType.LiveEdit && reactiveEventType is ReactiveEventType.NewValue &&
            FindHookHandler(type, ConfigurationActionType.LiveEdit, ReactiveEventType.NewValue) is { } newValueMethod)
        {
            innovationValue = value;
            innovationMethodInfo = newValueMethod;
            if (value is not null)
                chain.Add(new(value, newValueMethod, type, schema));
        }

        return (type, schema, innovationValue, innovationMethodInfo, chain);
    }

    public static string GetJsonName(ContextualPropertyInfo property, bool isNewtonsoftJson)
    {
        if (isNewtonsoftJson)
        {
            if (property.GetAttribute<JsonPropertyAttribute>(false) is { } jsonPropertyAttribute)
                return jsonPropertyAttribute.PropertyName ?? property.Name;
        }
        else
        {
            if (property.GetAttribute<JsonPropertyNameAttribute>(false) is { } jsonPropertyNameAttribute)
                return jsonPropertyNameAttribute.Name ?? property.Name;
        }

        return property.Name;
    }

    private static ConfigurationActionResult RunAction<TConfig>(
        ILoggerFactory loggerFactory,
        IPluginManager pluginManager,
        IConfigurationService configurationService,
        ConfigurationInfo info,
        TConfig configuration,
        string path,
        object target,
        MethodInfo methodInfo,
        JsonSchema schema,
        ContextualType type,
        ReactiveEventType reactiveEventType,
        IUser? user,
        Uri? uri,
        ConfigurationActionResult? previousResult = null
    ) where TConfig : class, IConfiguration, new()
    {
        var logger = loggerFactory.CreateLogger<TConfig>();
        var result = previousResult ?? new();
        var genericContext = new ConfigurationActionContext<TConfig>
        {
            Logger = logger,
            Configuration = configuration,
            Info = info,
            ConfigurationService = configurationService,
            PluginManager = pluginManager,
            Path = path,
            ReactiveEventType = reactiveEventType,
            Schema = schema,
            Type = type,
            User = user,
            Uri = uri,
            PreviousResult = result,
        };
        var argumentList = new object?[] {
          logger,
          path,
          reactiveEventType,
          info,
          configuration,
          genericContext,
          schema,
          type,
          user,
          uri,
          result,
        };
        return methodInfo.Invoke<ConfigurationActionResult>(pluginManager, target, argumentList) ?? new();
    }

    #endregion

    #endregion

    #region New

    public IConfiguration New(ConfigurationInfo info)
    {
        try
        {
            return (IConfiguration)typeof(ConfigurationService)
                .GetMethod(nameof(NewInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public TConfig New<TConfig>() where TConfig : class, IConfiguration, new()
        => NewInternal<TConfig>();

    private TConfig NewInternal<TConfig>() where TConfig : class, IConfiguration, new()
    {
        var info = GetConfigurationInfo<TConfig>();
        if (typeof(TConfig).IsAssignableTo(typeof(IConfigurationWithNewFactory<TConfig>)))
            return (TConfig)typeof(TConfig).GetMethod(nameof(IConfigurationWithNewFactory<TConfig>.New), BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [this, _pluginManager])!;

        return new TConfig();
    }

    #endregion

    #region Load

    public IConfiguration Load(ConfigurationInfo info, bool copy = false)
    {
        try
        {
            return (IConfiguration)typeof(ConfigurationService)
                .GetMethod(nameof(LoadInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, copy])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public TConfig Load<TConfig>(bool copy = false) where TConfig : class, IConfiguration, new()
        => LoadInternal<TConfig>(GetConfigurationInfo<TConfig>(), copy);

    private TConfig LoadInternal<TConfig>(ConfigurationInfo info, bool copy) where TConfig : class, IConfiguration, new()
    {
        if (info.IsBase)
            return New<TConfig>();

        if (_loadedConfigurations.GetValueOrDefault(info.ID) is TConfig config)
            return copy ? config.DeepClone() : config;

        // A configuration is only cached once it is read and validated, so a
        // hook loading it during that, on its own thread or in a task it waits
        // on, would read it again without end, or wait on the lock its own
        // flow holds. On a load, the stored settings are the ones being
        // validated, so the hook gets those.
        var scope = _loadScope.Value is { IsClosed: false } openScope ? openScope : null;
        if (scope is not null && scope.Loading.TryGetValue(info.ID, out var loadingConfig))
        {
            if (loadingConfig is TConfig inFlight)
                return copy ? inFlight.DeepClone() : inFlight;

            throw new InvalidOperationException($"The configuration \"{info.Name}\" was asked for while it is being loaded, before it could be read.");
        }

        // Two flows finding nothing cached would both read it, and the one
        // finishing last would replace the instance the other handed out.
        lock (info)
        {
            if (_loadedConfigurations.GetValueOrDefault(info.ID) is TConfig loaded)
                return copy ? loaded.DeepClone() : loaded;

            var ownsScope = scope is null;
            if (ownsScope)
                _loadScope.Value = scope = new();

            scope!.Loading[info.ID] = null;
            try
            {
                return LoadFromStorage<TConfig>(info, copy);
            }
            finally
            {
                scope.Loading.TryRemove(info.ID, out _);
                if (ownsScope)
                {
                    // A task the hooks started may outlive the load, so it
                    // must not take a later load for this one.
                    scope.IsClosed = true;
                    _loadScope.Value = null;
                }
            }
        }
    }

    /// <summary>
    /// The configurations one flow is reading, shared with the tasks started
    /// during the read, and closed once the read that opened it ends.
    /// </summary>
    private sealed class LoadScope
    {
        /// <summary>The configurations being read, with the instance being validated once there is one.</summary>
        public ConcurrentDictionary<Guid, IConfiguration?> Loading { get; } = [];

        /// <summary>Whether the read that opened it has ended.</summary>
        public volatile bool IsClosed;
    }

    private TConfig LoadFromStorage<TConfig>(ConfigurationInfo info, bool copy) where TConfig : class, IConfiguration, new()
    {
        TConfig config;
        string json;
        if (info.Path is null || !File.Exists(info.Path))
        {
            config = New<TConfig>();
            json = SerializeInternal(config);
            SaveInternal(info, json, config, SaveOrigin.Defaults);
            var (defaultsToken, defaultsErrors) = ValidateInternal(info, json, config, loadValidation: true);
            config = DeserializeInternal<TConfig>(defaultsToken.ToJson());
            _loadedConfigurations[info.ID] = config;
            if (defaultsErrors.Count > 0)
                throw new ConfigurationValidationException("load", info, defaultsErrors);
            return copy ? config.DeepClone() : config;
        }

        var hasMigrated = false;
        json = File.ReadAllText(info.Path);
        if (typeof(TConfig).IsAssignableTo(typeof(IConfigurationWithMigrations)))
        {
            var migratedJson = (string)typeof(TConfig)
                .GetMethod(nameof(IConfigurationWithMigrations.ApplyMigrations), BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [json, _applicationPaths])!;

            hasMigrated = !string.Equals(json, migratedJson, StringComparison.Ordinal);
            if (hasMigrated)
                json = migratedJson;
        }

        var selectsMigratedJson = LegacySelectComponentMigration.Apply(json);
        if (!string.Equals(json, selectsMigratedJson, StringComparison.Ordinal))
        {
            hasMigrated = true;
            json = selectsMigratedJson;
        }

        EnsureSchemaExists(info);

        var (token, errors) = ValidateInternal<TConfig>(info, json, null, loadValidation: true);
        if (errors.Count > 0)
            throw new ConfigurationValidationException("load", info, errors);

        // The validated document carries the environment overrides, which the save expects and keeps off the disk.
        json = token.ToJson();
        config = DeserializeInternal<TConfig>(json);
        _loadedConfigurations[info.ID] = config;

        if (hasMigrated)
            SaveInternal<TConfig>(info, json, origin: SaveOrigin.Migration);

        return copy ? config.DeepClone() : config;
    }

    #endregion

    #region Save

    public bool Save(ConfigurationInfo info, IConfiguration config)
    {
        try
        {
            return (bool)typeof(ConfigurationService)
                .GetMethod(nameof(SaveInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, Serialize(config), config, SaveOrigin.Caller])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public bool Save(ConfigurationInfo info, string json)
    {
        try
        {
            return (bool)typeof(ConfigurationService)
                .GetMethod(nameof(SaveInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, json, null, SaveOrigin.Caller])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public bool Save<TConfig>() where TConfig : class, IConfiguration, new()
        => Save(Load<TConfig>());

    public bool Save<TConfig>(TConfig config) where TConfig : class, IConfiguration, new()
        => SaveInternal(GetConfigurationInfo<TConfig>(), SerializeInternal(config), config);

    public bool Save<TConfig>(string json) where TConfig : class, IConfiguration, new()
        => SaveInternal<TConfig>(GetConfigurationInfo<TConfig>(), json);

    /// <summary>
    ///   Why a configuration is written: a caller saved it, or a load wrote the
    ///   defaults of a configuration without a file, or the migrations it ran.
    /// </summary>
    private enum SaveOrigin
    {
        Caller,
        Defaults,
        Migration,
    }

    private bool SaveInternal<TConfig>(ConfigurationInfo info, string originalJson, TConfig? config = null, SaveOrigin origin = SaveOrigin.Caller) where TConfig : class, IConfiguration, new()
    {
        if (info.IsBase)
            return false;

        // Put the stored secrets back before anything validates the document, so
        // a required secret is never judged on a sentinel that is about to be
        // replaced, nor faulted on a property the sender never touched.
        if (ConfigurationSecrets.ContainsSecrets(info.Type))
        {
            var restored = RestoreMaskedSecrets(info, JToken.Parse(originalJson), out var restoredAnything);
            if (restoredAnything)
            {
                originalJson = restored.ToJson();
                // The instance we were handed still holds the masked values, so it
                // can no longer stand in for the document we are about to store.
                config = null;
            }
        }

        var storedJson = AddSchemaProperty(info, originalJson);
        var pendingRestart = InternalRestartPendingFor.Count > 0;
        var (token, errors) = ValidateInternal(info, storedJson, config, saveValidation: true);
        if (errors.Count > 0)
            throw new ConfigurationValidationException("save", info, errors);

        // Read-only properties, such as values computed for display, are
        // written for the UI but never read back, so they are not stored.
        StripReadOnlyProperties(token, info.Type);
        storedJson = token.ToJson();
        string? previousJson = null;
        lock (info)
        {
            if (info.Path is null)
            {
                if (_savedMemoryConfigurations.TryGetValue(info.ID, out var oldJson) && oldJson is not null && oldJson.Equals(storedJson, StringComparison.Ordinal))
                {
                    _logger.LogTrace("In-memory configuration for {Name} is unchanged. Skipping save.", info.Name);
                    return false;
                }

                previousJson = oldJson;

                _logger.LogTrace("Saving in-memory configuration for {Name}.", info.Name);
                _savedMemoryConfigurations[info.ID] = storedJson;
                _logger.LogTrace("Saved in-memory configuration for {Name}.", info.Name);
            }
            else if (info.PluginInfo is { IsInstalled: false, IsEnabled: false })
            {
                _logger.LogWarning("Unable to save a physical copy of the configuration for {Name} after plugin has been uninstalled. Skipping save.", info.Name);
                return false;
            }
            else
            {
                var parentDir = Path.GetDirectoryName(info.Path)!;
                if (!Directory.Exists(parentDir))
                    Directory.CreateDirectory(parentDir);

                EnsureSchemaExists(info);

                if (File.Exists(info.Path))
                {
                    var oldJson = File.ReadAllText(info.Path);
                    if (oldJson.Equals(storedJson, StringComparison.Ordinal))
                    {
                        _logger.LogTrace("Configuration for {Name} is unchanged. Skipping save.", info.Name);
                        return false;
                    }

                    previousJson = oldJson;
                }

                _logger.LogTrace("Saving configuration for {Name}.", info.Name);
                File.WriteAllText(info.Path, storedJson);
                _logger.LogTrace("Saved configuration for {Name}.", info.Name);
            }

            // We deserialize the original JSON for the UI, but store the serialized version that
            // may have been modified by the schema validation to prevent writing the environment
            // variables overrides to disk.
            _loadedConfigurations[info.ID] = config ?? DeserializeInternal<TConfig>(originalJson);
        }

        // Writing the defaults of a configuration that had no file changes
        // nothing it reads as, so it is no save to tell anyone about.
        if (origin is not SaveOrigin.Defaults)
        {
            // Built here rather than in the task, so it carries the actor of this
            // save. A migration run while loading is the server's, not the reader's.
            var savedEventArgs = new ConfigurationSavedEventArgs
            {
                ConfigurationInfo = info,
                ChangedPaths = JsonPathDiff.GetChangedPaths(ReadAsStored<TConfig>(info, previousJson), storedJson),
                Actor = origin is SaveOrigin.Migration ? null : ActorContext.CurrentActor,
            };
            Task.Run(() => Saved?.Invoke(this, savedEventArgs));
        }

        var needsRestart = InternalRestartPendingFor.Count > 0;
        if (needsRestart != pendingRestart)
        {
            if (needsRestart)
                _logger.LogInformation("A restart is required for some configuration to take effect.");
            else
                _logger.LogInformation("A restart is no longer required for some configuration to take effect.");
            Task.Run(() => RequiresRestart?.Invoke(this, new() { RequiresRestart = needsRestart }));
        }

        return true;
    }

    #endregion

    #region Schema

    public string GetSchema(ConfigurationInfo info)
    {
        if (_serializedSchemas.TryGetValue(info, out var schemaJson))
            return schemaJson;

        lock (info)
        {
            if (_serializedSchemas.TryGetValue(info, out schemaJson))
                return schemaJson;

            schemaJson = AddSchemaPropertyToSchema(info.Schema.ToJson());
            _serializedSchemas[info] = schemaJson;
            return schemaJson;
        }
    }

    public JsonSchema GenerateSchema(Type type)
    {
        var id = GetID(type);
        var wrappedSchema = _jsonSchemaGenerator.GetSchemaForType(type);
        wrappedSchema.Schema.Id = id.ToString();
        return wrappedSchema.Schema;
    }

    /// <remarks>
    ///   A registered configuration is described from the schema generated when
    ///   it was registered, which is the one it is validated against. Any other
    ///   type is walked afresh and nothing is kept, so a plugin describing a
    ///   form model of its own fills no cache.
    ///   <see cref="ConfigurationInfo.UiDefinition"/> holds the definition of a
    ///   registered configuration.
    /// </remarks>
    public UiDefinition GenerateUiDefinition(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var id = GetID(type);
        var isRegistered = _configurationTypes.TryGetValue(id, out var info) && info.Type == type;
        if (!isRegistered || !_wrappedSchemas.TryGetValue(id, out var wrappedSchema))
        {
            wrappedSchema = _jsonSchemaGenerator.GetSchemaForType(type);
            wrappedSchema.Schema.Id = id.ToString();
        }

        // Both come off the type the same way `AddParts` derives them for a
        // configuration, so a registered configuration is described identically
        // whichever way it is reached.
        var name = wrappedSchema.Schema.Title ?? type.Name;
        var description = TypeReflectionExtensions.GetDescription(type.ToContextualType());
        // Only a registered configuration is served by the options endpoint.
        return _uiDefinitionBuilder.Build(id, name, description, wrappedSchema, listsOptions: isRegistered);
    }

    private void EnsureSchemaExists(ConfigurationInfo info)
    {
        if (info.Path is null)
            return;

        var schemaJson = GetSchema(info);
        var schemaPath = Path.ChangeExtension(info.Path, ".schema.json");
        if (!File.Exists(schemaPath))
        {
            _logger.LogTrace("Saving schema for {Name}.", info.Name);
            File.WriteAllText(schemaPath, schemaJson);
            _logger.LogTrace("Saved schema for {Name}.", info.Name);
            return;
        }

        var oldSchemaJson = File.ReadAllText(schemaPath);
        if (!oldSchemaJson.Equals(schemaJson, StringComparison.Ordinal))
        {
            _logger.LogTrace("Schema for {Name} changed. Saving new schema.", info.Name);
            File.WriteAllText(schemaPath, schemaJson);
            _logger.LogTrace("Saved schema for {Name}.", info.Name);
        }
    }

    private string AddSchemaProperty(ConfigurationInfo info, string json)
    {
        if (json.Contains("$schema") || info.Path is null)
            return json;

        var newLine = Environment.NewLine;
        if (json[0] == '{')
        {
            var baseUri = JsonConvert.SerializeObject($"./{Path.GetFileName(Path.ChangeExtension(info.Path, ".schema.json"))}", _newtonsoftJsonSerializerSettings);
            if (json[1..(1 + newLine.Length)] == newLine)
            {
                var nextIndex = 1 + newLine.Length;
                if (json[nextIndex] == ' ')
                {
                    var spaceLength = 0;
                    for (var i = nextIndex; i < json.Length; i++)
                    {
                        if (json[i] != ' ')
                            break;
                        spaceLength++;
                    }
                    return "{" + newLine + new string(' ', spaceLength) + "\"$schema\": " + baseUri + "," + json[1..];
                }

                if (json[nextIndex] == '\t')
                {
                    var tabLength = 0;
                    for (var i = nextIndex; i < json.Length; i++)
                    {
                        if (json[i] != '\t')
                            break;
                        tabLength++;
                    }
                    return "{" + newLine + new string('\t', tabLength) + "\"$schema\": " + baseUri + "," + json[1..];
                }
            }

            return "{\"$schema\":" + baseUri + "," + json[1..];
        }
        return json;
    }

    private static string AddSchemaPropertyToSchema(string schema)
    {
        var propertiesIndex = schema.IndexOf("\"properties\": {");
        if (propertiesIndex > 0)
        {
            var newLineIndex = schema[..propertiesIndex].LastIndexOf('\n');
            if (newLineIndex > 0)
            {
                var spacing = schema[(newLineIndex + 1)..propertiesIndex];
                return $"{schema[0..(propertiesIndex + 15)]}\n{spacing}{spacing}\"$schema\": {{\n{spacing}{spacing}{spacing}\"type\": \"string\"\n{spacing}{spacing}}},{schema[(propertiesIndex + 15)..]}";
            }
        }
        return schema;
    }

    #endregion

    #region De-/Serialization

    public IConfiguration Deserialize(ConfigurationInfo info, string json)
    {
        try
        {
            return (IConfiguration)typeof(ConfigurationService)
                .GetMethod(nameof(DeserializeDraftInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(info.Type)
                .Invoke(this, [info, json])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    /// <summary>
    ///   Reads a configuration that may still be edited, such as one handed to
    ///   a live edit, an action or an options provider: an empty metadata
    ///   identifier is read as <c>null</c>, one not picked yet. Saving still
    ///   refuses it.
    /// </summary>
    /// <param name="info">The configuration's info.</param>
    /// <param name="json">The configuration document.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="ConfigurationValidationException">A value could not be read; its path is named.</exception>
    private TConfig DeserializeDraftInternal<TConfig>(ConfigurationInfo info, string json) where TConfig : class, IConfiguration, new()
        => TryDeserializeInternal<TConfig>(json, _draftNewtonsoftJsonSerializerSettings, _draftSystemTextJsonSerializerOptions, out var errorPath, out var errorMessage)
            ?? throw new ConfigurationValidationException("read", info, new Dictionary<string, IReadOnlyList<string>> { [errorPath] = [errorMessage] });

    private TConfig DeserializeInternal<TConfig>(string json) where TConfig : class, IConfiguration, new()
        => typeof(TConfig).IsAssignableTo(typeof(INewtonsoftJsonConfiguration))
            ? JsonConvert.DeserializeObject<TConfig>(json, _newtonsoftJsonSerializerSettings)!
            : JsonSerializer.Deserialize<TConfig>(json, _systemTextJsonSerializerOptions)!;

    /// <summary>
    ///   Reads a configuration the way <see cref="DeserializeInternal{TConfig}"/>
    ///   does, but reports a value that can not be read instead of throwing.
    /// </summary>
    /// <param name="json">The configuration document.</param>
    /// <param name="errorPath">The path of the value that could not be read, or an empty string for the whole document.</param>
    /// <param name="errorMessage">Why the document could not be read. Only meaningful when <c>null</c> is returned.</param>
    /// <returns>The configuration, or <c>null</c> if the document could not be read.</returns>
    private TConfig? TryDeserializeInternal<TConfig>(string json, out string errorPath, out string errorMessage) where TConfig : class, IConfiguration, new()
        => TryDeserializeInternal<TConfig>(json, _newtonsoftJsonSerializerSettings, _systemTextJsonSerializerOptions, out errorPath, out errorMessage);

    /// <inheritdoc cref="TryDeserializeInternal{TConfig}(string, out string, out string)"/>
    /// <param name="json">The configuration document.</param>
    /// <param name="newtonsoftSettings">The settings for a Newtonsoft.Json configuration.</param>
    /// <param name="systemTextJsonOptions">The options for a System.Text.Json configuration.</param>
    /// <param name="errorPath">The path of the value that could not be read, or an empty string for the whole document.</param>
    /// <param name="errorMessage">Why the document could not be read. Only meaningful when <c>null</c> is returned.</param>
    private static TConfig? TryDeserializeInternal<TConfig>(
        string json,
        JsonSerializerSettings newtonsoftSettings,
        JsonSerializerOptions systemTextJsonOptions,
        out string errorPath,
        out string errorMessage
    ) where TConfig : class, IConfiguration, new()
    {
        errorPath = string.Empty;
        errorMessage = "The document holds no configuration.";
        if (typeof(TConfig).IsAssignableTo(typeof(INewtonsoftJsonConfiguration)))
        {
            // A converter's own exception carries no path, so it is taken from the reader.
            using var reader = new JsonTextReader(new StringReader(json));
            try
            {
                return Newtonsoft.Json.JsonSerializer.CreateDefault(newtonsoftSettings).Deserialize<TConfig>(reader);
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                errorPath = ex is JsonSerializationException { Path.Length: > 0 } serializationException ? serializationException.Path : reader.Path;
                errorMessage = ex.Message;
                return null;
            }
        }

        try
        {
            return JsonSerializer.Deserialize<TConfig>(json, systemTextJsonOptions);
        }
        catch (System.Text.Json.JsonException ex)
        {
            errorPath = ex.Path is { } path ? path.TrimStart('$').TrimStart('.') : string.Empty;
            errorMessage = ex.Message;
            return null;
        }
    }

    public string Serialize(IConfiguration config)
    {
        try
        {
            return (string)typeof(ConfigurationService)
                .GetMethod(nameof(SerializeInternal), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(config.GetType())
                .Invoke(this, [config])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    public string Serialize(IConfiguration config, bool stripReadOnlyProperties)
    {
        ArgumentNullException.ThrowIfNull(config);

        var json = Serialize(config);
        if (!stripReadOnlyProperties)
            return json;

        var token = JToken.Parse(json);
        StripReadOnlyProperties(token, config.GetType());
        return token.ToJson();
    }

    public void StripReadOnlyProperties(JToken token, Type type)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(type);

        _readOnlyProperties.Strip(token, type, type.IsAssignableTo(typeof(INewtonsoftJsonConfiguration)));
    }

    /// <summary>
    ///   The previous file as the configuration reads it, as it would be
    ///   stored now, so a member the file left out and a save writes with its
    ///   default does not count as changed.
    /// </summary>
    /// <param name="info">The configuration.</param>
    /// <param name="previousJson">The file before the save, if there was one.</param>
    /// <returns>The normalized file, or the file as it was when it cannot be read.</returns>
    private string? ReadAsStored<TConfig>(ConfigurationInfo info, string? previousJson) where TConfig : class, IConfiguration, new()
    {
        if (previousJson is null)
            return null;

        try
        {
            var token = JToken.Parse(AddSchemaProperty(info, SerializeInternal(DeserializeInternal<TConfig>(previousJson))));
            StripReadOnlyProperties(token, info.Type);
            return token.ToJson();
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Could not read the previous configuration for {Name} through its type; comparing it as stored.", info.Name);
            return previousJson;
        }
    }

    private string SerializeInternal<TConfig>(TConfig config) where TConfig : class, IConfiguration, new()
        => typeof(TConfig).IsAssignableTo(typeof(INewtonsoftJsonConfiguration))
            ? JsonConvert.SerializeObject(config, _newtonsoftJsonSerializerSettings)
            : JsonSerializer.Serialize(config, _systemTextJsonSerializerOptions)!;

    #endregion

    #region Secrets

    /// <summary>
    ///   Masks every set secret in <paramref name="token"/> under this
    ///   install's fingerprint key.
    /// </summary>
    /// <param name="token">The serialized configuration. It is not modified.</param>
    /// <param name="type">The configuration type it was serialized from.</param>
    /// <returns>A masked copy of the document.</returns>
    public JToken MaskSecrets(JToken token, Type type)
        => ConfigurationSecrets.Mask(token, type, _secretFingerprintKey.Value);

    /// <summary>
    ///   Puts the secrets stored in <paramref name="current"/> back into
    ///   <paramref name="incoming"/>, for a caller that keeps its own stored
    ///   copy of a configuration rather than the one this service persists.
    /// </summary>
    /// <param name="incoming">The incoming document. It is not modified.</param>
    /// <param name="current">The stored document, or <c>null</c> when there is none.</param>
    /// <param name="type">The configuration type both documents belong to.</param>
    /// <returns>The restored copy, and any errors keyed by property path.</returns>
    public (JToken Token, IReadOnlyDictionary<string, IReadOnlyList<string>> Errors) RestoreMaskedSecrets(JToken incoming, JToken? current, Type type)
        => ConfigurationSecrets.Restore(incoming, current, type, _secretFingerprintKey.Value);

    /// <summary>
    ///   Reads the key masked secrets are fingerprinted under, creating it on
    ///   first use. The key belongs to the data directory and never leaves the
    ///   server; it is kept out of the settings file because that file gets
    ///   shared for support, and the key together with a masked document would
    ///   let anyone test guesses at a secret offline.
    /// </summary>
    /// <returns>The key.</returns>
    private byte[] LoadOrCreateSecretFingerprintKey()
    {
        var path = Path.Join(_applicationPaths.DataPath, SecretFingerprintKeyFileName);
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length >= SecretFingerprintKeyLength)
                return existing;

            _logger.LogWarning("The secret fingerprint key at {Path} is too short, so a new one is being created. Masked secrets handed out before now cannot be restored inside lists.", path);
        }

        var key = RandomNumberGenerator.GetBytes(SecretFingerprintKeyLength);
        Directory.CreateDirectory(_applicationPaths.DataPath);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, options))
            stream.Write(key);

        return key;
    }

    public string SerializeWithMasking(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var type = config.GetType();
        var json = Serialize(config);
        // An unregistered type has no ConfigurationInfo to look the shape up
        // from, but it still has the shape, and failing open here would leak.
        return ConfigurationSecrets.ContainsSecrets(type) ? MaskSecrets(JToken.Parse(json), type).ToJson() : json;
    }

    public string MaskSecrets(ConfigurationInfo info, string json)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(json);

        if (!ConfigurationSecrets.ContainsSecrets(info.Type))
            return json;

        return MaskSecrets(JToken.Parse(json), info.Type).ToJson();
    }

    public string RestoreMaskedSecrets(ConfigurationInfo info, string json)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(json);

        if (!ConfigurationSecrets.ContainsSecrets(info.Type))
            return json;

        var restored = RestoreMaskedSecrets(info, JToken.Parse(json), out var modified);
        return modified ? restored.ToJson() : json;
    }

    /// <summary>
    ///   Runs the restore pass over an incoming document, using whatever is
    ///   currently persisted for <paramref name="info"/> as the source of the
    ///   values to put back.
    /// </summary>
    /// <param name="info">The configuration the document belongs to.</param>
    /// <param name="incoming">The incoming document.</param>
    /// <param name="modified">Whether the pass changed anything.</param>
    /// <exception cref="ConfigurationValidationException">
    ///   Thrown when a secret cannot be restored.
    /// </exception>
    /// <returns>The restored document.</returns>
    private JToken RestoreMaskedSecrets(ConfigurationInfo info, JToken incoming, out bool modified)
    {
        var (restored, errors) = RestoreMaskedSecrets(incoming, GetCurrentToken(info), info.Type);
        if (errors.Count > 0)
        {
            foreach (var (path, messages) in errors)
                _logger.LogError("Unable to restore a masked secret for {Type} at \"{Path}\": {Message}", info.Name, path, string.Join(", ", messages));
            throw new ConfigurationValidationException("save", info, errors);
        }

        modified = !JToken.DeepEquals(incoming, restored);
        return restored;
    }

    /// <summary>
    ///   Gets the currently persisted document for <paramref name="info"/>,
    ///   without going through <see cref="Load(ConfigurationInfo, bool)"/>.
    /// </summary>
    /// <remarks>
    ///   Loading would validate, cache and possibly write a fresh configuration
    ///   to disk, and it is reached from the save path, so it would recurse. All
    ///   the restore pass needs is the document as it stands right now, which is
    ///   the in-memory instance when one is loaded and the stored copy otherwise.
    /// </remarks>
    /// <param name="info">The configuration to read.</param>
    /// <returns>
    ///   The stored document, or <c>null</c> when nothing has been persisted yet.
    /// </returns>
    private JToken? GetCurrentToken(ConfigurationInfo info)
    {
        try
        {
            if (_loadedConfigurations.TryGetValue(info.ID, out var loaded))
                return JToken.Parse(Serialize(loaded));

            if (info.Path is null)
                return _savedMemoryConfigurations.TryGetValue(info.ID, out var memoryJson) ? JToken.Parse(memoryJson) : null;

            return File.Exists(info.Path) ? JToken.Parse(File.ReadAllText(info.Path)) : null;
        }
        catch (Exception ex)
        {
            // Nothing readable behind us means nothing to restore, which the
            // restore pass already handles by rejecting the sentinel outright.
            _logger.LogWarning(ex, "Unable to read the stored configuration for {Name} while restoring masked secrets.", info.Name);
            return null;
        }
    }

    #endregion

    #region ID Helpers

    private Guid GetID(Type type)
    {
        if (_ids.TryGetValue(type, out var id))
            return id;

        if (!_loaded || _pluginManager.GetPluginInfo(type.Assembly) is not { } pluginInfo)
            return Guid.Empty;

        return _ids[type] = GetID(type, pluginInfo);
    }

    private static Guid GetID(Type type, LocalPluginInfo pluginInfo)
        => UuidUtility.GetV5($"Configuration={type.FullName!}", pluginInfo.ID);

    #endregion
}
