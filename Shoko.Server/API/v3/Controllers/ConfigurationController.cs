using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Shoko.Abstractions.Config.Enums;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.UI;
using Shoko.Abstractions.Web.Attributes;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.API.v3.Models.Configuration;
using Shoko.Server.Plugin;
using Shoko.Server.Settings;
using Shoko.Server.Utilities;

using ConfigurationActionType = Shoko.Abstractions.Config.Enums.ConfigurationActionType;

namespace Shoko.Server.API.v3.Controllers;

/// <summary>
/// Controller responsible for managing configurations.
/// </summary>
/// <param name="settingsProvider">Settings provider.</param>
/// <param name="pluginManager">Plugin manager.</param>
/// <param name="configurationService">Configuration service.</param>
[ApiController]
[Route("/api/v{version:apiVersion}/[controller]")]
[ApiV3]
[Authorize]
[DatabaseBlockedExempt]
[InitFriendly]
public class ConfigurationController(ISettingsProvider settingsProvider, IPluginManager pluginManager, IConfigurationService configurationService) : BaseController(settingsProvider)
{
    private const string AdminRoles = "admin,init";

    private Uri? _baseUri;

    public Uri BaseUri => _baseUri ??= new UriBuilder(
                Request.Scheme,
                Request.Host.Host,
                Request.Host.Port ?? (Request.Scheme == "https" ? 443 : 80),
                Request.PathBase,
                null
            ).Uri;

