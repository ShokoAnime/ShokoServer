using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Relocation;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.Models.Shoko;
using Shoko.Server.Utilities;

namespace Shoko.Server.Services;

/// <summary>
///   State of a server-side relocation preview scan.
/// </summary>
public enum RelocationPreviewState
{
    Running = 0,
    Completed = 1,
    Cancelled = 2,
    Failed = 3,
}

/// <summary>
///   Snapshot of a relocation preview scan's progress and outcome.
/// </summary>
public sealed record RelocationPreviewStatusSnapshot(
    Guid ScanID,
    RelocationPreviewState State,
    int CheckedCount,
    int TotalCount,
    int ChangedCount,
    int ErrorCount,
    DateTime StartedAt,
    DateTime? EndedAt,
    string? ErrorMessage
);

/// <summary>
///   Lightweight stored result for a single file from a preview scan.
/// </summary>
public sealed record RelocationPreviewEntry(
    int FileID,
    int? FileLocationID,
    string? PresetName,
    int? ManagedFolderID,
    bool IsSuccess,
    bool IsRelocated,
    string? RelativePath,
    string? AbsolutePath,
    string? ErrorMessage
);

/// <summary>
///   Manages background relocation preview scans with progress reporting,
///   cancellation, and retained results for paged retrieval.
/// </summary>
public sealed class RelocationPreviewManager : IDisposable
{
    private const int MaxRetainedSessions = 5;

    private readonly IVideoService _videoService;

    private readonly Func<IVideoFile, IRelocationPreset, bool, bool, bool, CancellationToken, RelocationResponse> _previewEvaluator;

    private readonly Func<VideoLocal, VideoLocal_Place?> _resolvePlace;

    private readonly ILogger<RelocationPreviewManager> _logger;

    private readonly Lock _sessionsLock = new();

    private readonly Dictionary<Guid, ScanSession> _sessions = [];

    private Guid? _latestScanID;

    private bool _disposed;

    /// <summary>
    ///   Initializes a new instance of <see cref="RelocationPreviewManager"/>.
    /// </summary>
    public RelocationPreviewManager(
        IVideoService videoService,
        IVideoRelocationService relocationService,
        ILogger<RelocationPreviewManager> logger
    ) : this(
        videoService,
        (file, preset, move, rename, allowInsideDestination, ct) =>
            ((VideoRelocationService)relocationService).ProcessPreset(file, preset, move, rename, allowInsideDestination, ct),
        logger
    )
    { }

    internal RelocationPreviewManager(
        IVideoService videoService,
        Func<IVideoFile, IRelocationPreset, bool, bool, bool, CancellationToken, RelocationResponse> previewEvaluator,
        ILogger<RelocationPreviewManager> logger,
        Func<VideoLocal, VideoLocal_Place?>? resolvePlace = null
    )
    {
        _videoService = videoService;
        _previewEvaluator = previewEvaluator;
        _resolvePlace = resolvePlace ?? (static video => video.FirstResolvedPlace);
        _logger = logger;
    }

    /// <summary>
    ///   Raised whenever a preview scan starts, advances, completes, fails,
    ///   or is cancelled.
    /// </summary>
    public event EventHandler<RelocationPreviewStatusSnapshot>? StatusChanged;

    /// <summary>
    ///   Gets the status of the most recent preview scan, if any.
    /// </summary>
    public RelocationPreviewStatusSnapshot? GetLatestStatus()
    {
        lock (_sessionsLock)
        {
            return _latestScanID is { } id && _sessions.TryGetValue(id, out var session)
                ? session.Snapshot()
                : null;
        }
    }

    /// <summary>
    ///   Gets the status of a specific preview scan, if it exists.
    /// </summary>
    public RelocationPreviewStatusSnapshot? GetStatus(Guid scanID)
    {
        lock (_sessionsLock)
        {
            return _sessions.TryGetValue(scanID, out var session) ? session.Snapshot() : null;
        }
    }

    /// <summary>
    ///   Starts a new background relocation preview scan over the given files.
    /// </summary>
    public RelocationPreviewStatusSnapshot StartScan(
        IReadOnlyList<int> fileIDs,
        IRelocationPreset preset,
        bool move,
        bool rename,
        bool allowRelocationInsideDestination,
        bool changesOnly = true
    )
    {
        var session = new ScanSession(
            Guid.NewGuid(),
            [.. fileIDs],
            preset,
            move,
            rename,
            allowRelocationInsideDestination,
            changesOnly
        );

        lock (_sessionsLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sessions[session.ScanID] = session;
            _latestScanID = session.ScanID;
            EvictOldSessionsLocked();
        }

        var initial = session.Snapshot();
        RaiseStatusChanged(initial);

        using (DetachedFlow.Suppress())
            _ = Task.Run(() => RunScan(session));

        return initial;
    }

