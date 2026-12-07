using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Server.Extensions;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Repositories;

#pragma warning disable CS0618
namespace Shoko.Server.API.v3.Models.Shoko;

public class User
{
    /// <summary>
    /// The UserID, this is used in a lot of v1 and v2 endpoints, and it's needed for editing or removing a user
    /// </summary>
    [Required]
    public int ID { get; set; }

    /// <summary>
    /// Pretty Self-explanatory. It's the Username of the user
    /// </summary>
    [Required]
    public string Username { get; set; }

    /// <summary>
    /// Is the user an admin. Admins can perform all operations, including modification of users
    /// </summary>
    [Required]
    public bool IsAdmin { get; set; }

    /// <summary>
    /// This is a list of services that the user is set to use. AniDB, and Plex, for example
    /// </summary>
    [JsonProperty(ItemConverterType = typeof(StringEnumConverter))]
    [Required]
    public List<CommunitySite> CommunitySites { get; set; }

    /// <summary>
    /// Restricted tags. Any group/series containing any of these tags will be
    /// rendered inaccessible to the user.
    /// </summary>
    [Required]
    public List<int> RestrictedTags { get; set; }

    /// <summary>
    /// The user's avatar as a base64 encoded data url if available. Otherwise
    /// an empty string.
    /// </summary>
    [Required]
    public string Avatar { get; set; }

    /// <summary>
    /// The user's Plex usernames.
    /// </summary>
    [Required]
    public string PlexUsernames { get; set; }

    public User(IUser user) : this((ShokoUser)user) { }

    public User(ShokoUser user)
    {
        ID = user.ID;
        Username = user.Username;
        IsAdmin = user.IsAdmin == 1;
        CommunitySites = [];
        if (user.IsAniDBUser == 1)
            CommunitySites.Add(CommunitySite.AniDB);
        if (!string.IsNullOrEmpty(user.PlexToken))
            CommunitySites.Add(CommunitySite.Plex);

        RestrictedTags = user.GetHideTags()
            .Select(tag => tag.TagID)
            .ToList();

        Avatar = GetAvatarAsDataUrl(user);

        PlexUsernames = user.PlexUsers ?? string.Empty;
    }

