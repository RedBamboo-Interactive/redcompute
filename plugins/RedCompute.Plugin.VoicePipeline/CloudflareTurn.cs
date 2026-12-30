using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

internal static class CloudflareTurn
{
    internal static readonly Uri Origin = new("https://rtc.live.cloudflare.com");
    // Cloudflare disconnects a call soon after its credential expires, and the native peer cannot take a new one
    // mid-call, so ask for the longest it grants: 48 hours.
    private const int TtlSeconds = 172_800;
    internal const string Udp = "turn:turn.cloudflare.com:3478?transport=udp";
    internal const string Tls = "turns:turn.cloudflare.com:443?transport=tcp";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 16 * 1024,
    };

    internal static bool ValidKeyId(string id)
        => id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static async Task<VoiceRelayCredentials> MintAsync(string id, string secret, bool supportsAlternateTurnPorts, CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var browser = await MintOneAsync(id, secret, browser: true, supportsAlternateTurnPorts, ct).ConfigureAwait(false);
        var native = await MintOneAsync(id, secret, browser: false, supportsAlternateTurnPorts: false, ct).ConfigureAwait(false);
        if (browser.Username == native.Username || browser.Credential == native.Credential)
            throw InvalidCredentials();
        return new(browser, native, startedAt.AddSeconds(TtlSeconds));
    }

    private static async Task<VoiceIceServer> MintOneAsync(string id, string secret, bool browser,
        bool supportsAlternateTurnPorts, CancellationToken ct)
    {
        if (!ValidKeyId(id)) throw InvalidCredentials();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Origin, $"/v1/turn/keys/{id}/credentials/generate-ice-servers"))
        {
            Content = JsonContent.Create(new { ttl = TtlSeconds }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("TURN credential generation failed");
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return Parse(document.RootElement, browser, secret, supportsAlternateTurnPorts);
    }

    internal static VoiceIceServer Parse(JsonElement body, bool browser, string secret, bool supportsAlternateTurnPorts = false)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("iceServers", out var servers) || servers.ValueKind != JsonValueKind.Array)
            throw InvalidCredentials();
        VoiceIceServer? selected = null;
        foreach (var server in servers.EnumerateArray())
        {
            if (server.ValueKind != JsonValueKind.Object
                || !server.TryGetProperty("urls", out var urls) || urls.ValueKind != JsonValueKind.Array)
                throw InvalidCredentials();
            var allowed = urls.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()).Where(url => url switch
                {
                    Udp => true,
                    Tls => browser,
                    "turn:turn.cloudflare.com:443?transport=udp"
                    or "turn:turn.cloudflare.com:3478?transport=tcp"
                    or "turn:turn.cloudflare.com:80?transport=tcp"
                    or "turns:turn.cloudflare.com:5349?transport=tcp" => browser && supportsAlternateTurnPorts,
                    _ => false,
                })
                .Select(url => url!).Distinct(StringComparer.Ordinal).ToArray();
            if (allowed.Length == 0) continue;
            if (selected is not null || (browser && !supportsAlternateTurnPorts && allowed.Length != 2))
                throw InvalidCredentials();
            selected = new(allowed, ReadCredential(server, "username", secret), ReadCredential(server, "credential", secret));
        }
        return selected ?? throw InvalidCredentials();
    }

    private static string ReadCredential(JsonElement server, string name, string secret)
    {
        if (!server.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 and <= 512 } text
            || text.Any(c => c is < '!' or > '~') || text == secret)
            throw InvalidCredentials();
        return text;
    }

    private static InvalidOperationException InvalidCredentials() => new("TURN returned invalid ICE credentials");
}
