using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Namotion.Reflection;
using Newtonsoft.Json.Linq;
using Polly;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Orchestration;
using Shoko.Server.Extensions;
using Shoko.Server.Hashing;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Plugin;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry;

namespace Shoko.Server.Services;

public class VideoHashingService(
    ILogger<VideoHashingService> logger,
    IServiceProvider serviceProvider,
    IQueueScheduler schedulerFactory,
    IConfigurationService configurationService,
    IVideoReleaseService videoReleaseService,
    IPluginManager pluginManager,
    IApplicationPaths applicationPaths,
    ISettingsProvider settingsProvider,
    IVideoRelocationService relocationService,
    ConfigurationProvider<VideoHashingServiceSettings> configurationProvider,
    ShokoManagedFolderRepository managedFolderRepository,
    VideoLocalRepository videoRepository,
    VideoLocal_PlaceRepository locationRepository,
    VideoLocal_HashDigestRepository hashesRepository,
    FileNameHashRepository fileNameHashRepository,
    IFileSystem fileSystem
) : IVideoHashingService
{
    private static readonly object _videoSaveLock = new();

    private static readonly object _fileNameHashSaveLock = new();

    private VideoService? __videoService;

    private VideoService _videoService => __videoService ??= (VideoService)serviceProvider.GetRequiredService<IVideoService>();

    private const string ED2K = "ED2K";

    private const string CRC32 = "CRC32";

    private const string MD5 = "MD5";

    private const string SHA1 = "SHA1";

    private Dictionary<Guid, HashProviderInfo> _hashProviderInfos = [];

    private readonly object _lock = new();

    private bool _loaded = false;

    private Guid _coreProviderID = Guid.Empty;

    public event EventHandler<VideoFileHashedEventArgs>? VideoFileHashed;

    public event EventHandler? ProvidersUpdated;

    public bool ParallelMode
    {
        get => configurationProvider.Load().ParallelMode;
        set
        {
            var config = configurationProvider.Load();
            if (config.ParallelMode == value)
                return;

            config.ParallelMode = value;
            configurationProvider.Save(config);
            ProvidersUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    public IReadOnlySet<string> AllAvailableHashTypes => GetAvailableProviders()
        .SelectMany(p => p.Provider.AvailableHashTypes)
        .ToHashSet();

    public IReadOnlySet<string> AllEnabledHashTypes => GetAvailableProviders(onlyEnabled: true)
        .SelectMany(p => p.EnabledHashTypes)
        .ToHashSet();

    #region Add Parts

    public void AddParts(IEnumerable<IHashProvider> providers)
    {
        if (_loaded) return;
        var seeded = false;
        lock (_lock)
        {
            if (_loaded) return;
            _coreProviderID = GetID(typeof(CoreHashProvider), pluginManager.GetPluginInfo<CorePlugin>()!);

            logger.LogInformation("Initializing providers.");
            var config = configurationProvider.Load();
            var enabled = config.EnabledHashes;
            // Initialize the enabled hashes dict with the default values if it are empty, or with the hash types a 5.x
            // install had turned on when an upgrade carried them over.
            if (enabled.Count is 0)
            {
                seeded = true;
                var carried = SettingsMigrations.ReadHasherCarryOver(applicationPaths.DataPath);
                enabled[ED2K] = _coreProviderID;
                if (carried?.CRC is not false)
                    enabled[CRC32] = _coreProviderID;
                if (carried?.MD5 is true)
                    enabled[MD5] = _coreProviderID;
                if (carried?.SHA1 is true)
                    enabled[SHA1] = _coreProviderID;
            }
            _hashProviderInfos = providers
                .Select((provider, priority) =>
                {
                    var providerType = provider.GetType();
                    var pluginInfo = pluginManager.GetPluginInfo(providerType.Assembly)!;
                    var id = GetID(providerType, pluginInfo);
                    var contextualType = providerType.ToContextualType();
                    var enabledHashes = enabled.Where(kp => kp.Value == id).Select(kp => kp.Key).Order().ToHashSet();
                    var description = provider.Description?.CleanDescription() ?? string.Empty;
                    var configurationType = providerType.GetInterfaces()
                        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IHashProvider<>))
                        ?.GetGenericArguments()[0];
                    var configurationInfo = configurationType is null ? null : configurationService.GetConfigurationInfo(configurationType);
                    return new HashProviderInfo()
                    {
                        ID = id,
                        Version = provider.Version,
                        Name = provider.Name,
                        Description = description,
                        Provider = provider,
                        ConfigurationInfo = configurationInfo,
                        PluginInfo = pluginInfo,
                        EnabledHashTypes = enabledHashes,
                    };
                })
                .OrderByDescending(info => typeof(CorePlugin) == info.PluginInfo.PluginType)
                .ThenBy(info => info.PluginInfo.Name)
                .ThenBy(info => info.Name)
                .ThenBy(info => info.ID)
                .ToDictionary(info => info.ID);

            _loaded = true;
        }

        UpdateProviders(false);

        // The seeded hashes are edited on the loaded instance, so nothing above sees them as a change; save them, so
        // what an upgrade carried over is kept once its file is gone.
        if (seeded)
        {
            configurationProvider.Save();
            SettingsMigrations.ClearHasherCarryOver(applicationPaths.DataPath);
        }

        logger.LogInformation("Loaded {ProviderCount} providers.", _hashProviderInfos.Count);
    }

    #endregion

    #region Providers

    public IEnumerable<HashProviderInfo> GetAvailableProviders(bool onlyEnabled = false)
        => _hashProviderInfos.Values
            .Where(info => !onlyEnabled || info.EnabledHashTypes.Count > 0)
            .OrderByDescending(info => typeof(CorePlugin) == info.PluginInfo.PluginType)
            .ThenBy(info => info.PluginInfo.Name)
            .ThenBy(info => info.Name)
            .ThenBy(info => info.ID)
            // Create a copy so that we don't affect the original entries
            .Select(info => new HashProviderInfo()
            {
                ID = info.ID,
                Version = info.Version,
                Name = info.Name,
                Description = info.Description,
                Provider = info.Provider,
                ConfigurationInfo = info.ConfigurationInfo,
                PluginInfo = info.PluginInfo,
                EnabledHashTypes = info.EnabledHashTypes.ToHashSet(),
            });

    public IReadOnlyList<HashProviderInfo> GetProviderInfo(IPlugin plugin)
        => _hashProviderInfos.Values
            .Where(info => info.PluginInfo.ID == plugin.ID)
            .OrderBy(info => info.Name)
            .ThenBy(info => info.ID)
            // Create a copy so that we don't affect the original entries
            .Select(info => new HashProviderInfo()
            {
                ID = info.ID,
                Version = info.Version,
                Name = info.Name,
                Description = info.Description,
                Provider = info.Provider,
                ConfigurationInfo = info.ConfigurationInfo,
                PluginInfo = info.PluginInfo,
                EnabledHashTypes = info.EnabledHashTypes.ToHashSet(),
            })
            .ToList();

    public HashProviderInfo GetProviderInfo(IHashProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        EnsureLoaded();

        return GetProviderInfo(GetID(provider.GetType()))
            ?? throw new ArgumentException($"Unregistered provider: '{provider.GetType().Name}'", nameof(provider));
    }

    public HashProviderInfo GetProviderInfo<TProvider>() where TProvider : class, IHashProvider
    {
        EnsureLoaded();

        return GetProviderInfo(GetID(typeof(TProvider)))
            ?? throw new ArgumentException($"Unregistered provider: '{typeof(TProvider).Name}'", nameof(TProvider));
    }

    public HashProviderInfo? GetProviderInfo(Guid providerID)
        => _hashProviderInfos?.TryGetValue(providerID, out var providerInfo) ?? false
            // Create a copy so that we don't affect the original entry
            ? new()
            {
                ID = providerInfo.ID,
                Version = providerInfo.Version,
                Name = providerInfo.Name,
                Description = providerInfo.Description,
                Provider = providerInfo.Provider,
                ConfigurationInfo = providerInfo.ConfigurationInfo,
                PluginInfo = providerInfo.PluginInfo,
                EnabledHashTypes = providerInfo.EnabledHashTypes.ToHashSet(),
            }
            : null;

    public void UpdateProviders(params HashProviderInfo[] providers)
        => UpdateProviders(true, providers);

    private void UpdateProviders(bool fireEvent, params HashProviderInfo[] providers)
    {
        EnsureLoaded();

        var existingProviders = GetAvailableProviders().ToList();
        foreach (var providerInfo in providers)
        {
            if (existingProviders.Find(p => p.Provider == providerInfo.Provider) is not { } existingProvider)
                continue;

            // Enable or disable provider.
            providerInfo.EnabledHashTypes.IntersectWith(providerInfo.Provider.AvailableHashTypes);
            if (!providerInfo.EnabledHashTypes.SetEquals(existingProvider.EnabledHashTypes))
                existingProvider.EnabledHashTypes = providerInfo.EnabledHashTypes;
        }

        var changed = false;
        var config = configurationProvider.Load();

        // Remove any providers with no hashes.
        var enabled = existingProviders
            .Where(p => p.EnabledHashTypes.Count > 0)
            .SelectMany(p => p.EnabledHashTypes.Select(h => (p.ID, Value: h)))
            .DistinctBy(kp => kp.Value)
            .OrderBy(kp => kp.Value)
            .ToDictionary(kp => kp.Value, kp => kp.ID);
        // Ensure we at have an ED2K hash provider at all times.
        enabled.TryAdd(ED2K, _coreProviderID);

        if (!config.EnabledHashes.SequenceEqual(enabled))
        {
            config.EnabledHashes = enabled;
            changed = true;
        }

        if (changed)
        {
            lock (_lock)
            {
                _hashProviderInfos = existingProviders
                    // Create a copy so that we don't affect the original entry
                    .Select(info => new HashProviderInfo()
                    {
                        ID = info.ID,
                        Version = info.Version,
                        Name = info.Name,
                        Description = info.Description,
                        Provider = info.Provider,
                        ConfigurationInfo = info.ConfigurationInfo,
                        PluginInfo = info.PluginInfo,
                        EnabledHashTypes = enabled.Where(kp => kp.Value == info.ID).Select(kp => kp.Key).Order().ToHashSet(),
                    })
                    .ToDictionary(info => info.ID);
            }
            configurationProvider.Save(config);
            if (fireEvent)
                ProvidersUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    #endregion

    #region Get Hashes

    public async Task<HashingResult> GetHashesForPath(string path, bool useExistingHashes = true, bool skipFindRelease = false, bool skipEvents = false, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        path = PlatformUtility.EnsureUsablePath(path);
        if (!fileSystem.FileExists(path))
            throw new FileNotFoundException($"File does not exist: {path}", path);

        var resolvedPath = fileSystem.ResolveSymbolicLink(path);
        if (!string.IsNullOrEmpty(resolvedPath))
        {
            resolvedPath = PlatformUtility.EnsureUsablePath(resolvedPath);
            logger.LogTrace("File is a symbolic link. Resolved path: {ResolvedFilePath}", resolvedPath);
            if (!fileSystem.FileExists(resolvedPath))
                throw new FileNotFoundException($"Symbolic link points to file that does not exist: {resolvedPath}", resolvedPath);
        }

        var (managedFolder, relativePath) = managedFolderRepository.GetFromAbsolutePath(path);
        if (managedFolder is null || string.IsNullOrEmpty(relativePath))
            throw new InvalidOperationException($"File is outside of any managed folders: {path}");

        VideoLocal? video = null;
        var videoLocation = locationRepository.GetByRelativePathAndManagedFolderID(relativePath, managedFolder.ID);
        if (videoLocation is not null)
        {
            video = videoLocation.VideoLocal;
            if (video is not null)
            {
                logger.LogTrace("VideoLocal record found in database: {Filename} (ManagedFolder={ManagedFolderID})", relativePath, managedFolder.ID);

                // This will only happen with DB corruption, so just clean up the mess.
                if (videoLocation.Path is null)
                {
                    if (video.Places.Count == 1)
                    {
                        videoRepository.Delete(video);
                        video = null;
                    }

                    locationRepository.Delete(videoLocation);
                    videoLocation = null;
                }
            }
        }
        if (video is null)
        {
            logger.LogTrace("No existing VideoLocal, using temporary record");
            var now = DateTime.Now;
            video = new VideoLocal
            {
                DateTimeUpdated = now,
                DateTimeCreated = now,
#pragma warning disable CS0618 // Type or member is obsolete
                FileName = Path.GetFileName(relativePath),
#pragma warning restore CS0618 // Type or member is obsolete
            };
        }

        if (videoLocation is null)
        {
            logger.LogTrace("No existing VideoLocal_Place, using temporary record");
            videoLocation = new VideoLocal_Place
            {
                RelativePath = relativePath,
                ManagedFolderID = managedFolder.ID,
            };
            if (video.VideoLocalID != 0)
                videoLocation.VideoID = video.VideoLocalID;
        }

        return await GetHashesForVideo(video, videoLocation, managedFolder, useExistingHashes, skipFindRelease, skipEvents, cancellationToken).ConfigureAwait(false);
    }

    public async Task ScheduleGetHashesForPath(string path, bool useExistingHashes = true, bool skipFindRelease = false, bool skipEvents = false, bool prioritize = false)
    {
        EnsureLoaded();
        path = PlatformUtility.EnsureUsablePath(path);
        if (!fileSystem.FileExists(path))
            throw new FileNotFoundException($"File does not exist: {path}", path);

        var resolvedPath = fileSystem.ResolveSymbolicLink(path);
        FileInfo resolvedFile;
        if (string.IsNullOrEmpty(resolvedPath))
        {
            resolvedPath = path;
            resolvedFile = fileSystem.GetFileInfo(path) ?? throw new FileNotFoundException($"File does not exist: {path}", path);
        }
        else
        {
            resolvedPath = PlatformUtility.EnsureUsablePath(resolvedPath);
            logger.LogTrace("File is a symbolic link. Resolved path: {ResolvedFilePath}", resolvedPath);
            resolvedFile = fileSystem.GetFileInfo(resolvedPath)
                ?? throw new FileNotFoundException($"Symbolic link points to file that does not exist: {resolvedPath}", resolvedPath);
        }

        var (managedFolder, relativePath) = managedFolderRepository.GetFromAbsolutePath(path);
        if (managedFolder is null || string.IsNullOrEmpty(relativePath))
            throw new InvalidOperationException($"File is outside of any managed folders: {path}");

        // Verify that the _unknown_ file we're going to hash is, in fact, a video file.
        var isNew = locationRepository.GetByRelativePathAndManagedFolderID(relativePath, managedFolder.ID) is null;
        if (isNew && !IsVideoFile(resolvedPath))
            throw new InvalidOperationException($"File is not a known video file format: {resolvedPath}");
        await schedulerFactory.EnqueueWithPriority<HashFileJob>(
            b => (b.FilePath, b.ForceHash, b.SkipFindRelease, b.SkipEvents) = (path, !useExistingHashes, skipFindRelease, skipEvents),
            JobPriorities.ForFileSize(resolvedFile.Length, isNew: isNew, prioritize: prioritize)
        );
    }

    public async Task<HashingResult> GetHashesForFile(IVideoFile file, bool useExistingHashes = true, bool skipFindRelease = false, bool skipEvents = false, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var path = PlatformUtility.EnsureUsablePath(file.TryGetPath() ?? throw new FileNotFoundException($"The file location {file.ID} has no path, as its managed folder is gone."));
        if (!fileSystem.FileExists(path))
            throw new FileNotFoundException($"File does not exist: {path}", path);

        var resolvedPath = fileSystem.ResolveSymbolicLink(path);
        if (!string.IsNullOrEmpty(resolvedPath))
        {
            resolvedPath = PlatformUtility.EnsureUsablePath(resolvedPath);
            logger.LogTrace("File is a symbolic link. Resolved path: {ResolvedFilePath}", resolvedPath);
            if (!fileSystem.FileExists(resolvedPath))
                throw new FileNotFoundException($"Symbolic link points to file that does not exist: {resolvedPath}", resolvedPath);
        }

        var videoLocation = locationRepository.GetByID(file.ID)
            ?? throw new InvalidOperationException($"No VideoLocal_Place record found for ID: {file.ID}");
        var video = videoLocation.VideoLocal
            ?? throw new InvalidOperationException($"No VideoLocal record found for ID: {videoLocation.VideoID}");
        var managedFolder = videoLocation.ManagedFolder
            ?? throw new InvalidOperationException($"No ManagedFolder record found for ID: {videoLocation.ManagedFolderID}");
        return await GetHashesForVideo(video, videoLocation, managedFolder, useExistingHashes, skipFindRelease, skipEvents, cancellationToken).ConfigureAwait(false);
    }

    public async Task ScheduleGetHashesForFile(IVideoFile file, bool useExistingHashes = true, bool skipFindRelease = false, bool skipEvents = false, bool prioritize = false)
    {
        EnsureLoaded();
        var path = PlatformUtility.EnsureUsablePath(file.TryGetPath() ?? throw new FileNotFoundException($"The file location {file.ID} has no path, as its managed folder is gone."));
        if (!fileSystem.FileExists(path))
            throw new FileNotFoundException($"File does not exist: {path}", path);

        var resolvedPath = fileSystem.ResolveSymbolicLink(path);
        if (!string.IsNullOrEmpty(resolvedPath))
        {
            resolvedPath = PlatformUtility.EnsureUsablePath(resolvedPath);
            logger.LogTrace("File is a symbolic link. Resolved path: {ResolvedFilePath}", resolvedPath);
            if (!fileSystem.FileExists(resolvedPath))
                throw new FileNotFoundException($"Symbolic link points to file that does not exist: {resolvedPath}", resolvedPath);
        }
        await schedulerFactory.EnqueueWithPriority<HashFileJob>(
            b => (b.FilePath, b.ForceHash, b.SkipFindRelease, b.SkipEvents) = (path, !useExistingHashes, skipFindRelease, skipEvents),
            JobPriorities.ForFileSize(file.Size, isNew: false, prioritize: prioritize)
        );
    }

    /// <summary>
    ///   Removes the waiting hash jobs for files in a managed folder that no
    ///   managed folder holds any longer, as when the folder is removed or
    ///   moved, so they never run for a file outside of every managed folder.
    ///   Running jobs are left alone.
    /// </summary>
    /// <param name="folderPath">The folder's absolute path, as it was.</param>
    internal async Task RemoveQueuedHashJobsForFolder(string folderPath)
    {
        if (string.IsNullOrEmpty(folderPath) || serviceProvider.GetService<QueueOrchestrator>() is not { } orchestrator)
            return;

        folderPath = PlatformUtility.NormalizePath(folderPath, platformFormat: true);
        var removed = 0;
        foreach (var job in orchestrator.GetWaiting(int.MaxValue, 0, job => orchestrator.TryResolveType(job.JobType) == typeof(HashFileJob)))
        {
            if (ReadFilePath(job.JobDataJson) is not { Length: > 0 } filePath
                || !ShokoManagedFolderRepository.TryGetPathWithinFolder(PlatformUtility.NormalizePath(filePath, platformFormat: true), folderPath, out _)
                || managedFolderRepository.GetFromAbsolutePath(filePath).folder is not null)
                continue;

            await schedulerFactory.Remove(job.JobKey).ConfigureAwait(false);
            removed++;
        }

        if (removed > 0)
            logger.LogInformation("Removed {Count} queued hash jobs for files in managed folder: {Path}", removed, folderPath);

        static string? ReadFilePath(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return null;

            try
            {
                return JObject.Parse(json).Value<string>(nameof(HashFileJob.FilePath));
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    #region Internals

    private void EnsureLoaded()
    {
        if (!_loaded)
            throw new InvalidOperationException("Providers have not been added yet.");
    }

    private bool IsVideoFile(string path)
        => _videoService.IsAllowedVideoExtension(path);

    private async Task<HashingResult> GetHashesForVideo(VideoLocal video, VideoLocal_Place videoLocation, ShokoManagedFolder folder, bool useExistingHashes, bool skipFindRelease = false, bool skipEvents = false, CancellationToken cancellationToken = default)
    {
        var originalPath = PlatformUtility.EnsureUsablePath(Path.Join(folder.Path, videoLocation.RelativePath));
        var resolvedPath = fileSystem.ResolveSymbolicLink(originalPath);
        if (string.IsNullOrEmpty(resolvedPath))
            resolvedPath = originalPath;
        else
            logger.LogTrace("File is a symbolic link. Resolved path: {ResolvedFilePath}", resolvedPath);

        if (!TryGetFileSize(originalPath, resolvedPath, out var fileSize, out var e))
            throw new UnauthorizedAccessException($"Could not access file to read file size or file size is 0: {resolvedPath}", e);

        // Verify that the _unknown_ file we're going to hash is, in fact, a
        // video file, by the name it has in the managed folder: a symbolic
        // link's target may have any name.
        if (!IsVideoFile(originalPath))
            throw new InvalidOperationException($"File is not an allowed video file format: {originalPath}");

        var isNewVideo = video.VideoLocalID is 0;
        var isNewFile = video.FileSize is 0;
        // The record the location belongs to now. When the hashes put the location on another
        // record, this one is removed once nothing points at it.
        var previousVideo = isNewVideo ? null : video;
        if (!isNewVideo && video.FileSize != fileSize)
        {
            logger.LogTrace("File size changed for {VideoID}: {OldFileSize}→{NewFileSize}", video.VideoLocalID, video.FileSize, fileSize);
            useExistingHashes = false;
        }

        // A new file may be another name of a video hashed since the scan found it, such as a link found in the
        // same scan: a hard link of it, or a symbolic link to one of its locations. Its hashes are that video's.
        if (isNewVideo && useExistingHashes && _videoService.TryGetVideoForSameFile(originalPath, resolvedPath, fileSize, out var linkedVideo))
        {
            logger.LogTrace("Found video for the same file before hashing: {Path} (Hash={Hash}, Size={Size})", originalPath, linkedVideo.Hash, fileSize);
            video = linkedVideo;
            isNewVideo = false;
        }

        var existingHashes = !useExistingHashes ? [] : video.Hashes;
        IReadOnlyList<IHashDigest> hashes;
        FileSystemEntry? file = null;
        if (useExistingHashes && !isNewVideo && existingHashes.Any(hash => hash.Type is ED2K) && AllEnabledHashTypes.All(type => existingHashes.Any(hash => hash.Type == type)))
        {
            // Every enabled hash is known and none was asked for again: nothing to read.
            logger.LogTrace("Using the known hashes of the video, reading nothing: {Path} (Hash={Hash})", originalPath, video.Hash);
            hashes = existingHashes;
        }
        else
        {
            file = fileSystem.FileExists(resolvedPath)
                ? new FileSystemEntry(fileSystem, resolvedPath, isDirectory: false)
                : throw new FileNotFoundException($"File does not exist: {resolvedPath}", resolvedPath);
            hashes = await TryHashOnce(file, existingHashes, cancellationToken).ConfigureAwait(false);
        }

        var ed2k = hashes.FirstOrDefault(x => x.Type is ED2K);
        if (ed2k is not { Type: ED2K, Value.Length: 32 })
        {
            // A plugin's provider may give nothing for a file, such as one it does not read; that is its own doing.
            if (file is not null && GetAvailableProviders(onlyEnabled: true).FirstOrDefault(p => p.EnabledHashTypes.Contains(ED2K)) is { } provider && provider.ID != _coreProviderID)
                throw new HashNotProvidedException(ED2K, provider, folder, videoLocation.RelativePath, file);
            throw new InvalidOperationException($"Could not get ED2K hash for {originalPath}");
        }

        // Finding the video by its ED2K and saving it go together, so two hashing jobs
        // finishing for the same content at once share one video record instead of both
        // inserting one and breaking the unique hash index.
        bool ed2kChanged;
        lock (_videoSaveLock)
        {
            if (videoRepository.GetByEd2k(ed2k.Value) is { } otherVideo && video.VideoLocalID != otherVideo.VideoLocalID)
            {
                logger.LogTrace("Found existing video with ED2K hash {ED2K}: {VideoID}→{OtherVideoID}", ed2k.Value, video.VideoLocalID, otherVideo.VideoLocalID);
                video = otherVideo;
            }

            ed2kChanged = !isNewVideo && ed2k.Value != video.Hash;
            if (ed2kChanged)
            {
                var now = DateTime.Now;
                logger.LogTrace("ED2K hash changed for {VideoID}: {OldED2K}→{NewED2K}", video.VideoLocalID, video.Hash, ed2k.Value);

                video = new VideoLocal
                {
                    DateTimeUpdated = now,
                    DateTimeCreated = now,
#pragma warning disable CS0618 // Type or member is obsolete
                    FileName = Path.GetFileName(resolvedPath),
#pragma warning restore CS0618 // Type or member is obsolete
                };
                isNewVideo = true;
            }

            // Store the hashes
            logger.LogTrace("Saving Video: Filename: {FileName}, Hash: {Hash}", originalPath, video.Hash);
            video.Hash = ed2k.Value;
            video.FileSize = fileSize;
            video.DateTimeUpdated = DateTime.Now;
            videoRepository.Save(video, false);
        }

        // Save the hashes
        var newHashes = hashes
            .Select(x => new VideoLocal_HashDigest()
            {
                VideoLocalID = video.VideoLocalID,
                Type = x.Type,
                Value = x.Value,
                Metadata = x.Metadata,
            })
            .ToList();

        // Re-fetch the hashes in case we changed to an existing video.
        existingHashes = video.Hashes;

        var toRemove = existingHashes.Except(newHashes).ToList();
        var toSave = newHashes.Except(existingHashes).ToList();
        hashesRepository.Save(toSave);
        hashesRepository.Delete(toRemove);

        videoLocation.VideoID = video.VideoLocalID;
        locationRepository.Save(videoLocation);

        if (previousVideo is not null && previousVideo.VideoLocalID != video.VideoLocalID)
            await _videoService.RemoveVideoWithoutLocations(previousVideo, skipEvents).ConfigureAwait(false);

        // The location is saved, so its file group is stored before the duplicate check reads it.
        _videoService.RepairVideoFileGroups(video);
        var wasDeleted = await DeduplicateAndCleanup(video, videoLocation, skipEvents: skipEvents, locationAvailable: true).ConfigureAwait(false);
        if (!wasDeleted)
        {
            SaveFileNameHash(videoLocation.FileName, video);

            if ((video.MediaInfo?.GeneralStream?.Duration ?? 0) == 0 || video.MediaVersion < VideoLocal.MEDIA_VERSION)
            {
                if (_videoService.RefreshMediaInfo(videoLocation, video, cancellationToken))
                    videoRepository.Save(video, false);
            }

            // A video already recognized by a release stored for its hashes, as when it comes back after its record was
            // removed, gets no release search to mark it imported, so it is marked here.
            if (video.DateTimeImported is null && video.IsRecognized)
            {
                video.DateTimeImported = DateTime.Now;
                videoRepository.Save(video, true);
            }
        }

        // A location removed as a duplicate, or one whose managed folder is gone, leaves no file to tell of.
        if (wasDeleted || videoLocation.Path is null)
        {
            logger.LogDebug("Not dispatching the hashed event for file location {LocationID}, as it was removed or has no path.", videoLocation.ID);
        }
        else
        {
            try
            {
                VideoFileHashed?.Invoke(null, new(videoLocation.RelativePath, folder, videoLocation, video)
                {
                    IsNewFile = isNewFile,
                    IsNewVideo = isNewVideo,
                    UsedExistingHashes = useExistingHashes,
                    SkipEvents = skipEvents,
                    Hashes = hashes,
                    Actor = ActorContext.CurrentActor,
                });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error occurred in 'VideoFileHashed' event");
            }
        }

        var settings = settingsProvider.GetSettings();
        // An ignored video is not searched for or moved, as folder scans leave it alone.
        var shouldRelocate = !video.IsIgnored && !isNewVideo && video.ReleaseInfo is not null && !useExistingHashes && settings.Plugins.Renamer.RelocateOnImport && (
            folder.DropFolderType.HasFlag(DropFolderType.Source) ||
            (folder.DropFolderType.HasFlag(DropFolderType.Destination) && settings.Plugins.Renamer.AllowRelocationInsideDestinationOnImport)
        );
        if (shouldRelocate)
            await relocationService.ScheduleAutoRelocationForVideoFile(videoLocation).ConfigureAwait(false);

        // Add the process file job if we're not forcefully re-hashing the file.
        if (!skipFindRelease && !video.IsIgnored && (useExistingHashes || video.ReleaseInfo is null))
            await videoReleaseService.ScheduleFindReleaseForVideo(video, force: !useExistingHashes, skipEvents: skipEvents).ConfigureAwait(false);

        return new()
        {
            IsNewFile = isNewFile,
            IsNewVideo = isNewVideo,
            UsedExistingHashes = useExistingHashes,
            Video = video,
            File = videoLocation,
            Hashes = hashes,
        };
    }

    #region Get File Size

    internal bool TryGetFileSize(string originalPath, string resolvedPath, out long size, [NotNullWhen(false)] out Exception? e)
    {
        size = 0;
        var settings = settingsProvider.GetSettings();
        if (settings.Import.FileLockChecking)
        {
            var waitTime = settings.Import.FileLockWaitTimeMS;
            var policy = Policy
                .HandleResult<long>(result => result == 0)
                .Or<IOException>()
                .Or<UnauthorizedAccessException>(ex => HandleReadOnlyException(ex, resolvedPath, !string.Equals(originalPath, resolvedPath, StringComparison.Ordinal)))
                .Or<Exception>(ex =>
                {
                    logger.LogError(ex, "Could not access file: {Filename}", resolvedPath);
                    return false;
                })
                .WaitAndRetry(60, _ => TimeSpan.FromMilliseconds(waitTime), (_, _, count, _) =>
                {
                    logger.LogTrace("Failed to access, (or filesize is 0) Attempt # {NumAttempts}, {FileName}", count, resolvedPath);
                });

            var result = policy.ExecuteAndCapture(() => GetFileSize(resolvedPath, FileAccess.Read));
            if (result.Outcome == OutcomeType.Failure)
            {
                if (result.FinalException is not null)
                {
                    logger.LogError(result.FinalException, "Could not access file: {Filename}", resolvedPath);
                    e = result.FinalException;
                }
                else
                {
                    logger.LogError("Could not access file: {Filename}", resolvedPath);
                    e = new InvalidOperationException($"Could not access file: {resolvedPath}");
                }
                return false;
            }
        }

        if (fileSystem.FileExists(resolvedPath))
        {
            try
            {
                size = GetFileSize(resolvedPath, FileAccess.Read);
                e = null;
                return size > 0;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not access file: {Filename}", resolvedPath);
                e = exception;
                return false;
            }
        }

        logger.LogError("Could not access file: {Filename}", resolvedPath);
        e = new InvalidOperationException($"Could not access file: {resolvedPath}");
        return false;
    }

    private long GetFileSize(string fileName, FileAccess accessType)
    {
        using var fs = fileSystem.OpenFile(fileName, FileMode.Open, accessType, FileShare.ReadWrite);
        var size = fs.Seek(0, SeekOrigin.End);
        return size;
    }

    private bool HandleReadOnlyException(Exception ex, string path, bool isSymbolicLink)
    {
        // If it's a symbolic link or we're running on linux or mac then abort now.
        if (isSymbolicLink || !PlatformUtility.IsWindows)
        {
#pragma warning disable CA2254 // Template should be a static expression
            logger.LogError(ex, $"Failed to read read-only {(isSymbolicLink ? "symbolic link target" : "file")}: {{Filename}}", path);
#pragma warning restore CA2254 // Template should be a static expression
            return false;
        }

        logger.LogTrace("File {FileName} is Read-Only, attempting to unmark", path);
        try
        {
            if (fileSystem.GetFileInfo(path) is not { } info)
                return false;

            if (info.IsReadOnly) info.IsReadOnly = false;
            if (!info.IsReadOnly)
                return true;
        }
        catch
        {
            // ignore, we tried
        }

        return false;
    }

    #endregion

    #region Get Hashes for FileInfo

    /// <summary>
    ///   The hashing in progress for each file on disk, so two locations of
    ///   one file, such as hard links found in the same scan, read it once.
    /// </summary>
    private readonly ConcurrentDictionary<StatIdentity, Task<IReadOnlyList<IHashDigest>>> _hashing = new();

    /// <summary>
    ///   Hashes a file, or waits for the hashing of the same file on disk
    ///   already in progress and takes its result. A file whose identity
    ///   cannot be read, or whose other hashing failed, is hashed here again.
    /// </summary>
    private async Task<IReadOnlyList<IHashDigest>> TryHashOnce(FileSystemEntry file, IReadOnlyList<IHashDigest> existingHashes, CancellationToken cancellationToken)
    {
        StatIdentity? identity;
        try
        {
            identity = file.FileStat?.Identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            identity = null;
        }

        if (identity is null)
            return await GetHashesForFileInternal(file, existingHashes, cancellationToken).ConfigureAwait(false);

        var ours = new TaskCompletionSource<IReadOnlyList<IHashDigest>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_hashing.TryAdd(identity, ours.Task))
        {
            try
            {
                var hashes = await GetHashesForFileInternal(file, existingHashes, cancellationToken).ConfigureAwait(false);
                ours.TrySetResult(hashes);
                return hashes;
            }
            catch
            {
                // Whoever waits hashes on its own instead.
                ours.TrySetCanceled(CancellationToken.None);
                throw;
            }
            finally
            {
                _hashing.TryRemove(new(identity, ours.Task));
            }
        }

        if (_hashing.TryGetValue(identity, out var running))
        {
            try
            {
                logger.LogTrace("Waiting for the hashing of the same file at another path: {Path}", file.Path);
                return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The other hashing failed.
            }
        }

        return await GetHashesForFileInternal(file, existingHashes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<IHashDigest>> GetHashesForFileInternal(FileSystemEntry fileInfo, IReadOnlyList<IHashDigest>? existingHashes = null, CancellationToken cancellationToken = default)
    {
        if (!_loaded)
            return [];

        existingHashes ??= [];
        var providers = GetAvailableProviders(onlyEnabled: true).ToList();
        var span = ShokoTelemetry.StartSpan("video.hash");
        try
        {
            var hashes = ParallelMode ?
                await GetHashesForFileParallel(fileInfo, existingHashes, providers, cancellationToken) :
                await GetHashesForFileSequential(fileInfo, existingHashes, providers, cancellationToken);
            ShokoTelemetry.RecordHashedFile(span, fileInfo);
            ShokoTelemetry.FinishSpan(span);
            return hashes;
        }
        catch (Exception failure)
        {
            ShokoTelemetry.FinishSpan(span, failure);
            throw;
        }
    }

    private static async Task<IReadOnlyList<IHashDigest>> GetHashesForFileParallel(FileSystemEntry fileInfo, IReadOnlyList<IHashDigest> existingHashes, IList<HashProviderInfo> providers, CancellationToken cancellationToken)
    {
        var allHashes = new ConcurrentBag<(HashProviderInfo Provider, IReadOnlyList<IHashDigest> Hashes)>() { };
        await Task.WhenAll(providers.Select(providerInfo => Task.Run(async () =>
        {
            var newHashes = await GetHashesForFileAndProvider(fileInfo, providerInfo, existingHashes, cancellationToken);
            allHashes.Add((providerInfo, newHashes));
        }, cancellationToken)));
        return allHashes.ToArray()
            .OrderBy(tuple => providers.IndexOf(tuple.Provider))
            .Select(tuple => tuple.Hashes)
            .Prepend(existingHashes)
            .SelectMany(h => h)
            .Distinct()
            .Order()
            .ToList();
    }

    private static async Task<IReadOnlyList<IHashDigest>> GetHashesForFileSequential(FileSystemEntry fileInfo, IReadOnlyList<IHashDigest> existingHashes, IReadOnlyList<HashProviderInfo> providers, CancellationToken cancellationToken)
    {
        var allHashes = new List<IHashDigest>(existingHashes);
        foreach (var providerInfo in providers)
        {
            var newHashes = await GetHashesForFileAndProvider(fileInfo, providerInfo, existingHashes, cancellationToken);
            allHashes.AddRange(newHashes);
            if (cancellationToken.IsCancellationRequested)
                break;
        }

        return allHashes;
    }

    private static async Task<IReadOnlyList<IHashDigest>> GetHashesForFileAndProvider(FileSystemEntry fileInfo, HashProviderInfo providerInfo, IReadOnlyList<IHashDigest> existingHashes, CancellationToken cancellationToken)
    {
        var enabledHashTypes = providerInfo.EnabledHashTypes;
        var request = new HashingRequest()
        {
            EnabledHashTypes = enabledHashTypes,
            ExistingHashes = existingHashes.Where(h => enabledHashTypes.Contains(h.Type)).ToList(),
            File = fileInfo,
        };
        var startedAt = Stopwatch.GetTimestamp();
        var span = ShokoTelemetry.StartHashProvider(providerInfo.Provider.Name, enabledHashTypes);
        try
        {
            var hashes = await providerInfo.Provider.GetHashesForVideo(request, cancellationToken);
            ShokoTelemetry.RecordHashDuration(providerInfo.Provider.Name, startedAt);
            ShokoTelemetry.FinishSpan(span);
            return hashes
                .Where(h => enabledHashTypes.Contains(h.Type))
                .ToList();
        }
        catch (Exception failure)
        {
            ShokoTelemetry.RecordHashDuration(providerInfo.Provider.Name, startedAt, failure);
            ShokoTelemetry.FinishSpan(span, failure);
            throw;
        }
    }

    #endregion

    #region De-duplicate & Cleanup

    internal async Task<bool> DeduplicateAndCleanup(VideoLocal video, VideoLocal_Place videoLocation, bool skipEvents, bool locationAvailable)
    {
        if (video.VideoLocalID is 0) return false;

        var toRemove = video.Places
            .Where(a => videoLocation.ID == a.ID ? !locationAvailable : !a.IsAvailable)
            .ToList();

        // A new location that is there, not saved yet, is about to become one of the video's, as for a moved file, so
        // the missing ones go without taking the video with them.
        var keepVideo = videoLocation.ID is 0 && locationAvailable;
        foreach (var vlp in toRemove)
            await _videoService.RemoveRecord(vlp, skipEvents, keepVideo);

        var places = video.Places;
        if (videoLocation.ID is not 0 && places is { Count: 0 })
        {
            logger.LogWarning("Removed record for unavailable location: {Path}", videoLocation.Path);
            return true;
        }

        var others = places.Where(a => videoLocation.ID != a.ID).ToList();
        if (others.Count is 0)
            return false;

        // A location that is the same file on disk as another, a hard link or a symbolic link and its file, is part
        // of that group rather than a duplicate. A saved location's group is stored, repaired by whoever saved it; a
        // new one not saved yet is read on disk with the others.
        var firstAvailable = (others.FirstOrDefault(a => !string.IsNullOrEmpty(a.Path)) ?? others.FirstOrDefault(a => a.IsAvailable))?.ID;
        var groups = VideoFileGrouper.Group([.. others, videoLocation], _videoService.GroupLinkedFiles, firstAvailable, ignoreKept: false);
        var ownGroup = groups.First(group => group.Files.Contains(videoLocation));
        if (ownGroup.Files.Count > 1
            || videoLocation.ID is 0 && _videoService.GroupLinkedFiles && VideoFileGrouper.Read(fileSystem, videoLocation.Path) is { Identity: { } identity }
                && others.Any(other => VideoFileGrouper.Read(fileSystem, other.Path).Identity == identity))
        {
            logger.LogDebug("New location is the same file on disk as another location of the video: {Path}", videoLocation.Path);
            return false;
        }

        // A separate file: a duplicate unless its group is one to keep.
        if (ownGroup.IsPreferred)
            return false;

        var dupPlace = groups.FirstOrDefault(group => group.IsPreferred)?.Files[0] ?? others[0];
        logger.LogWarning("---------------------------------------------");
        logger.LogWarning("Found Duplicate File");
        logger.LogWarning("---------------------------------------------");
        logger.LogWarning("New File (to delete): {FullServerPath}", videoLocation.Path);
        logger.LogWarning("Existing File (to keep): {FullServerPath}", dupPlace.TryGetPath());
        logger.LogWarning("---------------------------------------------");

        var settings = settingsProvider.GetSettings();
        if (!settings.Import.AutomaticallyDeleteDuplicatesOnImport)
            return false;

        // NOTE: we delete videoLocation (the newly-discovered duplicate) and keep dupPlace (the existing copy).
        logger.LogInformation("Auto De-Duplicating Is Enabled. Deleting Duplicate File: {FullServerPath}", videoLocation.Path);
        logger.LogWarning("---------------------------------------------");
        await _videoService.RemoveRecordAndDeletePhysicalFile(videoLocation, skipEvents: skipEvents);
        return true;
    }

    #endregion

    #region Save File Name Hash

    private void SaveFileNameHash(string filename, VideoLocal vlocal)
    {
        // Finding the record and saving it go together, so two hashings of the same file finishing at once update one
        // record instead of both inserting one and breaking the unique index.
        lock (_fileNameHashSaveLock)
        {
            // also save the filename to hash record
            // replace the existing records just in case it was corrupt
            var hashes = fileNameHashRepository.GetByFileNameAndSize(filename, vlocal.FileSize);
            if (hashes is { Count: > 1 })
            {
                // if we have more than one record it probably means there is some sort of corruption
                // lets delete the local records
                fileNameHashRepository.Delete(hashes);
            }

            var hash = hashes is { Count: 1 } ? hashes[0] : new();
            hash.FileName = filename;
            hash.FileSize = vlocal.FileSize;
            hash.Hash = vlocal.Hash;
            hash.DateTimeUpdated = DateTime.Now;
            fileNameHashRepository.Save(hash);
        }
    }

    #endregion

    #endregion

    #endregion

    #region ID Helpers

    private Guid GetID(Type providerType)
        => _loaded && pluginManager.GetPluginInfo(providerType.Assembly) is { } pluginInfo
            ? GetID(providerType, pluginInfo)
            : Guid.Empty;

    private static Guid GetID(Type type, LocalPluginInfo pluginInfo)
        => UuidUtility.GetV5($"HashProvider={type.FullName!}", pluginInfo.ID);

    #endregion
}