    /// <summary>
    /// The user's avatar, their preferred primary image, as a base64 data url,
    /// or an empty string when they have none.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>The data url.</returns>
    private static string GetAvatarAsDataUrl(ShokoUser user)
    {
        if ((user as IWithPrimaryImage).PrimaryImage is not { IsAvailable: true } primaryImage)
            return string.Empty;

        try
        {
            using var stream = primaryImage.GetStream();
            if (stream is null)
                return string.Empty;

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return $"data:{primaryImage.ContentType};base64,{Convert.ToBase64String(memory.ToArray())}";
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public class Input
    {
        public class CreateUserBody : CreateOrUpdateUserBody
        {
            /// <summary>
            /// The new password.
            /// </summary>
            /// <remarks>
            /// Shoko is NOT secure, so don't assume this password is safe or even necessary to access the account.
            /// </remarks>
            [MaxLength(1024,
                ErrorMessage =
                    "Password cannot be longer than 1024 characters. Why the fuck do you need more than 1024 characters in your password?")]
            [Required(ErrorMessage = "Password is required", AllowEmptyStrings = true)]
            public string? Password { get; set; } = string.Empty;

            public User? Save(ModelStateDictionary modelState, bool isAdmin = false)
            {
                if (RestrictedTags is not null && !isAdmin)
                    modelState.AddModelError(nameof(RestrictedTags), "Only admins are allowed to change the restricted tags for users.");

                if (CommunitySites is not null && !isAdmin)
                    modelState.AddModelError(nameof(CommunitySites), "Only admins are allowed to change the community sites for users.");

                if (IsAdmin.HasValue && !isAdmin)
                    modelState.AddModelError(nameof(IsAdmin), "Only admins are allowed to change the admin status of users.");

                if (!modelState.IsValid)
                    return null;

                try
                {
                    var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
                    var initialData = new UserUpdate();
                    if (Username is not null)
                        initialData.Username = Username;
                    if (Password is not null)
                        initialData.Password = Password;
                    if (IsAdmin.HasValue)
                        initialData.IsAdmin = IsAdmin.Value;
                    if (CommunitySites is not null)
                        initialData.IsAnidbUser = CommunitySites.Contains(CommunitySite.AniDB);
                    if (RestrictedTags is not null)
                        initialData.RestrictedTags = RestrictedTags
                            .Select(RepoFactory.AniDB_Tag.GetByTagID)
                            .WhereNotNull()
                            .Cast<IAnidbTag>()
                            .ToList();
                    var imageManager = ISystemService.StaticServices.GetRequiredService<IImageManager>();
                    var avatar = UploadAvatar(imageManager, modelState);
                    if (!modelState.IsValid)
                        return null;

                    // This will throw a validation error of something is invalid.
                    var user = (ShokoUser)service.CreateUser(initialData)
                        .ConfigureAwait(false)
                        .GetAwaiter()
                        .GetResult();
                    ApplyAvatar(imageManager, user, avatar);

                    // Extra handling for things not exposed to the plugin API
                    // and probably never will.
                    if (PlexUsernames is not null)
                    {
                        var newPlexUsernames = string.IsNullOrWhiteSpace(PlexUsernames) ? null : PlexUsernames;
                        if (user.PlexUsers != newPlexUsernames)
                        {
                            user.PlexUsers = newPlexUsernames;
                            RepoFactory.ShokoUser.Save(user);
                        }
                    }

                    return new User(user);
                }
                catch (GenericValidationException ex)
                {
                    foreach (var (key, errors) in ex.ValidationErrors)
                        foreach (var value in errors)
                            modelState.AddModelError(key, value);

                    return null;
                }
            }
        }

        public class CreateOrUpdateUserBody
        {
            /// <summary>
            /// Uploads the avatar the body carries, before the user is saved, so
            /// an image that cannot be read stops the save.
            /// </summary>
            /// <param name="imageManager">The image manager.</param>
            /// <param name="modelState">Where to put why the image was refused.</param>
            /// <returns>The uploaded image, or <c>null</c> when there is none to set.</returns>
            protected IImage? UploadAvatar(IImageManager imageManager, ModelStateDictionary modelState)
            {
                if (Avatar is not { Length: > 0 } avatar)
                    return null;

                try
                {
                    return imageManager.UploadImage(Encoding.UTF8.GetBytes(avatar));
                }
                catch (ArgumentException ex)
                {
                    modelState.AddModelError(nameof(Avatar), ex.Message);
                    return null;
                }
            }

            /// <summary>
            /// Sets the uploaded avatar as the user's preferred primary image, or
            /// clears it when the body sent an empty one.
            /// </summary>
            /// <param name="imageManager">The image manager.</param>
            /// <param name="user">The saved user.</param>
            /// <param name="avatar">The uploaded avatar, if any.</param>
            protected void ApplyAvatar(IImageManager imageManager, ShokoUser user, IImage? avatar)
            {
                if (Avatar is null)
                    return;

                if (avatar is not null)
                    imageManager.SetPreferredImageForEntity(user, ImageEntityType.Primary, avatar);
                else if (imageManager.GetImageCrossReferencesForEntity(user, new() { ImageType = ImageEntityType.Primary, LinkedEntityImages = false, IsPreferred = true })
                    .FirstOrDefault() is { } crossReference)
                    imageManager.UnsetPreferredImageForEntity(crossReference);
            }

            /// <summary>
            /// The user's new name. Must not be empty or only white-spaces,
            /// hold control characters or line breaks, or be longer than 100
            /// characters.
            /// </summary>
            [MaxLength(100, ErrorMessage = "Username cannot be longer than 100 characters.")]
            public string? Username { get; set; }

            /// <summary>
            /// Change the user admin status. The viewer must have admin access
            /// yo change this.
            /// </summary>
            public bool? IsAdmin { get; set; }

            /// <summary>
            /// The updated list of services that the user can use. The viewer
            /// must have admin access to change these.
            /// </summary>
            public List<CommunitySite>? CommunitySites { get; set; }

            /// <summary>
            /// The updated restricted tags for the user. The viewer must have
            /// admin access to change these.
            /// </summary>
            public List<int>? RestrictedTags { get; set; }

            /// <summary>
            /// The new user's avatar image, base64 encoded. Set to an empty
            /// string to remove the current avatar image.
            /// </summary>
            public string? Avatar { get; set; } = null;

            /// <summary>
            /// The new user's Plex usernames.
            /// </summary>
            public string? PlexUsernames { get; set; }

            public virtual User? MergeWithExisting(IUser user, ModelStateDictionary modelState, bool isAdmin = false)
                => MergeWithExisting((ShokoUser)user, modelState, isAdmin);

            public virtual User? MergeWithExisting(ShokoUser user, ModelStateDictionary modelState, bool isAdmin = false)
            {
                if (RestrictedTags is not null && !isAdmin)
                    modelState.AddModelError(nameof(RestrictedTags), "Only admins are allowed to change the restricted tags for users.");

                if (CommunitySites is not null && !isAdmin)
                    modelState.AddModelError(nameof(CommunitySites), "Only admins are allowed to change the community sites for users.");

                if (IsAdmin.HasValue && user.IsAdminUser() != IsAdmin.Value)
                {
                    if (isAdmin)
                    {
                        var allAdmins = RepoFactory.ShokoUser.GetAll().Where(a => a.IsAdminUser()).ToList();
                        allAdmins.Remove(user);
                        if (allAdmins.Count < 1)
                            modelState.AddModelError(nameof(IsAdmin), "There must be at least one admin user.");
                    }
                    else
                    {
                        modelState.AddModelError(nameof(IsAdmin), "Only admins are allowed to change the admin status of users.");
                    }
                }

                if (!modelState.IsValid)
                    return null;

                try
                {
                    var service = ISystemService.StaticServices.GetRequiredService<IUserService>();
                    var updateData = new UserUpdate();
                    if (Username is not null)
                        updateData.Username = Username;
                    if (IsAdmin.HasValue)
                        updateData.IsAdmin = IsAdmin.Value;
                    if (CommunitySites is not null)
                        updateData.IsAnidbUser = CommunitySites.Contains(CommunitySite.AniDB);
                    if (RestrictedTags is not null)
                        updateData.RestrictedTags = RestrictedTags
                            .Select(RepoFactory.AniDB_Tag.GetByTagID)
                            .WhereNotNull()
                            .Cast<IAnidbTag>()
                            .ToList();
                    var imageManager = ISystemService.StaticServices.GetRequiredService<IImageManager>();
                    var avatar = UploadAvatar(imageManager, modelState);
                    if (!modelState.IsValid)
                        return null;

                    // This will throw a validation error of something is invalid.
                    user = (ShokoUser)service.UpdateUser(user, updateData)
                        .ConfigureAwait(false)
                        .GetAwaiter()
                        .GetResult();
                    ApplyAvatar(imageManager, user, avatar);

                    // Extra handling for things not exposed to the plugin API
                    // and probably never will.
                    if (PlexUsernames is not null)
                    {
                        var newPlexUsernames = string.IsNullOrWhiteSpace(PlexUsernames) ? null : PlexUsernames;
                        if (user.PlexUsers != newPlexUsernames)
                        {
                            user.PlexUsers = newPlexUsernames;
                            RepoFactory.ShokoUser.Save(user);
                        }
                    }

                    return new User(user);
                }
                catch (GenericValidationException ex)
                {
                    foreach (var (key, errors) in ex.ValidationErrors)
                        foreach (var value in errors)
                            modelState.AddModelError(key, value);

                    return null;
                }
            }
        }

        public class ChangePasswordBody
        {
            public ChangePasswordBody()
            {
                Password = "";
                RevokeAPIKeys = true;
            }

            /// <summary>
            /// Password
            /// </summary>
            /// <value></value>
            [MaxLength(1024,
                ErrorMessage =
                    "Password cannot be longer than 1024 characters. Why the fuck do you need more than 1024 characters in your password?")]
            [Required(ErrorMessage = "Password is required", AllowEmptyStrings = true)]
            public string Password { get; set; }

            /// <summary>
            /// Revoke all previous active API keys for the user.
            /// </summary>
            /// <value></value>
            [DefaultValue(true)]
            public bool RevokeAPIKeys { get; set; }
        }
    }
}
