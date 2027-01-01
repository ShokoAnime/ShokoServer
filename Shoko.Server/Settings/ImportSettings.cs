using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using NLog;
using Shoko.Abstractions.Config.Attributes;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;
using Shoko.Abstractions.Utilities;

namespace Shoko.Server.Settings;

public class ImportSettings
{
    private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// List of video file extensions to import.
    /// </summary>
    [Visibility(Size = DisplayElementSize.Large)]
    [DefaultValue(new[]
    {
        "MKV", "AVI",
        "MP4", "MOV",
        "OGM", "WMV",
        "MPG", "MPEG",
        "MK3D", "M4V",
        "WEBM",
    })]
    [List(UniqueItems = true, Sortable = true)]
    public List<string> VideoExtensions
    {
        get;
        set => field = value
            .Select(ext => "." + ext.ToLowerInvariant().TrimStart('.').Trim())
            .Distinct()
            .Except([string.Empty, null!])
            .ToList();
    } =
    [
        "MKV",
        "AVI",
        "MP4",
        "MOV",
        "OGM",
        "WMV",
        "MPG",
        "MPEG",
        "MK3D",
        "M4V",
        "WEBM",
    ];

    /// <summary>
    /// List of regular expression patterns to exclude any files that match on the full path.
    /// </summary>
    [Display(Name = "Exclude Regex Patterns")]
    [DefaultValue(new[]
    {
        @"[\\\/]\$RECYCLE\.BIN[\\\/]", @"[\\\/]\.Recycle\.Bin[\\\/]",
        @"[\\\/]\.Trash-\d+[\\\/]"
    })]
    [List(UniqueItems = true, Sortable = true)]
    public List<string> Exclude
    {
        get;
        set
        {
            _internalExcludeRegexes = null;
            field = value
                .Select(ext => string.IsNullOrWhiteSpace(ext) ? string.Empty : ext)
                .Distinct()
                .Except([string.Empty, null!])
                .ToList();
        }
    } =
    [
        @"[\\\/]\$RECYCLE\.BIN[\\\/]", @"[\\\/]\.Recycle\.Bin[\\\/]", @"[\\\/]\.Trash-\d+[\\\/]"
    ];

    private List<BoundedRegex>? _internalExcludeRegexes;

    /// <summary>
    /// List of regular expression instances to exclude any files that match on the full path.
    /// </summary>
    /// <remarks>
    /// A pattern that runs out of time stops excluding anything, so the files it was meant to
    /// catch are let in, until the settings are saved again.
    /// </remarks>
    [JsonIgnore]
    internal IReadOnlyList<BoundedRegex> ExcludeExpressions
    {
        get
        {
            if (_internalExcludeRegexes is not null)
                return _internalExcludeRegexes;

            var excludes = new List<BoundedRegex>();
            foreach (var exclusion in Exclude)
            {
                try
                {
                    var regex = new BoundedRegex(exclusion, RegexOptions.Compiled);
                    excludes.Add(regex);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Unable to compile exclusion regular expression: {0}", exclusion);
                }
            }

            return _internalExcludeRegexes = excludes;
        }
    }

    /// <summary>
    /// Invalidate the cached compiled exclude regular expressions, so they are
    /// rebuilt from <see cref="Exclude"/> on the next access.
    /// </summary>
    public void ResetExcludeRegexes() => _internalExcludeRegexes = null;

    /// <summary>
    /// Determines if we should clean up the managed folder structure when doing
    /// a scan of the folder by default if it's not overridden on a per job
    /// basis.
    /// </summary>
    [Display(Name = "Clean Up Structure on Managed Folder Scan")]
    public bool CleanUpStructure { get; set; } = false;

    /// <summary>
    /// Check the file size when scanning managed folders. This has a higher
    /// cost than not checking the file size, as it will check the file size on
    /// EVERY file in the folder at the path to scan.
    /// </summary>
    [Display(Name = "Check File Size on Managed Folder Scan")]
    public bool CheckFileSize { get; set; } = false;

    /// <summary>
    /// Max auto-scan attempts per file for unrecognized files.
    /// </summary>
    [Badge("Advanced", Theme = DisplayColorTheme.Primary)]
    [Visibility(Size = DisplayElementSize.Small, Advanced = true)]
    [Display(Name = "Max auto-scan attempts per file")]
    [DefaultValue(15)]
    [Range(0, 100)]
    public int MaxAutoScanAttemptsPerFile { get; set; } = 15;

