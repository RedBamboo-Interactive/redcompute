using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.ModelDigest;

/// <summary>
/// Fetches the model digest's public sources live and keeps them in memory only: upstream
/// answers for at most an hour, account usage for at most a minute, a failure for a minute.
/// Nothing is written to disk, so a restart fetches everything fresh. Requests carry a generic
/// User-Agent and no user, installation or cookie.
/// </summary>
internal sealed class ModelDigestService
{
    internal const string LeaderboardUrl = "https://benchlm.ai/data/leaderboard.json";
    internal const string TopUrl = "https://benchlm.ai/api/data/leaderboard";
    internal const string VeniceUrl = "https://api.venice.ai/api/v1/models?type=text";
    internal const string PricingUrl = "https://benchlm.ai/data/pricing.json";
    internal const string WokeyUsageUrl = "https://wokey.ai/api/usage-limits";
    internal const string WokeyAntigravityUrl = ModelDigestBuilder.WokeyAntigravityUrl;

    internal static readonly TimeSpan UpstreamTtl = TimeSpan.FromHours(1);
    internal static readonly TimeSpan UsageTtl = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    private const string UserAgent = "Mozilla/5.0 (compatible; model-digest/1.0)";

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SharedFetch<BenchLmLeaderboard> _leaderboard;
    private readonly SharedFetch<IReadOnlyList<BenchLmTopRow>> _top;
    private readonly SharedFetch<IReadOnlyDictionary<string, DigestPrice>> _venice;
    private readonly SharedFetch<IReadOnlyDictionary<string, BenchLmPrice>> _pricing;
    private readonly SharedFetch<IReadOnlyDictionary<string, WokeyPlanMeasure>> _wokey;
    private readonly SharedFetch<IReadOnlyDictionary<string, GooglePlanValue>> _antigravity;
    private readonly ConcurrentDictionary<string, (IProviderUsageSource Source, SharedFetch<ProviderUsageSnapshot> Fetch)> _usage =
        new(StringComparer.OrdinalIgnoreCase);

    public ModelDigestService(HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            AllowAutoRedirect = false,
        })
        {
            Timeout = FetchTimeout,
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        _leaderboard = Upstream(LeaderboardUrl, BenchLmFeed.ParseFull);
        _top = Upstream(TopUrl, BenchLmFeed.ParseTop);
        _venice = Upstream(VeniceUrl, VeniceFeed.ParsePricing);
        _pricing = Upstream(PricingUrl, BenchLmFeed.ParsePricing);
        _wokey = Upstream(WokeyUsageUrl, WokeyFeed.ParseUsageLimits);
        _antigravity = Upstream(WokeyAntigravityUrl, html => WokeyFeed.ParseAntigravity(html)
            ?? throw new FormatException("the API value table did not match the expected layout"));
    }

    private SharedFetch<T> Upstream<T>(string url, Func<string, T> parse) where T : class
        => new(async ct =>
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
            return parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }, UpstreamTtl, FailureTtl, FetchTimeout, _time);

    public async Task<ModelDigestResponse> BuildAsync(
        IReadOnlyList<QualityTier> tiers,
        IReadOnlyList<QualityMode> modes,
        IReadOnlyList<DigestProvider> providers,
        IReadOnlyDictionary<string, IProviderUsageSource> usageSources,
        CancellationToken ct)
    {
        var leaderboard = _leaderboard.GetAsync(ct);
        var top = _top.GetAsync(ct);
        var venice = providers.Any(p => p.Venice && !p.Local) ? _venice.GetAsync(ct) : null;
        var pricing = _pricing.GetAsync(ct);
        var wokey = _wokey.GetAsync(ct);
        var antigravity = _antigravity.GetAsync(ct);

        // Pace is only shown beside a plan, so usage is read only for providers that name one.
        var usageReads = providers
            .Where(provider => !provider.Local && provider.Plan is not null
                && usageSources.ContainsKey(provider.Slug))
            .Select(provider => (provider.Slug, Task: Usage(provider.Slug, usageSources[provider.Slug]).GetAsync(ct)))
            .ToArray();

        await Task.WhenAll(leaderboard, top, pricing, wokey, antigravity).ConfigureAwait(false);
        await Task.WhenAll(usageReads.Select(read => read.Task)).ConfigureAwait(false);

        var usage = usageReads.ToDictionary(read => read.Slug, read => read.Task.Result.Value, StringComparer.OrdinalIgnoreCase);
        var upstreams = new DigestUpstreams(leaderboard.Result, top.Result, pricing.Result, wokey.Result, antigravity.Result,
            venice is null ? null : await venice.ConfigureAwait(false));
        return ModelDigestBuilder.Build(tiers, modes, providers, upstreams, usage, _time.GetUtcNow());
    }

    private SharedFetch<ProviderUsageSnapshot> Usage(string provider, IProviderUsageSource source)
    {
        // Keyed by provider; a re-registered usage source gets a fresh cache.
        return _usage.AddOrUpdate(provider, _ => Create(),
            (_, existing) => ReferenceEquals(existing.Source, source) ? existing : Create()).Fetch;

        (IProviderUsageSource, SharedFetch<ProviderUsageSnapshot>) Create()
            => (source, new SharedFetch<ProviderUsageSnapshot>(
                ct => source.GetProviderUsageAsync(false, ct), UsageTtl, FailureTtl, FetchTimeout, _time));
    }
}
