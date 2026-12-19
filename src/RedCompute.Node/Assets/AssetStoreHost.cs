using System.Collections.Concurrent;
using System.Security.Cryptography;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;

namespace RedCompute.Node.Assets;

/// <summary>
/// The node's side of <c>asset.store.v1</c> (S8 R1's read, generalized by the product surface to write and delete): one
/// operation per server-opened <c>blob</c> channel. At OPEN, under the link's lock and before any disk access: the
/// request's shape, an encrypted link to the pinned controller key, the grant (signature under the asset domain,
/// lifetime, binding to this pairing, controller and link, its verb equal to the operation, and to the request), at most
/// <see cref="MaxConcurrent"/> operations at a time, and the per-link replay guard. Then, off the lock, the owner's
/// permission and the manifest (loaded from disk each time) and the operation itself:
/// <list type="bullet">
/// <item><b>read</b>: the id's grammar, the stored generation, size and SHA-256 against the grant, the confined open by
/// handle, and the opened file hashed against both, all before the first byte goes; the bytes follow (hashed again as
/// they go), then CLOSE with the <c>{bytes, sha256}</c> trailer.</item>
/// <item><b>write</b>: the id's grammar; an id that equals another stored id ignoring case is
/// <see cref="AssetErrors.IdConflict"/> (<see cref="AssetStore.CaseAlias"/>); a newer stored generation (or the same with other bytes or another block
/// list) is <see cref="AssetErrors.GenerationStale"/>, exactly the stored one (bytes and list root) is
/// <see cref="AssetErrors.AlreadyStored"/>; the quota and the volume floor; then the data: first the block list, which
/// must hash to the grant's root, then the bytes, each 1 MiB block checked against its list entry before it goes to a
/// new <c>.&lt;id&gt;.&lt;generation&gt;.tmp</c> in the confined folder (<see cref="TemporaryName"/>: the leading dot is a name no
/// asset id can take, so a write never deletes or overwrites another asset; one write per asset id at a time) (a wrong block: <see cref="AssetErrors.IntegrityMismatch"/>
/// naming its index); at the server's CLOSE, every block present, the server's trailer, and last the whole file's size
/// and SHA-256 against the grant; the file is flushed, opened again under its staged name through the confined open and
/// hashed (cancellable: nothing is published yet), then committed in one short step under the store's lock
/// (<see cref="AssetStore.Publish"/>: renamed over the id, its block list kept in <c>blocks/&lt;id&gt;</c>, replacing an
/// older generation's, and recorded in the manifest with the block size and root, or withdrawn whole), and the node
/// closes with <see cref="AssetWriteTrailer"/>. A RESET, a refusal or any failure before the commit deletes the temporary
/// file and records nothing; a RESET during the commit does not interrupt it.</item>
/// <item><b>delete</b>: after any write of the same id in flight has ended (<see cref="DeleteWaitsForWrite"/>), only when
/// the manifest holds exactly the grant's generation; CLOSE <c>{"deleted": bool}</c>.</item>
/// <item><b>range</b> (S8 large media M1, only on a link that negotiated <see cref="LinkFeatures.AssetStoreRangeV1"/>, in
/// its own pool of <see cref="MaxConcurrentRanges"/>): the store on, the id's grammar, the stored generation, size,
/// SHA-256 and block-list root against the grant, the kept list (<see cref="AssetErrors.BlockListMissing"/> when the
/// file was written without one) of one hash per block and hashing to the stored root, and the confined file of the
/// stored length; then each block read whole, hashed against its list entry and only then sent (a bad block:
/// <see cref="AssetErrors.IntegrityMismatch"/> <c>block &lt;index&gt;</c>, none of its bytes sent), then CLOSE with the
/// <c>{bytes, sha256}</c> trailer of the bytes sent. No whole-file hash.</item>
/// </list>
/// Any refusal is a RESET with an <see cref="AssetErrors"/> code, no content byte, and a line in the local audit log. A
/// RESET from the server stops the operation and closes the file.
/// </summary>
public sealed class AssetStoreHost
{
    public const string AuditKind = "asset";

    /// <summary>Bulk operations (read, write, delete) in flight at once on this node (design B9: two transfers per node).</summary>
    public const int MaxConcurrent = 2;

    /// <summary>
    /// Ranges in flight at once, in their own pool (large-media design C4): a move's write never stalls a video, and a
    /// seek storm never blocks a move.
    /// </summary>
    public const int MaxConcurrentRanges = 4;

    /// <summary>How long a range that met a bad block waits for the blocks it sent before to be acknowledged.</summary>
    public static readonly TimeSpan BadBlockDrain = TimeSpan.FromSeconds(10);

    private const int ChunkBytes = AssetStoreClient.ChunkBytes;

    private readonly AssetStore _store;
    private readonly Func<NodePairing?> _pairing;
    private readonly AuditLog _audit;
    private readonly NodeLog _log;
    private readonly TimeProvider _time;
    private readonly AssetReplayGuard _replay;
    private readonly ConcurrentDictionary<Exchange, LinkChannelHandle> _live = new();

