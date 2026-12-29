using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class AcpClientTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void Launch_args_carry_the_profile_choices()
    {
        Assert.Equal(["acp", "--model", "m", "--provider", "gateway", "--effort", "high", "--permission-mode", "auto"],
            AcpClient.ArgsFor("m", "gateway", "high", "auto"));
        Assert.Equal(["acp", "--permission-mode", "full-access"], AcpClient.ArgsFor(null, "", null, "bogus"));
    }

    [Fact]
    public void Ssh_launch_carries_the_forward_and_quotes_the_remote_command()
    {
        var args = AcpClient.SshArgs("winbox-wsl", ["acp", "--model", "m x", "--permission-mode", "full-access"],
            "/home/dario/work trees/a-12", "127.0.0.1:15400:127.0.0.1:5391");
        Assert.Equal("winbox-wsl", args[^2]);
        Assert.Contains("-R", args);
        Assert.Contains("BatchMode=yes", string.Join(" ", args));
        Assert.Contains("ExitOnForwardFailure=yes", string.Join(" ", args));
        var remote = args[^1];
        Assert.Contains("export PATH=\"$HOME/.local/bin:$PATH\"", remote);
        Assert.Contains("cd '/home/dario/work trees/a-12'", remote);
        Assert.Contains("exec fx 'acp' '--model' 'm x' '--permission-mode' 'full-access'", remote);
        // Without a forward (the MCP server did not start here) nothing is forwarded.
        Assert.DoesNotContain("-R", AcpClient.SshArgs("winbox-wsl", ["acp"], "/wt", null));

        // opencode lives in ~/.opencode/bin on the remote host and takes no launch flags.
        var remoteOpenCode = AcpClient.SshArgs("winbox-wsl", "opencode", ["acp"], "/wt", null)[^1];
        Assert.Contains("export PATH=\"$HOME/.opencode/bin:$HOME/.local/bin:$PATH\"", remoteOpenCode);
        Assert.Contains("exec opencode 'acp'", remoteOpenCode);
    }

    [Fact]
    public void Updates_read_as_transcript_lines()
    {
        Assert.Equal("Hello", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello"}}""")));
        Assert.Equal("\n> hi\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"hi"}}""")));
        Assert.Equal("· execute - Run tests\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call","title":"Run tests","kind":"execute","status":"pending"}""")));
        Assert.Equal("· execute - shell (failed)\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call_update","name":"shell","kind":"execute","status":"failed"}""")));
        // As fx sends it: kind is the type, name is the tool, the command rides in rawInput. No call id, no transient title.
        Assert.Equal("· execute - shell: echo hi\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call","toolCallId":"call_x","name":"shell","title":"Running","kind":"execute","status":"pending","rawInput":{"action":"run","command":"echo hi"}}""")));
        Assert.Equal("· execute - shell: ls -la\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call","toolCallId":"call_y","name":"shell","kind":"execute","rawInput":{"arguments_json":"{\"command\":\"ls -la\"}"}}""")));
        Assert.Null(ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"pondering"}}""")));
        Assert.Null(ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"usage_update","size":42}""")));
        // As opencode sends tool calls: an initial update without the command, then an in_progress update with it.
        Assert.Equal("· execute - shell\n", ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call","toolCallId":"call_1","name":"shell","title":"shell","kind":"execute","status":"pending","rawInput":{"cwd":"/tmp/wt"}}""")));
        Assert.Null(ManagedAgents.DescribeUpdate(Json("""{"sessionUpdate":"tool_call_update","toolCallId":"call_1","status":"in_progress","kind":"execute","title":"printf hello","rawInput":{"command":"printf hello","cwd":"/tmp/wt"}}""")));
    }

    private sealed class FakeFx : IAsyncDisposable
    {
        public readonly Pipe ClientToServer = new();
        public readonly Pipe ServerToClient = new();
        public readonly List<JsonElement> Updates = [];
        public JsonElement? NewSessionParams;
        public JsonElement? PermissionResponse;
        public JsonElement? ConfigOptionParams;
        public JsonElement? ModeParams;
        public bool SawSteer;
        public readonly TaskCompletionSource SawFirstPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SawSteerPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SawSecondPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _server;

        public AcpClient Client { get; }

        public FakeFx()
        {
            Client = new AcpClient(
                new StreamReader(ServerToClient.Reader.AsStream()),
                new StreamWriter(ClientToServer.Writer.AsStream()),
                update =>
                {
                    if (update.TryGetProperty("update", out var u))
                        lock (Updates) Updates.Add(u.Clone());
                });
            _server = Task.Run(ServerAsync);
        }

        public async Task UntilAsync(Func<bool> seen)
        {
            for (var i = 0; i < 200 && !seen(); i++) await Task.Delay(25);
            Assert.True(seen(), "the fake fx server did not get there in time");
        }

        private async Task ServerAsync()
        {
            var reader = new StreamReader(ClientToServer.Reader.AsStream());
            var writer = new StreamWriter(ServerToClient.Writer.AsStream()) { AutoFlush = true };
            var prompts = 0;
            long? firstPromptId = null;
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                var message = Json(line);
                var id = message.TryGetProperty("id", out var i) ? i.GetInt64() : (long?)null;
                var method = message.TryGetProperty("method", out var m) ? m.GetString() : null;
                if (method is null)
                {
                    // A client answer (to our permission request).
                    if (message.TryGetProperty("result", out var result)) PermissionResponse = result.Clone();
                    continue;
                }
                var parameters = message.GetProperty("params");
                switch (method)
                {
                    case "initialize":
                        await Reply(writer, id, """{"protocolVersion":1,"agentCapabilities":{"_meta":{"fx":{"steering":true}}}}""");
                        break;
                    case "session/set_config_option":
                        ConfigOptionParams = parameters.Clone();
                        await Reply(writer, id, """{}""");
                        break;
                    case "session/set_mode":
                        ModeParams = parameters.Clone();
                        await Reply(writer, id, """{}""");
                        break;
                    case "session/new":
                        NewSessionParams = parameters.Clone();
                        await Reply(writer, id, """{"sessionId":"sess-1"}""");
                        await Notify(writer, """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello "}}""");
                        break;
                    case "session/prompt":
                        prompts++;
                        var steer = parameters.TryGetProperty("_meta", out var meta)
                            && meta.TryGetProperty("fx", out var fx)
                            && fx.TryGetProperty("steer", out var s) && s.GetBoolean();
                        if (steer)
                        {
                            SawSteer = true;
                            SawSteerPrompt.TrySetResult();
                            await EndTurn(writer, firstPromptId, id);
                        }
                        else if (prompts == 1)
                        {
                            // The turn runs on; the loop keeps reading so the steering prompt can arrive.
                            firstPromptId = id;
                            SawFirstPrompt.TrySetResult();
                        }
                        else
                        {
                            SawSecondPrompt.TrySetResult();
                            // Ask for permission mid-turn; the client must pick the allow option.
                            await writer.WriteLineAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = 99,
                                ["method"] = "session/request_permission",
                                ["params"] = JsonNode.Parse("""{"sessionId":"sess-1","options":[{"optionId":"no","kind":"reject_once"},{"optionId":"yes","kind":"allow_once"}]}"""),
                            }.ToJsonString());
                            // The client's answer arrives on this same stream: read it here, since the
                            // dispatch loop is busy in this handler.
                            string? answer;
                            while ((answer = await reader.ReadLineAsync()) is not null)
                            {
                                var parsed = Json(answer);
                                if (!parsed.TryGetProperty("method", out _) && parsed.TryGetProperty("result", out var r))
                                {
                                    PermissionResponse = r.Clone();
                                    break;
                                }
                            }
                            await Reply(writer, id, """{"stopReason":"end_turn"}""");
                        }
                        break;
                }
            }
        }

        private async Task EndTurn(StreamWriter writer, long? promptId, long? steerId)
        {
            await Notify(writer, """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"world"}}""");
            if (steerId is { } sid) await Reply(writer, sid, """{"stopReason":"end_turn","_meta":{"fx":{"steering":"absorbed"}}}""");
            await Reply(writer, promptId, """{"stopReason":"end_turn"}""");
        }

        private static Task Reply(StreamWriter writer, long? id, string result) =>
            writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = JsonNode.Parse(result),
            }.ToJsonString());

        private static Task Notify(StreamWriter writer, string update) =>
            writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = "sess-1", ["update"] = JsonNode.Parse(update) },
            }.ToJsonString());

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await ClientToServer.Writer.CompleteAsync();
            await ServerToClient.Writer.CompleteAsync();
            try { await _server.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { /* the pipes are closed */ }
        }
    }

    [Fact]
    public async Task Initialize_new_session_prompt_and_steering()
    {
        await using var fx = new FakeFx();
        await fx.Client.InitializeAsync(CancellationToken.None);
        Assert.True(fx.Client.SupportsSteering);

        var sessionId = await fx.Client.NewSessionAsync("/tmp/wt", "http://127.0.0.1:5391/mcp", CancellationToken.None);
        Assert.Equal("sess-1", sessionId);
        var sent = fx.NewSessionParams!.Value;
        Assert.Equal("/tmp/wt", sent.GetProperty("cwd").GetString());
        Assert.Equal("http://127.0.0.1:5391/mcp", sent.GetProperty("mcpServers")[0].GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Array, sent.GetProperty("mcpServers")[0].GetProperty("headers").ValueKind);
        await fx.UntilAsync(() => fx.Updates.Count >= 1);

        fx.Client.Send("first");
        await fx.SawFirstPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await fx.UntilAsync(() => fx.Client.Busy);

        // While the first turn runs, the next message steers it.
        fx.Client.Send("second");
        await fx.SawSteerPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(fx.SawSteer);
        await fx.UntilAsync(() => fx.Updates.Any(u => ManagedAgents.DescribeUpdate(u) == "world"));

        // A later prompt is a normal turn, and a permission request is answered with the allow option.
        fx.Client.Send("third");
        await fx.SawSecondPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await fx.UntilAsync(() => fx.PermissionResponse is not null);
        var outcome = fx.PermissionResponse!.Value.GetProperty("outcome");
        Assert.Equal("yes", outcome.GetProperty("optionId").GetString());

        // A profile edit applies to the live session between turns.
        await fx.Client.SetConfigOptionAsync("model", "openai/gpt-x", CancellationToken.None);
        Assert.Equal("model", fx.ConfigOptionParams!.Value.GetProperty("configId").GetString());
        Assert.Equal("openai/gpt-x", fx.ConfigOptionParams!.Value.GetProperty("value").GetString());
        await fx.Client.SetModeAsync("auto", CancellationToken.None);
        Assert.Equal("auto", fx.ModeParams!.Value.GetProperty("modeId").GetString());
    }

    [Fact]
    public async Task OpenCode_configures_the_session_and_steers_with_its_own_request()
    {
        await using var oc = new FakeOpenCode(steerInjected: true);
        await oc.Client.InitializeAsync(CancellationToken.None);
        Assert.True(oc.Client.SupportsSteering);

        var sessionId = await oc.Client.NewSessionAsync("/tmp/wt", "http://127.0.0.1:5391/mcp", CancellationToken.None);
        Assert.Equal("ses_1", sessionId);
        Assert.Equal("http://127.0.0.1:5391/mcp", oc.NewSessionParams!.Value.GetProperty("mcpServers")[0].GetProperty("url").GetString());

        await oc.Client.SetConfigOptionAsync("model", AgentBackend.OpenCodeModel(new AgentProfileDoc { Agent = "opencode" }), CancellationToken.None);
        Assert.Equal("model", oc.ConfigOptions.Last().GetProperty("configId").GetString());
        Assert.Equal("opencode/deepseek-v4.1-flash-free", oc.ConfigOptions.Last().GetProperty("value").GetString());
        await oc.Client.SetConfigOptionAsync("effort", "high", CancellationToken.None);
        Assert.Equal("effort", oc.ConfigOptions.Last().GetProperty("configId").GetString());

        oc.Client.Send("first");
        await oc.SawFirstPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await oc.UntilAsync(() => oc.Client.Busy);

        // While the turn runs, a message goes to opencode's steering request, not a second session/prompt.
        oc.Client.Send("second");
        await oc.SawSteer.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("ses_1", oc.SteerParams!.Value.GetProperty("sessionId").GetString());
        Assert.Equal("second", oc.SteerParams!.Value.GetProperty("prompt")[0].GetProperty("text").GetString());
        await oc.UntilAsync(() => oc.Client.Idle);
        Assert.Equal(["first"], oc.Prompts());

        oc.Client.Send("third");
        await oc.SawSecondPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await oc.UntilAsync(() => oc.Client.Idle);
        Assert.Equal(["first", "third"], oc.Prompts());
    }

    [Fact]
    public async Task An_opencode_steer_that_finds_no_running_turn_becomes_its_own_prompt()
    {
        await using var oc = new FakeOpenCode(steerInjected: false);
        await oc.Client.InitializeAsync(CancellationToken.None);
        await oc.Client.NewSessionAsync("/tmp/wt", null, CancellationToken.None);
        Assert.True(oc.Client.SupportsSteering);

        oc.Client.Send("first");
        await oc.SawFirstPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await oc.UntilAsync(() => oc.Client.Busy);

        oc.Client.Send("second");
        await oc.SawSteer.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await oc.SawSecondPrompt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await oc.UntilAsync(() => oc.Client.Idle);
        Assert.Equal(["first", "second"], oc.Prompts());
    }

    private sealed class FakeOpenCode : IAsyncDisposable
    {
        private readonly bool _steerInjected;
        private readonly Pipe _clientToServer = new();
        private readonly Pipe _serverToClient = new();
        private readonly List<string> _prompts = [];
        private readonly Task _server;
        public readonly List<JsonElement> ConfigOptions = [];
        public JsonElement? NewSessionParams;
        public JsonElement? SteerParams;
        public readonly TaskCompletionSource SawFirstPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SawSteer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SawSecondPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AcpClient Client { get; }

        public FakeOpenCode(bool steerInjected)
        {
            _steerInjected = steerInjected;
            Client = new AcpClient(
                new StreamReader(_serverToClient.Reader.AsStream()),
                new StreamWriter(_clientToServer.Writer.AsStream()));
            _server = Task.Run(ServerAsync);
        }

        public string[] Prompts()
        {
            lock (_prompts) return [.. _prompts];
        }

        public async Task UntilAsync(Func<bool> seen)
        {
            for (var i = 0; i < 200 && !seen(); i++) await Task.Delay(25);
            Assert.True(seen(), "the fake opencode server did not get there in time");
        }

        private async Task ServerAsync()
        {
            var reader = new StreamReader(_clientToServer.Reader.AsStream());
            var writer = new StreamWriter(_serverToClient.Writer.AsStream()) { AutoFlush = true };
            var prompts = 0;
            long? firstPromptId = null;
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                var message = Json(line);
                var id = message.TryGetProperty("id", out var i) ? i.GetInt64() : (long?)null;
                var method = message.TryGetProperty("method", out var m) ? m.GetString() : null;
                if (method is null) continue;
                var parameters = message.GetProperty("params");
                switch (method)
                {
                    case "initialize":
                        await Reply(writer, id, """{"protocolVersion":1,"agentCapabilities":{"mcpCapabilities":{"http":true}},"_meta":{"steering":{"supported":true}}}""");
                        break;
                    case "session/new":
                        NewSessionParams = parameters.Clone();
                        await Reply(writer, id, """{"sessionId":"ses_1","configOptions":[{"id":"model","currentValue":"opencode/deepseek-v4.1-flash-free"}]}""");
                        break;
                    case "session/set_config_option":
                        lock (ConfigOptions) ConfigOptions.Add(parameters.Clone());
                        await Reply(writer, id, """{}""");
                        break;
                    case "session/prompt":
                    {
                        prompts++;
                        var text = parameters.GetProperty("prompt")[0].GetProperty("text").GetString() ?? "";
                        lock (_prompts) _prompts.Add(text);
                        if (prompts == 1)
                        {
                            firstPromptId = id;
                            SawFirstPrompt.TrySetResult();
                        }
                        else
                        {
                            SawSecondPrompt.TrySetResult();
                            await Notify(writer, """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ok"}}""");
                            await Reply(writer, id, """{"stopReason":"end_turn"}""");
                        }
                        break;
                    }
                    case "_session/steering":
                        SteerParams = parameters.Clone();
                        SawSteer.TrySetResult();
                        if (_steerInjected)
                        {
                            await Reply(writer, id, """{"outcome":"injected"}""");
                        }
                        else
                        {
                            await Reply(writer, id, """{"outcome":"promptRequired","reason":"noRunningTurn"}""");
                        }
                        await Reply(writer, firstPromptId, """{"stopReason":"end_turn"}""");
                        break;
                }
            }
        }

        private static Task Reply(StreamWriter writer, long? id, string result) =>
            writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = JsonNode.Parse(result),
            }.ToJsonString());

        private static Task Notify(StreamWriter writer, string update) =>
            writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = "ses_1", ["update"] = JsonNode.Parse(update) },
            }.ToJsonString());

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _clientToServer.Writer.CompleteAsync();
            await _serverToClient.Writer.CompleteAsync();
            try { await _server.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { /* the pipes are closed */ }
        }
    }
}
