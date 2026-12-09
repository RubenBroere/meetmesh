using Hangfire.Dashboard;
using MeetMesh.Core.Options;
using Microsoft.Extensions.Options;

namespace MeetMesh.Api.Auth;

public sealed class HangfireAdminAuthorizationFilter(IOptions<KeycloakOptions> keycloakOptions)
    : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        var httpContext = context.GetHttpContext();
        var user = httpContext.User;
        if (user.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        return user.IsInRole(keycloakOptions.Value.AdminRole);
    }
}
