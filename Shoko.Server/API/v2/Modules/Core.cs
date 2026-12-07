using System;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using NLog;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Logging.Models;
using Shoko.Abstractions.Logging.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Models;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.User.Services;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.Actions;
using Shoko.Server.API.v2.Models.core;
using Shoko.Server.API.v2.Models.legacy;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Providers.AniDB.UDP;
using Shoko.Server.Repositories;
using Shoko.Server.Scheduling.Jobs.AniDB;
using Shoko.Server.Services;
using Shoko.Server.Settings;

#pragma warning disable CS0618
namespace Shoko.Server.API.v2.Modules;

[Authorize("admin")]
[ApiController] // As this module requireAuthentication all request need to have apikey in header.
[Route("/api")]
[ApiVersion("2.0")]
public class Core : BaseController
{
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();

    private readonly IQueueScheduler _scheduler;

    private readonly IMylistService _mylistService;

    private readonly IUserService _userService;

    private readonly IAnidbService _anidbService;

    private readonly IScheduledActionService _scheduledActions;

    private readonly IMetadataRefreshService _refreshService;

    private IServerSettings _settings => SettingsProvider.GetSettings();

    public Core(
        ISettingsProvider settingsProvider,
        IQueueScheduler scheduler,
        IMylistService mylistService,
        IUserService userService,
        IAnidbService anidbService,
        IScheduledActionService scheduledActions,
        IMetadataRefreshService refreshService
    ) : base(settingsProvider)
    {
        _scheduler = scheduler;
        _mylistService = mylistService;
        _userService = userService;
        _anidbService = anidbService;
        _scheduledActions = scheduledActions;
        _refreshService = refreshService;
    }

    #region 01.Settings

    /// <summary>
    /// Set Server Port
    /// </summary>
    /// <returns></returns>
    [HttpPost("config/port/set")]
    public object SetPort(ushort port)
    {
        _settings.Web.Port = port;
        SettingsProvider.SaveSettings();
        return APIStatus.OK();
    }

    /// <summary>
    /// Get Server Port
    /// </summary>
    /// <returns>A dynamic object of x.port == port</returns>
    [HttpGet("config/port/get")]
    public object GetPort()
    {
        dynamic x = new ExpandoObject();
        x.port = _settings.Web.Port;
        return x;
    }

    /// <summary>
    /// Set Imagepath as default or custom
    /// </summary>
    /// <returns></returns>
    [HttpPost("config/imagepath/set")]
    public ActionResult SetImagepath(ImagePath imagepath)
    {
        if (imagepath.isdefault)
        {
            _settings.ImagesPath = ApplicationPaths.DefaultImagePath;
            SettingsProvider.SaveSettings();
            return APIStatus.OK();
        }

        if (!string.IsNullOrEmpty(imagepath.path) && imagepath.path != string.Empty)
        {
            if (Directory.Exists(imagepath.path))
            {
                _settings.ImagesPath = imagepath.path;
                SettingsProvider.SaveSettings();
                return APIStatus.OK();
            }

            return new APIMessage(404, "Directory Not Found on Host");
        }

        return new APIMessage(400, "Path Missing");
    }

    /// <summary>
    /// Return ImagePath object
    /// </summary>
    /// <returns></returns>
    [HttpGet("config/imagepath/get")]
    public object GetImagepath()
    {
        var imagepath = new ImagePath
        {
            path = _settings.ImagesPath!,
            isdefault = _settings.ImagesPath == ApplicationPaths.DefaultImagePath
        };
        return imagepath;
    }

    /// <summary>
    /// Return body of current working settings.json - this could act as backup
    /// </summary>
    /// <returns>Server settings</returns>
    [HttpGet("config/export")]
    public ActionResult ExportConfig()
        => APIStatus.BadRequest("Disabled. Use APIv3 to get the settings instead.");

    /// <summary>
    /// Import config file that was sent to in API body - this act as import from backup
    /// </summary>
    /// <returns>APIStatus</returns>
    [HttpPost("config/import")]
    public ActionResult ImportConfig(object settings)
    {
        return BadRequest("This settings model is deprecated. It will break the settings file. Use APIv3");
    }

