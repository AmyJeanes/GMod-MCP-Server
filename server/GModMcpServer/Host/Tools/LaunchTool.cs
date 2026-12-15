using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using GModMcpServer.Bridge;
using ModelContextProtocol.Protocol;

namespace GModMcpServer.Host.Tools;

public sealed class LaunchTool : IHostTool
{
    private const string BootstrapMap = "gm_construct";
    private const string BootstrapGamemode = "sandbox";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FocusWatchInterval = TimeSpan.FromMilliseconds(120);

    private readonly GameProcessManager _proc;
    private readonly BridgePinger _pinger;
    private readonly EngineLog _engineLog;
    private readonly string _mcpRoot;

    public LaunchTool(GameProcessManager proc, BridgePinger pinger, EngineLog engineLog, BridgePaths paths)
    {
        _proc = proc;
        _pinger = pinger;
        _engineLog = engineLog;
        _mcpRoot = paths.McpRoot;
    }

    public string Name => "host_launch";

    public string Description =>
        "Launch Garry's Mod and wait until the MCP bridge is fully ready before returning. " +
        "Defaults: gm_construct map, sandbox, console open, native resolution from GMod's own config, " +
        "singleplayer (pass maxplayers > 1 to boot a listen/multiplayer server instead). " +
        "Maps on disk (base game, loose addons/, download/) boot directly. A map that isn't on disk is " +
        "assumed to be a workshop map: the launcher boots the stock bootstrap map (gm_construct) first, " +
        "then switches to the target once Steam has mounted it — so workshop maps and player models work " +
        "without the caller polling. If the target turns out not to exist anywhere, the launch still " +
        "succeeds on gm_construct and reports map_not_found. " +
        "Tool-dispatch convars (mcp_enable, mcp_allow_*) are FCVAR_ARCHIVE so once set they persist " +
        "across game restarts — no per-launch user step. If a convar isn't set yet, the tool times " +
        "out with a hint naming the missing convar; otherwise it returns ready with no user input.";

    public JsonElement InputSchema { get; } = HostToolHelpers.ParseSchema("""
    {
      "type": "object",
      "properties": {
        "map":          { "type": "string",  "description": "Map to load (default: gm_construct). On-disk maps boot directly; a workshop map (not on disk) is auto-bootstrapped via gm_construct and switched to once Steam mounts it. A map that exists nowhere still launches (on gm_construct) and returns map_not_found. Empty string boots to the main menu." },
        "gamemode":     { "type": "string",  "description": "Gamemode (default: sandbox)." },
        "maxplayers":   { "type": "integer", "description": "Player slots, 1-128. Omit or 1 = singleplayer (default). >1 boots a LISTEN (multiplayer) server — needed for bots, a second client, or any multiplayer-only behaviour. Fixed at launch: maxplayers can't change on a running game, so switching modes means host_close then host_launch." },
        "console":      { "type": "boolean", "description": "Open the developer console window (default: true)." },
        "windowed":     { "type": "boolean", "description": "Force windowed (true) or fullscreen (false). Omit to keep whatever GMod has configured — that's the default and what the user usually wants." },
        "width":        { "type": "integer", "description": "Override window width. Omit to use GMod's configured resolution." },
        "height":       { "type": "integer", "description": "Override window height. Omit to use GMod's configured resolution." },
        "skip_bootstrap": { "type": "boolean", "description": "Force a direct +map even for a map that isn't on disk, skipping the workshop bootstrap. A workshop map then won't be mounted in time and fails to load (default: false). On-disk maps are direct regardless, so this only affects workshop maps." },
        "extra_args":   { "type": "array",   "items": { "type": "string" }, "description": "Extra arguments appended verbatim to the gmod.exe command line." },
        "wait_for_bridge": { "type": "boolean", "description": "Block until the bridge is reachable, mcp_enable is 1, and the bootstrap transition has completed (default: true). Set false for fire-and-forget launches." },
        "wait_timeout_seconds": { "type": "integer", "description": "How long to wait for the bridge to become ready before returning a timeout error (default: 180). Workshop boots can take 30-90s; the user also needs time to type `mcp_enable 1`." },
        "background":   { "type": "boolean", "description": "Controls focus on launch (Windows-only). false (default): GMod comes to the foreground as usual — and if a GMod/SDL startup-focus glitch leaves it stuck in the background with the mouse grabbed, it's focused properly to fix it (you end up in the game). true: keep YOUR current foreground window — GMod grabs the foreground at window creation, so a watcher restores your window whenever it does, keeping you where you are for the whole load while GMod ends up cleanly unfocused (no mouse grab). Use true when launching autonomously while the user is working elsewhere (e.g. a fullscreen RDP session); it needs wait_for_bridge (the watcher runs during the readiness wait)." }
      },
      "required": []
    }
    """);

