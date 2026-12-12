using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedCompute.App.Api.Endpoints;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public class ProviderUsageResolutionTests
{
    [Fact]
    public void ConfiguredEntitySlugResolvesToProviderUsageBackend()
    {
        var source = new UsageSource("codex");

        var resolved = UnifiedSessionEndpoints.FindProviderUsageSource(
            [source], "codex-default", "codex");

        Assert.Same(source, resolved);
    }

    [Fact]
    public void DirectProviderIdDoesNotRequireConfiguredAlias()
    {
        var source = new UsageSource("codex");

        var resolved = UnifiedSessionEndpoints.FindProviderUsageSource(
            [source], "codex", null);

        Assert.Same(source, resolved);
    }

    [Theory]
    [InlineData("nova browser", false)]
    [InlineData("agent", true)]
    [InlineData("session process of a browser token", true)]
    [InlineData("loopback browser", true)]
    [InlineData("automation", true)]
    public async Task Reset_RequiresAnInteractiveAdminBeforeProviderLookup(string caller, bool admin)
    {
        var context = new DefaultHttpContext();
        SessionRollbackTests.Identify(context, caller);
        if (admin) ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim("roles", "admin"));
        var result = await UnifiedSessionEndpoints.ResetUsageAsync(context, "codex", _ => throw new Exception());
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("nova browser")]
    [InlineData("code browser with page cause")]
    public async Task Reset_RejectsMissingKeyAndOfferThenForwardsBoth(string caller)
    {
        var context = new DefaultHttpContext();
        SessionRollbackTests.Identify(context, caller);
        ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim("roles", "admin"));
        var source = new ResetSource();
        var key = Guid.NewGuid();
        var offer = Guid.NewGuid();
        Task<IResult> Send(string body)
        {
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            return UnifiedSessionEndpoints.ResetUsageAsync(context, "codex", _ => source);
        }
        Assert.Equal(400, ((IStatusCodeHttpResult)await Send("{}")).StatusCode);
        context.Request.Headers["X-Idempotency-Key"] = key.ToString();
        Assert.Equal(400, ((IStatusCodeHttpResult)await Send("{}")).StatusCode);
        Assert.Empty(source.Calls);
        var result = await Send(JsonSerializer.Serialize(new { resetOffer = offer }));
        Assert.Equal((offer, key), Assert.Single(source.Calls));
        var response = JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);
        Assert.Equal("nothingToReset", response.GetProperty("outcome").GetString());
    }

    private sealed class ResetSource() : UsageSource("codex"), IProviderUsageReset
    {
        public List<(Guid, Guid)> Calls { get; } = [];
        public Task<ProviderResetOutcome> ResetUsageAsync(Guid offer, Guid key, CancellationToken ct)
        {
            Calls.Add((offer, key));
            return Task.FromResult(ProviderResetOutcome.NothingToReset);
        }
    }

    private class UsageSource(string providerId) : IProviderUsageSource
    {
        public string ProviderId { get; } = providerId;

        public Task<ProviderUsageSnapshot?> GetProviderUsageAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
            => Task.FromResult<ProviderUsageSnapshot?>(null);
    }
}
