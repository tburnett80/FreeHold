using FreeHold.Core.Managers;
using FreeHold.Core.Telemetry;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace FreeHold.Api.Http;

/// <summary>Lets only users who have been let in reach the controller. Runs on every request.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireAccessAttribute() : TypeFilterAttribute(typeof(AccessFilter));

/// <summary>Lets only the admins named in the settings reach the controller. Runs on every request.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RequireAdminAttribute() : TypeFilterAttribute(typeof(AdminFilter));

internal sealed class AccessFilter(IAccessManager access) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;

        // Someone not signed in is refused by the authorization policy before this runs.
        var state = await access.CheckAsync(http.User.GetSignInProfile(), http.RequestAborted);
        var (code, detail) = state switch
        {
            AccessState.Pending => ("approval_pending", "An admin has not approved your access yet."),
            AccessState.Declined => ("access_declined", "An admin declined your access."),
            AccessState.Removed => ("access_removed", "An admin removed your access."),
            _ => (null, null),
        };
        if (code is not null)
        {
            FreeHoldSignals.AccessRefused(code);
            context.Result = Refusals.Forbidden(code, detail!);
        }
    }
}

internal sealed class AdminFilter(IAccessManager access) : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!access.IsAdmin(context.HttpContext.User.GetSignInProfile()))
        {
            context.Result = Refusals.Forbidden("admin_required", "Only an admin can do this.");
        }
    }
}

internal static class Refusals
{
    public static ObjectResult Forbidden(string code, string detail)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Forbidden",
            Detail = detail,
            Extensions = { ["code"] = code },
        };
        return new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" },
        };
    }
}