    /// <summary>
    ///   Get a list with information about all registered configurations.
    /// </summary>
    /// <param name="query">
    ///   An optional query to filter configurations by name or description.
    ///   The results stay grouped by plugin, the core first, and within a
    ///   plugin a name hit comes before a description hit.
    /// </param>
    /// <param name="pluginID">
    ///   Whether to include only configurations for a specific plugin, or all
    ///   configurations if omitted.
    /// </param>
    /// <param name="hidden">
    ///   Whether to include all hidden configurations, include only hidden
    ///   configurations, or exclude all hidden configurations. Defaults to
    ///   excluding them, as they are kept out of every UI.
    /// </param>
    /// <param name="isBase">
    ///   Whether to include all base configurations, include only base
    ///   configurations, or exclude all base configurations. Defaults to
    ///   excluding them, as they are never loaded or saved on their own.
    /// </param>
    /// <param name="customNewFactory">
    ///   Whether to include all configurations with a custom new factory,
    ///   include only configurations with a custom new factory, or exclude all
    ///   configurations with a custom new factory.
    /// </param>
    /// <param name="customValidation">
    ///   Whether to include all configurations with custom validation, include
    ///   only configurations with custom validation, or exclude all
    ///   configurations with custom validation.
    /// </param>
    /// <param name="customActions">
    ///   Whether to include all configurations with custom actions, include
    ///   only configurations with custom actions, or exclude all configurations
    ///   with custom actions.
    /// </param>
    /// <param name="customSave">
    ///   Whether to include all configurations with custom save, include only
    ///   configurations with custom save, or exclude all configurations with
    ///   custom save.
    /// </param>
    /// <param name="customLoad">
    ///   Whether to include all configurations with custom load, include only
    ///   configurations with custom load, or exclude all configurations with
    ///   custom load.
    /// </param>
    /// <param name="liveEdit">
    ///   Whether to include all configurations with live edit support, include
    ///   only configurations with live edit support, or exclude all
    ///   configurations with live edit support.
    /// </param>
    /// <returns>
    ///   A list of <see cref="ConfigurationInfo"/> for the configurations
    ///   matching the query.
    /// </returns>
    [Authorize(Roles = AdminRoles)]
    [HttpGet]
    public ActionResult<List<ConfigurationInfo>> GetConfigurations(
        [FromQuery] string? query = null,
        [FromQuery] Guid? pluginID = null,
        [FromQuery] IncludeOnlyFilter hidden = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter isBase = IncludeOnlyFilter.False,
        [FromQuery] IncludeOnlyFilter customNewFactory = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter customValidation = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter customActions = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter customSave = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter customLoad = IncludeOnlyFilter.True,
        [FromQuery] IncludeOnlyFilter liveEdit = IncludeOnlyFilter.True
    )
    {
        var enumerable = pluginID.HasValue
            ? pluginManager.GetPluginInfo(pluginID.Value) is { IsActive: true } pluginInfo
                ? configurationService.GetConfigurationInfo(pluginInfo.Plugin)
                : []
            : configurationService.GetAllConfigurationInfos();
        if (!string.IsNullOrEmpty(query))
            enumerable = enumerable
                .Search(query, [c => [c.Name], c => [c.Description]])
                .OrderByDescending(c => typeof(CorePlugin) == c.Result.PluginInfo.PluginType)
                .ThenBy(c => c.Result.PluginInfo.Name)
                // Within a plugin, a name hit comes before a word found only in a description.
                .ThenBy(c => c.Tier)
                .ThenBy(c => c)
                .ThenBy(c => c.Result.Name)
                .ThenBy(c => c.Result.ID)
                .Select(c => c.Result);
        return enumerable
            .Where(configurationInfo =>
            {
                if (hidden is not IncludeOnlyFilter.True)
                {
                    var shouldHideHidden = hidden is IncludeOnlyFilter.False;
                    if (shouldHideHidden == configurationInfo.IsHidden)
                        return false;
                }
                if (isBase is not IncludeOnlyFilter.True)
                {
                    var shouldHideBase = isBase is IncludeOnlyFilter.False;
                    if (shouldHideBase == configurationInfo.IsBase)
                        return false;
                }
                if (customNewFactory is not IncludeOnlyFilter.True)
                {
                    var shouldHideCustomNewFactory = customNewFactory is IncludeOnlyFilter.False;
                    if (shouldHideCustomNewFactory == configurationInfo.HasCustomNewFactory)
                        return false;
                }
                if (customValidation is not IncludeOnlyFilter.True)
                {
                    var shouldHideCustomValidation = customValidation is IncludeOnlyFilter.False;
                    if (shouldHideCustomValidation == configurationInfo.HasCustomValidation)
                        return false;
                }
                if (customActions is not IncludeOnlyFilter.True)
                {
                    var shouldHideCustomActions = customActions is IncludeOnlyFilter.False;
                    if (shouldHideCustomActions == configurationInfo.HasCustomActions)
                        return false;
                }
                if (customSave is not IncludeOnlyFilter.True)
                {
                    var shouldHideCustomSave = customSave is IncludeOnlyFilter.False;
                    if (shouldHideCustomSave == configurationInfo.HasCustomSave)
                        return false;
                }
                if (customLoad is not IncludeOnlyFilter.True)
                {
                    var shouldHideCustomLoad = customLoad is IncludeOnlyFilter.False;
                    if (shouldHideCustomLoad == configurationInfo.HasCustomLoad)
                        return false;
                }
                if (liveEdit is not IncludeOnlyFilter.True)
                {
                    var shouldHideReactiveActions = liveEdit is IncludeOnlyFilter.False;
                    if (shouldHideReactiveActions == configurationInfo.HasLiveEdit)
                        return false;
                }
                return true;
            })
            .Select(configurationInfo => new ConfigurationInfo(configurationInfo))
            .ToList();
    }

    /// <summary>
    /// Get the current configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="includeReadOnly">Whether to include the read-only properties, such as values computed for display, which are never stored.</param>
    /// <returns></returns>
    [Produces("application/json")]
    [Authorize(Roles = AdminRoles)]
    [HttpGet("{configID:guid}")]
    public ActionResult GetConfiguration(Guid configID, [FromQuery] bool includeReadOnly = true)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            if (configInfo.HasCustomLoad)
            {
                var tempConfig = configurationService.New(configInfo);
                var result = configurationService.PerformReactiveAction(configInfo, tempConfig, "", ConfigurationActionType.Load, default, User, BaseUri);
                if (result.ValidationErrors is { Count: > 0 })
                    return ValidationProblem(result.ValidationErrors);
                if (result.Configuration is not null)
                    return Content(SerializeForResponse(result.Configuration, includeReadOnly), "application/json");
                return Conflict("Unable to load custom configuration object for the user.");
            }

