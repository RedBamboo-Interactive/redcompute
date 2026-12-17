using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RedCompute.Node.Credentials;
using RedCompute.Node.Pairing;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// A moved Leaf's source-PC adoption key off Windows: a Linux server that hands its Leaf over (the old zero of a
/// VPS-to-VPS move) keeps the key in the Secret Service, or on a headless machine in the owner-only key file, only
/// with <c>--allow-file-key</c> as pairing asks. The key outlives the command that made it, and signs the same
/// custody proof and the same pairing proof the Windows CNG key signs.
/// </summary>
public sealed class AdoptionKeyStoreTests : IDisposable
{
    private const string Receiver = "https://receiver.leaf.test";
    private const string NodeId = "node_01JTESTTESTTESTTESTTESTTES";
    private const string InstallId = "3f9c2a7be1d04c5f8a6b0e2d4c1f7a93";
    private readonly NodeHome _home = new("adopt-key");

    public void Dispose() => _home.Dispose();

    /// <summary>What <see cref="SystemKeyStores"/> picks on a Linux server with no Secret Service.</summary>
    private sealed class HeadlessLinuxKeyStores(NodePaths paths) : INodeKeyStores
    {
        public INodeKeyStore ForNewKey(bool allowFileKey) => allowFileKey
            ? new FileKeyStore(paths)
            : throw new NodeCommandException("no_secret_service",
                "No Secret Service is available to keep the node key (test). Run the command again with --allow-file-key.");

        public INodeKeyStore ForKeyRef(string keyRef) => new FileKeyStores(paths).ForKeyRef(keyRef);
    }

