using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Microsoft.Extensions.Logging;
using NHibernate;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Media;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.Databases;
using Shoko.Server.MediaInfo;
using Shoko.Server.MediaInfo.Subtitles;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling.Jobs.Actions;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Server.Services.Ogg;
using Shoko.Server.Settings;

#pragma warning disable CS0618
namespace Shoko.Server.Services;

public class VideoService : IVideoService
{

    private readonly ILogger<VideoService> _logger;

    private readonly VideoLocal_PlaceRepository _placeRepository;

    private readonly VideoLocalRepository _videoLocalRepository;

    private readonly VideoLocal_PlaceRepository _videoLocalPlaceRepository;

    private readonly VideoLocal_HashDigestRepository _videoLocalHashRepository;

    private readonly ShokoManagedFolderRepository _managedFolderRepository;

    private readonly FileNameHashRepository _fileNameHashRepository;

    private readonly VideoHashingService _videoHashingService;

    private readonly IVideoReleaseService _videoReleaseService;

    private readonly IVideoRelocationService _relocationService;

    private readonly IQueueScheduler _scheduler;

    private readonly IMylistService _mylistService;

    private readonly ISettingsProvider _settingsProvider;

    private readonly DatabaseFactory _databaseFactory;

    private readonly IFileSystem _fileSystem;

    /// <inheritdoc/>
    public event EventHandler<VideoFileDetectedEventArgs>? VideoFileDetected;

    /// <inheritdoc/>
    public event EventHandler<VideoFileEventArgs>? VideoFileDeleted;

    /// <inheritdoc/>
    public event EventHandler<VideoFileHashedEventArgs>? VideoFileHashed;

    /// <inheritdoc/>
    public event EventHandler<VideoFileRelocatedEventArgs>? VideoFileRelocated;

    /// <inheritdoc/>
    public event EventHandler<VideoUpdatedEventArgs>? VideoUpdated;

    public event EventHandler<VideoFileKeptChangedEventArgs>? VideoFileKeptChanged;

    /// <inheritdoc/>
    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderAdded;

    /// <inheritdoc/>
    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderUpdated;

    /// <inheritdoc/>
    public event EventHandler<ManagedFolderChangedEventArgs>? ManagedFolderRemoved;

    public VideoService(
        ILogger<VideoService> logger,
        VideoLocal_PlaceRepository placeRepository,
        VideoLocalRepository videoLocalRepository,
        VideoLocal_PlaceRepository videoLocalPlaceRepository,
        VideoLocal_HashDigestRepository videoLocalHashRepository,
        ShokoManagedFolderRepository managedFolderRepository,
        FileNameHashRepository fileNameHashRepository,
        IVideoHashingService videoHashingService,
        IVideoReleaseService videoReleaseService,
        IVideoRelocationService relocationService,
        IQueueScheduler schedulerFactory,
        IMylistService mylistService,
        ISettingsProvider settingsProvider,
        DatabaseFactory databaseFactory,
        IFileSystem fileSystem
    )
    {
        _logger = logger;
        _placeRepository = placeRepository;
        _videoLocalRepository = videoLocalRepository;
        _videoLocalPlaceRepository = videoLocalPlaceRepository;
        _videoLocalHashRepository = videoLocalHashRepository;
        _managedFolderRepository = managedFolderRepository;
        _fileNameHashRepository = fileNameHashRepository;
        _videoHashingService = (VideoHashingService)videoHashingService;
        _videoReleaseService = videoReleaseService;
        _relocationService = relocationService;
        _scheduler = schedulerFactory;
        _mylistService = mylistService;
        _settingsProvider = settingsProvider;
        _databaseFactory = databaseFactory;
        _fileSystem = fileSystem;

        ShokoEventHandler.Instance.FileDeleted += OnFileDeleted;
        _videoHashingService.VideoFileHashed += OnVideoFileHashed;
        _relocationService.FileRelocated += OnFileRelocated;
        _managedFolderRepository.ManagedFolderAdded += OnManagedFolderAdded;
        _managedFolderRepository.ManagedFolderUpdated += OnManagedFolderUpdated;
        _managedFolderRepository.ManagedFolderRemoved += OnManagedFolderRemoved;
    }

    ~VideoService()
    {
        ShokoEventHandler.Instance.FileDeleted -= OnFileDeleted;
        _videoHashingService.VideoFileHashed -= OnVideoFileHashed;
        _relocationService.FileRelocated -= OnFileRelocated;
        _managedFolderRepository.ManagedFolderAdded -= OnManagedFolderAdded;
        _managedFolderRepository.ManagedFolderUpdated -= OnManagedFolderUpdated;
        _managedFolderRepository.ManagedFolderRemoved -= OnManagedFolderRemoved;
    }

    #region Event Forwarding

    private void OnFileDeleted(object? sender, VideoFileEventArgs eventArgs)
    {
        VideoFileDeleted?.Invoke(this, eventArgs);
    }

    private void OnVideoFileHashed(object? sender, VideoFileHashedEventArgs eventArgs)
    {
        VideoFileHashed?.Invoke(this, eventArgs);
    }

    private void OnFileRelocated(object? sender, VideoFileRelocatedEventArgs eventArgs)
    {
        // A moved file can break the links to it, or a moved link can now lead elsewhere.
        try
        {
            if (_videoLocalRepository.GetByID(eventArgs.Video.LocalID) is { } video)
                RepairVideoFileGroups(video);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update the file groups of a moved video; {VideoID}", eventArgs.Video.LocalID);
        }

        VideoFileRelocated?.Invoke(this, eventArgs);
    }

    private void OnManagedFolderAdded(object? sender, ManagedFolderChangedEventArgs eventArgs)
    {
        ManagedFolderAdded?.Invoke(this, eventArgs);
    }

    private void OnManagedFolderUpdated(object? sender, ManagedFolderChangedEventArgs eventArgs)
    {
        ManagedFolderUpdated?.Invoke(this, eventArgs);
    }

    private void OnManagedFolderRemoved(object? sender, ManagedFolderChangedEventArgs eventArgs)
    {
        ManagedFolderRemoved?.Invoke(this, eventArgs);
    }

    #endregion Event Forwarding

    #region Setup

    private IReadOnlyList<IManagedFolderIgnoreRule> _ignoreRules = [];

    public IReadOnlyList<IManagedFolderIgnoreRule> IgnoreRules => _ignoreRules;

    public void AddParts(IEnumerable<IManagedFolderIgnoreRule> rules)
    {
        if (_ignoreRules.Count > 0)
            return;

        _ignoreRules = rules.ToList();
    }

    public IReadOnlySet<string> VideoExtensions
    {
        get => _settingsProvider.GetSettings().Import.VideoExtensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        set => _settingsProvider.GetSettings().Import.VideoExtensions = value.ToList();
    }

    public bool IsAllowedVideoExtension(string fileName)
        => _settingsProvider.GetSettings().Import.VideoExtensions.Any(extName => fileName.EndsWith(extName, StringComparison.OrdinalIgnoreCase));

    #endregion

    #region Video File

    public int MaxAutoScanAttemptsPerVideo
    {
        get => _settingsProvider.GetSettings().Import.MaxAutoScanAttemptsPerFile;
        set
        {
            if (value is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(MaxAutoScanAttemptsPerVideo), value, "Value must be between 0 and 100");
            _settingsProvider.GetSettings().Import.MaxAutoScanAttemptsPerFile = value;
            _settingsProvider.SaveSettings();
        }
    }

    public bool GroupLinkedFiles
    {
        get => _settingsProvider.GetSettings().Import.GroupLinkedFiles;
        set
        {
            _settingsProvider.GetSettings().Import.GroupLinkedFiles = value;
            _settingsProvider.SaveSettings();
        }
    }

    /// <inheritdoc/>
    public IVideoFile SetVideoFileKept(IVideoFile videoFile, bool isKept)
    {
        ArgumentNullException.ThrowIfNull(videoFile);

        var location = _placeRepository.GetByID(videoFile.ID)
            ?? throw new ArgumentException("The video file is not stored in Shoko.", nameof(videoFile));
        if (location.IsKept == isKept)
            return location;

        location.IsKept = isKept;
        _placeRepository.Save(location);
        try
        {
            VideoFileKeptChanged?.Invoke(this, new() { File = location, IsKept = isKept, Actor = ActorContext.CurrentActor });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Got an error in a VideoFileKeptChanged event.");
        }

        return location;
    }

    /// <inheritdoc/>
    public IReadOnlyList<VideoFileGroup> GetVideoFileGroups(IVideo video, bool ignoreKept = false)
    {
        ArgumentNullException.ThrowIfNull(video);

        var videoLocal = video as VideoLocal ?? _videoLocalRepository.GetByID(video.LocalID);
        if (videoLocal is null)
            return [];

        var firstAvailable = (videoLocal.FirstValidPlace ?? videoLocal.FirstResolvedPlace)?.ID;
        return VideoFileGrouper.Group(videoLocal.Places, GroupLinkedFiles, firstAvailable, ignoreKept);
    }

    /// <summary>
    ///   Reads a video's locations on disk and stores which are one group,
    ///   which of each is the primary, and which are symbolic links and where
    ///   they lead. A location with nothing at its path is left as stored.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <returns>Whether anything stored changed.</returns>
    internal bool RepairVideoFileGroups(VideoLocal video)
    {
        var locations = video.Places
            .Select(location => (Location: location, Disk: VideoFileGrouper.Read(_fileSystem, location.Path)))
            .Where(tuple => tuple.Disk.Exists)
            .ToList();
        if (locations.Count is 0)
            return false;

        var primaries = VideoFileGrouper.FindPrimaries(locations);
        var changed = new List<VideoLocal_Place>();
        foreach (var (location, disk) in locations)
        {
            var primary = primaries[location.ID];
            if (location.PrimaryLocationID == primary && location.IsSymbolicLink == disk.IsSymbolicLink && location.SymbolicLinkTarget == disk.SymbolicLinkTarget)
                continue;

            _logger.LogTrace("Updating the group of a location; {Path} (Video={VideoID}, Place={PlaceID}, Primary={PrimaryID}, IsSymbolicLink={IsSymbolicLink})", location.Path, video.VideoLocalID, location.ID, primary, disk.IsSymbolicLink);
            location.PrimaryLocationID = primary;
            location.IsSymbolicLink = disk.IsSymbolicLink;
            location.SymbolicLinkTarget = disk.SymbolicLinkTarget;
            changed.Add(location);
        }

        if (changed.Count > 0)
            _placeRepository.Save(changed);
        return changed.Count > 0;
    }

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetVideosWithDuplicates(bool ignoreKept = false)
        => WithDuplicates(_videoLocalRepository.GetAll(), ignoreKept);

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetVideosWithDuplicates(ISeries series, bool ignoreKept = false)
    {
        ArgumentNullException.ThrowIfNull(series);
        return WithDuplicates(series.Videos, ignoreKept);
    }

