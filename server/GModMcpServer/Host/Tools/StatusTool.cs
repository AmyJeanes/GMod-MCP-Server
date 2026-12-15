using System.Text.Json;
using System.Text.Json.Nodes;
using GModMcpServer.Bridge;
using ModelContextProtocol.Protocol;

namespace GModMcpServer.Host.Tools;

public sealed class StatusTool : IHostTool
{
    private readonly GameProcessManager _proc;
    private readonly ManifestWatcher _manifest;
    private readonly BridgePinger _pinger;
    private readonly EngineLog _engineLog;

    public StatusTool(GameProcessManager proc, ManifestWatcher manifest, BridgePinger pinger, EngineLog engineLog)
    {
        _proc = proc;
        _manifest = manifest;
        _pinger = pinger;
        _engineLog = engineLog;
    }

    public string Name => "host_status";

    public string Description =>
        "Report whether a GMod process is running, whether the MCP bridge is reachable (always " +
        "pinged live, so a working bridge shows even if process detection misses the game), and the " +
        "current tool count and capability state. " +
        "Useful for diagnosing why a tool call isn't working.";

    public JsonElement InputSchema { get; } = HostToolHelpers.ParseSchema("""
    { "type": "object", "properties": {}, "required": [] }
    """);

    public async ValueTask<CallToolResult> InvokeAsync(IDictionary<string, JsonElement>? args, CancellationToken ct)
    {
        var snap = _proc.Snapshot();
        var manifest = _manifest.Current;

        var bridgeNode = new JsonObject
        {
            ["tools"] = manifest.Tools.Count,
        };

        // Ping even when no game process is detected: the bridge is the real test of a live
        // game, so a process-detection miss mustn't hide a working bridge (or vice versa).
        var ping = await _pinger.PingAsync(ct).ConfigureAwait(false);
        var gameUp = snap.Running || ping.Reachable;
        bridgeNode["reachable"] = ping.Reachable;
        bridgeNode["latency_ms"] = ping.Reachable ? ping.LatencyMs : null;
        bridgeNode["enabled"] = ping.Enabled;
        bridgeNode["map"] = ping.Map;
        bridgeNode["maxplayers"] = ping.MaxPlayers;
        bridgeNode["singleplayer"] = ping.SinglePlayer;
        bridgeNode["bootstrap_pending"] = ping.BootstrapPending;
        bridgeNode["bootstrap_error"] = ping.BootstrapError;
        if (ping.BootstrapError != null)
        {
            bridgeNode["hint"] = ping.BootstrapError;
        }
        else if (!ping.Reachable)
        {
            if (snap.Running)
            {
                bridgeNode["hint"] = "GMod is running but the bridge didn't respond — likely still loading, or paused on a menu.";
            }
        }
        else if (!snap.Running)
        {
            bridgeNode["hint"] = "The bridge responded but no GMod process was detected by name ("
                + string.Join(" / ", GameProcessManager.ProcessNames.Select(n => n + ".exe"))
                + "). The game is up; host_close, the pid and the -condebug check can't see it.";
        }
        else if (ping.BootstrapPending == true)
        {
            bridgeNode["hint"] = "Bridge reachable but the host_launch bootstrap is still in progress (workshop mount or post-mount map transition).";
        }
        else if (ping.Enabled == false)
        {
            bridgeNode["hint"] = "Bridge reachable but mcp_enable is 0. Run `mcp_enable 1` in the GMod console to allow tool dispatch.";
        }

        // Capabilities: prefer the live convar values carried on the ping (so a convar
        // flipped after registration reads correctly); fall back to the manifest snapshot
        // when GMod is down or the ping carried none (older addon build).
        var capabilities = new JsonArray();
        foreach (var cap in manifest.Capabilities.Values)
        {
            var current = cap.Current;
            if (ping.Capabilities is { } liveCaps && liveCaps.TryGetValue(cap.Id, out var liveVal))
            {
                current = liveVal;
            }
            capabilities.Add(new JsonObject
            {
                ["id"] = cap.Id,
                ["convar"] = cap.ConVar,
                ["current"] = current,
                ["default"] = cap.Default,
            });
        }
        bridgeNode["capabilities"] = capabilities;

        // Engine-log capture. `condebug` is the definitive signal: it reads the running
        // process's real command line (via WMI), so it's right even for a Steam-started
        // game we didn't launch. `present`/`recently_written` are only a proxy — console.log
        // persists across sessions (-condebug appends), so a stale file can be "present"
        // while this session has no -condebug. Surfaced prominently so the agent knows
        // up-front whether engine output is being captured, rather than silently missing it.
        var realCmdline = snap.CommandLine;
        var condebug = snap.Running ? GameProcessManager.HasCondebug(realCmdline) : (bool?)null;
        var lastWrite = _engineLog.LastWriteUtc;
        var recentlyWritten = lastWrite is { } t && (DateTime.UtcNow - t).TotalSeconds < 30;

        string engineNote;
        if (!gameUp)
            engineNote = "GMod isn't running.";
        else if (condebug == true)
            engineNote = "-condebug is on: engine output is captured to console.log — read it with engine_log; serious warnings also ride engine_events.";
        else if (condebug == false)
            engineNote = _engineLog.Present
                ? "-condebug is NOT on the running process: engine output is NOT captured this session (any console.log is a stale prior-session file). console_read / engine_events silently miss engine-native messages. Relaunch via host_launch (adds -condebug) or add it to Steam launch options."
                : "-condebug is NOT on and there's no console.log: engine output isn't captured. Relaunch via host_launch (adds -condebug) or add it to Steam launch options.";
        else
            engineNote = _engineLog.Present
                ? "Couldn't read the launch args to confirm -condebug; console.log is present" + (recentlyWritten ? " and recently written, so capture is likely active." : ", but not recently written, so capture may be stale/off.")
                : "Couldn't read the launch args and there's no console.log — engine output likely isn't captured.";

        var engineNode = new JsonObject
        {
            ["condebug"] = condebug,
            ["capturing"] = gameUp ? (condebug ?? recentlyWritten) : (bool?)null,
            ["present"] = _engineLog.Present,
            ["path"] = _engineLog.Path,
            ["recently_written"] = recentlyWritten,
            ["command_line"] = realCmdline,
            ["note"] = engineNote,
        };

        var result = new JsonObject
        {
            ["ok"] = true,
            ["gmod"] = new JsonObject
            {
                ["running"] = snap.Running,
                ["pid"] = snap.Pid,
                ["process"] = snap.Name is null ? null : snap.Name + ".exe",
                ["uptime_seconds"] = snap.Uptime?.TotalSeconds,
                ["last_launch_args"] = string.IsNullOrEmpty(snap.LastArgs) ? null : snap.LastArgs,
            },
            ["bridge"] = bridgeNode,
            ["engine_log"] = engineNode,
        };

        return HostToolHelpers.Ok(result.ToJsonString());
    }
}
