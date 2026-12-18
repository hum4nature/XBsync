using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using XBsync.Models;
using XBsync.Services;

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}
var game = new GameTitle("555", "Test title", "12345678-1234-1234-1234-123456789abc", "Test.PFN", null);
var fake = new FakeCloud();
using var client = new HttpClient(fake);
var factory = new FakeSessionFactory(client);
using var service = new CloudSaveService(client, new XboxAuthenticationService(), client, factory);
var token = CancellationToken.None;
var source = Path.GetTempFileName();
var backups = new List<string>();
try
{
    var backup = await service.BackupAllAsync("123", game, token);
    backups.Add(backup.ManifestPath);
    Check(backup.Entries.Count == 2 && backup.Entries.Any(e => e.Size == 0), "Backup includes zero-byte and ordinary payloads");
    Check(fake.Mutations == 0, "Backup sends no write requests");
    var container = (await service.GetContainersAsync("123", game, token)).Single();
    var file = (await service.GetFilesAsync("123", game, container, token)).Single(f => f.Name == "data");
    await File.WriteAllBytesAsync(source, [7, 8, 9]);
    var preview = await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(false), token);
    backups.Add(preview.BackupPath);
    Check(!preview.Applied && fake.Mutations == 0 && factory.Starts == 0, "Dry run sends no write requests and never starts native sign-in");
    factory.WrongAccount = true;
    try { await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), token); throw new Exception("Expected native mismatch"); }
    catch (XboxServiceException ex) { Check(ex.Message.Contains("different account") && fake.Mutations == 0, "Mismatched native account is rejected before any write"); }
    factory.WrongAccount = false;
    var starts = factory.Starts;
    using (var cancelled = new CancellationTokenSource())
    {
        try
        {
            await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => { cancelled.Cancel(); return Task.FromResult(true); }, cancelled.Token);
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException) { Check(factory.Starts == starts && fake.Mutations == 0, "Cancellation at preview starts no native session or write"); }
    }
    factory.FailStart = true;
    try { await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), token); throw new Exception("Expected failed sign-in"); }
    catch (XboxServiceException ex) { Check(ex.Message.Contains("sign-in") && fake.Mutations == 0, "Failed native sign-in does not send a write"); }
    factory.FailStart = false;
    fake.DenyLock = true;
    try
    {
        await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), token);
        throw new Exception("Expected lock denial");
    }
    catch (XboxServiceException ex)
    {
        Check(ex.StatusCode == HttpStatusCode.Forbidden && ex.Message.Contains("No upload was started"), "Denied lock is reported precisely");
    }
    Check(fake.Mutations == 1 && fake.ContainerCommits == 0 && !fake.Locked && fake.Data("data").SequenceEqual(new byte[]{1,2,3}), "403 causes no upload, commit or lock deletion");
    using var downloaded = new MemoryStream();
    await service.DownloadAsync("123", game, file, downloaded, null, token);
    Check(downloaded.ToArray().SequenceEqual(new byte[]{1,2,3}), "Download still works after denied write");
    using var packed = new MemoryStream();
    var packedResult = await service.DownloadPackedAsync("123", game, [container], packed, 1, null, token);
    Check(packed.Length > 0, "Packed download still works after denied write");
    fake.DenyLock = false;
    var applied = await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), token);
    backups.Add(applied.BackupPath);
    Check(applied.Applied && fake.Data("data").SequenceEqual(new byte[]{7,8,9}), "Replacement stages fresh atom and verifies bytes");
    Check(fake.Mapping["other"] == fake.OriginalOther && fake.Data("other").Length == 0, "Unrelated atom preserved");
    var restored = await service.RestoreBackupAsync("123", game, backup.ManifestPath, (_, _) => Task.FromResult(true), token);
    backups.Add(restored.BackupPath);
    Check(restored.Applied && fake.Data("data").SequenceEqual(new byte[]{1,2,3}) && fake.Data("other").Length == 0, "Restore returns original bytes");
    file = (await service.GetFilesAsync("123", game, (await service.GetContainersAsync("123", game, token)).Single(), token)).Single(f => f.Name == "data");
    fake.LoseLockReply = true;
    try { await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), token); throw new Exception("Expected lost lock reply"); }
    catch (XboxServiceException) { Check(!fake.Locked && fake.Data("data").SequenceEqual(new byte[]{1,2,3}), "Lost lock reply releases only the operation's own lock without uploading"); }
    using (var cancelledUpload = new CancellationTokenSource())
    {
        fake.AfterBlock = cancelledUpload.Cancel;
        var beforeCommits = fake.ContainerCommits;
        try { await service.ReplaceSelectedAsync("123", game, file, source, (_, _) => Task.FromResult(true), cancelledUpload.Token); throw new Exception("Expected cancelled upload"); }
        catch (XboxServiceException) { Check(fake.ContainerCommits == beforeCommits && !fake.Locked && fake.Data("data").SequenceEqual(new byte[]{1,2,3}), "Cancellation after staging does not commit and releases own lock"); }
        finally { fake.AfterBlock = null; }
    }
    var commits = fake.ContainerCommits;
    try
    {
        await service.ReplaceSelectedAsync("123", game, file, source, (_, _) =>
        {
            fake.Revision++;
            return Task.FromResult(true);
        }, token);
        throw new Exception("Expected conflict");
    }
    catch (XboxServiceException ex) { Check(ex.Message.Contains("No cloud write was started"), "Version conflict blocks write before lock acquisition"); }
    Check(fake.ContainerCommits == commits && !fake.Locked, "Version conflict leaves no lock or commit");
    var mutations = fake.Mutations;
    try { await service.BackupAllAsync("999", game, token); throw new Exception("Expected account rejection"); }
    catch (XboxServiceException) { Check(fake.Mutations == mutations, "Other account cannot be managed"); }
    Check(factory.Starts == factory.Disposals, "Every native session is closed on success and failure");
    var root = "https://titlestorage.xboxlive.com/connectedstorage/users/xuid(123)/scids/" + game.ServiceConfigurationId;
    foreach (var url in new[] { root.Replace("xuid(123)", "xuid(999)"), root + "extra/lock", root + "/../other", root + "/%2e%2e/other", root.Replace("https:", "http:") })
    {
        try { using var wrong = new HttpRequestMessage(HttpMethod.Put, url); XboxAppWriteSession.ValidateRequest(root, wrong); throw new Exception("Expected scope rejection"); }
        catch (XboxServiceException) { }
    }
    Check(true, "Broker rejects different account, different SCID prefix, traversal and insecure URLs");
    using (var responseRequest = new HttpRequestMessage(HttpMethod.Get, root))
    {
        using var error = JsonDocument.Parse("{\"native_error\":\"Some.Exception\",\"hresult\":\"0x80070005\"}");
        try { XboxAppWriteSession.DecodeResponse(error.RootElement, responseRequest); throw new Exception("Expected native failure"); }
        catch (XboxServiceException ex) { Check(ex.Message.Contains("0x80070005"), "Native errors encoded as strings are handled correctly"); }
    }
    using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("too long\n")))
    using (var reader = new StreamReader(stream))
    {
        try { await XboxAppWriteSession.ReadBoundedLineAsync(reader, 3, token); throw new Exception("Expected bounded IPC rejection"); }
        catch (IOException) { Check(true, "Oversized broker messages are rejected"); }
    }
    // Tamper a backup payload and confirm it cannot be used.
    var entry = backup.Entries.Single(e => e.Name == "data");
    await File.WriteAllBytesAsync(SaveBackupStore.PayloadPath(Path.GetDirectoryName(backup.ManifestPath)!, entry.Index), [9,9,9]);
    try { await service.RestoreBackupAsync("123", game, backup.ManifestPath, (_, _) => Task.FromResult(true), token); throw new Exception("Expected hash failure"); }
    catch (InvalidDataException) { Check(fake.Mutations == mutations, "Corrupt backup rejected without write"); }
}
finally
{
    File.Delete(source);
    foreach (var path in backups) Directory.Delete(Path.GetDirectoryName(path)!, true);
}