    private List<IVideo> WithDuplicates(IEnumerable<IVideo> videos, bool ignoreKept)
        => videos
            // Only a video with more than one location can have more than one group, and only those are read.
            .Where(video => video.Files.Count > 1 && GetVideoFileGroups(video, ignoreKept).Any(group => !group.IsPreferred))
            .DistinctBy(video => video.LocalID)
            .OrderBy(video => video.LocalID)
            .ToList();

    /// <summary>
    ///   The locations to remove so that only the groups to keep are left:
    ///   every location of every group that is not preferred, so no link is
    ///   left pointing at a removed file.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="ignoreKept">Whether to treat no location as kept.</param>
    /// <returns>The locations, by group, the file itself last.</returns>
    internal IReadOnlyList<IVideoFile> GetVideoFilesToAutoRemove(IVideo video, bool ignoreKept = false)
        => GetVideoFileGroups(video, ignoreKept)
            .Where(group => !group.IsPreferred)
            .SelectMany(group => group.Files.Reverse())
            .ToList();

    /// <inheritdoc/>
    public IEnumerable<IVideoFile> GetAllVideoFiles()
        => _placeRepository.GetAll().AsQueryable();

    /// <inheritdoc/>
    public IVideoFile? GetVideoFileByID(int fileID)
        => fileID <= 0 ? null : _placeRepository.GetByID(fileID);

    // This will be slow for now, but at least it gets the job done.
    /// <inheritdoc/>
    public IVideoFile? GetVideoFileByAbsolutePath(string absolutePath)
        => string.IsNullOrWhiteSpace(absolutePath) ? null : _placeRepository.GetAll()
            .FirstOrDefault(a => string.Equals(a.Path, absolutePath, PlatformUtility.StringComparison));

    /// <inheritdoc/>
    public IReadOnlyList<IVideoFile> GetVideoFilesByAbsolutePath(string absolutePath)
        => string.IsNullOrWhiteSpace(absolutePath) ? [] : _placeRepository.GetAll()
            .Where(a => string.Equals(a.Path, absolutePath, PlatformUtility.StringComparison))
            .ToList();

    /// <inheritdoc/>
    public IVideoFile? GetVideoFileByRelativePath(string relativePath, IManagedFolder? managedFolder = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        if (managedFolder is null)
            return _placeRepository.GetByRelativePath(relativePath);

        return _placeRepository.GetByRelativePathAndManagedFolderID(relativePath, managedFolder.ID);
    }

    /// <inheritdoc/>
    public IReadOnlyList<IVideoFile> GetVideoFilesInManagedFolder(IManagedFolder managedFolder, string? relativePath = null)
    {
        if (managedFolder is not ShokoManagedFolder folder)
            return [];

        relativePath = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);
        var videoFiles = _placeRepository.GetByManagedFolderID(folder.ID);
        if (string.IsNullOrEmpty(relativePath))
            return videoFiles;

