using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OssOrchestrator.Agent;

/// <summary>An error answer from the ACP agent, with its JSON-RPC code.</summary>
public sealed class AcpException(string message, int code = 0) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// A minimal Agent Client Protocol client over stdio (newline-delimited JSON-RPC), as fx and opencode speak it.
/// One connection runs one session and one prompt at a time: a message sent while a turn runs goes as steering
/// when the agent supports it, else it waits for the turn to end. Notifications arrive through the callback given
/// at construction.
/// </summary>
public sealed class AcpClient : IAsyncDisposable
{
    private enum SteeringProtocol { None, Fx, OpenCode }

    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly Action<JsonElement>? _onUpdate;
    private readonly Action<string>? _onError;
    private readonly Action? _onTurnEnd;
    private readonly Process? _process;
    private readonly object _writeLock = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly List<string> _queue = [];
    private long _nextId;
    private Task? _active;
    private Task? _pump;
    private bool _closed;
    private SteeringProtocol _steeringProtocol;

    public string? SessionId { get; private set; }
    public bool SupportsSteering => _steeringProtocol != SteeringProtocol.None;

    public AcpClient(StreamReader reader, StreamWriter writer, Action<JsonElement>? onUpdate = null,
        Action<string>? onError = null, Action? onTurnEnd = null, Process? process = null)
    {
        _reader = reader;
        _writer = writer;
        _onUpdate = onUpdate;
        _onError = onError;
        _onTurnEnd = onTurnEnd;
        _process = process;
        _ = Task.Run(ReadLoopAsync);
    }

    /// <summary>Starts an ACP agent process (fx acp or opencode acp) with its working directory in the session's worktree.</summary>
    public static AcpClient Start(string command, IReadOnlyList<string> args, string cwd, Action<JsonElement>? onUpdate,
        Action<string>? onError, Action? onTurnEnd, string errorPrefix = "fx") =>
        StartProcess(command, args, cwd, errorPrefix, onUpdate, onError, onTurnEnd);

    /// <summary>Starts an ACP agent on a remote POSIX host over ssh, in the session's worktree there. With a forward
    /// spec (127.0.0.1:remote:127.0.0.1:local) the same connection carries the orc MCP server back to the
    /// remote loopback, so the remote agent reaches it at 127.0.0.1:remote. Killing the local ssh ends the
    /// remote agent's stdin, and with it the session.</summary>
    public static AcpClient StartSsh(string sshCommand, string host, IReadOnlyList<string> args, string worktree, string? forwardSpec,
        Action<JsonElement>? onUpdate, Action<string>? onError, Action? onTurnEnd) =>
        StartSsh(sshCommand, host, "fx", args, worktree, forwardSpec, onUpdate, onError, onTurnEnd);

