// SPDX-License-Identifier: GPL-3.0-only
// Adapted from lukemarshburn/xbox-save-sync Core/XboxBroker.cs and
// NotHGM/save-garage engine/xbox_cloud/native_bridge.py (LotteWS, GPL-3.0).
// Async cancellation, per-operation scope, bounded IPC and HTTP adaptation are XBsync changes.
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XBsync.Models;

namespace XBsync.Services;

public interface IXboxWriteSession : IAsyncDisposable
{
    string Xuid { get; }
    string Scid { get; }
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token);
}

public interface IXboxWriteSessionFactory
{
    Task<IXboxWriteSession> OpenAsync(string xuid, GameTitle game, CancellationToken token);
}

public sealed class XboxAppWriteSessionFactory : IXboxWriteSessionFactory
{
    public Task<IXboxWriteSession> OpenAsync(string xuid, GameTitle game, CancellationToken token) =>
        XboxAppWriteSession.OpenAsync(xuid, game, token);
}

internal sealed class XboxAppWriteSession : IXboxWriteSession
{
    internal const int MaximumPayloadBytes = 64 * 1024 * 1024;
    private const int MaximumEnvelopeChars = (MaximumPayloadBytes + 2) / 3 * 4 + 65536;
    private readonly string _job;
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private bool _disposed;
    public string Xuid { get; }
    public string Scid { get; }

