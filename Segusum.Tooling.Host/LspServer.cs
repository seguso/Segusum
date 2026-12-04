using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

/// <summary>LSP 3.17 stdio transport for the existing C# semantic service.
/// Only advertised capabilities are implemented. The reader remains available
/// for cancellation while the single semantic worker preserves message order.</summary>
internal sealed class LspServer(ToolingHost host, Stream input, Stream output)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const int MaxMessageBytes = 64 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pending = new();
    private readonly Channel<Message> queue = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private bool initialized;
    private bool shutdown;
    private sealed record Message(JsonElement? Id, string Method, JsonElement Params, CancellationTokenSource? Cancellation);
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
                    if (!pending.TryAdd(id.Value.GetRawText(), cts))
                    {
                        cts.Dispose();
                        continue;
                    }
                }
                await queue.Writer.WriteAsync(new Message(id, method, parameters, cts));
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            await worker;
        }
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var message in queue.Reader.ReadAllAsync())
        {
            try
            {
                var ct = message.Cancellation?.Token ?? CancellationToken.None;
                ct.ThrowIfCancellationRequested();
                var result = await DispatchAsync(message.Method, message.Params, ct);
                ct.ThrowIfCancellationRequested();
                if (message.Id.HasValue)
                    await WriteAsync(new { jsonrpc = "2.0", id = message.Id.Value, result });
            }
            catch (Exception ex)
            {
                int code = ex switch { OperationCanceledException => -32800, LspError e => e.Code, _ => -32603 };
                Console.Error.WriteLine($"LSP {message.Method}: {ex}");
                if (message.Id.HasValue)
                    await WriteAsync(new { jsonrpc = "2.0", id = message.Id.Value, error = new { code, message = ex.Message } });
            }
            finally
            {
                if (message.Id.HasValue) pending.TryRemove(message.Id.Value.GetRawText(), out _);
                message.Cancellation?.Dispose();
            }
        }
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
                serverInfo = new { name = "Segusum Language Server", version = "0.1.5" }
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
                if (host.OwnsDslDocument(FilePath(p.GetProperty("textDocument")))) host.LspInvalidateDisk();
                return null;
            case "workspace/didChangeWatchedFiles":
                if (p.GetProperty("changes").EnumerateArray().Any(IsAuthorFileChange))
                    host.LspInvalidateDisk();
                return null;
            case "textDocument/definition":
            case "textDocument/references":
            case "textDocument/completion":
            case "textDocument/rename":
                break;
            default:
                throw new LspError(-32601, "Method not supported: " + method);
        }

        string path = FilePath(p.GetProperty("textDocument"));
        var position = p.GetProperty("position");
        int line = position.GetProperty("line").GetInt32() + 1;
        int column = position.GetProperty("character").GetInt32() + 1;
        var operation = method["textDocument/".Length..];
        var newName = operation == "rename" ? p.GetProperty("newName").GetString() : null;
        var result = await host.LspQueryAsync(operation, path, line, column, newName, ct);
        if (result == null) return null;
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
                        textDocument = new { uri = FileUri(group.Key), version = host.LspDocumentVersion(group.Key) },
                        edits = group.Select(x => new
                        {
                            range = host.LspEditRange(group.Key, x.GetProperty("start").GetInt32(), x.GetProperty("length").GetInt32()),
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
        if (!new[] { ".seg", ".cs", ".csproj" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return false;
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

    private async Task WriteAsync(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        var header = Encoding.ASCII.GetBytes("Content-Length: " + bytes.Length + "\r\n\r\n");
        await output.WriteAsync(header.AsMemory());
        await output.WriteAsync(bytes.AsMemory());
        await output.FlushAsync();
    }
}
