using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.Abstractions.Web.Attributes;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.API.v3.Models.Relocation;
using Shoko.Server.API.v3.Models.Relocation.Input;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Server.Services.Configuration;
using Shoko.Server.Settings;

using ApiRelocationPreset = Shoko.Server.API.v3.Models.Relocation.RelocationPreset;
using ApiRelocationResult = Shoko.Server.API.v3.Models.Relocation.RelocationResult;
using FileDto = Shoko.Server.API.v3.Models.Shoko.File;
using RelocationPreset = Shoko.Abstractions.Video.Relocation.RelocationPreset;

namespace Shoko.Server.API.v3.Controllers;

/// <summary>
///   Controller responsible for handling file relocation. Interacts with the <see cref="IVideoRelocationService"/>.
/// </summary>
/// <param name="settingsProvider">
///   Settings provider.
/// </param>
/// <param name="pluginManager">
///   Plugin manager.
/// </param>
/// <param name="configurationService">
///   Configuration Service.
/// </param>
/// <param name="videoService">
///   Video service.
/// </param>
/// <param name="relocationService">
///   Relocation service.
/// </param>
/// <param name="presetManager">
///   Relocation preset manager.
/// </param>
/// <param name="previewManager">
///   Relocation preview scan manager.
/// </param>
/// <param name="videoLocals">
///   Video local repository.
/// </param>
/// <param name="videoLocalUsers">
///   Video local user data repository.
/// </param>
/// <param name="animeSeries">
///   Anime series repository.
/// </param>
/// <param name="fileSystem">
///   The file system.
/// </param>
[ApiController]
[Route("/api/v{version:apiVersion}/[controller]")]
[ApiV3]
[Authorize]
public class RelocationController(
    ISettingsProvider settingsProvider,
    IPluginManager pluginManager,
    IConfigurationService configurationService,
    IVideoService videoService,
    IVideoRelocationService relocationService,
    IRelocationPresetManager presetManager,
    RelocationPreviewManager previewManager,
    VideoLocalRepository videoLocals,
    VideoLocal_UserRepository videoLocalUsers,
    AnimeSeriesRepository animeSeries,
    IFileSystem fileSystem
) : BaseController(settingsProvider)
{
    #region Settings

    /// <summary>
    ///   Gets a summary of the relocation service's properties.
    /// </summary>
    /// <returns>
    ///   A <see cref="RelocationSummary"/> containing the current settings.
    /// </returns>
    [DatabaseBlockedExempt]
    [InitFriendly]
    [HttpGet("Summary")]
    public ActionResult<RelocationSummary> GetRelocationSummary()
        => new RelocationSummary
        {
            RenameOnImport = presetManager.RenameOnImport,
            MoveOnImport = presetManager.MoveOnImport,
            AllowRelocationInsideDestinationOnImport = presetManager.AllowRelocationInsideDestinationOnImport,
            ReplaceSameVideoAtDestination = presetManager.ReplaceSameVideoAtDestination,
            ProviderCount = relocationService.GetAvailableProviders().Count(),
        };

    /// <summary>
    ///   Updates the relocation settings, such as the rename and move options.
    /// </summary>
    /// <param name="body">
    ///   The settings to update.
    /// </param>
    /// <returns>
    ///   An empty <see cref="ActionResult"/>.
    /// </returns>
    [Authorize(Roles = "admin,init")]
    [DatabaseBlockedExempt]
    [InitFriendly]
    [HttpPost("Settings")]
    public ActionResult UpdateRelocationSettings([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] UpdateRelocationSettingsBody body)
    {
        if (body.RenameOnImport.HasValue)
            presetManager.RenameOnImport = body.RenameOnImport.Value;
        if (body.MoveOnImport.HasValue)
            presetManager.MoveOnImport = body.MoveOnImport.Value;
        if (body.AllowRelocationInsideDestinationOnImport.HasValue)
            presetManager.AllowRelocationInsideDestinationOnImport = body.AllowRelocationInsideDestinationOnImport.Value;
        if (body.ReplaceSameVideoAtDestination.HasValue)
            presetManager.ReplaceSameVideoAtDestination = body.ReplaceSameVideoAtDestination.Value;

        return Ok();
    }

    #endregion

    #region Providers

    /// <summary>
    ///   Gets all relocation providers available.
    /// </summary>
    /// <returns>
    ///   A list of all available <see cref="RelocationProvider"/>s.
    /// </returns>
    [DatabaseBlockedExempt]
    [InitFriendly]
    [HttpGet("Provider")]
    public ActionResult<List<RelocationProvider>> GetAvailableRelocationProviders([FromQuery] Guid? pluginID = null)
        => pluginID.HasValue
            ? pluginManager.GetPluginInfo(pluginID.Value) is { IsActive: true } pluginInfo
                ? relocationService.GetProviderInfo(pluginInfo.Plugin)
                    .Select(providerInfo => new RelocationProvider(providerInfo, relocationService.GetAvailability(providerInfo)))
                    .ToList()
                : []
            : relocationService.GetAvailableProviders()
                .Select(providerInfo => new RelocationProvider(providerInfo, relocationService.GetAvailability(providerInfo)))
                .ToList();

    /// <summary>
    ///   Gets a specific relocation provider by ID.
    /// </summary>
    /// <param name="providerID">
    ///   The ID of the relocation provider to get.
    /// </param>
    /// <returns>
    ///   A <see cref="RelocationProvider"/>.
    /// </returns>
    [DatabaseBlockedExempt]
    [InitFriendly]
    [HttpGet("Provider/{providerID}")]
    public ActionResult<RelocationProvider> GetRelocationProviderByProviderID([FromRoute] Guid providerID)
    {
        if (relocationService.GetProviderInfo(providerID) is not { } value)
            return NotFound("Renamer not found");

        return new RelocationProvider(value, relocationService.GetAvailability(value));
    }

    #endregion

    #region Preview

    private const string PreviewScanNotFoundMessage = "Relocation preview scan not found.";

    /// <summary>
    ///   Preview running a relocation provider on a batch of files, using the
    ///   default preset or the provided provider identified by ID and provided
    ///   configuration — if the provider identified by ID necessitates it.
    /// </summary>
    /// <param name="body">
    ///   The body, with the file IDs and optionally the provider ID and
    ///   configuration to use.
    /// </param>
    /// <param name="move">
    ///   Whether or not to get the destination of the files. If <c>null</c>, to
    ///   <see cref="RelocationSummary.MoveOnImport"/>.
    /// </param>
    /// <param name="rename">
    ///   Whether or not to get the new name of the files. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.RenameOnImport"/>.
    /// </param>
    /// <param name="allowRelocationInsideDestination">
    ///   Whether or not to allow relocation of files inside the destination. If
    ///   <c>null</c>, defaults to <see cref="RelocationSummary.AllowRelocationInsideDestinationOnImport"/>.
    /// </param>
    /// <returns>
    ///   A stream of relocate results.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preview")]
    public ActionResult<IEnumerable<ApiRelocationResult>> BatchPreviewFilesWithProviderAndConfig(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] BatchRelocatePreviewBody body,
        bool? move = null,
        bool? rename = null,
        bool? allowRelocationInsideDestination = null
    )
    {
        IRelocationPreset preset;
        if (body is { ProviderID: null, Configuration: null or { Type: JTokenType.Null } })
        {
            if (presetManager.GetDefaultPreset() is not { ProviderInfo: { } } defaultPreset)
                return ValidationProblem("Default RelocationPreset not available or otherwise unusable.", nameof(body.ProviderID));

            preset = defaultPreset;
        }
        else
        {
            if (!body.ProviderID.HasValue)
                return ValidationProblem("The ProviderID must be provided if a configuration object is provided.", nameof(body.ProviderID));

            if (relocationService.GetProviderInfo(body.ProviderID.Value) is not { } providerInfo)
                return ValidationProblem("The RelocationProvider with the given ID was not found.", nameof(body.ProviderID));

            if (providerInfo.ConfigurationInfo is not null)
            {
                if (body.Configuration is null or { Type: JTokenType.Null })
                    return ValidationProblem("The RelocationProvider expects a configuration object, and the provided configuration is not a valid JSON object.", nameof(body.Configuration));

                var data = body.Configuration.ToJson();
                var validationErrors = configurationService.Validate(providerInfo.ConfigurationInfo, data);
                if (validationErrors.Count > 0)
                    return ValidationProblem(validationErrors, nameof(body.Configuration));
                preset = new RelocationPreset(providerInfo.ID, Encoding.UTF8.GetBytes(data));
            }
            else
            {
                if (body.Configuration is not null and not { Type: JTokenType.Null })
                    return ValidationProblem("The RelocationProvider does not expect a configuration object.", nameof(body.Configuration));
                preset = new RelocationPreset(providerInfo.ID, null);
            }
        }

        return Ok(InternalBatchPreviewFiles(
            body.FileIDs,
            preset,
            move ?? presetManager.MoveOnImport,
            rename ?? presetManager.RenameOnImport,
            allowRelocationInsideDestination ?? presetManager.AllowRelocationInsideDestinationOnImport
        ));
    }

    private IEnumerable<ApiRelocationResult> InternalBatchPreviewFiles(IEnumerable<int> fileLocationIDs, IRelocationPreset config, bool move, bool rename, bool allowRelocationInsideDestination)
    {
        foreach (var videoID in fileLocationIDs)
        {
            if (videoService.GetVideoByID(videoID) is not VideoLocal video)
            {
                yield return new ApiRelocationResult
                {
                    FileID = videoID,
                    IsSuccess = false,
                    IsPreview = true,
                    ErrorMessage = $"Unable to find File with ID {videoID}",
                };
                continue;
            }

            var videoFile = video.FirstResolvedPlace;
            if (videoFile is null)
            {
                videoFile = video.FirstValidPlace;
                yield return new ApiRelocationResult
                {
                    FileID = videoID,
                    IsSuccess = false,
                    IsPreview = true,
                    ErrorMessage = videoFile is not null
                        ? $"Unable to find any resolvable File.Location for File with ID {videoID}. Found valid but non-resolvable File.Location \"{videoFile.Path}\" with ID {videoFile.ID}."
                        : $"Unable to find any resolvable File.Location for File with ID {videoID}.",
                };
                continue;
            }

            RelocationResponse response;
            try
            {
                response = ((VideoRelocationService)relocationService).ProcessPreset(videoFile, config, move, rename, allowRelocationInsideDestination, HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                response = RelocationResponse.FromError($"An error occurred while trying to find a new file location: {ex.Message}", ex);
            }

            yield return new ApiRelocationResult
            {
                FileID = videoID,
                FileLocationID = videoFile.ID,
                IsSuccess = response.Success,
                IsPreview = true,
                IsRelocated = response.Moved || response.Renamed,
                PresetName = config is StoredRelocationPreset stored ? stored.Name : null,
                AbsolutePath = response.AbsolutePath,
                ManagedFolderID = response.ManagedFolder?.ID,
                RelativePath = response.RelativePath,
                ErrorMessage = response.Error?.Message,
            };
        }
    }

    /// <summary>
    ///   Start a background preview scan that records only changed or failed
    ///   files by default, reporting progress via the <c>relocation</c>
    ///   SignalR feed (<c>relocation:preview.changed</c>).
    /// </summary>
    /// <param name="body">
    ///   The preview scan parameters.
    /// </param>
    /// <returns>
    ///   The initial <see cref="RelocationPreviewStatus"/> for the started scan.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preview/Scan")]
    public ActionResult<RelocationPreviewStatus> StartPreviewScan(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] StartRelocationPreviewBody body
    )
    {
        var (preset, error) = ResolvePreviewPreset(body);
        if (error is not null || preset is null)
            return error!;

        var fileIDs = ResolvePreviewFileIDs(body);
        var snapshot = previewManager.StartScan(
            fileIDs,
            preset,
            body.Move ?? presetManager.MoveOnImport,
            body.Rename ?? presetManager.RenameOnImport,
            body.AllowRelocationInsideDestination ?? presetManager.AllowRelocationInsideDestinationOnImport,
            body.ChangesOnly
        );
        return AcceptedAtAction(nameof(GetPreviewScanStatus), new { scanID = snapshot.ScanID }, new RelocationPreviewStatus(snapshot));
    }

    /// <summary>
    ///   Get the status of a relocation preview scan.
    /// </summary>
    /// <param name="scanID">
    ///   The ID of the preview scan.
    /// </param>
    /// <returns>
    ///   The current <see cref="RelocationPreviewStatus"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpGet("Preview/Scan/{scanID:guid}")]
    public ActionResult<RelocationPreviewStatus> GetPreviewScanStatus([FromRoute] Guid scanID)
    {
        if (previewManager.GetStatus(scanID) is not { } status)
            return NotFound(PreviewScanNotFoundMessage);

        return new RelocationPreviewStatus(status);
    }

    /// <summary>
    ///   Get a page of results from a relocation preview scan.
    /// </summary>
    /// <param name="scanID">
    ///   The ID of the preview scan.
    /// </param>
    /// <param name="pageSize">
    ///   The number of items per page. Pass <c>0</c> to return all retained results.
    /// </param>
    /// <param name="page">
    ///   The 1-based page number to return.
    /// </param>
    /// <returns>
    ///   A paged <see cref="ListResult{T}"/> of <see cref="RelocationPreviewItem"/>s.
    /// </returns>
    [Authorize("admin")]
    [HttpGet("Preview/Scan/{scanID:guid}/Results")]
    public ActionResult<ListResult<RelocationPreviewItem>> GetPreviewScanResults(
        [FromRoute] Guid scanID,
        [FromQuery, Range(0, 1000)] int pageSize = 100,
        [FromQuery, Range(1, int.MaxValue)] int page = 1
    )
    {
        if (previewManager.GetResults(scanID, page, pageSize) is not { } data)
            return NotFound(PreviewScanNotFoundMessage);

        var userID = User.ID;
        var items = new List<RelocationPreviewItem>(data.Items.Count);
        foreach (var entry in data.Items)
        {
            if (videoService.GetVideoByID(entry.FileID) is not VideoLocal video)
                continue;

            var userRecord = videoLocalUsers.GetByUserAndVideoLocalID(userID, video.VideoLocalID);
            items.Add(new RelocationPreviewItem
            {
                File = new FileDto(userRecord, video),
                Result = new ApiRelocationResult
                {
                    FileID = entry.FileID,
                    FileLocationID = entry.FileLocationID,
                    IsSuccess = entry.IsSuccess,
                    IsPreview = true,
                    IsRelocated = entry.IsRelocated,
                    PresetName = entry.PresetName,
                    AbsolutePath = entry.AbsolutePath,
                    ManagedFolderID = entry.ManagedFolderID,
                    RelativePath = entry.RelativePath,
                    ErrorMessage = entry.ErrorMessage,
                },
            });
        }

        var missing = data.Items.Count - items.Count;
        return new ListResult<RelocationPreviewItem>(Math.Max(0, data.Total - missing), items);
    }

    /// <summary>
    ///   Cancel a running relocation preview scan, keeping any results found so far.
    /// </summary>
    /// <param name="scanID">
    ///   The ID of the preview scan.
    /// </param>
    /// <returns>
    ///   The updated <see cref="RelocationPreviewStatus"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preview/Scan/{scanID:guid}/Cancel")]
    public ActionResult<RelocationPreviewStatus> CancelPreviewScan([FromRoute] Guid scanID)
    {
        if (previewManager.CancelScan(scanID) is not { } status)
            return NotFound(PreviewScanNotFoundMessage);

        return new RelocationPreviewStatus(status);
    }

    /// <summary>
    ///   Cancel (if running) and discard a relocation preview scan and its results.
    /// </summary>
    /// <param name="scanID">
    ///   The ID of the preview scan.
    /// </param>
    /// <returns>
    ///   <c>204 No Content</c> if discarded, or <c>404 Not Found</c> if the scan does not exist.
    /// </returns>
    [Authorize("admin")]
    [HttpDelete("Preview/Scan/{scanID:guid}")]
    public ActionResult DeletePreviewScan([FromRoute] Guid scanID)
        => previewManager.RemoveScan(scanID) ? NoContent() : NotFound(PreviewScanNotFoundMessage);

    private (IRelocationPreset? Preset, ActionResult? Error) ResolvePreviewPreset(StartRelocationPreviewBody body)
    {
        if (body.PresetID.HasValue)
            return ResolvePreviewPresetByID(body.PresetID.Value, body);

        if (body is { ProviderID: null, Configuration: null or { Type: JTokenType.Null } })
        {
            return presetManager.GetDefaultPreset() is { ProviderInfo: not null } defaultPreset
                ? (defaultPreset, null)
                : (null, ValidationProblem("Default RelocationPreset not available or otherwise unusable.", nameof(body.ProviderID)));
        }

        return ResolvePreviewPresetFromProvider(body);
    }

    private (IRelocationPreset? Preset, ActionResult? Error) ResolvePreviewPresetByID(Guid presetID, StartRelocationPreviewBody body)
    {
        if (body.ProviderID.HasValue || HasConfiguration(body.Configuration))
            return (null, ValidationProblem("Specify either PresetID or ProviderID/Configuration, not both.", nameof(body.PresetID)));

        var storedPreset = presetManager.GetStoredPreset(presetID);
        if (storedPreset is null)
            return (null, NotFound("Relocation preset not found."));

        if (storedPreset.ProviderInfo is null)
            return (null, ValidationProblem("RelocationPreset is not available or otherwise unusable.", nameof(body.PresetID)));

        return (storedPreset, null);
    }

    private (IRelocationPreset? Preset, ActionResult? Error) ResolvePreviewPresetFromProvider(StartRelocationPreviewBody body)
    {
        if (!body.ProviderID.HasValue)
            return (null, ValidationProblem("The ProviderID must be provided if a configuration object is provided.", nameof(body.ProviderID)));

        if (relocationService.GetProviderInfo(body.ProviderID.Value) is not { } providerInfo)
            return (null, ValidationProblem("The RelocationProvider with the given ID was not found.", nameof(body.ProviderID)));

        if (providerInfo.ConfigurationInfo is null)
        {
            return HasConfiguration(body.Configuration)
                ? (null, ValidationProblem("The RelocationProvider does not expect a configuration object.", nameof(body.Configuration)))
                : (new RelocationPreset(providerInfo.ID, null), null);
        }

        if (!HasConfiguration(body.Configuration))
            return (null, ValidationProblem("The RelocationProvider expects a configuration object, and the provided configuration is not a valid JSON object.", nameof(body.Configuration)));

        var data = body.Configuration!.ToJson();
        var validationErrors = configurationService.Validate(providerInfo.ConfigurationInfo, data);
        if (validationErrors.Count > 0)
            return (null, ValidationProblem(validationErrors, nameof(body.Configuration)));

        return (new RelocationPreset(providerInfo.ID, Encoding.UTF8.GetBytes(data)), null);
    }

    private static bool HasConfiguration(JToken? configuration)
        => configuration is not null and not { Type: JTokenType.Null };

    private List<int> ResolvePreviewFileIDs(StartRelocationPreviewBody body)
    {
        if (body.FileIDs is not null)
        {
            var ids = body.FileIDs.Distinct();
            if (body.ExcludeUnrecognized)
                ids = ids.Where(id => videoLocals.GetByID(id) is not { IsRecognized: false });

            return ids.ToList();
        }

        var videos = body.SeriesIDs is not null
            ? body.SeriesIDs.Distinct().Select(animeSeries.GetByID).WhereNotNull().SelectMany(s => s.VideoLocals).DistinctBy(v => v.VideoLocalID)
            : videoLocals.GetAll();

        if (body.ExcludeUnrecognized)
            videos = videos.Where(v => v.IsRecognized);

        return videos.Select(v => v.VideoLocalID).ToList();
    }

    #endregion

    #region Relocate

    /// <summary>
    ///   Run the default relocation preset on a batch of files.
    /// </summary>
    /// <param name="fileIDs">
    ///   The body with the file IDs to use.
    /// </param>
    /// <param name="deleteEmptyDirectories">
    ///   Whether or not to delete empty directories. Defaults to true.
    /// </param>
    /// <param name="move">
    ///   Whether or not to get the destination of the files. If <c>null</c>, to
    ///   <see cref="RelocationSummary.MoveOnImport"/>.
    /// </param>
    /// <param name="rename">
    ///   Whether or not to get the new name of the files. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.RenameOnImport"/>.
    /// </param>
    /// <param name="allowRelocationInsideDestination">
    ///   Whether or not to allow relocation of files inside the destination. If
    ///   <c>null</c>, defaults to <see cref="RelocationSummary.AllowRelocationInsideDestinationOnImport"/>.
    /// </param>
    /// <param name="replaceSameVideoAtDestination">
    ///   Whether relocating onto the path of another copy of the same video
    ///   replaces it rather than leaving the file where it is. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.ReplaceSameVideoAtDestination"/>.
    /// </param>
    /// <returns>
    ///   A stream of <see cref="ApiRelocationResult"/>s.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Relocate")]
    public ActionResult<IAsyncEnumerable<ApiRelocationResult>> BatchRelocateFilesWithDefaultConfig(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] IEnumerable<int> fileIDs,
        [FromQuery] bool deleteEmptyDirectories = true,
        [FromQuery] bool? move = null,
        [FromQuery] bool? rename = null,
        [FromQuery] bool? allowRelocationInsideDestination = null,
        [FromQuery] bool? replaceSameVideoAtDestination = null
    )
    {
        if (presetManager.GetDefaultPreset() is not { ProviderInfo: { } } preset)
            return ValidationProblem("Default RelocationPreset not available or otherwise unusable.");

        return Ok(InternalBatchRelocateFiles(fileIDs, new AutoRelocateRequest
        {
            Preset = preset,
            DeleteEmptyDirectories = deleteEmptyDirectories && (move ?? presetManager.MoveOnImport),
            Move = move ?? presetManager.MoveOnImport,
            Rename = rename ?? presetManager.RenameOnImport,
            AllowRelocationInsideDestination = allowRelocationInsideDestination ?? presetManager.AllowRelocationInsideDestinationOnImport,
            ReplaceSameVideoAtDestination = replaceSameVideoAtDestination ?? presetManager.ReplaceSameVideoAtDestination,
        }));
    }

    private async IAsyncEnumerable<ApiRelocationResult> InternalBatchRelocateFiles(IEnumerable<int> fileIDs, AutoRelocateRequest request)
    {
        var configName = request.Preset is IStoredRelocationPreset stored ? stored.Name : null;
        foreach (var vlID in fileIDs)
        {
            if (videoService.GetVideoByID(vlID) is not VideoLocal vl)
            {
                yield return new ApiRelocationResult
                {
                    FileID = vlID,
                    IsSuccess = false,
                    PresetName = configName,
                    ErrorMessage = $"Unable to find File with ID {vlID}",
                };
                continue;
            }

            var vlp = vl.FirstResolvedPlace;
            if (vlp is null)
            {
                vlp = vl.FirstValidPlace;
                yield return new ApiRelocationResult
                {
                    FileID = vlID,
                    PresetName = configName,
                    IsSuccess = false,
                    ErrorMessage = vlp is not null
                        ? $"Unable to find any resolvable File.Location for File with ID {vlID}. Found valid but non-resolvable File.Location \"{vlp.Path}\" with ID {vlp.ID}."
                        : $"Unable to find any resolvable File.Location for File with ID {vlID}.",
                };
                continue;
            }

            // Store the old managed folder id and relative path for comparison.
            var oldFolderId = vlp.ManagedFolderID;
            var oldRelativePath = vlp.RelativePath;
            var result = await relocationService.AutoRelocateFile(vlp, request);
            if (!result.Success)
            {
                yield return new ApiRelocationResult
                {
                    FileID = vlp.VideoID,
                    FileLocationID = vlp.ID,
                    PresetName = configName,
                    IsSuccess = false,
                    ErrorMessage = result.Error.Message,
                };
                continue;
            }

            RelocationResponse? otherResult = null;
            foreach (var otherVlp in vl.Places.Where(p => !string.IsNullOrEmpty(p?.Path) && fileSystem.FileExists(p.Path)))
            {
                if (otherVlp.ID == vlp.ID)
                    continue;

                otherResult = await relocationService.AutoRelocateFile(otherVlp, request);
                if (!otherResult.Success)
                    break;
            }
            if (otherResult is not null && !otherResult.Success)
            {
                yield return new ApiRelocationResult
                {
                    FileID = vlp.VideoID,
                    FileLocationID = vlp.ID,
                    PresetName = configName,
                    IsSuccess = false,
                    ErrorMessage = otherResult.Error.Message,
                };
                continue;
            }

            // Check if it was actually relocated, or if we landed on the same location as earlier.
            var relocated = !string.Equals(oldRelativePath, PlatformUtility.NormalizePath(result.RelativePath, stripLeadingSlash: true), StringComparison.Ordinal) ||
                oldFolderId != result.ManagedFolder.ID;
            yield return new ApiRelocationResult
            {
                FileID = vlp.VideoID,
                FileLocationID = vlp.ID,
                ManagedFolderID = result.ManagedFolder.ID,
                PresetName = configName,
                IsSuccess = true,
                IsRelocated = relocated,
                RelativePath = result.RelativePath,
                AbsolutePath = result.AbsolutePath
            };
        }
    }

    #endregion

    #region Presets

    /// <summary>
    ///   Gets a list of all relocation presets.
    /// </summary>
    /// <returns>
    ///   A list of <see cref="ApiRelocationPreset"/>s.
    /// </returns>
    [HttpGet("Preset")]
    public ActionResult<List<ApiRelocationPreset>> GetAllRelocationPresets()
        => presetManager.GetStoredPresets()
            .Select(presetInfo => new ApiRelocationPreset(presetInfo, presetInfo.ProviderInfo))
            .WhereNotNull()
            .ToList();

    /// <summary>
    ///   Create a new relocation preset from the given body.
    /// </summary>
    /// <param name="body">
    ///   The details such as the name and provider of the preset to be created,
    ///   optionally with the configuration if the provider requires it, but
    ///   it can be left out to use a new configuration.
    /// </param>
    /// <returns>
    ///   The newly created <see cref="ApiRelocationPreset"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preset")]
    public ActionResult<ApiRelocationPreset> NewRelocationPreset([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] CreateRelocationPresetBody body)
    {
        if (string.IsNullOrWhiteSpace(body.Name)) return BadRequest("Name is required");
        if (relocationService.GetProviderInfo(body.ProviderID) is not { } providerInfo)
            return NotFound("The RelocationProvider with the given ID was not found.");

        IRelocationProviderConfiguration? configuration = null;
        if (providerInfo.ConfigurationInfo is not null)
        {
            if (body.Configuration is not null and not { Type: JTokenType.Null })
            {
                if (body.Configuration is not { Type: JTokenType.Object })
                    return ValidationProblem("The provided configuration is not a valid JSON object or null.", nameof(body.Configuration));

                try
                {
                    var data = body.Configuration.ToJson();
                    var validationProblems = configurationService.Validate(providerInfo.ConfigurationInfo, data);
                    if (validationProblems.Count > 0)
                        return ValidationProblem(validationProblems, nameof(body.Configuration));

                    configuration = (IRelocationProviderConfiguration)configurationService.Deserialize(providerInfo.ConfigurationInfo, data);
                }
                catch (Exception ex)
                {
                    return ValidationProblem(ex.Message, nameof(body.Configuration));
                }
            }
            else
            {
                configuration = (IRelocationProviderConfiguration)configurationService.New(providerInfo.ConfigurationInfo);
            }
        }
        var presetInfo = presetManager.StorePreset(providerInfo.Provider, body.Name, configuration, body.IsDefault);

        return new ApiRelocationPreset(presetInfo, presetInfo.ProviderInfo);
    }

    /// <summary>
    ///   Get the relocation preset by the given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <returns>
    ///   The <see cref="ApiRelocationPreset"/>.
    /// </returns>
    [HttpGet("Preset/{presetID}")]
    public ActionResult<ApiRelocationPreset> GetRelocationPresetByPresetID([FromRoute] Guid presetID)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        return new ApiRelocationPreset(presetInfo, presetInfo.ProviderInfo);
    }

    /// <summary>
    ///   Modify the relocation preset by the given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///    Relocation preset ID.
    /// </param>
    /// <param name="body">
    ///   The details for what to update.
    /// </param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPut("Preset/{presetID}")]
    public ActionResult<ApiRelocationPreset> PutRelocationPresetByPresetID([FromRoute] Guid presetID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] ModifyRelocationPresetBody body)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        var updated = false;
        if (!string.IsNullOrEmpty(body.Name) && presetInfo.Name != body.Name)
        {
            presetInfo.Name = body.Name;
            updated = true;
        }
        if (body.IsDefault.HasValue && presetInfo.IsDefault != body.IsDefault.Value)
        {
            presetInfo.IsDefault = body.IsDefault.Value;
            updated = true;
        }
        if (updated)
            presetManager.UpdatePreset(presetInfo);

        return new ApiRelocationPreset(presetInfo, presetInfo.ProviderInfo);
    }

    /// <summary>
    ///   Applies a JSON patch document to modify the relocation preset by the
    ///   given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <param name="patchDocument">
    ///   A JSON Patch document containing the modifications to be applied to
    ///   the relocation preset.
    /// </param>
    /// <returns>
    ///   The newly updated <see cref="ApiRelocationPreset"/>.
    /// </returns>
    [Authorize("admin")]
    [HttpPatch("Preset/{presetID}")]
    public ActionResult<ApiRelocationPreset> PatchRelocationPresetByPresetID([FromRoute] Guid presetID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JsonPatchDocument<ModifyRelocationPresetBody> patchDocument)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        var body = new ModifyRelocationPresetBody() { Name = presetInfo.Name, IsDefault = presetInfo.IsDefault };
        patchDocument.ApplyTo(body, ModelState);
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        return PutRelocationPresetByPresetID(presetID, body);
    }

    /// <summary>
    /// Delete the relocation preset by the given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <returns>
    ///   No content.
    /// </returns>
    [Authorize("admin")]
    [HttpDelete("Preset/{presetID}")]
    public ActionResult DeleteRelocationPresetByPresetID([FromRoute] Guid presetID)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        if (presetInfo.IsDefault)
            return BadRequest("The default relocation preset cannot be deleted.");

        presetManager.DeletePreset(presetInfo);

        return NoContent();
    }

    /// <summary>
    ///   Get the relocation provider by the given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <returns>
    ///   The <see cref="RelocationProvider"/> for the preset.
    /// </returns>
    [HttpGet("Preset/{presetID}/Provider")]
    public ActionResult<RelocationProvider> GetRelocationProviderByPresetID([FromRoute] Guid presetID)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        if (presetInfo.ProviderInfo is not { } providerInfo)
            return NotFound("Relocation provider not found for relocation preset.");

        return new RelocationProvider(providerInfo, relocationService.GetAvailability(providerInfo));
    }

    #region Presets | Preview

    /// <summary>
    ///   Preview what would happen if you were to apply the relocation preset by
    ///   the given preset ID to the given files.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <param name="fileIDs">
    ///   The file IDs to preview.
    /// </param>
    /// <param name="move">
    ///   Whether or not to get the destination of the files. If <c>null</c>, to
    ///   <see cref="RelocationSummary.MoveOnImport"/>.
    /// </param>
    /// <param name="rename">
    ///   Whether or not to get the new name of the files. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.RenameOnImport"/>.
    /// </param>
    /// <param name="allowRelocationInsideDestination">
    ///   Whether or not to allow relocation of files inside the destination. If
    ///   <c>null</c>, defaults to <see cref="RelocationSummary.AllowRelocationInsideDestinationOnImport"/>.
    /// </param>
    /// <returns>
    ///   A stream of <see cref="ApiRelocationResult"/>s.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preset/{presetID}/Preview")]
    public ActionResult<IEnumerable<ApiRelocationResult>> BatchRelocateFilesByScriptID(
        [FromRoute] Guid presetID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] IEnumerable<int> fileIDs,
        bool? move = null,
        bool? rename = null,
        bool? allowRelocationInsideDestination = null
    )
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        return Ok(InternalBatchPreviewFiles(
            fileIDs,
            presetInfo,
            move ?? presetManager.MoveOnImport,
            rename ?? presetManager.RenameOnImport,
            allowRelocationInsideDestination ?? presetManager.AllowRelocationInsideDestinationOnImport
        ));
    }

    #endregion

    #region Presets | Relocate

    /// <summary>
    ///   Relocate the files with the relocation preset by the given preset ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <param name="fileIDs">
    ///   The file IDs to relocate.
    /// </param>
    /// <param name="deleteEmptyDirectories">
    ///   Whether or not to delete empty directories. Defaults to true.
    /// </param>
    /// <param name="move">
    ///   Whether or not to get the destination of the files. If <c>null</c>, to
    ///   <see cref="RelocationSummary.MoveOnImport"/>.
    /// </param>
    /// <param name="rename">
    ///   Whether or not to get the new name of the files. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.RenameOnImport"/>.
    /// </param>
    /// <param name="allowRelocationInsideDestination">
    ///   Whether or not to allow relocation of files inside the destination. If
    ///   <c>null</c>, defaults to <see cref="RelocationSummary.AllowRelocationInsideDestinationOnImport"/>.
    /// </param>
    /// <param name="replaceSameVideoAtDestination">
    ///   Whether relocating onto the path of another copy of the same video
    ///   replaces it rather than leaving the file where it is. If <c>null</c>,
    ///   defaults to <see cref="RelocationSummary.ReplaceSameVideoAtDestination"/>.
    /// </param>
    /// <returns>
    ///   A stream of <see cref="ApiRelocationResult"/>s.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("Preset/{presetID}/Relocate")]
    public ActionResult<IAsyncEnumerable<ApiRelocationResult>> BatchRelocateFilesByConfig(
        [FromRoute] Guid presetID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] IEnumerable<int> fileIDs,
        [FromQuery] bool deleteEmptyDirectories = true,
        [FromQuery] bool? move = null,
        [FromQuery] bool? rename = null,
        [FromQuery] bool? allowRelocationInsideDestination = null,
        [FromQuery] bool? replaceSameVideoAtDestination = null
    )
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        return Ok(
            InternalBatchRelocateFiles(fileIDs, new AutoRelocateRequest
            {
                Preset = presetInfo,
                DeleteEmptyDirectories = deleteEmptyDirectories,
                Move = move ?? presetManager.MoveOnImport,
                Rename = rename ?? presetManager.RenameOnImport,
                AllowRelocationInsideDestination = allowRelocationInsideDestination ?? presetManager.AllowRelocationInsideDestinationOnImport,
                ReplaceSameVideoAtDestination = replaceSameVideoAtDestination ?? presetManager.ReplaceSameVideoAtDestination,
            })
        );
    }

    #endregion

    #region Relocation | Configuration

    /// <summary>
    ///   Get the current configuration for the relocation preset with the given
    ///   ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <returns>
    ///   The current configuration for the relocation preset.
    /// </returns>
    [Produces("application/json")]
    [HttpGet("Preset/{presetID}/Configuration")]
    public ActionResult GetConfigurationForRelocationPresetByPresetID(Guid presetID)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        if (presetInfo.ProviderInfo is not { } providerInfo)
        {
            if (presetInfo.Configuration is null)
                return NotFound("Relocation provider not found for relocation preset.");

            // Without the provider the secrets can't be masked, so only an admin sees the raw configuration.
            if (User.IsAdmin is 0)
                return Forbid();

            // Support showing the configuration in the REST API even if the provider is unavailable.
            return Content(Encoding.UTF8.GetString(presetInfo.Configuration!), "application/json");
        }

        if (providerInfo.ConfigurationInfo is null)
            return NotFound("Relocation provider does not support configuration.");

        try
        {
            var config = presetInfo.LoadConfiguration();
            return Content(configurationService.MaskSecrets(providerInfo.ConfigurationInfo, configurationService.Serialize(config)), "application/json");
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
    }

    /// <summary>
    ///   Overwrite the contents of the configuration for the relocation preset
    ///   with the given ID.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <param name="body">
    ///   The new configuration.
    /// </param>
    /// <returns>
    ///   Ok if successful.
    /// </returns>
    [Authorize("admin")]
    [HttpPut("Preset/{presetID}/Configuration")]
    public ActionResult PutConfigurationForRelocationPresetByPresetID(Guid presetID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken? body)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        try
        {
            var json = body is null or { Type: JTokenType.Null } ? null : body.ToString(Formatting.None, [new StringEnumConverter()]);
            // A preset keeps its own configuration document, so the stored copy
            // for the restore pass is the preset's, not the provider's.
            if (json is not null && presetInfo.ProviderInfo?.ConfigurationInfo is { } configurationInfo && ConfigurationSecrets.ContainsSecrets(configurationInfo.Type))
            {
                if (configurationService is not ConfigurationService service)
                    throw new InvalidOperationException("Restoring a masked secret needs the server's own configuration service.");

                var current = presetInfo.Configuration is { } stored ? JToken.Parse(Encoding.UTF8.GetString(stored)) : null;
                var (restored, errors) = service.RestoreMaskedSecrets(JToken.Parse(json), current, configurationInfo.Type);
                if (errors.Count > 0)
                    return ValidationProblem(errors);
                json = restored.ToString(Formatting.None);
            }

            presetInfo.SaveConfiguration(json);

            return Ok();
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
    }

    /// <summary>
    ///   Patches the configuration for the relocation preset with the given ID
    ///   using a JSON patch document.
    /// </summary>
    /// <param name="presetID">
    ///   Relocation preset ID.
    /// </param>
    /// <param name="patchDocument">
    ///   JSON patch document with operations to apply.
    /// </param>
    /// <returns>
    ///   Ok if successful.
    /// </returns>
    [Authorize("admin")]
    [HttpPatch("Preset/{presetID}/Configuration")]
    public ActionResult PatchConfigurationForRelocationPresetByPresetID(Guid presetID, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JsonPatchDocument patchDocument)
    {
        if (presetManager.GetStoredPreset(presetID) is not { } presetInfo)
            return NotFound("Relocation preset not found");

        try
        {
            var config = presetInfo.LoadConfiguration();
            patchDocument.ApplyTo(config);

            presetInfo.SaveConfiguration(config);

            return Ok();
        }
        catch (ConfigurationValidationException ex)
        {
            return ValidationProblem(ex.ValidationErrors);
        }
    }

    #endregion

    #endregion
}
