using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Api.Endpoints;

internal static class WorkspaceSaveNoticeEndpoint
{
    internal static void Map(WebApplication app, CapabilityRegistry registry, SessionInputQueueService queue,
        IHostContainment containment)
    {
        app.MapPost(WorkspaceSaveParticipation.Route, async (HttpContext context) =>
        {
            if (!SettingsEndpoints.IsRedLeafService(context.User)
                || context.User.FindFirst(ExecutionIdentityClaims.TokenUseClaim) is not null
                || context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer))
                return Results.StatusCode(403);

            if (context.Request.ContentLength is not (> 0 and <= 4096))
                return Results.StatusCode(413);
            LocalWorkspaceSaveNotice? notice;
            try { notice = await context.Request.ReadFromJsonAsync<LocalWorkspaceSaveNotice>(context.RequestAborted); }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                return Results.BadRequest();
            }
            if (notice is not { Outcome.IsValid: true, Writer.IsValid: true })
                return Results.BadRequest();

            var active = registry.FindProviders<ISessionProvider>()
                .SelectMany(provider => provider.GetSessions(100_000, includeDismissed: true));
            var item = await queue.AdmitWorkspaceSaveNoticeAsync(notice, active, containment, context.RequestAborted);
            return item is null ? Results.StatusCode(409) : Results.Accepted();
        });
    }
}
