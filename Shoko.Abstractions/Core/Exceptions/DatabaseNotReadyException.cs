using System;

namespace Shoko.Abstractions.Core.Exceptions;

/// <summary>
///   Thrown when something reads the server's data before the server has
///   loaded its database, such as a plugin's own listener answering a request
///   while the server is still starting. Wait for
///   <see cref="Services.ISystemService.AboutToStart"/> or
///   <see cref="Services.ISystemService.Started"/> before reading.
/// </summary>
/// <param name="message">Message.</param>
public class DatabaseNotReadyException(string? message = null)
    : InvalidOperationException(message ?? "The database is not loaded yet; wait for the server to start.");
