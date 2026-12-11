using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.User.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Acquisition.Attributes;
using Shoko.QueueProcessor.Builder;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Services;

namespace Shoko.Server.Scheduling.Jobs.Actions;

/// <summary>
///   Works out one user's watched stats for every series, then every group,
///   as a new user has none stored yet.
/// </summary>
[DatabaseRequired]
[JobKeyGroup(JobKeyGroup.Actions)]
[JobPriority(Default = 20, Prioritized = 70)]
public class RefreshUserStatsJob(
    IUserDataService userDataService,
    ShokoUserRepository userRepository,
    AnimeSeriesRepository seriesRepository,
    AnimeGroupRepository groupRepository
) : BaseJob
{
    private readonly UserDataService _userDataService = (UserDataService)userDataService;

    public int UserID { get; set; }

    private string? _username;

    public override string TypeName => "Refresh User Stats";

    public override string Title => "Refreshing User Stats";

    public override Dictionary<string, object> Details => new()
    {
        {
            "User", _username ?? UserID.ToString()
        },
    };

    public override void PostInit()
    {
        _username = userRepository.GetByID(UserID)?.Username;
    }

    public override Task Execute()
    {
        var user = userRepository.GetByID(UserID);
        if (user is null)
        {
            _logger.LogWarning("User not found: {UserID}", UserID);
            return Task.CompletedTask;
        }

        _logger.LogInformation("Processing {Job} for {User}", nameof(RefreshUserStatsJob), user.Username);

        // The series first, as a group's stats add up those of its series.
        foreach (var series in seriesRepository.GetAll())
            _userDataService.UpdateSeriesWatchedStats(series, user);

        foreach (var group in groupRepository.GetAll())
            _userDataService.UpdateGroupWatchedStats(group, user);

        return Task.CompletedTask;
    }
}
