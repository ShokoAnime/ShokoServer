using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.User;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;
using Shoko.Server.API.SignalR.Models;
using Shoko.Server.Services;
using Shoko.Server.Utilities;

namespace Shoko.Server.API.SignalR.Aggregate;

/// <summary>
/// The <c>relocation</c> feed, for admins only: relocation presets being
/// stored, updated and deleted, as <c>relocation:preset.stored</c>,
/// <c>relocation:preset.updated</c> and <c>relocation:preset.deleted</c>, and
/// preview scan progress as <c>relocation:preview.changed</c>.
/// </summary>
public class RelocationEventEmitter : BaseEventEmitter, IDisposable
{
    public override string Name => "relocation";

    private static readonly TimeSpan ThrottleWindow = TimeSpan.FromMilliseconds(250);

    private readonly IRelocationPresetManager _presetManager;

    private readonly RelocationPreviewManager _previewManager;

    private readonly ILogger<RelocationEventEmitter> _logger;

    private readonly Lock _throttleGate = new();

    private readonly Timer _trailingTimer;

    private readonly Dictionary<Guid, ScanThrottleState> _throttleStates = [];

    private bool _disposed;

    private sealed class ScanThrottleState
    {
        public DateTimeOffset LastSendAt { get; set; } = DateTimeOffset.MinValue;

        public RelocationPreviewStatusSnapshot? PendingSnapshot { get; set; }

        public DateTimeOffset? NextSendAt { get; set; }
    }

    public RelocationEventEmitter(
        IHubContext<AggregateHub> hub,
        IRelocationPresetManager presetManager,
        RelocationPreviewManager previewManager,
        ILogger<RelocationEventEmitter> logger
    ) : base(hub)
    {
        _presetManager = presetManager;
        _previewManager = previewManager;
        _logger = logger;
        using (DetachedFlow.Suppress())
            _trailingTimer = new Timer(OnTrailingTick, null, Timeout.Infinite, Timeout.Infinite);
        _presetManager.PresetStored += OnPresetStored;
        _presetManager.PresetUpdated += OnPresetUpdated;
        _presetManager.PresetDeleted += OnPresetDeleted;
        _previewManager.StatusChanged += OnPreviewStatusChanged;
    }

    public void Dispose()
    {
        _presetManager.PresetStored -= OnPresetStored;
        _presetManager.PresetUpdated -= OnPresetUpdated;
        _presetManager.PresetDeleted -= OnPresetDeleted;
        _previewManager.StatusChanged -= OnPreviewStatusChanged;
        lock (_throttleGate)
        {
            _disposed = true;
            _throttleStates.Clear();
            _trailingTimer.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    protected override bool CanConnect(IUser user)
        => user.IsAdmin;

    /// <inheritdoc/>
    protected override object[] GetInitialMessages()
        => _previewManager.GetLatestStatus() is { } latest
            ? [new RelocationPreviewStatusSignalRModel(latest)]
            : [];

    private void OnPresetStored(object? sender, RelocationPresetEventArgs e)
        => Send("preset.stored", e);

    private void OnPresetUpdated(object? sender, RelocationPresetEventArgs e)
        => Send("preset.updated", e);

    private void OnPresetDeleted(object? sender, RelocationPresetEventArgs e)
        => Send("preset.deleted", e);

    private void OnPreviewStatusChanged(object? sender, RelocationPreviewStatusSnapshot snapshot)
    {
        var sendNow = false;
        var now = DateTimeOffset.UtcNow;

        lock (_throttleGate)
        {
            if (_disposed)
                return;

            if (snapshot.State is not RelocationPreviewState.Running)
            {
                _throttleStates.Remove(snapshot.ScanID);
                sendNow = true;
            }
            else
            {
                if (!_throttleStates.TryGetValue(snapshot.ScanID, out var state))
                    _throttleStates[snapshot.ScanID] = state = new();

                var elapsed = now - state.LastSendAt;
                if (elapsed >= ThrottleWindow)
                {
                    state.LastSendAt = now;
                    state.PendingSnapshot = null;
                    state.NextSendAt = null;
                    sendNow = true;
                }
                else
                {
                    state.PendingSnapshot = snapshot;
                    state.NextSendAt ??= state.LastSendAt + ThrottleWindow;
                }
            }

            RescheduleTrailingTimerLocked(now);
        }

        if (sendNow)
            _ = SendPreviewAsync(snapshot);
    }

    private void OnTrailingTick(object? _)
    {
        List<RelocationPreviewStatusSnapshot>? toSend = null;
        var now = DateTimeOffset.UtcNow;

        lock (_throttleGate)
        {
            if (_disposed)
                return;

            foreach (var state in _throttleStates.Values)
            {
                if (state.PendingSnapshot is null || state.NextSendAt is null || state.NextSendAt > now)
                    continue;

                toSend ??= [];
                toSend.Add(state.PendingSnapshot);
                state.PendingSnapshot = null;
                state.NextSendAt = null;
                state.LastSendAt = now;
            }

            RescheduleTrailingTimerLocked(now);
        }

        if (toSend is null)
            return;

        foreach (var snapshot in toSend)
            _ = SendPreviewAsync(snapshot);
    }

    private void RescheduleTrailingTimerLocked(DateTimeOffset now)
    {
        DateTimeOffset? earliest = null;
        foreach (var state in _throttleStates.Values)
        {
            if (state.PendingSnapshot is null || state.NextSendAt is not { } next)
                continue;

            if (earliest is null || next < earliest.Value)
                earliest = next;
        }

        if (earliest is { } target)
        {
            var delay = target - now;
            _trailingTimer.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _trailingTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private async void Send(string subject, RelocationPresetEventArgs e)
    {
        try
        {
            await SendAsync(subject, new RelocationPresetSignalRModel(e));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while sending the '{Subject}' event.", subject);
        }
    }

    private async Task SendPreviewAsync(RelocationPreviewStatusSnapshot snapshot)
    {
        try
        {
            await SendAsync("preview.changed", new RelocationPreviewStatusSignalRModel(snapshot));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while sending the 'preview.changed' event.");
        }
    }
}
