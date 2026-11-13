using DocuMind.Domain.Common;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Http;

/// <summary>
/// Base of every controller. A controller is a thin adapter: it turns the HTTP request into one command or query, runs the
/// use-case handler and turns the <see cref="Result"/> back into HTTP. Who may call it is declared with attributes on the
/// action (<c>[Authorize]</c>, <c>[AllowAnonymous]</c>, the folder-access attributes); no rule lives in the controller body.
/// </summary>
[ApiController]
public abstract class ApiControllerBase : ControllerBase
{
    /// <summary>The ProblemDetails answer for a failed use case. The only place a controller maps an error to a status code.</summary>
    protected static IActionResult ProblemFor(Error error) => error.ToProblem().AsActionResult();
}