        return videoFiles
            .Where(a => string.IsNullOrEmpty(relativePath) || a.RelativePath.StartsWith(relativePath, PlatformUtility.StringComparison))
            .ToList();
    }

    /// <inheritdoc/>
    public async Task NotifyVideoFileChangeDetected(string absolutePath, bool updateMylist = true, bool forceScan = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(absolutePath);

        var (managedFolder, relativePath) = _managedFolderRepository.GetFromAbsolutePath(absolutePath);
        if (managedFolder is null)
            throw new InvalidOperationException($"The path is outside of any managed folders: {absolutePath}");

        await NotifyVideoFileChangeDetected(managedFolder, relativePath, updateMylist, forceScan);
    }

    /// <inheritdoc/>
    public Task NotifyVideoFileChangeDetected(IManagedFolder managedFolder, string? relativePath = null, bool updateMylist = true, bool forceScan = false)
        => NotifyVideoFileChangeDetected(managedFolder, relativePath, updateMylist, forceScan, repairGroups: true);

    /// <summary>
    ///   Handles a change to a file, as
    ///   <see cref="NotifyVideoFileChangeDetected(IManagedFolder, string?, bool, bool)"/> does.
    /// </summary>
    /// <param name="managedFolder">
    ///   The managed folder the change is in.
    /// </param>
    /// <param name="relativePath">
    ///   The relative path inside the managed folder where something changed; a
    ///   directory, or nothing, scans that part of the folder instead.
    /// </param>
    /// <param name="updateMylist">
    ///   Set to <c>false</c> to not add or remove the release to the user's
    ///   MyList if any releases are found and saved for any video files or if
    ///   any video files have been deleted.
    /// </param>
    /// <param name="forceScan">
    ///   Set to <c>true</c> to force a scan of the video even if it has
    ///   exceeded the max allowed auto-scan attempts.
    /// </param>
    /// <param name="repairGroups">
    ///   Whether to read a known location's video on disk again and store its
    ///   file groups; off for a folder scan, which repairs the videos it needs
    ///   to once it is done.
    /// </param>
    private async Task NotifyVideoFileChangeDetected(IManagedFolder managedFolder, string? relativePath, bool updateMylist, bool forceScan, bool repairGroups)
    {
        ArgumentNullException.ThrowIfNull(managedFolder);

        // Don't trust the input to be cleaned beforehand.
        relativePath = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);

        // If some plugin or RESTful client decide to (ab)use this method to scan a directory,
        // then forward it to the scan method instead.
        var absolutePath = string.IsNullOrEmpty(relativePath)
             ? managedFolder.Path
             : Path.Join(managedFolder.Path, relativePath);
        if (string.IsNullOrEmpty(relativePath) || _fileSystem.DirectoryExists(absolutePath))
        {
            await ScanManagedFolder(managedFolder, new() { RelativePath = relativePath, OnlyNewFiles = false, SkipEvents = !updateMylist, CleanUpStructure = false });
            return;
        }

        if (!TryGetVideoAndLocation(managedFolder, ref relativePath, ref absolutePath, out var video, out var videoLocation))
        {
            // Logging occurs in TryGetVideoAndLocation.
            return;
        }

        var locationAvailable = videoLocation.IsAvailable;
        if (!locationAvailable && videoLocation.ID is 0)
        {
            _logger.LogInformation("File is unavailable, skipping: {Path}", absolutePath);
            return;
        }

        // A known location whose file changed size holds another file now. Hashing it again finds or makes its video,
        // before the duplicate check could take it for a copy of the video it held.
        if (locationAvailable && videoLocation.ID is not 0 && video.FileSize > 0 && GetFileSizeOnDisk(absolutePath) is var sizeOnDisk and > 0 && sizeOnDisk != video.FileSize)
        {
            _logger.LogInformation("File size changed, hashing it again: {Path} (Size={OldSize}→{NewSize})", absolutePath, video.FileSize, sizeOnDisk);
            try
            {
                await _videoHashingService.ScheduleGetHashesForPath(absolutePath, skipEvents: !updateMylist);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
            {
                _logger.LogWarning(ex, "{Message}", ex.Message);
            }
            return;
        }

        // A known location may have become, or stopped being, a link of another: its file group is stored again before
        // the duplicate check reads it.
        if (repairGroups && locationAvailable && videoLocation.ID is not 0 && video.VideoLocalID is not 0)
            RepairVideoFileGroups(video);

        var wasDeleted = await _videoHashingService.DeduplicateAndCleanup(video, videoLocation, skipEvents: !updateMylist, locationAvailable);
        if (wasDeleted)
        {
            _logger.LogInformation("File was deleted during missing file cleanup and/or file auto de-duplication: {Path}", absolutePath);
            return;
        }

        var settings = _settingsProvider.GetSettings();
        var videoIsKnown = !string.IsNullOrEmpty(video.Hash) && video.FileSize > 0;
        // Linked through a release of any source, not only AniDB.
        var isRecognized = videoIsKnown && video.IsRecognized;
        var shouldSave = videoIsKnown && locationAvailable && videoLocation.ID is 0;
        var shouldHash = !videoIsKnown || (video.Hashes is { } hashes && (hashes.Count == 0 || _videoHashingService.AllEnabledHashTypes.Any(a => !hashes.Any(b => b.Type == a))));
        var shouldRelocate = isRecognized && !shouldHash && locationAvailable;
        if (locationAvailable)
        {
            if (videoLocation.ID is 0)
            {
                try
                {
                    VideoFileDetected?.Invoke(null, new(relativePath, new FileSystemEntry(_fileSystem, absolutePath, isDirectory: false), managedFolder));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Got an error in a VideoFileDetected event.");
                }
            }

            if (isRecognized && !video.DateTimeImported.HasValue)
            {
                video.DateTimeImported = DateTime.Now;
                shouldSave = true;
            }
        }

        if (shouldSave)
        {
            _logger.LogTrace("Saving video record for path: {Path} (ED2K={ED2K}, Size={Size})", absolutePath, video.Hash, video.FileSize);
            _videoLocalRepository.Save(video, true);

            _logger.LogTrace("Saving video file record for path: {Path} (ED2K={ED2K}, Size={Size})", absolutePath, video.Hash, video.FileSize);
            videoLocation.VideoID = video.VideoLocalID;
            _videoLocalPlaceRepository.Save(videoLocation);
            RepairVideoFileGroups(video);
        }

        if (shouldHash)
        {
            _logger.LogTrace("Scheduling video hashing for: {Path}", absolutePath);
            try
            {
                await _videoHashingService.ScheduleGetHashesForPath(absolutePath, skipEvents: !updateMylist);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
            {
                _logger.LogWarning(ex, "{Message}", ex.Message);
            }
            return;
        }

        // An ignored video is not searched for or moved; its new locations are still saved above.
        if (video.IsIgnored)
        {
            _logger.LogTrace("Found ignored video file, not searching for a release or relocating it: {Path} (ED2K={ED2K}, Size={Size})", absolutePath, video.Hash, video.FileSize);
            return;
        }

        if (shouldRelocate)
        {
            _logger.LogTrace("Scheduling video relocation for: {Path}", absolutePath);
            await _relocationService.ScheduleAutoRelocationForVideoFile(videoLocation);
        }

        if (isRecognized)
        {
            _logger.LogTrace("Found existing video file with hashes and release info: {Path} (ED2K={ED2K}, Size={Size})", absolutePath, video.Hash, video.FileSize);
            return;
        }

        if (!_videoReleaseService.AutoMatchEnabled)
        {
            _logger.LogTrace("Found existing video file with hashes but without release info and auto-match is disabled: {Path} (ED2K={ED2K}, Size={Size})", absolutePath, video.Hash, video.FileSize);
            return;
        }

        if (
            !forceScan &&
            settings.Import.MaxAutoScanAttemptsPerFile > 0 &&
            _videoReleaseService.GetReleaseMatchAttemptsForVideo(video) is { Count: var count } &&
            count > settings.Import.MaxAutoScanAttemptsPerFile
        )
        {
            _logger.LogTrace(
                "Found existing video file with hashes but without release info with more than {MaxAutoScanAttemptsPerFile} attempts: {Path} (Attempts={Attempts}, ED2K={ED2K}, Size={Size})",
                settings.Import.MaxAutoScanAttemptsPerFile,
                absolutePath,
                count,
                video.Hash,
                video.FileSize
            );
            return;
        }

        _logger.LogTrace("Found existing video file with hashes but without release info: {Path} (ED2K={Hash})", absolutePath, video.Hash);
        await _videoReleaseService.ScheduleFindReleaseForVideo(video, skipEvents: !updateMylist);
    }

    /// <summary>
    ///   Reads the size of the file at the path, through a symbolic link to
    ///   its target, or <c>-1</c> when it cannot be read.
    /// </summary>
    private long GetFileSizeOnDisk(string absolutePath)
    {
        try
        {
            var resolvedPath = _fileSystem.ResolveSymbolicLink(absolutePath);
            return _fileSystem.GetFileSize(string.IsNullOrEmpty(resolvedPath) ? absolutePath : resolvedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogTrace(ex, "Could not read the file size: {Path}", absolutePath);
            return -1;
        }
    }

    /// <summary>
    ///   Finds the location of a file whose stored path is spelled in another
    ///   case than the path asked for, which a case-insensitive file system
    ///   allows. While the file exists, a location only counts when its stored
    ///   path leads to the same file, and the stored paths are spelled the way
    ///   the disk does: the location's own, and those of every location below
    ///   each folder spelled another way. Once the file is gone there is no
    ///   spelling to follow, so a location stored under another case of the
    ///   path is taken as it is, and only when the path's folders are on a
    ///   case-insensitive file system.
    /// </summary>
    /// <param name="managedFolder">The managed folder.</param>
    /// <param name="relativePath">
    ///   The path, relative to the managed folder, as spelled on disk while
    ///   the file exists.
    /// </param>
    /// <returns>The location, or <c>null</c>.</returns>
    private VideoLocal_Place? FindLocationStoredInAnotherCase(IManagedFolder managedFolder, string relativePath)
    {
        var path = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);
        if (path.Length is 0)
            return null;

        var candidates = _videoLocalPlaceRepository.GetByRelativePathIgnoringCase(managedFolder.ID, path);
        if (candidates.Count is 0)
            return null;

        if (!_fileSystem.TryGetIdentity(Path.Join(managedFolder.Path, PlatformUtility.NormalizePath(path, platformFormat: true)), out var identity))
            return IsCaseInsensitiveAt(_fileSystem, managedFolder.Path, path) ? candidates[0] : null;

        var location = candidates.FirstOrDefault(candidate => _fileSystem.TryGetIdentity(candidate.Path, out var candidateIdentity) && candidateIdentity == identity);
        if (location is null)
            return null;

        _logger.LogInformation("Found the stored location {StoredPath} spelled as {DiskPath} on disk; following the disk. (Location={LocationID}, ManagedFolder={ManagedFolderID})", location.RelativePath, path, location.ID, managedFolder.ID);
        return _videoLocalPlaceRepository.RespellLocation(location, path);
    }

    /// <summary>
    ///   The path as the disk spells it: each segment spelled exactly as
    ///   asked when that name is on disk, else the one name that differs only
    ///   in case and leads to the same entry.
    /// </summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="rootPath">The managed folder's full path.</param>
    /// <param name="relativePath">The path, relative to the managed folder, normalized.</param>
    /// <param name="spellingOnDisk">The path spelled as on disk.</param>
    /// <returns><c>true</c> when the path leads to an entry on disk.</returns>
    internal static bool TryGetSpellingOnDisk(IFileSystem fileSystem, string rootPath, string relativePath, [NotNullWhen(true)] out string? spellingOnDisk)
    {
        spellingOnDisk = null;
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is 0)
            return false;

        try
        {
            var current = rootPath;
            for (var index = 0; index < segments.Length; index++)
            {
                var isLast = index == segments.Length - 1;
                var names = (isLast ? fileSystem.GetFilePaths(current) : fileSystem.GetDirectoryPaths(current))
                    .Select(Path.GetFileName)
                    .OfType<string>()
                    .Where(name => string.Equals(name, segments[index], StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (!names.Contains(segments[index], StringComparer.Ordinal))
                {
                    if (!fileSystem.TryGetIdentity(Path.Join(current, segments[index]), out var wanted))
                        return false;

                    var match = names.FirstOrDefault(name => fileSystem.TryGetIdentity(Path.Join(current, name), out var identity) && identity == wanted);
                    if (match is null)
                        return false;

                    segments[index] = match;
                }

                current = Path.Join(current, segments[index]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        spellingOnDisk = string.Join('/', segments);
        return true;
    }

    /// <summary>
    ///   Whether the folders of a path are on a case-insensitive file system:
    ///   the deepest of them still on disk, with a name that has a case, leads
    ///   to the same folder spelled in the opposite case.
    /// </summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="rootPath">The managed folder's full path.</param>
    /// <param name="relativePath">The path, relative to the managed folder, normalized.</param>
    /// <returns><c>true</c> when the file system is known to ignore case there.</returns>
    internal static bool IsCaseInsensitiveAt(IFileSystem fileSystem, string rootPath, string relativePath)
    {
        var folder = Path.GetDirectoryName(Path.Join(rootPath, PlatformUtility.NormalizePath(relativePath, platformFormat: true)));
        while (!string.IsNullOrEmpty(folder))
        {
            var name = Path.GetFileName(folder);
            var parent = Path.GetDirectoryName(folder);
            var swapped = SwapCase(name);
            if (!string.IsNullOrEmpty(parent) && !string.Equals(swapped, name, StringComparison.Ordinal) && fileSystem.TryGetIdentity(folder, out var identity))
                return fileSystem.TryGetIdentity(Path.Join(parent, swapped), out var swappedIdentity) && swappedIdentity == identity;

            folder = parent;
        }

        return false;
    }

    private static string SwapCase(string value)
        => string.Create(value.Length, value, (span, source) =>
        {
            for (var index = 0; index < source.Length; index++)
                span[index] = char.IsUpper(source[index]) ? char.ToLowerInvariant(source[index]) : char.ToUpperInvariant(source[index]);
        });

    /// <summary>
    ///   Finds the video and location of a file, or makes new ones for a file
    ///   not stored yet. A path asked for in another case than the disk spells
    ///   it, as a case-insensitive file system allows, is spelled the way the
    ///   disk does first, and both paths given are changed to it.
    /// </summary>
    /// <param name="managedFolder">The managed folder.</param>
    /// <param name="relativePath">The path, relative to the managed folder, normalized.</param>
    /// <param name="absolutePath">The full path.</param>
    /// <param name="video">The video.</param>
    /// <param name="videoLocation">The location.</param>
    /// <returns><c>true</c> when the file is a video to handle.</returns>
    private bool TryGetVideoAndLocation(IManagedFolder managedFolder, ref string relativePath, ref string absolutePath, [NotNullWhen(true)] out VideoLocal? video, [NotNullWhen(true)] out VideoLocal_Place? videoLocation)
    {
        // check if we have already processed this file
        video = null;
        videoLocation = _videoLocalPlaceRepository.GetByRelativePathAndManagedFolderID(relativePath, managedFolder.ID);
        if (videoLocation is null && TryGetSpellingOnDisk(_fileSystem, managedFolder.Path, relativePath, out var spellingOnDisk)
            && !string.Equals(spellingOnDisk, relativePath, StringComparison.Ordinal))
        {
            relativePath = spellingOnDisk;
            absolutePath = Path.Join(managedFolder.Path, relativePath);
            videoLocation = _videoLocalPlaceRepository.GetByRelativePathAndManagedFolderID(relativePath, managedFolder.ID);
        }

        videoLocation ??= FindLocationStoredInAnotherCase(managedFolder, relativePath);
        if (videoLocation is not null)
        {
            video = videoLocation.VideoLocal;
            if (video is not null)
            {
                _logger.LogTrace("Video record found in database: {Filename}", relativePath);

                // This will only happen with DB corruption, so just clean up the mess.
                if (videoLocation.Path is not { Length: > 0 })
                {
                    _logger.LogTrace("Video file path is non-existent, removing record.");
                    if (video.Places.Count == 1)
                    {
                        _videoLocalRepository.Delete(video);
                        video = null;
                    }

                    _videoLocalPlaceRepository.Delete(videoLocation);
                    videoLocation = null;
                }
            }
        }

        if (video is null)
        {
            _logger.LogTrace("No existing video record, creating temporary record");
            video = new VideoLocal
            {
                DateTimeUpdated = DateTime.Now,
                DateTimeCreated = DateTime.Now,
                FileName = Path.GetFileName(relativePath),
                Hash = string.Empty,
            };
        }

        if (videoLocation is null)
        {
            if (!IsAllowedVideoExtension(relativePath))
            {
                _logger.LogInformation("File does not have an acceptable video extension, skipping: {Path}", relativePath);
                return false;
            }

            // If this is a new record, check if it's a symlink of another known
            // file or if it's a previously known file.
            if (video is { VideoLocalID: 0 })
            {
                var originalPath = PlatformUtility.EnsureUsablePath(Path.Join(managedFolder.Path, relativePath));
                var resolvedPath = _fileSystem.ResolveSymbolicLink(originalPath);
                if (string.IsNullOrEmpty(resolvedPath))
                {
                    resolvedPath = originalPath;
                }
                else
                {
                    _logger.LogTrace("File is a symbolic link. Original path: {OriginalFilePath}, Resolved path: {ResolvedFilePath}", originalPath, resolvedPath);
                    if (
                        _managedFolderRepository.GetFromAbsolutePath(resolvedPath) is ({ Path.Length: > 0 } resolvedFolder, { Length: > 0 } resolvedRelativePath) &&
                        _videoLocalPlaceRepository.GetByRelativePathAndManagedFolderID(resolvedRelativePath, resolvedFolder.ID) is { } resolvedLocation &&
                        resolvedLocation.VideoLocal is { } resolvedVideo
                    )
                    {
                        _logger.LogTrace("Found video for symbolic link: {ResolvedPath} (Hash={Hash}, Size={Size})", resolvedPath, resolvedVideo.Hash, resolvedVideo.FileSize);
                        video = resolvedVideo;
                    }
                }

                // Check again in case we resolved a symlink above.
                if (video is { VideoLocalID: 0 })
                {
                    if (!_videoHashingService.TryGetFileSize(originalPath, resolvedPath, out var fileSize, out var e))
                    {
                        _logger.LogWarning(e, "Could not access file to read file size or file size is 0: {ResolvedPath}", originalPath);
                        return false;
                    }

                    var fileName = Path.GetFileName(resolvedPath);
                    if (string.Equals(resolvedPath, originalPath, StringComparison.Ordinal) && TryGetVideoFromHardLink(Path.Join(managedFolder.Path, relativePath), fileSize, out var linkedVideo))
                    {
                        _logger.LogTrace("Found video for hard link: {Path} (Hash={Hash}, Size={Size})", originalPath, linkedVideo.Hash, fileSize);
                        video = linkedVideo;
                    }
                    else if (TryGetVideoFromFileNameHashTable(fileName, fileSize, out var otherVideo))
                    {
                        _logger.LogTrace("Found video for file name and size through FileNameHash table: {ResolvedPath} (Hash={Hash}, Size={Size})", resolvedPath, otherVideo.Hash, fileSize);
                        video = otherVideo;
                    }
                }
            }

            _logger.LogTrace("No existing video file record, creating a new record");
            videoLocation = new VideoLocal_Place
            {
                RelativePath = relativePath,
                ManagedFolderID = managedFolder.ID,
            };
            if (video.VideoLocalID != 0) videoLocation.VideoID = video.VideoLocalID;
        }

        return true;
    }

    /// <summary>
    ///   Finds the hashed video a new file is another name of: for a symbolic
    ///   link, the video at the location it leads to, or the one that location
    ///   is a hard link of; otherwise the one it is a hard link of.
    /// </summary>
    /// <param name="path">The new file's absolute path.</param>
    /// <param name="resolvedPath">Where it leads, the same path when it is not a link.</param>
    /// <param name="fileSize">Its size.</param>
    /// <param name="video">The video, when found.</param>
    /// <returns><c>true</c> when found.</returns>
    internal bool TryGetVideoForSameFile(string path, string resolvedPath, long fileSize, [NotNullWhen(true)] out VideoLocal? video)
    {
        if (!string.Equals(path, resolvedPath, StringComparison.Ordinal)
            && _managedFolderRepository.GetFromAbsolutePath(resolvedPath) is ({ } folder, { Length: > 0 } relativePath)
            && _videoLocalPlaceRepository.GetByRelativePathAndManagedFolderID(relativePath, folder.ID)?.VideoLocal is { Hash.Length: > 0 } target)
        {
            video = target;
            return true;
        }

        return TryGetVideoFromHardLink(resolvedPath, fileSize, out video);
    }

    /// <summary>
    ///   Finds the hashed video a new file is a hard link of, among the videos
    ///   of the same size.
    /// </summary>
    /// <param name="path">The new file's absolute path.</param>
    /// <param name="fileSize">Its size.</param>
    /// <param name="video">The video, when found.</param>
    /// <returns><c>true</c> when found.</returns>
    internal bool TryGetVideoFromHardLink(string path, long fileSize, [NotNullWhen(true)] out VideoLocal? video)
    {
        var locations = _videoLocalRepository.GetByFileSize(fileSize)
            .Where(candidate => !string.IsNullOrEmpty(candidate.Hash))
            .SelectMany(candidate => candidate.Places
                .Select(place => place.Path)
                .Where(placePath => placePath is { Length: > 0 })
                .Select(placePath => (candidate, placePath!))
            );
        video = FindHardLinkedVideo(_fileSystem, path, locations);
        return video is not null;
    }

    /// <summary>
    ///   Finds the video whose location is the same file on disk as the given
    ///   path right now: same volume, same ID and same last write time.
    /// </summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="path">The new file's absolute path.</param>
    /// <param name="locations">The videos to look at, with each of their location's absolute path.</param>
    /// <returns>The first video found, or <c>null</c>.</returns>
    internal static VideoLocal? FindHardLinkedVideo(IFileSystem fileSystem, string path, IEnumerable<(VideoLocal Video, string Path)> locations)
    {
        FileStat? info = null;
        foreach (var (video, locationPath) in locations)
        {
            if (string.Equals(locationPath, path, StringComparison.Ordinal))
                continue;

            // Read the new file only once there is something to compare it with, and stop when it has no other name.
            if (info is null)
            {
                if (TryRead(path) is not { LinkCount: > 1 } newInfo)
                    return null;

                info = newInfo;
            }

            if (TryRead(locationPath) is { } other && other.Identity == info.Identity && other.LastWriteTime == info.LastWriteTime)
                return video;
        }

        return null;

        FileStat? TryRead(string filePath)
        {
            try
            {
                return fileSystem.GetFileStat(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private bool TryGetVideoFromFileNameHashTable(string filename, long fileSize, [NotNullWhen(true)] out VideoLocal? video)
    {
        // If we have more than one record it probably means there is some sort
        // of corruption. Let's delete all local records.
        var hashes = _fileNameHashRepository.GetByFileNameAndSize(filename, fileSize);
        if (hashes.Count > 1)
        {
            _fileNameHashRepository.Delete(hashes);
            hashes = _fileNameHashRepository.GetByFileNameAndSize(filename, fileSize);
        }

        if (hashes is not { Count: 1 })
        {
            video = null;
            return false;
        }

        video = _videoLocalRepository.GetByEd2kAndSize(hashes[0].Hash, fileSize);
        return video is not null;
    }

    public async Task DeleteVideoFile(IVideoFile videoFile, bool removeFile = true, bool removeFolders = true)
    {
        if (videoFile is not VideoLocal_Place place)
            return;

        if (removeFile)
            await RemoveRecordAndDeletePhysicalFile(place, removeFolders);
        else
            await RemoveRecord(place);
    }

    public async Task DeleteVideoFiles(IEnumerable<IVideoFile> videoFiles, bool removeFiles = true, bool removeFolders = true)
    {
        foreach (var videoFile in videoFiles)
        {
            await DeleteVideoFile(videoFile, removeFiles, removeFolders);
        }
    }

    #region Video File | Delete

    public async Task RemoveRecordAndDeletePhysicalFile(VideoLocal_Place place, bool deleteFolder = true, bool skipEvents = false)
    {
        _logger.LogInformation("Deleting video local place record and file: {Place}", place.Path ?? place.ID.ToString());

        var filePath = place.Path!;
        if (!_fileSystem.FileExists(filePath))
        {
            _logger.LogInformation("Unable to find file. Removing Record: {Place}", filePath ?? place.RelativePath);
            await RemoveRecord(place, skipEvents);
            return;
        }

        try
        {
            _fileSystem.DeleteFile(filePath);
            DeleteExternalSubtitles(filePath);
        }
        catch (FileNotFoundException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to delete file \'{Place}\': {Ex}", filePath, ex);
            throw;
        }

        if (deleteFolder)
            RecursiveDeleteEmptyDirectories(Path.GetDirectoryName(filePath), place.ManagedFolder!.Path);

        await RemoveRecord(place, skipEvents);
    }

    public async Task RemoveAndDeleteFileWithOpenTransaction(ISession session, VideoLocal_Place place, HashSet<AnimeSeries> seriesToUpdate, bool deleteFolders = true, bool skipEvents = false)
    {
        try
        {
            _logger.LogInformation("Deleting video local place record and file: {Place}", place.Path ?? place.ID.ToString());

            var filePath = place.Path!;
            if (!_fileSystem.FileExists(filePath))
            {
                _logger.LogInformation("Unable to find file. Removing Record: {FullServerPath}", filePath);
                await RemoveRecordWithOpenTransaction(session, place, seriesToUpdate, skipEvents);
                return;
            }

            try
            {
                _fileSystem.DeleteFile(filePath);
                DeleteExternalSubtitles(filePath);
            }
            catch (FileNotFoundException)
            {
                // ignore
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unable to delete file \'{Place}\': {Ex}", filePath, ex);
                return;
            }

            if (deleteFolders)
                RecursiveDeleteEmptyDirectories(Path.GetDirectoryName(filePath), place.ManagedFolder!.Path);

            await RemoveRecordWithOpenTransaction(session, place, seriesToUpdate, skipEvents);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not delete file and remove record for \"{Place}\": {Ex}", place.Path ?? place.ID.ToString(), ex);
        }
    }

    private void DeleteExternalSubtitles(string? originalFileName)
    {
        try
        {
            var textStreams = SubtitleHelper.GetSubtitleStreams(_fileSystem, originalFileName);
            // move any subtitle files
            foreach (var subtitleFile in textStreams)
            {
                if (string.IsNullOrEmpty(subtitleFile.Filename)) continue;

                var srcParent = Path.GetDirectoryName(originalFileName);
                if (string.IsNullOrEmpty(srcParent)) continue;

                var subPath = Path.Combine(srcParent, subtitleFile.Filename);
                if (!_fileSystem.FileExists(subPath)) continue;

                try
                {
                    _fileSystem.DeleteFile(subPath);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Unable to delete file: \"{SubtitleFile}\"", subtitleFile.Filename);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "There was an error deleting external subtitles: {Ex}", ex);
        }
    }

    /// <summary>
    ///   Removes a video record that no location points at anymore, such as
    ///   the one a location left when a rehash put it on another record, as
    ///   removing its last location would. A record that still has a location
    ///   is kept.
    /// </summary>
    /// <param name="video">The video record.</param>
    /// <param name="skipEvents">Skip removing it from the AniDB MyList.</param>
    /// <returns><c>true</c> if the record was removed.</returns>
    internal async Task<bool> RemoveVideoWithoutLocations(VideoLocal video, bool skipEvents = false)
    {
        if (video.VideoLocalID is 0 || video.Places.Count is not 0)
            return false;

        _logger.LogInformation("Removing VideoLocal record {VideoID} ({Hash}), which no location points at anymore.", video.VideoLocalID, video.Hash);
        if (!skipEvents)
            await ScheduleRemovalFromMylist(video);

        var seriesToUpdate = video.AnimeEpisodes
            .DistinctBy(a => a.AnimeSeriesID)
            .Select(a => a.AnimeSeries)
            .WhereNotNull()
            .ToList();
        using (var session = _databaseFactory.SessionFactory.OpenSession())
        {
            using var transaction = session.BeginTransaction();
            _videoLocalRepository.DeleteWithOpenTransaction(session, video);
            transaction.Commit();
        }

        await Task.WhenAll(seriesToUpdate.Select(a => _scheduler.StartJob<RefreshAnimeStatsJob>(b => b.AnimeID = a.AniDB_ID, ct: CancellationToken.None)));
        return true;
    }

    public Task RemoveRecord(VideoLocal_Place place, bool skipEvents = false)
        => RemoveRecord(place, skipEvents, keepVideo: false);

    /// <summary>
    ///   Removes a location's record, and its video's with it when it was the
    ///   video's last location, unless <paramref name="keepVideo"/> is set.
    /// </summary>
    /// <param name="place">The location.</param>
    /// <param name="skipEvents">Whether to leave the video's MyList entry alone.</param>
    /// <param name="keepVideo">
    ///   Keeps the video even when this was its last stored location, because a
    ///   new one of it, not saved yet, is about to take its place.
    /// </param>
    internal async Task RemoveRecord(VideoLocal_Place place, bool skipEvents, bool keepVideo)
    {
        _logger.LogInformation("Removing VideoLocal_Place record for: {Place}", place.Path ?? place.ID.ToString());
        var seriesToUpdate = new List<AnimeSeries>();
        var v = place.VideoLocal;

        // Decide based on whether any *other* persisted place remains, not on the raw place count.
        // A transient duplicate location (ID 0) handed in by de-duplication is not a member of
        // `v.Places`, so the old `v.Places.Count <= 1` guard mistook the surviving real place for the
        // "last" one and deleted the entire VideoLocal — orphaning the kept copy and emptying the series.
        var isLastPlace = !keepVideo && v is not null && !v.Places.Any(p => p.ID != place.ID);
        using (var session = _databaseFactory.SessionFactory.OpenSession())
        {
            if (v is not null && isLastPlace)
            {
                if (!skipEvents)
                    await ScheduleRemovalFromMylist(v);

                try
                {
                    ShokoEventHandler.Instance.OnFileDeleted(place.ManagedFolder, place, v);
                }
                catch
                {
                    // ignore
                }

                {
                    using var transaction = session.BeginTransaction();
                    _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);

                    seriesToUpdate.AddRange(
                        v
                            .AnimeEpisodes
                            .DistinctBy(a => a.AnimeSeriesID)
                            .Select(a => a.AnimeSeries)
                            .WhereNotNull()
                    );
                    _videoLocalRepository.DeleteWithOpenTransaction(session, v);
                    transaction.Commit();
                }
            }
            else
            {
                if (v is not null)
                {
                    try
                    {
                        ShokoEventHandler.Instance.OnFileDeleted(place.ManagedFolder, place, v);
                    }
                    catch
                    {
                        // ignore
                    }
                }

                // Only delete a persisted place record. A transient stub (ID 0, e.g. an incoming
                // duplicate being de-duplicated) is not in the database and must not be deleted —
                // doing so previously cascaded into removing the whole VideoLocal.
                if (place.ID != 0)
                {
                    using var transaction = session.BeginTransaction();
                    _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                    transaction.Commit();
                }
            }
        }

        await Task.WhenAll(seriesToUpdate.Select(a => _scheduler.StartJob<RefreshAnimeStatsJob>(b => b.AnimeID = a.AniDB_ID, ct: CancellationToken.None)));
    }

    public async Task RemoveRecordWithOpenTransaction(ISession session, VideoLocal_Place place, ICollection<AnimeSeries> seriesToUpdate,
        bool skipEvents = false)
    {
        _logger.LogInformation("Removing VideoLocal_Place record for: {Place}", place.Path ?? place.ID.ToString());
        var v = place.VideoLocal;

        if (v?.Places?.Count <= 1)
        {
            if (!skipEvents)
                await ScheduleRemovalFromMylist(v);

            var eps = v.AnimeEpisodes?.WhereNotNull().ToList();
            eps?.DistinctBy(a => a.AnimeSeriesID).Select(a => a.AnimeSeries).WhereNotNull().ToList().ForEach(seriesToUpdate.Add);

            try
            {
                ShokoEventHandler.Instance.OnFileDeleted(place.ManagedFolder, place, v);
            }
            catch
            {
                // ignore
            }

            {
                using var transaction = session.BeginTransaction();
                _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                _videoLocalRepository.DeleteWithOpenTransaction(session, v);
                transaction.Commit();
            }
        }
        else
        {
            if (v is not null)
            {
                try
                {
                    ShokoEventHandler.Instance.OnFileDeleted(place.ManagedFolder, place, v);
                }
                catch
                {
                    // ignore
                }
            }

            {
                using var transaction = session.BeginTransaction();
                _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                transaction.Commit();
            }
        }
    }

    public Task ScheduleRemovalFromMylist(VideoLocal video)
        => _mylistService.ScheduleDisposeVideo(video);

    #endregion

    #endregion Video File

    #region Video

    /// <inheritdoc/>
    public IEnumerable<IVideo> GetAllVideos()
        => _videoLocalRepository.GetAll().AsQueryable();

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetIgnoredVideos()
        => _videoLocalRepository.GetIgnoredVideos();

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetUnrecognizedVideos(bool includeBrokenLinks = false)
        => _videoLocalRepository.GetVideosWithoutEpisode(includeBrokenLinks);

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetVideosWithMissingFiles(bool onlyFullyMissing = false)
        => _videoLocalRepository.GetAll()
            .Where(video => video.Places is var places && (places.Count is 0 || (onlyFullyMissing
                ? places.All(place => !_fileSystem.FileExists(place.Path))
                : places.Any(place => !_fileSystem.FileExists(place.Path)))))
            .ToList();

    /// <inheritdoc/>
    public IVideo? GetVideoByID(int videoID)
        => videoID <= 0 ? null : _videoLocalRepository.GetByID(videoID);

    /// <inheritdoc/>
    public IVideo? GetVideoByHash(string hash, string algorithm = "ED2K")
        => GetAllVideoByHash(hash, algorithm) is { Count: 1 } videos ? videos[0] : null;

    /// <inheritdoc/>
    public IVideo? GetVideoByHashAndSize(string hash, long fileSize, string algorithm = "ED2K")
        => GetAllVideoByHash(hash, algorithm).Where(a => a.Size == fileSize).ToList() is { Count: 1 } videos ? videos[0] : null;

    /// <inheritdoc/>
    public IReadOnlyList<IVideo> GetAllVideoByHash(string hash, string algorithm = "ED2K")
        => _videoLocalHashRepository.GetByHashTypeAndValue(algorithm, hash)
            .Select(a => _videoLocalRepository.GetByID(a.VideoLocalID))
            .WhereNotNull()
            .ToList();

    public IReadOnlyList<IVideo> GetAllVideoByHash(string hash, string algorithm, string? metadata)
        => _videoLocalHashRepository.GetByHashTypeAndValue(algorithm, hash)
            .Where(a => string.Equals(a.Metadata, metadata, StringComparison.Ordinal))
            .Select(a => _videoLocalRepository.GetByID(a.VideoLocalID))
            .WhereNotNull()
            .ToList();

    /// <inheritdoc/>
    public IVideo SetVideoVariation(IVideo video, bool isVariation)
    {
        ArgumentNullException.ThrowIfNull(video);

        var videoLocal = _videoLocalRepository.GetByID(video.LocalID)
            ?? throw new ArgumentException("The video is not stored in Shoko.", nameof(video));
        if (videoLocal.IsVariation == isVariation)
            return videoLocal;

        videoLocal.IsVariation = isVariation;
        _videoLocalRepository.Save(videoLocal, false);
        RaiseVideoUpdated(videoLocal, VideoChanges.Variation);
        return videoLocal;
    }

    /// <inheritdoc/>
    public IVideo SetVideoIgnored(IVideo video, bool isIgnored)
    {
        ArgumentNullException.ThrowIfNull(video);

        var videoLocal = _videoLocalRepository.GetByID(video.LocalID)
            ?? throw new ArgumentException("The video is not stored in Shoko.", nameof(video));
        if (videoLocal.IsIgnored == isIgnored)
            return videoLocal;

        videoLocal.IsIgnored = isIgnored;
        _videoLocalRepository.Save(videoLocal, false);
        RaiseVideoUpdated(videoLocal, VideoChanges.Ignored);
        return videoLocal;
    }

    private void RaiseVideoUpdated(VideoLocal video, VideoChanges changes)
    {
        try
        {
            VideoUpdated?.Invoke(this, new() { Video = video, Changes = changes, Actor = ActorContext.CurrentActor });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Got an error in a VideoUpdated event.");
        }
    }

    public async Task DeleteVideo(IVideo video, bool removeFiles = true, bool removeFolders = true)
    {
        foreach (var videoFile in video.Files)
        {
            await DeleteVideoFile(videoFile, removeFiles, removeFolders);
        }
    }

    public async Task DeleteVideos(IEnumerable<IVideo> videos, bool removeFiles = true, bool removeFolders = true)
    {
        foreach (var video in videos)
        {
            foreach (var videoFile in video.Files)
            {
                await DeleteVideoFile(videoFile, removeFiles, removeFolders);
            }
        }

    }

    public async Task RemoveMissingVideoFiles(bool removeFromMylist = true, IProgress<decimal>? progress = null, CancellationToken token = default)
    {
        _logger.LogInformation("Remove Missing Files: Start");
        var stages = new StagedProgress(progress, 4, 1, 4, 1);
        stages.Report(0);
        var seriesToUpdate = new HashSet<AnimeSeries>();
        try
        {
            using var session = _databaseFactory.SessionFactory.OpenSession();

            // remove missing files in valid managed folders
            var filesAll = _videoLocalPlaceRepository.GetAll()
                .Where(a => a.ManagedFolder is not null)
                .GroupBy(a => a.ManagedFolder!)
                .SelectMany(a => a)
                .ToList();
            var placeItems = new ItemProgress(stages, filesAll.Count);
            var presence = new ManagedFolderPresence(_fileSystem);
            var unavailableFolders = new HashSet<int>();
            foreach (var vl in filesAll)
            {
                token.ThrowIfCancellationRequested();
                placeItems.Increment();
                if (_fileSystem.FileExists(vl.Path)) continue;

                // A missing file in a folder whose storage is gone is not removed.
                if (!presence.IsPresent(vl.ManagedFolder!))
                {
                    if (unavailableFolders.Add(vl.ManagedFolderID))
                        _logger.LogWarning("Managed folder is unavailable, keeping the records of its missing files; {Path} (ManagedFolder={ManagedFolderID})", vl.ManagedFolder!.Path, vl.ManagedFolderID);
                    continue;
                }

                // delete video local record
                _logger.LogInformation("Removing Missing File: {ID}", vl.VideoID);
                // skipEvents covers the secondary events — outward side effects, the
                // MyList removal among them — rather than first-party ones like the
                // file-deleted event, which fire either way. So it inverts this flag
                await RemoveRecordWithOpenTransaction(session, vl, seriesToUpdate, skipEvents: !removeFromMylist);
            }

            stages.NextStage();
            token.ThrowIfCancellationRequested();
            var videoLocalsAll = _videoLocalRepository.GetAll().ToList();
            // remove empty video locals
            {
                using var transaction = session.BeginTransaction();
                _videoLocalRepository.DeleteWithOpenTransaction(session, videoLocalsAll.Where(a => a.IsEmpty()).ToList());
                transaction.Commit();
            }

            // Remove duplicate video locals
            var locals = videoLocalsAll
                .Where(a => !string.IsNullOrWhiteSpace(a.Hash))
                .GroupBy(a => a.Hash)
                .ToDictionary(g => g.Key, g => g.ToList());
            var toRemove = new List<VideoLocal>();
            var comparer = new VideoLocalComparer();

            foreach (var hash in locals.Keys)
            {
                var values = locals[hash].ToList();
                values.Sort(comparer);
                var to = values.First();
                values.Remove(to);
                foreach (var places in values.Select(from => from.Places).Where(places => places != null && places.Count != 0))
                {
                    using var transaction = session.BeginTransaction();
                    foreach (var place in places)
                    {
                        place.VideoID = to.VideoLocalID;
                        _videoLocalPlaceRepository.SaveWithOpenTransaction(session, place);
                    }

                    transaction.Commit();
                }

                toRemove.AddRange(values);
            }

            {
                using var transaction = session.BeginTransaction();
                foreach (var remove in toRemove)
                {
                    _videoLocalRepository.DeleteWithOpenTransaction(session, remove);
                }

                transaction.Commit();
            }

            // Remove files in invalid managed folders
            stages.NextStage();
            var videoItems = new ItemProgress(stages, videoLocalsAll.Count);
            foreach (var v in videoLocalsAll)
            {
                token.ThrowIfCancellationRequested();
                videoItems.Increment();
                var places = v.Places;
                if (places.Count > 0)
                {
                    using var transaction = session.BeginTransaction();
                    foreach (var place in places.Where(place => string.IsNullOrWhiteSpace(place?.Path)))
                    {
#pragma warning disable CS0618
                        _logger.LogInformation("Remove Records With Orphaned Managed Folder: {Filename}", v.FileName);
#pragma warning restore CS0618
                        seriesToUpdate.UnionWith(v.AnimeEpisodes.Select(a => a.AnimeSeries).WhereNotNull().DistinctBy(a => a.AnimeSeriesID));
                        _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                    }

                    transaction.Commit();
                }

                // Remove duplicate places
                places = v.Places;
                if (places.Count == 1) continue;

                if (places.Count > 0)
                {
                    places = places.DistinctBy(a => a.Path).ToList();
                    places = v.Places.Except(places).ToList() ?? [];
                    foreach (var place in places)
                    {
                        {
                            using var transaction = session.BeginTransaction();
                            _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                            transaction.Commit();
                        }

                        try
                        {
                            ShokoEventHandler.Instance.OnFileDeleted(place.ManagedFolder, place, v);
                        }
                        catch
                        {
                            // ignore
                        }
                    }
                }

                if (v.Places.Count > 0) continue;

                // delete video local record
#pragma warning disable CS0618
                _logger.LogInformation("RemoveOrphanedVideoLocal : {Filename}", v.FileName);
#pragma warning restore CS0618
                seriesToUpdate.UnionWith(v.AnimeEpisodes.Select(a => a.AnimeSeries).WhereNotNull().DistinctBy(a => a.AnimeSeriesID));

                if (removeFromMylist)
                    await ScheduleRemovalFromMylist(v);

                {
                    using var transaction = session.BeginTransaction();
                    _videoLocalRepository.DeleteWithOpenTransaction(session, v);
                    transaction.Commit();
                }
            }

            // Link rows whose anime or episode is not stored yet are left alone: the
            // file is in import limbo until the metadata comes, and its release
            // still names them, so removing them would leave it linked to nothing.

            // clean up orphaned video local places
            stages.NextStage();
            token.ThrowIfCancellationRequested();
            var placesToRemove = _videoLocalPlaceRepository.GetAll().Where(a => a.VideoLocal == null).ToList();
            {
                using var transaction = session.BeginTransaction();
                foreach (var place in placesToRemove)
                {
                    // We don't need to update anything since they don't exist
                    _videoLocalPlaceRepository.DeleteWithOpenTransaction(session, place);
                }

                transaction.Commit();
            }

            // NOTE: use 'purge unused releases' if you want to remove the cross-references too.
        }
        finally
        {
            // update everything we modified
            await Task.WhenAll(seriesToUpdate.Select(a => _scheduler.StartJob<RefreshAnimeStatsJob>(b => b.AnimeID = a.AniDB_ID, ct: CancellationToken.None)));
        }

        stages.Complete();
        _logger.LogInformation("Remove Missing Files: Finished");
    }

    #endregion Video

    #region Managed Folder

    /// <inheritdoc/>
    public IEnumerable<IManagedFolder> GetAllManagedFolders()
        => _managedFolderRepository.GetAll();

    /// <inheritdoc/>
    public IManagedFolder? GetManagedFolderByID(int folderID)
        => folderID <= 0 ? null : _managedFolderRepository.GetByID(folderID);

    public IManagedFolder? GetManagedFolderByPath(string path)
         => string.IsNullOrWhiteSpace(path) ? null : _managedFolderRepository.GetByImportLocation(path);

    public IManagedFolder AddManagedFolder(ManagedFolderData folderData)
        => _managedFolderRepository.SaveFolder(new ShokoManagedFolder()
        {
            Name = folderData.Name,
            Path = folderData.Path,
            DropFolderType = folderData.DropFolderType,
            IsWatched = folderData.WatchForNewFiles,
            IsNetworkShare = folderData.IsNetworkShare,
        });

    public IManagedFolder UpdateManagedFolder(IManagedFolder folder, ManagedFolderUpdateData folderUpdate)
    {
        // The save compares the changes against the cached folder, so they go on a copy.
        var current = _managedFolderRepository.GetByID(folder.ID)
            ?? throw new ArgumentException("The managed folder is not stored in Shoko.", nameof(folder));
        var managedFolder = new ShokoManagedFolder
        {
            ID = current.ID,
            Name = folderUpdate.Name is { Length: > 0 } ? folderUpdate.Name : current.Name,
            Path = folderUpdate.Path is { Length: > 0 } ? folderUpdate.Path : current.Path,
            DropFolderType = folderUpdate.DropFolderType ?? current.DropFolderType,
            IsWatched = folderUpdate.WatchForNewFiles ?? current.IsWatched,
            IsNetworkShare = folderUpdate.HasIsNetworkShare ? folderUpdate.IsNetworkShare : current.IsNetworkShare,
        };
        var previousPath = current.Path;
        var saved = _managedFolderRepository.SaveFolder(managedFolder);
        if (!string.Equals(previousPath, saved.Path, StringComparison.Ordinal))
            RemoveQueuedHashJobsForFolder(previousPath);

        return saved;
    }

    public async Task RemoveManagedFolder(IManagedFolder folder, bool keepRecords = false, bool skipEvents = false)
    {
        if (keepRecords)
        {
            _managedFolderRepository.Delete(folder.ID);
            await _videoHashingService.RemoveQueuedHashJobsForFolder(folder.Path);
            return;
        }

        var videos = _videoLocalPlaceRepository.GetByManagedFolderID(folder.ID);
        _logger.LogInformation("Deleting {VidsCount} video local records", videos.Count);

        var affectedSeries = new HashSet<AnimeSeries>();
        using var session = _databaseFactory.SessionFactory.OpenSession();
        foreach (var vid in videos)
            await RemoveRecordWithOpenTransaction(session, vid, affectedSeries, skipEvents);

        _managedFolderRepository.Delete(folder.ID);
        await _videoHashingService.RemoveQueuedHashJobsForFolder(folder.Path);
        await Task.WhenAll(affectedSeries.Select(a => _scheduler.StartJob<RefreshAnimeStatsJob>(b => b.AnimeID = a.AniDB_ID, ct: CancellationToken.None)));
    }

    /// <summary>
    ///   Removes the waiting hash jobs for files in a folder's old path in the
    ///   background, as the update itself does not wait on the queue.
    /// </summary>
    /// <param name="folderPath">The folder's old path.</param>
    private void RemoveQueuedHashJobsForFolder(string folderPath)
        => Task.Run(async () =>
        {
            try
            {
                await _videoHashingService.RemoveQueuedHashJobsForFolder(folderPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to remove the queued hash jobs for the old path of a managed folder: {Path}", folderPath);
            }
        });

    public async Task ScanManagedFolder(IManagedFolder folder, ManagedFolderScanOptions? options = null)
        => await ScanManagedFolder((ShokoManagedFolder)folder, options ?? ManagedFolderScanOptions.Default, null, CancellationToken.None);

    /// <summary>
    /// Scans a managed folder, as <see cref="ScanManagedFolder(IManagedFolder, ManagedFolderScanOptions?)"/>
    /// does, reporting progress and stopping when cancelled.
    /// </summary>
    /// <param name="folder">The managed folder to scan.</param>
    /// <param name="options">How to scan it.</param>
    /// <param name="progress">Told how far the scan is, as a percentage from 0 to 100.</param>
    /// <param name="token">Stops the scan; files already looked at stay looked at.</param>
    /// <returns>A task that completes once the scan is done.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
    internal Task ScanManagedFolder(IManagedFolder folder, ManagedFolderScanOptions options, IProgress<decimal>? progress, CancellationToken token)
        => ScanManagedFolder((ShokoManagedFolder)folder, options, progress, token);

    private async Task ScanManagedFolder(ShokoManagedFolder folder, ManagedFolderScanOptions options, IProgress<decimal>? progress, CancellationToken token)
    {
        progress?.Report(0);
        var relativePath = options.RelativePath;
        var onlyNewFiles = options.OnlyNewFiles ?? false;
        var skipEvents = options.SkipEvents;
        var forceScan = options.ForceScan;
        var cleanUpStructure = options.CleanUpStructure ?? _settingsProvider.GetSettings().Import.CleanUpStructure;
        var checkFileSize = options.CheckFileSize ?? _settingsProvider.GetSettings().Import.CheckFileSize;

        var startedAt = DateTime.Now;
        var (files, symbolicLinks) = GetFilesInImportFolder(folder);
        var presence = new ManagedFolderPresence(_fileSystem);
        if (files.Length == 0 || !presence.IsPresent(folder))
        {
            _logger.LogInformation("Managed folder is temporarily or permanently unavailable. Aborting scan; {Path} (ManagedFolder={ManagedFolderID})", folder.Path, folder.ID);
            return;
        }

        if (!string.IsNullOrEmpty(relativePath))
        {
            relativePath = PlatformUtility.NormalizePath(relativePath, stripLeadingSlash: true);
            files = files
                .Where(filePath =>
                {
                    var relativeFilePath = PlatformUtility.NormalizePath(filePath[folder.Path.Length..], stripLeadingSlash: true);
                    return relativeFilePath.StartsWith(relativePath, PlatformUtility.StringComparison);
                })
                .ToArray();
        }

        var filesAt = DateTime.Now - startedAt;
        _logger.LogInformation("Managed folder scan started; {Path} (ManagedFolder={ManagedFolderID}, RelativePath={RelativePath}, Files={FilesCount}, FilesScanTime={FilesAt})", folder.Path, folder.ID, relativePath, files.Length, filesAt);
        var existingFiles = new ConcurrentDictionary<string, long>();
        HashSet<long>? newFileSizes = null;
        foreach (var location in folder.Places)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (location.Path is not { Length: > 0 } path)
                {
                    _logger.LogInformation("Removing invalid full path for VideoLocal_Place; {Path} (Video={VideoID}, Place={PlaceID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, location.ManagedFolderID);
                    await RemoveRecord(location, skipEvents: skipEvents);
                    continue;
                }

                // A scan for new files only adds; missing files are left to a full scan or "Remove Missing Files".
                if (!onlyNewFiles && !location.IsAvailable)
                {
                    if (!presence.IsPresent(folder))
                    {
                        _logger.LogWarning("Managed folder became unavailable during the scan. Aborting scan; {Path} (ManagedFolder={ManagedFolderID})", folder.Path, folder.ID);
                        return;
                    }

                    // A file that was its video's last location may have been moved or renamed to one the scan is about to
                    // look at: while a new file of the same size is there, the location is left for that file to take over
                    // when it is detected or hashed, or for the next full scan when it turns out to be another video.
                    if (location.VideoLocal is { } missingVideo && !missingVideo.Places.Any(other => other.ID != location.ID)
                        && (newFileSizes ??= GetSizesOfNewFiles(folder, files)).Contains(missingVideo.FileSize))
                    {
                        _logger.LogInformation("Keeping missing path for VideoLocal_Place, as a new file of the same size may be it; {Path} (Video={VideoID}, Place={PlaceID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, location.ManagedFolderID);
                        continue;
                    }

                    _logger.LogInformation("Removing missing path for VideoLocal_Place; {Path} (Video={VideoID}, Place={PlaceID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, location.ManagedFolderID);
                    await RemoveRecord(location, skipEvents: skipEvents);
                    continue;
                }

                if (location.VideoLocal is not { } video)
                {
                    _logger.LogInformation("Removing orphaned VideoLocal_Place; {Path} (Video={VideoID}, Place={PlaceID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, location.ManagedFolderID);
                    await RemoveRecord(location, skipEvents: true);
                    continue;
                }

                existingFiles.TryAdd(path, video.FileSize);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred while processing VideoLocal_Place; {Path} (Video={VideoID}, Place={PlaceID}, ManagedFolder={ManagedFolderID})", location.RelativePath, location.VideoID, location.ID, location.ManagedFolderID);
            }
        }

        var filesFound = 0;
        var videosFound = 0;
        var ignoredFiles = _videoLocalRepository.GetIgnoredVideos()
            .SelectMany(a => a.Places)
            .Select(a => a.Path!)
            .Where(a => !string.IsNullOrEmpty(a))
            .ToList();
        var settings = _settingsProvider.GetSettings();
        if (checkFileSize && !onlyNewFiles)
        {
            files = files
                .Except(ignoredFiles, StringComparer.InvariantCultureIgnoreCase)
                .Where(filePath => !existingFiles.ContainsKey(filePath) || existingFiles[filePath] != _fileSystem.GetFileSize(filePath))
                .ToArray();
        }
        else
        {
            files = files
                .Where(filePath => !onlyNewFiles || !existingFiles.ContainsKey(filePath))
                .Except(ignoredFiles, StringComparer.InvariantCultureIgnoreCase)
                .ToArray();
        }
        var total = files.Length;
        var processed = 0;
        var parallelism = Math.Min(settings.Queue.MaxTotalWorkers > 0 ? settings.Queue.MaxTotalWorkers : Environment.ProcessorCount, Environment.ProcessorCount);
        var actionBlock = new ActionBlock<int>(
            async index =>
            {
                try
                {
                    var fileName = files[index];
                    var relativePath = PlatformUtility.NormalizePath(fileName[folder.Path.Length..], stripLeadingSlash: true);
                    if (++filesFound % 100 == 0 || filesFound == 1 || filesFound == total)
                        _logger.LogTrace("Processing File {Count}/{Total} in folder {FolderName} --- {Name}", filesFound, total, folder.Name, fileName);

                    if (!IsAllowedVideoExtension(fileName))
                        return;

                    videosFound++;

                    await NotifyVideoFileChangeDetected(folder, relativePath, updateMylist: !skipEvents, forceScan: forceScan, repairGroups: false);
                }
                finally
                {
                    progress?.Report(100m * Interlocked.Increment(ref processed) / total);
                }
            },
            new ExecutionDataflowBlockOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = token,
            }
        );

        _logger.LogDebug("Processing {Count} files in folder {FolderName} with {Parallelism} threads. (Folder={FolderID})", total, folder.Name, parallelism, folder.ID);
        for (var index = 0; index < total; index++)
            await actionBlock.SendAsync(index, token);

        actionBlock.Complete();

        await actionBlock.Completion;

        _logger.LogDebug("Found {FileCount} files and {VideoCount} videos in folder {FolderName} in {TimeSpan}. (Folder={FolderID}, FilesScanTime={FilesAt})", filesFound, videosFound, folder.Name, DateTime.Now - startedAt, folder.ID, filesAt);

        if (options.RepairGroups && !onlyNewFiles)
            RepairVideoFileGroups(folder, relativePath, symbolicLinks, token);

        if (cleanUpStructure)
        {
            var timeStarted = DateTime.Now;
            _logger.LogInformation("Cleaning up managed folder; {Path} (ManagedFolder={ManagedFolderID})", folder.Path, folder.ID);
            CleanupManagedFolder(folder);
            _logger.LogInformation("Cleaned up managed folder in {TimeSpan}; {Path} (ManagedFolder={ManagedFolderID})", DateTime.Now - timeStarted, folder.Path, folder.ID);
        }

        progress?.Report(100);
    }

    /// <summary>
    ///   Reads the sizes of the video files found in a scan that are not a
    ///   stored location of the managed folder.
    /// </summary>
    private HashSet<long> GetSizesOfNewFiles(ShokoManagedFolder folder, string[] files)
    {
        var storedPaths = folder.Places
            .Select(location => location.Path)
            .WhereNotNull()
            .ToHashSet(PlatformUtility.StringComparer);
        return files
            .Where(path => !storedPaths.Contains(path) && IsAllowedVideoExtension(path))
            .Select(GetFileSizeOnDisk)
            .Where(size => size > 0)
            .ToHashSet();
    }

    /// <summary>
    ///   Lists the files of a managed folder the ignore rules let through,
    ///   with the paths of those that are symbolic links, which the listing
    ///   tells for free.
    /// </summary>
    private (string[] Files, HashSet<string> SymbolicLinks) GetFilesInImportFolder(ShokoManagedFolder folder)
    {
        if (!_fileSystem.DirectoryExists(folder.Path))
            return ([], []);

        bool IsMatch(FileSystemEntry entry)
            => !_ignoreRules.Any(rule => rule.ShouldIgnore(folder, entry));

        var entries = _fileSystem.GetFileEntries(folder.Path, new() { Recursive = true, Filter = IsMatch, FollowDirectoryLinks = true });
        return (
            entries.Select(entry => entry.Path).ToArray(),
            entries.Where(entry => entry.IsSymbolicLink).Select(entry => entry.Path).ToHashSet(PlatformUtility.StringComparer)
        );
    }

    /// <summary>
    ///   Brings the stored groups of the scanned locations up to date: reads
    ///   on disk every video with a location that is a symbolic link, or was
    ///   stored as one, and every video with more than one location. A video
    ///   with one plain location needs nothing read.
    /// </summary>
    private void RepairVideoFileGroups(ShokoManagedFolder folder, string? relativePath, HashSet<string> symbolicLinks, CancellationToken token)
    {
        var startedAt = DateTime.Now;
        var scanned = folder.Places
            .Where(location => string.IsNullOrEmpty(relativePath) || PlatformUtility.NormalizePath(location.RelativePath, stripLeadingSlash: true).StartsWith(relativePath, PlatformUtility.StringComparison))
            .ToList();
        var videos = scanned
            .Where(location => location.IsSymbolicLink || location.Path is { Length: > 0 } path && symbolicLinks.Contains(path) || _placeRepository.GetByVideoLocal(location.VideoID).Count > 1)
            .Select(location => location.VideoID)
            .Distinct()
            .Select(_videoLocalRepository.GetByID)
            .WhereNotNull()
            .ToList();
        var changed = 0;
        foreach (var video in videos)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (RepairVideoFileGroups(video))
                    changed++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not update the file groups of a video; {VideoID} (ManagedFolder={ManagedFolderID})", video.VideoLocalID, folder.ID);
            }
        }

        _logger.LogDebug("Checked the file groups of {Count} videos in {TimeSpan}, {Changed} changed. (Folder={FolderID})", videos.Count, DateTime.Now - startedAt, changed, folder.ID);
    }

    public async Task ScheduleScanForManagedFolder(IManagedFolder folder, ManagedFolderScanOptions? options = null, bool prioritize = true)
    {
        options ??= ManagedFolderScanOptions.Default;
        var settings = _settingsProvider.GetSettings();
        await _scheduler.StartJob<ScanFolderJob>(j =>
            (j.ManagedFolderID, j.RelativePath, j.OnlyNewFiles, j.SkipEvents, j.CleanUpStructure, j.CheckFileSize, j.ForceScan, j.RepairGroups) =
            (folder.ID, options.RelativePath ?? string.Empty, options.OnlyNewFiles ?? false, options.SkipEvents, options.CleanUpStructure ?? settings.Import.CleanUpStructure,
                options.CheckFileSize ?? settings.Import.CheckFileSize, options.ForceScan, options.RepairGroups),
            prioritize
        );
    }

    /// <inheritdoc />
    public async Task ScheduleScanForManagedFolders(
        bool onlyDropSources = false,
        ManagedFolderScanOptions? options = null,
        bool prioritize = true,
        IProgress<decimal>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        options ??= ManagedFolderScanOptions.Default;
        var managedFolders = _managedFolderRepository.GetAll();
        var sources = managedFolders.Where(a => a.DropFolderType.HasFlag(DropFolderType.Source)).ToList();
        var rest = onlyDropSources ? [] : managedFolders.Except(sources).ToList();
        var items = new ItemProgress(progress, sources.Count + rest.Count);
        items.Report(0);
        foreach (var folder in sources.Concat(rest))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Left unsaid, the drop sources are scanned whole and the rest for new files only.
            await ScheduleScanForManagedFolder(
                folder,
                options with { RelativePath = null, OnlyNewFiles = options.OnlyNewFiles ?? !sources.Contains(folder) },
                prioritize
            );
            items.Increment();
        }
    }

    #endregion Managed Folder

    #region Cleanup

    public void CleanupManagedFolder(IManagedFolder managedFolder)
    {
        // Links are left alone: an empty folder a link points to is not the managed folder's to remove.
        var directories = _fileSystem.GetDirectoryPaths(managedFolder.Path, new() { Recursive = true, IncludeDirectoryLinks = false });
        RecursiveDeleteEmptyDirectories(directories, managedFolder.Path);
    }

    public void RecursiveDeleteEmptyDirectories(string? toBeChecked, string? directoryToClean)
        => RecursiveDeleteEmptyDirectories([toBeChecked], directoryToClean);

    public void RecursiveDeleteEmptyDirectories(IEnumerable<string?> toBeChecked, string? directoryToClean)
    {
        if (string.IsNullOrEmpty(directoryToClean))
            return;
        try
        {
            // Path.TrimEndingDirectorySeparator, unlike TrimEnd, leaves a drive/volume root's
            // separator intact (e.g. "C:\" stays "C:\" instead of becoming "C:"). Path.GetDirectoryName
            // always returns a root with its trailing separator, so stripping it here would make the
            // `path == directoryToClean` break check below never match for a root-level managed folder,
            // letting the root itself leak into the deletion candidate list.
            directoryToClean = Path.TrimEndingDirectorySeparator(directoryToClean);
            var directoriesToClean = toBeChecked
                .SelectMany(path =>
                {
                    int? isExcludedAt = null;
                    var paths = new List<(string path, int level)>();
                    while (!string.IsNullOrEmpty(path))
                    {
                        var level = path == directoryToClean ? 0 : path[(directoryToClean.Length + 1)..].Split(Path.DirectorySeparatorChar).Length;
                        if (path == directoryToClean)
                            break;
                        if (ISettingsProvider.Instance.GetSettings().Import.ExcludeExpressions.Any(reg => reg.IsMatch(path)))
                            isExcludedAt = level;
                        paths.Add((path, level));
                        path = Path.GetDirectoryName(path);
                    }
                    return isExcludedAt.HasValue
                        ? paths.Where(tuple => tuple.level < isExcludedAt.Value)
                        : paths;
                })
                .DistinctBy(tuple => tuple.path)
                .OrderByDescending(tuple => tuple.level)
                .ThenBy(tuple => tuple.path)
                .Select(tuple => tuple.path)
                .ToList();
            foreach (var directoryPath in directoriesToClean)
            {
                if (_fileSystem.DirectoryExists(directoryPath) && IsDirectoryEmpty(directoryPath))
                {
                    _logger.LogTrace("Removing EMPTY directory at {Path}", directoryPath);

                    try
                    {
                        _fileSystem.DeleteDirectory(directoryPath);
                    }
                    catch (Exception ex)
                    {
                        if (ex is DirectoryNotFoundException or FileNotFoundException) return;
                        _logger.LogWarning(ex, "Unable to DELETE directory: {Directory}", directoryPath);
                    }
                }
            }
        }
        catch (Exception e)
        {
            if (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) return;
            _logger.LogError(e, "There was an error removing the empty directories in {Dir}\n{Ex}", directoryToClean, e);
        }
    }

    private bool IsDirectoryEmpty(string path)
    {
        try
        {
            return _fileSystem.IsDirectoryEmpty(path);
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region Media Info

    public IMediaInfo? ReadMediaInfoFromPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        var mediaInfo = MediaInfoUtility.GetMediaInfo(path);
        if (mediaInfo is { GeneralStream: { Duration: 0, Format: "ogg" } })
            mediaInfo.GeneralStream.Duration = CalculateDurationOggFile(path);

        if (mediaInfo is { IsUsable: true })
        {
            var subs = SubtitleHelper.GetSubtitleStreams(_fileSystem, path);
            if (subs.Count > 0)
                mediaInfo.media!.track!.AddRange(subs);

            return mediaInfo;
        }

        return null;
    }

    public IMediaInfo? ConvertJsonToMediaInfo(string? json)
        => ConvertMediaInfo(json, null);

    private IMediaInfo? ConvertMediaInfo(string? json, string? path)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        var mediaInfo = MediaInfoUtility.GetMediaInfoForJson(json);
        if (mediaInfo is { GeneralStream: { Duration: 0, Format: "ogg" } } && !string.IsNullOrEmpty(path))
            mediaInfo.GeneralStream.Duration = CalculateDurationOggFile(path);

        if (mediaInfo is { IsUsable: true })
        {
            var subs = !string.IsNullOrEmpty(path) ? SubtitleHelper.GetSubtitleStreams(_fileSystem, path) : [];
            if (subs.Count > 0)
                mediaInfo.media!.track!.AddRange(subs);

            return mediaInfo;
        }

        return null;
    }

    double CalculateDurationOggFile(string filename)
    {
        try
        {
            var oggFile = OggFile.ParseFile(_fileSystem, filename);
            return oggFile?.Duration ?? 0;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to parse duration from Ogg-Vorbis file {filename}.", filename);
            return 0;
        }
    }

    public bool RefreshMediaInfo(VideoLocal_Place place, VideoLocal video, CancellationToken cancellationToken = default)
    {
        _logger.LogTrace("Getting media info for: {Place}", place.Path ?? place.ID.ToString());
        if (!place.IsAvailable)
        {
            _logger.LogError("File {Place} failed to be retrieved for MediaInfo", place.ID.ToString());
            return false;
        }

        var path = place.Path;
        try
        {
            var mediaInfo = MediaInfoUtility.GetMediaInfo(path, cancellationToken);
            if (mediaInfo is { GeneralStream: { Duration: 0, Format: "ogg" } })
                mediaInfo.GeneralStream.Duration = CalculateDurationOggFile(path);

            if (mediaInfo is { IsUsable: true })
            {
                var subs = SubtitleHelper.GetSubtitleStreams(_fileSystem, path);
                if (subs.Count > 0)
                    mediaInfo.media!.track!.AddRange(subs);

                video.MediaInfo = mediaInfo;
                video.MediaVersion = VideoLocal.MEDIA_VERSION;
                return true;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(e, "Unable to read the media information of file {Place} ERROR: {Ex}", path, e);
        }

        _logger.LogError("File {Place} failed to read MediaInfo", path);
        return false;
    }

    #endregion

    #region Static Helpers

    [return: NotNullIfNotNull(nameof(fullPath))]
    public static string? GetDistinctPath(string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return null;

        var parent = Path.GetDirectoryName(fullPath);
        return string.IsNullOrEmpty(parent)
            ? fullPath
            : Path.Combine(Path.GetFileName(parent), Path.GetFileName(fullPath));
    }

    #endregion
}