sealed class FakeCloud : HttpMessageHandler
{
    public const string Container = "slot,savedGame";
    public string OriginalOther { get; } = Guid.NewGuid().ToString("D") + ",binary";
    public Dictionary<string,string> Mapping { get; } = new();
    private readonly Dictionary<string, byte[]> _atoms = new();
    private readonly Dictionary<string, List<byte[]>> _blocks = new();
    public int Revision { get; set; } = 1;
    public int Mutations { get; private set; }
    public int ContainerCommits { get; private set; }
    public bool Locked { get; private set; }
    public bool DenyLock { get; set; }
    public bool LoseLockReply { get; set; }
    public Action? AfterBlock { get; set; }
    private string Etag => $"\"v{Revision}\"";
    public FakeCloud()
    {
        Mapping["data"] = Guid.NewGuid().ToString("D");
        Mapping["other"] = OriginalOther;
        _atoms[Mapping["data"]] = [1,2,3];
        _atoms[OriginalOther] = [];
    }
    public byte[] Data(string name) => _atoms[Mapping[name]];
    private static HttpResponseMessage Reply(HttpStatusCode status, byte[]? content = null, string? etag = null)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(content ?? []) };
        if (etag is not null) response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }
    private static HttpResponseMessage Json(object data, string? etag = null) => Reply(HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(data), etag);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        var method = request.Method.Method;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (method is not ("GET" or "HEAD"))
        {
            if (uri.Host == "titlestorage.xboxlive.com" && request.Headers.Authorization is not null)
                throw new Exception("A control write incorrectly used XBsync read credentials");
            Mutations++;
        }
        if (uri.Host == "mock.blob.core.windows.net")
        {
            if (!Locked || request.Headers.Authorization is not null) return Reply(HttpStatusCode.Forbidden);
            _blocks[path.TrimStart('/')].Add(await request.Content!.ReadAsByteArrayAsync(token));
            AfterBlock?.Invoke();
            return Reply(HttpStatusCode.Created);
        }
        if (uri.Host != "titlestorage.xboxlive.com") throw new Exception("Unexpected network destination");
        var suffix = path.Split("/scids/")[1];
        suffix = suffix.Contains('/') ? suffix[(suffix.IndexOf('/') + 1)..] : "";
        if (method == "GET" && suffix == "") return Json(new { blobs = new[] { new { fileName = Container, displayName = "Slot", eTag = $"\"listing{Revision}\"" } } });
        if (method == "GET" && suffix == Container) return Json(new { atoms = Mapping }, Etag);
        if (method is "GET" or "HEAD" && (_atoms.TryGetValue(suffix, out var data) || _atoms.TryGetValue(suffix.Replace(",binary", ""), out data)))
            return Reply(HttpStatusCode.OK, data, "\"atom\"");
        if (suffix == "lock" && method == "PUT")
        {
            if (DenyLock) return Reply(HttpStatusCode.Forbidden);
            if (Locked) return Reply(HttpStatusCode.Conflict);
            Locked = true;
            if (LoseLockReply) { LoseLockReply = false; throw new HttpRequestException("Simulated lost response"); }
            return Reply(HttpStatusCode.OK);
        }
        if (suffix == "lock" && method == "DELETE") { Locked = false; return Reply(HttpStatusCode.NoContent); }
        if (!Locked || !request.Headers.Contains("x-xbl-lock-ext")) return Reply(HttpStatusCode.Forbidden);
        if (suffix.StartsWith("atoms/") && method == "POST")
        {
            var id = suffix[6..];
            if (uri.Query.Contains("commit=true"))
            {
                _atoms[id + ",binary"] = _blocks[id].SelectMany(b => b).ToArray();
                return Reply(HttpStatusCode.OK);
            }
            _blocks[id] = [];
            return Json(new { blobUri = "https://mock.blob.core.windows.net/" + id + "?sig=test" });
        }
        if (suffix == "savedgames/slot" && method == "PUT")
        {
            if (!request.Headers.IfMatch.Any(t => t.ToString() == Etag)) return Reply(HttpStatusCode.PreconditionFailed);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var next = doc.RootElement.GetProperty("atoms").EnumerateArray().ToDictionary(
                e => e.GetProperty("name").GetString()!, e => e.GetProperty("atom").GetString()! + ",binary");
            Mapping.Clear(); foreach (var p in next) Mapping.Add(p.Key,p.Value);
            Revision++; ContainerCommits++;
            return Reply(HttpStatusCode.OK);
        }
        throw new Exception($"Unexpected mock call: {method} {suffix}");
    }
}

sealed class FakeSessionFactory(HttpClient client) : IXboxWriteSessionFactory
{
    public bool WrongAccount { get; set; }
    public bool FailStart { get; set; }
    public int Starts { get; private set; }
    public int Disposals { get; private set; }
    public Task<IXboxWriteSession> OpenAsync(string xuid, GameTitle game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FailStart) throw new XboxServiceException("Simulated native sign-in failure.");
        Starts++;
        return Task.FromResult<IXboxWriteSession>(new Session(this, WrongAccount ? "999" : xuid, game.ServiceConfigurationId!));
    }
    private sealed class Session(FakeSessionFactory owner, string xuid, string scid) : IXboxWriteSession
    {
        public string Xuid => xuid;
        public string Scid => scid;
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Authorization is not null) throw new Exception("Read token leaked into native request");
            return owner.SendAsync(request, token);
        }
        public ValueTask DisposeAsync() { owner.Disposals++; return ValueTask.CompletedTask; }
    }
    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => client.SendAsync(request, token);
}