            var config = configurationService.Load(configInfo);
            return Content(SerializeForResponse(config, includeReadOnly), "application/json");
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
    }

    /// <summary>
    /// Overwrite the contents of the configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="body">Configuration data</param>
    /// <returns></returns>
    [Authorize(Roles = AdminRoles)]
    [HttpPut("{configID:guid}")]
    public ActionResult<ConfigurationActionResult> UpdateConfiguration(Guid configID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JToken body)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            var json = configurationService.RestoreMaskedSecrets(configInfo, body.ToString(Formatting.None, new StringEnumConverter()));
            if (configInfo.HasCustomSave)
            {
                // The schema and the Validate hook judge it before the Save hook is handed it.
                if (configurationService.Validate(configInfo, json) is { Count: > 0 } errors)
                    return Ok(new ConfigurationActionResult { ValidationErrors = errors });

                var config = configurationService.Deserialize(configInfo, json);
                var result = configurationService.PerformReactiveAction(configInfo, config, "", ConfigurationActionType.Save, default, User, BaseUri);
                return Ok(new ConfigurationActionResult(result, configurationService, json));
            }

            var modified = configurationService.Save(configInfo, json);
            return Ok(new ConfigurationActionResult { ShowSaveMessage = modified, Refresh = modified });
        }
        catch (ConfigurationValidationException ex)
        {
            return Ok(new ConfigurationActionResult { ValidationErrors = ex.ValidationErrors });
        }
    }

    /// <summary>
    /// Patches the configuration with the given id using a JSON patch document.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="patchDocument">JSON patch document with operations to apply.</param>
    /// <returns></returns>
    [Authorize(Roles = AdminRoles)]
    [HttpPatch("{configID:guid}")]
    public ActionResult<ConfigurationActionResult> PartiallyUpdateConfiguration(Guid configID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JsonPatchDocument patchDocument)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            var config = configurationService.Load(configInfo, copy: true);
            patchDocument.ApplyTo(config);

            if (configInfo.HasCustomSave)
            {
                // The Save hook is only handed a document that passed validation.
                if (configurationService.Validate(configInfo, config) is { Count: > 0 } errors)
                    return Ok(new ConfigurationActionResult { ValidationErrors = errors });

                var json = configurationService.SerializeWithMasking(config);
                var result = configurationService.PerformReactiveAction(configInfo, config, "", ConfigurationActionType.Save, default, User, BaseUri);
                return Ok(new ConfigurationActionResult(result, configurationService, json));
            }

            var modified = configurationService.Save(configInfo, config);
            return Ok(new ConfigurationActionResult { ShowSaveMessage = modified, Refresh = modified });
        }
        catch (ConfigurationValidationException ex)
        {
            return Ok(new ConfigurationActionResult { ValidationErrors = ex.ValidationErrors });
        }
    }

    /// <summary>
    /// Get the information about the current configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <returns></returns>
    [Authorize(Roles = AdminRoles)]
    [HttpGet("{configID:guid}/Info")]
    public ActionResult<ConfigurationInfo> GetConfigurationInfo(Guid configID)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        return new ConfigurationInfo(configInfo);
    }

    /// <summary>
    /// Get the schema for the current configuration with the given id. Any
    /// signed-in user may read it, as it describes the configuration and holds
    /// nothing stored.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <returns></returns>
    [Produces("application/json")]
    [HttpGet("{configID:guid}/Schema")]
    public ActionResult SchemaConfiguration(Guid configID)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        return Content(configurationService.GetSchema(configInfo), "application/json");
    }

    /// <summary>
    ///   Get a render-ready UI definition for the configuration with the given
    ///   id.
    /// </summary>
    /// <remarks>
    ///   Unlike <c>/Schema</c>, the returned document is meant to be sufficient
    ///   on its own: every element carries a concrete element kind, its label,
    ///   its default and the constraints needed for a cheap client-side
    ///   pre-check. The schema remains the authority for server-side
    ///   validation, and still carries the <c>x-uiDefinition</c> bag the
    ///   configuration validator reads back. Any signed-in user may read it,
    ///   as it holds nothing stored.
    /// </remarks>
    /// <param name="configID">Configuration id</param>
    /// <returns>The UI definition for the configuration.</returns>
    [HttpGet("{configID:guid}/UiDefinition")]
    public ActionResult<UiDefinition> GetConfigurationUiDefinition(Guid configID)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        return configInfo.UiDefinition;
    }

    /// <summary>
    ///   Gets the default configuration object for the configuration with the
    ///   given id. Returns a fresh configuration populated with defaults, as
    ///   defined by the configuration schema. If the configuration supports a
    ///   custom new factory, the result is further tailored to the current user,
    ///   for admins only: any other signed-in user gets the defaults alone,
    ///   since a factory may fill in what is stored. Secrets are masked.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="includeReadOnly">Whether to include the read-only properties, such as values computed for display, which are never stored.</param>
    /// <returns>
    ///   The default configuration object serialized as JSON.
    /// </returns>
    [Produces("application/json")]
    [HttpGet("{configID:guid}/Default")]
    public ActionResult NewConfiguration(Guid configID, [FromQuery] bool includeReadOnly = true)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        var config = configurationService.New(configInfo);
        var json = SerializeForResponse(config, includeReadOnly);
        if (configInfo.HasCustomNewFactory && User.IsAdmin == 1)
        {
            var result = configurationService.PerformReactiveAction(configInfo, config, "", ConfigurationActionType.New, default, User, BaseUri);
            if (result.ValidationErrors is { Count: > 0 })
                return ValidationProblem(result.ValidationErrors);
            if (result.Configuration is not null)
                return Content(SerializeForResponse(result.Configuration, includeReadOnly), "application/json");
            return Conflict("Unable to create a new custom configuration object for the user.");
        }

        return Content(json, "application/json");
    }

    /// <summary>
    /// Validate the configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="body">Configuration data</param>
    /// <returns></returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [Authorize(Roles = AdminRoles)]
    [HttpPost("{configID:guid}/Validate")]
    public ActionResult<ConfigurationActionResult> ValidateConfiguration(Guid configID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JToken body)
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        // The schema, the custom validation and the Validate hook, the same checks a save runs.
        var json = body.ToString(Formatting.None, new StringEnumConverter());
        var errors = configurationService.Validate(configInfo, json);
        if (errors.Count > 0)
            return Ok(new ConfigurationActionResult { ValidationErrors = errors });

        return Ok(new ConfigurationActionResult());
    }

    /// <summary>
    /// Perform an action on the configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="body">Optional. Configuration data to perform the action on.</param>
    /// <param name="actionName">Action to perform</param>
    /// <param name="path">Path to the configuration</param>
    /// <returns></returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [Authorize(Roles = AdminRoles)]
    [HttpPost("{configID:guid}/PerformAction")]
    public ActionResult<ConfigurationActionResult> PerformActionOnConfiguration(
        Guid configID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken? body,
        [FromQuery] string path = "",
        [FromQuery] string actionName = ""
    )
    {
        if (string.IsNullOrEmpty(actionName))
            return ValidationProblem("Missing 'actionName' parameter for custom action!", "actionName");

        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            var json = body?.ToString(Formatting.None, new StringEnumConverter()) is { } incomingJson
                ? configurationService.RestoreMaskedSecrets(configInfo, incomingJson)
                : configurationService.Serialize(configurationService.Load(configInfo));
            var config = configurationService.Deserialize(configInfo, json);
            var result = configurationService.PerformCustomAction(configInfo, config, path, actionName, User, BaseUri);
            return Ok(new ConfigurationActionResult(result, configurationService, json));
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
        catch (InvalidConfigurationActionException ex)
        {
            return ValidationProblem(ex.Message, ex.ParamName);
        }
    }

    /// <summary>
    ///   List the options the server offers for a member of the configuration
    ///   with the given id, when the member's <c>HasOptions</c> is set.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="body">
    ///   Optional. The edited configuration, unsaved changes included. The
    ///   saved one is used when it is left out.
    /// </param>
    /// <param name="path">
    ///   Path to the member, the same path a custom action is invoked with. A
    ///   dictionary's own path lists its keys, and the path of one of its
    ///   entries, such as <c>Weights["key"]</c>, the values for that key.
    /// </param>
    /// <returns>The options, in the order the provider listed them.</returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [Authorize(Roles = AdminRoles)]
    [HttpPost("{configID:guid}/Options")]
    public async Task<ActionResult<IReadOnlyList<UiOption>>> GetConfigurationOptions(
        Guid configID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken? body,
        [FromQuery] string path = ""
    )
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            var json = body?.ToString(Formatting.None, new StringEnumConverter()) is { } incomingJson
                ? configurationService.RestoreMaskedSecrets(configInfo, incomingJson)
                : configurationService.Serialize(configurationService.Load(configInfo));
            var config = configurationService.Deserialize(configInfo, json);
            return Ok(await configurationService.GetOptionsAsync(configInfo, config, path, User, BaseUri));
        }
        // The draft failing to load and the provider refusing it are both
        // validation problems, the provider's keyed as it threw them.
        catch (GenericValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
        catch (InvalidConfigurationActionException ex)
        {
            return ValidationProblem(ex.Message, ex.ParamName);
        }
    }

    /// <summary>
    /// Perform an action on the configuration with the given id.
    /// </summary>
    /// <param name="configID">Configuration id</param>
    /// <param name="body">Optional. Configuration data to perform the action on.</param>
    /// <param name="reactiveEventType">
    ///   Reactive event type to perform the action on, by the name it is
    ///   written as, such as <c>view-changed</c>, or by its C# name.
    /// </param>
    /// <param name="path">Path to the configuration</param>
    /// <returns></returns>
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [Authorize(Roles = AdminRoles)]
    [HttpPost("{configID:guid}/LiveEdit")]
    public ActionResult<ConfigurationActionResult> PerformActionOnConfiguration(
        Guid configID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JToken body,
        [FromQuery] ReactiveEventType reactiveEventType = ReactiveEventType.All,
        [FromQuery] string path = ""
    )
    {
        if (configurationService.GetConfigurationInfo(configID) is not { } configInfo)
            return NotFound($"Configuration '{configID}' not found!");

        try
        {
            var json = body?.ToString(Formatting.None, new StringEnumConverter()) is { } incomingJson
                ? configurationService.RestoreMaskedSecrets(configInfo, incomingJson)
                : "null";
            var config = configurationService.Deserialize(configInfo, json);
            if (config is null)
                return ValidationProblem("Unable to deserialize configuration!");
            var result = configurationService.PerformReactiveAction(configInfo, config, path, ConfigurationActionType.LiveEdit, reactiveEventType, User, BaseUri);
            return Ok(new ConfigurationActionResult(result, configurationService, json));
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
        catch (InvalidConfigurationActionException ex)
        {
            return ValidationProblem(ex.Message, ex.ParamName);
        }
    }

    /// <summary>
    ///   Serializes a configuration for a response, with its secrets masked,
    ///   and without its read-only properties unless they are asked for.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="includeReadOnly">Whether to keep the read-only properties.</param>
    /// <returns>The JSON.</returns>
    private string SerializeForResponse(Abstractions.Config.IConfiguration config, bool includeReadOnly)
    {
        var json = configurationService.SerializeWithMasking(config);
        if (includeReadOnly)
            return json;

        var token = JToken.Parse(json);
        configurationService.StripReadOnlyProperties(token, config.GetType());
        return token.ToString(Formatting.Indented);
    }
}
