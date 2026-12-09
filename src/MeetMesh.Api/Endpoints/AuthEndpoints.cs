using System.Security.Claims;
using MeetMesh.Api.Auth;
using MeetMesh.Core.Data;
using MeetMesh.Core.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using NodaTime;

namespace MeetMesh.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapGet("/login", (string? returnUrl) =>
        {
            var safeReturnUrl = !string.IsNullOrWhiteSpace(returnUrl) &&
                                returnUrl.StartsWith('/') &&
                                !returnUrl.StartsWith("//")
                ? returnUrl
                : "/";

            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = safeReturnUrl },
                [OpenIdConnectDefaults.AuthenticationScheme]);
        }).AllowAnonymous();

        group.MapPost("/logout", async (HttpContext httpContext) =>
        {
            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (httpContext.User.Identity?.AuthenticationType == OpenIdConnectDefaults.AuthenticationScheme)
            {
                return Results.SignOut(
                    new AuthenticationProperties { RedirectUri = "/" },
                    [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]);
            }

            return Results.Ok(new { signedOut = true });
        }).RequireAuthorization();

        group.MapGet("/me", async (
            ClaimsPrincipal principal,
            MeetMeshDbContext db,
            IClock clock,
            IOptions<KeycloakOptions> keycloakOptions,
            IOptions<MeetMeshOptions> meetMeshOptions,
            CancellationToken ct) =>
        {
            if (principal.Identity?.IsAuthenticated != true)
            {
                return Results.Ok(new
                {
                    authenticated = false,
                    useMockProviders = meetMeshOptions.Value.UseMockProviders
                });
            }

            var user = await principal.GetRequiredCurrentUserAsync(db, clock, ct);
            var isAdmin = principal.IsInRole(keycloakOptions.Value.AdminRole);

            return Results.Ok(new
            {
                authenticated = true,
                useMockProviders = meetMeshOptions.Value.UseMockProviders,
                user = new
                {
                    id = user.Id,
                    email = user.Email,
                    displayName = user.DisplayName,
                    isAdmin
                }
            });
        }).AllowAnonymous();

        return app;
    }
}