    private XboxAppWriteSession(string xuid, GameTitle game)
    {
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            throw new XboxServiceException("Xbox app replacement currently requires Windows on an Intel/AMD 64-bit PC.");
        if (!ulong.TryParse(xuid, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
            !Guid.TryParse(game.ServiceConfigurationId, out var scid) || scid == Guid.Empty)
            throw new XboxServiceException("A valid selected Xbox account and game are required.");
        Xuid = id.ToString(CultureInfo.InvariantCulture);
        Scid = scid.ToString("D");
        _root = $"https://titlestorage.xboxlive.com/connectedstorage/users/xuid({Xuid})/scids/{Scid}";
        _job = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XBsync", "Broker", Guid.NewGuid().ToString("N"));
    }

    internal static async Task<IXboxWriteSession> OpenAsync(string xuid, GameTitle game, CancellationToken token)
    {
        var session = new XboxAppWriteSession(xuid, game);
        try { await session.StartAsync(token).ConfigureAwait(false); return session; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("native.start.failed", ex);
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartAsync(CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(100));
        var cancel = startup.Token;
        try
        {
            Directory.CreateDirectory(_job);
            foreach (var name in new[] { "launch_xbox_app_broker.ps1", "native_storage_broker.ps1" })
            {
                using var script = Assembly.GetExecutingAssembly().GetManifestResourceStream("xbox/" + name)
                    ?? throw new XboxServiceException("The Xbox app helper is missing from this build.");
                await using var output = File.Create(Path.Combine(_job, name));
                await script.CopyToAsync(output, cancel).ConfigureAwait(false);
            }
            var metadata = Path.Combine(_job, "target.json");
            var ready = Path.Combine(_job, "state.json");
            foreach (var path in new[] { metadata, ready })
                if (path.IndexOfAny(['"', '\r', '\n', '\0']) >= 0)
                    throw new XboxServiceException("The Windows user folder contains a character the Xbox app helper cannot use.");
            await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(new { xuid = Xuid, scid = Scid }), cancel).ConfigureAwait(false);
            var pipeName = "XboxSaveTransfer-" + Guid.NewGuid().ToString("N");
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_job, "launch_xbox_app_broker.ps1"), "-Metadata", metadata, "-Output", ready, "-PipeName", pipeName })
                info.ArgumentList.Add(arg);
            DiagnosticLog.Write("native.start");
            using (var launcher = Process.Start(info) ?? throw new XboxServiceException("Windows could not start the Xbox app helper."))
            {
                var stdout = launcher.StandardOutput.ReadToEndAsync(cancel);
                var stderr = launcher.StandardError.ReadToEndAsync(cancel);
                try { await launcher.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(30), cancel).ConfigureAwait(false); }
                catch { try { launcher.Kill(true); } catch { } throw; }
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                if (launcher.ExitCode != 0)
                {
                    var state = await ReadStateAsync(ready, cancel).ConfigureAwait(false);
                    throw StartFailure(state);
                }
            }
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var state = await ReadStateAsync(ready, cancel).ConfigureAwait(false);
                if (state is { } status)
                {
                    if (status.TryGetProperty("errorType", out _) || status.TryGetProperty("launcherError", out _))
                        throw StartFailure(status);
                    if (status.TryGetProperty("ready", out var value) && value.ValueKind == JsonValueKind.True)
                    {
                        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await _pipe.ConnectAsync(10000, cancel).ConfigureAwait(false);
                        _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 65536, leaveOpen: true);
                        _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 65536, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
                        if (!status.TryGetProperty("server_profile_verified", out var verified) || verified.ValueKind != JsonValueKind.True ||
                            status.GetProperty("xuid").GetString() != Xuid || status.GetProperty("scid").GetString() != Scid)
                            throw new XboxServiceException("The Xbox app account or game differs from XBsync. Sign into the same account in both apps.");
                        DiagnosticLog.Write("native.account.verified");
                        return;
                    }
                    if (status.TryGetProperty("complete", out var complete) && complete.ValueKind == JsonValueKind.True)
                        throw StartFailure(status);
                }
                await Task.Delay(150, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && !token.IsCancellationRequested)
        { throw new XboxServiceException("The Xbox app sign-in timed out. Open the Xbox app, check its account, and retry."); }
    }

    private static async Task<JsonElement?> ReadStateAsync(string path, CancellationToken token)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 65536) return null;
            using var document = await JsonDocument.ParseAsync(file, cancellationToken: token).ConfigureAwait(false);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static XboxServiceException StartFailure(JsonElement? state)
    {
        string Read(string key) => state is { } value && value.TryGetProperty(key, out var prop) ? prop.ToString() : "";
        var reason = Read("reason");
        var message = reason switch
        {
            "No Xbox app account is signed in" => "Sign into the Xbox app for Windows with the same account as XBsync.",
            "Selected Xbox app account mismatch" or "Native profile identity mismatch" => "The Xbox app and XBsync accounts do not match. Sign into the same account in both apps.",
            "Native server profile verification failed" => "Xbox Live did not accept the Xbox app sign-in. Open the Xbox app and sign in again.",
            _ => "The Xbox app helper could not start. Check that the Xbox app and Gaming Services are installed and the Xbox app is signed in."
        };
        var hr = Read("hresult");
        if (Regex.IsMatch(hr, "^0x[0-9a-fA-F]{8}$")) message += " Windows error: " + hr + ".";
        // Stage is from our embedded script; it never contains credentials or file paths.
        var stage = Read("stage");
        if (stage is "LoadXboxApp" or "SignIn" or "ProfileCheck" or "Pipe") message += " Stage: " + stage + ".";
        DiagnosticLog.Write("native.start.failure." + (stage is "LoadXboxApp" or "SignIn" or "ProfileCheck" or "Pipe" ? stage : "Launch") + (Regex.IsMatch(hr, "^0x[0-9a-fA-F]{8}$") ? "." + hr : ""));
        return new XboxServiceException(message);
    }

    internal static void ValidateRequest(string root, HttpRequestMessage request)
    {
        var raw = request.RequestUri?.OriginalString ?? "";
        var path = raw.Split('?')[0];
        if (raw.Any(char.IsWhiteSpace) || raw.Contains('\\') || raw.Contains('#') ||
            Regex.IsMatch(path, @"\.\.|%2e|%2f|%5c|%00", RegexOptions.IgnoreCase) ||
            !(raw == root || raw.StartsWith(root + "/", StringComparison.Ordinal) || raw.StartsWith(root + "?", StringComparison.Ordinal)))
            throw new XboxServiceException("The Xbox app helper refused a request outside the selected account and game.");
        var method = request.Method.Method;
        if (method is not ("GET" or "HEAD" or "PUT" or "POST" or "DELETE") ||
            method == "DELETE" && !raw.StartsWith(root + "/lock?", StringComparison.Ordinal))
            throw new XboxServiceException("The Xbox app helper refused this storage operation.");
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        ValidateRequest(_root, request);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed || _pipe is null || _writer is null || _reader is null)
                throw new XboxServiceException("The Xbox app connection closed. Refresh and retry.");
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (body.Length > 8 * 1024 * 1024) throw new XboxServiceException("The storage request is too large.");
            var headers = request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? [])
                .Where(h => !new[] { "authorization", "signature", "host", "cookie", "content-length" }.Contains(h.Key.ToLowerInvariant()))
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var payload = JsonSerializer.Serialize(new { command = "http", method = request.Method.Method,
                url = request.RequestUri!.AbsoluteUri, headers, body_base64 = Convert.ToBase64String(body) });
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(75));
            try
            {
                await _writer.WriteLineAsync(payload.AsMemory(), deadline.Token).ConfigureAwait(false);
                var line = await ReadBoundedLineAsync(_reader, MaximumEnvelopeChars, deadline.Token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(line);
                return DecodeResponse(document.RootElement, request);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
            {
                // An interrupted exchange cannot safely share the pipe with another request.
                _pipe.Dispose(); _pipe = null;
                DiagnosticLog.Write("native.exchange.failed", ex);
                if (ex is OperationCanceledException && token.IsCancellationRequested) throw;
                throw new XboxServiceException("The Xbox app connection stopped or timed out. A sent write may have reached Xbox; refresh before retrying.");
            }
        }
        finally { _gate.Release(); }
    }

    internal static async Task<string> ReadBoundedLineAsync(StreamReader reader, int maximum, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[65536];
        // StreamReader does not expose a bounded ReadLine. Read in chunks and require
        // the one outstanding reply to end at a newline (requests are serialized).
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum - result.Length + 1)), token).ConfigureAwait(false);
            if (count == 0) throw new IOException("The Xbox app pipe closed.");
            var newline = Array.IndexOf(buffer, '\n', 0, count);
            var length = newline < 0 ? count : newline;
            if (result.Length + length > maximum) throw new IOException("The Xbox app response exceeded the IPC limit.");
            result.Append(buffer, 0, length);
            if (newline >= 0)
            {
                if (newline != count - 1) throw new IOException("Unexpected data after Xbox app response.");
                return result.ToString();
            }
        }
    }

    internal static HttpResponseMessage DecodeResponse(JsonElement reply, HttpRequestMessage request)
    {
        if (reply.TryGetProperty("native_error", out _))
        {
            var hr = reply.TryGetProperty("hresult", out var value) && Regex.IsMatch(value.ToString(), "^0x[0-9a-fA-F]{8}$") ? value.ToString() : "unavailable";
            DiagnosticLog.Write("native.remote.failed." + hr);
            throw new XboxServiceException("The Xbox app could not sign or send the storage request. Windows error: " + hr + ".");
        }
        if (!reply.TryGetProperty("status", out var status) || !status.TryGetInt32(out var code) || code < 100 || code > 599)
            throw new IOException("The Xbox app returned an invalid HTTP status.");
        var encoded = reply.TryGetProperty("body_base64", out var content) ? content.GetString() ?? "" : "";
        if (encoded.Length > (MaximumPayloadBytes + 2) / 3 * 4) throw new IOException("The Xbox app response exceeded the save payload limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new IOException("The Xbox app returned invalid save data."); }
        var response = new HttpResponseMessage((HttpStatusCode)code) { RequestMessage = request, Content = new ByteArrayContent(bytes) };
        if (reply.TryGetProperty("headers", out var headers))
            foreach (var header in headers.EnumerateObject())
            {
                var name = header.Name.ToLowerInvariant();
                if (name is not ("etag" or "retry-after" or "content-type" or "content-length" or "last-modified")) continue;
                var text = header.Value.ToString();
                if (name == "content-length" && request.Method != HttpMethod.Head) continue;
                if (!response.Headers.TryAddWithoutValidation(name, text)) response.Content.Headers.TryAddWithoutValidation(name, text);
            }
        return response;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        // Closing the pipe makes the broker exit. Never block on an unresponsive close command.
        try { _pipe?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        _pipe = null; _reader = null; _writer = null;
        try { Directory.Delete(_job, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _gate.Dispose();
        DiagnosticLog.Write("native.closed");
        return ValueTask.CompletedTask;
    }
}
