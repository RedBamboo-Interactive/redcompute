using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Auth.Vault;
using RedBamboo.AppHost.Discovery;
using RedBamboo.AppHost.Extensions;
using RedBamboo.AppHost.Logging;
using RedBamboo.AppHost.RemoteAccess;
using RedBamboo.AppHost.Streams;
using RedBamboo.AppHost.Telemetry;
using RedBamboo.AppHost.Tunnel;
using RedBamboo.AppHost.WebSockets;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.Hardware;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.App.Services.SessionTitles;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Configuration;
using RedCompute.Core.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;
using RedCompute.Core.Storage;

namespace RedCompute.App.Api;

public class RelayServer
{
    internal static readonly StreamDefinition ApiTelemetryStream = new(
        "api-telemetry", "API Telemetry",
        "HTTP request/response stats from Red Suite apps", RetentionDays: 7);

    private WebApplication? _app;
    private RemoteSessionRuntimeHost? _remoteSessionRuntime;
    private RemoteWorkspaceSaveReceiver? _remoteWorkspaceSaves;
    private readonly RedComputeConfig _config;
    private readonly CapabilityRegistry _registry;
    private readonly JobTrackingService _jobTracker;
    private readonly LoggingService _logger;
    private readonly ConfigManager _configManager;
    private readonly HardwareMonitorService _hardwareMonitor;
    private readonly NodeRegistry? _nodes;
    private readonly DockerContainerService _docker;
    private readonly QualityModeService _qualityModes;
    private readonly ProviderConfigService _providerConfig;
    private readonly InputAttachmentStore _inputAttachments;
    private SessionCallbackRegistry _callbacks;
    private VoiceSessionCoordinator? _voiceSessions;
    private VoiceCallRecordStore? _voiceCallRecords;
    private readonly Action<string, Guid?> _log;
    private RedLeafStreamClient? _streamClient;

    /// <summary>
    /// The HTTP API's JSON: enums as names, null members left out (a member marked
    /// <c>JsonIgnoreCondition.Never</c> is still written, e.g. the session's <c>compactionCount</c>).
    /// </summary>
    internal static void ConfigureApiJson(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    }
    private Action<RedBamboo.AppHost.Logging.LogEntry>? _logForwarder;
    private Action<TelemetryEntry>? _telemetryForwarder;
    private CancellationTokenSource? _jobAuditCts;
    private Task? _jobAuditTask;
    private readonly ConcurrentDictionary<string, bool> _confidentialSessions = new(StringComparer.OrdinalIgnoreCase);
    private SessionTitleStore? _titles;
    private CacheKeepWarmCoordinator? _cacheKeepWarm;
    private NodeHub? _nodeHub;
    private KernelWorkspaceProjectionClient? _workspaceProjection;
    private NodeHistoryRecorder? _nodeHistory;
    private KernelNodeSync? _nodeSync;
    private NodeEvents? _nodeEvents;
    private NodeProviderManager? _nodeProviders;

    /// <summary>
    /// Creates a capability's provider for a remote node's runtime (Phase 4 P7, design 3.1): the host's
    /// <see cref="ProviderDiscovery"/> with the node's host. Null: remote nodes get no providers.
    /// </summary>
    public RemoteProviderFactory? RemoteProviders { get; init; }

    /// <summary>Tests: this machine's leaf-node, instead of the agent on this user's control channel.</summary>
    public ILocalLeafNode? LocalLeafNode { get; init; }

    /// <summary>The accelerator admission remote providers are scoped from (one gate per node GPU, design 3.2).</summary>
    public IAcceleratorAdmissionCoordinator? AcceleratorAdmission { get; init; }

