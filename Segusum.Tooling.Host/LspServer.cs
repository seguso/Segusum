using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Segusum.Scripting.Tooling;

/// <summary>LSP 3.17 stdio transport for the existing C# semantic service.
/// The coordinator applies messages in order and captures query snapshots.
/// Heavy queries run on a separate serialized semantic lane; unique definitions
/// are answered directly. The reader remains available for cancellation.</summary>
internal sealed class LspServer(ToolingHost host, Stream input, Stream output)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const int MaxMessageBytes = 64 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pending = new();
    private readonly Channel<Message> queue = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private bool initialized;
    private bool shutdown;
    private readonly SemaphoreSlim responseGate = new(1, 1);
    // Only the coordinator mutates active. Workers own their captured queries.
    private readonly List<ActiveQuery> active = new();
    private sealed record ActiveQuery(Message Message, Task Work);
    private sealed record Message(JsonElement? Id, string Method, JsonElement Params,
        CancellationTokenSource? Cancellation, long ReceivedAt);
    private static bool IsQuery(string method) => method is "textDocument/definition" or
        "textDocument/completion" or "textDocument/references" or "textDocument/rename";
    private sealed class LspError(int code, string message) : Exception(message) { public int Code { get; } = code; }

    internal async Task RunAsync()
    {
        var worker = Task.Run(ProcessQueueAsync);
        try
        {
            while (await ReadMessageAsync() is { } json)
            {
                if (!json.TryGetProperty("method", out var methodValue) || methodValue.ValueKind != JsonValueKind.String) continue;
                var method = methodValue.GetString()!;
                var parameters = json.TryGetProperty("params", out var p) ? p : default;
                if (method == "$/cancelRequest")
                {
                    if (parameters.TryGetProperty("id", out var cancelledId) &&
                        pending.TryGetValue(cancelledId.GetRawText(), out var cancellation))
                    {
                        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    continue;
                }
                if (method == "exit") break;
                JsonElement? id = json.TryGetProperty("id", out var requestId) ? requestId : null;
                CancellationTokenSource? cts = null;
                if (id.HasValue)
                {
                    cts = new CancellationTokenSource();
                    // Budget starts at receipt, including coordinator and semantic queues.
                    if (IsQuery(method)) cts.CancelAfter(TimeSpan.FromSeconds(method == "textDocument/rename" ? 60 : 15));
                    if (!pending.TryAdd(id.Value.GetRawText(), cts))
                    {
                        cts.Dispose();
                        continue;
                    }
                }
                await queue.Writer.WriteAsync(new Message(id, method, parameters, cts, Stopwatch.GetTimestamp()));
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            await worker;
        }
    }

    private async Task DrainAsync()
    {
        await Task.WhenAll(active.Select(x => x.Work));
        active.Clear();
    }

    private static void Cancel(Message message)
    {
        try { message.Cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelActive(Func<Message, bool> predicate)
    {
        foreach (var job in active)
            if (!job.Work.IsCompleted && predicate(job.Message)) Cancel(job.Message);
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var message in queue.Reader.ReadAllAsync())
            {
                active.RemoveAll(x => x.Work.IsCompleted);
                bool dispatched = false;
                try
                {
                    var ct = message.Cancellation?.Token ?? CancellationToken.None;
                    ct.ThrowIfCancellationRequested();
                    if (IsQuery(message.Method))
                    {
                        if (!initialized) throw new LspError(-32002, "Server not initialized.");
                        if (shutdown) throw new LspError(-32600, "Server is shutting down.");
                        if (!message.Id.HasValue) continue;
                        // Obsolete completion work cannot queue up behind newer completion.
                        // A single client consumes the latest completion result.
                        if (message.Method == "textDocument/completion")
                            CancelActive(x => x.Method == "textDocument/completion");

                        var query = await PrepareQueryAsync(message, ct);
                        ct.ThrowIfCancellationRequested();
                        if (query == null || query.FastResult != null)
                        {
                            Console.Error.WriteLine($"lspQuery lane=fast method={message.Method} id={message.Id.Value.GetRawText()} elapsedMs={Stopwatch.GetElapsedTime(message.ReceivedAt).TotalMilliseconds:0.0} activeSemantic={active.Count(x => !x.Work.IsCompleted)}");
                            await SendResultAsync(message, query == null ? null : FormatResult(query, message.Params, query.FastResult), ct);
                        }
                        else
                        {
                            // Task.Run is required even if the semantic semaphore is free:
                            // building a workspace is synchronous CPU work.
                            var work = Task.Run(() => CompleteQueryAsync(message, query));
                            active.Add(new ActiveQuery(message, work));
                            dispatched = true;
                        }
                    }
                    else
                    {
                        if (message.Method == "shutdown") await DrainAsync();
                        long before = host.LspOpenRevision;
                        var result = await DispatchAsync(message.Method, message.Params, ct);
                        // Text changes supersede captured requests. Disk notifications
                        // are conservatively invalidating until their next staged read.
                        if (before != host.LspOpenRevision ||
                            (host.LspHasPendingDiskChanges &&
                             (message.Method is "textDocument/didSave" or "workspace/didChangeWatchedFiles")))
                            CancelActive(_ => true);
                        ct.ThrowIfCancellationRequested();
                        await SendResultAsync(message, result, ct);
                    }
                }
                catch (Exception ex) { await SendErrorAsync(message, ex); }
                finally
                {
                    if (!dispatched) Finish(message);
                }
            }
        }
        finally
        {
            // EOF/exit cannot dispose a context still used by a worker.
            CancelActive(_ => true);
            await DrainAsync();
        }
    }

    private async Task CompleteQueryAsync(Message message, ToolingHost.LspPreparedQuery query)
    {
        try
        {
            var ct = message.Cancellation?.Token ?? CancellationToken.None;
            var result = await host.ExecuteLspQueryAsync(query, ct);
            ct.ThrowIfCancellationRequested();
            await SendResultAsync(message, FormatResult(query, message.Params, result), ct);
        }
        catch (Exception ex) { await SendErrorAsync(message, ex); }
        finally { Finish(message); }
    }

    private Task SendResultAsync(Message message, object? result, CancellationToken ct) =>
        message.Id.HasValue
            ? WriteAsync(new { jsonrpc = "2.0", id = message.Id.Value, result }, ct)
            : Task.CompletedTask;

    private async Task SendErrorAsync(Message message, Exception ex)
    {
        int code = ex switch { OperationCanceledException => -32800, LspError e => e.Code, _ => -32603 };
        Console.Error.WriteLine($"LSP {message.Method}: {ex.Message}");
        if (message.Id.HasValue)
            await WriteAsync(new { jsonrpc = "2.0", id = message.Id.Value, error = new { code, message = ex.Message } });
    }

    private void Finish(Message message)
    {
        if (message.Id.HasValue) pending.TryRemove(message.Id.Value.GetRawText(), out _);
        message.Cancellation?.Dispose();
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p, CancellationToken ct)
    {
        if (method == "initialize")
        {
            if (initialized) throw new LspError(-32600, "Already initialized.");
            string? project = p.TryGetProperty("initializationOptions", out var options) &&
                options.ValueKind == JsonValueKind.Object &&
                options.TryGetProperty("projectPath", out var value) ? value.GetString() : null;
            await host.LspInitializeAsync(project, ct);
            initialized = true;
            return new
            {
                capabilities = new
                {
                    positionEncoding = "utf-16",
                    textDocumentSync = new { openClose = true, change = 1, save = new { includeText = false } },
                    definitionProvider = true, referencesProvider = true, renameProvider = true,
                    completionProvider = new { triggerCharacters = new[] { "." }, resolveProvider = false }
                },
                serverInfo = new { name = "Segusum Language Server", version = "0.1.8" }
            };
        }
        if (!initialized) throw new LspError(-32002, "Server not initialized.");
        if (method == "shutdown") { shutdown = true; return null; }
        if (shutdown) throw new LspError(-32600, "Server is shutting down.");

        switch (method)
        {
            case "initialized":
            case "$/setTrace":
                return null;
            case "textDocument/didOpen":
            {
                var doc = p.GetProperty("textDocument");
                host.LspOpen(FilePath(doc), doc.GetProperty("version").GetInt32(), doc.GetProperty("text").GetString()!);
                return null;
            }
            case "textDocument/didChange":
            {
                var doc = p.GetProperty("textDocument");
                var changes = p.GetProperty("contentChanges").EnumerateArray().ToArray();
                if (changes.Length == 0) return null;
                if (changes.Any(x => x.TryGetProperty("range", out _)))
                    throw new LspError(-32602, "Server requires full-text synchronization.");
                host.LspChange(FilePath(doc), doc.GetProperty("version").GetInt32(), changes[^1].GetProperty("text").GetString()!);
                return null;
            }
            case "textDocument/didClose":
                host.LspClose(FilePath(p.GetProperty("textDocument")));
                return null;
            case "textDocument/didSave":
                host.LspFileChanged(FilePath(p.GetProperty("textDocument")));
                return null;
            case "workspace/didChangeWatchedFiles":
                foreach (var change in p.GetProperty("changes").EnumerateArray())
                    if (IsAuthorFileChange(change)) host.LspFileChanged(FilePath(change));
                return null;
            default:
                throw new LspError(-32601, "Method not supported: " + method);
        }
    }

    private Task<ToolingHost.LspPreparedQuery?> PrepareQueryAsync(Message message, CancellationToken ct)
    {
        var p = message.Params;
        string path = FilePath(p.GetProperty("textDocument"));
        var position = p.GetProperty("position");
        int line = position.GetProperty("line").GetInt32() + 1;
        int column = position.GetProperty("character").GetInt32() + 1;
        var operation = message.Method["textDocument/".Length..];
        var newName = operation == "rename" ? p.GetProperty("newName").GetString() : null;
        return host.PrepareLspQueryAsync(operation, path, line, column, newName, DrainAsync, ct);
    }

    private static object? FormatResult(ToolingHost.LspPreparedQuery query, JsonElement p, object? result)
    {
        if (result == null) return null;
        var operation = query.Method;
        var dto = JsonSerializer.SerializeToElement(result, JsonOptions);
        switch (operation)
        {
            case "definition": return Location(dto);
            case "completion": return dto;
            case "references":
            {
                bool include = !p.TryGetProperty("context", out var referenceContext) ||
                    !referenceContext.TryGetProperty("includeDeclaration", out var includeValue) || includeValue.GetBoolean();
                return dto.EnumerateArray()
                    .Where(x => include || !(x.GetProperty("kind").GetString() ?? "").EndsWith("definition", StringComparison.Ordinal))
                    .Select(Location).Where(x => x != null).ToArray();
            }
            case "rename":
            {
                if (!dto.GetProperty("succeeded").GetBoolean())
                    throw new LspError(-32602, string.Join("\n", dto.GetProperty("diagnostics").EnumerateArray()
                        .Select(x => x.GetProperty("id").GetString() + ": " + x.GetProperty("message").GetString())));
                var documentChanges = dto.GetProperty("edits").EnumerateArray()
                    .GroupBy(x => x.GetProperty("path").GetString()!, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new
                    {
                        textDocument = new { uri = FileUri(group.Key), version = ToolingHost.LspDocumentVersion(query, group.Key) },
                        edits = group.Select(x => new
                        {
                            range = ToolingHost.LspEditRange(query, group.Key, x.GetProperty("start").GetInt32(), x.GetProperty("length").GetInt32()),
                            newText = x.GetProperty("newText").GetString()
                        }).ToArray()
                    }).ToArray();
                return new { documentChanges };
            }
            default: return null;
        }
    }

    private static bool IsAuthorFileChange(JsonElement change)
    {
        var path = FilePath(change);
        if (!DslDiskChanges.IsWatchedFile(path)) return false;
        return !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part =>
            new[] { "bin", "obj", "node_modules", ".git" }.Contains(part, StringComparer.OrdinalIgnoreCase));
    }

    private static object? Location(JsonElement value)
    {
        string? path = value.GetProperty("path").GetString();
        if (string.IsNullOrEmpty(path)) return null;
        int line = value.GetProperty("line").GetInt32() - 1;
        int column = value.GetProperty("column").GetInt32() - 1;
        int length = value.GetProperty("length").GetInt32();
        return new { uri = FileUri(path), range = Range(line, column, line, column + length) };
    }
    internal static object Range(int startLine, int startColumn, int endLine, int endColumn) =>
        new { start = new { line = startLine, character = startColumn }, end = new { line = endLine, character = endColumn } };
    private static string FilePath(JsonElement document)
    {
        var raw = document.GetProperty("uri").GetString();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.IsFile)
            throw new LspError(-32602, "Only file URIs are supported.");
        var local = uri.LocalPath;
        // VS Code can encode the Windows drive colon in a file URI.
        if (OperatingSystem.IsWindows() && local.Length >= 3 &&
            (local[0] == '/' || local[0] == '\\') && char.IsLetter(local[1]) && local[2] == ':')
            local = local[1..];
        return Path.GetFullPath(local);
    }
    private static string FileUri(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    private async Task<JsonElement?> ReadMessageAsync()
    {
        // LSP headers are ASCII, body length counts UTF-8 bytes, not characters.
        var header = new List<byte>();
        var next = new byte[1];
        while (true)
        {
            if (await input.ReadAsync(next.AsMemory()) == 0)
            {
                if (header.Count == 0) return null;
                throw new EndOfStreamException("Incomplete LSP header.");
            }
            header.Add(next[0]);
            if (header.Count > 8192) throw new InvalidDataException("LSP header too large.");
            int n = header.Count;
            if (n >= 4 && header[n-4] == 13 && header[n-3] == 10 && header[n-2] == 13 && header[n-1] == 10) break;
        }
        int length = -1;
        foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon >= 0 && line[..colon].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                if (!int.TryParse(line[(colon+1)..].Trim(), out length)) throw new InvalidDataException("Invalid Content-Length.");
        }
        if (length <= 0 || length > MaxMessageBytes) throw new InvalidDataException("Invalid LSP message size.");
        var payload = new byte[length];
        await input.ReadExactlyAsync(payload.AsMemory());
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private async Task WriteAsync(object value, CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        var header = Encoding.ASCII.GetBytes("Content-Length: " + bytes.Length + "\r\n\r\n");
        await responseGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            // Once framing begins, finish it even if the request is cancelled.
            await output.WriteAsync(header.AsMemory());
            await output.WriteAsync(bytes.AsMemory());
            await output.FlushAsync();
        }
        finally { responseGate.Release(); }
    }
}
