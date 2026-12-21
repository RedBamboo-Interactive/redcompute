using System.Diagnostics;
using System.Net;
using RedCompute.App.Services;
using RedCompute.Core.Configuration;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>The providers listing never waits on RedLeaf once state loaded; the launch gate stays authoritative.</summary>
public sealed class ProviderListingFreshnessTests
{
    private static readonly string Seed = ProviderConfigServiceTests.AcpSeed;

    private sealed class SlowRedLeaf : HttpMessageHandler
    {
        private readonly ProviderConfigServiceTests.EntityHandler _inner = new(Seed, "{\"items\":[]}");
        public TimeSpan PluginDelay { get; set; }
        public int PluginCalls;
        public bool Disabled { get => _inner.Disabled; set => _inner.Disabled = value; }
        public bool Fail { get => _inner.PluginTimeout; set => _inner.PluginTimeout = value; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath == "/api/plugins")
            {
                Interlocked.Increment(ref PluginCalls);
                if (PluginDelay > TimeSpan.Zero) await Task.Delay(PluginDelay, ct);
            }
            return await new Invoker(_inner).Run(request, ct);
        }

        private sealed class Invoker(HttpMessageHandler h) : HttpMessageInvoker(h)
        {
            public async Task<HttpResponseMessage> Run(HttpRequestMessage r, CancellationToken ct) => await SendAsync(r, ct);
        }
    }

    private static async Task<(ProviderConfigService, SlowRedLeaf)> LoadedAsync()
    {
        var redleaf = new SlowRedLeaf();
        var service = new ProviderConfigService(new RedComputeConfig { RedLeafUrl = "http://redleaf.test" },
            (_, _) => { }, new HttpClient(redleaf));
        Assert.True(await service.InitialSyncAsync());
        redleaf.PluginCalls = 0;
        return (service, redleaf);
    }

    [Fact]
    public async Task Listing_does_not_await_a_slow_redleaf_and_refreshes_in_the_background()
    {
        var (service, redleaf) = await LoadedAsync();
        service.ListingFreshness = TimeSpan.Zero; // always stale: a refresh is due on every call
        redleaf.PluginDelay = TimeSpan.FromSeconds(3);

        var sw = Stopwatch.StartNew();
        await service.RefreshForListingAsync(default);
        sw.Stop();
        Console.WriteLine($"listing latency with a 3 s RedLeaf: {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 500, $"took {sw.ElapsedMilliseconds} ms");
        await WaitAsync(() => redleaf.PluginCalls == 1);
    }

    [Fact]
    public async Task Concurrent_listings_share_one_outstanding_refresh()
    {
        var (service, redleaf) = await LoadedAsync();
        service.ListingFreshness = TimeSpan.Zero;
        redleaf.PluginDelay = TimeSpan.FromMilliseconds(600);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.RefreshForListingAsync(default)));
        await service.RefreshForListingAsync(default); // still in flight: no second one
        await Task.Delay(900);
        Assert.Equal(1, redleaf.PluginCalls);
    }

    [Fact]
    public async Task A_fresh_state_starts_no_refresh()
    {
        var (service, redleaf) = await LoadedAsync();
        service.ListingFreshness = TimeSpan.FromMinutes(5);
        await service.RefreshForListingAsync(default);
        await Task.Delay(100);
        Assert.Equal(0, redleaf.PluginCalls);
    }

    [Fact]
    public async Task The_first_call_with_no_state_waits_but_only_up_to_the_bound()
    {
        var redleaf = new SlowRedLeaf { PluginDelay = TimeSpan.FromSeconds(5) };
        var service = new ProviderConfigService(new RedComputeConfig { RedLeafUrl = "http://redleaf.test" },
            (_, _) => { }, new HttpClient(redleaf)) { ListingFirstLoadBound = TimeSpan.FromMilliseconds(300) };
        redleaf.PluginDelay = TimeSpan.Zero;
        Assert.True(await service.InitialSyncAsync());
        typeof(ProviderConfigService).GetField("_listingRefreshedAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(service, long.MinValue); // as if no listing refresh had ever completed
        redleaf.PluginDelay = TimeSpan.FromSeconds(5);
        var sw = Stopwatch.StartNew();
        await service.RefreshForListingAsync(default);
        Assert.InRange(sw.ElapsedMilliseconds, 250, 2000);
    }

    [Fact]
    public async Task A_failed_status_read_ends_a_cached_positive_launch_answer()
    {
        var (service, redleaf) = await LoadedAsync();
        service.LaunchPositiveTtl = TimeSpan.FromMinutes(1);
        Assert.True(await service.CheckAcpExtensionForLaunchAsync(default));
        redleaf.Fail = true;
        Assert.False(await service.CheckAcpExtensionAsync(default)); // transient failure keeps the picker...
        Assert.False(await service.CheckAcpExtensionForLaunchAsync(default)); // ...never the launch
    }

    [Fact]
    public async Task A_background_refresh_that_finds_the_extension_disabled_hides_local_profiles_and_blocks_launch()
    {
        var (service, redleaf) = await LoadedAsync();
        Assert.True(await service.CheckAcpExtensionAsync(default));
        service.ListingFreshness = TimeSpan.Zero;
        service.LaunchPositiveTtl = TimeSpan.FromMinutes(1);
        Assert.True(await service.CheckAcpExtensionForLaunchAsync(default)); // caches the positive

        redleaf.Disabled = true;
        var before = redleaf.PluginCalls;
        await service.RefreshForListingAsync(default);
        await WaitAsync(() => redleaf.PluginCalls == before + 1);
        await Task.Delay(150); // the check completes after its request
        Assert.False(await service.CheckAcpExtensionForLaunchAsync(default));
    }

    [Fact]
    public async Task Launch_check_is_authoritative_negative_and_failed_answers_are_never_cached()
    {
        var (service, redleaf) = await LoadedAsync();
        service.LaunchPositiveTtl = TimeSpan.FromMinutes(1);
        redleaf.Fail = true;
        Assert.False(await service.CheckAcpExtensionForLaunchAsync(default));
        redleaf.Fail = false;
        Assert.True(await service.CheckAcpExtensionForLaunchAsync(default)); // not stuck on the failure
        Assert.Equal(2, redleaf.PluginCalls);
        Assert.True(await service.CheckAcpExtensionForLaunchAsync(default)); // short positive reuse
        Assert.Equal(2, redleaf.PluginCalls);

        service.LaunchPositiveTtl = TimeSpan.Zero; // expired: asks again, and a disabled answer blocks
        redleaf.Disabled = true;
        Assert.False(await service.CheckAcpExtensionForLaunchAsync(default));
        redleaf.Disabled = false;
        Assert.True(await service.CheckAcpExtensionForLaunchAsync(default));
    }

    [Fact]
    public async Task Concurrent_launch_checks_share_one_request()
    {
        var (service, redleaf) = await LoadedAsync();
        service.LaunchPositiveTtl = TimeSpan.Zero;
        redleaf.PluginDelay = TimeSpan.FromMilliseconds(400);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => service.CheckAcpExtensionForLaunchAsync(default)));
        Assert.All(results, Assert.True);
        Assert.Equal(1, redleaf.PluginCalls);
    }

    private static async Task WaitAsync(Func<bool> cond)
    {
        for (var i = 0; i < 100 && !cond(); i++) await Task.Delay(50);
        Assert.True(cond());
    }
}