    public async ValueTask<CallToolResult> InvokeAsync(IDictionary<string, JsonElement>? args, CancellationToken ct)
    {
        var map = HostToolHelpers.GetString(args, "map", "gm_construct");
        var gamemode = HostToolHelpers.GetString(args, "gamemode", "sandbox");
        var console = HostToolHelpers.GetBool(args, "console", true);
        var windowed = HostToolHelpers.GetBoolOrNull(args, "windowed");
        var width = HostToolHelpers.GetIntOrNull(args, "width");
        var height = HostToolHelpers.GetIntOrNull(args, "height");
        var skipBootstrap = HostToolHelpers.GetBool(args, "skip_bootstrap", false);
        var extra = HostToolHelpers.GetStringArray(args, "extra_args");
        var waitForBridge = HostToolHelpers.GetBool(args, "wait_for_bridge", true);
        var waitTimeout = HostToolHelpers.GetInt(args, "wait_timeout_seconds", 180);
        var maxPlayers = HostToolHelpers.GetIntOrNull(args, "maxplayers");
        var background = HostToolHelpers.GetBool(args, "background", false);

        if (maxPlayers is int requested && (requested < 1 || requested > 128))
        {
            var bad = new JsonObject { ["ok"] = false, ["error"] = $"maxplayers must be between 1 and 128 (got {requested})." };
            return HostToolHelpers.Err(bad.ToJsonString());
        }

        // Decide whether to use the two-stage bootstrap. A map on disk (base game,
        // loose addon, or download) loads via a bare +map, so it — like skip_bootstrap
        // or "boot to menu" (empty map) — takes the direct path. A map that isn't on
        // disk is assumed to be a workshop map (mounted asynchronously by Steam) and
        // gets the bootstrap: boot gm_construct, then switch once it's mounted.
        var onDisk = MapExistsOnDisk(_proc.GameRoot, map);
        var useBootstrap = !skipBootstrap && !string.IsNullOrEmpty(map) && !onDisk;

        // Stale intent files would re-fire on every launch — wipe before writing a new one.
        TryDeleteIntent();
        if (useBootstrap)
        {
            WriteIntent(map, gamemode);
        }

        var bootMap = useBootstrap ? BootstrapMap : map;
        var bootGamemode = useBootstrap ? BootstrapGamemode : gamemode;

        var argList = new List<string>
        {
            "-game", "garrysmod",
            "-novid",
            "+sv_lan", "1",
            // Mirror the whole engine console (C++ warnings Lua can't see) to
            // garrysmod/console.log, which EngineLog tails for engine_events /
            // engine_log. Appends across launches; anchored below.
            "-condebug",
        };

        if (console) argList.Add("-console");
        // Only override the user's display config when the caller explicitly
        // asked. Otherwise GMod boots in whatever resolution / mode the user
        // normally plays in.
        if (windowed == true) argList.Add("-windowed");
        else if (windowed == false) argList.Add("-fullscreen");
        if (width.HasValue) { argList.Add("-w"); argList.Add(width.Value.ToString()); }
        if (height.HasValue) { argList.Add("-h"); argList.Add(height.Value.ToString()); }
        if (!string.IsNullOrEmpty(bootGamemode))
        {
            argList.Add("+gamemode"); argList.Add(bootGamemode);
        }
        argList.AddRange(extra);
        if (maxPlayers is int slots && slots > 1)
        {
            // maxplayers is locked at the first server init, so it must be on
            // the command line: the bootstrap's gm_construct boot then comes up
            // multiplayer and the map transition preserves the slot count.
            argList.Add("+maxplayers"); argList.Add(slots.ToString());
        }
        if (!string.IsNullOrEmpty(bootMap))
        {
            argList.Add("+map"); argList.Add(bootMap);
        }

        // Background launch: remember the user's window before we spawn GMod so the focus
        // watcher can keep it foreground while GMod loads (GMod grabs the foreground at window
        // creation). Only meaningful when we stay to watch the readiness wait.
        var userWindow = IntPtr.Zero;
        if (background && waitForBridge && OperatingSystem.IsWindows())
        {
            userWindow = _proc.CaptureForegroundWindow();
        }

        // Anchor engine-log passive surfacing to the current end of console.log
        // BEFORE launch: -condebug appends, so this session's output starts at the
        // pre-launch length. GMod isn't running yet (Launch throws otherwise), so
        // this is a clean session boundary.
        _engineLog.Anchor();

        Process p;
        try
        {
            p = _proc.Launch(argList);
        }
        catch (Exception ex)
        {
            // If the launch failed, the intent file would otherwise sit around and
            // misfire on the user's next manual launch.
            TryDeleteIntent();
            var failure = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            return HostToolHelpers.Err(failure.ToJsonString());
        }

        string bootstrapNote;
        if (useBootstrap)
        {
            bootstrapNote = $"'{map}' isn't on disk — assuming a workshop map: booting {BootstrapMap} first, "
                + $"then switching to {map} ({gamemode}) once Steam has mounted it during the boot load.";
        }
        else if (string.IsNullOrEmpty(map))
        {
            bootstrapNote = "no map: booting to the main menu.";
        }
        else if (skipBootstrap)
        {
            bootstrapNote = "skip_bootstrap: passing +map directly; a workshop map won't be mounted in time and will fail to load.";
        }
        else
        {
            bootstrapNote = $"'{map}' is on disk; booting it directly (no bootstrap needed).";
        }

        if (!waitForBridge)
        {
            var fireAndForget = new JsonObject
            {
                ["ok"] = true,
                ["launcher_pid"] = p.Id,
                ["args"] = string.Join(" ", argList),
                ["bootstrap"] = bootstrapNote,
                ["bridge_ready"] = false,
                ["note"] = "wait_for_bridge=false: returning immediately. launcher_pid may hand off to another process (gmod_win64.exe on x86-64); host_status reports the game's pid once it's up."
                    + (background ? " (background ignored: it needs wait_for_bridge to run the focus watcher.)" : ""),
            };
            return HostToolHelpers.Ok(fireAndForget.ToJsonString());
        }

        var timeout = TimeSpan.FromSeconds(waitTimeout);

        // Background launch: keep the user's window foreground while GMod loads. A single
        // restore at GMod's first grab is enough (it doesn't re-grab), but we watch the whole
        // wait to be safe and to catch a late grab.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var focusWatcher = userWindow != IntPtr.Zero
            ? Task.Run(() => WatchForegroundAsync(userWindow, watchCts.Token), watchCts.Token)
            : null;

        var (ready, server, client, elapsed) = await _pinger.WaitUntilReadyAsync(timeout, PollInterval, ct).ConfigureAwait(false);

        var demotes = 0;
        if (focusWatcher is not null)
        {
            watchCts.Cancel();
            try { demotes = await focusWatcher.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            // Catch a grab that landed between the last watch tick and readiness.
            if (_proc.DemoteFromForeground(userWindow)) demotes++;
        }

        // The launcher hands off to the real game process (gmod_win64.exe on x86-64), so
        // report the detected game's pid rather than the one Process.Start returned.
        var game = _proc.Snapshot();
        var result = new JsonObject
        {
            ["ok"] = ready,
            ["pid"] = game.Pid,
            ["process"] = game.Name is null ? null : game.Name + ".exe",
            ["launcher_pid"] = p.Id,
            ["args"] = string.Join(" ", argList),
            ["bootstrap"] = bootstrapNote,
            ["bridge_ready"] = ready,
            ["wait_seconds"] = Math.Round(elapsed.TotalSeconds, 2),
            ["last_ping"] = new JsonObject
            {
                ["reachable"] = server.Reachable,
                ["enabled"] = server.Enabled,
                ["map"] = server.Map,
                ["maxplayers"] = server.MaxPlayers,
                ["singleplayer"] = server.SinglePlayer,
                ["bootstrap_pending"] = server.BootstrapPending,
                ["bootstrap_error"] = server.BootstrapError,
                ["bootstrap_map_missing"] = server.BootstrapMapMissing,
            },
            ["client_ping"] = new JsonObject
            {
                ["reachable"] = client.Reachable,
                ["enabled"] = client.Enabled,
                ["has_focus"] = client.HasFocus,
            },
        };
        if (background)
        {
            result["background_focus"] = new JsonObject
            {
                ["requested"] = true,
                ["captured_window"] = userWindow != IntPtr.Zero,
                ["demotes"] = demotes,
                ["note"] = userWindow == IntPtr.Zero
                    ? "No window captured (off-Windows or no foreground); GMod was not kept off the foreground."
                    : demotes > 0
                        ? "Kept your window foreground; restored it past GMod's focus grab(s)."
                        : "GMod never took the foreground; nothing to restore.",
            };
        }
        if (!ready)
        {
            result["error"] = ReadinessHint(server, client, timeout);
            return HostToolHelpers.Err(result.ToJsonString());
        }

        // Reconcile focus to the launch intent (Windows-only; a no-op unless GMod's startup
        // glitch left it stuck in the background). background=false heals toward GMod foreground,
        // background=true frees the mouse and keeps the user's window.
        if (OperatingSystem.IsWindows())
        {
            result["focus_reconcile"] = await ReconcileFocusAsync(client, background, ct).ConfigureAwait(false);
        }

        // Soft outcome: the requested map didn't exist (not on disk, and no mounted
        // workshop addon provides it). The launch still succeeded on the bootstrap
        // map — surface it prominently so the caller knows the target wasn't loaded.
        if (server.BootstrapMapMissing is string missingMap)
        {
            result["map_not_found"] =
                $"Requested map '{missingMap}' doesn't exist (not on disk, and no mounted workshop addon provides it). "
                + $"GMod launched on {BootstrapMap} instead.";
        }

        // Startup Lua errors matter (we live in the Lua realm) and the passive events stream
        // starts fresh after launch, so surface the loaded map's startup errors deliberately —
        // a deduped list of the distinct broken things; the full startup console stays on demand
        // via engine_log. (Scoped to the final map: the two-stage bootstrap's gm_construct stage
        // is dropped at its map-change boundary.)
        var boot = _engineLog.ScanBoot();
        HostToolHelpers.AttachBootScan(result, boot, "launch");

        return HostToolHelpers.Ok(result.ToJsonString());
    }

    private static string ReadinessHint(BridgePingResult server, BridgePingResult client, TimeSpan timeout)
    {
        if (server.BootstrapError != null)
        {
            return server.BootstrapError;
        }
        if (!server.Reachable)
        {
            return $"Timed out after {timeout.TotalSeconds:F0}s waiting for the bridge to respond. "
                + "GMod may still be loading, may have crashed, or `mcp_enable` was never set.";
        }
        if (server.BootstrapPending == true)
        {
            return $"Timed out after {timeout.TotalSeconds:F0}s; bridge reachable but the bootstrap transition "
                + "didn't complete. Workshop mount may have stalled — check the GMod console for errors.";
        }
        if (server.Enabled == false)
        {
            return $"Timed out after {timeout.TotalSeconds:F0}s; bridge reachable but mcp_enable is still 0. "
                + "Run `mcp_enable 1` in the GMod developer console to allow tool dispatch.";
        }
        if (!client.Reachable || client.Enabled != true)
        {
            return $"Timed out after {timeout.TotalSeconds:F0}s; the server realm is ready but the client realm "
                + "didn't become ready (its bridge may still be initialising).";
        }
        return $"Timed out after {timeout.TotalSeconds:F0}s waiting for the bridge to become ready.";
    }

    // Reconciles GMod's focus to the launch intent after readiness. The stuck-mouse signature
    // is GMod NOT being the OS foreground while it still believes it's focused (client
    // has_focus == true) — the SDL startup-focus glitch, where GMod grabs the mouse from the
    // background. A clean background (has_focus == false, e.g. the user deliberately alt-tabbed
    // away) is not the glitch and is left alone. When the glitch is detected:
    //   * background == false (foreground launch): bring GMod legitimately to the foreground,
    //     so the mouse grab becomes correct (the game is the active window).
    //   * background == true: flicker focus to free the mouse and restore the user's window,
    //     leaving GMod unfocused (the watcher usually prevents this state arising at all).
    // Both heals go through GameProcessManager's forced-foreground path, so they win against the
    // foreground lock even while the user is actively clicking. Best-effort: never fails launch.
    private async Task<JsonObject> ReconcileFocusAsync(BridgePingResult client, bool background, CancellationToken ct)
    {
        var foreground = _proc.IsForeground();
        var stuck = !foreground && client.HasFocus == true;
        var node = new JsonObject
        {
            ["attempted"] = true,
            ["foreground_at_check"] = foreground,
            ["detected_stuck"] = stuck,
        };
        if (!stuck)
        {
            node["action"] = "none";
            node["resolved"] = false;
            node["note"] = foreground
                ? "GMod is the foreground window; nothing to reconcile."
                : "GMod is cleanly unfocused; no stuck mouse-grab to fix.";
            return node;
        }

        if (!background)
        {
            // Foreground launch: heal by bringing GMod properly to the front.
            node["action"] = "focus_game";
            var attempts = 0;
            var resolved = false;
            for (var i = 0; i < 4 && !resolved; i++)
            {
                _proc.FocusGame();
                attempts++;
                var check = await _pinger.PingAsync("client", TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                resolved = _proc.IsForeground() && check.HasFocus == true;
            }
            node["attempts"] = attempts;
            node["resolved"] = resolved;
            node["note"] = resolved
                ? "Brought GMod to the foreground; the mouse grab is now legitimate."
                : "Could not bring GMod to the foreground within budget.";
            return node;
        }

        // Background launch: free the mouse and keep the user's window. Escalating settle —
        // try "instant" first, grow only if has_focus didn't heal.
        node["action"] = "flicker";
        int[] settles = { 0, 50, 150, 400 };
        var flickers = 0;
        var flickerResolved = false;
        foreach (var settle in settles)
        {
            if (_proc.IsForeground()) break; // user clicked into the game — leave it
            _proc.FlickerFocus(settle);
            flickers++;
            var check = await _pinger.PingAsync("client", TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (check.HasFocus == false) { flickerResolved = true; break; }
        }
        node["flickers"] = flickers;
        node["resolved"] = flickerResolved;
        if (!flickerResolved)
        {
            node["note"] = "Flicker did not free the mouse within the settle budget; "
                + "the cursor may stay grabbed until you alt-tab into GMod.";
        }
        return node;
    }

    // Background-launch focus watcher: while GMod loads, restore the user's window whenever
    // GMod grabs the foreground. Returns how many restores it had to do. Runs until the
    // readiness wait completes (its token is cancelled then).
    private async Task<int> WatchForegroundAsync(IntPtr userWindow, CancellationToken token)
    {
        var demotes = 0;
        while (!token.IsCancellationRequested)
        {
            if (_proc.DemoteFromForeground(userWindow)) demotes++;
            try { await Task.Delay(FocusWatchInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        return demotes;
    }

    private string IntentPath => Path.Combine(_mcpRoot, "launch_intent.json");

    private void WriteIntent(string targetMap, string targetGamemode)
    {
        var intent = new JsonObject
        {
            ["target_map"] = targetMap,
            ["target_gamemode"] = targetGamemode,
        };
        File.WriteAllText(IntentPath, intent.ToJsonString());
    }

    /// <summary>
    /// True if <paramref name="map"/>'s .bsp is on disk in a synchronously-mounted
    /// location — the base game (<c>garrysmod/maps</c>), a legacy loose addon
    /// (<c>addons/*/maps</c>), or a prior download (<c>download/maps</c>). Those load via a
    /// bare <c>+map</c>, so no bootstrap is needed. Workshop maps live inside .gma archives
    /// Steam mounts asynchronously, so they are NOT found here — which is exactly the signal
    /// to bootstrap. Mirrors the guard in <c>MCP.util.MapExists</c> (Lua): a map name is one
    /// path segment, so anything with a separator or ".." can't be a real map and is rejected.
    /// </summary>
    internal static bool MapExistsOnDisk(string gameRoot, string map)
    {
        if (string.IsNullOrEmpty(map)) return false;
        if (map.IndexOfAny(new[] { '/', '\\' }) >= 0 || map.Contains("..", StringComparison.Ordinal)) return false;

        var bsp = map.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase) ? map : map + ".bsp";
        var mod = Path.Combine(gameRoot, "garrysmod");

        if (File.Exists(Path.Combine(mod, "maps", bsp))) return true;
        if (File.Exists(Path.Combine(mod, "download", "maps", bsp))) return true;

        var addons = Path.Combine(mod, "addons");
        if (Directory.Exists(addons))
        {
            foreach (var dir in Directory.EnumerateDirectories(addons))
            {
                if (File.Exists(Path.Combine(dir, "maps", bsp))) return true;
            }
        }
        return false;
    }

    private void TryDeleteIntent()
    {
        try
        {
            if (File.Exists(IntentPath)) File.Delete(IntentPath);
        }
        catch
        {
            // Best effort — a stale intent file is recoverable (the addon
            // single-shots it) and we don't want a transient I/O error to
            // block launches.
        }
    }
}
