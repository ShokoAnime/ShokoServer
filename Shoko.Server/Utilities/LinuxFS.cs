using System;
using Microsoft.Extensions.DependencyInjection;
using Mono.Unix;
using Mono.Unix.Native;
using Shoko.Abstractions.Core.Services;
using Shoko.Server.Services;

#pragma warning disable CS0618
namespace Shoko.Server.Utilities;

public static class LinuxFS
{
    private static bool CanRun()
    {
        return Environment.OSVersion.Platform == PlatformID.MacOSX || Environment.OSVersion.Platform == PlatformID.Unix;
    }

    public static void SetLinuxPermissions(string path, long uid, long gid, int mode)
    {
        if (!CanRun())
            return;

        // The process's own IDs are read without looking the user up: a
        // container may run as an ID with no account, which a lookup refuses.
        // if uid is not valid (<0), skip
        // if uid = 0 (trying to set as root), and we are not root, then set it to the current user
        // if uid = 0 and we are root, then nothing changes, and it can use those values
        if (uid == 0 && Syscall.getuid() is var realUid and not 0)
            uid = realUid;

        if (gid == 0 && Syscall.getgid() is var realGid and not 0)
            gid = realGid;

        var file = new UnixFileInfo(path);
        var newMode = (FileAccessPermissions)Convert.ToInt32(mode.ToString(), 8);
        // new user ID is valid (>= 0) and has changed (or same for group ID)
        var shouldChangeOwner = uid >= 0 && uid != file.OwnerUserId || gid >= 0 && file.OwnerGroupId != gid;
        // mode is valid and different
        var shouldChangePermissions = mode > 0 && file.FileAccessPermissions != newMode;

        // if we didn't change anything, then return
        if (!shouldChangeOwner && !shouldChangePermissions) return;

        var fileWatcherService = ISystemService.StaticServices.GetRequiredService<FileWatcherService>();
        fileWatcherService.AddFileWatcherExclusion(path);
        try
        {
            if (shouldChangeOwner) file.SetOwner(uid, gid);
            if (shouldChangePermissions) file.FileAccessPermissions = newMode;

            // guarantee immediate flush
            file.Refresh();
        }
        finally
        {
            fileWatcherService.RemoveFileWatcherExclusion(path);
        }
    }
}