    /// <summary>
    /// The asset ids a write is in flight for, compared without case (a Windows folder does), each with a task that
    /// completes when that write has ended (published and recorded, or cleaned up): a second write of one would share its
    /// temporary name or race its publish, so it is refused <see cref="AssetErrors.Busy"/>; a delete of one waits for it
    /// (<see cref="DeleteWaitsForWrite"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _writing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long a delete waits for a write of the same asset id to end before it is refused <see cref="AssetErrors.Busy"/>
    /// (inside RedCompute's 10 s idle bound). A write the server reset ends at once, or after its short commit
    /// (<see cref="AssetStore.Publish"/>), so a withdrawal that follows a cancelled write never runs beside it.
    /// </summary>
    public static readonly TimeSpan DeleteWaitsForWrite = TimeSpan.FromSeconds(5);
    private int _active;
    private int _activeRanges;
    private long _pendingBytes;

    public AssetStoreHost(AssetStore store, Func<NodePairing?> activePairing, AuditLog audit, NodeLog log, TimeProvider? time = null)
    {
        _store = store;
        _pairing = activePairing;
        _audit = audit;
        _log = log;
        _time = time ?? TimeProvider.System;
        _replay = new AssetReplayGuard(_time);
    }

    /// <summary>Bulk operations holding a slot; the file is closed before the slot is freed.</summary>
    public int ActiveOperations => Volatile.Read(ref _active);

    /// <summary>Ranges holding a slot of their own pool; the file is closed before the slot is freed.</summary>
    public int ActiveRanges => Volatile.Read(ref _activeRanges);

    /// <summary>Tests only: called with the offset before each read of a range's file.</summary>
    internal Action<long>? BeforeRangeRead { get; set; }

    /// <summary>
    /// <see cref="BadBlockDrain"/>, on the host's clock. Settable for tests where the drain, not its bound, is what is
    /// tested: a loaded machine must not end it before the blocks sent before a bad one were acknowledged.
    /// </summary>
    internal TimeSpan BadBlockDrainBound { get; set; } = BadBlockDrain;

    /// <summary>Tests only: the per-link replay guard (filled directly to reach its capacity).</summary>
    internal AssetReplayGuard ReplayGuard => _replay;

    /// <summary>
    /// Tests only: awaited when a write's file is flushed to disk, before its staged bytes are hashed again (the
    /// finishing stage RedCompute bounds after the last byte, M5); a RESET here, as during the hash, publishes nothing.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforePublish { get; set; }

    /// <summary>
    /// Tests only: called once a write's staged file verified, just before its commit (<see cref="AssetStore.Publish"/>),
    /// which no RESET interrupts from here on.
    /// </summary>
    internal Action? BeforeCommit { get; set; }

    /// <summary>Tests only: called with each range OPEN this node accepted.</summary>
    internal Action<ChannelOpenInfo>? RangeAccepted { get; set; }

    /// <summary>Called after a write or delete changed the store (the agent reports its figures).</summary>
    public Action? StoreChanged { get; set; }

    /// <summary>Whether the hello lists <see cref="LinkFeatures.AssetStoreV1"/>: the owner allowed this Leaf's files here.</summary>
    public bool ShouldAdvertise(string nodeId) => _store.IsEnabled(nodeId);

    public static bool IsAssetClass(string @class) => @class == ChannelClasses.Blob.Name;

    /// <summary>
    /// The name a write of <paramref name="assetId"/> at <paramref name="generation"/> is written under in <c>files</c>
    /// before it is published: <c>.&lt;id&gt;.&lt;generation&gt;.tmp</c>. The leading dot keeps it out of the asset-id
    /// grammar (<see cref="AssetIds.IsAssetId"/>: an id starts with a letter or digit), so it is never a stored asset's
    /// name. Names from before the dot (<c>&lt;id&gt;.&lt;generation&gt;.tmp</c>, themselves valid ids) are never deleted
    /// or opened by a write: a leftover one stays an orphan outside the manifest, the quota and the figures, and a write
    /// of an asset that bears that name publishes over it.
    /// </summary>
    public static string TemporaryName(string assetId, long generation) =>
        $".{assetId}.{generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}.tmp";

