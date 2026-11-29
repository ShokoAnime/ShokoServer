using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Settings;

namespace Shoko.Server.Services;

public class RelocationPresetMigrationService(
    IVideoRelocationService relocationService,
    IRelocationPresetManager presetManager,
    IConfigurationService configurationService,
    ISettingsProvider settingsProvider,
    ILogger<RelocationPresetMigrationService> logger)
{
    public void MigrateFailedPresets()
    {
        var basePath = GetFailedMigrationsBasePath();
        if (!Directory.Exists(basePath))
            return;

        ProcessScripts(basePath, Path.Combine(basePath, "RenamerScript"));
        ProcessConfigs(basePath, Path.Combine(basePath, "RenamerConfig"));
        // Importing the last file removes the emptied folders, the base one included.
        if (Directory.Exists(basePath))
            LogExistingErrorFiles(basePath);
        CleanupEmptyDirs(basePath, basePath);
    }

    private string GetFailedMigrationsBasePath()
    {
        var settings = settingsProvider.GetSettings();
        var dirPath = settings.Database.DatabaseBackupDirectory;
        return Path.Combine(
            string.IsNullOrWhiteSpace(dirPath)
                ? ApplicationPaths.StaticDataPath
                : Path.Combine(ApplicationPaths.StaticDataPath, dirPath),
            "failed_migrations"
        );
    }

    private void LogExistingErrorFiles(string basePath)
    {
        foreach (var errorFile in Directory.GetFiles(basePath, "*.error", SearchOption.AllDirectories))
            logger.LogWarning("Failed migration preset file still pending manual resolution: {Path}", errorFile);
    }

    private void ProcessScripts(string basePath, string categoryDir)
    {
        if (!Directory.Exists(categoryDir))
            return;

        foreach (var typeDir in Directory.GetDirectories(categoryDir))
        {
            var typeName = Path.GetFileName(typeDir);
            var provider = FindProvider(typeName);
            if (provider is null)
                continue;

            foreach (var file in GetPendingFiles(typeDir, ".txt"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var script = File.ReadAllText(file, Encoding.UTF8);
                    var config = configurationService.New(provider.ConfigurationInfo!) as IRelocationProviderConfiguration;
                    provider.ConfigurationInfo!.Type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(b => b.Name == "Script")
                        ?.SetValue(config, script);
                    presetManager.StorePreset(provider.Provider, name, config);
                    logger.LogInformation("Re-imported failed migration preset: {File}", file);
                    DeleteImported(file);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to re-import failed migration preset: {File}", file);
                    MoveAsideAsError(file);
                }
            }

            CleanupEmptyDirs(typeDir, basePath);
        }
    }

    private void ProcessConfigs(string basePath, string categoryDir)
    {
        if (!Directory.Exists(categoryDir))
            return;

        foreach (var typeDir in Directory.GetDirectories(categoryDir))
        {
            var typeName = Path.GetFileName(typeDir);
            var provider = FindProvider(typeName);
            if (provider is null)
                continue;

            foreach (var file in GetPendingFiles(typeDir, ".messagepack"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    // Read by name: the packed settings name the plugin's exact old version, which a newer build never matches.
                    var dropped = new List<KeyValuePair<string, string>>();
                    var config = LegacyRenamerSettings.CarryOverPackedSettings(configurationService, provider, bytes, dropped);
                    if (dropped.Count > 0)
                        logger.LogWarning(
                            "Re-imported {File} without settings the renamer no longer has. Dropped: {Dropped}",
                            file,
                            string.Join(", ", dropped.Select(a => a.Key + "=" + a.Value))
                        );
                    presetManager.StorePreset(provider.Provider, name, config);
                    logger.LogInformation("Re-imported failed migration preset: {File}", file);
                    DeleteImported(file);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to re-import failed migration preset: {File}", file);
                    MoveAsideAsError(file);
                }
            }

            CleanupEmptyDirs(typeDir, basePath);
        }
    }

    private static string[] GetPendingFiles(string typeDir, string extension)
    {
        var pending = Directory.GetFiles(typeDir, "*" + extension);
        // A file of the same name written since is newer than the one moved aside, which must not overwrite it.
        var errors = Directory.GetFiles(typeDir, "*.error")
            .Where(file => !File.Exists(Path.ChangeExtension(file, extension)));
        return pending.Concat(errors).ToArray();
    }

    private static void DeleteImported(string file)
    {
        File.Delete(file);
        // An earlier attempt of the same name moved aside is superseded by this one.
        var errorFile = Path.ChangeExtension(file, ".error");
        if (File.Exists(errorFile))
            File.Delete(errorFile);
    }

    private static void MoveAsideAsError(string file)
    {
        var errorFile = Path.ChangeExtension(file, ".error");
        if (string.Equals(file, errorFile, StringComparison.OrdinalIgnoreCase))
            return;

        if (File.Exists(errorFile))
            File.Delete(errorFile);
        File.Move(file, errorFile);
    }

    private RelocationProviderInfo? FindProvider(string typeName)
        => typeName == WebAOMRenamerMigration.LegacyProviderTypeName
            ? relocationService.GetProviderInfo(WebAOMRenamerMigration.ProviderID)
            : relocationService.GetAvailableProviders().FirstOrDefault(p => p.Provider.GetType().FullName == typeName);

    private void CleanupEmptyDirs(string path, string basePath)
    {
        if (!Directory.Exists(path))
            return;

        try
        {
            var stopAt = Path.GetDirectoryName(Path.GetFullPath(basePath));
            var dir = new DirectoryInfo(path);
            while (dir.Parent is not null && !string.Equals(dir.FullName, stopAt, StringComparison.OrdinalIgnoreCase) && !dir.EnumerateFileSystemInfos().Any())
            {
                var parent = dir.Parent;
                dir.Delete();
                dir = parent;
            }
        }
        catch
        {
            // ignore
        }
    }
}