    /// <summary>
    ///   Cancels a running preview scan, keeping any results collected so far.
    /// </summary>
    public RelocationPreviewStatusSnapshot? CancelScan(Guid scanID)
    {
        ScanSession? session;
        lock (_sessionsLock)
        {
            if (!_sessions.TryGetValue(scanID, out session))
                return null;
        }

        var snapshot = session.Cancel();
        if (snapshot is not null)
        {
            RaiseStatusChanged(snapshot);
            return snapshot;
        }

        return session.Snapshot();
    }

    /// <summary>
    ///   Cancels a preview scan if running and removes its stored results.
    /// </summary>
    public bool RemoveScan(Guid scanID)
    {
        ScanSession? session;
        lock (_sessionsLock)
        {
            if (!_sessions.Remove(scanID, out session))
                return false;

            if (_latestScanID == scanID)
                _latestScanID = _sessions.Values.OrderByDescending(s => s.StartedAt).FirstOrDefault()?.ScanID;
        }

        session.MarkRemovedAndCancel();
        return true;
    }

    /// <summary>
    ///   Gets a page of results from a preview scan. Pass <paramref name="pageSize"/>
    ///   of <c>0</c> to return all retained entries.
    /// </summary>
    public (RelocationPreviewStatusSnapshot Status, IReadOnlyList<RelocationPreviewEntry> Items, int Total)? GetResults(
        Guid scanID,
        int page = 1,
        int pageSize = 100
    )
    {
        ScanSession? session;
        lock (_sessionsLock)
        {
            if (!_sessions.TryGetValue(scanID, out session))
                return null;
        }

        return session.ReadResults(page, pageSize);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<ScanSession> toDispose;
        lock (_sessionsLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            toDispose = [.. _sessions.Values];
            _sessions.Clear();
            _latestScanID = null;
        }

        foreach (var session in toDispose)
            session.MarkRemovedAndCancel();
    }

