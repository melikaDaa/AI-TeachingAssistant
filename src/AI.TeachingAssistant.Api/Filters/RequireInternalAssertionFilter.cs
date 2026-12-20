using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AI.TeachingAssistant.Api;

// Keep this skip-list aligned with InternalAssertionMiddleware (/api/account, /api/images, /health)
// so [AllowAnonymous] actions there are not forced through the HMAC bridge check.
public sealed class RequireInternalAssertionFilter : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()) return;
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/account") ||
            context.HttpContext.Request.Path.StartsWithSegments("/api/images") ||
            context.HttpContext.Request.Path.StartsWithSegments("/health")) return;

        if (!context.HttpContext.Items.ContainsKey("InternalAssertionValidated"))
            context.Result = new UnauthorizedResult();
    }
}
