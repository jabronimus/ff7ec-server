using System.Security.Cryptography;
using Ff7ec.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

// Self-contained checks for the server's secure payload handling. Every payload is
// synthetic, so no captures or account data are needed.
const string UserId = "123456789";
const string Host = "api.test";
int checks = 0;
string root = Path.Combine(Path.GetTempPath(), "ff7ec-server-check-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
try
{
    // Secure envelope round trip with both keys.
    foreach (var key in new[] { SecurePayload.ClientApiKey, SecurePayload.ServerApiKey })
    {
        var plain = RandomNumberGenerator.GetBytes(1000);
        var sealedBody = SecurePayload.Encrypt(SecurePayload.Compress(plain), key);
        Check(SecurePayload.Decompress(SecurePayload.Decrypt(sealedBody, key)).SequenceEqual(plain), "Secure payload round trip failed.");
    }
    Throws(() => SecurePayload.Decrypt(new byte[16], SecurePayload.ServerApiKey), "Short payload was accepted.");

    // Every supported wire type survives parse and encode unchanged.
    byte[] mixed = [
        0x08, 0x96, 0x01,                                     // 1: varint 150
        0x11, 1, 2, 3, 4, 5, 6, 7, 8,                         // 2: fixed64
        0x1A, 0x03, (byte)'a', (byte)'b', (byte)'c',          // 3: bytes
        0x25, 0x00, 0x00, 0x80, 0x3F,                         // 4: fixed32 (1.0f)
    ];
    var parsed = ProtobufWire.Parse(mixed);
    Check(parsed.Select(f => f.WireType).SequenceEqual([0, 1, 2, 5]), "Wire types parsed incorrectly.");
    Check(ProtobufWire.ReadInt64(parsed[0]) == 150, "Varint value parsed incorrectly.");
    Check(ProtobufWire.Encode(parsed).SequenceEqual(mixed), "Protobuf round trip changed bytes.");
    Throws(() => ProtobufWire.Parse([0x11, 1, 2, 3]), "Truncated fixed64 was accepted.");
    Throws(() => ProtobufWire.Parse([0x0B]), "Group wire type was accepted.");

    var merger = NewMerger(Path.Combine(root, "data"), out var store);
    var template = Template(userTables: []);

    // Uncaptured write with one endpoint field: acknowledged with an empty field.
    var headers = Headers();
    var ack = merger.CreateGenericWriteResponse("/api/pvt/item/new", UserId,
        Request(ProtoField.LengthDelimited(777, [0x08, 0x01])), template, headers);
    Check(ack is not null, "Generic write was not acknowledged.");
    var ackRoot = OpenResponse(ack!, headers);
    Check(ackRoot.Any(f => f.Number == 101), "Generic ack lost CommonResponse.");
    Check(!ackRoot.Any(f => f.Number == 2001), "Generic ack kept the template's endpoint field.");
    Check(ackRoot.Single(f => f.Number == 777).Value.Length == 0, "Generic ack endpoint field is not empty.");

    // Ambiguous or unreadable requests fall through to 404.
    Check(merger.CreateGenericWriteResponse("/api/pvt/x", UserId,
        Request(ProtoField.LengthDelimited(777, []), ProtoField.LengthDelimited(778, [])), template, Headers()) is null,
        "Ambiguous generic write was acknowledged.");
    Check(merger.CreateGenericWriteResponse("/api/pvt/x", UserId, RandomNumberGenerator.GetBytes(64), template, Headers()) is null,
        "Unreadable generic write was acknowledged.");

    // A saved home background setting is returned in the write response...
    const string Background = "/api/pvt/user/home/background/setting";
    var backgroundRequest = Request(ProtoField.LengthDelimited(526, ProtobufWire.Encode([ProtoField.Varint(1, 42)])));
    headers = Headers();
    var write = merger.CreateWriteResponse(Background, UserId, backgroundRequest, template, headers);
    Check(write is not null, "Background write response missing.");
    Check(BackgroundIds(OpenResponse(write!, headers)).SequenceEqual([42L]), "Write response lacks the new background.");

    // ...and overlaid on later replays, replacing the captured row for the same user.
    await store.AppendAsync(Host, Background, Background + "?user_id=" + UserId, UserId, "hash", null, backgroundRequest,
        merger.GetSavedRowKeys, CancellationToken.None);
    var captured = Template(userTables: [ProtoField.LengthDelimited(242346576, ProtobufWire.Encode([
        ProtoField.Varint(1, ulong.Parse(UserId)), ProtoField.Varint(2, 7)]))]);
    var context = new DefaultHttpContext();
    context.Request.Host = new HostString(Host);
    context.Request.QueryString = new QueryString("?user_id=" + UserId);
    headers = Headers();
    var merged = merger.MergeReplayResponse(context.Request, captured, headers);
    Check(merged is not null, "Replay was not merged.");
    Check(BackgroundIds(OpenResponse(merged!, headers)).SequenceEqual([42L]), "Replay overlay did not replace the background.");

    // The overlay survives a restart.
    merger = NewMerger(Path.Combine(root, "data"), out _);
    headers = Headers();
    merged = merger.MergeReplayResponse(context.Request, captured, headers);
    Check(merged is not null && BackgroundIds(OpenResponse(merged, headers)).SequenceEqual([42L]), "Persisted setting lost on restart.");

    // A later write of the same row replaces the earlier saved write instead of growing the store.
    var newerRequest = Request(ProtoField.LengthDelimited(526, ProtobufWire.Encode([ProtoField.Varint(1, 42), ProtoField.Varint(3, 1)])));
    await store.AppendAsync(Host, Background, Background + "?user_id=" + UserId, UserId, "hash2", null, newerRequest,
        merger.GetSavedRowKeys, CancellationToken.None);
    Check(store.GetRecords(Host, UserId).Count == 1, "Superseded settings write was kept.");

    // Host lookups ignore case and port.
    Check(HostNames.Normalize("API.Example.com:443") == "api.example.com", "Host was not normalized.");
    var upperContext = new DefaultHttpContext();
    upperContext.Request.Host = new HostString(Host.ToUpperInvariant() + ":443");
    upperContext.Request.QueryString = context.Request.QueryString;
    Check(merger.MergeReplayResponse(upperContext.Request, captured, Headers()) is not null, "Overlay missed a normalized host.");

    // Bodies that are not secure protobuf responses are left alone.
    Check(merger.MergeReplayResponse(context.Request, "{\"ok\":true}"u8.ToArray(), Headers()) is null,
        "Plain response was modified.");

    // Responses without user tables are left alone.
    Check(merger.MergeReplayResponse(context.Request, Seal([ProtoField.LengthDelimited(5, [])]), Headers()) is null,
        "Response without CommonResponse was modified.");

    // A newer story choice for the same selection replaces the saved one.
    var storyData = Path.Combine(root, "story");
    var storyStore = new StoryStateStore(NullLogger<StoryStateStore>.Instance, storyData);
    const string Drama = "/api/pvt/story/select/drama";
    foreach (var (choice, hash) in new[] { (1UL, "s1"), (2UL, "s2") })
        await storyStore.AppendAsync(Host, Drama, Drama, UserId, hash,
            Request(ProtoField.LengthDelimited(352, ProtobufWire.Encode([ProtoField.Varint(1, 77), ProtoField.Varint(2, choice)]))),
            CancellationToken.None);
    var storySaved = storyStore.GetSelections(Host.ToUpperInvariant() + ":443", UserId);
    Check(storySaved.Count == 1 && storySaved[0].SelectionIndex == 2, "Latest story choice was not returned.");
    Check(System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(storyData, "story-state.json")))
        .RootElement.GetProperty("records").GetArrayLength() == 1, "Superseded story choice was kept.");

    // Certificates: reused while valid, replaced when the root changes or a host is only a substring.
    var certs = Path.Combine(root, "certs");
    var (leaf1, _) = CertManager.EnsureCertificates(certs, ["api.example.com"]);
    var (leaf2, _) = CertManager.EnsureCertificates(certs, ["api.example.com"]);
    Check(leaf1.Thumbprint == leaf2.Thumbprint, "Valid leaf was not reused.");
    var (leaf3, _) = CertManager.EnsureCertificates(certs, ["example.com"]);
    Check(leaf3.Thumbprint != leaf2.Thumbprint, "Leaf naming only a longer host was reused.");
    File.Delete(Path.Combine(certs, "ff7ec-offline-ca.pfx"));
    var (leaf4, newRoot) = CertManager.EnsureCertificates(certs, ["example.com"]);
    Check(leaf4.Thumbprint != leaf3.Thumbprint && leaf4.Issuer == newRoot.Subject, "Leaf from a replaced root was reused.");

    // A broken override state does not stop other assets on the host from replaying.
    var overrideStates = Path.Combine(root, "asset-overrides");
    Directory.CreateDirectory(Path.Combine(overrideStates, "broken"));
    File.WriteAllText(Path.Combine(overrideStates, "broken", "state.json"), "{ not json");
    var assetStore = new LocalAssetOverrideStore(NullLogger<LocalAssetOverrideStore>.Instance,
        overrideStates, "manifest.test", "/manifest", "assets.test");
    Check(!assetStore.TryGetAsset("assets.test", "/other-asset", out _), "Broken override state served an asset.");
    Throws(() => assetStore.TryGetManifest("manifest.test", "/manifest", out _), "Broken override state hid a manifest error.");

    Console.WriteLine($"All {checks} server checks passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

PartyStateMerger NewMerger(string data, out PartySettingsStore store)
{
    store = new PartySettingsStore(NullLogger<PartySettingsStore>.Instance, data);
    return new PartyStateMerger(store, new StoryStateStore(NullLogger<StoryStateStore>.Instance, data),
        NullLogger<PartyStateMerger>.Instance);
}

static HeaderDictionary Headers() => new() { ["X-Server-Time"] = "1700000000000" };

static byte[] Request(params ProtoField[] endpointFields) =>
    SecurePayload.Encrypt(SecurePayload.Compress(ProtobufWire.Encode(
        [ProtoField.LengthDelimited(101, [0x08, 0x01]), .. endpointFields])), SecurePayload.ClientApiKey);

static byte[] Seal(IEnumerable<ProtoField> fields) =>
    SecurePayload.Encrypt(SecurePayload.Compress(ProtobufWire.Encode(fields)), SecurePayload.ServerApiKey);

// A secure success envelope shaped like the captured store/purchase/restart response.
static byte[] Template(List<ProtoField> userTables)
{
    var user = ProtobufWire.Encode([ProtoField.LengthDelimited(1, ProtobufWire.Encode(userTables)), ProtoField.LengthDelimited(2, [])]);
    var common = ProtobufWire.Encode([ProtoField.LengthDelimited(1, user), ProtoField.Varint(2, 1)]);
    return Seal([ProtoField.LengthDelimited(101, common), ProtoField.LengthDelimited(2001, [0x08, 0x01])]);
}

List<ProtoField> OpenResponse(byte[] body, IHeaderDictionary headers)
{
    var compressed = SecurePayload.Decrypt(body, SecurePayload.ServerApiKey);
    var hash = Convert.ToBase64String(SHA256.HashData(compressed)).Replace('+', '-').Replace('/', '_');
    Check(headers["X-Content-Hash"].ToString() == hash, "X-Content-Hash does not match the response body.");
    return ProtobufWire.Parse(SecurePayload.Decompress(compressed));
}

static IEnumerable<long> BackgroundIds(List<ProtoField> response)
{
    var common = ProtobufWire.Parse(response.Single(f => f.Number == 101).Value);
    var user = ProtobufWire.Parse(common.Single(f => f.Number == 1).Value);
    var tables = ProtobufWire.Parse(user.Single(f => f.Number == 1).Value);
    return tables.Where(f => f.Number == 242346576)
        .Select(f => ProtobufWire.ReadInt64(ProtobufWire.Parse(f.Value).Single(v => v.Number == 2)))
        .ToList();
}

void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}

void Throws(Action action, string message)
{
    try { action(); }
    catch (Exception) { checks++; return; }
    throw new InvalidOperationException(message);
}
