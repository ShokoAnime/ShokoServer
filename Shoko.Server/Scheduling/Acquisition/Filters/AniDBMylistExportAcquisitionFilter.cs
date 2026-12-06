using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Connectivity.Services;
using Shoko.QueueProcessor;
using Shoko.QueueProcessor.Abstractions;
using Shoko.Server.Providers.AniDB.Suspensions;
using Shoko.Server.Scheduling.Acquisition.Attributes;

namespace Shoko.Server.Scheduling.Acquisition.Filters;

/// <summary>
/// Holds back the jobs marked <see cref="AniDBMylistExportAttribute"/> while
/// the <see cref="AnidbMylistSuspensionProvider"/> is suspended, so the MyList
/// syncs wait for the export instead of failing. The MyList entry jobs, which
/// go over UDP, are not held.
/// </summary>
public sealed class AniDBMylistExportAcquisitionFilter : IAcquisitionFilter, IDisposable
{
    private readonly ISuspensionService _suspensionService;

    private readonly Type[] _types;

    private bool _isSuspended;

    /// <summary>
    /// Creates the filter over the scanned job types.
    /// </summary>
    /// <param name="suspensionService">Tells whether the MyList export is suspended.</param>
    public AniDBMylistExportAcquisitionFilter(ISuspensionService suspensionService)
        : this(suspensionService, null) { }

    /// <summary>
    /// Creates the filter.
    /// </summary>
    /// <param name="suspensionService">Tells whether the MyList export is suspended.</param>
    /// <param name="jobTypeRegistry">
    /// The registered job types, which add the closed generic job types no assembly scan finds.
    /// </param>
    public AniDBMylistExportAcquisitionFilter(ISuspensionService suspensionService, QueueJobTypeRegistry? jobTypeRegistry)
    {
        _suspensionService = suspensionService;
        _types = MarkedJobTypes.Find<AniDBMylistExportAttribute>(jobTypeRegistry);
        _suspensionService.SuspensionChanged += OnSuspensionChanged;
        _isSuspended = IsSuspended();
    }

    /// <inheritdoc />
    public void Dispose()
        => _suspensionService.SuspensionChanged -= OnSuspensionChanged;

    /// <inheritdoc />
    public Type? WatchedAttributeType => typeof(AniDBMylistExportAttribute);

    /// <inheritdoc />
    public IEnumerable<Type> GetTypesToExclude() => _isSuspended ? _types : [];

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    private void OnSuspensionChanged(object? sender, EventArgs e)
    {
        var isSuspended = IsSuspended();
        if (isSuspended == _isSuspended)
            return;

        _isSuspended = isSuspended;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsSuspended()
        => _suspensionService.GetAll().Any(status => status.Provider.Provider is AnidbMylistSuspensionProvider && status.IsSuspended);
}
