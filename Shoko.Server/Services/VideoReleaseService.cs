using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Connectivity;
using Shoko.Abstractions.Connectivity.Services;
using Shoko.Abstractions.Connectivity.Suspensions;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Release;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Extensions;
using Shoko.Server.Models.CrossReference;
using Shoko.Server.Models.Release;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Plugin;
using Shoko.Server.Providers.AniDB.Interfaces;
using Shoko.Server.Providers.AniDB.Release;
using Shoko.Server.Providers.AniDB.UDP.Info;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Cached.AniDB;
using Shoko.Server.Scheduling.Jobs.Actions;
using Shoko.Server.Scheduling.Jobs.AniDB;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Server.Settings;
using Shoko.Server.Telemetry;

namespace Shoko.Server.Services;

public class VideoReleaseService(
    ILogger<VideoReleaseService> logger,
    IConfigurationService configurationService,
    ISettingsProvider settingsProvider,
    ConfigurationProvider<VideoReleaseServiceSettings> configurationProvider,
    IQueueScheduler schedulerFactory,
    Lazy<IMylistService> lazyMylistService,
    QueueJobTypeRegistry jobTypeRegistry,
    IRequestFactory requestFactory,
    IUserService userService,
    Lazy<IUserDataService> userDataService,
    Lazy<ReleaseAutoManagementService> releaseAutoManagementService,
    IPluginManager pluginManager,
    IVideoRelocationService relocationService,
    VideoLocalRepository videoRepository,
    StoredReleaseInfoRepository releaseInfoRepository,
    StoredReleaseInfo_MatchAttemptRepository releaseInfoMatchAttemptRepository,
    AniDB_EpisodeRepository anidbEpisodeRepository,
    AnimeEpisodeRepository animeEpisodeRepository,
    CrossRef_File_EpisodeRepository xrefRepository,
    AnimeMetadataOrchestrator animeMetadataOrchestrator,
    ReleaseCrossReferenceValidators crossReferenceValidators,
    Lazy<ISuspensionService> suspensionService
) : IVideoReleaseService
{
    // The user data service, the anime series service and this one form a
    // dependency cycle, so those two arrive as Lazy<T> and are resolved on first
    // use rather than during construction.

    private IServerSettings _settings => settingsProvider.GetSettings();

    private IMylistService mylistService => lazyMylistService.Value;

    private Dictionary<Guid, ReleaseProviderInfo> _releaseProviderInfos = [];

    // Maps IReleaseInfoProvider concrete type → job type, a job class of its own or the generic one
    private Dictionary<Type, Type> _providerJobTypes = [];

    private readonly Lock _lock = new();

    private bool _loaded;

    public bool AutoMatchEnabled { get; private set; }

    public event EventHandler<VideoReleaseSavedEventArgs>? ReleaseSaved;

    public event EventHandler<VideoReleaseDeletedEventArgs>? ReleaseDeleted;

    public event EventHandler<VideoReleaseSearchCompletedEventArgs>? SearchCompleted;

    public event EventHandler? ProvidersUpdated;

    #region Add Parts

    public void AddParts(IEnumerable<IReleaseInfoProvider> providers)
    {
        if (_loaded) return;
        _loaded = true;

        logger.LogInformation("Initializing service.");

        lock (_lock)
        {
            var config = configurationProvider.Load();
            var order = config.Priority;
            var enabled = config.Enabled;
            _releaseProviderInfos = providers
                .Select(provider =>
                {
                    var providerType = provider.GetType();
                    var pluginInfo = pluginManager.GetPluginInfo(providerType.Assembly)!;
                    var id = GetID(providerType, pluginInfo);
                    var isEnabled = enabled.TryGetValue(id, out var enabledValue) ? enabledValue : provider.Name is "AniDB";
                    var description = provider.Description?.CleanDescription() ?? string.Empty;
                    var configurationType = providerType.GetInterfaces()
                        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReleaseInfoProvider<>))
                        ?.GetGenericArguments()[0];
                    var configurationInfo = configurationType is null ? null : configurationService.GetConfigurationInfo(configurationType);
                    return new ReleaseProviderInfo()
                    {
                        ID = id,
                        Version = provider.Version,
                        Name = provider.Name,
                        Description = description,
                        Provider = provider,
                        ConfigurationInfo = configurationInfo,
                        PluginInfo = pluginInfo,
                        Enabled = isEnabled,
                        Priority = -1,
                    };
                })
                .OrderBy(p => order.IndexOf(p.ID) is -1)
                .ThenBy(p => order.IndexOf(p.ID))
                .ThenBy(p => p.ID)
                .Select((info, priority) => new ReleaseProviderInfo()
                {
                    ID = info.ID,
                    Version = info.Version,
                    Name = info.Name,
                    Description = info.Description,
                    Provider = info.Provider,
                    ConfigurationInfo = info.ConfigurationInfo,
                    PluginInfo = info.PluginInfo,
                    Enabled = info.Enabled,
                    Priority = priority,
                })
                .ToDictionary(info => info.ID);
            AutoMatchEnabled = _releaseProviderInfos.Values.Any(p => p.Enabled);
        }

        UpdateProviders(false);

        _providerJobTypes = ReleaseProviderJobs.GetJobTypesByProvider(jobTypeRegistry.JobTypes);

        logger.LogInformation("Loaded {ProviderCount} providers, {JobCount} provider job mappings.",
            _releaseProviderInfos.Count, _providerJobTypes.Count);
    }

    #endregion Add Parts

    #region Provider Info

    public IEnumerable<ReleaseProviderInfo> GetAvailableProviders(bool onlyEnabled = false)
        => _releaseProviderInfos.Values
            .Where(info => !onlyEnabled || info.Enabled)
            .OrderBy(info => info.Priority)
            // Create a copy so that we don't affect the original entries
            .Select(info => new ReleaseProviderInfo()
            {
                ID = info.ID,
                Version = info.Version,
                Name = info.Name,
                Description = info.Description,
                Provider = info.Provider,
                ConfigurationInfo = info.ConfigurationInfo,
                PluginInfo = info.PluginInfo,
                Enabled = info.Enabled,
                Priority = info.Priority,
            });

    public IReadOnlyList<ReleaseProviderInfo> GetProviderInfo(IPlugin plugin)
        => _releaseProviderInfos.Values
            .Where(info => info.PluginInfo.ID == plugin.ID)
            .OrderBy(info => info.Name)
            .ThenBy(info => info.ID)
            // Create a copy so that we don't affect the original entries
            .Select(info => new ReleaseProviderInfo()
            {
                ID = info.ID,
                Version = info.Version,
                Name = info.Name,
                Description = info.Description,
                Provider = info.Provider,
                ConfigurationInfo = info.ConfigurationInfo,
                PluginInfo = info.PluginInfo,
                Enabled = info.Enabled,
                Priority = info.Priority,
            })
            .ToList();

    public ReleaseProviderInfo GetProviderInfo(IReleaseInfoProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!_loaded)
            throw new InvalidOperationException("Providers have not been added yet.");

        return GetProviderInfo(GetID(provider.GetType()))
            ?? throw new ArgumentException($"Unregistered provider: '{provider.GetType().Name}'", nameof(provider));
    }

    public ReleaseProviderInfo GetProviderInfo<TProvider>() where TProvider : class, IReleaseInfoProvider
    {
        if (!_loaded)
            throw new InvalidOperationException("Providers have not been added yet.");

        return GetProviderInfo(GetID(typeof(TProvider)))
            ?? throw new ArgumentException($"Unregistered provider: '{typeof(TProvider).Name}'", nameof(TProvider));
    }

    public ReleaseProviderInfo? GetProviderInfo(Guid providerID)
        => _releaseProviderInfos?.TryGetValue(providerID, out var providerInfo) ?? false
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
                Enabled = providerInfo.Enabled,
                Priority = providerInfo.Priority,
            }
            : null;

    public void UpdateProviders(params ReleaseProviderInfo[] providers)
        => UpdateProviders(true, providers);

    private void UpdateProviders(bool fireEvent, params ReleaseProviderInfo[] providers)
    {
        if (!_loaded)
            return;

        var existingProviders = GetAvailableProviders().ToList();
        foreach (var providerInfo in providers)
        {
            var wantedIndex = providerInfo.Priority;
            var existingIndex = existingProviders.FindIndex(p => p.Provider == providerInfo.Provider);
            if (existingIndex is -1)
                continue;

            // Enable or disable provider.
            if (providerInfo.Enabled != existingProviders[existingIndex].Enabled)
                existingProviders[existingIndex].Enabled = providerInfo.Enabled;

            // Move index.
            if (wantedIndex != existingIndex)
            {
                var pI = existingProviders[existingIndex];
                existingProviders.RemoveAt(existingIndex);
                if (wantedIndex < 0)
                    existingProviders.Add(pI);
                else
                    existingProviders.Insert(wantedIndex, pI);
            }
        }

        var changed = false;
        var config = configurationProvider.Load();
        var priority = existingProviders.Select(pI => pI.ID).ToList();
        if (config.Priority.Count != priority.Count || config.Priority.Select((p, i) => (p, i)).Any(tuple => priority[tuple.i] != tuple.p))
        {
            config.Priority = priority;
            changed = true;
        }

        var enabled = existingProviders.OrderBy(p => p.ID).ToDictionary(p => p.ID, p => p.Enabled);
        if (config.Enabled.Count != enabled.Count || !config.Enabled.All((tuple) => enabled.TryGetValue(tuple.Key, out var value) && value == tuple.Value))
        {
            config.Enabled = enabled;
            changed = true;
        }

        if (changed)
        {
            lock (_lock)
            {
                _releaseProviderInfos = existingProviders
                    // Create a copy so that we don't affect the original entry
                    .Select(info => new ReleaseProviderInfo()
                    {
                        ID = info.ID,
                        Version = info.Version,
                        Name = info.Name,
                        Description = info.Description,
                        Provider = info.Provider,
                        ConfigurationInfo = info.ConfigurationInfo,
                        PluginInfo = info.PluginInfo,
                        Enabled = info.Enabled,
                        Priority = priority.IndexOf(info.ID),
                    })
                    .ToDictionary(info => info.ID);
                AutoMatchEnabled = _releaseProviderInfos.Values.Any(p => p.Enabled);
            }
            configurationProvider.Save(config);
            if (fireEvent)
                ProvidersUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    #endregion Provider Info

    #region Get Current Data

    public IReadOnlyList<string> GetStoredReleaseProviderNames()
        => GetProviderNames(releaseInfoRepository.GetAll());

    /// <summary>
    /// The names of the providers behind the stored releases, each once, sorted.
    /// </summary>
    /// <param name="releases">The stored releases.</param>
    /// <returns>The provider names.</returns>
    internal static IReadOnlyList<string> GetProviderNames(IEnumerable<StoredReleaseInfo> releases)
    {
        var hashSet = new HashSet<string>();
        foreach (var releaseInfo in releases)
            foreach (var providerName in releaseInfo.ProviderName.Split('+', StringSplitOptions.None | StringSplitOptions.RemoveEmptyEntries))
                hashSet.Add(providerName);

        return hashSet
            .Order()
            .ToList();
    }

    public IEnumerable<IReleaseInfo> GetAllReleases(IEnumerable<string>? releaseProviders = null)
    {
        var includeProviders = releaseProviders?
            .Where(x => x is { Length: > 1 } && x[0] is not '!')
            .ToList() ?? [];
        var excludeProviders = releaseProviders?
            .Where(x => x is { Length: > 1 } && x[0] is '!')
            .Select(x => x[1..])
            .ToList() ?? [];
        if (includeProviders.Count is 0 && excludeProviders.Count is 0)
            return releaseInfoRepository.GetAll();
        return releaseInfoRepository.GetAll()
            .Where(releaseInfo =>
            {
                if (excludeProviders.Count > 0 && excludeProviders.Any(providerName => releaseInfo.HasProviderName(providerName)))
                    return false;
                if (includeProviders.Count > 0 && includeProviders.Any(providerName => !releaseInfo.HasProviderName(providerName)))
                    return false;
                return true;
            });
    }

    public IReleaseInfo? GetCurrentReleaseForVideo(IVideo video)
        => releaseInfoRepository.GetByEd2kAndFileSize(video.ED2K, video.Size);

    public IReadOnlyList<IReleaseInfo> GetReleasesByURI(string releaseURI)
        => releaseInfoRepository.GetAllByReleaseURI(releaseURI);

    public IReleaseInfo? GetReleaseByHashAndSize(string ed2k, long fileSize)
        => releaseInfoRepository.GetByEd2kAndFileSize(ed2k, fileSize);

    public IReadOnlyList<IReleaseInfo> GetReleasesByMetadataID(MetadataGuid id)
        => releaseInfoRepository.GetByMetadataID(id);

    public IReadOnlyList<IVideo> GetVideosByMetadataID(MetadataGuid id)
        => releaseInfoRepository.GetByMetadataID(id)
            .DistinctBy(release => (release.ED2K, release.FileSize))
            .Select(release => videoRepository.GetByEd2kAndSize(release.ED2K, release.FileSize))
            .WhereNotNull()
            .ToList<IVideo>();

    public IReadOnlyList<IMetadataVideoCrossReference> GetMetadataVideoCrossReferences(MetadataGuid id)
        => releaseInfoRepository.GetByMetadataID(id).SelectMany(release => MetadataVideoCrossReference.For(release, id)).ToList();

    public IReadOnlyList<IMetadataVideoCrossReference> GetMetadataVideoCrossReferences(IVideo video)
        => releaseInfoRepository.GetByEd2kAndFileSize(video.ED2K, video.Size) is { } release ? MetadataVideoCrossReference.For(release).ToList() : [];

    public IVideo? GetVideoForRelease(IReleaseInfo release)
        => release is StoredReleaseInfo stored ? videoRepository.GetByEd2kAndSize(stored.ED2K, stored.FileSize) : null;

    public IReadOnlyList<IReleaseMatchAttempt> GetReleaseMatchAttemptsForVideo(IVideo video)
        => releaseInfoMatchAttemptRepository.GetByEd2kAndFileSize(video.ED2K, video.Size);


    #endregion Get Current Data

    #region Release Groups

    public IReadOnlyList<IReleaseGroup> GetReleaseGroups(IEnumerable<string>? sources = null, bool? isUsed = null)
    {
        var sourceSet = sources?.ToHashSet();
        return isUsed switch
        {
            true => releaseInfoRepository.GetUsedReleaseGroups(sourceSet),
            false => releaseInfoRepository.GetUnusedReleaseGroups(sourceSet),
            null => releaseInfoRepository.GetReleaseGroups(sourceSet),
        };
    }

    public IReleaseGroup? GetReleaseGroup(string source, string groupID)
        => releaseInfoRepository.GetByGroupAndProviderIDs(groupID, source).Select(release => ((IReleaseInfo)release).Group).WhereNotNull().FirstOrDefault();

    public IReadOnlyList<IReleaseInfo> GetReleasesByGroup(string source, string groupID)
        => releaseInfoRepository.GetByGroupAndProviderIDs(groupID, source);

    #endregion Release Groups

    #region Find Release

    public async Task ScheduleFindReleaseForVideo(IVideo video, bool force = false, bool skipEvents = false, bool relocateFiles = true, bool prioritize = false)
    {
        if (!AutoMatchEnabled)
        {
            if (relocateFiles)
                await relocationService.ScheduleAutoRelocationForVideo(video);
            return;
        }

        if (!force && releaseInfoRepository.GetByEd2kAndFileSize(video.ED2K, video.Size) is { } existingRelease)
        {
            if (relocateFiles)
                await relocationService.ScheduleAutoRelocationForVideo(video);
            return;
        }

        // Save the attempt now.
        var startedAt = DateTime.Now;
        var providers = GetAvailableProviders(onlyEnabled: true).ToList();
        var providerList = providers
            .Where(IsProviderQueueable)
            .DistinctBy(p => p.ID)
            .Select((provider, index) => new ReleaseProviderInfo()
            {
                ID = provider.ID,
                Version = provider.Version,
                Name = provider.Name,
                Description = provider.Description,
                Provider = provider.Provider,
                ConfigurationInfo = provider.ConfigurationInfo,
                PluginInfo = provider.PluginInfo,
                Enabled = true,
                Priority = index,
            })
            .ToList();
        if (providerList.Count is 0)
        {
            try
            {
                SearchCompleted?.Invoke(this, new()
                {
                    Video = video,
                    ReleaseInfo = null,
                    IsSaved = true,
                    IsAutomatic = true,
                    StartedAt = startedAt.FromLocalColumn(),
                    CompletedAt = startedAt.FromLocalColumn(),
                    Exception = null,
                    AttemptedProviders = providerList,
                    SelectedProvider = null,
                    IsCancelled = false,
                });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Got an error in a SearchCompleted event.");
            }
            if (providers.Count is 0)
                logger.LogTrace("No providers enabled during search for video. (Video={VideoID})", video.LocalID);
            return;
        }

        var matchAttempt = new StoredReleaseInfo_MatchAttempt()
        {
            ED2K = video.ED2K,
            FileSize = video.Size,
            AttemptStartedAt = startedAt,
            AttemptEndedAt = startedAt,
            AttemptedProviderNames = providerList.Select(p => p.Provider.Name).ToList(),
        };
        releaseInfoMatchAttemptRepository.Save(matchAttempt);

        var chain = schedulerFactory.CreateJobChain();
        foreach (var p in providerList)
        {
            chain.Then(_providerJobTypes[p.Provider.GetType()], j => SetProviderJobProps(
                j,
                video.LocalID,
                matchAttempt.StoredReleaseInfo_MatchAttemptID,
                skipEvents
            ));
        }

        chain.Then<FinalizeReleaseSearchJob>(c =>
        {
            c.VideoLocalID = video.LocalID;
            c.MatchAttemptID = matchAttempt.StoredReleaseInfo_MatchAttemptID;
            c.ShouldRelocate = relocateFiles;
        });

        await chain.EnqueueAfterCurrent();
    }

    public async Task<VideoReleaseSearchCompletedEventArgs> FireSearchCompleted(IVideo video, IReleaseMatchAttempt attempt, IReleaseInfo? releaseInfo = null, Exception? exception = null)
    {
        var wasDeleted = false;
        if (attempt.IsSuccessful)
        {
            // Run auto-management before any post-import actions so we know whether the
            // incoming file itself was identified as redundant and deleted.
            wasDeleted = await releaseAutoManagementService.Value.CheckAndAutoManage(video);
        }

        var allProviders = GetAvailableProviders()
            .DistinctBy(p => p.Name)
            .ToDictionary(p => p.Name);
        var providerList = attempt.AttemptedProviderNames
            .Where(allProviders.ContainsKey)
            .Select(p => allProviders[p])
            .Select((provider, index) => new ReleaseProviderInfo()
            {
                ID = provider.ID,
                Version = provider.Version,
                Name = provider.Name,
                Description = provider.Description,
                Provider = provider.Provider,
                ConfigurationInfo = provider.ConfigurationInfo,
                PluginInfo = provider.PluginInfo,
                Enabled = true,
                Priority = index,
            })
            .ToList();
        var selectedProvider = providerList
            .FirstOrDefault(p => p.ID == attempt.ProviderID);
        var eventArgs = new VideoReleaseSearchCompletedEventArgs()
        {
            Video = video,
            ReleaseInfo = releaseInfo,
            IsSaved = !wasDeleted,
            IsAutomatic = true,
            StartedAt = attempt.AttemptStartedAt.FromLocalColumn(),
            CompletedAt = attempt.AttemptEndedAt.FromLocalColumn(),
            Exception = exception,
            AttemptedProviders = providerList,
            SelectedProvider = selectedProvider,
            IsCancelled = wasDeleted,
        };
        try
        {
            SearchCompleted?.Invoke(this, eventArgs);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Got an error in a SearchCompleted event.");
        }

        return eventArgs;
    }

    /// <inheritdoc />
    public ProviderAvailability GetAvailability(ReleaseProviderInfo provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return ProviderAvailabilities.Get(
            provider.Name,
            provider.Provider.IsConfigured,
            provider.Provider.NotConfiguredReason,
            suspensionService.Value.GetHolding(provider.Provider.GetType()),
            provider.CanAutoMatch,
            provider.CannotAutoMatchReason
        );
    }

    // A search started now passes by a provider that is not configured, held
    // back by a suspension, or whose job type an acquisition filter blocks. A
    // hold set by hand on the queue does not count: the search runs here, not
    // through the queue.
    private bool IsProviderCurrentlyUsable(ReleaseProviderInfo provider)
        => IsProviderConfigured(provider) &&
            suspensionService.Value.GetHolding(provider.Provider.GetType()).Count is 0 &&
            (!_providerJobTypes.TryGetValue(provider.Provider.GetType(), out var jobType) || !schedulerFactory.IsJobTypeBlockedByFilters(jobType));

    // A provider without a job type, whose job's stored name is too long for
    // the queue, is never queued, nor is one that is not configured or only
    // answers searches a person starts. A suspended one is, and its job waits,
    // as one held by hand on the queue does.
    private bool IsProviderQueueable(ReleaseProviderInfo provider)
        => IsProviderConfigured(provider) &&
            CanProviderAutoMatch(provider) &&
            _providerJobTypes.TryGetValue(provider.Provider.GetType(), out var jobType) &&
            !schedulerFactory.IsJobTypeBlockedByFilters(jobType);

    private bool IsProviderConfigured(ReleaseProviderInfo provider)
    {
        if (provider.Provider.IsConfigured)
            return true;

        logger.LogTrace("Passing by release provider {ProviderName}, as it is not configured. (Provider={ProviderID})", provider.Name, provider.ID);
        return false;
    }

    private bool CanProviderAutoMatch(ReleaseProviderInfo provider)
    {
        if (provider.CanAutoMatch)
            return true;

        logger.LogTrace("Passing by release provider {ProviderName}, as it only answers searches a person starts. (Provider={ProviderID})", provider.Name, provider.ID);
        return false;
    }

    private static void SetProviderJobProps(IQueueJob job, int videoLocalID, int MatchAttemptID, bool skipEvents)
    {
        var type = job.GetType();
        type.GetProperty(nameof(ProcessReleaseProviderJob<>.VideoLocalID))?.SetValue(job, videoLocalID);
        type.GetProperty(nameof(ProcessReleaseProviderJob<>.MatchAttemptID))?.SetValue(job, MatchAttemptID);
        type.GetProperty(nameof(ProcessReleaseProviderJob<>.SkipEvents))?.SetValue(job, skipEvents);
    }


    public async Task<bool> TryScheduleRescanForVideo(IVideo video, IReleaseInfo existingRelease)
    {
        if (existingRelease.PreventRescan)
            return false;

        var allMatchAttempts = releaseInfoMatchAttemptRepository.GetByEd2kAndFileSize(video.ED2K, video.Size);
        var lastMatchAttempt = allMatchAttempts.MaxBy(m => m.AttemptEndedAt);
        var allProviders = GetAvailableProviders()
            .DistinctBy(p => p.Name)
            .ToDictionary(p => p.Name);

        // If for some bizarre reason we don't have any attempts, create one for the existing release.
        if (lastMatchAttempt is null)
        {
            var releaseProviderNames = existingRelease.ProviderName
                .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Except(["User"])
                .Distinct()
                .ToArray();
            var releaseProviders = releaseProviderNames
                .Where(allProviders.ContainsKey)
                .Select(p => allProviders[p]!)
                .ToArray();
            lastMatchAttempt = new StoredReleaseInfo_MatchAttempt
            {
                ED2K = video.ED2K,
                FileSize = video.Size,
                ProviderName = existingRelease.ProviderName,
                AttemptStartedAt = DateTime.UnixEpoch,
                AttemptEndedAt = DateTime.UnixEpoch,
                AttemptedProviderNames = releaseProviders.Select(p => p.Name).ToArray(),
            };
            releaseInfoMatchAttemptRepository.Save(lastMatchAttempt);
        }

        var now = DateTime.Now;
        var providerList = lastMatchAttempt.AttemptedProviderNames
            .Where(allProviders.ContainsKey)
            .Select(p => allProviders[p])
            .Where(providerInfo => _providerJobTypes.ContainsKey(providerInfo.Provider.GetType()))
            .Where(providerInfo => !(providerInfo.Provider.GetRescanDelay(existingRelease, lastMatchAttempt) is not { } delay || now < lastMatchAttempt.AttemptEndedAt + delay))
            .Select((provider, index) => new ReleaseProviderInfo()
            {
                ID = provider.ID,
                Version = provider.Version,
                Name = provider.Name,
                Description = provider.Description,
                Provider = provider.Provider,
                ConfigurationInfo = provider.ConfigurationInfo,
                PluginInfo = provider.PluginInfo,
                Enabled = true,
                Priority = index,
            })
            .ToList();
        if (providerList.Count is 0)
            return false;

        var matchAttempt = new StoredReleaseInfo_MatchAttempt()
        {
            ED2K = video.ED2K,
            FileSize = video.Size,
            AttemptedProviderNames = lastMatchAttempt.AttemptedProviderNames,
            AttemptStartedAt = now,
            AttemptEndedAt = now,
            AttemptCount = lastMatchAttempt.AttemptCount + 1,
        };
        releaseInfoMatchAttemptRepository.Save(matchAttempt);

        var chain = schedulerFactory.CreateJobChain();
        foreach (var p in providerList)
        {
            chain.Then(_providerJobTypes[p.Provider.GetType()], j => SetProviderJobProps(
                j,
                video.LocalID,
                matchAttempt.StoredReleaseInfo_MatchAttemptID,
                false
            ));
        }

        chain.Then<FinalizeReleaseSearchJob>(c =>
        {
            c.VideoLocalID = video.LocalID;
            c.MatchAttemptID = matchAttempt.StoredReleaseInfo_MatchAttemptID;
            c.ShouldRelocate = true;
        });

        // A plain enqueue, unlike the new-file path: this is called by a recurring sweep over many
        // videos, and jumping each rescan ahead of the queue would crowd out everything else.
        await chain.Enqueue();

        return true;
    }

    public async Task<IReleaseInfo?> FindReleaseForVideo(IVideo video, bool saveRelease = true, bool skipEvents = false, bool isAutomatic = true, CancellationToken cancellationToken = default)
         => await FindReleaseForVideo(video, GetAvailableProviders(onlyEnabled: true), saveRelease, skipEvents, isAutomatic, cancellationToken);

    public async Task<IReleaseInfo?> FindReleaseForVideo(IVideo video, IEnumerable<ReleaseProviderInfo> providers, bool saveRelease = false, bool skipEvents = false, bool isAutomatic = true, CancellationToken cancellationToken = default)
    {
        var startedAt = DateTime.Now;
        var completedAt = startedAt;
        var selectedProvider = (ReleaseProviderInfo?)null;
        var releaseInfo = (IReleaseInfo?)null;
        var exception = (Exception?)null;
        var span = ShokoTelemetry.StartSpan("release.search");
        var request = new ReleaseInfoContext()
        {
            Video = video,
            IsAutomatic = isAutomatic,
        };
        // Reconfigure the providers in case we got them "out of order" by the
        // user or another plugin. So we can trust the set priority/order later.
        var givenProviders = providers.ToList();
        var providerList = givenProviders
            .Where(provider => IsProviderCurrentlyUsable(provider) && (!isAutomatic || CanProviderAutoMatch(provider)))
            .DistinctBy(p => p.ID)
            .Select((provider, index) => new ReleaseProviderInfo()
            {
                ID = provider.ID,
                Version = provider.Version,
                Name = provider.Name,
                Description = provider.Description,
                Provider = provider.Provider,
                ConfigurationInfo = provider.ConfigurationInfo,
                PluginInfo = provider.PluginInfo,
                Enabled = true,
                Priority = index,
            })
            .ToList();
        var matchAttempt = new StoredReleaseInfo_MatchAttempt()
        {
            ED2K = video.ED2K,
            FileSize = video.Size,
            AttemptStartedAt = startedAt,
            AttemptEndedAt = startedAt,
            AttemptedProviderNames = providerList.Select(p => p.Provider.Name).ToList(),
        };
        try
        {
            if (providerList.Count == 0)
            {
                // Say why, since a caller naming providers gets the same empty answer as one with none enabled.
                if (givenProviders.Count is 0)
                    logger.LogTrace("No providers given or enabled during search for video. (Video={VideoID})", video.LocalID);
                else
                    logger.LogTrace(
                        "None of the {Count} providers given can search for video now: {Providers}. (Video={VideoID})",
                        givenProviders.Count,
                        givenProviders.Select(provider => !IsProviderCurrentlyUsable(provider)
                            ? $"{provider.Name} is unavailable"
                            : $"{provider.Name} cannot auto-match"),
                        video.LocalID
                    );
                return null;
            }

            // Save the attempt now.
            releaseInfoMatchAttemptRepository.Save(matchAttempt);

            (releaseInfo, selectedProvider) = await FileReleaseForVideoSequential(request, providerList, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            // If we didn't find a release then save the attempt now.
            if (releaseInfo is null)
                matchAttempt.AttemptEndedAt = DateTime.Now;

            matchAttempt.IsCompleted = true;
            matchAttempt.ProviderName = selectedProvider?.Name;
            matchAttempt.ProviderID = selectedProvider?.ID;
            releaseInfoMatchAttemptRepository.Save(matchAttempt);

            if (!saveRelease || releaseInfo is null)
                return releaseInfo;

            releaseInfo = await SaveReleaseForVideo(video, releaseInfo, matchAttempt, skipEvents);
            completedAt = matchAttempt.AttemptEndedAt;
            return releaseInfo;
        }
        // We're going to re-throw the exception, but we want to make sure we reset the release info and completion time
        // if something went wrong.
        catch (Exception ex)
        {
            releaseInfo = null;
            completedAt = DateTime.Now;
            exception = ex;

            matchAttempt.AttemptEndedAt = DateTime.Now;
            releaseInfoMatchAttemptRepository.Save(matchAttempt);
            throw;
        }
        finally
        {
            // First, since what follows here can throw and would leave the span open.
            ShokoTelemetry.FinishReleaseSearch(span, selectedProvider?.Name, releaseInfo is not null, exception);

            var videoDeleted = false;
            if (matchAttempt.IsSuccessful && saveRelease)
            {
                // Run auto-management before any post-import actions so we know whether the
                // incoming file itself was identified as redundant and deleted.
                videoDeleted = await releaseAutoManagementService.Value.CheckAndAutoManage(video);
            }

            var completedArgs = new VideoReleaseSearchCompletedEventArgs()
            {
                Video = video,
                ReleaseInfo = releaseInfo,
                IsSaved = saveRelease && !videoDeleted,
                IsAutomatic = isAutomatic,
                StartedAt = startedAt.FromLocalColumn(),
                CompletedAt = completedAt.FromLocalColumn(),
                Exception = exception,
                AttemptedProviders = providerList,
                SelectedProvider = selectedProvider,
                IsCancelled = videoDeleted,
            };
            // We don't want the search started/completed events to interrupt the search, so wrap them both in a try…catch block.
            try
            {
                SearchCompleted?.Invoke(this, completedArgs);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Got an error in a SearchCompleted event.");
            }
        }
    }

    private async Task<(IReleaseInfo?, ReleaseProviderInfo?)> FileReleaseForVideoSequential(ReleaseInfoContext request, IReadOnlyList<ReleaseProviderInfo> providers, CancellationToken cancellationToken)
    {
        // The first provider whose source could not be reached, thrown when no other provider matched.
        MetadataProviderUnavailableException? unavailable = null;
        for (var index = 0; index < providers.Count; index++)
        {
            var providerInfo = providers[index];
            logger.LogTrace("Trying to find release for video using provider {ProviderName}. (Video={VideoID}.Provider={ProviderID})", providerInfo.Provider.Name, request.Video.LocalID, providerInfo.ID);
            var provider = providerInfo.Provider;
            var startedAt = Stopwatch.GetTimestamp();

            // Stop waiting on a provider that gets suspended while it searches, such as AniDB once its UDP login
            // fails, when another provider is left to ask; the last provider is waited on as before.
            using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            void OnSuspensionChanged(object? sender, SuspensionChangedEventArgs e)
            {
                try
                {
                    if (!IsProviderCurrentlyUsable(providerInfo))
                        providerCancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The provider already finished.
                }
            }

            var canSkip = index < providers.Count - 1;
            if (canSkip)
                suspensionService.Value.SuspensionChanged += OnSuspensionChanged;

            ReleaseInfo? release;
            try
            {
                release = await provider.GetReleaseInfoForVideo(request, providerCancellation.Token);
                ShokoTelemetry.RecordReleaseSearch(provider.Name, startedAt, release is { CrossReferences.Count: > 0 });
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                ShokoTelemetry.RecordReleaseSearch(provider.Name, startedAt, false, failure);
                switch (DecideOnFailedProvider(failure, index, providers.Count, IsProviderCurrentlyUsable(providerInfo)))
                {
                    // A provider whose source cannot be reached for now is passed by, so the others still answer.
                    case FailedProviderOutcome.PassUnavailable:
                        logger.LogWarning("Skipping release provider {ProviderName}: its source cannot be reached for now, so the next provider is asked. (Video={VideoID}.Provider={ProviderID})", provider.Name, request.Video.LocalID, providerInfo.ID);
                        unavailable ??= (MetadataProviderUnavailableException)failure;
                        continue;

                    // A provider suspended by its own failure, such as AniDB once its UDP login fails, is skipped when
                    // more providers are left to ask, rather than failing the whole search.
                    case FailedProviderOutcome.Skip:
                        logger.LogWarning(failure, "Skipping release provider {ProviderName}: it was suspended while searching for the video, so the next provider is asked. (Video={VideoID}.Provider={ProviderID})", provider.Name, request.Video.LocalID, providerInfo.ID);
                        continue;

                    default:
                        throw new ReleaseProviderFailedException(providerInfo.ID, provider.Name, failure);
                }
            }
            finally
            {
                if (canSkip)
                    suspensionService.Value.SuspensionChanged -= OnSuspensionChanged;
            }

            // A provider that swallowed the cancellation and answered nothing was suspended too; the next one is asked.
            if (providerCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Skipping release provider {ProviderName}: it was suspended while searching for the video, so the next provider is asked. (Video={VideoID}.Provider={ProviderID})", provider.Name, request.Video.LocalID, providerInfo.ID);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (release is null || release.CrossReferences.Count < 1)
                continue;

            logger.LogTrace("Selected release for video using provider {ProviderName}. (Video={VideoID}.Provider={ProviderID})", providerInfo.Provider.Name, request.Video.LocalID, providerInfo.ID);
            return (new ReleaseInfoWithProvider(release, provider.Name), providerInfo);
        }

        // Nothing matched, but a source was out of reach: say so, as it may match once it is back, rather than
        // answering that no release exists.
        if (unavailable is not null)
            ExceptionDispatchInfo.Throw(unavailable);
        return default;
    }

    /// <summary>
    ///   What a search does with a provider that threw.
    /// </summary>
    internal enum FailedProviderOutcome
    {
        /// <summary>
        ///   The search fails.
        /// </summary>
        Fail,

        /// <summary>
        ///   The provider is skipped and the next one asked.
        /// </summary>
        Skip,

        /// <summary>
        ///   Its source cannot be reached: the provider is skipped, and if no
        ///   other provider matches, the search says so.
        /// </summary>
        PassUnavailable,
    }

    /// <summary>
    ///   Decides what a search does with a provider that threw: one whose
    ///   source cannot be reached is always passed by, and one no longer
    ///   usable is skipped when another provider is left to ask.
    /// </summary>
    /// <param name="failure">What it threw.</param>
    /// <param name="index">The provider's place in the search.</param>
    /// <param name="count">How many providers the search asks.</param>
    /// <param name="isStillUsable">Whether the provider is still usable after failing.</param>
    /// <returns>What to do.</returns>
    internal static FailedProviderOutcome DecideOnFailedProvider(Exception failure, int index, int count, bool isStillUsable)
        => failure is MetadataProviderUnavailableException
            ? FailedProviderOutcome.PassUnavailable
            : ShouldSkipFailedProvider(index, count, isStillUsable) ? FailedProviderOutcome.Skip : FailedProviderOutcome.Fail;

    /// <summary>
    ///   Whether a search goes on past a provider that failed: only when it is
    ///   no longer usable, suspended or held by its own failure, and another
    ///   provider is left to ask. Otherwise the failure fails the search.
    /// </summary>
    /// <param name="index">The provider's place in the search.</param>
    /// <param name="count">How many providers the search asks.</param>
    /// <param name="isStillUsable">Whether the provider is still usable after failing.</param>
    /// <returns><c>true</c> to skip it.</returns>
    internal static bool ShouldSkipFailedProvider(int index, int count, bool isStillUsable)
        => !isStillUsable && index < count - 1;

    #endregion Find Release

    #region Save Release

    public Task<IReleaseInfo> SaveReleaseForVideo(IVideo video, ReleaseInfo release, string providerName = "User", bool skipEvents = false)
        => SaveReleaseForVideo(video, new ReleaseInfoWithProvider(release, providerName), skipEvents);

    public Task<IReleaseInfo> SaveReleaseForVideo(IVideo video, IReleaseInfo release, bool skipEvents = false)
        => SaveReleaseForVideo(video, release, new StoredReleaseInfo_MatchAttempt()
        {
            ProviderName = release.ProviderName,
            EmbeddedAttemptProviderNames = release.ProviderName,
            AttemptStartedAt = DateTime.Now,
            AttemptEndedAt = DateTime.Now,
            ED2K = video.ED2K,
            FileSize = video.Size,
        }, skipEvents, autoManagement: true);

    internal async Task<IReleaseInfo> SaveReleaseForVideo(IVideo video, IReleaseInfo release, StoredReleaseInfo_MatchAttempt matchAttempt, bool skipEvents = false, bool autoManagement = false)
    {
        if (release.CrossReferences.Count < 1)
            throw new InvalidOperationException("Release must have at least one valid cross reference.");


        // Convert back to IReleaseInfo so StoredReleaseInfo can consume it.
        var preparedRelease = release as ReleaseInfoWithProvider ?? new ReleaseInfoWithProvider(release);
        var releaseInfo = new StoredReleaseInfo(video, preparedRelease);

        // A manual link is final, so no provider rescans it on its own.
        if (releaseInfo.HasProviderName("User"))
            releaseInfo.PreventRescan = true;

        var legacyXrefs = await CheckCrossReferencesAsync(video, preparedRelease, releaseInfo);

        var missingAnidbReleaseGroupId = await CheckReleaseGroupAsync(releaseInfo);

        // Ensure we don't have an empty list of hashes.
        if (releaseInfo.Hashes is { } hashes)
        {
            hashes = hashes.Where(h => !string.IsNullOrEmpty(h.Value) && !string.IsNullOrEmpty(h.Type)).ToList();
            releaseInfo.Hashes = hashes.Count < 1 ? null : hashes;
        }

        var lastImportedAt = (DateTime?)null;
        var releaseUriMatches = false;
        if (releaseInfoRepository.GetByEd2kAndFileSize(video.ED2K, video.Size) is { } existingRelease)
        {
            // If the new release info is **EXACTLY** the same as the existing one, then just return the existing one.
            if (existingRelease == releaseInfo)
            {
                matchAttempt.AttemptEndedAt = DateTime.Now;
                matchAttempt.IsCompleted = matchAttempt.IsCompleted || !release.DeferToNext;
                existingRelease.DeferToNext = release.DeferToNext;
                releaseInfoRepository.Save(existingRelease);
                releaseInfoMatchAttemptRepository.Save(matchAttempt);
                await RestoreLinkRows(existingRelease, video);
                return existingRelease;
            }

            releaseUriMatches = string.Equals(existingRelease.ReleaseURI, releaseInfo.ReleaseURI);

            // Re-use the last imported at date if the release URI matches between the old and new release.
            if (releaseUriMatches && video is VideoLocal vl0 && vl0.DateTimeImported is not null)
                lastImportedAt = vl0.DateTimeImported;

            await ClearReleaseForVideo(video, existingRelease, skipEvents: skipEvents, preparedRelease);
        }

        // Make sure the revision is valid.
        if (releaseInfo.Version < 1)
            releaseInfo.Version = 1;

        releaseInfo.LastUpdatedAt = DateTime.Now;
        releaseInfo.DeferToNext = release.DeferToNext;
        matchAttempt.AttemptEndedAt = releaseInfo.LastUpdatedAt;
        matchAttempt.IsCompleted = matchAttempt.IsCompleted || !releaseInfo.DeferToNext;
        releaseInfoRepository.Save(releaseInfo);
        releaseInfoMatchAttemptRepository.Save(matchAttempt);
        xrefRepository.Save(legacyXrefs);

        // Mark the video as imported if needed.
        if (video is VideoLocal videoLocal && videoLocal.DateTimeImported is null)
        {
            videoLocal.DateTimeImported = lastImportedAt ?? DateTime.Now;
            videoRepository.Save(videoLocal);
        }

        // Schedule the release group to be fetched if needed.
        if (missingAnidbReleaseGroupId is not null)
            await schedulerFactory.RunAfterCurrent<GetAniDBReleaseGroupJob>(c => c.GroupID = missingAnidbReleaseGroupId.Value);

        // Schedule AniDB refresh and supplementary metadata for all referenced anime.
        try
        {
            await animeMetadataOrchestrator.ScheduleForXrefs(legacyXrefs);
            await animeMetadataOrchestrator.ScheduleForCrossReferences(releaseInfo.CrossReferences);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Got an error scheduling metadata after release saved.");
        }

        // Refresh missing-episode/watched stats for the affected anime now that a file is linked.
        foreach (var animeId in legacyXrefs.Select(x => x.AnimeID).Distinct())
            await schedulerFactory.RunAfterCurrent<RefreshAnimeStatsJob>(c => c.AnimeID = animeId);

        SetWatchedStateIfNeeded(video, releaseInfo);

        // Sync to MyList if needed.
        if (!skipEvents && !releaseUriMatches && _settings.AniDb.MyList.AddFiles)
            await mylistService.ScheduleAddVideo(video);

        // Rename and/or move the physical file(s) if needed.
        await relocationService.ChainAutoRelocationForVideo(video).ConfigureAwait(false);

        try
        {
            // Dispatch the release saved event now.
            ReleaseSaved?.Invoke(null, new() { Video = video, ReleaseInfo = releaseInfo, Actor = ActorContext.CurrentActor });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Got an error in a ReleaseSaved event.");
        }

        // If auto-management is enabled and this release was saved outside a search, then run it now.
        if (autoManagement)
        {
            var wasDeleted = await releaseAutoManagementService.Value.CheckAndAutoManage(video);
        }

        return releaseInfo;
    }

    #region Save Release | Internals

    /// <summary>
    ///   Tidies the cross-references of a release, runs the validators over
    ///   them and keeps what they corrected, and builds the
    ///   <see cref="CrossRef_File_Episode"/> rows of the AniDB ones.
    /// </summary>
    /// <param name="video">The video the release is saved for.</param>
    /// <param name="release">The release as given.</param>
    /// <param name="releaseInfo">The release to save, whose cross-references are replaced.</param>
    /// <param name="cancellationToken">Cancels the validation.</param>
    /// <returns>The rows for the AniDB cross-references.</returns>
    /// <exception cref="ReleaseValidationException">The validators refused the release.</exception>
    private async Task<List<CrossRef_File_Episode>> CheckCrossReferencesAsync(IVideo video, IReleaseInfo release, StoredReleaseInfo releaseInfo, CancellationToken cancellationToken = default)
    {
        var tidied = releaseInfo.CrossReferences
            .Select(IReleaseVideoCrossReference (crossReference) =>
            {
                var xref = new EmbeddedCrossReference(crossReference);

                // The percentage range must be between 0 and 100.
                xref.PercentageStart = Math.Clamp(xref.PercentageStart, 0, 100);
                xref.PercentageEnd = Math.Clamp(xref.PercentageEnd, 0, 100);

                // Reverse the percentage range if it is backwards.
                if (xref.PercentageEnd < xref.PercentageStart)
                    (xref.PercentageEnd, xref.PercentageStart) = (xref.PercentageStart, xref.PercentageEnd);

                // A zero-length range covers nothing, so correct it to cover the whole episode.
                if (xref.PercentageEnd == xref.PercentageStart)
                    (xref.PercentageStart, xref.PercentageEnd) = (0, 100);

                return xref;
            })
            .ToList();
        var validated = await crossReferenceValidators.Validate(video, release, tidied, cancellationToken);

        var embeddedXrefs = new List<EmbeddedCrossReference>();
        var groups = validated
            .Select(xref => new EmbeddedCrossReference(xref))
            .GroupBy(xref => xref.AnidbEpisodeID is > 0 and var episodeID ? $"anidb:{episodeID}" : string.Join(' ', xref.IDs.Order()));
        foreach (var xrefGroup in groups)
        {
            var xrefList = xrefGroup.ToList();

            // A provider may list the same episode both as the base episode and as a related
            // episode. That's allowed, and the related entry overrides the base entry's range,
            // so drop the full-range entries whenever a narrower range exists for the episode.
            if (
                xrefList.Count > 1 &&
                xrefList.Any(xref => xref is { PercentageStart: 0, PercentageEnd: 100 }) &&
                xrefList.Any(xref => xref is not { PercentageStart: 0, PercentageEnd: 100 })
            )
                xrefList.RemoveAll(xref => xref is { PercentageStart: 0, PercentageEnd: 100 });

            // Entries that overlap exactly collapse into one. This is the same override as above,
            // for when the base and related entries happen to share a range.
            foreach (var xref in xrefList.DistinctBy(xref => (xref.PercentageStart, xref.PercentageEnd)))
                embeddedXrefs.Add(xref);
        }

        releaseInfo.CrossReferences = embeddedXrefs;
        return BuildLegacyCrossReferences(video, embeddedXrefs);
    }

    /// <summary>
    ///   Builds the <see cref="CrossRef_File_Episode"/> rows the AniDB-bound
    ///   views read, one for each AniDB cross-reference, in order.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="crossReferences">The release's cross-references, as stored.</param>
    /// <returns>The rows.</returns>
    private static List<CrossRef_File_Episode> BuildLegacyCrossReferences(IVideo video, IEnumerable<IReleaseVideoCrossReference> crossReferences)
    {
        var legacyXrefs = new List<CrossRef_File_Episode>();
        foreach (var xref in crossReferences)
        {
            if (xref.AnidbEpisodeID is not > 0)
                continue;

            legacyXrefs.Add(new()
            {
                Hash = video.ED2K,
                AnimeID = xref.AnidbAnimeID ?? 0,
                EpisodeID = xref.AnidbEpisodeID,
                Percentage = xref.PercentageEnd - xref.PercentageStart,
                EpisodeOrder = legacyXrefs.Count,
                FileSize = video.Size,
            });
        }

        return legacyXrefs;
    }

    /// <summary>
    ///   Asks the validators again about a stored release, to fill in what its
    ///   cross-references lack, such as the series of an episode, and saves
    ///   their corrections, with its AniDB link rows rebuilt to match. Nothing
    ///   refuses the release: a step that would is logged and left out.
    /// </summary>
    /// <param name="releaseInfo">The stored release.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <returns><c>true</c> when a validator corrected it.</returns>
    internal async Task<bool> HealRelease(StoredReleaseInfo releaseInfo, CancellationToken cancellationToken = default)
    {
        if (videoRepository.GetByEd2kAndSize(releaseInfo.ED2K, releaseInfo.FileSize) is not { } video)
            return false;

        IReadOnlyList<IReleaseVideoCrossReference> stored = releaseInfo.CrossReferences;
        var healed = (await crossReferenceValidators.Validate(video, releaseInfo, stored, cancellationToken, heal: true).ConfigureAwait(false))
            .Select(xref => new EmbeddedCrossReference(xref))
            .ToList();
        if (healed.Count == stored.Count && healed.Zip(stored).All(pair =>
            pair.First.PercentageStart == pair.Second.PercentageStart &&
            pair.First.PercentageEnd == pair.Second.PercentageEnd &&
            pair.First.IDs.SequenceEqual(pair.Second.IDs)))
            return false;

        var legacyXrefs = BuildLegacyCrossReferences(video, healed);
        var oldXrefs = xrefRepository.GetByEd2k(releaseInfo.ED2K).Where(xref => xref.FileSize == releaseInfo.FileSize).ToList();
        releaseInfo.CrossReferences = healed;
        releaseInfoRepository.Save(releaseInfo);
        xrefRepository.Delete(oldXrefs);
        xrefRepository.Save(legacyXrefs);
        logger.LogInformation("Healed the cross-references of the release of video {Video}.", video.VideoLocalID);
        return true;
    }

    /// <summary>
    ///   Rebuilds the AniDB link rows of a stored release when any is missing,
    ///   and queues the metadata and stats they need. Without its rows the
    ///   video is recognized but linked to nothing.
    /// </summary>
    /// <param name="releaseInfo">The stored release.</param>
    /// <param name="video">Its video, looked up when not given.</param>
    /// <returns><c>true</c> when rows were restored.</returns>
    internal async Task<bool> RestoreLinkRows(StoredReleaseInfo releaseInfo, IVideo? video = null)
    {
        var rows = xrefRepository.GetByEd2k(releaseInfo.ED2K).Where(xref => xref.FileSize == releaseInfo.FileSize).ToList();
        if (!VideoLocal.LacksLinkRows(rows, releaseInfo.CrossReferences))
            return false;

        video ??= videoRepository.GetByEd2kAndSize(releaseInfo.ED2K, releaseInfo.FileSize);
        if (video is null)
            return false;

        var legacyXrefs = BuildLegacyCrossReferences(video, releaseInfo.CrossReferences);
        xrefRepository.Delete(rows);
        xrefRepository.Save(legacyXrefs);
        logger.LogInformation("Restored the missing AniDB links of the release of video {Video}.", video.LocalID);

        try
        {
            await animeMetadataOrchestrator.ScheduleForXrefs(legacyXrefs);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Got an error scheduling metadata after restoring the AniDB links of a release.");
        }

        foreach (var animeId in legacyXrefs.Select(x => x.AnimeID).Distinct())
            await schedulerFactory.RunAfterCurrent<RefreshAnimeStatsJob>(c => c.AnimeID = animeId);

        return true;
    }

    private async Task<int?> CheckReleaseGroupAsync(StoredReleaseInfo releaseInfo, CancellationToken cancellationToken = default)
    {
        if (
            string.IsNullOrWhiteSpace(releaseInfo.GroupID) ||
            string.IsNullOrWhiteSpace(releaseInfo.GroupSource)
        )
        {
            releaseInfo.GroupID = null;
            releaseInfo.GroupSource = null;
            releaseInfo.GroupName = null;
            releaseInfo.GroupShortName = null;
            return null;
        }

        // If it's not an AniDB group, then we've done all the checks we can.
        if (releaseInfo.GroupSource is not "AniDB")
            return null;

        // Allow the non-group names to exist as long as the ID is set to "0".
        if (
            releaseInfo.GroupID is "0" &&
            !GetAniDBReleaseGroupJob.InvalidReleaseGroupNames.Contains(releaseInfo.GroupName) &&
            !GetAniDBReleaseGroupJob.InvalidReleaseGroupNames.Contains(releaseInfo.GroupShortName) &&
            !string.IsNullOrWhiteSpace(releaseInfo.GroupName) &&
            !string.IsNullOrEmpty(releaseInfo.GroupShortName)
        )
            return null;

        // Remove the group info if we can't parse a numeric group ID, or if less than 1.
        if (!int.TryParse(releaseInfo.GroupID, out var groupID) || groupID < 1)
        {
            releaseInfo.GroupID = null;
            releaseInfo.GroupSource = null;
            releaseInfo.GroupName = null;
            releaseInfo.GroupShortName = null;
            return null;
        }

        // If releaseInfo is defined and hasn't short circuited, use the provided information.
        if (releaseInfo.GroupID is not null && releaseInfo.GroupName is not null)
        {
            // Handle the one group on AniDB which has GroupShortName = ''
            if (string.IsNullOrWhiteSpace(releaseInfo.GroupShortName))
            {
                releaseInfo.GroupShortName = releaseInfo.GroupName;
            }
            return null;
        }

        // If we have an existing release from the group with valid names, use that.
        var existingReleasesForGroup = releaseInfoRepository.GetByGroupAndProviderIDs(releaseInfo.GroupID!, releaseInfo.GroupSource)
            .Where(rI => !string.IsNullOrEmpty(rI.GroupName) && !string.IsNullOrEmpty(rI.GroupShortName))
            .OrderByDescending(rI => rI.LastUpdatedAt)
            .ToList();
        if (existingReleasesForGroup.Count > 0)
        {
            releaseInfo.GroupName = existingReleasesForGroup[0].GroupName;
            releaseInfo.GroupShortName = existingReleasesForGroup[0].GroupShortName;
            return null;
        }

        // Otherwise try to fetch group info from AniDB.
        try
        {
            var response = await requestFactory
                .Create<RequestReleaseGroup>(r => r.ReleaseGroupID = groupID)
                .SendAsync(cancellationToken);
            if (response.Response is not null)
            {
                if (
                    !string.IsNullOrEmpty(response.Response.Name) &&
                    !string.IsNullOrEmpty(response.Response.ShortName) &&
                    !GetAniDBReleaseGroupJob.InvalidReleaseGroupNames.Contains(response.Response.Name) &&
                    !GetAniDBReleaseGroupJob.InvalidReleaseGroupNames.Contains(response.Response.ShortName)
                )
                {
                    releaseInfo.GroupName = response.Response.Name;
                    releaseInfo.GroupShortName = response.Response.ShortName;
                    return null;
                }
                else
                {
                    releaseInfo.GroupID = null;
                    releaseInfo.GroupSource = null;
                    releaseInfo.GroupName = null;
                    releaseInfo.GroupShortName = null;
                }
            }
            else
            {
                releaseInfo.GroupID = null;
                releaseInfo.GroupSource = null;
                releaseInfo.GroupName = null;
                releaseInfo.GroupShortName = null;
            }
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not get IReleaseGroup info from AniDB for {GroupID}!", groupID);

            releaseInfo.GroupName = null;
            releaseInfo.GroupShortName = null;

            return groupID;
        }
    }

    /// <summary>
    ///   The other videos of the episodes and movies a release links a video
    ///   to: those of each AniDB episode, and those a release links to the
    ///   same main episode or movie of another source.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="releaseInfo">Its release.</param>
    /// <returns>The other videos, each once.</returns>
    internal IReadOnlyList<IVideo> GetVideosOfTheSameEntries(IVideo video, IReleaseInfo releaseInfo)
        => releaseInfo.CrossReferences
            .SelectMany(xref => videoRepository.GetByAniDBEpisodeID(xref.AnidbEpisodeID))
            .WhereNotNull()
            .Cast<IVideo>()
            .Concat(releaseInfo.CrossReferences
                .Where(xref => !xref.IsAnidb && xref.MainID is { } main && (main.EntityType == MetadataEntityType.Episode || main.EntityType == MetadataEntityType.Movie))
                .SelectMany(xref => GetVideosByMetadataID(xref.MainID!)))
            .Where(other => other.ED2K != video.ED2K)
            .DistinctBy(other => other.ED2K)
            .ToList();

    private void SetWatchedStateIfNeeded(IVideo video, IReleaseInfo releaseInfo)
    {
        if (!_settings.Import.UseExistingFileWatchedStatus) return;

        var otherVideos = GetVideosOfTheSameEntries(video, releaseInfo);

        // The episode-level watched record outlives every file of the episode, so it
        // can still carry the watched state after the watched release was deleted.
        var episodes = releaseInfo.CrossReferences
            .Select(xref => animeEpisodeRepository.GetByAniDBEpisodeID(xref.AnidbEpisodeID))
            .WhereNotNull()
            .DistinctBy(a => a.AnimeEpisodeID)
            .ToList();

        if (otherVideos.Count == 0 && episodes.Count == 0)
            return;

        foreach (var user in userService.GetUsers())
        {
            // Never overwrite watched state the new file already has.
            if (userDataService.Value.GetVideoUserData(video, user)?.LastPlayedAt is not null)
                continue;

            var watchedVideo = otherVideos
                .FirstOrDefault(video => userDataService.Value.GetVideoUserData(video, user)?.LastPlayedAt is not null);
            if (watchedVideo is not null)
            {
                var watchedRecord = userDataService.Value.GetVideoUserData(watchedVideo, user)!;
                userDataService.Value.ImportVideoUserData(video, user, new(watchedRecord), "Video", false);
                continue;
            }

            // No watched file is left, so fall back to the episode-level record of
            // any episode the incoming file maps to.
            var watchedEpisodeUser = episodes
                .SelectMany(episode => userDataService.Value.GetEpisodeUserDataForEpisode(episode))
                .Where(userData => userData.UserID == user.LocalID && userData.LastPlayedAt is not null)
                .OrderByDescending(userData => userData.LastPlayedAt)
                .FirstOrDefault();
            if (watchedEpisodeUser is null)
                continue;

            userDataService.Value.ImportVideoUserData(video, user, new()
            {
                PlaybackCount = watchedEpisodeUser.PlaybackCount,
                LastPlayedAt = watchedEpisodeUser.LastPlayedAt,
            }, "Video", false);
        }
    }

    #endregion Save Release | Internals

    #endregion Save Release

    #region Clear Release

    public async Task ClearReleaseForVideo(IVideo video, bool skipEvents = false)
    {
        if (releaseInfoRepository.GetByEd2kAndFileSize(video.ED2K, video.Size) is { } existingRelease)
            await ClearReleaseForVideo(video, existingRelease, skipEvents);
    }

    /// <inheritdoc />
    public async Task PurgeUsedReleases(
        IEnumerable<string>? providerNames = null,
        bool skipEvents = false,
        IProgress<decimal>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        var providerNameSet = providerNames?.ToHashSet();
        var releases = releaseInfoRepository.GetAll()
            .Select(release => videoRepository.GetByEd2kAndSize(release.ED2K, release.FileSize) is { } video ? (video, release) : (video: null, release))
            .Where(v => v.video is not null && (providerNameSet is null || providerNameSet.Contains(v.release.ProviderName)))
            .ToList();
        var items = new ItemProgress(progress, releases.Count);
        items.Report(0);
        foreach (var (video, release) in releases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ClearReleaseForVideo(video, release, skipEvents);
            items.Increment();
        }
    }

    /// <inheritdoc />
    public async Task PurgeUnusedReleases(
        IEnumerable<string>? providerNames = null,
        bool skipEvents = false,
        IProgress<decimal>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        var providerNameSet = providerNames?.ToHashSet();
        var releases = releaseInfoRepository.GetAll()
            .Where(v => videoRepository.GetByEd2kAndSize(v.ED2K, v.FileSize) is null)
            .Where(release => providerNameSet is null || providerNameSet.Contains(release.ProviderName))
            .ToList();
        var items = new ItemProgress(progress, releases.Count);
        items.Report(0);
        foreach (var release in releases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ClearReleaseForVideo(null, release, skipEvents);
            items.Increment();
        }
    }

    public async Task RemoveRelease(IReleaseInfo releaseInfo, bool skipEvents = false)
    {
        if (releaseInfo is not StoredReleaseInfo storedReleaseInfo)
            return;

        var video = videoRepository.GetByEd2kAndSize(storedReleaseInfo.ED2K, storedReleaseInfo.FileSize);
        await ClearReleaseForVideo(video, storedReleaseInfo, skipEvents);
    }

    private async Task ClearReleaseForVideo(IVideo? video, StoredReleaseInfo releaseInfo, bool skipEvents = false, IReleaseInfo? newReleaseInfo = null)
    {
        // Mark the video as not imported if the video hasn't been deleted from the database,
        // because the clear method can still be called after the video has been deleted.
        if (video is VideoLocal videoLocal && videoRepository.GetByID(video.LocalID) is not null)
        {
            videoLocal.DateTimeImported = null;
            videoRepository.Save(videoLocal);
        }

        var xrefs = xrefRepository.GetByEd2k(releaseInfo.ED2K);
        xrefRepository.Delete(xrefs);

        releaseInfoRepository.Delete(releaseInfo);

        try
        {
            ReleaseDeleted?.Invoke(null, new() { Video = video, ReleaseInfo = releaseInfo, NewReleaseInfo = newReleaseInfo, Actor = ActorContext.CurrentActor });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Got an error in a ReleaseDeleted event.");
        }

        if (!skipEvents)
            await RemoveFromMylist(releaseInfo, newReleaseInfo);
    }

    private async Task RemoveFromMylist(StoredReleaseInfo releaseInfo, IReleaseInfo? replacingRelease = null)
    {
        if (_settings.AniDb.MyList.DeleteType is MylistDeleteType.DeleteLocalOnly)
        {
            logger.LogInformation("Keeping physical file and AniDB MyList entry, deleting from local DB: Hash: {Hash}", releaseInfo.ED2K);
            return;
        }

        // When replacing with the exact same AniDB file, the MyList entry stays.
        if (replacingRelease?.ReleaseURI is not null && replacingRelease.ReleaseURI == releaseInfo.ReleaseURI)
            return;

        if (HasDedicatedMylistEntry(releaseInfo))
        {
            await mylistService.ScheduleDisposeEntry(releaseInfo.ED2K, releaseInfo.FileSize);
            return;
        }

        foreach (var xref in releaseInfo.CrossReferences)
        {
            if (xref.AnidbAnimeID is not { } anidbAnimeId || anidbAnimeId is 0)
                continue;

            if (anidbEpisodeRepository.GetByEpisodeID(xref.AnidbEpisodeID) is not { } anidbEpisode)
                continue;

            // a generic entry covers the episode rather than this one file, so it
            // has to stay while another manually linked release still relies on it
            if (releaseInfoRepository.GetByAnidbEpisodeID(xref.AnidbEpisodeID).Any(other => other.StoredReleaseInfoID != releaseInfo.StoredReleaseInfoID && !HasDedicatedMylistEntry(other)))
            {
                logger.LogInformation(
                    "Keeping the generic AniDB MyList entry, another manually linked release still uses it: AnimeID: {AnimeID} Episode: {EpisodeType} {EpisodeNumber}",
                    anidbAnimeId, anidbEpisode.EpisodeType, anidbEpisode.EpisodeNumber);
                continue;
            }

            await mylistService.ScheduleDisposeEntry(anidbAnimeId, anidbEpisode.EpisodeType, anidbEpisode.EpisodeNumber);
        }
    }

    /// <summary>
    /// Whether the release has a MyList entry of its own, rather than relying on
    /// the generic entry shared by every manual link to the same episode.
    /// </summary>
    private static bool HasDedicatedMylistEntry(IReleaseInfo releaseInfo)
        => releaseInfo.ReleaseURI is { } releaseUri && releaseUri.StartsWith(AnidbReleaseProvider.ReleasePrefix);

    #endregion Clear Release

    #region ID Helpers

    private Guid GetID(Type providerType)
        => _loaded && pluginManager.GetPluginInfo(providerType.Assembly) is { } pluginInfo
            ? GetID(providerType, pluginInfo)
            : Guid.Empty;

    private static Guid GetID(Type type, LocalPluginInfo pluginInfo)
        => UuidUtility.GetV5($"ReleaseProvider={type.FullName!}", pluginInfo.ID);

    #endregion ID Helpers
}