    /// <summary>
    /// Use the existing episode watched status when importing files. Falls back to
    /// the episode-level watched record, so replacing a watched release (e.g. TV
    /// with blu-ray) after deleting the watched copy keeps the new file watched.
    /// </summary>
    [Display(Name = "Use Existing Watched Status")]
    public bool UseExistingFileWatchedStatus { get; set; } = true;

    /// <summary>
    /// Automatically delete duplicate files on import after hashing them.
    /// </summary>
    [Display(Name = "Automatically Delete Duplicates on Import")]
    public bool AutomaticallyDeleteDuplicatesOnImport { get; set; } = false;

    /// <summary>
    /// Count locations that are the same file on disk, hard links of each other
    /// and symbolic links with the file they point to, as one file group of a video
    /// rather than as duplicates.
    /// </summary>
    [Display(Name = "Group Linked Files")]
    public bool GroupLinkedFiles { get; set; } = true;

    /// <summary>
    /// Check if a file is currently being written to when reacting to events in the file watcher.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(Advanced = true)]
    [Display(Name = "Use File Lock Checking")]
    [RequiresRestart]
    [DefaultValue(true)]
    public bool FileLockChecking { get; set; } = true;

    /// <summary>
    /// Time between each check to see if a file is currently being written to.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(
        Advanced = true,
        DisableWhenMemberIsSet = nameof(FileLockChecking),
        DisableWhenSetTo = false
    )]
    [Display(Name = "File Lock Wait Time (ms)")]
    [RequiresRestart]
    [DefaultValue(4_000)]
    [Range(1_000, 60_000)]
    public int FileLockWaitTimeMS { get; set; } = 4_000;

    /// <summary>
    /// For file systems without proper locking, with this option enabled, Shoko
    /// will try to use a more aggressive method to check if a file is currently
    /// being written to.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(Advanced = true)]
    [Display(Name = "Use Aggressive File Lock Checking")]
    [RequiresRestart]
    [DefaultValue(true)]
    public bool AggressiveFileLockChecking { get; set; } = true;

    /// <summary>
    /// Time between each check to see if a file is currently being written to.
    /// </summary>
    [Visibility(
        Advanced = true,
        Size = DisplayElementSize.Small,
        DisableWhenMemberIsSet = nameof(AggressiveFileLockChecking),
        DisableWhenSetTo = false
    )]
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Display(Name = "Aggressive File Lock Wait Time (seconds)")]
    [RequiresRestart]
    [DefaultValue(8)]
    [Range(0, 60)]
    public int AggressiveFileLockWaitTimeSeconds { get; set; } = 8;

    /// <summary>
    /// Skip disk space checks during the move/rename of files.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(Advanced = true)]
    [Display(Name = "Skip Disk Space Checks")]
    [DefaultValue(false)]
    public bool SkipDiskSpaceChecks { get; set; }

    /// <summary>
    /// Optional. Custom path to MediaInfo executable.
    /// </summary>
    [Badge("Advanced", Theme = DisplayColorTheme.Primary)]
    [Visibility(Size = DisplayElementSize.Full, Advanced = true)]
    [Display(Name = "Override MediaInfo Path")]
    [DefaultValue(null)]
    public string? MediaInfoPath { get; set; }

    /// <summary>
    /// Timeout for wait for MediaInfo to finish scanning a file before killing
    /// it.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(Size = DisplayElementSize.Small, Advanced = true)]
    [Display(Name = "MediaInfo Timeout (minutes)")]
    [DefaultValue(5)]
    [Range(1, 60)]
    public int MediaInfoTimeoutMinutes { get; set; } = 5;

    /// <summary>
    /// The most memory MediaInfo may take while reading a file, in megabytes,
    /// or 0 for no limit. A file it cannot read within it is left without
    /// media info, rather than running the server out of memory. Not applied
    /// on Windows.
    /// </summary>
    [Badge("Debug", Theme = DisplayColorTheme.Warning)]
    [Visibility(Size = DisplayElementSize.Small, Advanced = true)]
    [Display(Name = "MediaInfo Memory Limit (MB)")]
    [DefaultValue(2048)]
    [Range(0, 65536)]
    public int MediaInfoMemoryLimitMB { get; set; } = 2048;
}
