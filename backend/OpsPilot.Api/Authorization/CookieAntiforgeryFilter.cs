using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace OpsPilot.Api.Authorization;

/// <summary>Requires an antiforgery token for unsafe requests authenticated by the browser session cookie.</summary>
public sealed class CookieAntiforgeryFilter(IAntiforgery antiforgery, IWebHostEnvironment environment) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var request = context.HttpContext.Request;
        if (environment.IsDevelopment() || HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return;

        // Internal endpoints use the service-token scheme and must not need a browser-only antiforgery cookie.
        if (context.HttpContext.User.Identity?.AuthenticationType != CookieAuthenticationDefaults.AuthenticationScheme)
            return;

        try
        {
            await antiforgery.ValidateRequestAsync(context.HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "The antiforgery token is missing or invalid.",
                Type = "https://opspilot.local/problems/antiforgery_validation_failed",
            })
            {
                StatusCode = StatusCodes.Status400BadRequest,
            };
        }
    }
}