    private void RunScan(ScanSession session)
    {
        var presetName = session.Preset is IStoredRelocationPreset stored ? stored.Name : null;
        var token = session.Token;
        try
        {
            foreach (var videoID in session.FileIDs)
            {
                if (!ProcessScanFile(session, videoID, presetName, token))
                    return;
            }

            FinishAndNotify(session, RelocationPreviewState.Completed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FinishAndNotify(session, RelocationPreviewState.Cancelled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Relocation preview scan {ScanID} failed unexpectedly.", session.ScanID);
            FinishAndNotify(session, RelocationPreviewState.Failed, ex.Message);
        }
        finally
        {
            session.CompleteLoop();
        }
    }

    private bool ProcessScanFile(ScanSession session, int videoID, string? presetName, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            FinishAndNotify(session, RelocationPreviewState.Cancelled);
            return false;
        }

        var entry = PreviewSingle(videoID, session, presetName, token);
        if (token.IsCancellationRequested)
        {
            FinishAndNotify(session, RelocationPreviewState.Cancelled);
            return false;
        }

        if (session.TryRecord(entry) is { } snapshot)
            RaiseStatusChanged(snapshot);

        return true;
    }

    private void FinishAndNotify(ScanSession session, RelocationPreviewState state, string? errorMessage = null)
    {
        if (session.TryFinish(state, errorMessage) is { } finished)
            RaiseStatusChanged(finished);
    }

    private RelocationPreviewEntry PreviewSingle(
        int videoID,
        ScanSession session,
        string? presetName,
        CancellationToken cancellationToken
    )
    {
        if (_videoService.GetVideoByID(videoID) is not VideoLocal video)
        {
            return new(
                videoID,
                null,
                presetName,
                null,
                IsSuccess: false,
                IsRelocated: false,
                null,
                null,
                $"Unable to find File with ID {videoID}"
            );
        }

        var videoFile = _resolvePlace(video);
        if (videoFile is null)
        {
            videoFile = video.FirstValidPlace;
            return new(
                videoID,
                null,
                presetName,
                null,
                IsSuccess: false,
                IsRelocated: false,
                null,
                null,
                videoFile is not null
                    ? $"Unable to find any resolvable File.Location for File with ID {videoID}. Found valid but non-resolvable File.Location \"{videoFile.Path}\" with ID {videoFile.ID}."
                    : $"Unable to find any resolvable File.Location for File with ID {videoID}."
            );
        }

        RelocationResponse response;
        try
        {
            response = _previewEvaluator(
                videoFile,
                session.Preset,
                session.Move,
                session.Rename,
                session.AllowRelocationInsideDestination,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            response = RelocationResponse.FromError($"An error occurred while trying to find a new file location: {ex.Message}", ex);
        }

        return new(
            videoID,
            videoFile.ID,
            presetName,
            response.ManagedFolder?.ID,
            response.Success,
            response.Moved || response.Renamed,
            response.RelativePath,
            response.AbsolutePath,
            response.Error?.Message
        );
    }

    private void EvictOldSessionsLocked()
    {
        var finished = _sessions.Values
            .Where(s => !s.IsRunning)
            .OrderByDescending(s => s.StartedAt)
            .Skip(MaxRetainedSessions)
            .ToList();
        foreach (var old in finished)
        {
            _sessions.Remove(old.ScanID);
            old.MarkRemovedAndCancel();
        }
    }

    private void RaiseStatusChanged(RelocationPreviewStatusSnapshot snapshot)
        => StatusChanged?.Invoke(this, snapshot);

    private sealed class ScanSession(
        Guid scanID,
        IReadOnlyList<int> fileIDs,
        IRelocationPreset preset,
        bool move,
        bool rename,
        bool allowRelocationInsideDestination,
        bool changesOnly
    )
    {
        private readonly Lock _lock = new();

        private readonly CancellationTokenSource _cts = new();

        private readonly List<RelocationPreviewEntry> _results = [];

        private RelocationPreviewState _state = RelocationPreviewState.Running;

        private int _checkedCount;

        private int _changedCount;

        private int _errorCount;

        private DateTime? _endedAt;

        private string? _errorMessage;

        private bool _inFlight = true;

        private bool _removed;

        private bool _ctsDisposed;

        public Guid ScanID { get; } = scanID;

        public IReadOnlyList<int> FileIDs { get; } = fileIDs;

        public IRelocationPreset Preset { get; } = preset;

        public bool Move { get; } = move;

        public bool Rename { get; } = rename;

        public bool AllowRelocationInsideDestination { get; } = allowRelocationInsideDestination;

        public bool ChangesOnly { get; } = changesOnly;

        public DateTime StartedAt { get; } = DateTime.UtcNow;

        public CancellationToken Token => _cts.Token;

        public bool IsRunning
        {
            get
            {
                lock (_lock)
                    return _state is RelocationPreviewState.Running;
            }
        }

        public RelocationPreviewStatusSnapshot Snapshot()
        {
            lock (_lock)
                return SnapshotLocked();
        }

        public RelocationPreviewStatusSnapshot? TryRecord(RelocationPreviewEntry entry)
        {
            lock (_lock)
            {
                if (_removed || _state is not RelocationPreviewState.Running)
                    return null;

                _checkedCount++;
                if (!entry.IsSuccess)
                    _errorCount++;
                else if (entry.IsRelocated)
                    _changedCount++;

                if (!ChangesOnly || !entry.IsSuccess || entry.IsRelocated)
                    _results.Add(entry);

                return SnapshotLocked();
            }
        }

        public RelocationPreviewStatusSnapshot? TryFinish(RelocationPreviewState state, string? errorMessage = null)
        {
            lock (_lock)
            {
                if (_removed || _state is not RelocationPreviewState.Running)
                    return null;

                _state = state;
                _endedAt = DateTime.UtcNow;
                _errorMessage = errorMessage;
                return SnapshotLocked();
            }
        }

        public (RelocationPreviewStatusSnapshot Status, IReadOnlyList<RelocationPreviewEntry> Items, int Total) ReadResults(int page, int pageSize)
        {
            lock (_lock)
            {
                var total = _results.Count;
                List<RelocationPreviewEntry> items;
                if (pageSize <= 0)
                {
                    items = [.. _results];
                }
                else
                {
                    var skip = (long)Math.Max(0, page - 1) * pageSize;
                    items = skip >= total
                        ? []
                        : _results.Skip((int)skip).Take(pageSize).ToList();
                }

                return (SnapshotLocked(), items, total);
            }
        }

        public RelocationPreviewStatusSnapshot? Cancel()
        {
            lock (_lock)
            {
                if (_removed || _state is not RelocationPreviewState.Running)
                    return null;

                _state = RelocationPreviewState.Cancelled;
                _endedAt = DateTime.UtcNow;
                if (!_ctsDisposed)
                    _cts.Cancel();

                return SnapshotLocked();
            }
        }

        public void MarkRemovedAndCancel()
        {
            lock (_lock)
            {
                if (_removed)
                    return;

                _removed = true;
                if (_state is RelocationPreviewState.Running)
                {
                    _state = RelocationPreviewState.Cancelled;
                    _endedAt = DateTime.UtcNow;
                }

                if (!_ctsDisposed)
                {
                    _cts.Cancel();
                    if (!_inFlight)
                    {
                        _cts.Dispose();
                        _ctsDisposed = true;
                    }
                }
            }
        }

        public void CompleteLoop()
        {
            lock (_lock)
            {
                _inFlight = false;
                if (_removed && !_ctsDisposed)
                {
                    _cts.Dispose();
                    _ctsDisposed = true;
                }
            }
        }

        private RelocationPreviewStatusSnapshot SnapshotLocked()
            => new(ScanID, _state, _checkedCount, FileIDs.Count, _changedCount, _errorCount, StartedAt, _endedAt, _errorMessage);
    }
}
