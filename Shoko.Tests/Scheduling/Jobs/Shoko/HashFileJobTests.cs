using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using Shoko.Abstractions.Video.Hashing;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Scheduling.Jobs.Shoko;
using Shoko.Tests.Infrastructure;
using Xunit;

namespace Shoko.Tests.Scheduling.Jobs.Shoko;

/// <summary>
/// Covers a hash job for a file no managed folder holds any longer.
/// </summary>
public class HashFileJobTests
{
    [Fact]
    public async Task AFileOutsideEveryFolder_IsSkippedWithAWarning()
    {
        var (job, hashing, logger) = Build("/mnt/tv shows/show/episode.mkv");

        await job.Execute();

        hashing.Verify(service => service.GetHashesForPath(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        logger.Verify(log => log.Log(
            LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        logger.Verify(log => log.Log(
            LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task AFileInAFolder_IsHashed()
    {
        var (job, hashing, _) = Build("/mnt/tv/show/episode.mkv");

        await job.Execute();

        hashing.Verify(service => service.GetHashesForPath(
            "/mnt/tv/show/episode.mkv", It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static (HashFileJob Job, Mock<IVideoHashingService> Hashing, Mock<ILogger> Logger) Build(string filePath)
    {
        var folders = CachedRepo.Build<ShokoManagedFolderRepository, int, ShokoManagedFolder>(folder => folder.ID, new ShokoManagedFolder { ID = 1, Path = "/mnt/tv" });
        var hashing = new Mock<IVideoHashingService>();
        hashing
            .Setup(service => service.GetHashesForPath(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HashingResult)null!);
        var logger = new Mock<ILogger>();
        var loggerFactory = new Mock<ILoggerFactory>();
        loggerFactory.Setup(factory => factory.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        var services = new Mock<IServiceProvider>();
        services.Setup(provider => provider.GetService(typeof(ILoggerFactory))).Returns(loggerFactory.Object);
        var job = new HashFileJob(hashing.Object, folders) { FilePath = filePath };
        job.Setup(services.Object);
        return (job, hashing, logger);
    }
}
