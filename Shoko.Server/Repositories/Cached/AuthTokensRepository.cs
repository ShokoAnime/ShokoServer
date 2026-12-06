using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NHibernate;
using Shoko.Server.Databases;
using Shoko.Server.Models.Internal;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Telemetry.Database;
using Shoko.Server.Utilities;

namespace Shoko.Server.Repositories.Cached;

public class AuthTokensRepository(DatabaseFactory databaseFactory, ILogger<AuthTokensRepository> logger) : BaseCachedRepository<AuthTokens, int>(databaseFactory)
{
    private PocoIndex<int, AuthTokens, string>? _tokens;

    private PocoIndex<int, AuthTokens, int>? _userIDs;

    protected override int SelectKey(AuthTokens entity)
        => entity.AuthID;

    public override void PopulateIndexes()
    {
        _tokens = Cache.CreateIndex(a => a.Token);
        _userIDs = Cache.CreateIndex(a => a.UserID);
    }

    public AuthTokens? GetByToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || !Guid.TryParse(token, out var guid))
            return null;

        var tokens = Ready(_tokens).GetMultiple(guid.ToString("D").ToLowerInvariant().Trim()).ToList();
        var auth = tokens.FirstOrDefault();
        if (tokens.Count > 1)
        {
            tokens.Remove(auth!);
            Delete(tokens);
        }

        // An expired token is unknown from the moment it expires. It is removed, and its
        // removal announced, by the expired token cleanup (`UserService.InvalidateExpiredApiTokens`),
        // not here on the authentication path.
        if (auth is { ExpiresAt: not null } && auth.ExpiresAt.Value < DateTime.Now)
            return null;

        return auth;
    }

    /// <summary>
    ///   Records that a token was used, writing it at most once per
    ///   <see cref="AuthTokens.LastUsedPrecision"/>. The write happens in the
    ///   background, so a request that uses the token never waits on it.
    /// </summary>
    /// <param name="token">The token.</param>
    public void RecordUse(AuthTokens token)
    {
        var now = DateTime.Now;
        if (!IsUseDue(token.LastUsedAt, now))
            return;

        PersistUseInBackground(token, now);
    }

    /// <summary>
    ///   Patches the use onto the cached token, then writes it in the
    ///   background. A held write lock then never
    ///   holds the request that used the token: the call is system bookkeeping
    ///   the caller's actor must not ride along on, and a write that is lost to
    ///   a failure or a shutdown only leaves the last use a few minutes stale,
    ///   for the next use of the token to rewrite. Only the column is updated
    ///   and the cache is left alone, so a token removed in the meantime stays
    ///   removed.
    /// </summary>
    /// <param name="token">The cached token.</param>
    /// <param name="lastUsedAt">When it was used.</param>
    private void PersistUseInBackground(AuthTokens token, DateTime lastUsedAt)
    {
        // Patched first, so the requests arriving meanwhile see it and do not write again.
        token.LastUsedAt = lastUsedAt;

        using var __ = DetachedFlow.Suppress();

        var (authID, userID) = (token.AuthID, token.UserID);
        _ = Task.Run(() =>
        {
            var span = DatabaseTelemetry.StartRepositorySpan("save", nameof(AuthTokens), 1);
            try
            {
                using var session = _databaseFactory.SessionFactory.OpenSession();
                using var transaction = session.BeginTransaction();
                session.CreateQuery($"update {nameof(AuthTokens)} set {nameof(AuthTokens.LastUsedAt)} = :lastUsedAt where {nameof(AuthTokens.AuthID)} = :authID")
                    .SetParameter("lastUsedAt", lastUsedAt, NHibernateUtil.DateTime)
                    .SetParameter("authID", authID)
                    .ExecuteUpdate();
                transaction.Commit();
                DatabaseTelemetry.FinishRepositorySpan(span);
            }
            catch (Exception ex)
            {
                DatabaseTelemetry.FinishRepositorySpan(span, ex);
                logger.LogDebug(ex, "Could not record the use of an API token. (User={UserID})", userID);
            }
        });
    }

    /// <summary>
    ///   Whether a use is written: never recorded before, or the recorded one
    ///   at least <see cref="AuthTokens.LastUsedPrecision"/> old.
    /// </summary>
    /// <param name="lastUsedAt">The use recorded last.</param>
    /// <param name="now">Now.</param>
    /// <returns><c>true</c> to write it.</returns>
    internal static bool IsUseDue(DateTime? lastUsedAt, DateTime now)
        => lastUsedAt is not { } lastUsed || now - lastUsed >= AuthTokens.LastUsedPrecision;

    public bool DeleteAllWithUserID(int id)
    {
        var ids = Ready(_userIDs).GetMultiple(id);
        ids.ForEach(Delete);
        return ids.Count > 0;
    }

    public bool DeleteWithToken(string token)
    {
        if (string.IsNullOrEmpty(token))
            return false;

        var tokens = Ready(_tokens).GetMultiple(token);
        Delete(tokens);
        return tokens.Count > 0;
    }

    public IReadOnlyList<AuthTokens> GetAllByToken(string token)
        => Ready(_tokens).GetMultiple(token);

    public IReadOnlyList<AuthTokens> GetByUserID(int userID)
        => Ready(_userIDs).GetMultiple(userID);

    public AuthTokens CreateNewApiKey(ShokoUser user, string device)
        => CreateNewApiKey(user, device, out _, out _);

    /// <summary>
    ///   Hands back the user's permanent token for the device, or creates one,
    ///   removing any other permanent tokens of the device and tokens with no
    ///   key.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="device">The device name, matched ignoring case.</param>
    /// <param name="created">Whether a new token was created.</param>
    /// <param name="removedDuplicates">The other permanent tokens of the device that were removed.</param>
    /// <returns>The token.</returns>
    public AuthTokens CreateNewApiKey(ShokoUser user, string device, out bool created, out IReadOnlyList<AuthTokens> removedDuplicates)
    {
        created = false;
        var allTokensForUser = Ready(_userIDs).GetMultiple(user.ID);
        var existingTokens = allTokensForUser
            .Where(a => !a.ExpiresAt.HasValue && !string.IsNullOrEmpty(a.Token) && a.DeviceName.Trim().Equals(device.Trim(), StringComparison.InvariantCultureIgnoreCase))
            .ToList();
        var invalidTokens = allTokensForUser
            .Where(a => string.IsNullOrEmpty(a.Token))
            .ToList();
        removedDuplicates = existingTokens.Skip(1).ToList();
        invalidTokens.AddRange(removedDuplicates);

        Delete(invalidTokens);

        var validToken = existingTokens.FirstOrDefault();
        if (!string.IsNullOrEmpty(validToken?.Token.ToLowerInvariant().Trim()))
            return validToken!;

        var token = new AuthTokens
        {
            UserID = user.ID,
            DeviceName = device.Trim(),
            Token = Guid.NewGuid().ToString().ToLowerInvariant().Trim(),
            CreatedAt = DateTime.Now,
        };

        Save(token);
        created = true;

        return token;
    }

    public AuthTokens CreateExpiringApiKey(ShokoUser user, string device, DateTime expiresAt)
    {
        var token = new AuthTokens
        {
            UserID = user.ID,
            DeviceName = device.Trim(),
            Token = Guid.NewGuid().ToString().ToLowerInvariant().Trim(),
            ExpiresAt = expiresAt,
            CreatedAt = DateTime.Now,
        };

        Save(token);

        return token;
    }
}