    /// <summary>
    /// Return given setting
    /// </summary>
    /// <returns></returns>
    [HttpPost("config/get")]
    public ActionResult GetSetting([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken setting)
        => new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's implementation'");

    /// <summary>
    ///
    /// </summary>
    /// <param name="jsonSettings"></param>
    /// <returns></returns>
    [HttpPost("config/set")]
    public ActionResult SetSetting(string jsonSettings)
    {
        return new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's JsonPatch implementation'");
    }

    /// <summary>
    /// Set given setting
    /// </summary>
    /// <returns></returns>
    [HttpPost("config/setmultiple")]
    public ActionResult SetSetting([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken settings)
    {
        return new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's JsonPatch implementation'");
    }

    #endregion

    #region 02.AniDB

    /// <summary>
    /// Set AniDB account with login, password and client port
    /// </summary>
    /// <returns></returns>
    [HttpPost("anidb/set")]
    public ActionResult SetAniDB(Credentials cred)
    {
        if (!string.IsNullOrEmpty(cred.login) && !string.IsNullOrEmpty(cred.password))
        {
            _settings.AniDb.Username = cred.login;
            _settings.AniDb.Password = cred.password;
            if (cred.port != 0)
            {
                _settings.AniDb.ClientPort = cred.port;
            }

            SettingsProvider.SaveSettings();
            return APIStatus.OK();
        }

        return new APIMessage(400, "Login and Password missing");
    }

    /// <summary>
    /// Test AniDB Credentials
    /// </summary>
    /// <returns></returns>
    [HttpGet("anidb/test")]
    public async Task<ActionResult> TestAniDB()
    {
        var handler = HttpContext.RequestServices.GetRequiredService<AniDBUDPConnectionHandler>();
        await handler.ForceLogoutAsync();
        await handler.CloseConnectionsAsync();

        await handler.InitAsync(_settings.AniDb.Username, _settings.AniDb.Password,
            _settings.AniDb.UDPServerAddress,
            _settings.AniDb.UDPServerPort, _settings.AniDb.ClientPort);

        if (await handler.LoginAsync())
        {
            await handler.ForceLogoutAsync();
            return APIStatus.OK();
        }

        return APIStatus.Unauthorized();
    }

    /// <summary>
    /// Return login/password/port of used AniDB
    /// </summary>
    /// <returns></returns>
    [HttpGet("anidb/get")]
    public Credentials GetAniDB()
    {
        return new Credentials
        {
            login = _settings.AniDb.Username!,
            password = _settings.AniDb.Password!,
            port = _settings.AniDb.ClientPort
        };
    }

    /// <summary>
    /// Sync votes bettween Local and AniDB and only upload to MAL
    /// </summary>
    /// <returns></returns>
    [HttpGet("anidb/votes/sync")]
    public async Task<ActionResult> SyncAniDBVotes()
    {
        if (User.IsAniDBUser != 1)
            return BadRequest("User is not an AniDB user. Nothing to do.");
        await _scheduler.StartJob<SyncAniDBVotesJob>(c => c.UserID = User.ID);
        return APIStatus.OK();
    }

    /// <summary>
    /// Sync AniDB List
    /// </summary>
    /// <returns></returns>
    [HttpGet("anidb/list/sync")]
    public async Task<ActionResult> SyncAniDBList()
    {
        await _mylistService.ScheduleSync(new MylistSyncOptions { FetchMode = MylistFetchMode.IgnoreTimeCheck });
        return APIStatus.OK();
    }

    /// <summary>
    /// Update all series infromation from AniDB
    /// </summary>
    /// <returns></returns>
    [HttpGet("anidb/update")]
    public async Task<ActionResult> UpdateAllAniDB()
    {
        await LegacyScheduledActions.Invoke<UpdateAllAnidbInfoAction>(_scheduledActions);
        return APIStatus.OK();
    }

    [Obsolete]
    [HttpGet("anidb/updatemissingcache")]
    public ActionResult UpdateMissingAniDBXML()
        => new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's implementation'");

    #endregion

    #region 04.Trakt

    /// <summary>
    /// Get Trakt code and url
    /// </summary>
    /// <returns></returns>
    [HttpGet("trakt/code")]
    public ActionResult<Dictionary<string, object>> GetTraktCode()
        => APIStatus.BadRequest("Trakt integration has been disabled permanently.");

    /// <summary>
    /// Return trakt authtoken
    /// </summary>
    /// <returns></returns>
    [HttpGet("trakt/get")]
    public ActionResult<Credentials> GetTrakt()
        => APIStatus.BadRequest("Trakt integration has been disabled permanently.");

    /// <summary>
    /// Sync Trakt Collection
    /// </summary>
    /// <returns></returns>
    [HttpGet("trakt/sync")]
    public async Task<ActionResult> SyncTrakt()
        => APIStatus.BadRequest("Trakt integration has been disabled permanently.");

    #endregion

    #region 05.TvDB

    /// <summary>
    /// Scan TvDB
    /// </summary>
    /// <returns></returns>
    [HttpGet("tvdb/update")]
    public ActionResult ScanTvDB()
    {
        return APIStatus.OK();
    }

    [HttpGet("tvdb/regenlinks")]
    public ActionResult RegenerateAllEpisodeLinks()
    {
        return APIStatus.OK();
    }

    public class AniEpSummary
    {
        public int AniDBEpisodeType { get; set; }
        public int AniDBEpisodeNumber { get; set; }
        public string? AniDBEpisodeName { get; set; }

        protected bool Equals(AniEpSummary other)
        {
            return AniDBEpisodeType == other.AniDBEpisodeType && AniDBEpisodeNumber == other.AniDBEpisodeNumber &&
                   string.Equals(AniDBEpisodeName, other.AniDBEpisodeName);
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(null, obj))
            {
                return false;
            }

            if (ReferenceEquals(this, obj))
            {
                return true;
            }

            if (obj.GetType() != GetType())
            {
                return false;
            }

            return Equals((AniEpSummary)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = AniDBEpisodeType;
                hashCode = (hashCode * 397) ^ AniDBEpisodeNumber;
                hashCode = (hashCode * 397) ^ (AniDBEpisodeName != null ? AniDBEpisodeName.GetHashCode() : 0);
                return hashCode;
            }
        }
    }

    [HttpGet("tvdb/checklinks")]
    public ActionResult<List<object>> CheckAllEpisodeLinksAgainstCurrent()
    {
        return new List<object>();
    }

    #endregion

    #region 06.MovieDB

    /// <summary>
    /// Queue a TMDB search for every anime not linked on TMDB yet.
    /// </summary>
    /// <returns></returns>
    [HttpGet("moviedb/update")]
    public async Task<ActionResult> ScanTMDB()
    {
        await _refreshService.AutoSearchAll(MetadataSource.TMDB);
        return APIStatus.OK();
    }

    #endregion

    #region 07.User

    /// <summary>
    /// return Dictionary int = id, string = username
    /// </summary>
    /// <returns></returns>
    [HttpGet("user/list")]
    public ActionResult<Dictionary<int, string>> GetUsers()
    {
        var users = new Dictionary<int, string>();
        try
        {
            foreach (var us in RepoFactory.ShokoUser.GetAll())
            {
                users.Add(us.ID, us.Username);
            }

            return users;
        }
        catch
        {
            return null!;
        }
    }

    /// <summary>
    /// Create user from Contract_JMMUser
    /// </summary>
    /// <returns></returns>
    [HttpPost("user/create")]
    public async Task<ActionResult> CreateUser(CL_JMMUser body)
    {
        var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
        ShokoUser? user = null;
        var tags = body.HideCategories?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(RepoFactory.AniDB_Tag.GetByName)
            .WhereNotNull()
            .OrderBy(tag => tag.TagID)
            .Cast<IAnidbTag>()
            .ToList();
        try
        {
            if (body.JMMUserID != 0)
            {
                user = RepoFactory.ShokoUser.GetByID(body.JMMUserID);
                if (user is null)
                    return APIStatus.NotFound();

                await service.UpdateUser(user, new()
                {
                    Username = body.Username,
                    Password = body.Password is not "**SECRET**" ? body.Password : null,
                    IsAdmin = body.IsAdmin == 1,
                    IsAnidbUser = body.IsAniDBUser == 1,
                    RestrictedTags = tags,
                });
            }
            else
            {
                user = (ShokoUser)await service.CreateUser(new()
                {
                    Username = body.Username,
                    Password = body.Password is not "**SECRET**" ? body.Password : string.Empty,
                    IsAdmin = body.IsAdmin == 1,
                    IsAnidbUser = body.IsAniDBUser == 1,
                    RestrictedTags = tags,
                }).ConfigureAwait(false);
            }
        }
        catch (GenericValidationException ex)
        {
            return APIStatus.BadRequest(string.Join(" ", ex.ValidationErrors.SelectMany(pair => pair.Value)));
        }

        // Extra handling for things not exposed to the plugin API and
        // probably never will.
        if (
            !string.Equals(user.PlexUsers, body.PlexUsers, StringComparison.InvariantCultureIgnoreCase) ||
            !string.Equals(user.PlexToken, body.PlexToken, StringComparison.InvariantCultureIgnoreCase)
        )
        {
            user.PlexUsers = body.PlexUsers;
            if (body.PlexToken is not "**SECRET**")
            {
                user.PlexToken = body.PlexToken;
            }

            RepoFactory.ShokoUser.Save(user);
        }
        return APIStatus.OK();
    }

    /// <summary>
    ///  change current user password
    /// </summary>
    /// <returns></returns>
    [HttpPost("user/password")]
    public async Task<ActionResult> ChangePassword(CL_JMMUser body)
    {
        var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
        var user = service.GetUserByID(body.JMMUserID);
        if (user is null)
            return APIStatus.NotFound();

        await service.ChangeUserPassword(user, body.Password).ConfigureAwait(false);
        await service.InvalidateApiTokensForUser(user).ConfigureAwait(false);
        return APIStatus.OK();
    }

    /// <summary>
    /// change given user (by uid) password
    /// </summary>
    /// <returns></returns>
    [HttpPost("user/password/{uid}")]
    public async Task<ActionResult> ChangePassword(int uid, CL_JMMUser body)
    {
        var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
        var user = service.GetUserByID(uid);
        if (user is null)
            return APIStatus.NotFound();

        await service.ChangeUserPassword(user, body.Password).ConfigureAwait(false);
        await service.InvalidateApiTokensForUser(user).ConfigureAwait(false);
        return APIStatus.OK();
    }

    /// <summary>
    /// Delete user from his ID
    /// </summary>
    /// <returns></returns>
    [HttpPost("user/delete")]
    public async Task<ActionResult> DeleteUser(CL_JMMUser body)
    {
        var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
        var user = service.GetUserByID(body.JMMUserID);
        if (user is null)
            return APIStatus.NotFound();

        await service.DeleteUser(user).ConfigureAwait(false);
        return APIStatus.OK();
    }

    #endregion

    #region 8.OS-based operations

    /// <summary>
    /// Return OSFolder object that is a folder from which server is running
    /// </summary>
    /// <returns></returns>
    [HttpGet("os/folder/base")]
    public ActionResult GetOSBaseFolder()
        => new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's implementation'");

    /// <summary>
    /// Return OSFolder object of directory that was given via
    /// </summary>
    /// <param name="folder"></param>
    /// <param name="dir"></param>
    /// <returns></returns>
    [HttpPost("/os/folder")]
    public ActionResult GetOSFolder([FromQuery] string folder, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JToken dir)
        => new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's implementation'");

    /// <summary>
    /// Return OSFolder with subdirs as every driver on local system
    /// </summary>
    /// <returns></returns>
    [HttpGet("os/drives")]
    public ActionResult GetOSDrives()
        => new APIMessage(HttpStatusCode.NotImplemented, "Use APIv3's implementation'");

    #endregion

    #region 10. Logs

    /// <summary>
    /// Run log rotation with current settings
    /// </summary>
    /// <returns></returns>
    [HttpGet("log/get")]
    public ActionResult StartRotateLogs()
    {
        var logService = HttpContext.RequestServices.GetRequiredService<ILogService>();
        logService.StartMaintenance();
        return APIStatus.OK();
    }

    /// <summary>
    /// Set settings for log rotation
    /// </summary>
    /// <returns></returns>
    [HttpPost("log/rotate")]
    public ActionResult SetRotateLogs(Logs rotator)
    {
        _settings.Logging.RotationEnabled = rotator.rotate;
        _settings.Logging.RotationCompress = rotator.zip;
        _settings.Logging.RotationDeleteEnabled = rotator.delete;
        _settings.Logging.RotationDeleteDays = rotator.days;
        SettingsProvider.SaveSettings();

        return APIStatus.OK();
    }

    /// <summary>
    /// Get settings for log rotation
    /// </summary>
    /// <returns></returns>
    [HttpGet("log/rotate")]
    public ActionResult<Logs> GetRotateLogs()
    {
        var rotator = new Logs
        {
            rotate = _settings.Logging.RotationEnabled,
            zip = _settings.Logging.RotationCompress,
            delete = _settings.Logging.RotationDeleteEnabled,
            days = _settings.Logging.RotationDeleteDays
        };

        return rotator;
    }

    /// <summary>
    /// return int position - current position
    /// return string[] lines - lines from current log file
    /// </summary>
    /// <param name="lines">max lines to return</param>
    /// <param name="position">position to seek</param>
    /// <returns></returns>
    [HttpGet("log/get/{lines?}/{position?}")]
    public ActionResult<Dictionary<string, object>> GetLog(uint lines = 10, uint position = 0)
    {
        var logService = HttpContext.RequestServices.GetRequiredService<ILogService>();
        var currentLog = logService.GetCurrentLogFile();
        var readResult = logService.ReadLogFile(currentLog, new() { Offset = position, Limit = lines });
        return new Dictionary<string, object>
        {
            ["position"] = readResult.NextOffset ?? (position + readResult.Entries.Count),
            ["lines"] = readResult.Entries
                .Select(entry => entry.ToString(LogSerializeFormat.Simple))
                .ToArray()
        };
    }

    #endregion

    #region 11. Image Actions

    [HttpGet("images/update")]
    public async Task<ActionResult> UpdateImages()
    {
        await LegacyScheduledActions.Invoke<DownloadAllImagesAction>(_scheduledActions);

        return APIStatus.OK();
    }

    #endregion
}
