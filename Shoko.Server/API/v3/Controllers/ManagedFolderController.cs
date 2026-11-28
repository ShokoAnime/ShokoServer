using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.ModelBinders;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.API.v3.Models.Common;
using Shoko.Server.API.v3.Models.Shoko;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;
using Shoko.Server.Settings;

using AbstractDropFolderType = Shoko.Abstractions.Video.Enums.DropFolderType;
using Path = System.IO.Path;

namespace Shoko.Server.API.v3.Controllers;

/// <summary>
///   Responsible for handling managed folders.
/// </summary>
/// <param name="settingsProvider">
///   The settings provider.
/// </param>
/// <param name="videoService">
///   The video service.
/// </param>
/// <param name="managedFolderRepository">
///   The managed folder repository.
/// </param>
/// <param name="videoRepository">
///   The video repository.
/// </param>
/// <param name="videoPlaceRepository">
///   The video place repository.
/// </param>
/// <param name="fileSystem">
///   The file system.
/// </param>
/// <param name="logger">
///   The logger.
/// </param>
[ApiController]
[Route("/api/v{version:apiVersion}/[controller]")]
[ApiV3]
[Authorize]
public class ManagedFolderController(
    ISettingsProvider settingsProvider,
    IVideoService videoService,
    ShokoManagedFolderRepository managedFolderRepository,
    VideoLocalRepository videoRepository,
    VideoLocal_PlaceRepository videoPlaceRepository,
    IFileSystem fileSystem,
    ILogger<ManagedFolderController> logger
) : BaseController(settingsProvider)
{
    /// <summary>
    /// List all managed folders
    /// </summary>
    /// <returns></returns>
    [HttpGet]
    public ActionResult<List<ManagedFolder>> GetAllManagedFolders()
        => managedFolderRepository.GetAll()
            .Select(a => new ManagedFolder(a))
            .ToList();

    /// <summary>
    /// Add a new managed folder. Does not run import on the folder, so you must scan it yourself.
    /// </summary>
    /// <returns><see cref="ManagedFolder"/> with generated values like ID</returns>
    [Authorize("admin")]
    [HttpPost]
    public ActionResult<ManagedFolder> AddManagedFolder(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] ManagedFolder.Input.CreateManagedFolderBody body
    )
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        if (string.IsNullOrEmpty(body.Path))
            return ValidationProblem("Path not provided. Managed Folders must be a location that exists on the server.", nameof(body.Path));

        body.Path = body.Path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (body.Path[^1] != Path.DirectorySeparatorChar)
            body.Path += Path.DirectorySeparatorChar;
        if (!fileSystem.DirectoryExists(body.Path))
            return ValidationProblem("Path does not exist. Managed Folders must be a location that exists on the server.", nameof(body.Path));

        if (managedFolderRepository.GetAll().Any(iF => body.Path.StartsWith(iF.Path, StringComparison.OrdinalIgnoreCase) || iF.Path.StartsWith(body.Path, StringComparison.OrdinalIgnoreCase)))
            return ValidationProblem("Unable to nest a managed folder within another managed folder.", nameof(body.Path));

        try
        {
            var dropFolderType = AbstractDropFolderType.Excluded;
            if (body.DropFolderType.HasFlag(DropFolderType.Source))
                dropFolderType |= AbstractDropFolderType.Source;
            if (body.DropFolderType.HasFlag(DropFolderType.Destination))
                dropFolderType |= AbstractDropFolderType.Destination;
            var newFolder = (ShokoManagedFolder)videoService.AddManagedFolder(new()
            {
                Name = body.Name,
                Path = body.Path,
                DropFolderType = dropFolderType,
                WatchForNewFiles = body.WatchForNewFiles,
                IsNetworkShare = body.IsNetworkShare,
            });
            return new ManagedFolder(newFolder);
        }
        catch (Exception e)
        {
            return InternalError(e.Message);
        }
    }

    /// <summary>
    ///   Notify the server that it may have been changes at the given absolute path.
    /// </summary>
    /// <param name="body">The body containing the absolute path.</param>
    /// <returns>
    ///   No content, or a validation problem when the path is outside of every
    ///   managed folder.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("NotifyChangeDetected")]
    public ActionResult NotifyVideoFileChangeDetectedAbsolutePath(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] ManagedFolder.Input.NotifyChangeDetectedAbsoluteBody body
    )
    {
        var (folder, relativePath) = managedFolderRepository.GetFromAbsolutePath(body.Path);
        if (folder is null)
            return ValidationProblem("The path is outside of every managed folder.", nameof(body.Path));

        NotifyInBackground(folder, relativePath, body.UpdateMylist);
        return NoContent();
    }

    /// <summary>
    ///   Handles a detected change after the request has been answered,
    ///   logging a failure rather than leaving it unobserved.
    /// </summary>
    /// <param name="folder">The managed folder.</param>
    /// <param name="relativePath">The path relative to the folder, or <c>null</c> for the whole folder.</param>
    /// <param name="updateMylist">Whether to update the user's MyList.</param>
    private void NotifyInBackground(ShokoManagedFolder folder, string? relativePath, bool updateMylist)
        => Task.Run(ActorContext.Carry(async () =>
        {
            try
            {
                await videoService.NotifyVideoFileChangeDetected(folder, relativePath, updateMylist);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not process the change detected at {RelativePath} in managed folder {FolderID}", relativePath, folder.ID);
            }
        }));

    /// <summary>
    /// Get the <see cref="ManagedFolder"/> by the given <paramref name="folderID"/>.
    /// </summary>
    /// <param name="folderID">Managed Folder ID</param>
    /// <returns></returns>
    [HttpGet("{folderID}")]
    public ActionResult<ManagedFolder> GetManagedFolderByFolderID([FromRoute, Range(1, int.MaxValue)] int folderID)
    {
        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found.");

        return new ManagedFolder(folder);
    }

    /// <summary>
    /// Patch the <see cref="ManagedFolder"/> by the given <paramref name="folderID"/> using JSON Patch.
    /// </summary>
    /// <param name="folderID">Managed Folder ID</param>
    /// <param name="patch">JSON Patch document</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPatch("{folderID}")]
    public ActionResult PatchManagedFolderByFolderID([FromRoute, Range(1, int.MaxValue)] int folderID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] JsonPatchDocument<ManagedFolder> patch)
    {
        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found.");

        var patchModel = new ManagedFolder(folder);
        patch.ApplyTo(patchModel, ModelState);
        if (!TryValidateModel(patchModel))
            return ValidationProblem(ModelState);

        var update = new ManagedFolderUpdateData
        {
            Name = patchModel.Name,
            Path = patchModel.Path,
            DropFolderType = (AbstractDropFolderType)patchModel.DropFolderType,
            WatchForNewFiles = patchModel.WatchForNewFiles,
        };
        // Only when given, so a client that does not know the setting leaves it as it is.
        if (patchModel.HasIsNetworkShare)
            update.IsNetworkShare = patchModel.IsNetworkShare;
        videoService.UpdateManagedFolder(folder, update);

        return Ok();
    }

    /// <summary>
    /// Edit Managed Folder. This replaces all values. 
    /// </summary>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpPut]
    public ActionResult EditManagedFolder([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] ManagedFolder body)
    {
        ShokoManagedFolder? folder = null;
        if (body.ID is 0)
            ModelState.AddModelError(nameof(body.ID), "ID missing. If this is a new Folder, then use POST.");
        else if (managedFolderRepository.GetByID(body.ID) is not { } folder0)
            ModelState.AddModelError(nameof(body.ID), "ID invalid. If this is a new Folder, then use POST.");
        else
            folder = folder0;

        if (string.IsNullOrEmpty(body.Path))
            ModelState.AddModelError(nameof(body.Path), "Path not provided. Managed Folders must be a location that exists on the server.");
        body.Path = body.Path?.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty;
        if (body.Path[^1] != Path.DirectorySeparatorChar)
            body.Path += Path.DirectorySeparatorChar;
        if (!string.IsNullOrEmpty(body.Path) && !fileSystem.DirectoryExists(body.Path))
            ModelState.AddModelError(nameof(body.Path), "Path does not exist. Managed Folders must be a location that exists on the server.");
        if (managedFolderRepository.GetAll().ExceptBy([body.ID], iF => iF.ID)
            .Any(iF => body.Path.StartsWith(iF.Path, StringComparison.OrdinalIgnoreCase) || iF.Path.StartsWith(body.Path, StringComparison.OrdinalIgnoreCase)))
            ModelState.AddModelError(nameof(body.Path), "Unable to nest a managed folder within another managed folder.");
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var update = new ManagedFolderUpdateData
        {
            Name = body.Name,
            Path = body.Path,
            DropFolderType = (AbstractDropFolderType)body.DropFolderType,
            WatchForNewFiles = body.WatchForNewFiles,
        };
        // Only when given, so a client that does not know the setting leaves it as it is.
        if (body.HasIsNetworkShare)
            update.IsNetworkShare = body.IsNetworkShare;
        videoService.UpdateManagedFolder(folder!, update);

        return Ok();
    }

    /// <summary>
    /// Delete a Managed Folder
    /// </summary>
    /// <param name="folderID">Managed Folder ID</param>
    /// <param name="removeRecords">If this is false, then VideoLocals, DuplicateFiles, and several other things will be left intact. This is for migration of files to new locations.</param>
    /// <param name="skipEvents">If this is true, and <paramref name="removeRecords"/> is true, then providers will sync state for the removed files</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpDelete("{folderID}")]
    public async Task<ActionResult> DeleteManagedFolderByFolderID([FromRoute, Range(1, int.MaxValue)] int folderID, [FromQuery] bool removeRecords = true,
        [FromQuery] bool skipEvents = false)
    {
        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found.");

        await videoService.RemoveManagedFolder(folder, !removeRecords, skipEvents);

        return Ok();
    }

    /// <summary>
    ///   Scan a specific managed folder. This will checks ALL files, not just
    ///   new ones. Good for cleaning up files in strange states and making drop
    ///   folders retry moves.
    /// </summary>
    /// <param name="folderID">Managed Folder ID</param>
    /// <param name="relativePath">Relative path to scan.</param>
    /// <param name="onlyNewFiles">Only scan new files</param>
    /// <param name="skipEvents">Skip provider-specific state sync for this folder's files</param>
    /// <param name="repairGroups">Once the scan is done, read again on disk the videos of the scanned locations that are or were symbolic links, or have more than one location, and store their file groups. Defaults to <c>true</c>.</param>
    /// <param name="priority">Prioritize this job in the queue.</param>
    /// <returns></returns>
    [Authorize("admin")]
    [HttpGet("{folderID}/Scan")]
    public async Task<ActionResult> ScanManagedFolderByFolderID(
        [FromRoute, Range(1, int.MaxValue)] int folderID,
        [FromQuery] string relativePath = "",
        [FromQuery] bool onlyNewFiles = false,
        [FromQuery] bool skipEvents = false,
        [FromQuery] bool repairGroups = true,
        [FromQuery] bool priority = false
    )
    {
        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found");
        await videoService.ScheduleScanForManagedFolder(folder, new()
        {
            RelativePath = relativePath,
            OnlyNewFiles = onlyNewFiles,
            SkipEvents = skipEvents,
            RepairGroups = repairGroups,
        }, prioritize: priority);
        return Ok();
    }

    /// <summary>
    ///   Notify the server that it may have been changes at the given relative path.
    /// </summary>
    /// <param name="folderID">Managed Folder ID</param>
    /// <param name="body">The body containing the absolute path.</param>
    /// <returns>
    ///   No content.
    /// </returns>
    [Authorize("admin")]
    [HttpPost("{folderID}/NotifyChangeDetected")]
    public ActionResult NotifyVideoFileChangeDetectedRelativePathByFolderID(
        [FromRoute, Range(1, int.MaxValue)] int folderID,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] ManagedFolder.Input.NotifyChangeDetectedRelativeBody body
    )
    {
        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found.");

        NotifyInBackground(folder, body.RelativePath, body.UpdateMylist);
        return NoContent();
    }

    /// <summary>
    /// Get all <see cref="File"/>s in the <see cref="ManagedFolder"/> with the given <paramref name="folderID"/>.
    /// </summary>
    /// <param name="folderID">Managed folder ID</param>
    /// <param name="pageSize">The page size. Set to <code>0</code> to disable pagination.</param>
    /// <param name="page">The page index.</param>
    /// <param name="folderPath">Filter the list to only contain files starting with the given parent folder path.</param>
    /// <param name="include">Include items that are not included by default</param>
    /// <returns></returns>
    [HttpGet("{folderID}/File")]
    public ActionResult<ListResult<File>> GetFilesInManagedFolder([FromRoute, Range(1, int.MaxValue)] int folderID,
        [FromQuery, Range(0, 10000)] int pageSize = 200,
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery] string? folderPath = null,
        [FromQuery, ModelBinder(typeof(CommaDelimitedModelBinder))] FileNonDefaultIncludeType[]? include = default)
    {
        include ??= [];

        if (managedFolderRepository.GetByID(folderID) is not { } folder)
            return NotFound("Folder not found: " + folderID);

        IEnumerable<VideoLocal_Place> locations = videoPlaceRepository.GetByManagedFolderID(folder.ID);

        // Filter the list to only files matching a certain sub-path.
        if (!string.IsNullOrEmpty(folderPath))
        {
            folderPath = folderPath
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);

            // Remove leading separator.
            if (folderPath.Length > 0 && folderPath[0] == Path.DirectorySeparatorChar)
                folderPath = folderPath[1..];

            // Append tailing separator if the string is not empty, since we're searching for the folder path.
            if (folderPath.Length > 0 && folderPath[^1] != Path.DirectorySeparatorChar)
                folderPath += Path.DirectorySeparatorChar;

            // Only filter if we still have a path to filter.
            if (!string.IsNullOrEmpty(folderPath))
                locations = locations
                    .Where(place => place.RelativePath.StartsWith(folderPath));
        }

        return locations
            .GroupBy(place => place.VideoID)
            .Select(places => videoRepository.GetByID(places.Key))
            .WhereNotNull()
            .Where(User.IsAllowedToSee)
            .OrderBy(file => file.DateTimeCreated)
            .ToListResult(file => new File(
                HttpContext,
                file,
                include.Contains(FileNonDefaultIncludeType.XRefs),
                include.Contains(FileNonDefaultIncludeType.ReleaseInfo),
                include.Contains(FileNonDefaultIncludeType.MediaInfo),
                include.Contains(FileNonDefaultIncludeType.AbsolutePaths),
                include.Contains(FileNonDefaultIncludeType.Stat)
            ), page, pageSize);
    }
}
