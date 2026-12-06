using System;
using System.Threading;
using System.Threading.Tasks;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Video.Services;

namespace Shoko.Server.Actions;

/// <summary>
///   Scan every file in the drop source folders, then import what changed.
/// </summary>
/// <remarks>
///   Only queues the folder scans, which run on their own; the progress covers
///   the queuing.
/// </remarks>
/// <param name="videoService">Queues the scans.</param>
public sealed class ScanDropFoldersAction(IVideoService videoService) : IScheduledAction
{
    public string Name => "Scan Drop Folders";

    public string? Description => "Scan every file in the drop source folders, hash the new or changed ones, and find their releases.";

    public ActionCategory Category => ActionCategory.Import;

    public Task Execute(IProgress<decimal> progress, CancellationToken token)
        => videoService.ScheduleScanForManagedFolders(onlyDropSources: true, progress: progress, cancellationToken: token);
}
