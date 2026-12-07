using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Scheduling;
using Shoko.Server.API;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Internal;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories.Cached;
using Shoko.Server.Repositories.Direct;
using Shoko.Server.Scheduling.Jobs.Actions;
using Shoko.Server.Utilities;

namespace Shoko.Server.Services;

public class UserService(
    ILogger<UserService> _logger,
    IQueueScheduler _scheduler,
    ShokoUserRepository _userRepository,
    AuthTokensRepository _authTokensRepository,
    AnimeSeriesRepository _seriesRepository,
    AnimeGroup_UserRepository _groupUserRepository,
    AnimeSeries_UserRepository _seriesUserRepository,
    AnimeEpisode_UserRepository _episodeUserRepository,
    VideoLocal_UserRepository _videoUserRepository,
    UserConfigurationRepository _userConfigurationRepository,
    AuthenticationThrottleService _authenticationThrottleService
) : IUserService
{
    /// <summary>
    /// The longest username, the size of the column on MySQL and SQL Server.
    /// </summary>
    private const int MaxUsernameLength = 100;

    /// <summary>
    /// Whether a username holds a control character or a line break.
    /// </summary>
    private static bool HasControlCharacters(string username)
        => username.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    /// <summary>
    /// Whether a user could have this username: not longer than
    /// <see cref="MaxUsernameLength"/> and without control characters or line
    /// breaks.
    /// </summary>
    internal static bool CouldBeUsername(string username)
        => username.Length <= MaxUsernameLength && !HasControlCharacters(username);

    public event EventHandler<UserChangedEventArgs>? UserAdded;

    public event EventHandler<UserChangedEventArgs>? UserUpdated;

    public event EventHandler<UserChangedEventArgs>? UserRemoved;

    public event EventHandler<ApiTokenChangedEventArgs>? ApiTokenGenerated;

    public event EventHandler<ApiTokenChangedEventArgs>? ApiTokenInvalidated;

    /// <inheritdoc/>
    public IEnumerable<IUser> GetUsers()
         => _userRepository.GetAll();

    /// <inheritdoc/>
    public IUser? GetUserByID(int id)
        => id is <= 0 ? null : _userRepository.GetByID(id);

    public IUser? GetUserByUsername(string name)
        => string.IsNullOrEmpty(name) ? null : _userRepository.GetByUsername(name);

    public IUser? GetUserFromHttpContext(HttpContext context)
        => context.GetUser();

    public IUser? GetUserFromHubCallerContext(HubCallerContext context)
        => context.User?.GetUser();

    public Task<IUser> CreateUser(UserUpdate initialData)
        => UpdateUserInternal(new ShokoUser(), initialData);

    public Task ResetUserPassword(IUser user)
        => UpdateUser(user, new() { Password = string.Empty });

    public Task ChangeUserPassword(IUser user, string newPassword)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(newPassword);

        return UpdateUser(user, new() { Password = newPassword });
    }

    public Task<IUser> UpdateUser(IUser user, UserUpdate updateData)
        => UpdateUserInternal((ShokoUser)user, updateData);

    private async Task<IUser> UpdateUserInternal(ShokoUser user, UserUpdate updateData)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(updateData);

        var errorDict = new Dictionary<string, List<string>>();
        void AddModelError(string key, string message)
        {
            if (!errorDict.ContainsKey(key)) errorDict.Add(key, []);
            errorDict[key].Add(message);
        }

        // Normalise the input rather than the entity. Assigning to `user`
        // here mutated a cached, live user before anything had validated it,
        // with no rollback on the throw below - and it trimmed, while the
        // uniqueness check and the assignment further down both used the
        // untrimmed value, so a name with surrounding whitespace was checked
        // one way and saved another.
        if (!string.IsNullOrEmpty(updateData.Username))
            updateData.Username = updateData.Username.Trim();
        if ((user.ID is 0 || string.IsNullOrEmpty(user.Username)) && string.IsNullOrWhiteSpace(updateData.Username))
            AddModelError(nameof(updateData.Username), "A new user must have a username set.");
        if (updateData.Username is not null && string.IsNullOrWhiteSpace(updateData.Username))
            AddModelError(nameof(updateData.Username), "Username cannot be empty or only white-spaces.");
        if (updateData.Username is { Length: > MaxUsernameLength })
            AddModelError(nameof(updateData.Username), $"Username cannot be longer than {MaxUsernameLength} characters.");
        if (updateData.Username is not null && HasControlCharacters(updateData.Username))
            AddModelError(nameof(updateData.Username), "Username cannot contain control characters or line breaks.");

        if (updateData.Password is { Length: > 1024 })
            AddModelError(nameof(updateData.Password), "Password cannot be longer than 1024 characters. Why the fuck do you need more than 1024 characters in your password?");
        if (user.ID is 0 && user.Password is null)
            AddModelError(nameof(updateData.Password), "A new user must have a password set.");

        if (_userRepository.GetByUsername(updateData.Username) is { } existingUser && existingUser.ID != user.ID)
            AddModelError(nameof(updateData.Username), "The username is unavailable.");

        if (updateData.IsAdmin.HasValue && user.IsAdminUser() != updateData.IsAdmin.Value)
        {
            var allAdmins = _userRepository.GetAll().Where(a => a.IsAdminUser()).ToList();
            allAdmins.Remove(user);
            if (allAdmins.Count < 1)
                AddModelError(nameof(updateData.IsAdmin), "There must be at least one admin user.");
        }

        var isNew = user.ID is 0;
        var shouldSave = isNew;
        var updateStats = isNew;
        var reason = UserSaveReason.None;

        // Return early if the model state was invalidated.
        if (errorDict.Count > 0)
            throw new GenericValidationException(
                "Got validation errors while attempting to save user.",
                errorDict.Select(a => KeyValuePair.Create(a.Key, (IReadOnlyList<string>)a.Value)).ToDictionary()
            );

        if (!string.IsNullOrEmpty(updateData.Username) && user.Username != updateData.Username)
        {
            shouldSave = true;
            reason |= UserSaveReason.Username;
            user.Username = updateData.Username;
        }

        if (updateData.IsAdmin.HasValue && user.IsAdminUser() != updateData.IsAdmin.Value)
        {
            shouldSave = true;
            reason |= UserSaveReason.IsAdmin;
            user.IsAdmin = updateData.IsAdmin.Value ? 1 : 0;
        }

        if (updateData.IsAnidbUser.HasValue)
        {
            if (updateData.IsAnidbUser.Value && user.IsAniDBUser != 1)
            {
                if (_userRepository.GetAll().FirstOrDefault(u => u.IsAniDBUser == 1) is { } anidbUser)
                {
                    anidbUser.IsAniDBUser = 0;
                    _userRepository.Save(anidbUser);
                    try
                    {
                        UserUpdated?.Invoke(this, new() { User = anidbUser, Reason = UserSaveReason.IsAnidbUser, Actor = ActorContext.CurrentActor });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "An error occurred while trying to send the UserUpdated event; {Message}", ex.Message);
                    }
                }

                shouldSave = true;
                updateStats = true;
                reason |= UserSaveReason.IsAnidbUser;
                user.IsAniDBUser = 1;
            }
            else if (!updateData.IsAnidbUser.Value && user.IsAniDBUser == 1)
            {
                shouldSave = true;
                reason |= UserSaveReason.IsAnidbUser;
                user.IsAniDBUser = 0;
            }
        }

        if (updateData.RestrictedTags is not null)
        {
            var tags = updateData.RestrictedTags
                .OrderBy(a => a.AnidbID)
                .Select(tag => tag.Name)
                .WhereNotNull()
                .Distinct(StringComparer.InvariantCultureIgnoreCase)
                .Join(',');
            if (!string.Equals(user.HideCategories, tags, StringComparison.InvariantCultureIgnoreCase))
            {
                shouldSave = true;
                reason |= UserSaveReason.RestrictedTags;
                user.HideCategories = tags;
            }
        }

        if (updateData.Password is not null)
        {
            var hash = string.IsNullOrEmpty(updateData.Password) ? string.Empty : Digest.Hash(updateData.Password);
            if (!string.Equals(user.Password, hash, StringComparison.Ordinal))
            {
                shouldSave = true;
                reason |= UserSaveReason.Password;
                user.Password = hash;
            }
        }

        if (shouldSave)
        {
            _userRepository.Save(user);

            try
            {
                if (isNew)
                    UserAdded?.Invoke(this, new() { User = user, Reason = reason, Actor = ActorContext.CurrentActor });
                else
                    UserUpdated?.Invoke(this, new() { User = user, Reason = reason, Actor = ActorContext.CurrentActor });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while trying to send the UserUpdated event; {Message}", ex.Message);
            }

            if (updateStats)
            {
                await Task.WhenAll(_seriesRepository.GetAll().Select(ser => _scheduler.StartJob<RefreshAnimeStatsJob>(a => a.AnimeID = ser.AniDB_ID)));
            }
        }

        return user;
    }

    public Task DeleteUser(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (_userRepository.GetByID(user.LocalID) is { } nativeUser)
        {
            var allAdmins = _userRepository.GetAll().Where(a => a.IsAdmin == 1).ToList();
            allAdmins.Remove(nativeUser);
            if (allAdmins.Count < 1)
                return Task.FromException(new GenericValidationException(
                    "Got validation errors while attempting to delete user.",
                    new Dictionary<string, IReadOnlyList<string>> { { "IsAdmin", ["There must be at least one admin user."] } }
                ));
            _userRepository.Delete(nativeUser);

            try
            {
                UserRemoved?.Invoke(this, new() { User = nativeUser, Reason = UserSaveReason.None, Actor = ActorContext.CurrentActor });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while trying to send the UserRemoved event; {Message}", ex.Message);
            }
        }

        var tokens = _authTokensRepository.GetByUserID(user.LocalID).ToList();
        _authTokensRepository.DeleteAllWithUserID(user.LocalID);
        OnApiTokensInvalidated(user, tokens);
        _groupUserRepository.Delete(_groupUserRepository.GetByUserID(user.LocalID));
        _seriesUserRepository.Delete(_seriesUserRepository.GetByUserID(user.LocalID));
        _episodeUserRepository.Delete(_episodeUserRepository.GetByUserID(user.LocalID));
        _videoUserRepository.Delete(_videoUserRepository.GetByUserID(user.LocalID));
        _userConfigurationRepository.DeleteByUserID(user.LocalID);

        return Task.CompletedTask;
    }

    public IUser? AuthenticateUser(string username, string password)
    {
        if (string.IsNullOrEmpty(username))
            return null;

        // No user can have this name, so there is nothing to look up or to
        // lock out; the caller still counts it as a failure for the client.
        if (!CouldBeUsername(username))
        {
            _logger.LogWarning("Refused a login attempt for a username no user can have.");
            return null;
        }

        if (_authenticationThrottleService.GetRemainingLockout(username) is { } remaining)
        {
            _logger.LogWarning("Authentication for user '{Username}' is blocked due to too many failed attempts. Lockout expires in {Lockout}.", LogText.ForLog(username), remaining);
            return null;
        }

        var user = _userRepository.AuthenticateUser(username, password);
        if (user is null)
        {
            _authenticationThrottleService.RegisterFailure(username);
            _logger.LogWarning("Failed login attempt for user '{Username}'.", LogText.ForLog(username));
            return null;
        }

        _authenticationThrottleService.Reset(username);
        return user;
    }

    public ApiToken? GetApiTokenFromHttpContext(HttpContext context)
    {
        var token = context.GetToken();
        if (string.IsNullOrEmpty(token))
            return null;

        var authToken = _authTokensRepository.GetByToken(token);
        if (authToken is null)
            return null;

        var user = _userRepository.GetByID(authToken.UserID);
        if (user is null)
            return null;

        return authToken.ToApiToken(user);
    }

    public ApiToken? GetApiToken(string token)
    {
        var authToken = _authTokensRepository.GetByToken(token);
        if (authToken is null || _userRepository.GetByID(authToken.UserID) is not { } user)
            return null;

        return authToken.ToApiToken(user);
    }

    public bool RecordApiTokenUse(ApiToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var authToken = _authTokensRepository.GetByToken(token.Token);
        if (authToken is null || _userRepository.GetByID(authToken.UserID) is null)
            return false;

        // When it was last used is a convenience: failing to write it never fails the caller.
        try
        {
            _authTokensRepository.RecordUse(authToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not record the use of an API token. (User={UserID})", authToken.UserID);
        }

        return true;
    }

    public Task<ApiToken> GenerateApiTokenForUser(IUser user, string deviceName)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.LocalID is <= 0 || _userRepository.GetByID(user.LocalID) is not { } otherUser)
            throw new ArgumentException("User is not stored in the database!", nameof(user));

        var token = _authTokensRepository.CreateNewApiKey(otherUser, deviceName, out var created, out var removedDuplicates);
        OnApiTokensInvalidated(otherUser, removedDuplicates);
        var apiToken = token.ToApiToken(otherUser);
        if (created)
            OnApiTokenGenerated(apiToken);
        return Task.FromResult(apiToken);
    }

    public Task<ApiToken> GenerateApiTokenForUser(IUser user, string deviceName, DateTime expiresAt)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(deviceName);
        if (user.LocalID is <= 0 || _userRepository.GetByID(user.LocalID) is not { } otherUser)
            throw new ArgumentException("User is not stored in the database!", nameof(user));

        if (expiresAt.Kind == DateTimeKind.Utc)
            expiresAt = expiresAt.ToLocalTime();

        if (expiresAt - DateTime.Now < TimeSpan.FromSeconds(57))
            throw new ArgumentException("Expiration must be at least 1 minute from now", nameof(expiresAt));

        var token = _authTokensRepository.CreateExpiringApiKey(otherUser, deviceName, expiresAt);
        var apiToken = token.ToApiToken(otherUser);
        OnApiTokenGenerated(apiToken);
        return Task.FromResult(apiToken);
    }

    public IReadOnlyList<ApiToken> GetApiTokensForUser(IUser user)
        => _authTokensRepository.GetByUserID(user.LocalID)
            .Select(t => t.ToApiToken(user))
            .ToList();

    public Task<bool> InvalidateApiDeviceForUser(IUser user, string deviceName)
    {
        var tokens = _authTokensRepository.GetByUserID(user.LocalID)
            .Where(a => a.DeviceName.Equals(deviceName, StringComparison.InvariantCultureIgnoreCase))
            .ToList();
        foreach (var token in tokens)
            _authTokensRepository.Delete(token);
        OnApiTokensInvalidated(user, tokens);
        return Task.FromResult(tokens.Count > 0);
    }

    public Task<bool> InvalidateApiTokensForUser(IUser user)
    {
        var tokens = _authTokensRepository.GetByUserID(user.LocalID).ToList();
        var removed = _authTokensRepository.DeleteAllWithUserID(user.LocalID);
        OnApiTokensInvalidated(user, tokens);
        return Task.FromResult(removed);
    }

    public Task<bool> InvalidateApiToken(ApiToken token)
        => InvalidateApiToken(token.Token);

    /// <summary>
    ///   Removes every expired API token, and raises
    ///   <see cref="ApiTokenInvalidated"/> for each, as for any other token
    ///   taken away.
    /// </summary>
    /// <param name="cancellationToken">Stops between users.</param>
    /// <returns>How many tokens were removed.</returns>
    internal int InvalidateExpiredApiTokens(CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        var expired = _authTokensRepository.GetAll()
            .Where(token => token.ExpiresAt.HasValue && token.ExpiresAt.Value < now)
            .ToList();
        var removed = 0;
        foreach (var group in expired.GroupBy(token => token.UserID))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tokens = group.ToList();
            _authTokensRepository.Delete(tokens);
            removed += tokens.Count;
            if (_userRepository.GetByID(group.Key) is { } user)
                OnApiTokensInvalidated(user, tokens);
        }

        return removed;
    }

    public Task<bool> InvalidateApiToken(string token)
    {
        var tokens = string.IsNullOrEmpty(token) ? [] : _authTokensRepository.GetAllByToken(token);
        var removed = _authTokensRepository.DeleteWithToken(token);
        foreach (var group in tokens.GroupBy(t => t.UserID))
        {
            if (_userRepository.GetByID(group.Key) is { } user)
                OnApiTokensInvalidated(user, group.ToList());
        }

        return Task.FromResult(removed);
    }

    #region Events

    /// <summary>
    ///   Raises <see cref="ApiTokenGenerated"/> for a token that was just created.
    /// </summary>
    /// <param name="apiToken">The new token.</param>
    private void OnApiTokenGenerated(ApiToken apiToken)
    {
        try
        {
            ApiTokenGenerated?.Invoke(this, new() { ApiToken = apiToken, OccurredAt = DateTime.UtcNow, Actor = ActorContext.CurrentActor });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while trying to send the ApiTokenGenerated event; {Message}", ex.Message);
        }
    }

    /// <summary>
    ///   Raises <see cref="ApiTokenInvalidated"/> once for each token that was
    ///   just removed.
    /// </summary>
    /// <param name="user">The user the tokens belonged to.</param>
    /// <param name="tokens">The removed tokens.</param>
    private void OnApiTokensInvalidated(IUser user, IReadOnlyList<AuthTokens> tokens)
    {
        if (tokens.Count is 0 || ApiTokenInvalidated is not { } handlers)
            return;

        var occurredAt = DateTime.UtcNow;
        var actor = ActorContext.CurrentActor;
        foreach (var token in tokens)
        {
            try
            {
                handlers.Invoke(this, new() { ApiToken = token.ToApiToken(user), OccurredAt = occurredAt, Actor = actor });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while trying to send the ApiTokenInvalidated event; {Message}", ex.Message);
            }
        }
    }

    #endregion
}