    /// <summary>
    /// Accepts an asset OPEN or throws <see cref="LinkChannelResetException"/> with the refusal's code. Runs under the
    /// session's lock: it reads no file.
    /// </summary>
    public ChannelAcceptance Accept(LinkSession session, ChannelOpenInfo info)
    {
        if (!session.HasFeature(LinkFeatures.AssetStoreV1))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported, $"This link did not negotiate {LinkFeatures.AssetStoreV1}.");
        var open = AssetOpen.Parse(info.Meta);
        if (open is null) throw Refuse(session, null, AssetErrors.BadRequest, "The OPEN is not exactly an asset operation request.");
        // A range is its own feature: refused like an un-negotiated asset operation, before anything is checked or spent.
        if (open.Op == AssetOps.Range && !session.HasFeature(LinkFeatures.AssetStoreRangeV1))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported, $"This link did not negotiate {LinkFeatures.AssetStoreRangeV1}.");
        // A file over 64 MiB is its own feature too (S8 large media M5): a server that sends one on a link without it is
        // refused the same way, before anything is checked or spent. The server checks this before it reads a body.
        if (!LinkFeatures.AllowsAssetSize(session.HasFeature, open.Grant.Size))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported,
                $"This link did not negotiate {LinkFeatures.AssetStoreLargeV1}: files over {AssetGrant.MaxWholeReadBytes} bytes need it.");

        var pairing = _pairing();
        if (pairing is null) throw Refuse(session, open, AssetErrors.Disabled, "No active pairing.");
        if (pairing.LinkPin is not { } pin)
            throw Refuse(session, open, AssetErrors.LinkNotEncrypted, "This pairing pinned no controller key; asset operations need an encrypted link.");
        var pinned = pin.PublicKeyBytes();
        if (session.PeerStaticKey is not { } peer || !CryptographicOperations.FixedTimeEquals(peer, pinned))
            throw Refuse(session, open, AssetErrors.LinkNotEncrypted, "The channel's link is not encrypted to the pinned controller key.");
        if (pairing.ServerInstallId is not { Length: > 0 } leaf)
            throw Refuse(session, open, AssetErrors.GrantMismatch, "This pairing recorded no Leaf install id to bind a grant to.");

        var binding = new AssetGrantBinding(pairing.NodeId, leaf, pin.KeyId, session.LinkSessionId);
        if (open.Grant.Verify(pinned, binding, _time.GetUtcNow()) is { } refused)
            throw Refuse(session, open, refused, "The grant was refused.");
        if (AssetOps.VerbFor(open.Op) != open.Grant.Verb)
            throw Refuse(session, open, AssetErrors.GrantMismatch, $"A {open.Grant.Verb} grant does not open a {open.Op}.");
        if (open.AssetId != open.Grant.AssetId || open.OperationId != open.Grant.OperationId)
            throw Refuse(session, open, AssetErrors.GrantMismatch, "The request names another asset or operation than its grant.");
        // A write names its block list beside the grant too; a range only inside it (its OPEN carries no block member).
        if (open.Op != AssetOps.Range && (open.BlockSize != open.Grant.BlockSize || open.BlockListRoot != open.Grant.BlockListRoot))
            throw Refuse(session, open, AssetErrors.GrantMismatch, "The request names another block list than its grant.");

        var range = open.Op == AssetOps.Range;
        var limit = range ? MaxConcurrentRanges : MaxConcurrent;
        if (Interlocked.Increment(ref Slots(range)) > limit)
        {
            Interlocked.Decrement(ref Slots(range));
            throw Refuse(session, open, AssetErrors.Busy, range
                ? $"{MaxConcurrentRanges} asset ranges are already in flight."
                : $"{MaxConcurrent} asset operations are already in flight.");
        }
        if (_replay.TrySpend(session.LinkSessionId, open.Grant) is { } spent)
        {
            Interlocked.Decrement(ref Slots(range));
            throw Refuse(session, open, spent, "The grant's jti or operation id was already used on this link.");
        }
        Exchange exchange = open.Op switch
        {
            AssetOps.Read => new ReadExchange(this, pairing.NodeId, open, session.LinkSessionId),
            AssetOps.Write => new WriteExchange(this, pairing.NodeId, open, session.LinkSessionId),
            AssetOps.Range => new RangeExchange(this, pairing.NodeId, open, session.LinkSessionId),
            _ => new DeleteExchange(this, pairing.NodeId, open, session.LinkSessionId),
        };
        if (range) RangeAccepted?.Invoke(info);
        return new ChannelAcceptance(exchange);
    }

    /// <summary>The slot counter of a range's pool, or of the bulk pool.</summary>
    private ref int Slots(bool range) => ref range ? ref _activeRanges : ref _active;

    /// <summary>Resets every operation in flight, ranges included (the owner turned the store off, or ran kill-all).</summary>
    public int ResetAll(string code, string message)
    {
        var reset = 0;
        foreach (var (exchange, channel) in _live.ToArray())
            if (exchange.Abort(channel, code, message))
                reset++;
        return reset;
    }

    private LinkChannelResetException Refuse(LinkSession session, AssetOpen? open, string code, string message)
    {
        Audit(open, code, 0, session.LinkSessionId);
        return new LinkChannelResetException(code, message);
    }

    private void Audit(AssetOpen? open, string outcome, long bytes, string linkSessionId)
    {
        var asset = open is null ? "?" : AssetIds.IsAssetId(open.AssetId) ? open.AssetId : "(invalid id)";
        var operation = open is null ? "?" : Printable(open.OperationId);
        var verb = open is not null && AssetGrant.IsVerb(open.Grant.Verb) ? open.Grant.Verb : LinkFeatures.AssetStoreV1;
        var generation = open is null ? "?" : open.Grant.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _audit.Record(AuditKind, verb, outcome, $"asset {asset} op {operation} generation {generation} bytes {bytes}", linkSessionId);
    }

    private static string Printable(string value) =>
        value.Length <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':') ? value : "(invalid)";

    /// <summary>The store's state for an operation: refused when it is off, unreadable, or the id is not the kernel's grammar.</summary>
    private AssetStoreState LoadFor(string nodeId, AssetOpen open)
    {
        AssetStoreState state;
        try
        {
            state = _store.Load(nodeId);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new AssetRefusedException(AssetErrors.Disabled, $"The store's state is unreadable ({error.GetType().Name}).");
        }
        if (!state.Enabled) throw new AssetRefusedException(AssetErrors.Disabled, "The node's owner has not allowed this Leaf's files here.");
        if (!AssetIds.IsAssetId(open.AssetId)) throw new AssetRefusedException(AssetErrors.IdInvalid, "The asset id is not the kernel's grammar.");
        return state;
    }

    /// <summary>One operation: registered while it runs, its slot freed and its audit line written once when it ends.</summary>
    private abstract class Exchange(AssetStoreHost host, string nodeId, AssetOpen open, string linkSessionId)
        : IChannelHandler, IChannelOpenedHandler
    {
        protected readonly AssetStoreHost Host = host;
        protected readonly string NodeId = nodeId;
        protected readonly AssetOpen Open = open;
        protected readonly CancellationTokenSource Cancellation = new();
        private string? _resetCode;
        private int _ended;

        protected bool Ended => Volatile.Read(ref _ended) != 0;

        public void OnOpened(LinkChannelHandle channel)
        {
            Host._live[this] = channel;
            _ = Task.Run(() => RunAsync(channel));
        }

        protected abstract Task RunAsync(LinkChannelHandle channel);

        /// <summary>Ends the operation once: frees the slot, then the audit line with its outcome.</summary>
        protected void End(string outcome, long bytes)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            Host._live.TryRemove(this, out _);
            Interlocked.Decrement(ref Host.Slots(Open.Op == AssetOps.Range));
            Host.Audit(Open, outcome, bytes, linkSessionId);
        }

        protected string ResetOutcome(Exception? error = null) =>
            "reset:" + (Volatile.Read(ref _resetCode) ?? (error as LinkChannelResetException)?.Code ?? LinkErrorCodes.Closed);

        public bool Abort(LinkChannelHandle channel, string code, string message)
        {
            if (Ended) return false;
            Volatile.Write(ref _resetCode, code);
            Cancel();
            TryReset(channel, code, message);
            OnAborted();
            return true;
        }

        /// <summary>The operation was reset (by the server or by <see cref="Abort"/>): undo what it started.</summary>
        protected virtual void OnAborted()
        {
        }

        public virtual ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            Abort(channel, AssetErrors.BadRequest, $"An asset {Open.Op} takes no data from the server.");
            return ValueTask.CompletedTask;
        }

        /// <summary>The server half-closes a read or a delete right after its OPEN: nothing to do.</summary>
        public virtual ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
            Interlocked.CompareExchange(ref _resetCode, code, null);
            Cancel();
            OnAborted();
        }

        protected void Cancel()
        {
            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        protected void Refused(LinkChannelHandle channel, AssetRefusedException refused, long bytes)
        {
            if (refused.Code != AssetErrors.AlreadyStored) Host._log.Warn($"Asset {Open.Op} refused ({refused.Code}): {refused.Message}");
            TryReset(channel, refused.Code, refused.Message);
            End(refused.Code, bytes);
        }

        protected static void TryReset(LinkChannelHandle channel, string code, string message)
        {
            try
            {
                channel.Reset(code, message);
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or LinkChannelResetException)
            {
            }
        }
    }

    private sealed class ReadExchange(AssetStoreHost host, string nodeId, AssetOpen open, string linkSessionId)
        : Exchange(host, nodeId, open, linkSessionId)
    {
        protected override async Task RunAsync(LinkChannelHandle channel)
        {
            var ct = Cancellation.Token;
            ConfinedFile? file = null;
            long sent = 0;
            try
            {
                var stored = Verify(ref file, ct);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[ChunkBytes];
                while (sent < stored.Size)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = file!.ReadAt(buffer.AsSpan(0, (int)Math.Min(ChunkBytes, stored.Size - sent)), sent);
                    if (read == 0) throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The file ended early.");
                    sha.AppendData(buffer, 0, read);
                    await channel.SendAsync(buffer.AsMemory(0, read).ToArray(), ct);
                    sent += read;
                }
                // The bytes sent are the bytes hashed before the first one went (Windows holds the file without writers;
                // on Linux this catches a change between the two passes, and the server verifies again).
                if (Convert.ToHexStringLower(sha.GetHashAndReset()) != stored.Sha256)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The file changed while it was sent.");
                ct.ThrowIfCancellationRequested();
                channel.Close(new ForwardTrailer(stored.Size, stored.Sha256).Encode());
                file!.Dispose();
                End("ok", sent);
            }
            catch (AssetRefusedException refused)
            {
                file?.Dispose();
                Refused(channel, refused, sent);
            }
            catch (Exception error) when (error is OperationCanceledException or LinkChannelResetException)
            {
                file?.Dispose();
                End(ResetOutcome(error), sent);
            }
            catch (Exception error)
            {
                file?.Dispose();
                Host._log.Warn($"Asset read failed: {error.Message}");
                TryReset(channel, AssetErrors.ReadFailed, "The node could not read the asset.");
                End(AssetErrors.ReadFailed, sent);
            }
        }

        /// <summary>Every check that reads the disk, then the confined open and the opened bytes, before anything is sent.</summary>
        private StoredAsset Verify(ref ConfinedFile? file, CancellationToken ct)
        {
            var state = Host.LoadFor(NodeId, Open);
            if (!state.Assets.TryGetValue(Open.AssetId, out var stored))
                throw new AssetRefusedException(AssetErrors.Missing, "The store holds no such asset.");
            if (Open.Grant.Generation != stored.Generation)
                throw new AssetRefusedException(AssetErrors.GenerationMismatch,
                    $"The grant is for generation {Open.Grant.Generation}, the store holds {stored.Generation}.");
            if (Open.Grant.Size != stored.Size || !string.Equals(Open.Grant.Sha256, stored.Sha256, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The grant's size or SHA-256 is not the stored one's.");
            ct.ThrowIfCancellationRequested();

            file = Host._store.OpenConfined(NodeId, Open.AssetId, state);
            if (file.Length != stored.Size)
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file has {file.Length} bytes, the store {stored.Size}.");
            if (file.ComputeSha256(ct) != stored.Sha256)
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The file's bytes changed since they were stored.");
            return stored;
        }
    }

    private sealed class RangeExchange(AssetStoreHost host, string nodeId, AssetOpen open, string linkSessionId)
        : Exchange(host, nodeId, open, linkSessionId)
    {
        protected override async Task RunAsync(LinkChannelHandle channel)
        {
            var ct = Cancellation.Token;
            ConfinedFile? file = null;
            long sent = 0;
            try
            {
                var (stored, list) = Verify(ref file, ct);
                var first = Open.Grant.FirstBlock!.Value;
                var end = first + Open.Grant.BlockCount!.Value;
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var block = new byte[(int)Math.Min(AssetBlocks.BlockSize, stored.Size)];
                var hash = new byte[AssetBlocks.HashBytes];
                for (var index = first; index < end; index++)
                {
                    var start = index * AssetBlocks.BlockSize;
                    var length = (int)Math.Min(AssetBlocks.BlockSize, stored.Size - start);
                    for (var filled = 0; filled < length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        Host.BeforeRangeRead?.Invoke(start + filled);
                        var read = file!.ReadAt(block.AsSpan(filled, length - filled), start + filled);
                        if (read == 0) throw await BadBlockAsync(channel, index, ct);
                        filled += read;
                    }
                    // The block goes only if it is the one the list kept at write names: none of a bad block's bytes is sent.
                    SHA256.HashData(block.AsSpan(0, length), hash);
                    if (!CryptographicOperations.FixedTimeEquals(hash, list.AsSpan((int)(index * AssetBlocks.HashBytes), AssetBlocks.HashBytes)))
                        throw await BadBlockAsync(channel, index, ct);
                    sha.AppendData(block, 0, length);
                    for (var at = 0; at < length; at += ChunkBytes)
                    {
                        var chunk = Math.Min(ChunkBytes, length - at);
                        await channel.SendAsync(block.AsMemory(at, chunk).ToArray(), ct);
                        sent += chunk;
                    }
                }
                ct.ThrowIfCancellationRequested();
                channel.Close(new ForwardTrailer(sent, Convert.ToHexStringLower(sha.GetHashAndReset())).Encode());
                file!.Dispose();
                End("ok", sent);
            }
            catch (AssetRefusedException refused)
            {
                file?.Dispose();
                Refused(channel, refused, sent);
            }
            catch (Exception error) when (error is OperationCanceledException or LinkChannelResetException)
            {
                file?.Dispose();
                End(ResetOutcome(error), sent);
            }
            catch (Exception error)
            {
                file?.Dispose();
                Host._log.Warn($"Asset range failed: {error.Message}");
                TryReset(channel, AssetErrors.ReadFailed, "The node could not read the asset.");
                End(AssetErrors.ReadFailed, sent);
            }
        }

        /// <summary>
        /// The refusal of block <paramref name="index"/>, once the blocks already sent were acknowledged (at most
        /// <see cref="BadBlockDrainBound"/>): a RESET discards what is still queued, and the server is owed the verified
        /// blocks before the bad one. None of the bad block's bytes was queued.
        /// </summary>
        private async Task<AssetRefusedException> BadBlockAsync(LinkChannelHandle channel, long index, CancellationToken ct)
        {
            using var drain = new CancellationTokenSource(Host.BadBlockDrainBound, Host._time);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, drain.Token);
            try
            {
                await channel.WhenSentAcknowledgedAsync(bound.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The server took too long to acknowledge: refuse anyway; it holds fewer verified blocks, never a bad one.
            }
            return new AssetRefusedException(AssetErrors.IntegrityMismatch, $"block {index}");
        }

        /// <summary>
        /// Every check before the first byte: the store and the manifest against the grant, the kept list against the
        /// stored root, and the confined file of the stored length. No whole-file hash: each block is checked as it goes.
        /// </summary>
        private (StoredAsset Stored, byte[] List) Verify(ref ConfinedFile? file, CancellationToken ct)
        {
            var state = Host.LoadFor(NodeId, Open);
            if (!state.Assets.TryGetValue(Open.AssetId, out var stored))
                throw new AssetRefusedException(AssetErrors.Missing, "The store holds no such asset.");
            if (Open.Grant.Generation != stored.Generation)
                throw new AssetRefusedException(AssetErrors.GenerationMismatch,
                    $"The grant is for generation {Open.Grant.Generation}, the store holds {stored.Generation}.");
            if (stored.BlockListRoot is null || stored.BlockSize != AssetBlocks.BlockSize)
                throw new AssetRefusedException(AssetErrors.BlockListMissing, "The file was stored without a block list.");
            if (Open.Grant.Size != stored.Size || !string.Equals(Open.Grant.Sha256, stored.Sha256, StringComparison.Ordinal)
                || !string.Equals(Open.Grant.BlockListRoot, stored.BlockListRoot, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The grant's size, SHA-256 or block-list root is not the stored one's.");
            // The case rule (AssetStore.CaseAlias): an older agent may have left two entries that differ only in case. On a
            // case-insensitive folder their files and lists are one, so no kept list is this id's for sure: no range (the
            // whole read, which hashes the file, stays the fallback), and nothing of either is opened.
            if (AssetStore.CaseAlias(state, Open.AssetId) is not null)
                throw new AssetRefusedException(AssetErrors.BlockListMissing,
                    "The store holds another asset whose id differs from this one only in case; no block list is trusted for it.");
            ct.ThrowIfCancellationRequested();

            byte[] list;
            try
            {
                using var kept = Host._store.OpenBlockList(NodeId, Open.AssetId);
                var expected = AssetBlocks.ListBytes(stored.Size);
                if (kept.Length != expected)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The block list has {kept.Length} bytes, not {expected}.");
                list = kept.ReadAll(expected);
            }
            catch (AssetRefusedException missing) when (missing.Code == AssetErrors.Missing)
            {
                throw new AssetRefusedException(AssetErrors.BlockListMissing, "The node kept no block list for this file.");
            }
            if (AssetBlocks.Root(AssetBlocks.BlockSize, stored.Size, list) != stored.BlockListRoot)
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The kept block list does not hash to the stored root.");
            ct.ThrowIfCancellationRequested();

            file = Host._store.OpenConfined(NodeId, Open.AssetId, state);
            if (file.Length != stored.Size)
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file has {file.Length} bytes, the store {stored.Size}.");
            return (stored, list);
        }
    }

    private sealed class WriteExchange(AssetStoreHost host, string nodeId, AssetOpen open, string linkSessionId)
        : Exchange(host, nodeId, open, linkSessionId)
    {
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _io = new(1, 1);
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] _list = new byte[AssetBlocks.ListBytes(open.Grant.Size)];
        private int _listFilled;
        private AssetBlockChecker? _checker;
        private ConfinedFolder? _folder;
        private ConfinedFolder? _blocks;
        private FileStream? _stream;
        private long _bytes;
        private long _reserved;
        private int _cleaned;
        private bool _claimed;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private string TemporaryName => AssetStoreHost.TemporaryName(Open.AssetId, Open.Grant.Generation);

        protected override async Task RunAsync(LinkChannelHandle channel)
        {
            // Under the same lock as the data and the cleanup: a RESET that lands while the write is prepared cleans up
            // what it prepared, and one that landed before finds nothing to prepare.
            await _io.WaitAsync(CancellationToken.None);
            try
            {
                if (Volatile.Read(ref _cleaned) != 0) return;
                var state = Host.LoadFor(NodeId, Open);
                if (AssetStore.CaseAlias(state, Open.AssetId) is not null)
                    throw new AssetRefusedException(AssetErrors.IdConflict, "The store holds an asset whose id differs from this one only in case.");
                if (!Host._writing.TryAdd(Open.AssetId, _done))
                    throw new AssetRefusedException(AssetErrors.Busy, "Another write of this asset is in flight.");
                _claimed = true;
                if (state.Assets.TryGetValue(Open.AssetId, out var stored))
                {
                    if (stored.Generation == Open.Grant.Generation && stored.Size == Open.Grant.Size
                        && string.Equals(stored.Sha256, Open.Grant.Sha256, StringComparison.Ordinal)
                        && stored.BlockSize == Open.Grant.BlockSize
                        && string.Equals(stored.BlockListRoot, Open.Grant.BlockListRoot, StringComparison.Ordinal))
                        throw new AssetRefusedException(AssetErrors.AlreadyStored, $"Generation {stored.Generation} is already stored here.");
                    if (stored.Generation >= Open.Grant.Generation)
                        throw new AssetRefusedException(AssetErrors.GenerationStale,
                            $"The store holds generation {stored.Generation}; a write of {Open.Grant.Generation} is stale.");
                }
                var pending = Interlocked.Add(ref Host._pendingBytes, Open.Grant.Size) - Open.Grant.Size;
                _reserved = Open.Grant.Size;
                if (Host._store.SpaceProblem(NodeId, state, Open.Grant.Size, stored?.Size ?? 0, pending) is { } full)
                    throw new AssetRefusedException(AssetErrors.StoreFull, full);
                Cancellation.Token.ThrowIfCancellationRequested();
                _folder = Host._store.OpenFolder(NodeId);
                // The block list's folder is held from the start: a link there refuses the write before any byte.
                _blocks = Host._store.OpenBlocksFolder(NodeId);
                _folder.Delete(TemporaryName); // a temporary file an interrupted attempt left (no other write of this id runs)
                _stream = _folder.CreateNew(TemporaryName);
                _ready.TrySetResult(true);
            }
            catch (AssetRefusedException refused)
            {
                Fail(channel, refused);
            }
            catch (Exception error) when (error is OperationCanceledException)
            {
                Clean();
                _ready.TrySetResult(false);
                End(ResetOutcome(error), 0);
            }
            catch (Exception error)
            {
                Host._log.Warn($"Asset write failed: {error.Message}");
                Fail(channel, new AssetRefusedException(AssetErrors.WriteFailed, "The node could not start the write."));
            }
            finally
            {
                _io.Release();
            }
        }

        public override async ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (!await _ready.Task) return;
            await _io.WaitAsync(CancellationToken.None);
            try
            {
                if (Ended || _stream is null) return;
                var payload = data.Payload;
                if (!TakeList(ref payload) || payload.IsEmpty) return;
                var stream = _stream;
                var token = Cancellation.Token;
                // Only a block that matched its list entry reaches the temporary file and the whole-file hash.
                if (!await _checker!.AppendAsync(payload, async block =>
                    {
                        _sha.AppendData(block.Span);
                        _bytes += block.Length;
                        await stream.WriteAsync(block, token);
                    }))
                {
                    Fail(channel, new AssetRefusedException(AssetErrors.IntegrityMismatch, _checker.BadBlock is { } bad
                        ? $"Block {bad} does not match its hash in the block list."
                        : $"The server sent more than the grant's {Open.Grant.Size} bytes."));
                }
            }
            catch (AssetRefusedException refused)
            {
                Fail(channel, refused);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Host._log.Warn($"Asset write failed: {error.Message}");
                Fail(channel, new AssetRefusedException(AssetErrors.WriteFailed, "The node could not write the asset."));
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _io.Release();
            }
        }

        public override async ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (!await _ready.Task) return;
            await _io.WaitAsync(CancellationToken.None);
            try
            {
                if (Ended || _stream is null) return;
                var none = ReadOnlyMemory<byte>.Empty;
                if (!TakeList(ref none) || _checker is not { Complete: true } checker)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch,
                        $"The bytes stop at {_checker?.Received ?? 0} of the grant's {Open.Grant.Size} (block list included: {_listFilled} of {_list.Length}).");
                var sha = Convert.ToHexStringLower(_sha.GetHashAndReset());
                if (ForwardTrailer.Check(channel.RemoteClosePayload.Span, _bytes, sha) is { } truncated)
                    throw new AssetRefusedException(AssetErrors.Truncated, truncated.Message);
                // The final step, after the last block: the whole file against the grant.
                if (_bytes != Open.Grant.Size || sha != Open.Grant.Sha256)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The bytes differ from the grant's size or SHA-256.");
                var root = checker.ComputedRoot;
                if (root != Open.Grant.BlockListRoot)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The blocks received hash to another list root than the grant's.");
                await _stream.FlushAsync(Cancellation.Token);
                _stream.Flush(flushToDisk: true);
                await _stream.DisposeAsync();
                _stream = null;
                Cancellation.Token.ThrowIfCancellationRequested();
                if (Host.BeforePublish is { } beforePublish) await beforePublish(Cancellation.Token);

                // The bytes on the disk, read back through the confinement under their staged name, while a RESET still
                // stops everything (S8 large media M5: at 4 GiB this is the long step). Nothing is published yet, so a
                // RESET here only deletes the temporary file.
                using (var staged = Host._store.OpenStaged(NodeId, Open.AssetId, Open.Grant.Generation))
                    if (staged.Length != Open.Grant.Size || staged.ComputeSha256(Cancellation.Token) != Open.Grant.Sha256)
                        throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The file written is not the bytes received.");
                Cancellation.Token.ThrowIfCancellationRequested();

                // The commit, short and under the store's lock: the store still on, no newer generation, the rename, the
                // published file's confined open and length, the block list kept (for later ranges), the manifest entry;
                // a failure after the rename withdraws this write's file and list. From here a RESET no longer interrupts:
                // the write is recorded, or nothing of it stays.
                Host.BeforeCommit?.Invoke();
                Host._store.Publish(NodeId, Open.AssetId,
                    new StoredAsset(Open.Grant.Generation, Open.Grant.Size, sha, Host._time.GetUtcNow(), AssetBlocks.BlockSize, root),
                    _folder!, TemporaryName, _blocks!, _list);
                try
                {
                    channel.Close(new AssetWriteTrailer(_bytes, sha, AssetBlocks.BlockSize, root).Encode());
                }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or LinkChannelResetException)
                {
                    // Reset meanwhile: the write is recorded all the same; a delete of this generation removes it.
                }
                Clean();
                End("ok", _bytes);
                Host.StoreChanged?.Invoke();
            }
            catch (AssetRefusedException refused)
            {
                Fail(channel, refused);
            }
            catch (OperationCanceledException error)
            {
                Clean();
                End(ResetOutcome(error), _bytes);
            }
            catch (Exception error)
            {
                Host._log.Warn($"Asset write failed: {error.Message}");
                Fail(channel, new AssetRefusedException(AssetErrors.WriteFailed, "The node could not publish the asset."));
            }
            finally
            {
                _io.Release();
            }
        }

        /// <summary>
        /// Takes the block list from the front of the data (it comes first, 32 bytes per block): false, after refusing,
        /// when it does not hash to the grant's root; true otherwise, <paramref name="data"/> then holding what follows it.
        /// The checker exists once the whole list has arrived and matched.
        /// </summary>
        private bool TakeList(ref ReadOnlyMemory<byte> data)
        {
            if (_checker is not null) return true;
            var take = Math.Min(_list.Length - _listFilled, data.Length);
            data.Span[..take].CopyTo(_list.AsSpan(_listFilled));
            _listFilled += take;
            data = data[take..];
            if (_listFilled < _list.Length) return true;
            if (AssetBlocks.Root(AssetBlocks.BlockSize, Open.Grant.Size, _list) != Open.Grant.BlockListRoot)
                throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The block list does not hash to the grant's root.");
            _checker = new AssetBlockChecker(Open.Grant.Size, _list);
            return true;
        }

        protected override void OnAborted() => _ = Task.Run(async () =>
        {
            _ready.TrySetResult(false);
            await _io.WaitAsync(CancellationToken.None);
            try
            {
                Clean();
                End(ResetOutcome(), _bytes);
            }
            finally
            {
                _io.Release();
            }
        });

        private void Fail(LinkChannelHandle channel, AssetRefusedException refused)
        {
            Clean();
            _ready.TrySetResult(false);
            Refused(channel, refused, _bytes);
        }

        /// <summary>Once: the temporary file closed and deleted (a published file is no longer under that name), the space freed.</summary>
        private void Clean()
        {
            if (Interlocked.Exchange(ref _cleaned, 1) != 0) return;
            try
            {
                _stream?.Dispose();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
            }
            _stream = null;
            _folder?.Delete(TemporaryName);
            _folder?.Dispose();
            _blocks?.Delete(AssetStore.BlockListTemporaryName(Open.AssetId, Open.Grant.Generation));
            _blocks?.Dispose();
            Interlocked.Add(ref Host._pendingBytes, -_reserved);
            _reserved = 0;
            if (_claimed) Host._writing.TryRemove(new KeyValuePair<string, TaskCompletionSource>(Open.AssetId, _done));
            _done.TrySetResult();
        }
    }

    private sealed class DeleteExchange(AssetStoreHost host, string nodeId, AssetOpen open, string linkSessionId)
        : Exchange(host, nodeId, open, linkSessionId)
    {
        protected override async Task RunAsync(LinkChannelHandle channel)
        {
            try
            {
                Host.LoadFor(NodeId, Open);
                // A write of this id in flight ends first (published and recorded, or nothing of it kept), so a withdrawal
                // never answers "absent" while that write is about to record its file.
                if (Host._writing.TryGetValue(Open.AssetId, out var write))
                {
                    try
                    {
                        await write.Task.WaitAsync(DeleteWaitsForWrite, Cancellation.Token);
                    }
                    catch (TimeoutException)
                    {
                        throw new AssetRefusedException(AssetErrors.Busy, "A write of this asset is in flight.");
                    }
                }
                Cancellation.Token.ThrowIfCancellationRequested();
                var deleted = Host._store.Delete(NodeId, Open.AssetId, Open.Grant.Generation);
                channel.Close(AssetStoreClient.DeletedPayload(deleted));
                End(deleted ? "ok" : "absent", 0);
                if (deleted) Host.StoreChanged?.Invoke();
            }
            catch (AssetRefusedException refused)
            {
                Refused(channel, refused, 0);
            }
            catch (Exception error) when (error is OperationCanceledException or LinkChannelResetException)
            {
                End(ResetOutcome(error), 0);
            }
            catch (Exception error)
            {
                Host._log.Warn($"Asset delete failed: {error.Message}");
                TryReset(channel, AssetErrors.WriteFailed, "The node could not delete the asset.");
                End(AssetErrors.WriteFailed, 0);
            }
        }
    }
}