    private async Task<(int Exit, string Output)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var exit = await new NodeCommands(_home.Environment(keyStores: new HeadlessLinuxKeyStores(_home.Paths)), output).RunAsync(args, default);
        return (exit, output.ToString().Trim());
    }

    [Fact]
    public void The_file_store_keeps_a_key_before_pairing_owner_only_and_deletes_it()
    {
        var store = new FileKeyStore(_home.Paths);
        using var key = store.Create(Receiver);
        Assert.False(File.Exists(_home.Paths.KeyFile));

        store.Keep(key);

        Assert.True(File.Exists(_home.Paths.KeyFile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_home.Paths.KeyFile));
        // Another process (a later command) opens the same key by its reference.
        using (var opened = new FileKeyStore(_home.Paths).Open(key.KeyRef, Receiver)!)
            AssertSameKey(key.Key, opened);
        // Pairing commits the key it opened: the file still holds that key.
        store.Commit(key, NodeId);
        using (var committed = store.Open(key.KeyRef, Receiver)!)
            AssertSameKey(key.Key, committed);
        Assert.True(store.Delete(key.KeyRef, Receiver));
        Assert.Null(store.Open(key.KeyRef, Receiver));
    }

    [SecretServiceFact]
    public void Linux_keeps_an_adoption_key_in_the_secret_service_before_pairing_and_deletes_it()
    {
        var store = new SecretServiceKeyStore();
        var origin = Receiver + "/" + Guid.NewGuid().ToString("N")[..8];
        using var key = store.Create(origin);
        try
        {
            Assert.Null(store.Open(key.KeyRef, origin));
            store.Keep(key);
            using (var kept = store.Open(key.KeyRef, origin)!)
                AssertSameKey(key.Key, kept);
            store.Commit(key, NodeId);
            using (var committed = store.Open(key.KeyRef, origin)!)
                AssertSameKey(key.Key, committed);
        }
        finally
        {
            store.Delete(key.KeyRef, origin);
        }
        Assert.Null(store.Open(key.KeyRef, origin));
    }

    [Fact]
    public async Task A_headless_source_needs_allow_file_key_and_keeps_nothing_without_it()
    {
        var (exit, output) = await RunAsync("storage", "adoption-key", "--server", Receiver);

        Assert.NotEqual(NodeExitCodes.Ok, exit);
        Assert.Contains("--allow-file-key", output);
        Assert.DoesNotContain("adoption_requires_windows", output);
        Assert.False(File.Exists(_home.Paths.KeyFile));
        Assert.Null(_home.Environment().StateStore.Load().PendingAdoption);
    }

    [Fact]
    public async Task A_headless_source_keeps_its_adoption_key_in_the_owner_only_file_and_answers_the_same_key_again()
    {
        var (exit, printed) = await RunAsync("storage", "adoption-key", "--server", Receiver, "--allow-file-key");

        Assert.Equal(NodeExitCodes.Ok, exit);
        var spki = Convert.FromBase64String(printed);
        Assert.True(File.Exists(_home.Paths.KeyFile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_home.Paths.KeyFile));
        var pending = _home.Environment().StateStore.Load().PendingAdoption!;
        Assert.Equal(Receiver, pending.ReceiverOrigin);
        Assert.Equal(FileKeyStore.Prefix + "key.p8", pending.KeyRef);
        using (var kept = new FileKeyStore(_home.Paths).Open(pending.KeyRef, Receiver)!)
            Assert.Equal(spki, kept.ExportSubjectPublicKeyInfo());

        // Idempotent for its receiver (the orchestrator may ask again), refused for another one.
        Assert.Equal((NodeExitCodes.Ok, printed), await RunAsync("storage", "adoption-key", "--server", Receiver, "--allow-file-key"));
        var other = await RunAsync("storage", "adoption-key", "--server", "https://other.leaf.test", "--allow-file-key");
        Assert.Equal(NodeExitCodes.Refused, other.Exit);
        Assert.Contains("different receiving Leaf", other.Output);
        using (var still = new FileKeyStore(_home.Paths).Open(pending.KeyRef, Receiver)!)
            Assert.Equal(spki, still.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task The_kept_key_signs_the_same_custody_and_pairing_proofs_as_the_windows_key()
    {
        var (_, printed) = await RunAsync("storage", "adoption-key", "--server", Receiver, "--allow-file-key");
        var spki = Convert.FromBase64String(printed);
        var pending = _home.Environment().StateStore.Load().PendingAdoption!;
        var store = new FileKeyStore(_home.Paths);

        // Custody: the receiver pinned SHA-256(SPKI) and checks the ES256 signature over the custody body.
        using (var key = store.Open(pending.KeyRef, Receiver)!)
        {
            var digest = new string('a', 64);
            var sealedCustody = JsonNode.Parse(MoveAdoptionProof.SealCustody(key, digest))!;
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(spki)), sealedCustody["fingerprint"]!.GetValue<string>());
            var envelope = sealedCustody["manifest"]!;
            Assert.Equal("ES256", envelope["algorithm"]!.GetValue<string>());
            Assert.Equal(spki, Convert.FromBase64String(envelope["publicKey"]!.GetValue<string>()));
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(spki, out _);
            var body = Convert.FromBase64String(envelope["payload"]!.GetValue<string>());
            Assert.True(verifier.VerifyData(body, Convert.FromBase64String(envelope["signature"]!.GetValue<string>()),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            Assert.Contains(digest, Encoding.UTF8.GetString(body));
        }

        // Pairing with --adopt-source-pc: the same key, its proof, and the key still there once committed.
        using var serverKey = NoiseKeyPair.Generate();
        var info = NodeLinkKeyInfo.For(serverKey.PublicKey);
        var http = new StubHttp((request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != NodeServerClient.PairPath)
                return Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            return Json(HttpStatusCode.Created, new JsonObject
            {
                ["nodeId"] = NodeId,
                ["serverOrigin"] = Receiver,
                ["serverInstallId"] = InstallId,
                ["fingerprint"] = NodeCrypto.Fingerprint(Convert.FromBase64String(JsonNode.Parse(body)!["publicKey"]!.GetValue<string>())),
                ["linkKey"] = new JsonObject
                {
                    ["protocol"] = info.Protocol, ["publicKey"] = info.PublicKey, ["fingerprint"] = info.Fingerprint, ["keyId"] = info.KeyId,
                },
            });
        });
        using var client = new NodeServerClient(http);
        var adoption = pending with { NodeId = NodeId, ReceiverInstallId = InstallId };
        var pairing = await client.PairAsync(Receiver, "ABCD-EFGH", "old-zero", store,
            new MachineDescription("old-zero", "ab12", "linux", "x64", "Ubuntu 24.04"), new AgentInfo("0.1.0", "linux", "x64"),
            DateTimeOffset.UtcNow, CancellationToken.None, adoption);

        var sent = JsonNode.Parse(http.Requests[0].Body)!;
        Assert.Equal(printed, sent["publicKey"]!.GetValue<string>());
        Assert.Equal("file", sent["credentialStore"]!.GetValue<string>());
        Assert.Equal(NodeId, sent["adoptionNodeId"]!.GetValue<string>());
        using (var verifier = ECDsa.Create())
        {
            verifier.ImportSubjectPublicKeyInfo(spki, out _);
            Assert.True(verifier.VerifyData(Encoding.UTF8.GetBytes($"leaf-node-pair.v1\nABCDEFGH\n{printed}\n{Receiver}"),
                NodeCrypto.FromBase64Url(sent["proof"]!.GetValue<string>()), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
        Assert.Equal(pending.KeyRef, pairing.KeyRef);
        Assert.Equal("file", pairing.CredentialStore);
        using (var committed = store.Open(pairing.KeyRef, Receiver)!)
            Assert.Equal(spki, committed.ExportSubjectPublicKeyInfo());
        Assert.NotNull(store.OpenLinkKey(pairing.KeyRef, Receiver));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static void AssertSameKey(ECDsa expected, ECDsa actual)
    {
        Assert.Equal(expected.ExportSubjectPublicKeyInfo(), actual.ExportSubjectPublicKeyInfo());
        var data = Encoding.UTF8.GetBytes("leaf-node");
        Assert.True(expected.VerifyData(data, actual.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
    }
}