    public RelayServer(RedComputeConfig config, CapabilityRegistry registry, JobTrackingService jobTracker,
        LoggingService logger, ConfigManager configManager,
        HardwareMonitorService hardwareMonitor, ProviderConfigService providerConfig,
        QualityModeService qualityModes, Action<string, Guid?> log, NodeRegistry? nodes = null)
    {
        _nodes = nodes;
        _config = config;
        _registry = registry;
        _jobTracker = jobTracker;
        _logger = logger;
        _configManager = configManager;
        _hardwareMonitor = hardwareMonitor;
        _docker = new DockerContainerService(log, nodes?.LocalHost ?? LocalExecutionHost.Shared);
        _providerConfig = providerConfig;
        _inputAttachments = new InputAttachmentStore(config);
        _qualityModes = qualityModes;
        _callbacks = new SessionCallbackRegistry(log);  // re-created with auth factory after Build()
        _log = log;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ManagedProcessConsoleLoggerProvider());
        builder.Logging.AddFilter((category, level) =>
            RedComputeLoggingPolicy.IsEnabled(_config.LogLevel, category, level));
        // Loopback only: the outside world reaches Compute through the Leaf kernel's
        // /compute/* proxy (one origin, one tunnel). Nothing dials this port directly.
        builder.WebHost.UseUrls($"http://127.0.0.1:{_config.ApiPort}");
        SessionScratch.ConfigureSuiteUrls(_config.RedLeafUrl, $"http://127.0.0.1:{_config.ApiPort}");
        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
            ConfigureApiJson(options.SerializerOptions));

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                policy.AllowAnyOrigin()
                      .AllowAnyHeader()
                      .AllowAnyMethod();
            });
        });
        builder.Services.AddAppHostWebSocket();
        var storage = ComputeStorage.Current;
        builder.Services.AddAppHostTelemetry(opts =>
        {
            opts.AppName = "RedCompute";
            opts.DbPath = storage.TelemetryDatabase;
        });

        var redSuiteDir = storage.SuiteRoot;
        var googleAuth = GoogleTokenLocation.WithDirectory(
            SigningKeyPersistence.LoadGoogleOAuth(redSuiteDir),
            GoogleTokenLocation.Resolve(storage, OperatingSystem.IsLinux(), File.Exists));
        builder.Services.AddAppHostAuth(new AuthOptions
        {
            Jwt = BadgeSigning.Options,
            Google = googleAuth,
            Mode = googleAuth != null ? AuthMode.Required : AuthMode.LocalDefault,
        });
        LoopbackDefaults.ReplaceKernelDefault(builder.Services);

        _app = builder.Build();

        _app.UseAppHostForwardedHeaders();
        _app.UseAppHostTelemetry();
        _app.UseCors();
        _app.UseWebSockets();
        _app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-RedCompute-Version"] = RedComputeServiceDescriptor.AppVersion;
            if (ctx.Request.Path.StartsWithSegments("/ai-session")
                || ctx.Request.Path.StartsWithSegments("/jobs")
                || ctx.Request.Path.StartsWithSegments("/voice-session"))
                ctx.Response.Headers.CacheControl = "private, no-store";
            await next();
        });
        // AppHost's /ping carries ok/service/version. RedCompute answers it first so the
        // same body also names the running commit (see PingInfo); `version` is unchanged.
        var ping = PingInfo.Create(RedComputeServiceDescriptor.ServiceDisplayName,
            RedComputeServiceDescriptor.AppVersion, System.Reflection.Assembly.GetEntryAssembly());
        PlacementAuthority? placementAuthority = null;
        _app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path == "/ping")
            {
                // placement.v1 only while the kernel's resolve route answers (design 8.3 item 4).
                ctx.Response.Headers.CacheControl = "no-store";
                await ctx.Response.WriteAsJsonAsync(ping.WithRuntimeFeatures(placementAuthority?.Features));
                return;
            }
            await next();
        });
        _app.UseAppHostAuth(new BearerAuthOptions
        {
            // No tunnel access token anymore — the kernel owns the tunnel. Loopback
            // callers (the kernel proxy) pass in LocalDefault mode; JWTs signed with the
            // shared RedSuite key still validate below. Auth stays ON.
            GetAccessToken = () => null,
            CookieName = "redcompute_token",
            BypassPaths = ["/ping", "/api/remote/status"],
            FallThroughOnFailure = googleAuth != null,
        });
        _app.UseAppHostJwtAuth();

        // No static frontend: the dashboard is the compute-dashboard Leaf plugin, served
        // by the kernel and talking through the /compute/* proxy.

        var jwt = BadgeSigning.Shared;
        _ = DetachedWork.Start(() => BadgeSigningBootstrap.ConfirmInBackground(jwt, redSuiteDir, "redcompute", m => RedComputeHost.LogService.Log(RedBamboo.AppHost.Logging.LogLevel.Info, "auth", m)));
        var authFactory = _app.Services.GetRequiredService<AuthenticatedHttpClientFactory>();
        _callbacks = new SessionCallbackRegistry(_log, authFactory);
        _voiceCallRecords = StartVoiceCallRecords();
        _voiceSessions = new VoiceSessionCoordinator(
            authFactory.CreateClient(LoopbackDefaults.BaseAddress, TimeSpan.FromSeconds(15)),
            _log, _config.RedLeafUrl)
        {
            Records = _voiceCallRecords,
        };
        // Plugins call the invoker when they need it; it learns here which voice sessions may make ephemeral calls.
        RedComputeHost.CapabilityInvoker.AttachVoiceAuthority(_voiceSessions, _nodes);

        _app.UseUserDetection();

        // Ship job logs and API telemetry to RedLeaf record streams. Local
        // SQLite stays the read path (dual-write) until reads move over too.
        _streamClient = new RedLeafStreamClient(
            _config.RedLeafUrl, "redcompute",
            jwt,
            RedComputeHost.LogService);
        _streamClient.DefineStream(new StreamDefinition(
            "compute-logs", "Compute Logs",
            "Structured RedCompute job and app logs", RetentionDays: 30, ParentType: "compute-job"));
        _streamClient.DefineStream(ApiTelemetryStream);
        _ = DetachedWork.Start(() => UpgradeApiTelemetryRetentionWithRetryAsync(jwt, ct));

        _logForwarder = entry => _streamClient.Enqueue("compute-logs", new
        {
            tag = entry.Tag,
            category = entry.Category,
            message = entry.Message,
            full_message = entry.FullMessage,
            tag_color = entry.TagColor,
            is_error = entry.Level >= RedBamboo.AppHost.Logging.LogLevel.Error,
            job_id = entry.JobId,
        }, entityId: entry.JobId is { } jid && Guid.TryParse(jid, out var jobGuid) ? jobGuid : null);
        RedComputeHost.LogService.OnLogEntry += _logForwarder;

        var telemetry = _app.Services.GetRequiredService<TelemetryService>();
        _telemetryForwarder = e => _streamClient.Enqueue(ApiTelemetryStream.Slug, new
        {
            app = "redcompute",
            method = e.Method,
            path = e.Path,
            route_pattern = e.RoutePattern,
            status_code = e.StatusCode,
            duration_ms = Math.Round(e.DurationMs, 2),
            response_size = e.ResponseSize,
            error = e.Error,
        });
        telemetry.OnEntry += _telemetryForwarder;

        // Mirror AI sessions (claude-code / opencode / codex) to RedLeaf:
        // sessions as ai-session entities (versioning off — token counts and
        // status churn constantly), messages as session-messages records.
        _streamClient.DefineEntityType(new EntityTypeDefinition(
            "ai-session", "AI Session",
            "AI coding/inference session (claude-code, opencode, codex)",
            Icon: "ph ph-terminal-window", Color: "pink", Versioning: false,
            Fields:
            [
                // Field names slugify to the snake_case data keys below.
                new { name = "Provider", fieldType = "string", description = "Session provider plugin (claude-code, opencode, codex)" },
                new { name = "Provider Entity", fieldType = "entity_ref", description = "Provider entity selected for this session", constraints = "{\"target_type\":\"provider\"}" },
                new { name = "Status", fieldType = "string", description = "Lifecycle status (Starting, Active, Idle, Stopped...)" },
                new { name = "Project Name", fieldType = "string" },
                new { name = "Project Path", fieldType = "string", description = "Machine-local path to the project directory" },
                new { name = "Repository", fieldType = "entity_ref", description = "Stable Repository entity for code sessions", constraints = "{\"target_type\":\"repository\"}" },
                new { name = "Model", fieldType = "string" },
                new { name = "Message Count", fieldType = "number" },
                new { name = "Cost USD", fieldType = "float" },
                new { name = "Started At", fieldType = "date" },
                new { name = "Stop Reason", fieldType = "string" },
                new { name = "Effort", fieldType = "string" },
                new { name = "Quality Tier", fieldType = "entity_ref", description = "Quality-tier entity selected for this session", constraints = "{\"target_type\":\"quality-tier\"}" },
                new { name = "Job ID", fieldType = "string", description = "RedCompute job this session belongs to" },
                new { name = "Dismissed", fieldType = "boolean" },
                new { name = "Source", fieldType = "string", description = "Origin app (e.g. Nova)" },
                new { name = "User ID", fieldType = "string", description = "Owner of the session" },
                new { name = "Owner ID", fieldType = "string", description = "Canonical human owner used by confidential-resource authorization" },
                new { name = "Owner Agent ID", fieldType = "string", description = "Stable Agent entity UUID allowed to read a confidential session" },
                new { name = "Confidential", fieldType = "boolean", description = "Restricts reads to the owner and owning Agent" },
                new { name = "External Session ID", fieldType = "string", description = "Provider-side session identifier" },
                new { name = "Input Tokens", fieldType = "number" },
                new { name = "Output Tokens", fieldType = "number" },
                new { name = "Session ID", fieldType = "string", description = "Provider-local session key" },
                new { name = "App", fieldType = "string", description = "Owning Red Suite app" },
                new { name = "Title Source", fieldType = "string", description = "Who set the name: manual (a rename), generated (a requested title update) or provider. Provider titling never replaces manual or generated" },
                new { name = "Title Updated At", fieldType = "date", description = "When a manual or generated title was set" },
            ]));
        _streamClient.DefineStream(new StreamDefinition(
            "session-messages", "Session Messages",
            "Messages and tool events from AI sessions", RetentionDays: null, ParentType: "ai-session"));
        var broadcaster = _app.Services.GetRequiredService<WebSocketBroadcaster>();
        var inputQueueStore = new SessionInputQueueStore(_config, _inputAttachments);
        var bindingRoutes = new SessionBindingTranscriptRoutes(inputQueueStore);
        var bindingCommands = new SessionBindingCommands(_registry, bindingRoutes);
        var transcriptPipeline = new SessionTranscriptPipeline(
            _streamClient, broadcaster, _log,
            (provider, sessionId) => _confidentialSessions.TryGetValue(
                SessionConfidentialityKey(provider, sessionId), out var confidential) && confidential,
            new TranscriptSequenceStore(), bindingRoutes, compactLive: _config.CompactTranscriptLiveEnabled);

        var titles = _titles = new SessionTitleStore();
        // The `ai-session` entity a snapshot mirrors to: the debounced upsert and the awaited write of
        // a resume (SettleSessionMirrorAsync) build exactly the same one. Null when the session has no binding yet.
        (string Slug, string Name, object Data)? PrepareSessionUpsert(AiSessionSnapshot snap)
        {
            var address = bindingRoutes.Resolve(snap.Provider, snap.Id);
            if (address is null) return null;
            var startedAt = bindingRoutes.Binding(address.SessionId)?.Threads[0].Native.StartedAt ?? snap.StartedAt;
            // An explicit title (rename or requested update) outranks the provider's title.
            var explicitTitle = titles.Get(address.SessionId);
            var (mirroredName, titleSource) = SessionTitleStore.ForMirror(
                snap.Title, $"{snap.ProjectName} ({snap.Provider})", explicitTitle);
            var job = snap.JobId is { } jobId ? _jobTracker.GetJob(jobId) : null;
            var ownerAgentId = job?.CreationProvenance?.Actor.EntityId
                ?? job?.CreationProvenance?.Actor.Id;
            _confidentialSessions[SessionConfidentialityKey(address.StorageProvider, address.SessionId)] =
                job?.Confidential ?? false;
            return (
                SessionEntitySlug(address.StorageProvider, address.SessionId),
                mirroredName,
                (object)new
                {
                provider = address.StorageProvider,
                active_provider = address.OriginProvider,
                provider_entity = snap.ProviderEntity,
                session_id = address.SessionId,
                project_name = snap.ProjectName,
                project_path = snap.ProjectPath,
                // As the provider recorded it: a NULL is a session older than node ids and reads as
                // the legacy node. Never filled in here, so a re-mirrored old session stays NULL.
                node_id = snap.NodeId,
                // References only (ids, never paths); null for a session started with path fields.
                placement = SessionPlacementScope.Parse(snap.Placement),
                repository = snap.RepositoryId,
                status = snap.Status,
                stop_reason = snap.StopReason,
                started_at = startedAt.ToString("O"),
                model = snap.Model,
                external_session_id = snap.ExternalSessionId,
                message_count = snap.MessageCount,
                cost_usd = snap.CostUsd,
                input_tokens = snap.InputTokens,
                output_tokens = snap.OutputTokens,
                cache_read_input_tokens = snap.CacheReadInputTokens,
                cache_creation_input_tokens = snap.CacheCreationInputTokens,
                prompt_cache = snap.PromptCache,
                compaction_count = snap.CompactionCount,
                context_tokens = snap.ContextTokens,
                context_window = snap.ContextWindow,
                effort = snap.Effort,
                quality_tier = snap.QualityTier,
                job_id = snap.JobId,
                dismissed = snap.Dismissed,
                source = snap.Source,
                execution_profile = snap.ExecutionProfile,
                user_id = snap.UserId,
                owner_id = job?.UserId ?? snap.UserId,
                owner_agent_id = ownerAgentId,
                confidential = job?.Confidential ?? false,
                app = "redcompute",
                title_source = titleSource,
                title_updated_at = explicitTitle?.SetAt.ToString("O"),
                });
        }

        var sessionMirror = new SessionSnapshotMirror(PrepareSessionUpsert,
            (slug, name, data) => _streamClient?.UpsertEntity(slug, "ai-session", name, data));
        SuiteMirror.SessionUpserted = sessionMirror.Publish;

        // Writes the session's latest snapshot to RedLeaf now and waits (bounded) for the acknowledgement,
        // so the next read of it, which is served from that entity, shows the state an endpoint just
        // answered. The queued upsert stays in place and is queued again afterwards where needed (see
        // SessionSnapshotMirror.SettleAsync). Never throws.
        Task SettleSessionMirrorAsync(UnifiedSessionInfo session, CancellationToken token)
        {
            var client = _streamClient;
            if (client is null) return Task.CompletedTask;
            var key = SessionSnapshotMirror.KeyFor(session.Provider, session.Id, bindingRoutes.Binding(session.Id));
            return sessionMirror.SettleAsync(key,
                (upsert, ct) => client.UpsertEntityAsync(upsert.Slug, "ai-session", upsert.Name, upsert.Data, ct),
                SessionMirrorSettle.DefaultBound, message => _log(message, null), token);
        }

        inputQueueStore.BindingCommitted += binding =>
        {
            var active = binding.Active.Native;
            sessionMirror.Requeue(SessionConfidentialityKey(active.Target.ProviderId, active.RuntimeSessionId));
        };
        // A turn's final answer, kept by the turn ledger from the canonical records, for its callbacks.
        transcriptPipeline.TranscriptTextRecorded = inputQueueStore.RecordTranscriptText;
        SuiteMirror.MessagesAdded = transcriptPipeline.MirrorMessages;
        SuiteMirror.CompletedMessagesAdded = transcriptPipeline.MirrorCompletedMessages;
        // Providers recover in their constructors, before these hooks existed. Flush the durable
        // records they deferred (for example background tasks lost with a dead CLI) off the
        // startup path: a slow RedLeaf must not hold the listener.
        _ = Task.Run(SuiteMirror.MarkInstalled);

        // Jobs mirror as compute-job entities — the parent type compute-logs
        // records link to. Progress is deliberately excluded (churns per tick;
        // live progress stays on the WebSocket).
        _streamClient.DefineEntityType(new EntityTypeDefinition(
            "compute-job", "Compute Job",
            "RedCompute job lifecycle record",
            Icon: "ph-fill ph-cpu", Color: "pink", Versioning: false,
            Fields:
            [
                new { name = "Capability", fieldType = "string", description = "tts, stt, music-gen, image-gen, ai-session…" },
                new { name = "Provider", fieldType = "string" },
                new { name = "Status", fieldType = "string" },
                new { name = "Queued At", fieldType = "date" },
                new { name = "Cost USD", fieldType = "float" },
                new { name = "Error Message", fieldType = "string" },
                new { name = "User ID", fieldType = "string" },
                new { name = "Owner ID", fieldType = "string" },
                new { name = "Owner Agent ID", fieldType = "string" },
                new { name = "Confidential", fieldType = "boolean" },
                new { name = "User Name", fieldType = "string" },
                new { name = "User Avatar URL", fieldType = "string" },
                new { name = "Creation Provenance", fieldType = "json", description = "Immutable versioned origin, actor, beneficiary, context, trace and assurance snapshot" },
                new { name = "Recording Service", fieldType = "string", description = "Recorder/mirror service; never the originating app" },
            ]));

        _streamClient.DefineStream(new StreamDefinition(
            "compute-job-events", "Compute Job Events",
            "Append-only Compute invocation and lifecycle audit trail", ParentType: "compute-job"));
        var legacySessions = _registry.FindProviders<ISessionProvider>()
            .SelectMany(provider => provider.GetSessions(100_000, includeDismissed: true))
            .ToList();
        var backfilledJobs = _jobTracker.BackfillLegacyJobs(legacySessions);
        if (backfilledJobs > 0)
            _log($"[Audit] Conservatively backfilled {backfilledJobs} legacy jobs ({legacySessions.Count} exact session snapshots available)", null);
        _jobAuditCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _jobAuditTask = new JobAuditOutboxService(_streamClient, _log).RunAsync(_jobAuditCts.Token);

        var registry = _app.CreateEndpointRegistry();
        registry.MapAuthEndpoints();

        GlobalEndpoints.Initialize();
        GlobalEndpoints.Map(registry, _registry, _jobTracker, _logger, _nodes);
        UsageEndpoints.Map(registry, new UsageCountsService());
        BackupEndpoints.Map(registry, new JobDatabaseSnapshotService(ComputeStorage.Current));
        StorageEndpoints.Map(registry);
        HardwareEndpoints.Map(registry, _hardwareMonitor);
        if (_nodes is not null)
            MapNodes(registry, _nodes, jwt, _app.Services.GetRequiredService<WebSocketBroadcaster>(), inputQueueStore);
        SettingsEndpoints.Map(registry, _configManager, _registry, _providerConfig, _nodes);

        SuiteTelemetryEndpoints.Map(registry);
        // Read-path cutover: session list/history reads come from RedLeaf
        // (hard dependency by decision); plugin SQLite stays write-only
        // (dual-write) until the verification window closes.
        var redLeafJwt = jwt;
        var redLeafReader = new RedLeafSessionReader(
            _config.RedLeafUrl, redLeafJwt, _qualityModes)
        {
            Checkpoints = transcriptPipeline.Checkpoints,
            Sequences = transcriptPipeline.Sequences,
        };
        var repositoryValidator = new RepositoryReferenceValidator(_config.RedLeafUrl, redLeafJwt,
            _nodes?.LocalHost ?? LocalExecutionHost.Shared);
        // Stage A of placement by reference: starts that send placement beside their legacy fields are
        // resolved through the kernel (workspace, scratch) and RedLeaf's repository entities, compared, counted.
        var kernelPlacement = new KernelPlacementClient(_config.RedLeafUrl, redLeafJwt);
        var placementResolver = new PlacementResolver(_nodes, kernelPlacement, kernelPlacement,
            new RepositoryPlacementResolver(_config.RedLeafUrl, redLeafJwt),
            () => _config.Capabilities.GetValueOrDefault(UnifiedSessionEndpoints.SessionCapability)?.DefaultNodeId);
        var placementShadow = new PlacementShadow(placementResolver,
            new PlacementShadowStore(Path.Combine(ComputeStorage.Current.DataRoot, PlacementShadowStore.FileName)), _log);
        // Stage B: authoritative only while the kernel resolves placements (probed at boot and rechecked).
        placementAuthority = new PlacementAuthority(placementResolver, kernelPlacement.ProbeAsync, _log);
        var authorityLoop = placementAuthority;
        _ = DetachedWork.Start(() => authorityLoop.RunAsync(ct));
        PlacementEndpoints.Map(registry, placementShadow.Status);
        var maintenance = new MaintenanceDeploymentCoordinator(_registry, _log,
            AssetHomeDeployGuard.ForMachine(_config.RedLeafUrl, redLeafJwt, message => _log(message, null)));
        _callbacks.AttachDurableStore(_inputAttachments.DatabasePath, inputQueueStore,
            sessionId => bindingCommands.Find(sessionId).Info);
        _callbacks.AttachQuestionSource(
            sessionId => bindingCommands.Find(sessionId).Provider?.GetPendingQuestions(sessionId) ?? [],
            sessionId => bindingCommands.Find(sessionId).Info);
        var inputQueue = new SessionInputQueueService(inputQueueStore, _inputAttachments, _registry,
            _jobTracker, broadcaster, _log,
            sessionId => _confidentialSessions.Any(pair =>
                pair.Value && pair.Key.EndsWith($":{sessionId}", StringComparison.OrdinalIgnoreCase)),
            () => maintenance.IsDraining, redLeafReader.RecoverAuthorityAsync, maintenance.ReadVerificationTarget,
            _callbacks.ReconcileAsync) { BindingCommands = bindingCommands, BindingHistory = redLeafReader };
        WorkspaceSaveNoticeEndpoint.Map(_app, _registry, inputQueue, LocalExecutionHost.Shared.Containment);
        var sessionIssuer = _app.Services.GetRequiredService<IExecutionTokenIssuer>();
        var sessionTokenLifetime = _app.Services.GetRequiredService<JwtOptions>().SessionExecutionTokenLifetime;
        inputQueue.RecoverNativeMcpAuthority = (session, item, renewCt) =>
            redLeafReader.RecoverNativeMcpAuthorityAsync(session, item, sessionIssuer, sessionTokenLifetime, renewCt);
        UnifiedSessionEndpoints.RemoteSessions? remoteSessions = null;
        if (_nodeHub is { } hub)
        {
            var controller = new ControllerRemoteSessions(inputQueueStore, hub.SendSessionRuntimeCommandAsync,
                hub.ScratchRetirementPin, hub.SendScratchRetirementAsync);
            inputQueue.AttachRemoteController(controller, transcriptPipeline, redLeafJwt.ValidateToken, _nodes?.LocalNodeId ?? "");
            remoteSessions = new(controller, redLeafReader, _streamClient, _jobTracker, inputQueue);
        }
        maintenance.AttachInputQueue(inputQueue);
        // Node zero's sessions only: a paired node's session worker has neither the switch nor these records.
        if (_config.RemoteSessionRuntime is null)
            _cacheKeepWarm = new CacheKeepWarmCoordinator(_registry.FindProviders<IPromptCacheKeepWarmProvider>(), inputQueue,
                new CacheKeepWarmStore(), _jobTracker, ((IProviderQualityModeResolver)_qualityModes).GetModelPricing,
                (providerId, sessionId) =>
                {
                    var provider = _registry.FindProviders<ISessionProvider>().FirstOrDefault(p => p.ProviderId == providerId);
                    if (provider?.GetSessionInfo(sessionId) is { } session)
                        BroadcastProviderEvent(broadcaster, inputQueue, provider, "session.updated", session);
                }, _log);
        var access = new SessionAccessService(
            new RedLeafSessionAccessPolicyClient(_config.RedLeafUrl, redLeafJwt, _log),
            () => _registry.FindProviders<ISessionProvider>(), id => _jobTracker.GetJob(id), _log);
        inputQueue.BeforeResume = access.EnsureLaunchStateAsync;
        var rollbacks = new SessionRollbackService(_registry, inputQueue, transcriptPipeline, redLeafReader,
            new SessionRollbackLedger(), _log);
        inputQueue.SettleRollback = rollbacks.SettleAsync;
        broadcaster.RegisterEvent(new WsEventSchema("maintenance.updated",
            "Deployment pause or active-turn count changed; aggregate operational progress only",
            Fields: ["state", "paused", "runId", "startedAt", "changedAt", "activeTurnCount"]));
        maintenance.StatusChanged += status => broadcaster.Broadcast("maintenance.updated", status);
        UnifiedSessionEndpoints.Map(registry, _registry, _jobTracker, _log, _config, _docker, _callbacks,
            _qualityModes, redLeafReader, _providerConfig, _inputAttachments, inputQueue,
            repositoryValidator, maintenance,
            async (session, job, token) => await _streamClient.PatchEntityDataAsync(
                SessionEntitySlug(session.TranscriptProvider ?? session.Provider, session.Id),
                new
                {
                    owner_id = job.UserId,
                    owner_agent_id = job.CreationProvenance?.Actor.EntityId
                        ?? job.CreationProvenance?.Actor.Id,
                    confidential = true,
                }, token),
            access,
            titles,
            session =>
            {
                var active = bindingRoutes.Binding(session.Id)?.Active.Native;
                var rawKey = active is null ? SessionConfidentialityKey(session.Provider, session.Id)
                    : SessionConfidentialityKey(active.Target.ProviderId, active.RuntimeSessionId);
                var key = SessionConfidentialityKey(session.TranscriptProvider ?? session.Provider, session.Id);
                // Re-mirror the latest snapshot: latest-wins replaces a pending upsert with the old name.
                sessionMirror.Requeue(rawKey);
                if (session.Confidential
                    || (_confidentialSessions.TryGetValue(key, out var confidential) && confidential))
                    broadcaster.Broadcast("ai-session.changed", new
                    {
                        provider = session.Provider,
                        sessionId = session.Id,
                        confidential = true,
                        timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    });
                else
                    broadcaster.Broadcast("session.updated", session);
            },
            _nodes, placementShadow, placementAuthority, remoteSessions, SettleSessionMirrorAsync,
            transcriptPipeline.VoiceDrafts, _cacheKeepWarm);
        SessionAccessEndpoints.Map(registry, _registry, _jobTracker, access, bindingCommands.Find);
        SessionRollbackEndpoints.Map(registry, _registry, _jobTracker, rollbacks, bindingCommands.Find);
        CliVersionEndpoints.Map(registry, _registry);
        MaintenanceEndpoints.Map(registry, maintenance, _nodes?.StampNodeId);
        // Every session tree dies with its session; the long-lived registry is the one way out.
        // Wire its guard before the boot sweep reaps what an earlier run's sessions left behind.
        // All of it on node zero's host, in this order: log, load (which resumes kept trees and says so), guard, sweep.
        var localHost = _nodes?.LocalHost ?? LocalExecutionHost.Shared;
        localHost.Containment.Log = message => _log(message, null);
        var longLived = new LongLivedProcessRegistry(LongLivedProcessRegistry.DefaultDirectory(localHost),
            message => _log(message, null), host: localHost);
        localHost.Containment.IsProtected = longLived.IsProtected;
        // Linux: detect once whether each session can have its own cgroup (logging what is missing), then reap the
        // session scopes an earlier RedCompute left, which outlive it.
        localHost.Containment.ConfigureSessionLimits(_config.SessionLimits);
        localHost.Containment.SweepLedgers();
        LongLivedProcessEndpoints.Map(registry, longLived);
        VoiceSessionEndpoints.Map(registry, _registry, _voiceSessions, (context, sessionId) =>
        {
            try
            {
                return VoiceSessionEndpoints.BoundSessionSupportsExactTurnResults(
                    context, sessionId, bindingCommands, _nodes, _jobTracker);
            }
            catch (Exception ex)
            {
                _log($"[Voice] Exact turn-result capability could not be resolved ({ex.GetType().Name})", null);
                return false;
            }
        }, _qualityModes, _voiceCallRecords);
        _ = DetachedWork.Start(() => RunAttachmentCleanupAsync(ct));
        GenericCapabilityEndpoints.Map(_app, registry, _registry, _jobTracker, _log, _hardwareMonitor, _config, _nodes);

        RegisterWsEvents(broadcaster, transcriptPipeline, inputQueue);
        // Every loop below starts context-free (DetachedWork): none of its continuations can run on
        // a caller's SynchronizationContext. Their synchronous boot prefixes still run here, in order.
        _ = rollbacks.RecoverAsync(ct);
        _ = inputQueue.RunAsync(ct);
        // Read now: the host consumes the planned-restart checkpoint once providers have started.
        if (_callbacks.Durable is { } durableCallbacks)
            _ = new RestartContinuations(durableCallbacks, inputQueueStore, inputQueue.AdmitAsync,
                sessionId => bindingCommands.Find(sessionId).Info,
                PlannedRestartCheckpoint.Current, DateTimeOffset.UtcNow, _log).RunAfterBootAsync(ct);
        // A delegated turn that failed on a network or provider blip is retried with backoff; its
        // completion waits for the retry (2026-11-14 DNS outage).
        if (_callbacks.Durable is { } retryCallbacks)
            _ = new TransientTurnRetries(retryCallbacks, inputQueueStore, inputQueue.AdmitAsync,
                sessionId => bindingCommands.Find(sessionId).Info,
                _log).RunAsync(ct);
        // Always runs: its eligibility clock also tells completion callbacks a session settled.
        // A zero idle timeout disables only the parking itself.
        var idleParking = new IdleSessionParkingCoordinator(
            _registry, inputQueue,
            _config.AiSessionIdleTimeoutMinutes > 0
                ? TimeSpan.FromMinutes(_config.AiSessionIdleTimeoutMinutes)
                : Timeout.InfiniteTimeSpan,
            _log,
            keepResident: session => session.JobId is { } jobId
                && _jobTracker.GetJob(jobId)?.KeepResident == true,
            supervisedJobs: sessionId => _jobTracker.GetSupervisedJobs(sessionId).Select(job => job.Id).ToArray(),
            lastActivity: transcriptPipeline.LastActivity);
        idleParking.Settled += (_, sessionId) => _callbacks.OnSessionSettled(sessionId);
        // Background work silent for the stall window: armed delegations hear it once per stretch.
        idleParking.BackgroundStalled += (_, sessionId, quietSince) => _callbacks.OnBackgroundStalled(sessionId, quietSince);
        _ = idleParking.RunAsync(ct);
        _ = _cacheKeepWarm?.RunAsync(ct);

        // Tunnel and autostart endpoints are skipped: the Leaf kernel owns the one tunnel
        // and the one autostart entry. The dormant tunnel service only satisfies the
        // discovery endpoint's signature.
        // Its state file still goes through ComputeStorage (never written while the tunnel stays dormant).
        var descriptor = new RedComputeServiceDescriptor(_config, _registry, RedComputeHost.LogService, registry);
        _app.MapAppHostEndpoints(descriptor, CloudflareTunnelService.WithStateFile(ComputeStorage.Current.TunnelState), "RedCompute",
            () => new RedBamboo.AppHost.Tunnel.TunnelConfig { Enabled = false },
            RedComputeHost.LogService, mapRemoteAccess: false, mapAutoStart: false);
        _app.MapFallback(context => ((IApplicationBuilder)_app).WriteNoRouteAsync(context, context.Request.Path.Value ?? "/"));

        // Quality tiers and modes are entity-owned. Load RedLeaf or the last-known-good
        // disk snapshot before accepting requests. If neither exists, tier-based requests
        // fail closed while the background retry loop waits for RedLeaf.
        await _qualityModes.InitialSyncAsync(ct);
        if (_config.RemoteSessionRuntime is null)
            await LegacySessionOwnershipMigration.RunAsync(ComputeStorage.Current, _config.RedLeafUrl,
                redLeafJwt, inputQueueStore, _log, ct);

        _log($"[Relay] Starting on port {_config.ApiPort}", null);
        await _app.StartAsync(ct);
        _log($"[Relay] Listening at http://127.0.0.1:{_config.ApiPort}", null);
        if (_config.RemoteSessionRuntime is { } runtimeConfig)
        {
            try
            {
                var configuration = new RemoteSessionRuntimeConfiguration(runtimeConfig, instance =>
                    bindingCommands.Providers().FirstOrDefault(candidate => candidate.Instance == instance).Provider, localHost);
                var workspacePipe = OperatingSystem.IsWindows() ? runtimeConfig.WorkspaceControlPipe : null;
                var claudeHook = workspacePipe is null ? null : new RemoteClaudeWorkspaceSaveHook(inputQueue);
                var runtime = new RemoteSessionLifecycleRuntime(inputQueueStore, configuration.CurrentPairing,
                    configuration.ResolveAsync, TimeProvider.System, inputQueue.Signal, configuration.ResolveConfigured,
                    localHost, configuration.ListMoveWorkspacesAsync,
                    new LeafNodeScratch(Path.GetDirectoryName(runtimeConfig.PairingStatePath)!, runtimeConfig.NodeStorageAnchor),
                    workspacePipe is { } pipe ? new RemoteAgentWorkspacePreparer(pipe) : null, claudeHook,
                    configuration.CarriedDataRoot);
                inputQueue.RemoteRuntimeLookup = runtime.FindLocalSession;
                _remoteSessionRuntime = await RemoteSessionRuntimeHost.StartAsync(runtime, configuration.IsReady,
                    runtimeConfig.Port, ct, claudeHook);
                if (OperatingSystem.IsWindows() && runtimeConfig.WorkspaceControlPipe is { } savePipe)
                    _remoteWorkspaceSaves = new(savePipe, runtimeConfig.RuntimeId,
                        (failure, token) => inputQueue.AdmitRemoteWorkspaceSaveAsync(failure, runtime, localHost.Containment, token));
                _log($"[Nodes] Session runtime listening at {_remoteSessionRuntime.Address}", null);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                inputQueue.RemoteRuntimeLookup = null;
                _log($"[Nodes] Session runtime could not start: {error.Message}", null);
            }
        }

        // Provider entities were synchronously loaded before capability initialization. Keep
        // retrying only when that initial RedLeaf/cache sync could not supply an entity snapshot.
        _ = DetachedWork.Start(() => _providerConfig.EnsureLoadedAsync(ct));
        _ = DetachedWork.Start(() => _qualityModes.EnsureLoadedAsync(ct));
    }

    /// <summary>
    /// The node API, NodeHub and the kernel sync (Phase 3). <c>/nodes/hub</c> is mapped on the app, not the
    /// registry: it is the kernel's internal hop, hidden from <c>/discover</c> and OpenAPI. With no paired
    /// node nothing here changes what node zero does.
    /// </summary>
    private void MapNodes(EndpointRegistry registry, NodeRegistry nodes, JwtService jwt, WebSocketBroadcaster broadcaster,
        SessionInputQueueStore inputQueueStore)
    {
        var sync = _nodeSync = new KernelNodeSync(nodes, new KernelNodeClient(_config.RedLeafUrl, jwt), message => _log(message, null));
        var linkKeys = new NodeLinkKeyStore(ComputeStorage.Current.NodeLinkKey, message => _log(message, null));
        var history = new NodeHistoryStore(ComputeStorage.Current.NodeHistoryDatabase);
        var recorder = _nodeHistory = new NodeHistoryRecorder(history, _hardwareMonitor, message => _log(message, null));
        // S8: the owner's node storage switch as the kernel last set it (off until it does).
        var storage = NodeAssetStorage.Load(ComputeStorage.Current.NodeAssetStorage, message => _log(message, null));
        var projection = _workspaceProjection = KernelWorkspaceProjectionClient.ForLoopback(_config.RedLeafUrl, jwt, inputQueueStore);
        // Transfer ownership (slice 1a): the nodes the kernel armed for a transfer, and what their TransferHosts reported.
        var transferArming = new NodeTransferArming();
        var transferProgress = new NodeTransferProgressBoard();
        var hub = _nodeHub = new NodeHub(nodes, message => _log(message, null),
            new NodeHubOptions
            {
                Resync = sync.RefreshAsync, LinkKeys = linkKeys, RecordHardware = recorder.ObserveRemote,
                AssetStore = () => storage.Armed,
                LeafTransferArmed = transferArming.IsArmed,
                TransferProgress = transferProgress.Record,
                ProjectWorkspace = projection is null ? null : projection.ProjectAsync,
            });
        if (RemoteProviders is not null)
            _nodeProviders = new NodeProviderManager(_registry, nodes, hub.RemoteHost, RemoteProviders, AcceleratorAdmission,
                message => _log(message, null));
        NodeEndpoints.Map(registry, nodes, _registry, _hardwareMonitor.GetSnapshot, hub, sync,
            history: history, localDisk: () => recorder.LocalDisk,
            sessionDefault: () => _config.Capabilities.GetValueOrDefault(UnifiedSessionEndpoints.SessionCapability)?.DefaultNodeId);
        NodeBuildEndpoints.Map(registry, hub);
        NodeHub.MapRoute(_app!, hub);
        NodeHub.MapLinkKeyRoute(_app!, linkKeys);
        // S8: the kernel's node storage (switch, machines, read, write, delete); the asset routes refuse until the kernel arms it.
        NodeAssetStoreRoutes.Map(_app!, new NodeAssetStoreRoutes(nodes, hub, storage, ComputeStorage.Current.NodeAssetSpool,
            message => _log(message, null)));
        transferArming.Changed += nodeId => _ = hub.RenegotiateNodeAsync(nodeId);
        NodeTransferRoutes.Map(_app!, new NodeTransferRoutes(nodes, hub, transferArming, transferProgress, message => _log(message, null)));
        // Transfer ownership, slice 1b: this machine's own leaf-node (the source PC's adoption, the promoted target's retirement).
        LocalNodeRoutes.Map(_app!, new LocalNodeRoutes(LocalLeafNode ?? new LocalLeafNode(), message => _log(message, null),
            () => NodeZeroRuntimePlan.Build(_config),
            () => NodeZeroRuntimePlan.Sessions(_config, ComputeStorage.Current.DataRoot, Environment.ProcessPath)));
        NodeRuntimeReportRoutes.Map(_app!, new NodeRuntimeReportRoutes(nodes));

        broadcaster.RegisterEvent(new WsEventSchema(NodeEvents.StatusEvent,
            "A node's status changed (online, offline, revoked, needs-update, pending-confirmation); transitions only, never per heartbeat",
            Fields: ["nodeId", "status", "reason", "lastSeenAt"]));
        broadcaster.RegisterEvent(new WsEventSchema(NodeEvents.UpdatedEvent,
            "A node's identity, link or CLI report changed (debounced 2 s per node); re-read GET /nodes/{nodeId}",
            Fields: ["nodeId"]));
        _nodeEvents = new NodeEvents(nodes, (type, data) => broadcaster.Broadcast(type, data));
        sync.Start();
    }

    private void RegisterWsEvents(WebSocketBroadcaster broadcaster, SessionTranscriptPipeline transcriptPipeline,
        SessionInputQueueService inputQueue)
    {
        broadcaster.RegisterEvent(new WsEventSchema("job.created",
            "Fired when a new job is queued", "JobRecord",
            ["id", "capabilitySlug", "providerName", "status", "queuedAt", "inputJson", "name", "rationale", "creationProvenance", "userId", "userName", "userAvatarUrl"]));
        broadcaster.RegisterEvent(new WsEventSchema("job.updated",
            "Fired when a job's status, progress, or output changes", "JobRecord",
            ["id", "capabilitySlug", "providerName", "status", "progress", "startedAt", "completedAt", "errorMessage", "outputSizeBytes", "durationMs", "creationProvenance", "userId", "userName", "userAvatarUrl"]));
        broadcaster.RegisterEvent(new WsEventSchema("job.event",
            "Fired for each immutable job invocation or lifecycle event", "JobLifecycleEvent",
            ["id", "jobId", "kind", "occurredAt", "provenance", "dataJson"]));
        broadcaster.RegisterEvent(new WsEventSchema("capability.status",
            "Fired when a capability's backend status changes (polled every 5s)",
            Fields: ["slug", "displayName", "status", "sleeping", "provider"]));
        broadcaster.RegisterEvent(new WsEventSchema("session.created",
            "Fired when a new AI session is started", "UnifiedSessionInfo",
            ["id", "provider", "projectName", "projectPath", "status", "startedAt", "model", "providerSessionId", "title", "messageCount", "permissionMode", "supportsSteering", "supportsRollback", "backgroundTasks", "workState"]));
        broadcaster.RegisterEvent(new WsEventSchema("session.updated",
            "Fired when a session's status, tokens, cost, title, or live background tasks change (background progress coalesced to ~500 ms)", "UnifiedSessionInfo",
            ["id", "provider", "projectName", "status", "stopReason", "model", "title", "titleSource", "messageCount", "costUsd", "inputTokens", "outputTokens", "supportsSteering", "supportsRollback", "backgroundTasks", "workState", "lastTurnOutcome", "lastTurn"]));
        broadcaster.RegisterEvent(new WsEventSchema("session.ended",
            "Fired when a session stops or errors out",
            Fields: ["id", "reason", "stopReason"]));
        broadcaster.RegisterEvent(new WsEventSchema(SessionTranscriptPipeline.StreamEventType,
            "Fired for each streaming event from a session (text, tool calls, thinking, errors, background task records). Events with parentToolUseId belong to background work and never mean the main turn is busy. With CompactTranscriptLiveEnabled, projected tool events carry event.projection=compact-v1.",
            Fields: ["sessionId", "event", "timestamp"]));
        broadcaster.RegisterEvent(new WsEventSchema("session.input-queue.updated",
            "Fired when durable input is queued, delivered, cancelled, retried, or blocked",
            "SessionInputQueueChanged",
            ["sessionId", "itemIds", "transition", "depth", "state", "blockedReason", "errorCode", "deliveredMessageUid"]));
        broadcaster.RegisterEvent(new WsEventSchema("ai-session.changed",
            "Opaque invalidation for a confidential AI session",
            Fields: ["provider", "sessionId", "confidential", "timestamp"]));
        broadcaster.RegisterEvent(new WsEventSchema("hardware.snapshot",
            "Fired every 2 seconds with live system hardware metrics",
            Fields: ["nodeId", "timestamp", "cpu", "ram", "gpus"]));

        broadcaster.RegisterEvent(new WsEventSchema("voice-session.updated",
            "Fired when a Leaf Voice call record is created or changes (admitted, connected, delegated, provider error, ended); "
            + "the content-free record GET /voice-session/sessions lists",
            "VoiceCallRecord",
            ["id", "provider", "model", "isRoom", "discussionId", "originApp", "status", "createdAt", "connectedAt", "closedAt", "durationMs", "endReason", "errorCode", "delegationCount"]));
        if (_voiceCallRecords is not null)
            _voiceCallRecords.Changed += record => broadcaster.Broadcast("voice-session.updated", record);

        _jobTracker.JobCreated += job => BroadcastJob(broadcaster, "job.created", job);
        _jobTracker.JobUpdated += job => BroadcastJob(broadcaster, "job.updated", job);
        _jobTracker.JobEventAppended += evt =>
        {
            var job = _jobTracker.GetJob(evt.JobId);
            if (job?.Confidential == true)
                broadcaster.Broadcast("job.updated", new { id = evt.JobId, status = job.Status, confidential = true });
            else
                broadcaster.Broadcast("job.event", evt);
        };

        var bindingCommands = inputQueue.BindingCommands!;
        foreach (var source in _registry.FindProviders<IPluginEventSource>())
        {
            var sessionProvider = source as ISessionProvider;
            source.PluginEvent += (type, data) => BroadcastProviderEvent(broadcaster, inputQueue, sessionProvider, type, data);
            source.PluginEvent += (type, data) =>
            {
                if (bindingCommands.ProjectEvent(sessionProvider, type, data) is { } projected)
                    _callbacks.OnSessionEvent(type, projected);
            };
        }

        foreach (var sp in _registry.FindProviders<ISessionProvider>())
        {
            var providerId = sp.ProviderId;
            sp.SessionStreamEvent += (sessionId, evt) =>
                transcriptPipeline.HandleLiveEvent(providerId, sessionId, evt);
            // Question notifications ride the callback registry, apart from the transcript.
            sp.SessionStreamEvent += (sessionId, evt) =>
            {
                if (bindingCommands.RouteEvent(providerId, sessionId) is { } address)
                    _callbacks.OnStreamEvent(address.SessionId, evt);
            };
        }

        _hardwareMonitor.SnapshotUpdated += snapshot => broadcaster.Broadcast("hardware.snapshot", snapshot);

        _ = DetachedWork.Start(() => PollCapabilityStatus(broadcaster));
    }

    /// <summary>Broadcasts a provider's event as clients know the session, with everything a session read lays over it.</summary>
    private void BroadcastProviderEvent(WebSocketBroadcaster broadcaster, SessionInputQueueService inputQueue,
        ISessionProvider? sessionProvider, string type, object data)
    {
        var bindingCommands = inputQueue.BindingCommands!;
        // Session stream payloads are persisted and broadcast exactly once by
        // SessionTranscriptPipeline, which can suppress confidential content.
        if (type == SessionTranscriptPipeline.StreamEventType) return;

        var rawEndedId = type == "session.ended" ? TryReadEventId(data) : null;
        var projected = bindingCommands.ProjectEvent(sessionProvider, type, data);
        if (projected is null) return;
        data = projected;

        if (data is UnifiedSessionInfo session)
        {
            _titles?.Apply(session);
            SessionEventProjection.ApplyNode(session, _nodes);
            SessionEventProjection.ApplyWorkState(session, bindingCommands.Find(session.Id).Provider ?? sessionProvider, _log);
            // As every session read reports it: a Claude session never below its token estimate.
            ClaudeCostFloor.Apply(session, _qualityModes);
            _cacheKeepWarm?.Apply(session, announced: true);
            // How the last turn ended, interrupt included, so clients stop calling an
            // interrupted turn completed. The queue's own handler has already closed it.
            session.LastTurn = inputQueue.LastTurn(session.Id);
            var confidential = session.JobId is { } jobId
                && _jobTracker.GetJob(jobId)?.Confidential == true;
            session.Confidential = confidential;
            _confidentialSessions[SessionConfidentialityKey(session.TranscriptProvider ?? session.Provider, session.Id)] = confidential;
            if (confidential)
            {
                broadcaster.Broadcast("ai-session.changed", new
                {
                    provider = session.Provider,
                    sessionId = session.Id,
                    confidential = true,
                    timestamp = DateTimeOffset.UtcNow.ToString("O"),
                });
                return;
            }
        }

        if (rawEndedId is not null && sessionProvider is not null
            && bindingCommands.RouteEvent(sessionProvider.ProviderId, rawEndedId) is { } ended
            && _confidentialSessions.TryGetValue(
                SessionConfidentialityKey(ended.StorageProvider, ended.SessionId), out var endedConfidential)
            && endedConfidential)
        {
            broadcaster.Broadcast("ai-session.changed", new
            {
                provider = sessionProvider.ProviderId,
                sessionId = ended.SessionId,
                confidential = true,
                timestamp = DateTimeOffset.UtcNow.ToString("O"),
            });
            return;
        }

        broadcaster.Broadcast(type, data);
    }

    /// <summary>
    /// The status poll: every <see cref="ProviderStatusCache.PollInterval"/>, starting at once, each of node zero's
    /// providers is asked once, all at the same time, into <see cref="CapabilityRegistry.ProviderStatuses"/>
    /// (what /status, /nodes and /health answer from); then a capability whose state changed is broadcast.
    /// </summary>
    private async Task PollCapabilityStatus(WebSocketBroadcaster broadcaster)
    {
        var lastStatuses = new Dictionary<string, string>();
        while (true)
        {
            var cycle = System.Diagnostics.Stopwatch.StartNew();
            try { await _registry.PollProviderStatusesAsync(); }
            catch { /* a reading that failed stays as it was */ }
            foreach (var (slug, entry) in _registry.Capabilities.ToArray())
            {
                try
                {
                    var defaultStatus = _registry.CachedStatus(entry).ToString();

                    // Each provider's status is keyed by (provider, node); one node in Phase 1.
                    var provStatuses = new List<(ProviderStatusKey Key, string Status)>();
                    foreach (var (name, prov) in entry.Providers)
                    {
                        var ps = _registry.ProviderStatuses.StatusOf(prov).ToString();
                        provStatuses.Add((StatusKey(name), ps));
                    }

                    var key = $"{slug}:{defaultStatus}:{entry.IsSleeping}:{entry.IsManuallyDisabled}:{string.Join(",", provStatuses.Select(p => $"{p.Key}={p.Status}"))}";
                    if (lastStatuses.TryGetValue(slug, out var prev) && prev == key)
                        continue;

                    lastStatuses[slug] = key;
                    broadcaster.Broadcast("capability.status", new
                    {
                        slug,
                        displayName = entry.Definition.DisplayName,
                        status = defaultStatus,
                        sleeping = entry.IsSleeping,
                        disabled = entry.IsManuallyDisabled,
                        provider = entry.IsExternal
                            ? entry.Definition.WorkerDisplayName
                            : entry.ActiveProvider?.Name,
                        defaultProvider = entry.DefaultProviderName,
                        executionMode = entry.Definition.ExecutionMode.ToString().ToLowerInvariant(),
                        providers = provStatuses.Select(p => new
                        {
                            name = p.Key.Provider,
                            status = p.Status,
                            nodeId = _nodes is null ? null : p.Key.NodeId,
                        }).ToList(),
                    });
                }
                catch { }
            }
            var wait = ProviderStatusCache.PollInterval - cycle.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }
    }

    private ProviderStatusKey StatusKey(string providerName)
        => _nodes is null ? new ProviderStatusKey(providerName, "") : ((INodeRegistry)_nodes).StatusKey(providerName);

    private static string SessionConfidentialityKey(string provider, string sessionId)
        => SessionSnapshotMirror.Key(provider, sessionId);

    private static string? TryReadEventId(object data)
        => data.GetType().GetProperty("id")?.GetValue(data)?.ToString()
            ?? data.GetType().GetProperty("Id")?.GetValue(data)?.ToString();

    /// <summary>
    /// The call record store, after closing what a previous process left open. Null when the database cannot be
    /// reached: calls then run unrecorded, as they did before records existed.
    /// </summary>
    private VoiceCallRecordStore? StartVoiceCallRecords()
    {
        try
        {
            var store = new VoiceCallRecordStore(() => new RedCompute.App.Data.RedComputeDbContext(), message => _log(message, null));
            var reconciled = store.ReconcileInterruptedCalls();
            if (reconciled > 0) _log($"[Voice] Closed {reconciled} call record(s) left open by the previous process (host_restart)", null);
            return store;
        }
        catch (Exception ex)
        {
            _log($"[Voice] Call records unavailable: {ex.GetType().Name}: {ex.Message}", null);
            return null;
        }
    }

    private static void BroadcastJob(WebSocketBroadcaster broadcaster, string eventType, RedCompute.Core.Jobs.JobRecord job)
    {
        if (job.Confidential)
            broadcaster.Broadcast("job.updated", new { id = job.Id, status = job.Status, confidential = true });
        else
            broadcaster.Broadcast(eventType, job);
    }

    private async Task UpgradeApiTelemetryRetentionWithRetryAsync(JwtService jwt, CancellationToken ct)
    {
        // RedLeaf's default permissions have no service-only stream write grant. Keep the
        // projection client's admin grant for PATCH /api/entities/{id}/data on existing registrations.
        using var http = new HttpClient(new BadgeBearerHandler(
            () => jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"])))
        {
            BaseAddress = new Uri(_config.RedLeafUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        using var retry = new PeriodicTimer(TimeSpan.FromMinutes(1));
        await UpgradeApiTelemetryRetentionWithRetryAsync(http, message => _log(message, null), retry.WaitForNextTickAsync, ct);
    }

    internal static async Task UpgradeApiTelemetryRetentionWithRetryAsync(HttpClient http, Action<string> log,
        Func<CancellationToken, ValueTask<bool>> waitForRetry, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await UpgradeApiTelemetryRetentionAsync(http, ct);
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException or IOException)
                {
                    if (ct.IsCancellationRequested) return;
                    if (!IsTransientApiTelemetryFailure(error))
                    {
                        log($"[Relay] API telemetry retention upgrade stopped: {error.Message}");
                        return;
                    }
                    log($"[Relay] API telemetry retention upgrade will retry: {error.Message}");
                }
                if (!await waitForRetry(ct)) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static bool IsTransientApiTelemetryFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => (int)status is >= 500 and < 600,
        HttpRequestException request => IsTransientTransportFailure(request.HttpRequestError),
        HttpIOException io => IsTransientTransportFailure(io.HttpRequestError),
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    private static bool IsTransientTransportFailure(HttpRequestError error) => error is
        HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded;

    private static async Task UpgradeApiTelemetryRetentionAsync(HttpClient http, CancellationToken ct)
    {
        // DefineStream registers only on first append and preserves existing definitions.
        // Update the old default in place so the retention sweep sees it even before an append.
        using var existing = await http.GetAsync($"api/entities/{ApiTelemetryStream.Slug}", ct);
        if (existing.StatusCode == HttpStatusCode.NotFound) return;
        existing.EnsureSuccessStatusCode();

        var stream = await existing.Content.ReadFromJsonAsync<StreamRegistration>(ct)
            ?? throw new JsonException("RedLeaf returned no API telemetry stream entity.");
        if (string.IsNullOrEmpty(stream.TypeSlug))
            throw new JsonException("RedLeaf returned an API telemetry entity without a type.");
        if (stream.TypeSlug != "stream") return;
        if (stream.Id == Guid.Empty || stream.Data is null)
            throw new JsonException("RedLeaf returned an API telemetry stream without an ID or data.");
        using var data = JsonDocument.Parse(stream.Data);
        if (data.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("RedLeaf returned API telemetry stream data that is not a JSON object.");
        if (!data.RootElement.TryGetProperty("retention_days", out var days)
            || days.ValueKind != JsonValueKind.Number || !days.TryGetInt32(out var value) || value != 30)
            return;

        using var response = await http.PatchAsJsonAsync($"api/entities/{stream.Id:D}/data",
            new { retention_days = ApiTelemetryStream.RetentionDays }, ct);
        response.EnsureSuccessStatusCode();
    }

    private sealed record StreamRegistration(Guid Id, string? TypeSlug, string? Data);

    private async Task RunAttachmentCleanupAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var removed = await _inputAttachments.CleanupExpiredAsync(ct);
                if (removed > 0) _log($"[Attachments] Removed {removed} expired upload(s)", null);
                await Task.Delay(TimeSpan.FromMinutes(15), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log($"[Attachments] Cleanup failed: {ex.Message}", null);
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public async Task StopAsync()
    {
        if (_remoteWorkspaceSaves is not null)
        {
            try { await _remoteWorkspaceSaves.DisposeAsync(); }
            catch (Exception error) { _log($"[Nodes] Workspace save receiver shutdown: {error.Message}", null); }
            _remoteWorkspaceSaves = null;
        }
        if (_remoteSessionRuntime is not null)
        {
            try { await _remoteSessionRuntime.DisposeAsync(); }
            catch (Exception error) { _log($"[Nodes] Session runtime shutdown: {error.Message}", null); }
            _remoteSessionRuntime = null;
        }
        if (_voiceSessions is not null)
        {
            try { await _voiceSessions.StopAllAsync(CancellationToken.None); }
            catch { }
            _voiceSessions = null;
        }
        if (_voiceCallRecords is not null)
        {
            // The calls just closed land as host_shutdown; whatever misses this reads host_restart at the next start.
            await _voiceCallRecords.DisposeAsync();
            _voiceCallRecords = null;
        }
        await _docker.StopAllAsync();

        // Remote providers are retired, never runtime.stop: a node's runtime is its owner's. Their running jobs are
        // cancelled first; bounded, and a failure never keeps the rest of the shutdown from running.
        if (_nodeProviders is not null)
        {
            try
            {
                var dispose = _nodeProviders.DisposeAsync().AsTask();
                if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(15))) != dispose)
                    _log("[Nodes] Shutdown: remote providers did not finish disposing within 15 s; going on", null);
            }
            catch (Exception error) { _log($"[Nodes] Shutdown: {error.Message}", null); }
            _nodeProviders = null;
        }
        // Links close with 1012 (service restart): nodes redial and find a fresh session.
        if (_nodeHub is not null)
        {
            try { await _nodeHub.DisposeAsync(); }
            catch (Exception error) { _log($"[NodeHub] Shutdown: {error.Message}", null); }
            _nodeHub = null;
        }
        _workspaceProjection?.Dispose();
        _workspaceProjection = null;
        if (_nodeHistory is not null)
        {
            await _nodeHistory.DisposeAsync();
            _nodeHistory = null;
        }
        if (_nodeSync is not null)
        {
            await _nodeSync.DisposeAsync();
            _nodeSync = null;
        }
        _nodeEvents?.Dispose();
        _nodeEvents = null;

        SuiteMirror.SessionUpserted = null;
        SuiteMirror.MessagesAdded = null;
        SuiteMirror.CompletedMessagesAdded = null;
        SuiteMirror.MarkUninstalled();

        if (_jobAuditCts != null)
        {
            _jobAuditCts.Cancel();
            if (_jobAuditTask != null)
                try { await _jobAuditTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            _jobAuditTask = null;
            _jobAuditCts.Dispose();
            _jobAuditCts = null;
        }

        if (_logForwarder != null)
        {
            RedComputeHost.LogService.OnLogEntry -= _logForwarder;
            _logForwarder = null;
        }
        if (_telemetryForwarder != null && _app != null)
        {
            _app.Services.GetRequiredService<TelemetryService>().OnEntry -= _telemetryForwarder;
            _telemetryForwarder = null;
        }
        if (_streamClient != null)
        {
            await _streamClient.DisposeAsync();
            _streamClient = null;
        }

        if (_app != null)
        {
            _log("[Relay] Shutting down", null);
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    private static string SessionEntitySlug(string provider, string sessionId)
    {
        var sanitized = new string(sessionId.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        return $"ai-session-{provider}-{sanitized}";
    }
}