    public static AcpClient StartSsh(string sshCommand, string host, string executable, IReadOnlyList<string> args, string worktree, string? forwardSpec,
        Action<JsonElement>? onUpdate, Action<string>? onError, Action? onTurnEnd) =>
        StartProcess(sshCommand, SshArgs(host, executable, args, worktree, forwardSpec),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ssh", onUpdate, onError, onTurnEnd);

    /// <summary>The ssh arguments that run an ACP agent in a worktree on a POSIX host. BatchMode fails fast instead
    /// of hanging on a password prompt; ExitOnForwardFailure makes a busy forwarded port fail the launch
    /// rather than strand the worker without its tools. Pure.</summary>
    public static IReadOnlyList<string> SshArgs(string host, IReadOnlyList<string> fxArgs, string worktree, string? forwardSpec) =>
        SshArgs(host, "fx", fxArgs, worktree, forwardSpec);

    public static IReadOnlyList<string> SshArgs(string host, string executable, IReadOnlyList<string> commandArgs, string worktree, string? forwardSpec)
    {
        var sshArgs = new List<string> { "-T", "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes", "-o", "ConnectTimeout=15" };
        if (!string.IsNullOrWhiteSpace(forwardSpec)) sshArgs.AddRange(["-R", forwardSpec]);
        sshArgs.Add(host);
        sshArgs.Add(RemoteCommand(executable, commandArgs, worktree));
        return sshArgs;
    }

    /// <summary>The command the remote shell runs: the installers put fx in ~/.local/bin and opencode in
    /// ~/.opencode/bin, which a plain ssh shell does not have on its PATH, so they are added first. Every value
    /// is quoted for the remote shell. Pure.</summary>
    public static string RemoteCommand(IReadOnlyList<string> fxArgs, string worktree) =>
        RemoteCommand("fx", fxArgs, worktree);

    public static string RemoteCommand(string executable, IReadOnlyList<string> commandArgs, string worktree)
    {
        var path = executable == "opencode" ? "$HOME/.opencode/bin:$HOME/.local/bin:$PATH" : "$HOME/.local/bin:$PATH";
        return $"export PATH=\"{path}\"; cd {HostTarget.Quote(worktree)}; exec {executable} {string.Join(" ", commandArgs.Select(HostTarget.Quote))}";
    }

    private static AcpClient StartProcess(string command, IReadOnlyList<string> args, string workingDirectory, string errorPrefix,
        Action<JsonElement>? onUpdate, Action<string>? onError, Action? onTurnEnd)
    {
        var psi = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"{command} did not start");
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync()) is not null)
                    if (line.Trim().Length > 0) onError?.Invoke($"{errorPrefix}: {line.Trim()}");
            }
            catch (Exception) { /* the process ended */ }
        });
        return new AcpClient(process.StandardOutput, process.StandardInput, onUpdate, onError, onTurnEnd, process);
    }

    /// <summary>The launch arguments for an fx ACP process from a profile. Pure.</summary>
    public static IReadOnlyList<string> ArgsFor(string? model, string? provider, string? effort, string? permissionMode)
    {
        var args = new List<string> { "acp" };
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model.Trim()]);
        if (!string.IsNullOrWhiteSpace(provider)) args.AddRange(["--provider", provider.Trim()]);
        if (!string.IsNullOrWhiteSpace(effort)) args.AddRange(["--effort", effort.Trim()]);
        var mode = permissionMode?.Trim();
        args.AddRange(["--permission-mode", mode is "ask" or "auto" or "full-access" ? mode : "full-access"]);
        return args;
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
            },
        }, TimeSpan.FromSeconds(60), ct);
        if (result.TryGetProperty("agentCapabilities", out var caps)
            && caps.TryGetProperty("_meta", out var meta)
            && meta.TryGetProperty("fx", out var fx)
            && fx.TryGetProperty("steering", out var steering)
            && steering.ValueKind == JsonValueKind.True)
            _steeringProtocol = SteeringProtocol.Fx;
        else if (result.TryGetProperty("_meta", out var resultMeta)
            && resultMeta.TryGetProperty("steering", out var openCodeSteering)
            && openCodeSteering.TryGetProperty("supported", out var supported)
            && supported.ValueKind == JsonValueKind.True)
            _steeringProtocol = SteeringProtocol.OpenCode;
    }

    /// <summary>Creates the session in <paramref name="cwd"/>. With an MCP url the orc tools are offered to the agent; a rejected url falls back to none.</summary>
    public async Task<string> NewSessionAsync(string cwd, string? mcpUrl, CancellationToken ct)
    {
        var servers = new JsonArray();
        if (!string.IsNullOrWhiteSpace(mcpUrl))
            // fx requires the headers list to be present, even empty.
            servers.Add(new JsonObject { ["type"] = "http", ["name"] = "orc", ["url"] = mcpUrl, ["headers"] = new JsonArray() });
        try
        {
            return await CreateAsync(new JsonObject { ["cwd"] = cwd, ["mcpServers"] = servers }, ct);
        }
        catch (AcpException) when (servers.Count > 0)
        {
            return await CreateAsync(new JsonObject { ["cwd"] = cwd }, ct);
        }
    }

    private async Task<string> CreateAsync(JsonObject parameters, CancellationToken ct)
    {
        var result = await RequestAsync("session/new", parameters, TimeSpan.FromSeconds(120), ct);
        SessionId = result.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("session/new returned no session id");
        return SessionId;
    }

    /// <summary>Reconnects to a saved session, for example after the orchestrator restarted. With an MCP url the
    /// orc tools are offered again (the saved session's server may point at a dead forward); a rejected url
    /// falls back to the saved session as it was.</summary>
    public async Task<string> ResumeSessionAsync(string sessionId, string cwd, CancellationToken ct, string? mcpUrl = null)
    {
        var parameters = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd };
        var hasServers = !string.IsNullOrWhiteSpace(mcpUrl);
        if (hasServers)
            parameters["mcpServers"] = new JsonArray { new JsonObject { ["type"] = "http", ["name"] = "orc", ["url"] = mcpUrl, ["headers"] = new JsonArray() } };
        try
        {
            await RequestAsync("session/resume", parameters, TimeSpan.FromSeconds(120), ct);
        }
        catch (AcpException) when (hasServers)
        {
            await RequestAsync("session/resume", new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd }, TimeSpan.FromSeconds(120), ct);
        }
        SessionId = sessionId;
        return sessionId;
    }

    /// <summary>Changes one session config option (model, provider, effort, …) on the live session.</summary>
    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken ct)
    {
        if (SessionId is null) throw new InvalidOperationException("no session yet");
        await RequestAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["configId"] = configId,
            ["value"] = value,
        }, TimeSpan.FromSeconds(30), ct);
    }

    /// <summary>Changes the session's mode (ask, auto, full-access) on the live session.</summary>
    public async Task SetModeAsync(string modeId, CancellationToken ct)
    {
        if (SessionId is null) throw new InvalidOperationException("no session yet");
        await RequestAsync("session/set_mode", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["modeId"] = modeId,
        }, TimeSpan.FromSeconds(30), ct);
    }

    /// <summary>Queues a text prompt. It runs at once when idle, as steering while a turn runs when supported, else after the turn.</summary>
    public void Send(string text)
    {
        lock (_queue) _queue.Add(text);
        EnsurePump();
    }

    /// <summary>Steering messages sent and not answered yet.</summary>
    private int _steering;

    /// <summary>True while a prompt turn is running.</summary>
    public bool Busy => _active is { IsCompleted: false };

    /// <summary>True when no turn is running and no prompt is waiting to be sent.</summary>
    public bool Idle
    {
        get { lock (_queue) return _queue.Count == 0 && _steering == 0 && _pump is null && !Busy; }
    }

    /// <summary>Asks the agent to cancel the running prompt, if any.</summary>
    public void Cancel()
    {
        if (SessionId is not null && !_closed)
        {
            try { Notify("session/cancel", new JsonObject { ["sessionId"] = SessionId }); }
            catch (Exception) { /* the connection is going away anyway */ }
        }
    }

    public async Task CloseAsync()
    {
        _closed = true;
        if (SessionId is not null)
        {
            try { await RequestAsync("session/close", new JsonObject { ["sessionId"] = SessionId }, TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (Exception) { /* closing is best effort: the process is stopped below anyway */ }
        }
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_pending) _closed = true;
        try { _writer.Dispose(); } catch (Exception) { }
        if (_process is not null)
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception) { /* already gone */ }
            _process.Dispose();
        }
        await Task.CompletedTask;
    }

    private JsonObject PromptParameters(string text) => new()
    {
        ["sessionId"] = SessionId,
        ["prompt"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
    };

    private Task<JsonElement> PromptAsync(string text, bool steer, CancellationToken ct)
    {
        var parameters = PromptParameters(text);
        if (steer) parameters["_meta"] = new JsonObject { ["fx"] = new JsonObject { ["steer"] = true } };
        return RequestAsync("session/prompt", parameters, null, ct);
    }

    /// <summary>Tries to steer the running turn. False when the turn already ended, so the text must be sent as a normal prompt.</summary>
    private async Task<bool> TrySteerAsync(string text)
    {
        if (_steeringProtocol == SteeringProtocol.Fx)
        {
            try
            {
                await PromptAsync(text, steer: true, CancellationToken.None);
                return true;
            }
            catch (AcpException e) when (e.Code == -32600) { return false; }
        }
        if (_steeringProtocol == SteeringProtocol.OpenCode)
        {
            var result = await RequestAsync("_session/steering", PromptParameters(text), TimeSpan.FromSeconds(30), CancellationToken.None);
            var outcome = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString()
                : null;
            return outcome == "injected";
        }
        return false;
    }

    private void EnsurePump()
    {
        lock (_queue)
        {
            if (_pump is null || _pump.IsCompleted) _pump = Task.Run(PumpAsync);
        }
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            string? text;
            lock (_queue)
            {
                if (_queue.Count == 0) { _pump = null; return; }
                text = _queue[0];
                _queue.RemoveAt(0);
            }
            if (_closed || SessionId is null) return;
            if (_active is { IsCompleted: false })
            {
                if (SupportsSteering)
                {
                    lock (_queue) _steering++;
                    _ = SteerOrRequeueAsync(text);
                    continue;
                }
                try { await _active; } catch (Exception) { /* logged by its tracking below */ }
            }
            _active = PromptAsync(text, steer: false, CancellationToken.None);
            var active = _active;
            _ = active.ContinueWith(t =>
            {
                if (t.IsFaulted) LogFault(text, t.Exception);
                _onTurnEnd?.Invoke();
            }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Steers the running turn with <paramref name="text"/>; when the turn ended before the agent took it, waits for
    /// its prompt request to settle and sends the text as its own prompt. Counts the message as steering until it is
    /// either taken or back in the queue, so Idle has no gap.
    /// </summary>
    private async Task SteerOrRequeueAsync(string text)
    {
        var requeue = false;
        try
        {
            try { requeue = !await TrySteerAsync(text); }
            catch (Exception e) { LogFault(text, e); requeue = true; }
            if (requeue)
            {
                try { if (_active is { IsCompleted: false }) await _active; } catch (Exception) { /* logged by its tracking */ }
                lock (_queue) _queue.Insert(0, text);
            }
        }
        finally
        {
            lock (_queue) _steering--;
            if (requeue) EnsurePump();
            _onTurnEnd?.Invoke();
        }
    }

    private void LogFault(string text, Exception? error)
    {
        var message = error?.InnerException?.Message ?? error?.Message ?? "unknown error";
        var shown = text.Length > 80 ? text[..80] + "…" : text;
        _onError?.Invoke($"prompt failed ({shown}): {message}");
    }

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, TimeSpan? timeout, CancellationToken ct)
    {
        if (_closed) throw new InvalidOperationException("the ACP connection is closed");
        var id = Interlocked.Increment(ref _nextId);
        var waiting = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = waiting;
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        if (timeout is null) return await waiting.Task.WaitAsync(ct);
        var finished = await Task.WhenAny(waiting.Task, Task.Delay(timeout.Value, ct));
        if (finished != waiting.Task)
        {
            lock (_pending) _pending.Remove(id);
            throw new TimeoutException($"{method} timed out after {timeout.Value.TotalSeconds:0}s");
        }
        return await waiting.Task;
    }

    private void Notify(string method, JsonObject parameters) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    private void Write(JsonObject message)
    {
        lock (_writeLock)
        {
            _writer.WriteLine(message.ToJsonString());
            _writer.Flush();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            string? line;
            while ((line = await _reader.ReadLineAsync()) is not null)
            {
                if (line.Trim().Length == 0) continue;
                JsonElement root;
                try { root = JsonDocument.Parse(line).RootElement.Clone(); }
                catch (JsonException) { _onError?.Invoke($"unreadable ACP line: {line[..Math.Min(line.Length, 120)]}"); continue; }
                var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
                var id = root.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt64() : (long?)null;
                var parameters = root.TryGetProperty("params", out var p) ? p : default;
                if (method is null && id is { } answered)
                {
                    TaskCompletionSource<JsonElement>? waiting;
                    lock (_pending) { _pending.TryGetValue(answered, out waiting); _pending.Remove(answered); }
                    if (root.TryGetProperty("error", out var error))
                        waiting?.TrySetException(new AcpException(
                            error.TryGetProperty("message", out var text) ? text.GetString() ?? "agent error" : "agent error",
                            error.TryGetProperty("code", out var code) ? code.GetInt32() : 0));
                    else
                        waiting?.TrySetResult(root.TryGetProperty("result", out var result) ? result : default);
                }
                else if (method == "session/update" && id is null)
                {
                    try { _onUpdate?.Invoke(parameters); }
                    catch (Exception e) { _onError?.Invoke($"update callback failed: {e.Message}"); }
                }
                else if (method is not null && id is { } requestId)
                {
                    HandleRequest(method, requestId, parameters);
                }
            }
        }
        catch (Exception e)
        {
            if (!_closed) _onError?.Invoke($"ACP connection ended: {e.Message}");
        }
        finally
        {
            List<TaskCompletionSource<JsonElement>> stranded;
            lock (_pending) { stranded = _pending.Values.ToList(); _pending.Clear(); }
            foreach (var waiting in stranded) waiting.TrySetException(new IOException("the ACP connection ended"));
        }
    }

    /// <summary>Answers requests the agent sends to the client. Permission asks get the first allow option; the rest is not supported.</summary>
    private void HandleRequest(string method, long id, JsonElement parameters)
    {
        if (method == "session/request_permission")
        {
            string? allow = null;
            if (parameters.TryGetProperty("options", out var options))
                foreach (var option in options.EnumerateArray())
                {
                    var kind = option.TryGetProperty("kind", out var k) ? k.GetString() : null;
                    var optionId = option.TryGetProperty("optionId", out var o) ? o.GetString() : null;
                    if (allow is null && optionId is not null && kind?.StartsWith("allow", StringComparison.Ordinal) == true) allow = optionId;
                }
            JsonObject outcome = allow is null
                ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = allow };
            Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["outcome"] = outcome } });
            return;
        }
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"unsupported client method {method}" },
        });
    }
}
