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
            if (!IsLocalKernel(context))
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
            if (queue.RetainWorkspaceSaveToolNotice(notice, active, containment))
                return Results.Accepted();
            var item = await queue.AdmitWorkspaceSaveNoticeAsync(notice, active, containment, context.RequestAborted);
            return item is null ? Results.StatusCode(409) : Results.Accepted();
        });

        app.MapPost("/nodes/internal/workspace-save-tool-result", async (HttpContext context) =>
        {
            if (!IsLocalKernel(context)) return Results.StatusCode(403);
            if (context.Request.ContentLength is not (> 0 and <= 12_288)) return Results.StatusCode(413);

            WorkspaceSaveToolQuery? query;
            try { query = await context.Request.ReadFromJsonAsync<WorkspaceSaveToolQuery>(context.RequestAborted); }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                return Results.BadRequest();
            }
            return query is { IsValid: true }
                ? Results.Ok(queue.ReadWorkspaceSaveToolNotices(query))
                : Results.BadRequest();
        });
    }

    private static bool IsLocalKernel(HttpContext context) =>
        SettingsEndpoints.IsRedLeafService(context.User)
        && context.User.FindFirst(ExecutionIdentityClaims.TokenUseClaim) is null
        && context.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);
}
