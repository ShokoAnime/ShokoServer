using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Shoko.Server.Databases.Health;

namespace Shoko.Server.API.Annotations;

/// <summary>
///   Answers <c>503 Service Unavailable</c> when an action fails because the
///   core's database file is corrupt, or because a write was refused while
///   the database is read-only for that reason.
/// </summary>
/// <remarks>
///   A corruption seen here turns the database read-only, as one seen by a
///   repository or a job does. Applied to every controller, plugins' included.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class DatabaseReadOnlyAttribute : ExceptionFilterAttribute
{
    /// <summary>
    ///   Turns a corruption or a refused write into a <c>503</c> answer.
    /// </summary>
    /// <param name="context">What the action threw.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
    public override void OnException(ExceptionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ExceptionHandled || !DatabaseHealth.Instance.Report(context.Exception, $"the request {context.HttpContext.Request.Method} {context.HttpContext.Request.Path}", coreOnly: true))
            return;

        context.Result = new ObjectResult(new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = DatabaseReadOnlyException.ReadOnlyMessage,
            Detail = DatabaseHealth.Instance.State?.Reason,
        })
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable,
        };
        context.ExceptionHandled = true;
    }
}
