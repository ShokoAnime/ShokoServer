using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Exceptions;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Connectivity;
using Shoko.Abstractions.Connectivity.Services;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.FileSystem.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.Extensions;
using Shoko.Server.MediaInfo.Subtitles;
using Shoko.Server.Models.Release;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Plugin;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Server.Settings;
using Shoko.Server.Utilities;

#pragma warning disable CS0618
namespace Shoko.Server.Services;

public class VideoRelocationService(
    ILogger<VideoRelocationService> logger,
    IServiceProvider serviceProvider,
    IPluginManager pluginManager,
    ISettingsProvider settingsProvider,
    IQueueScheduler schedulerFactory,
    IConfigurationService configurationService,
    VideoLocal_PlaceRepository videoLocalPlace,
    StoredRelocationPresetRepository storedRelocationPresetRepository,
    FileNameHashRepository fileNameHash,
    ShokoManagedFolderRepository managedFolders,
    IFileSystem fileSystem,
    Lazy<ISuspensionService> suspensionService
) : IVideoRelocationService, IRelocationPresetManager
{
    private Dictionary<Guid, RelocationProviderInfo> _relocationProviderInfos = [];

    private VideoService? __videoLocalPlaceService;

    private VideoService _videoLocalPlaceService => __videoLocalPlaceService ??= (VideoService)serviceProvider.GetRequiredService<IVideoService>();

    // Shared by every relocation running at once, so it must take concurrent writes.
    private readonly ConcurrentDictionary<Type, MethodInfo?> _genericGetNewPaths = new();

    private readonly object _lock = new();

    private bool _loaded = false;

    #region Events

    /// <inheritdoc/>
    public event EventHandler? ProvidersUpdated;

    /// <inheritdoc/>
    public event EventHandler<RelocationPresetEventArgs>? PresetStored;

    public event EventHandler<RelocationPresetEventArgs>? PresetUpdated;

    public event EventHandler<RelocationPresetEventArgs>? PresetDeleted;

    public event EventHandler<VideoFileRelocatedEventArgs>? FileRelocated;

    #endregion

    #region Settings

    public bool RelocateOnImport
    {
        get => settingsProvider.GetSettings().Plugins.Renamer.RelocateOnImport;
    }

    public bool RenameOnImport
    {
        get => settingsProvider.GetSettings().Plugins.Renamer.RenameOnImport;
        set
        {
            if (settingsProvider.GetSettings().Plugins.Renamer.RenameOnImport != value)
            {
                settingsProvider.GetSettings().Plugins.Renamer.RenameOnImport = value;
                settingsProvider.SaveSettings();

                Task.Run(() => ProvidersUpdated?.Invoke(this, EventArgs.Empty));
            }
        }
    }

    public bool MoveOnImport
    {
        get => settingsProvider.GetSettings().Plugins.Renamer.MoveOnImport;
        set
        {
            if (settingsProvider.GetSettings().Plugins.Renamer.MoveOnImport != value)
            {
                settingsProvider.GetSettings().Plugins.Renamer.MoveOnImport = value;
                settingsProvider.SaveSettings();

                Task.Run(() => ProvidersUpdated?.Invoke(this, EventArgs.Empty));
            }
        }
    }

    public bool ReplaceSameVideoAtDestination
    {
        get => settingsProvider.GetSettings().Plugins.Renamer.ReplaceSameVideoAtDestination;
        set
        {
            if (settingsProvider.GetSettings().Plugins.Renamer.ReplaceSameVideoAtDestination != value)
            {
                settingsProvider.GetSettings().Plugins.Renamer.ReplaceSameVideoAtDestination = value;
                settingsProvider.SaveSettings();
            }
        }
    }

    public bool AllowRelocationInsideDestinationOnImport
    {
        get => settingsProvider.GetSettings().Plugins.Renamer.AllowRelocationInsideDestinationOnImport;
        set
        {
            if (settingsProvider.GetSettings().Plugins.Renamer.AllowRelocationInsideDestinationOnImport != value)
            {
                settingsProvider.GetSettings().Plugins.Renamer.AllowRelocationInsideDestinationOnImport = value;
                settingsProvider.SaveSettings();

                Task.Run(() => ProvidersUpdated?.Invoke(this, EventArgs.Empty));
            }
        }
    }

    #endregion

    #region Add Parts

    public void AddParts(IEnumerable<IRelocationProvider> providers)
    {
        if (_loaded) return;
        _loaded = true;

        logger.LogInformation("Initializing service.");

        lock (_lock)
        {
            _relocationProviderInfos = providers
                .Select(provider =>
                {
                    var providerType = provider.GetType();
                    var pluginInfo = pluginManager.GetPluginInfo(providerType.Assembly)!;
                    var id = GetID(providerType, pluginInfo);
                    var description = provider.Description?.CleanDescription() ?? string.Empty;
                    var configurationType = providerType.GetInterfaces()
                        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRelocationProvider<>))
                        ?.GetGenericArguments()[0];
                    var configurationInfo = configurationType is null ? null : configurationService.GetConfigurationInfo(configurationType);
                    return new RelocationProviderInfo()
                    {
                        ID = id,
                        Version = provider.Version,
                        Name = provider.Name,
                        Description = description,
                        Provider = provider,
                        ConfigurationInfo = configurationInfo,
                        PluginInfo = pluginInfo,
                    };
                })
                .OrderByDescending(info => typeof(CorePlugin) == info.PluginInfo.PluginType)
                .ThenBy(info => info.PluginInfo.Name)
                .ThenBy(info => info.Name)
                .ThenBy(info => info.ID)
                .Select((info, priority) => new RelocationProviderInfo()
                {
                    ID = info.ID,
                    Version = info.Version,
                    Name = info.Name,
                    Description = info.Description,
                    Provider = info.Provider,
                    ConfigurationInfo = info.ConfigurationInfo,
                    PluginInfo = info.PluginInfo,
                })
                .ToDictionary(info => info.ID);
        }

        logger.LogInformation("Loaded {ProviderCount} providers.", _relocationProviderInfos.Count);
    }

    #endregion Add Parts

    #region Providers

    public IEnumerable<RelocationProviderInfo> GetAvailableProviders()
        => _relocationProviderInfos.Values
            .OrderByDescending(info => typeof(CorePlugin) == info.PluginInfo.PluginType)
            .ThenBy(info => info.PluginInfo.Name)
            .ThenBy(info => info.Name)
            .ThenBy(info => info.ID);

    public IReadOnlyList<RelocationProviderInfo> GetProviderInfo(IPlugin plugin)
        => _relocationProviderInfos.Values
            .Where(info => info.PluginInfo.ID == plugin.ID)
            .OrderBy(info => info.Name)
            .ThenBy(info => info.ID)
            .ToList();

    public RelocationProviderInfo GetProviderInfo(IRelocationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!_loaded)
            throw new InvalidOperationException("Providers have not been added yet.");

        return GetProviderInfo(GetID(provider.GetType()))
            ?? throw new ArgumentException($"Unregistered provider: '{provider.GetType().Name}'", nameof(provider));
    }

    public RelocationProviderInfo GetProviderInfo<TProvider>() where TProvider : IRelocationProvider
    {
        if (!_loaded)
            throw new InvalidOperationException("Providers have not been added yet.");

        return GetProviderInfo(GetID(typeof(TProvider)))
            ?? throw new ArgumentException($"Unregistered provider: '{typeof(TProvider).Name}'", nameof(TProvider));
    }

    /// <inheritdoc />
    public ProviderAvailability GetAvailability(RelocationProviderInfo provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return ProviderAvailabilities.Get(
            provider.Name,
            provider.Provider.IsConfigured,
            provider.Provider.NotConfiguredReason,
            suspensionService.Value.GetHolding(provider.Provider.GetType())
        );
    }

    public RelocationProviderInfo? GetProviderInfo(Guid providerID)
        => _relocationProviderInfos?.TryGetValue(providerID, out var providerInfo) ?? false
            ? providerInfo
            : null;

    #endregion

    #region Presets

    public RelocationPresetInfo? GetDefaultPreset()
    {
        if (storedRelocationPresetRepository.GetDefault() is not { } preset)
            return null;

        var providerInfo = GetProviderInfo(preset.ProviderID);
        return new RelocationPresetInfo(this, configurationService, preset, providerInfo);
    }

    public IEnumerable<RelocationPresetInfo> GetStoredPresets(bool? available = null)
    {
        var presets = storedRelocationPresetRepository.GetAll()
            .Select(preset =>
            {
                var providerInfo = GetProviderInfo(preset.ProviderID);
                return new RelocationPresetInfo(this, configurationService, preset, providerInfo);
            });
        if (available is null) return presets;
        return presets.Where(p => p.ProviderInfo is not null == available.Value);
    }

    public IReadOnlyList<RelocationPresetInfo> GetStoredPresets(Guid providerID)
        => storedRelocationPresetRepository
            .GetByProviderID(providerID)
            .Select(preset =>
            {
                var providerInfo = GetProviderInfo(preset.ProviderID);
                return new RelocationPresetInfo(this, configurationService, preset, providerInfo);
            })
            .OrderBy(preset => preset.Name)
            .ThenBy(preset => preset.ID)
            .ToList();

    public IReadOnlyList<RelocationPresetInfo> GetStoredPresets(IRelocationProvider provider)
        => GetStoredPresets(GetID(provider.GetType()));

    public IReadOnlyList<RelocationPresetInfo> GetStoredPresets(IPlugin plugin)
        => GetProviderInfo(plugin)
            .SelectMany(info => GetStoredPresets(info.ID))
            .OrderBy(preset => preset.Name)
            .ThenBy(preset => preset.ID)
            .ToList();

    public RelocationPresetInfo? GetStoredPreset(Guid presetID)
    {
        if (storedRelocationPresetRepository.GetByPresetID(presetID) is not { } preset)
            return null;

        var providerInfo = GetProviderInfo(preset.ProviderID);
        return new RelocationPresetInfo(this, configurationService, preset, providerInfo);
    }

    public RelocationPresetInfo? GetStoredPreset(string? name)
    {
        if (storedRelocationPresetRepository.GetByName(name) is not { } preset)
            return null;

        var providerInfo = GetProviderInfo(preset.ProviderID);
        return new RelocationPresetInfo(this, configurationService, preset, providerInfo);
    }

    public RelocationPresetInfo StorePreset(IRelocationProvider provider, string name, IRelocationProviderConfiguration? configuration = null, bool setDefault = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrEmpty(name);
        name = FindNextAvailableName(name);

        byte[]? configurationAsBytes = null;
        var providerInfo = GetProviderInfo(provider);
        if (providerInfo.ConfigurationInfo is not null)
        {
            if (configuration is null)
                configuration = (IRelocationProviderConfiguration)configurationService.New(providerInfo.ConfigurationInfo);
            else if (configurationService.Validate(providerInfo.ConfigurationInfo, configuration) is { Count: > 0 } errors)
                throw new ConfigurationValidationException("save", providerInfo.ConfigurationInfo, errors);
            if (providerInfo.ConfigurationInfo.Type != configuration.GetType())
                throw new InvalidOperationException("Configuration is not supported by this provider.");
            configurationAsBytes = Encoding.UTF8.GetBytes(
                configurationService.Serialize(configuration)
            );
        }
        else if (configuration is not null)
        {
            throw new InvalidOperationException("Configuration is not supported by this provider.");
        }

        var preset = new StoredRelocationPreset()
        {
            ProviderID = providerInfo.ID,
            Name = name,
            Configuration = configurationAsBytes,
        };

        storedRelocationPresetRepository.Save(preset);

        if (setDefault || storedRelocationPresetRepository.GetAll().Count is 1)
        {
            var currentDefault = storedRelocationPresetRepository.GetDefault();
            if (currentDefault is not null)
            {
                currentDefault.IsDefault = false;
                storedRelocationPresetRepository.Save(currentDefault);
                RaisePresetUpdated(currentDefault);
            }

            preset.IsDefault = true;
            storedRelocationPresetRepository.Save(preset);

            Task.Run(() => ProvidersUpdated?.Invoke(this, EventArgs.Empty));
        }

        var presetInfo = new RelocationPresetInfo(this, configurationService, preset, providerInfo);

        Task.Run(() => PresetStored?.Invoke(this, new() { RelocationPreset = presetInfo }));

        return presetInfo;
    }

    public RelocationPresetInfo StorePreset<TConfig>(IRelocationProvider<TConfig> provider, string name, TConfig configuration, bool setDefault = false) where TConfig : IRelocationProviderConfiguration
        => StorePreset(provider, name, configuration, setDefault);

    public bool UpdatePreset(IStoredRelocationPreset preset)
    {
        if (storedRelocationPresetRepository.GetByPresetID(preset.ID) is not { } storedPreset)
            throw new InvalidOperationException("Stored preset does not exist in the database.");

        var updated = false;
        if (preset.Name != storedPreset.Name)
        {
            var name = FindNextAvailableName(preset.Name);
            storedPreset.Name = name;
            updated = true;
        }
        if (
            (storedPreset.Configuration is null && preset.Configuration is not null) ||
            (storedPreset.Configuration is not null && preset.Configuration is null) ||
            (storedPreset.Configuration is not null && preset.Configuration is not null && !storedPreset.Configuration.SequenceEqual(preset.Configuration))
        )
        {
            if (GetProviderInfo(storedPreset.ProviderID) is not { } providerInfo)
                throw new InvalidOperationException("Attempted to update the configuration for a preset with an unregistered provider.");

            if (providerInfo.ConfigurationInfo is { } configurationInfo)
            {
                if (preset.Configuration is null)
                    throw new InvalidOperationException("Cannot unset a configuration for a provider that does needs one.");

                var validationErrors = configurationService.Validate(configurationInfo, Encoding.UTF8.GetString(preset.Configuration));
                if (validationErrors.Count > 0)
                    throw new ConfigurationValidationException("save", configurationInfo, validationErrors);
            }
            else
            {
                if (preset.Configuration is not null)
                    throw new InvalidOperationException("Cannot set a configuration for a provider that does not support one.");
            }

            storedPreset.Configuration = preset.Configuration;
            updated = true;
        }

        if (updated)
            storedRelocationPresetRepository.Save(storedPreset);

        if (!storedPreset.IsDefault && (preset.IsDefault || storedRelocationPresetRepository.GetAll().Count is 1))
        {
            var currentDefault = storedRelocationPresetRepository.GetDefault();
            if (currentDefault is not null)
            {
                currentDefault.IsDefault = false;
                storedRelocationPresetRepository.Save(currentDefault);
                RaisePresetUpdated(currentDefault);
            }

            storedPreset.IsDefault = true;
            storedRelocationPresetRepository.Save(storedPreset);
            updated = true;

            Task.Run(() => ProvidersUpdated?.Invoke(this, EventArgs.Empty));
        }

        if (updated)
            RaisePresetUpdated(storedPreset);

        return updated;
    }

    private void RaisePresetUpdated(StoredRelocationPreset storedPreset)
        => Task.Run(() =>
        {
            var providerInfo = GetProviderInfo(storedPreset.ProviderID);
            PresetUpdated?.Invoke(this, new() { RelocationPreset = new RelocationPresetInfo(this, configurationService, storedPreset, providerInfo) });
        });

    public void DeletePreset(IStoredRelocationPreset preset)
    {
        if (storedRelocationPresetRepository.GetByPresetID(preset.ID) is not { } storedPreset)
            throw new InvalidOperationException("Stored preset does not exist in the database.");

        if (storedPreset.IsDefault)
            throw new InvalidOperationException("The default relocation preset cannot be deleted.");

        storedRelocationPresetRepository.Delete(storedPreset);

        Task.Run(() =>
        {
            var providerInfo = GetProviderInfo(storedPreset.ProviderID);
            PresetDeleted?.Invoke(this, new() { RelocationPreset = new RelocationPresetInfo(this, configurationService, storedPreset, providerInfo) });
        });
    }

    private string FindNextAvailableName(string name)
    {
        name = name.Trim();
        if (storedRelocationPresetRepository.GetByName(name) is null)
            return name;
        // Ensure the name is unique by appending "(copy)" or "(copy #X)"
        var index = 1;
        if (name.EndsWith(" (copy)", StringComparison.OrdinalIgnoreCase))
        {
            index = 2;
            name = name[..^7].Trim();
        }
        else if (Regex.Match(name, @" \(copy #(?<i>\d+)\)$") is { Success: true } match)
        {
            index = int.Parse(match.Groups["i"].Value) + 1;
            if (index is >= 100)
                index = 1;
            else
                name = name[..^match.Length].Trim();
        }

        var tempName = index is 1 ? $"{name} (copy)" : $"{name} (copy #{index})";
        while (storedRelocationPresetRepository.GetByName(tempName) is not null)
        {
            index++;
            if (index is >= 100)
            {
                name += " (copy #99)";
                index = 1;
            }
            tempName = index is 1 ? $"{name} (copy)" : $"{name} (copy #{index})";
        }
        return tempName;
    }

    #endregion

    #region Relocation Methods

    private enum DelayInUse
    {
        First = 750,
        Second = 3000,
        Third = 5000
    };

    public Task ScheduleAutoRelocationForVideo(IVideo video, bool prioritize = false)
        => AutoRelocationForVideoCore(video, prioritize, chainAfterCurrent: false, CancellationToken.None);

    public Task ChainAutoRelocationForVideo(IVideo video, CancellationToken cancellationToken = default)
        => AutoRelocationForVideoCore(video, prioritize: false, chainAfterCurrent: true, cancellationToken);

    public Task ScheduleAutoRelocationForVideoFile(IVideoFile file, bool prioritize = false)
        => AutoRelocationForVideoFileCore(file, prioritize, chainAfterCurrent: false, CancellationToken.None);

    public Task ChainAutoRelocationForVideoFile(IVideoFile file, CancellationToken cancellationToken = default)
        => AutoRelocationForVideoFileCore(file, prioritize: false, chainAfterCurrent: true, cancellationToken);

    private async Task AutoRelocationForVideoCore(IVideo video, bool prioritize, bool chainAfterCurrent, CancellationToken cancellationToken)
    {
        var fileName = video.Files is { Count: > 0 } files
            ? Path.GetFileName(files[0].RelativePath)
            : null;
        if (!RelocateOnImport)
        {
            logger.LogTrace("Auto-Relocation is disabled. Skipping relocation for video: {FileName} (Video={VideoID})", fileName, video.LocalID);
            return;
        }

        if (video.Files.DistinctBy(x => x.ManagedFolderID).All(x => x.TryGetManagedFolder() is not { DropFolderType: not DropFolderType.Excluded }))
        {
            logger.LogTrace("All files for video are not in a drop destination or source. Skipping relocation for video: {FileName} (Video={VideoID})", fileName, video.LocalID);
            return;
        }

        var availableProviders = GetAvailableProviders().ToList();
        if (availableProviders.Count == 0)
        {
            logger.LogTrace("No relocation providers available. Skipping relocation for video: {FileName} (Video={VideoID})", fileName, video.LocalID);
            return;
        }

        if (!availableProviders.Any(provider => CanHandle(provider, video)))
        {
            logger.LogTrace("File is {State} and no available renamer supports such files. Skipping relocation for video: {FileName} (Video={VideoID})", DescribeUnlinked(video), fileName, video.LocalID);
            return;
        }

        logger.LogTrace("Scheduling relocation for video: {FileName} (Video={VideoID})", fileName, video.LocalID);
        if (chainAfterCurrent)
            await schedulerFactory.RunAfterCurrent<RenameMoveFileJob>(b => b.VideoLocalID = video.LocalID, cancellationToken).ConfigureAwait(false);
        else
            await schedulerFactory.StartJob<RenameMoveFileJob>(b => b.VideoLocalID = video.LocalID, prioritize: prioritize, ct: cancellationToken).ConfigureAwait(false);
    }

    private async Task AutoRelocationForVideoFileCore(IVideoFile file, bool prioritize, bool chainAfterCurrent, CancellationToken cancellationToken)
    {
        var folder = file.TryGetManagedFolder();
        var locationPath = file.TryGetPath();
        if (string.IsNullOrEmpty(locationPath) || folder is null)
        {
            logger.LogTrace("Invalid path or managed folder. Skipping relocation for video file: {Path}. (Video={VideoID}, Location={LocationID})", locationPath, file.VideoID, file.ID);
            return;
        }

        if (!RelocateOnImport)
        {
            logger.LogTrace("Auto-Relocation is disabled. Skipping relocation for video file: {Path} (Video={VideoID}, Location={LocationID})", locationPath, file.VideoID, file.ID);
            return;
        }

        if (folder.DropFolderType is DropFolderType.Excluded)
        {
            logger.LogTrace("Not in a drop destination or source. Skipping relocation for video file: {Path}. (Video={VideoID}, Location={LocationID})", locationPath, file.VideoID, file.ID);
            return;
        }

        var availableProviders = GetAvailableProviders().ToList();
        if (availableProviders.Count == 0)
        {
            logger.LogTrace("No relocation providers available. Skipping relocation for video file: {Path}. (Video={VideoID}, Location={LocationID})", locationPath, file.VideoID, file.ID);
            return;
        }

        if (!availableProviders.Any(provider => CanHandle(provider, file.Video)))
        {
            logger.LogTrace("File is {State} and no available renamer supports such files. Skipping relocation for video file: {Path}. (Video={VideoID}, Location={LocationID})", DescribeUnlinked(file.Video), locationPath, file.VideoID, file.ID);
            return;
        }

        logger.LogTrace("Scheduling relocation for video file: {Path} (Video={VideoID}, Location={LocationID})", locationPath, file.VideoID, file.ID);
        if (chainAfterCurrent)
            await schedulerFactory.RunAfterCurrent<RenameMoveFileLocationJob>(b => (b.ManagedFolderID, b.RelativePath) = (file.ManagedFolderID, file.RelativePath), cancellationToken).ConfigureAwait(false);
        else
            await schedulerFactory.StartJob<RenameMoveFileLocationJob>(b => (b.ManagedFolderID, b.RelativePath) = (file.ManagedFolderID, file.RelativePath), prioritize: prioritize, ct: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Automatically relocates a file using the specified relocation request or
    /// default settings.
    /// </summary>
    /// <param name="file">The <see cref="VideoLocal_Place"/> to relocate.</param>
    /// <param name="request">The <see cref="AutoRelocateRequest"/> containing
    /// the details for the relocation operation, or null for default settings.</param>
    /// <returns>A <see cref="RelocationResult"/> representing the outcome of
    /// the relocation operation.</returns>
    public async Task<RelocationResponse> AutoRelocateFile(IVideoFile file, AutoRelocateRequest? request = null)
    {
        // Allows calling the method without any parameters.
        var settings = settingsProvider.GetSettings();
        // give defaults from the settings
        request ??= new()
        {
            Move = settings.Plugins.Renamer.MoveOnImport,
            Rename = settings.Plugins.Renamer.RenameOnImport,
            DeleteEmptyDirectories = settings.Plugins.Renamer.MoveOnImport,
            AllowRelocationInsideDestination = settings.Plugins.Renamer.AllowRelocationInsideDestinationOnImport,
            ReplaceSameVideoAtDestination = settings.Plugins.Renamer.ReplaceSameVideoAtDestination,
        };

        if (request is { Preview: true, Preset: null })
            return RelocationResponse.FromError("Cannot preview without a provided preset.");
        if (request is { Move: false, Rename: false })
            return RelocationResponse.FromError("Rename and Move are both set to false. Nothing to do.");

        // A location whose video is gone cannot be named; a scan of its folder repairs or removes it.
        if (file.Video is null)
            return RelocationResponse.FromError($"The video file location has no video: {file.TryGetPath() ?? file.RelativePath} ({file.ID})");

        // make sure we can find the file
        var previousLocation = file.TryGetPath();
        if (previousLocation is null || !fileSystem.FileExists(previousLocation))
            return RelocationResponse.FromError($"Could not find or access the file to move: {file.FileName} ({file.ID})");

        var retryPolicy = Policy
            .HandleResult<(RelocationResponse Response, bool ShouldRetry)>(a =>
            {
                if (!a.Response.Success)
                {
                    logger.LogError(a.Response.Error.Exception, "Error Renaming/Moving File: {Message}", a.Response.Error.Message);
                }
                return a.ShouldRetry;
            })
            .Or<Exception>(e =>
            {
                logger.LogError(e, "Error Renaming/Moving File");
                return false;
            })
            .WaitAndRetryAsync([
                TimeSpan.FromMilliseconds((int)DelayInUse.First),
                TimeSpan.FromMilliseconds((int)DelayInUse.Second),
                TimeSpan.FromMilliseconds((int)DelayInUse.Third),
            ]);

        // Attempt to relocate the file.
        var dropFolder = file.ManagedFolder;
        var oldRelativePath = file.RelativePath;
        var (relocationResult, _) = await retryPolicy.ExecuteAsync(() => AttemptToRelocateFile(file, request)).ConfigureAwait(false);
        if (!relocationResult.Success)
            return relocationResult;

        if (!request.Preview && !string.Equals(relocationResult.AbsolutePath, previousLocation, StringComparison.OrdinalIgnoreCase))
            DispatchFileRelocatedEvent(dropFolder, relocationResult.ManagedFolder, oldRelativePath, relocationResult.RelativePath, file);

        if (request.Preview)
            logger.LogTrace("Resolved to move from {PreviousPath} to {NextPath}.", previousLocation, relocationResult.AbsolutePath);
        else
            logger.LogTrace("Moved from {PreviousPath} to {NextPath}.", previousLocation, relocationResult.AbsolutePath);
        return relocationResult;
    }

    public async Task<RelocationResponse> DirectlyRelocateFile(IVideoFile file, DirectlyRelocateRequest request)
    {
        if (file.TryGetManagedFolder() is not { } dropFolder)
            return RelocationResponse.FromError($"Unable to find managed folder for file with ID {file.ID}.");

        var oldRelativePath = file.RelativePath;
        var previousLocation = Path.Join(dropFolder.Path, oldRelativePath);
        try
        {
            // Actually move it.
            var (result, _) = await InternalDirectlyRelocateFile(file, request).ConfigureAwait(false);
            if (!result.Success)
                return result;

            if (!string.Equals(result.AbsolutePath, previousLocation, StringComparison.OrdinalIgnoreCase))
                DispatchFileRelocatedEvent(dropFolder, result.ManagedFolder, oldRelativePath, result.RelativePath, file);

            logger.LogTrace("Moved from {PreviousPath} to {NextPath}.", previousLocation, result.AbsolutePath);
            return result;
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message;
            logger.LogError(ex, "An error occurred while trying to find a new file name for {FilePath}: {ErrorMessage}", previousLocation, errorMessage);
            return RelocationResponse.FromError($"An error occurred while trying to find a new file name for {previousLocation}: {errorMessage}", ex);
        }
    }

    #region Relocation Methods | Internal

    /// <summary>
    /// Renames a file using the specified rename request.
    /// </summary>
    /// <param name="place">The <see cref="VideoLocal_Place"/> to rename.</param>
    /// <param name="request">The <see cref="AutoRelocateRequest"/> containing the
    ///     details for the rename operation.</param>
    /// <returns>A <see cref="RelocationResult"/> representing the outcome of
    /// the rename operation.</returns>
    private async Task<(RelocationResponse Result, bool ShouldRetry)> AttemptToRelocateFile(IVideoFile place, AutoRelocateRequest request)
    {
        if (request.CancellationToken.IsCancellationRequested)
            return (RelocationResponse.FromError("Cancellation requested before relocation could begin."), false);

        // Just return the existing values if we're going to skip the operation.
        if (request is { Rename: false, Move: false })
            return (RelocationResponse.FromResult(place.ManagedFolder, place.RelativePath, false, false), false);

        // run the renamer and process the result
        RelocationResponse result;
        try
        {
            result = ProcessPreset(place, request.Preset, request.Move, request.Rename, request.AllowRelocationInsideDestination, request.CancellationToken);
        }
        catch (Exception ex)
        {
            return (RelocationResponse.FromError($"An error occurred while trying to find a new file location for {place.Path}: {ex.Message}", ex), false);
        }

        // Return early if we're only previewing or if it not a success.
        if (request.Preview || !result.Success)
            return (result, false);

        try
        {
            // Actually move it.
            return await InternalDirectlyRelocateFile(place, new()
            {
                CancellationToken = request.CancellationToken,
                DeleteEmptyDirectories = request.DeleteEmptyDirectories,
                AllowRelocationInsideDestination = request.AllowRelocationInsideDestination,
                ReplaceSameVideoAtDestination = request.ReplaceSameVideoAtDestination,
                ManagedFolder = result.ManagedFolder,
                RelativePath = result.RelativePath,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (RelocationResponse.FromError($"An error occurred while trying to find a new file location for {place.Path}: {ex.Message}", ex), false);
        }
    }

    internal RelocationResponse ProcessPreset(IVideoFile place, IRelocationPreset? preset = null, bool? move = null, bool? rename = null, bool? allowRelocationInsideDestination = null, CancellationToken? cancellationToken = null)
    {
        var presetManager = (IRelocationPresetManager)this;
        var relocationService = (IVideoRelocationService)this;
        var settings = settingsProvider.GetSettings();
        var shouldMove = move ?? settings.Plugins.Renamer.MoveOnImport;
        var shouldRename = rename ?? settings.Plugins.Renamer.RenameOnImport;
        var shouldAllowRelocationInsideDestination = allowRelocationInsideDestination ?? settings.Plugins.Renamer.AllowRelocationInsideDestinationOnImport;

        // Make sure the managed folder is reachable.
        var managedFolder = place.TryGetManagedFolder();
        if (managedFolder is null)
            return RelocationResponse.FromError($"Unable to find managed folder for file with ID {place.VideoID}.");

        // Don't relocate files not in a drop source or drop destination.
        if (managedFolder.DropFolderType is DropFolderType.Excluded)
            return RelocationResponse.FromError("Not relocating file as it is not in a drop source or drop destination.");

        // Or if it's in a drop destination not also marked as a drop source and relocating inside destinations is disabled.
        if (managedFolder.DropFolderType is DropFolderType.Destination && !shouldAllowRelocationInsideDestination)
            return RelocationResponse.FromError("Not relocating file because it's in a drop destination not also marked as a drop source and relocating inside destinations is disabled.");
        if (preset is null)
        {
            var defaultPreset = presetManager.GetDefaultPreset();
            if (defaultPreset is null)
                return RelocationResponse.FromError("No default renamer configured and no renamer config given.");

            preset = defaultPreset;
        }

        if (relocationService.GetProviderInfo(preset.ProviderID) is not { } providerInfo)
            return RelocationResponse.FromError($"No relocation provider with ID \"{preset.ProviderID}\" is unavailable or unknown.");

        if (relocationService.GetAvailability(providerInfo) is { IsAvailable: false } availability)
            return RelocationResponse.FromError(availability.Reason ?? $"{providerInfo.Name} cannot be used now.");

        var videoLocal = place.Video;
        var xrefs = videoLocal.CrossReferences;
        var episodes = xrefs
            .Select(x => x.ShokoEpisode)
            .WhereNotNull()
            .ToList();

        // We don't have all the data yet, so don't try to relocate yet if the provider doesn't support handling incomplete metadata.
        if (!providerInfo.SupportsIncompleteMetadata && videoLocal.IsInImportLimbo)
            return RelocationResponse.FromError("Not enough data to do renaming for the recognized file. An entry it is linked to has not been stored yet.");

        // Don't try to relocate an unrecognized file, or one linked only to other sources than AniDB, with a provider that doesn't support it.
        if (!CanHandle(providerInfo, videoLocal))
            return RelocationResponse.FromError(videoLocal.IsRecognized
                ? "Configured renamer does not support files linked only to other sources than AniDB, and the file is."
                : "Configured renamer does not support unrecognized files, and the file is unrecognized.");

        var anime = xrefs
            .DistinctBy(x => x.AnidbAnimeID)
            .Select(x => x.ShokoSeries)
            .WhereNotNull()
            .ToList();
        var groups = anime
            .DistinctBy(a => a.ParentGroupID)
            .Select(a => a.ParentGroup)
            .WhereNotNull()
            .ToList();
        var availableFolders = managedFolders.GetAll()
            .Cast<IManagedFolder>()
            .Where(a => a.DropFolderType != DropFolderType.Excluded)
            .ToList();
        var args = new RelocationContext
        {
            CancellationToken = cancellationToken ?? CancellationToken.None,
            Series = anime,
            File = place,
            Video = videoLocal,
            Episodes = episodes,
            Groups = groups,
            AvailableFolders = availableFolders,
            MoveEnabled = shouldMove,
            RenameEnabled = shouldRename,
        };
        if (providerInfo.ConfigurationInfo is { } configInfo)
        {
            if (preset.Configuration is null)
                return RelocationResponse.FromError("Preset is missing it's required configuration.");

            var instanceInterface = providerInfo.Provider.GetType().GetInterfaces().FirstOrDefault(a => a.IsGenericType && a.GetGenericTypeDefinition() == typeof(IRelocationProvider<>))!;
            var method = _genericGetNewPaths.GetOrAdd(instanceInterface, type => type.GetMethod(nameof(IRelocationProvider.GetPath), BindingFlags.Instance | BindingFlags.Public));
            if (method == null)
                return RelocationResponse.FromError($"Unable to find \"{nameof(IRelocationProvider.GetPath)}\" method on relocation provider \"{instanceInterface.FullName}\".");

            var config = configurationService.Deserialize(configInfo, Encoding.UTF8.GetString(preset.Configuration!));
            var argsType = typeof(RelocationContext<>).MakeGenericType(configInfo.Type);
            args = (RelocationContext)ActivatorUtilities.CreateInstance(ISystemService.StaticServices, argsType, args, config);

            return ConvertToResponse(place, ProcessPreset((r, a) => (RelocationResult)method.Invoke(r, [a])!, providerInfo.Provider, args, shouldRename, shouldMove), shouldMove, shouldRename);
        }

        return ConvertToResponse(place, ProcessPreset((r, a) => (r).GetPath(a), providerInfo.Provider, args, shouldRename, shouldMove), shouldMove, shouldRename);
    }

    /// <summary>
    /// Un-abstract the relocation result returned from the renamer, and convert it to something easier to work internally for us.
    /// </summary>
    /// <param name="file">Video file location.</param>
    /// <param name="response">Abstract result returned from the renamed.</param>
    /// <param name="shouldMove">Indicates that we should have moved.</param>
    /// <param name="shouldRename">Indicates that we should have renamed.</param>
    /// <returns>An non-abstract relocation result.</returns>
    private static RelocationResponse ConvertToResponse(IVideoFile file, RelocationResult response, bool shouldMove, bool shouldRename)
    {
        if (response.Error is not null)
            return RelocationResponse.FromError(response.Error);

        var newFolder = shouldMove && !response.SkipMove ? response.ManagedFolder! : file.ManagedFolder!;
        var newFileName = shouldRename && !response.SkipRename ? response.FileName! : file.FileName;
        var newRelativeDirectory = shouldMove && !response.SkipMove ? response.Path : Path.GetDirectoryName(file.RelativePath[1..]);
        var newRelativePath = newRelativeDirectory is { Length: > 0 } ? Path.Combine(newRelativeDirectory, newFileName) : newFileName;
        var newFullPath = Path.Join(newFolder.Path, newRelativePath);
        // TODO: Handle file-systems that are or aren't case sensitive.
        var renamed = shouldRename && !response.SkipRename && !string.Equals(file.FileName, newFileName, StringComparison.OrdinalIgnoreCase);
        var moved = shouldMove && !response.SkipMove && !string.Equals(Path.GetDirectoryName(file.Path), Path.GetDirectoryName(newFullPath), StringComparison.OrdinalIgnoreCase);
        return RelocationResponse.FromResult(
            newFolder,
            newRelativePath,
            moved,
            renamed
        );
    }

    /// <summary>
    /// This is called with reflection, so the signature must match the above
    /// </summary>
    /// <param name="func"></param>
    /// <param name="renamer"></param>
    /// <param name="context"></param>
    /// <param name="shouldRename"></param>
    /// <param name="shouldMove"></param>
    /// <returns></returns>
    private RelocationResult ProcessPreset(Func<IRelocationProvider, RelocationContext, RelocationResult> func, IRelocationProvider renamer, RelocationContext context, bool shouldRename,
        bool shouldMove)
    {
        try
        {
            // get filename from plugin
            var result = func(renamer, context);
            if (result.Error is not null) return result;

            // A provider that says it doesn't move or rename never decides that half, whether or not
            // it remembered to skip it.
            if (!renamer.SupportsMoving)
                result.SkipMove = true;
            if (!renamer.SupportsRenaming)
                result.SkipRename = true;

            context.CancellationToken.ThrowIfCancellationRequested();

            if (shouldRename && !result.SkipRename && (string.IsNullOrWhiteSpace(result.FileName) || result.FileName.StartsWith("*Error:")))
            {
                var errorMessage = !string.IsNullOrWhiteSpace(result.FileName)
                    ? result.FileName[7..].Trim()
                    : $"The renamer \"{renamer.GetType().Name}\" returned a null or empty value for the file name.";
                logger.LogError("An error occurred while trying to find a new file name for {FilePath}: {ErrorMessage}", context.File.Path, errorMessage);
                return new() { Error = new RelocationError(errorMessage) };
            }

            // Normalize file name.
            if (!string.IsNullOrEmpty(result.FileName))
            {
                // Move path from file name to path if it's provided in the file name and not as the Path.
                if (Path.GetDirectoryName(result.FileName) is { } dirName && string.IsNullOrEmpty(result.Path))
                    result.Path = dirName;

                // Ensure file name only contains a name and no path.
                result.FileName = Path.GetFileName(result.FileName).Trim();
            }

            // Replace alt separator with main separator.
            result.Path = result.Path?.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).Trim();

            // Ensure the path does not have a leading separator.
            if (!string.IsNullOrEmpty(result.Path) && result.Path[0] == Path.DirectorySeparatorChar)
                result.Path = result.Path[1..];

            if (shouldMove && !result.SkipMove && (result.ManagedFolder is null || result.Path is null || result.Path.StartsWith("*Error:")))
            {
                var errorMessage = !string.IsNullOrWhiteSpace(result.Path) && result.Path.StartsWith("*Error:")
                    ? result.Path[7..].Trim()
                    : $"The renamer \"{renamer.GetType().Name}\" could not find a valid destination.";
                logger.LogWarning("An error occurred while trying to find a destination for {FilePath}: {ErrorMessage}", context.File.Path, errorMessage);
                return new() { Error = new RelocationError(errorMessage) };
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return new RelocationResult
            {
                Error = new RelocationError($"Operation canceled by renamer {renamer.GetType().Name}.")
            };
        }
        catch (Exception e)
        {
            return new RelocationResult
            {
                Error = new RelocationError(e.Message, e)
            };
        }
    }

    /// <summary>
    /// Relocates a file directly to the specified location based on the given
    /// request.
    /// </summary>
    /// <param name="file">The <see cref="VideoLocal_Place"/> to relocate.</param>
    /// <param name="request">The <see cref="DirectlyRelocateRequest"/> containing
    /// the details for the relocation operation.</param>
    /// <returns>A <see cref="RelocationResult"/> representing the outcome of
    /// the relocation operation.</returns>
    private async Task<(RelocationResponse Response, bool ShouldRetry)> InternalDirectlyRelocateFile(IVideoFile file, DirectlyRelocateRequest request)
    {
        if (file is not VideoLocal_Place place)
            return (RelocationResponse.FromError(
                "Invalid request object."
            ), false);

        if (request.CancellationToken.IsCancellationRequested)
            return (RelocationResponse.FromError(
                "Cancellation requested before relocation could begin."
            ), false);

        if (request.ManagedFolder is null || string.IsNullOrWhiteSpace(request.RelativePath))
            return (RelocationResponse.FromError(
                "Invalid request object, managed folder, or relative path."
            ), false);

        if (place.VideoLocal is not { } video)
            return (RelocationResponse.FromError(
                "Could not find the associated video for the video file location."
            ), false);

        // Sanitize relative path and reject paths leading to outside the managed folder. Both sides
        // are fully resolved before comparing, as GetFullPath can add a drive letter on Windows and
        // normalize separators, which a raw folder path never matches against.
        var folderPath = Path.GetFullPath(request.ManagedFolder.Path);
        var fullPath = Path.GetFullPath(Path.Combine(folderPath, request.RelativePath));
        if (!fullPath.StartsWith(folderPath, StringComparison.OrdinalIgnoreCase))
            return (RelocationResponse.FromError(
                "The provided relative path leads outside the managed folder."
            ), false);

        var dropFolder = place.ManagedFolder;
        if (dropFolder is null)
            return (RelocationResponse.FromError(
                "Unable to find managed folder for the video file location."
            ), false);

        var oldRelativePath = place.RelativePath;
        // Resolved as the new path is, so the two compare: on Windows that adds the drive and the separators.
        var oldFullPath = string.IsNullOrEmpty(oldRelativePath) ? null : Path.GetFullPath(Path.Combine(dropFolder.Path, oldRelativePath));
        if (string.IsNullOrWhiteSpace(oldRelativePath) || string.IsNullOrWhiteSpace(oldFullPath))
            return (RelocationResponse.FromError(
                "Unable to resolve the full path for the video file location."
            ), false);

        // Don't relocate files not in a drop source or drop destination.
        if (dropFolder.DropFolderType is DropFolderType.Excluded)
            return (RelocationResponse.FromError(
                "Unable to relocate the video file as it is not in a drop source or drop destination."
            ), false);

        // Or if it's in a drop destination not also marked as a drop source and relocating inside destinations is disabled.
        if (dropFolder.DropFolderType is DropFolderType.Destination && !request.AllowRelocationInsideDestination)
            return (RelocationResponse.FromError(
                "Not relocating file because it's in a drop destination not also marked as a drop source and relocating inside destinations is disabled."
            ), false);

        // this can happen due to file locks, so retry in a while.
        if (!fileSystem.FileExists(oldFullPath))
            return (RelocationResponse.FromError(
                "Could not find or access the video file in the file system!"
            ), true);

        var newRelativePath = ApplyFolderCase(request.ManagedFolder, folderPath, Path.GetRelativePath(folderPath, fullPath));

        // Renaming a folder above the file carried its stored path along.
        if (!string.Equals(oldRelativePath, place.RelativePath, StringComparison.Ordinal))
        {
            oldRelativePath = place.RelativePath;
            oldFullPath = Path.GetFullPath(Path.Combine(dropFolder.Path, oldRelativePath));
        }

        var newFolderPath = Path.GetDirectoryName(newRelativePath);
        var newFullPath = Path.Combine(folderPath, newRelativePath);
        var newFileName = Path.GetFileName(newRelativePath);
        var renamed = !string.Equals(Path.GetFileName(oldRelativePath), newFileName, StringComparison.Ordinal);
        var moved = !string.Equals(Path.GetDirectoryName(oldFullPath), Path.GetDirectoryName(newFullPath), StringComparison.OrdinalIgnoreCase);

        var caseOnlyRename = false;

        // Check if we're attempting to move the file onto itself.
        if (string.Equals(newFullPath, oldFullPath, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(newFullPath, oldFullPath, StringComparison.Ordinal))
            {
                logger.LogTrace("Resolved to relocate {FilePath} onto itself. Nothing to do.", newFullPath);
                return (RelocationResponse.FromResult(request.ManagedFolder, newRelativePath), false);
            }

            // A valid rename on a case-sensitive file system, or the same file on a case-insensitive one.
            if (fileSystem.FileExists(newFullPath))
            {
                var oldUid = TryGetStatIdentity(oldFullPath);
                var newUid = TryGetStatIdentity(newFullPath);
                if (oldUid is null || newUid is null)
                {
                    logger.LogWarning(
                        "Resolved to relocate {OldFilePath} to {NewFilePath}, which only differs by case, but could not tell if they are the same file. Aborting.",
                        oldFullPath,
                        newFullPath
                    );
                    return (RelocationResponse.FromError(
                        "Resolved to relocate onto a path that only differs by case, and could not verify if it is the same file."
                    ), false);
                }

                if (oldUid == newUid)
                    caseOnlyRename = true;
                else
                    logger.LogWarning("Resolved to relocate {OldFilePath} over a different file at {NewFilePath}.", oldFullPath, newFullPath);
            }
        }

        // Check if the managed folder can accept the file.
        if (
            request.ManagedFolder.ID != place.ManagedFolderID &&
            request.ManagedFolder.AvailableFreeSpace is not -2 &&
            request.ManagedFolder.AvailableFreeSpace < video.FileSize
        )
            return (RelocationResponse.FromError(
                "The managed folder cannot accept the file due to insufficient space available!"
            ), false);

        var destFullTree = string.IsNullOrEmpty(newFolderPath)
            ? request.ManagedFolder.Path
            : Path.Combine(request.ManagedFolder.Path, newFolderPath);
        if (!fileSystem.DirectoryExists(destFullTree))
        {
            try
            {
                fileSystem.CreateDirectory(destFullTree);
            }
            catch (Exception ex)
            {
                return (RelocationResponse.FromError(
                    $"An unexpected error occurred while trying to create the new destination tree; {ex.Message}"
                , ex), false);
            }
        }

        var destVideoLocalPlace = videoLocalPlace.GetByRelativePathAndManagedFolderID(newRelativePath, request.ManagedFolder.ID);
        var relocatedFile = false;
        if (!caseOnlyRename && fileSystem.FileExists(newFullPath))
        {
            // A file with the same name exists at the destination.
            logger.LogTrace("A file already exists at the new location, checking it for duplicate…");
            var destVideoLocal = destVideoLocalPlace?.VideoLocal;
            if (destVideoLocalPlace is null || destVideoLocal is null)
                return (RelocationResponse.FromError(
                    "The existing file at the new location is not a known video file. Not moving."
                ), false);

            if (destVideoLocal.Hash == video.Hash)
            {
                if (!request.ReplaceSameVideoAtDestination)
                    return (RelocationResponse.FromError(
                        "Not moving video file as it already exists at the new location."
                    ), false);

                if (request.CancellationToken.IsCancellationRequested)
                    return (RelocationResponse.FromError(
                        "Cancellation requested before relocation took place."
                    ), false);

                // Links are never followed, and the copy already there stays. A symbolic link at the destination that
                // leads to this file is replaced by the file, so the file ends up there; anything else at the
                // destination, a symbolic link to it, a hard link of it or another copy of the video, makes this one
                // redundant, and it is removed once its size says it is the same file.
                var replaceLink = IsSymbolicLinkTo(fileSystem, newFullPath, oldFullPath);
                if (!replaceLink && !IsSameSize(fileSystem, oldFullPath, newFullPath, video.FileSize))
                    return (RelocationResponse.FromError(
                        "Not moving video file as a file of another size is at the new location, though it is the same video."
                    ), false);

                logger.LogInformation(
                    replaceLink ? "Replacing the symbolic link at {NextPath} with the file it leads to, {PreviousPath}." : "The same video is already at {NextPath}; removing {PreviousPath} instead of moving it.",
                    newFullPath,
                    oldFullPath
                );
                try
                {
                    if (replaceLink)
                    {
                        fileSystem.MoveFile(oldFullPath, newFullPath, overwrite: true);
                        SetLinuxPermissions(newFullPath);
                    }
                    else
                    {
                        fileSystem.DeleteFile(oldFullPath);
                    }
                }
                catch (Exception ex)
                {
                    return (RelocationResponse.FromError(
                        $"Unable to relocate video file! Error: {ex.Message}"
                    , ex), true);
                }

                place.IsKept |= destVideoLocalPlace.IsKept;
                await _videoLocalPlaceService.RemoveRecord(destVideoLocalPlace);
                place.ManagedFolderID = request.ManagedFolder.ID;
                place.RelativePath = newRelativePath;
                videoLocalPlace.Save(place);
                relocatedFile = true;
            }
            else
            {
                // Not a dupe, don't delete it
                logger.LogTrace("A different file already exists at the new location, checking it for version and group");
                if (destVideoLocal.ReleaseInfo is not { } destinationExistingReleaseInfo)
                    return (RelocationResponse.FromError(
                        "The existing file at the new location does not have release info. Not moving."
                    ), false);

                if (video.ReleaseInfo is not { } releaseInfo)
                    return (RelocationResponse.FromError(
                        "The file does not have release info. Not moving."
                    ), false);

                if (destinationExistingReleaseInfo.GroupID == releaseInfo.GroupID &&
                    destinationExistingReleaseInfo.GroupSource == releaseInfo.GroupSource &&
                    destinationExistingReleaseInfo.Version < releaseInfo.Version)
                {
                    if (request.CancellationToken.IsCancellationRequested)
                        return (RelocationResponse.FromError(
                            "Cancellation requested before relocation took place."
                        ), false);

                    // This is a V2 replacing a V1 with the same name.
                    // Normally we'd let the Multiple Files Utility handle it, but let's just delete the V1
                    logger.LogInformation("The existing file is a V1 from the same group. Replacing it.");

                    // Delete the destination
                    await _videoLocalPlaceService.RemoveRecordAndDeletePhysicalFile(destVideoLocalPlace);

                    // Move
                    logger.LogInformation("Moving file from {PreviousPath} to {NextPath}", oldFullPath, newFullPath);
                    try
                    {
                        fileSystem.MoveFile(oldFullPath, newFullPath);
                        SetLinuxPermissions(newFullPath);
                    }
                    catch (Exception ex)
                    {
                        return (RelocationResponse.FromError(
                            $"Unable to relocate video file! Error: {ex.Message}"
                        , ex), true);
                    }

                    place.ManagedFolderID = request.ManagedFolder.ID;
                    place.RelativePath = newRelativePath;
                    videoLocalPlace.Save(place);
                    relocatedFile = true;
                }
                else
                {
                    // Neither moved nor replaced; going on would move the subtitles and record the name as if it had been.
                    return (RelocationResponse.FromError(
                        "A different file that is not an older version from the same release group already exists at the new location. Not moving."
                    ), false);
                }
            }
        }
        else
        {
            if (request.CancellationToken.IsCancellationRequested)
                return (RelocationResponse.FromError(
                    "Cancellation requested before relocation took place."
                ), false);

            if (destVideoLocalPlace is not null && !caseOnlyRename)
            {
                logger.LogTrace("An entry already exists for the new location at {NewPath} but no physical file resides there. Removing the entry.", newFullPath);
                await _videoLocalPlaceService.RemoveRecord(destVideoLocalPlace);
            }

            // Move; a case-only rename goes through a temporary name in the file system service.
            logger.LogInformation("Moving file from {PreviousPath} to {NextPath}", oldFullPath, newFullPath);
            try
            {
                fileSystem.MoveFile(oldFullPath, newFullPath);
                SetLinuxPermissions(newFullPath);
            }
            catch (Exception ex)
            {
                return (RelocationResponse.FromError(
                    $"Unable to relocate video file! Error: {ex.Message}"
                , ex), true);
            }

            place.ManagedFolderID = request.ManagedFolder.ID;
            place.RelativePath = newRelativePath;
            videoLocalPlace.Save(place);
            relocatedFile = true;
        }

        if (renamed)
        {
            // Add a new or update an existing lookup entry.
            var existingEntries = fileNameHash.GetByHash(video.Hash);
            if (!existingEntries.Any(a => a.FileName.Equals(newFileName)))
            {
                var hash = fileNameHash.GetByFileNameAndSize(newFileName, video.FileSize).FirstOrDefault() ??
                    new() { FileName = newFileName, FileSize = video.FileSize };
                hash.DateTimeUpdated = DateTime.Now;
                hash.Hash = video.Hash;
                fileNameHash.Save(hash);
            }
        }

        // Move the external subtitles.
        MoveExternalSubtitles(newFullPath, oldFullPath);

        if (relocatedFile && request.DeleteEmptyDirectories)
            _videoLocalPlaceService.RecursiveDeleteEmptyDirectories(Path.GetDirectoryName(oldFullPath), dropFolder.Path);

        return (RelocationResponse.FromResult(request.ManagedFolder, newRelativePath, moved, renamed), false);
    }

    /// <summary>
    ///   Gives the folders of a new relative path the spelling the renamer
    ///   asked for. A folder already on disk under another case is renamed to
    ///   it, and the stored paths of the locations below it follow; one that
    ///   cannot be renamed keeps its spelling on disk, so the file never ends
    ///   up in a second, case-variant folder.
    /// </summary>
    /// <param name="managedFolder">The managed folder the path is in.</param>
    /// <param name="rootPath">The managed folder's full path.</param>
    /// <param name="relativePath">The new path, relative to the managed folder.</param>
    /// <returns>The new path, with the folders spelled as they are on disk now.</returns>
    internal string ApplyFolderCase(IManagedFolder managedFolder, string rootPath, string relativePath)
    {
        var directory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrEmpty(directory))
            return relativePath;

        var segments = directory.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = rootPath;
        for (var i = 0; i < segments.Length; i++)
        {
            var names = fileSystem.GetDirectoryPaths(current)
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => string.Equals(name, segments[i], StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (names.Count is 0)
                break;

            if (!names.Contains(segments[i], StringComparer.Ordinal))
            {
                var existing = names.Order(StringComparer.Ordinal).First();
                if (!TryRenameFolder(managedFolder, rootPath, Path.Combine(current, existing), Path.Combine(current, segments[i])))
                    segments[i] = existing;
            }

            current = Path.Combine(current, segments[i]);
        }

        return Path.Combine(Path.Combine(segments), Path.GetFileName(relativePath));
    }

    /// <summary>
    ///   Renames a folder to another spelling of its name, with the file
    ///   watcher looking away, and has the stored paths below it follow.
    /// </summary>
    /// <returns><c>true</c> when the folder was renamed.</returns>
    private bool TryRenameFolder(IManagedFolder managedFolder, string rootPath, string from, string to)
    {
        // On a case-insensitive file system both spellings name the one folder, so a path stored under any spelling of it follows.
        var sameFolder = TryGetStatIdentity(from) is { } fromIdentity && TryGetStatIdentity(to) is { } toIdentity && fromIdentity == toIdentity;
        try
        {
            fileSystem.MoveDirectory(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not rename the folder {FromPath} to {ToPath}; keeping its current spelling.", from, to);
            return false;
        }

        logger.LogInformation("Renamed the folder {FromPath} to {ToPath}.", from, to);
        videoLocalPlace.RespellFolder(
            managedFolder.ID,
            Path.GetRelativePath(rootPath, to),
            sameFolder ? null : Path.GetRelativePath(rootPath, from)
        );
        return true;
    }

    private void SetLinuxPermissions(string path)
    {
        var settings = settingsProvider.GetSettings();

        // Set the linux permissions now if we're not previewing the result.
        try
        {
            LinuxFS.SetLinuxPermissions(path, settings.Linux.UID, settings.Linux.GID, settings.Linux.Permission);
        }
        catch (InvalidOperationException e)
        {
            logger.LogError(e, "Unable to set permissions ({Uid}:{Gid} {Permission}) on file {FileName}: Access Denied", settings.Linux.UID,
                settings.Linux.GID, settings.Linux.Permission, Path.GetFileName(path));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error setting Linux Permissions: {Ex}", e);
        }
    }

    private void MoveExternalSubtitles(string newFullServerPath, string oldFullServerPath)
    {
        try
        {
            var oldParent = Path.GetDirectoryName(oldFullServerPath);
            var newParent = Path.GetDirectoryName(newFullServerPath);
            var oldFileName = Path.GetFileNameWithoutExtension(oldFullServerPath);
            var newFileName = Path.GetFileNameWithoutExtension(newFullServerPath);
            if (string.IsNullOrEmpty(newParent) || string.IsNullOrEmpty(oldParent) ||
                string.IsNullOrEmpty(oldFileName) || string.IsNullOrEmpty(newFileName))
                return;

            var textStreams = SubtitleHelper.GetSubtitleStreams(fileSystem, oldFullServerPath);
            // move any subtitle files
            foreach (var subtitleFile in textStreams)
            {
                if (string.IsNullOrEmpty(subtitleFile.Filename))
                    continue;

                var subPath = Path.Combine(oldParent, subtitleFile.Filename);
                var subExtraPart = subtitleFile.Filename[oldFileName.Length..];
                if (!fileSystem.FileExists(subPath))
                {
                    logger.LogError("Unable to rename external subtitle file {SubtitleFile}. Cannot access the file.", subPath);
                    continue;
                }

                var newSubPath = Path.Combine(newParent, newFileName + subExtraPart);
                if (string.Equals(subPath, newSubPath, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogDebug("Attempting to move subtitle file onto itself. Skipping. Path: {FilePath} to {NewFilePath}", subPath, newSubPath);
                    continue;
                }

                if (fileSystem.FileExists(newSubPath))
                {
                    try
                    {
                        fileSystem.DeleteFile(newSubPath);
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning(e, "Unable to DELETE file: {SubtitleFile}\n{ErrorMessage}", subPath, e.Message);
                    }
                }

                try
                {
                    fileSystem.MoveFile(subPath, newSubPath);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Unable to MOVE file: {PreviousFile} to {NextPath}\n{ErrorMessage}", subPath, newSubPath, e.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while trying to move an external subtitle file for {FilePath}\n{ErrorMessage}", oldFullServerPath, ex.Message);
        }
    }

    private void DispatchFileRelocatedEvent(IManagedFolder oldFolder, IManagedFolder newFolder, string oldPath, string newPath, IVideoFile vlp)
    {
        // The move itself succeeded; a video removed meanwhile, such as by deduplication,
        // leaves nothing to describe the file with.
        if (vlp is VideoLocal_Place { VideoLocal: null })
        {
            logger.LogDebug("Not dispatching the relocated event for file location {LocationID}, as its video is gone.", vlp.ID);
            return;
        }

        var vl = vlp.Video!;
        var xrefs = vl.CrossReferences;
        var episodes = xrefs
            .Select(x => x.ShokoEpisode)
            .WhereNotNull()
            .ToList();
        var series = xrefs
            .DistinctBy(x => x.AnidbAnimeID)
            .Select(x => x.ShokoSeries)
            .WhereNotNull()
            .ToList();
        var groups = series
            .DistinctBy(a => a.ParentGroupID)
            .Select(a => a.ParentGroup)
            .WhereNotNull()
            .ToList();
        FileRelocated?.Invoke(null, new(newPath, newFolder, oldPath, oldFolder, vlp, vl, episodes, series, groups) { Actor = ActorContext.CurrentActor });
    }

    #endregion

    #endregion

    #region Utility Methods

    public IManagedFolder? GetFirstDestinationWithSpace(RelocationContext context)
    {
        if (settingsProvider.GetSettings().Import.SkipDiskSpaceChecks)
            return context.AvailableFolders.FirstOrDefault(folder => folder.DropFolderType.HasFlag(DropFolderType.Destination));

        return context.AvailableFolders.Where(folder => folder.DropFolderType.HasFlag(DropFolderType.Destination) && fileSystem.DirectoryExists(folder.Path))
            .FirstOrDefault(folder => ManagedFolderHasSpace(folder, context.File));
    }

    public bool ManagedFolderHasSpace(IManagedFolder folder, IVideoFile file)
    {
        return folder.ID == file.ManagedFolderID || folder.AvailableFreeSpace is -2 || folder.AvailableFreeSpace >= file.Size;
    }

    public (IManagedFolder ManagedFolder, string RelativePath)? GetExistingSeriesLocationWithSpace(RelocationContext args)
    {
        var skipDiskSpaceChecks = settingsProvider.GetSettings().Import.SkipDiskSpaceChecks;
        var series = args.Series.Select(s => s.AnidbAnime).FirstOrDefault();
        if (series is not null)
        {
            // sort the episodes by air date, so that we will move the file to the location of the latest episode
            foreach (var ep in series.Episodes.OrderByDescending(a => a.AirDate ?? DateOnly.MinValue))
            {
                var videoList = ep.Videos;
                // check if this episode belongs to more than one anime
                // if it does, we will ignore it
                if (videoList.SelectMany(v => v.Series).DistinctBy(s => s.AnidbAnimeID).Count() > 1)
                    continue;

                if (FindLocation(videoList) is { } location)
                    return location;
            }

            return null;
        }

        // A file linked only to other sources than AniDB: the files of the same series, latest episode first, or movie.
        var crossReferences = args.File.Video.ReleaseInfo?.CrossReferences ?? [];
        foreach (var entryID in AnimeMetadataOrchestrator.GetRefreshTargets(crossReferences, MetadataEntryResolver.Resolve, out _))
        {
            var location = MetadataEntryResolver.Resolve(entryID) switch
            {
                ISeries otherSeries => otherSeries.Episodes
                    .OrderByDescending(episode => episode.AirDate ?? DateOnly.MinValue)
                    .Select(episode => FindLocation(episode.Videos))
                    .FirstOrDefault(found => found is not null),
                IMovie movie => FindLocation(movie.Videos),
                _ => null,
            };
            if (location is not null)
                return location;
        }

        return null;

        // The folder of another of the videos, outside drop sources, with space for the file and not where it already is.
        (IManagedFolder ManagedFolder, string RelativePath)? FindLocation(IEnumerable<IVideo> videos)
        {
            foreach (var vid in videos)
            {
                if (vid.ED2K == args.File.Video.ED2K) continue;

                var place = vid.Files.FirstOrDefault(b =>
                    b.TryGetManagedFolder() is { } folder &&
                    !folder.DropFolderType.HasFlag(DropFolderType.Source) &&
                    !string.IsNullOrWhiteSpace(b.RelativePath));
                if (place?.TryGetManagedFolder() is not { } placeFld)
                    continue;

                // check space
                if (!skipDiskSpaceChecks && !ManagedFolderHasSpace(placeFld, args.File))
                    continue;

                var placeDir = Path.GetDirectoryName(place.TryGetPath());
                if (placeDir is null)
                    continue;
                // ensure we aren't moving to the current directory
                if (placeDir.Equals(Path.GetDirectoryName(args.File.Path), StringComparison.InvariantCultureIgnoreCase))
                    continue;

                return (placeFld, Path.GetRelativePath(placeFld.Path, placeDir));
            }

            return null;
        }
    }

    #endregion

    #region ID Helpers

    private Guid GetID(Type providerType)
        => _loaded && pluginManager.GetPluginInfo(providerType.Assembly) is { } pluginInfo
            ? GetID(providerType, pluginInfo)
            : Guid.Empty;

    private static Guid GetID(Type type, LocalPluginInfo pluginInfo)
        => GetProviderID(type.FullName!, pluginInfo.ID);

    /// <summary>
    ///   The ID of a relocation provider, from its type's full name and the
    ///   ID of the plugin it ships in.
    /// </summary>
    /// <param name="typeFullName">The full name of the provider's type.</param>
    /// <param name="pluginID">The ID of the plugin the provider ships in.</param>
    /// <returns>The provider's ID.</returns>
    internal static Guid GetProviderID(string typeFullName, Guid pluginID)
        => UuidUtility.GetV5($"RelocationProvider={typeFullName}", pluginID);

    #endregion ID Helpers

    /// <summary>
    ///   Whether a provider takes a video: one linked to AniDB always; an
    ///   unrecognized one when it supports unrecognized files; and one linked
    ///   only to other sources when it supports those.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="video">The video.</param>
    /// <returns><c>true</c> when it takes it.</returns>
    private static bool CanHandle(RelocationProviderInfo provider, IVideo video)
        => CanHandle(provider.SupportsUnrecognized, provider.SupportsNonAnidbLinkedVideos, video);

    /// <summary>
    ///   Whether a provider with these capabilities takes a video, as
    ///   <see cref="CanHandle(RelocationProviderInfo, IVideo)"/> decides.
    /// </summary>
    /// <param name="supportsUnrecognized">Whether the provider supports unrecognized files.</param>
    /// <param name="supportsNonAnidbLinkedVideos">Whether it supports files linked only to other sources than AniDB.</param>
    /// <param name="video">The video.</param>
    /// <returns><c>true</c> when it takes it.</returns>
    internal static bool CanHandle(bool supportsUnrecognized, bool supportsNonAnidbLinkedVideos, IVideo video)
        => video.CrossReferences.Count > 0 || (video.IsRecognized ? supportsNonAnidbLinkedVideos : supportsUnrecognized);

    /// <summary>
    ///   How a video without AniDB links reads in the logs.
    /// </summary>
    private static string DescribeUnlinked(IVideo video)
        => video.IsRecognized ? "linked only to other sources than AniDB" : "unrecognized";

    /// <summary>
    ///   Whether a path is a symbolic link leading to the file at another
    ///   path.
    /// </summary>
    internal static bool IsSymbolicLinkTo(IFileSystem fileSystem, string linkPath, string filePath)
    {
        try
        {
            return fileSystem.GetStat(linkPath, followSymbolicLinks: false) is SymbolicLinkStat
                && fileSystem.GetStat(filePath, followSymbolicLinks: false) is not SymbolicLinkStat
                && fileSystem.GetStat(linkPath)?.Identity is { } identity
                && fileSystem.GetStat(filePath)?.Identity == identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    ///   Whether both paths hold a file of the video's size, read through
    ///   links: the sanity check before removing one as redundant.
    /// </summary>
    internal static bool IsSameSize(IFileSystem fileSystem, string path, string otherPath, long fileSize)
    {
        try
        {
            return fileSize > 0 && fileSystem.GetFileStat(path)?.Size == fileSize && fileSystem.GetFileStat(otherPath)?.Size == fileSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private StatIdentity? TryGetStatIdentity(string path)
    {
        try
        {
            return fileSystem.GetStat(path)?.Identity;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read the on-disk identity of {Path}", path);
            return null;
        }
    }
}
