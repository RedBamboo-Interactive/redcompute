using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RedCompute.Core.Configuration;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public class ConfigManager
{
    private static readonly string ConfigPath = ComputeStorage.Current.ConfigFile;

    private static readonly string ConfigDir = Path.GetDirectoryName(ConfigPath)!;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HashSet<string> _vaultedApiKeys = new(StringComparer.OrdinalIgnoreCase);

    private static string BundledBackendPath(string slug)
        => Path.Combine(AppContext.BaseDirectory, "backends", slug);

    /// <summary>The backends RedCompute ships beside its executable.</summary>
    private static readonly string[] BundledBackendSlugs = ["stt-local", "diarization-local"];

    /// <summary>
    /// True for a path that is one of RedCompute's own shipped backends: <c>&lt;install directory&gt;/backends/&lt;slug&gt;</c>.
    /// That directory is recomputed at every start, so it is never persisted (a copy written by an older build
    /// points into whichever install directory that build ran from, which a move or an update leaves behind).
    /// </summary>
    internal static bool IsBundledBackendPath(string? value) => BundledBackendSlug(value) is not null;

    /// <summary>
    /// The shipped backend's slug when <paramref name="value"/> is <c>&lt;dir&gt;/backends/&lt;slug&gt;</c>, else null.
    /// Splits on both separators by hand: <c>Path.GetFileName</c> only knows the running OS's, so a path a Linux
    /// build wrote (forward slashes) or a Windows one did (backslashes) must read the same on either.
    /// </summary>
    internal static string? BundledBackendSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Replace('/', '\\').TrimEnd('\\');
        var slash = trimmed.LastIndexOf('\\');
        if (slash <= 0) return null;
        var slug = BundledBackendSlugs.FirstOrDefault(s => s.Equals(trimmed[(slash + 1)..], StringComparison.OrdinalIgnoreCase));
        if (slug is null) return null;
        return trimmed[..slash].EndsWith(@"\backends", StringComparison.OrdinalIgnoreCase) ? slug : null;
    }

    public RedComputeConfig Config { get; private set; } = new();

    public void Load()
    {
        if (!File.Exists(ConfigPath))
        {
            Config = CreateDefault();
            Save();
            return;
        }

        try
        {
            var json = File.ReadAllText(ConfigPath);
            json = MigrateClaudeConfig(json);
            Config = JsonSerializer.Deserialize<RedComputeConfig>(json, JsonOptions) ?? CreateDefault();
        }
        catch
        {
            Config = CreateDefault();
        }

        MergeNewCapabilities();
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDir);
        var json = SerializeForPersistence(Config, _vaultedApiKeys);
        DurableFile.WriteAllText(ConfigPath, json, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void MarkApiKeyVaulted(string capabilitySlug, string providerName)
        => _vaultedApiKeys.Add(ApiKeyCoordinate(capabilitySlug, providerName));

    internal static string SerializeForPersistence(
        RedComputeConfig config, IEnumerable<string> vaultedApiKeys)
    {
        // JsonExtensionData is flattened beside ProviderConfig's declared properties.
        // Older provider manifests sometimes put a now-typed setting (for example
        // "Model") in Extra. Keep the runtime bag intact, but omit those shadow
        // entries from persisted JSON so System.Text.Json cannot emit duplicate keys.
        var shadowedExtensionData = RemoveShadowedProviderExtensionData(config);
        // RedCompute's own install directory is recomputed at start, never persisted. Only for the providers the
        // defaults fill in (a previous build refills exactly those when the value is absent); any other
        // provider keeps its path as written.
        var defaults = CreateDefault();
        var bundled = config.Capabilities
            .SelectMany(capability => capability.Value.Providers.Select(provider => (Slug: capability.Key, Name: provider.Key, Provider: provider.Value)))
            .Where(entry => IsBundledBackendPath(entry.Provider.ServerPath)
                && defaults.Capabilities.TryGetValue(entry.Slug, out var capability)
                && capability.Providers.TryGetValue(entry.Name, out var fallback)
                && IsBundledBackendPath(fallback.ServerPath))
            .Select(entry => (entry.Provider, entry.Provider.ServerPath))
            .ToList();
        foreach (var (provider, _) in bundled) provider.ServerPath = null;
        JsonObject root;
        try
        {
            root = JsonSerializer.SerializeToNode(config, JsonOptions)?.AsObject()
                ?? new JsonObject();
        }
        finally
        {
            foreach (var (extra, key, value) in shadowedExtensionData)
                extra[key] = value;
            foreach (var (provider, serverPath) in bundled) provider.ServerPath = serverPath;
        }
        var capabilities = (root["Capabilities"] ?? root["capabilities"]) as JsonObject;
        if (capabilities != null)
        {
            foreach (var coordinate in vaultedApiKeys)
            {
                var separator = coordinate.IndexOf('\0');
                if (separator <= 0 || separator == coordinate.Length - 1) continue;
                var capabilitySlug = coordinate[..separator];
                var providerName = coordinate[(separator + 1)..];
                var capability = capabilities[capabilitySlug] as JsonObject;
                var providers = (capability?["Providers"] ?? capability?["providers"]) as JsonObject;
                var provider = providers?[providerName] as JsonObject;
                provider?.Remove("ApiKey");
                provider?.Remove("apiKey");
            }
        }
        return root.ToJsonString(JsonOptions);
    }

    private static List<(Dictionary<string, object?> Extra, string Key, object? Value)>
        RemoveShadowedProviderExtensionData(RedComputeConfig config)
    {
        var declaredNames = typeof(ProviderConfig).GetProperties()
            .Where(property => property.Name != nameof(ProviderConfig.Extra))
            .Select(property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = new List<(Dictionary<string, object?>, string, object?)>();

        foreach (var provider in config.Capabilities.Values.SelectMany(capability => capability.Providers.Values))
        {
            if (provider.Extra == null) continue;
            foreach (var key in provider.Extra.Keys.Where(declaredNames.Contains).ToList())
            {
                removed.Add((provider.Extra, key, provider.Extra[key]));
                provider.Extra.Remove(key);
            }
        }

        return removed;
    }

    internal static string ApiKeyCoordinate(string capabilitySlug, string providerName)
        => $"{capabilitySlug}\0{providerName}";

    private string MigrateClaudeConfig(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject root || !root.ContainsKey("Claude"))
                return json;

            var claude = root["Claude"]?.AsObject();
            if (claude == null) { root.Remove("Claude"); return root.ToJsonString(JsonOptions); }

            var caps = root["Capabilities"]?.AsObject();
            if (caps == null) { caps = new JsonObject(); root["Capabilities"] = caps; }

            var aiSession = caps["ai-session"]?.AsObject();
            if (aiSession == null) { aiSession = new JsonObject { ["ActiveProvider"] = "claude-code" }; caps["ai-session"] = aiSession; }

            var providers = aiSession["Providers"]?.AsObject();
            if (providers == null) { providers = new JsonObject(); aiSession["Providers"] = providers; }

            var provider = providers["claude-code"]?.AsObject();
            if (provider == null) { provider = new JsonObject { ["Type"] = "ClaudeCode" }; providers["claude-code"] = provider; }

            foreach (var prop in claude)
            {
                if (!provider.ContainsKey(prop.Key) && prop.Value != null)
                    provider[prop.Key] = prop.Value.DeepClone();
            }

            root.Remove("Claude");
            var migrated = root.ToJsonString(JsonOptions);
            File.WriteAllText(ConfigPath, migrated);
            return migrated;
        }
        catch
        {
            return json;
        }
    }

    private static readonly HashSet<string> RemovedCapabilities = ["ai-prompt"];

    private void MergeNewCapabilities()
    {
        var defaults = CreateDefault();
        // A bundled backend path the file carries (an older build wrote it) is dropped on the save below.
        var dirty = AdoptBundledBackends(Config, message => RedComputeHost.Log(message));
        foreach (var (slug, defaultCap) in defaults.Capabilities)
        {
            if (!Config.Capabilities.TryGetValue(slug, out var existingCap))
            {
                Config.Capabilities[slug] = defaultCap;
                dirty = true;
                continue;
            }

            if (slug == "ai-session" && (string.IsNullOrWhiteSpace(existingCap.DefaultNodeId)
                || string.Equals(existingCap.DefaultNodeId, "automatic", StringComparison.OrdinalIgnoreCase)))
            {
                existingCap.DefaultNodeId = INodeRegistry.LocalAlias;
                dirty = true;
            }

            foreach (var (providerName, defaultProvider) in defaultCap.Providers)
            {
                if (!existingCap.Providers.TryGetValue(providerName, out var existingProvider))
                {
                    existingCap.Providers[providerName] = defaultProvider;
                    dirty = true;
                    continue;
                }

                if (existingProvider.WslDistro == null && defaultProvider.WslDistro != null)
                { existingProvider.WslDistro = defaultProvider.WslDistro; dirty = true; }
                if (existingProvider.VenvPath == null && defaultProvider.VenvPath != null)
                { existingProvider.VenvPath = defaultProvider.VenvPath; dirty = true; }
                if (existingProvider.ServerPath == null && defaultProvider.ServerPath != null)
                {
                    existingProvider.ServerPath = defaultProvider.ServerPath;
                    // The bundled backend directory is never written, so filling it in is not a change to save.
                    dirty |= !IsBundledBackendPath(defaultProvider.ServerPath);
                }
                if (existingProvider.BackendPort == null && defaultProvider.BackendPort != null)
                { existingProvider.BackendPort = defaultProvider.BackendPort; dirty = true; }
                if (existingProvider.HealthEndpoint == null && defaultProvider.HealthEndpoint != null)
                { existingProvider.HealthEndpoint = defaultProvider.HealthEndpoint; dirty = true; }
                if (existingProvider.Endpoint == null && defaultProvider.Endpoint != null)
                { existingProvider.Endpoint = defaultProvider.Endpoint; dirty = true; }
                if (existingProvider.ModelRevision == null && defaultProvider.ModelRevision != null)
                { existingProvider.ModelRevision = defaultProvider.ModelRevision; dirty = true; }
                if (existingProvider.CalibrationRevision == null && defaultProvider.CalibrationRevision != null)
                { existingProvider.CalibrationRevision = defaultProvider.CalibrationRevision; dirty = true; }
                if (existingProvider.TimeoutSeconds == null && defaultProvider.TimeoutSeconds != null)
                { existingProvider.TimeoutSeconds = defaultProvider.TimeoutSeconds; dirty = true; }
            }
        }
        // Migrate LocalWsl → specialized provider types for TTS/STT
        var typeMigrations = new Dictionary<string, Dictionary<string, string>>
        {
            ["tts"] = new() { ["LocalWsl"] = "TtsLocal", ["LocalNative"] = "TtsLocal" },
            ["stt"] = new() { ["LocalWsl"] = "SttLocal", ["LocalNative"] = "SttLocal" }
        };
        foreach (var (slug, migrations) in typeMigrations)
        {
            if (!Config.Capabilities.TryGetValue(slug, out var cap)) continue;
            foreach (var (_, provider) in cap.Providers)
            {
                if (migrations.TryGetValue(provider.Type, out var newType))
                {
                    provider.Type = newType;
                    dirty = true;
                }
            }
        }

        foreach (var slug in RemovedCapabilities)
        {
            if (Config.Capabilities.Remove(slug))
                dirty = true;
        }

        dirty |= RemoveLegacyMachineSpecificSettings(Config);

        if (Config.Capabilities.TryGetValue("stt", out var stt))
        {
            var bundledStt = BundledBackendPath("stt-local");
            foreach (var provider in stt.Providers.Values)
            {
                if (string.Equals(provider.ServerPath, @"T:\Projects\faster-whisper-server",
                        StringComparison.OrdinalIgnoreCase))
                {
                    provider.ServerPath = bundledStt;
                    dirty = true;
                }
            }
        }
        if (dirty) Save();
    }

    /// <summary>
    /// A bundled backend path read from the file (an older build persisted it) is pointed at this install's own
    /// directory, and the file is rewritten without it. Returns true when the file carried one.
    /// </summary>
    /// <remarks>
    /// Per entry: one the file carries that cannot be read or adopted is skipped with one warning naming it
    /// (<paramref name="warn"/>) and the rest are still adopted. A bad persisted value never stops RedCompute starting.
    /// </remarks>
    internal static bool AdoptBundledBackends(RedComputeConfig config, Action<string>? warn = null)
    {
        var dirty = false;
        var defaults = CreateDefault();
        foreach (var (capabilitySlug, capability) in config.Capabilities.ToArray())
        {
            foreach (var (name, provider) in (capability?.Providers ?? []).ToArray())
            {
                try
                {
                    if (BundledBackendSlug(provider.ServerPath) is not { } slug) continue;
                    var current = BundledBackendPath(slug);
                    if (!string.Equals(provider.ServerPath, current, StringComparison.Ordinal))
                    {
                        provider.ServerPath = current;
                        dirty = true;
                    }
                    // Dropped on save only where the defaults refill it (see SerializeForPersistence).
                    if (defaults.Capabilities.TryGetValue(capabilitySlug, out var fallbackCapability)
                        && fallbackCapability.Providers.TryGetValue(name, out var fallback)
                        && IsBundledBackendPath(fallback.ServerPath))
                        dirty = true;
                }
                catch (Exception ex)
                {
                    warn?.Invoke($"[Config] Skipped bundled backend path of {capabilitySlug}/{name}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        return dirty;
    }

    internal static bool RemoveLegacyMachineSpecificSettings(RedComputeConfig config)
    {
        var dirty = false;

        if (config.Capabilities.TryGetValue("tts", out var tts))
        {
            foreach (var provider in tts.Providers.Values)
            {
                if (MatchesLegacyPath(provider.ServerPath,
                        @"T:\Projects\Qwen3-TTS\qwen3-tts-server"))
                {
                    provider.ServerPath = null;
                    dirty = true;
                }
                if (MatchesLegacyPath(provider.VoicesBasePath, @"T:\Projects\Qwen3-TTS"))
                {
                    provider.VoicesBasePath = null;
                    dirty = true;
                }
            }
        }

        foreach (var capabilitySlug in new[] { "image-gen", "music-gen" })
        {
            if (!config.Capabilities.TryGetValue(capabilitySlug, out var capability)) continue;
            foreach (var provider in capability.Providers.Values)
            {
                if (MatchesLegacyPath(provider.ServerPath, @"T:\Projects\ComfyUI"))
                {
                    provider.ServerPath = null;
                    dirty = true;
                }

                if (provider.Extra == null) continue;
                foreach (var key in provider.Extra.Keys.ToArray())
                {
                    if (provider.Extra[key] is not string value) continue;
                    if (!MatchesLegacyPath(value,
                            @"T:\Projects\Roaster\Roaster.GuildBot\axl-workspace\workflows")) continue;
                    provider.Extra.Remove(key);
                    dirty = true;
                }
            }
        }

        return dirty;
    }

    private static bool MatchesLegacyPath(string? value, string expected)
        => string.Equals(value?.Replace('/', '\\').TrimEnd('\\'),
            expected.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static RedComputeConfig CreateDefault()
    {
        return new RedComputeConfig
        {
            ApiPort = 18800,
            Capabilities = new Dictionary<string, CapabilityConfig>
            {
                ["voice-session"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["openai-live"] = new()
                        {
                            Type = "OpenAILive",
                            DisplayName = "OpenAI GPT-Live",
                            Model = "gpt-live-1",
                            ApiKey = "",
                        },
                    },
                },
                ["tts"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["local-wsl"] = new()
                        {
                            Type = "TtsLocal",
                            WslDistro = null,
                            VenvPath = null,
                            ServerPath = null,
                            BackendPort = 8765,
                            HealthEndpoint = "/health",
                            Model = "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
                            VoicesBasePath = null,
                            StartupTimeoutSeconds = 180
                        },
                        ["elevenlabs"] = new()
                        {
                            Type = "TtsElevenLabs",
                            ApiKey = "",
                            Model = "eleven_multilingual_v2"
                        }
                    }
                },
                ["stt"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["local-wsl"] = new()
                        {
                            Type = "SttLocal",
                            WslDistro = null,
                            VenvPath = null,
                            ServerPath = BundledBackendPath("stt-local"),
                            BackendPort = 8766,
                            HealthEndpoint = "/health",
                            Model = "large-v3",
                            StartupTimeoutSeconds = 300
                        },
                        ["local-wsl-turbo"] = new()
                        {
                            Type = "SttLocal",
                            WslDistro = null,
                            VenvPath = null,
                            ServerPath = BundledBackendPath("stt-local"),
                            BackendPort = 8767,
                            HealthEndpoint = "/health",
                            Model = "large-v3-turbo",
                            StartupTimeoutSeconds = 300
                        }
                    }
                },
                ["diarization"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["local-wsl"] = new()
                        {
                            Type = "DiarizationLocal",
                            WslDistro = null,
                            VenvPath = null,
                            ServerPath = BundledBackendPath("diarization-local"),
                            BackendPort = 8768,
                            HealthEndpoint = "/health",
                            Model = "nvidia/Nemotron-3-Diarization",
                            ModelRevision = "f667ed73aee57d40cc39428eb768b4fd87a0a29e",
                            StartupTimeoutSeconds = 900,
                        }
                    }
                },
                ["music-gen"] = new()
                {
                    ActiveProvider = "suno",
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["suno"] = new()
                        {
                            Type = "Suno",
                            ApiKey = "",
                            Extra = new Dictionary<string, object?>
                            {
                                ["BaseUrl"] = "https://api.sunoapi.org",
                                ["Model"] = "V5"
                            }
                        },
                        ["comfyui"] = new()
                        {
                            Type = "ComfyUI",
                            BackendPort = 8188,
                            HealthEndpoint = "/system_stats",
                            StartupTimeoutSeconds = 120,
                            Extra = new Dictionary<string, object?>
                            {
                                ["Host"] = "127.0.0.1"
                            }
                        }
                    }
                },
                ["image-gen"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["comfyui"] = new()
                        {
                            Type = "ComfyUI",
                            BackendPort = 8188,
                            HealthEndpoint = "/system_stats",
                            StartupTimeoutSeconds = 120,
                            Extra = new Dictionary<string, object?>
                            {
                                ["Host"] = "127.0.0.1"
                            }
                        }
                    }
                },
                ["decision"] = new()
                {
                    ActiveProvider = null,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["kev-local-quality"] = new()
                        {
                            Type = "KevLocalQuality",
                            Endpoint = "http://127.0.0.1:8008",
                            Model = "kev-latest",
                            ModelRevision = "2629c06a5aeb0feb3b9783bafed17ed8f39ecf5c",
                            CalibrationRevision = "temperature-2.2973967099940698",
                            TimeoutSeconds = 120,
                            StartupTimeoutSeconds = 180,
                            WslDistro = null,
                            Extra = new Dictionary<string, object?>
                            {
                                ["MergeLora"] = false,
                                ["BaseModelRevision"] = "68c46c4b3498877f3ef123c856ecfde50c39f404",
                                ["Dtype"] = "bfloat16",
                            }
                        }
                    }
                },
                ["ai-session"] = new()
                {
                    ActiveProvider = "claude-code",
                    DefaultNodeId = INodeRegistry.LocalAlias,
                    Providers = new Dictionary<string, ProviderConfig>
                    {
                        ["claude-code"] = new()
                        {
                            Type = "ClaudeCode",
                            Extra = new Dictionary<string, object?>
                            {
                                ["MaxSessions"] = 99
                            }
                        },
                        ["codex"] = new()
                        {
                            Type = "Codex",
                            Extra = new Dictionary<string, object?>
                            {
                                ["MaxSessions"] = 99
                            }
                        },
                        ["opencode"] = new()
                        {
                            Type = "OpenCode",
                            Extra = new Dictionary<string, object?>
                            {
                                ["MaxSessions"] = 99
                            }
                        }
                    }
                }
            }
        };
    }
}
