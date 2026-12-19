using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Utilities;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Services;
using Shoko.QueueProcessor.Acquisition.Attributes;
using Shoko.QueueProcessor.Builder;
using Shoko.QueueProcessor.Concurrency;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;

namespace Shoko.Server.Scheduling.Jobs.Shoko;

[DatabaseRequired]
[LimitConcurrency(2)]
[LongRunning]
[JobKeyGroup(JobKeyGroup.Import)]
// Ranked as queued by JobPriorities.ForFileSize: a new file adds 50 on top of prioritized = default + 50.
public class HashFileJob(IVideoHashingService videoHashingService, ShokoManagedFolderRepository managedFolderRepository) : BaseJob
{
    public required string FilePath { get; set; }

    public bool ForceHash { get; set; }

    public bool SkipEvents { get; set; }

    public bool SkipFindRelease { get; set; }

    public override string TypeName => "Hash File";

    public override string Title => "Hashing File";

    public override Dictionary<string, object> Details
    {
        get
        {
            var result = new Dictionary<string, object> { { "File Path", VideoService.GetDistinctPath(FilePath) } };
            if (ForceHash)
                result["Force"] = true;
            if (SkipEvents)
                result["Skip Events"] = true;
            if (SkipFindRelease)
                result["Find Release"] = false;
            return result;
        }
    }

    public override async Task Execute()
    {
        // Queued while a managed folder held the file, and that folder was removed or moved since.
        if (managedFolderRepository.GetFromAbsolutePath(PlatformUtility.EnsureUsablePath(FilePath)) is not (not null, { Length: > 0 }))
        {
            _logger.LogWarning("Skipping {Job}, as the file is outside of any managed folders: {FileName}", nameof(HashFileJob), VideoService.GetDistinctPath(FilePath));
            return;
        }

        try
        {
            _logger.LogInformation("Processing {Job}: {FileName}", nameof(HashFileJob), VideoService.GetDistinctPath(FilePath));
            await videoHashingService.GetHashesForPath(FilePath, useExistingHashes: !ForceHash, skipFindRelease: SkipFindRelease, skipEvents: SkipEvents);
        }
        catch (HashNotProvidedException ex)
        {
            _logger.LogWarning("Could not hash {FileName}: {Reason}", VideoService.GetDistinctPath(FilePath), ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing {Job}: {FileName}", nameof(HashFileJob), VideoService.GetDistinctPath(FilePath));
        }
    }
}
