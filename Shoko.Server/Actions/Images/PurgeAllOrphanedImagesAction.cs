using System;
using System.Collections.Generic;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Scheduling.Jobs.Image;
using Shoko.Server.Settings;

namespace Shoko.Server.Actions;

/// <summary>
///   Purge the images of every metadata source that nothing has linked to for
///   <see cref="MetadataSettings.PurgeOrphanedAfterDays"/> days.
/// </summary>
/// <remarks>
///   <see cref="PurgeOrphanedImagesAction"/> is the executable one, for one
///   source or another minimum age.
/// </remarks>
/// <param name="scheduler">The queue.</param>
/// <param name="settingsProvider">Gives the minimum age.</param>
public sealed class PurgeAllOrphanedImagesAction(IQueueScheduler scheduler, ISettingsProvider settingsProvider) : QueueJobScheduledAction<PurgeOrphanedImagesJob>(scheduler)
{
    public override string Name => "Purge All Orphaned Images";

    public override string? Description => "Removes the images of every metadata source that have not been linked to anything for as long as the metadata settings say.";

    public override ActionCategory Category => ActionCategory.Images;

    public override IReadOnlyList<ActionTrigger> DefaultTriggers => [ActionTrigger.Every(TimeSpan.FromHours(24))];

    protected override void Configure(PurgeOrphanedImagesJob job)
        => job.DaysOld = settingsProvider.GetSettings().Metadata.PurgeOrphanedAfterDays;
}
