using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace GModMcpServer.Host;

/// <summary>
/// Tracks the GMod process by image name (<see cref="ProcessNames"/>) rather than by holding
/// the handle returned from <see cref="Process.Start"/>. The launcher hands off to a child
/// process within seconds (on the x86-64 branch <c>gmod.exe</c> starts <c>gmod_win64.exe</c>),
/// so the original handle goes stale - but Steam allows only one game at a time, so a name
/// lookup is reliable and survives .NET host restarts. The game also spawns CEF helpers under
/// the same image name; <see cref="SelectGameProcess"/> picks the engine process out of them.
/// </summary>
public sealed class GameProcessManager
{
    /// <summary>Image names (without <c>.exe</c>) the game runs as: <c>gmod</c> on the 32-bit branches, <c>gmod_win64</c> on x86-64.</summary>
    internal static readonly string[] ProcessNames = { "gmod", "gmod_win64" };

    // The game's own process can outlive its window close by a moment, and its CEF helpers
    // follow it out; anything still alive after this is killed.
    private static readonly TimeSpan HelperExitGrace = TimeSpan.FromSeconds(3);

    private readonly string _gameRoot;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private string _lastArgs = "";

    public GameProcessManager(string gameRoot, ILogger log)
    {
        _gameRoot = gameRoot;
        _log = log;
    }

    public string GameRoot => _gameRoot;

    public ProcessSnapshot Snapshot()
    {
        var game = FindGame();
        if (game is null)
        {
            return new ProcessSnapshot(false, null, null, null, _lastArgs, null);
        }
        TimeSpan? uptime = null;
        try
        {
            using var p = Process.GetProcessById(game.Pid);
            uptime = DateTimeOffset.UtcNow - p.StartTime.ToUniversalTime();
        }
        catch
        {
            // Exited between enumeration and here, or access denied; uptime is informational.
        }
        return new ProcessSnapshot(true, game.Pid, game.Name, uptime, _lastArgs, game.CommandLine);
    }

    /// <summary>
    /// Whether a command line has the <c>-condebug</c> flag (engine console mirrored to console.log).
    /// Pass <see cref="ProcessSnapshot.CommandLine"/>, the running game's real command line, which is
    /// right even for a Steam-started game, unlike this host's <see cref="ProcessSnapshot.LastArgs"/>.
    /// </summary>
    public static bool HasCondebug(string? commandLine) => HasArg(commandLine, "-condebug");

    // A bare token, optionally quoted: the x86-64 launcher re-quotes every argument it hands on.
    private static bool HasArg(string? commandLine, string flag) =>
        commandLine is not null
        && Regex.IsMatch(commandLine, @"(?:^|\s)""?" + Regex.Escape(flag) + @"""?(?:\s|$)", RegexOptions.IgnoreCase);

    internal static bool IsGameProcessName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return ProcessNames.Any(n => string.Equals(n, bare, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Picks the engine process out of every process running under a game image name: drops
    /// CEF/Steam helpers (<c>--type=</c>) and any launcher that has handed off to a child game
    /// process, then prefers the one owning a main window, then the one launched with
    /// <c>-game</c>. Null when only helpers remain (the game itself has exited).
    /// </summary>
    internal static GameProcessInfo? SelectGameProcess(IReadOnlyList<GameProcessInfo> candidates)
    {
        var games = candidates
            .Where(c => c.CommandLine is null || !c.CommandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (games.Count == 0) return null;

        var leaves = games.Where(c => !games.Any(o => o.ParentPid == c.Pid)).ToList();
        var pool = leaves.Count > 0 ? leaves : games;
        return pool.FirstOrDefault(c => c.HasMainWindow)
            ?? pool.FirstOrDefault(c => HasArg(c.CommandLine, "-game"))
            ?? pool[0];
    }

    private static GameProcessInfo? FindGame() => SelectGameProcess(EnumerateGameProcesses());

    private static List<GameProcessInfo> EnumerateGameProcesses()
    {
        var details = OperatingSystem.IsWindows() ? TryQueryProcessDetails() : null;
        var list = new List<GameProcessInfo>();
        foreach (var name in ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    bool hasWindow;
                    try { hasWindow = p.MainWindowHandle != IntPtr.Zero; }
                    catch { hasWindow = false; }
                    int? parent = null;
                    string? cmd = null;
                    if (details is not null && details.TryGetValue(p.Id, out var d)) (parent, cmd) = d;
                    list.Add(new GameProcessInfo(p.Id, name, parent, cmd, hasWindow));
                }
            }
        }
        return list;
    }

    // Parent pid and command line aren't exposed by Process, so read them via WMI. Best-effort:
    // null on failure, and selection then falls back to the main-window check alone.
    [SupportedOSPlatform("windows")]
    private static Dictionary<int, (int? Parent, string? CommandLine)>? TryQueryProcessDetails()
    {
        try
        {
            var where = string.Join(" OR ", ProcessNames.Select(n => $"Name = '{n}.exe'"));
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE " + where);
            var result = new Dictionary<int, (int?, string?)>();
            foreach (var o in searcher.Get())
            {
                using var mo = o;
                if (mo["ProcessId"] is not uint pid) continue;
                int? parent = mo["ParentProcessId"] is uint pp ? (int)pp : null;
                var cmd = mo["CommandLine"] as string;
                result[(int)pid] = (parent, string.IsNullOrEmpty(cmd) ? null : cmd);
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static List<int> AllGamePids()
    {
        var pids = new List<int>();
        foreach (var name in ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                pids.Add(p.Id);
                p.Dispose();
            }
        }
        return pids;
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && IsGameProcessName(p.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    public Process Launch(IEnumerable<string> argList)
    {
        var args = string.Join(" ", argList);

        lock (_gate)
        {
            var existing = FindGame();
            if (existing is not null)
            {
                throw new InvalidOperationException(
                    "GMod is already running (pid=" + existing.Pid + "). Call host_close first.");
            }

            // gmod.exe is the launcher on every branch; on x86-64 it hands off to gmod_win64.exe.
            var launcher = Path.Combine(_gameRoot, "gmod.exe");
            if (!File.Exists(launcher))
            {
                // Older installs / Linux layouts use hl2.exe / hl2_linux directly.
                var hl2 = Path.Combine(_gameRoot, "hl2.exe");
                if (File.Exists(hl2)) launcher = hl2;
                else throw new FileNotFoundException("Cannot find gmod.exe or hl2.exe", launcher);
            }

            var psi = new ProcessStartInfo
            {
                FileName = launcher,
                Arguments = args,
                WorkingDirectory = _gameRoot,
                UseShellExecute = false,
            };

            var started = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");

            _lastArgs = args;
            _log.LogInformation("Launched GMod pid={Pid} args={Args}", started.Id, args);
            return started;
        }
    }

    public CloseResult Close(TimeSpan? gracefulWait)
    {
        var sw = Stopwatch.StartNew();
        var method = CloseCore(gracefulWait);
        return new CloseResult(method, sw.Elapsed);
    }

    private CloseMethod CloseCore(TimeSpan? gracefulWait)
    {
        lock (_gate)
        {
            if (NoneRunning()) return CloseMethod.NotRunning;

            // Prefer a clean shutdown when a graceful window is allowed. GMod only
            // writes its archived server convars (cfg/server.vdf - capability grants
            // and mcp_enable) when the window is closed like a user would; killing
            // skips that write and silently drops the grants. Lua can't quit (engine
            // blocklist) and a raw WM_CLOSE is ignored, but the X-button signal
            // (WM_SYSCOMMAND/SC_CLOSE) triggers the clean path. Windows-only; other
            // platforms fall through to the kill.
            if (gracefulWait is { } wait && wait > TimeSpan.Zero && OperatingSystem.IsWindows())
            {
                var game = FindGame();
                if (TryRequestWindowClose() && WaitForGameExit(game?.Pid, wait))
                {
                    _log.LogInformation("GMod exited cleanly via window close");
                    if (!WaitForAllExit(HelperExitGrace)) KillAll();
                    return CloseMethod.CleanWindowClose;
                }
                if (NoneRunning()) return CloseMethod.CleanWindowClose;
                _log.LogInformation("Clean close didn't finish within {Seconds:F0}s; killing", wait.TotalSeconds);
                KillAll();
                return CloseMethod.KilledAfterTimeout;
            }

            KillAll();
            return CloseMethod.Killed;
        }
    }

    private static bool NoneRunning() => AllGamePids().Count == 0;

    // Waits for the engine process itself, so a lingering CEF helper can't turn a clean,
    // config-saving exit into a timeout. Without a known pid, waits for every game process.
    private static bool WaitForGameExit(int? gamePid, TimeSpan timeout)
    {
        if (gamePid is not int pid) return WaitForAllExit(timeout);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsAlive(pid)) return true;
            Thread.Sleep(250);
        }
        return !IsAlive(pid);
    }

    private static bool WaitForAllExit(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (NoneRunning()) return true;
            Thread.Sleep(250);
        }
        return NoneRunning();
    }

    // Kills the game's whole tree first so its helpers go with it, then any stragglers
    // (a launcher still handing off, or helpers orphaned by an earlier crash).
    private void KillAll()
    {
        var order = new List<int>();
        if (FindGame() is { } game) order.Add(game.Pid);
        order.AddRange(AllGamePids().Where(pid => !order.Contains(pid)));

        foreach (var pid in order)
        {
            Process p;
            try { p = Process.GetProcessById(pid); }
            catch { continue; } // already gone with an earlier tree
            using (p)
            {
                try
                {
                    if (p.HasExited) continue;
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to kill GMod pid={Pid}", pid);
                }
            }
        }
    }

    // Finds the visible "Garry's Mod" top-level window. The game runs alongside several
    // helper processes under the same image names; only the one owning the visible game
    // window matches, so we enumerate top-level windows across all of them.
    // Returns IntPtr.Zero if not found.
    [SupportedOSPlatform("windows")]
    private static IntPtr FindGameWindow()
    {
        var pids = AllGamePids().ToHashSet();
        if (pids.Count == 0) return IntPtr.Zero;

        var target = IntPtr.Zero;
        Native.EnumWindows((hWnd, _) =>
        {
            Native.GetWindowThreadProcessId(hWnd, out var pid);
            if (!pids.Contains((int)pid) || !Native.IsWindowVisible(hWnd)) return true;
            var sb = new StringBuilder(256);
            Native.GetWindowText(hWnd, sb, sb.Capacity);
            if (sb.ToString().Contains("Garry", StringComparison.OrdinalIgnoreCase))
            {
                target = hWnd;
                return false; // stop enumerating
            }
            return true;
        }, IntPtr.Zero);
        return target;
    }

    // Delivers the X-button close signal (WM_SYSCOMMAND/SC_CLOSE) to GMod's main game
    // window, the clean-shutdown trigger. Returns true if the window was found and the
    // message delivered.
    //
    // The engine silently drops SC_CLOSE while it believes Alt is held (an accidental
    // Alt+F4 guard read via GetKeyState). That view is the game thread's own key state,
    // which goes stale with Alt down if the game loses focus mid Alt+Tab, and then every
    // close is ignored. AttachThreadInput shares that key state with this thread, so clear
    // Alt there and send the close synchronously while still attached.
    [SupportedOSPlatform("windows")]
    private static bool TryRequestWindowClose()
    {
        var target = FindGameWindow();
        if (target == IntPtr.Zero) return false;

        var gameThread = Native.GetWindowThreadProcessId(target, out _);
        var myThread = Native.GetCurrentThreadId();
        Native.PeekMessage(out _, IntPtr.Zero, 0, 0, Native.PM_NOREMOVE); // attaching needs an input queue on this thread
        var attached = gameThread != 0 && gameThread != myThread
            && Native.AttachThreadInput(myThread, gameThread, true);
        try
        {
            if (attached) ReleaseAltKeys();
            var sent = Native.SendMessageTimeout(target, Native.WM_SYSCOMMAND, Native.SC_CLOSE, IntPtr.Zero,
                Native.SMTO_ABORTIFHUNG, 5000, out _);
            return sent != IntPtr.Zero
                || Native.PostMessage(target, Native.WM_SYSCOMMAND, Native.SC_CLOSE, IntPtr.Zero);
        }
        finally
        {
            if (attached) Native.AttachThreadInput(myThread, gameThread, false);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseAltKeys()
    {
        var keys = new byte[256];
        if (!Native.GetKeyboardState(keys)) return;
        foreach (var vk in new[] { Native.VK_MENU, Native.VK_LMENU, Native.VK_RMENU })
        {
            keys[vk] &= 0x7F; // high bit = down; keep the toggle bit
        }
        Native.SetKeyboardState(keys);
    }

    /// <summary>
    /// Whether GMod's game window is the current OS foreground window. Paired with the
    /// client realm's <c>system.HasFocus()</c> to detect the background-launch
    /// stuck-focus bug (engine thinks it's focused while the OS gave focus elsewhere).
    /// False off-Windows or when no game window is found.
    /// </summary>
    public bool IsForeground()
        => OperatingSystem.IsWindows() && IsForegroundCore();

    [SupportedOSPlatform("windows")]
    private static bool IsForegroundCore()
    {
        var target = FindGameWindow();
        return target != IntPtr.Zero && Native.GetForegroundWindow() == target;
    }

    /// <summary>
    /// Heals GMod's stuck-focus state after a background launch by giving its window a
    /// brief, real focus cycle: focus it, wait until the OS confirms it's foreground,
    /// optionally settle for <paramref name="settleMs"/> (so the engine processes the
    /// focus-in on its frame loop), then restore the previous foreground window. Real
    /// OS focus events heal SDL cleanly, where synthetic deactivate messages corrupt
    /// the next refocus. Both transitions go through <see cref="SetForegroundForced"/> so the
    /// heal still works when the user is actively clicking another window (the foreground lock
    /// otherwise blocks the plain call and the stuck mouse never releases). Returns false
    /// off-Windows or when no game window is found.
    /// </summary>
    public bool FlickerFocus(int settleMs)
        => OperatingSystem.IsWindows() && FlickerFocusCore(settleMs);

    [SupportedOSPlatform("windows")]
    private static bool FlickerFocusCore(int settleMs)
    {
        var target = FindGameWindow();
        if (target == IntPtr.Zero) return false;

        var prev = Native.GetForegroundWindow();
        SetForegroundForced(target);

        // Hand focus back only once the OS confirms gmod is foreground, rather than a
        // blind wait. Bounded so a blocked SetForegroundWindow can't hang us.
        var sw = Stopwatch.StartNew();
        while (Native.GetForegroundWindow() != target && sw.ElapsedMilliseconds < 1000)
        {
            Thread.Sleep(10);
        }

        if (settleMs > 0) Thread.Sleep(settleMs);

        if (prev != IntPtr.Zero) SetForegroundForced(prev);
        return true;
    }

    /// <summary>
    /// The current OS foreground window handle, captured before a background launch so the
    /// launcher can restore it whenever GMod tries to steal focus. <see cref="IntPtr.Zero"/>
    /// off-Windows or when there is no foreground window.
    /// </summary>
    public IntPtr CaptureForegroundWindow()
        => OperatingSystem.IsWindows() ? Native.GetForegroundWindow() : IntPtr.Zero;

    /// <summary>
    /// If GMod's window is currently the OS foreground, restore <paramref name="userWindow"/>
    /// to the foreground instead — the "keep my window" action of a background launch. A real
    /// <c>SetForegroundWindow</c> hands GMod a clean focus-loss, so it doesn't grab the mouse,
    /// and (per testing) GMod doesn't re-grab afterwards. No-op returning false when GMod isn't
    /// the foreground, <paramref name="userWindow"/> is invalid, off-Windows, or no game window
    /// exists yet.
    /// </summary>
    public bool DemoteFromForeground(IntPtr userWindow)
        => OperatingSystem.IsWindows() && DemoteFromForegroundCore(userWindow);

    /// <summary>
    /// Bring GMod's window legitimately to the OS foreground and leave it there — the heal for
    /// a foreground (non-background) launch whose startup-focus glitch left GMod stuck in the
    /// background with the mouse grabbed. Uses the forced set, so it wins against the foreground
    /// lock. Returns false off-Windows or when no game window is found.
    /// </summary>
    public bool FocusGame()
        => OperatingSystem.IsWindows() && FocusGameCore();

    [SupportedOSPlatform("windows")]
    private static bool FocusGameCore()
    {
        var target = FindGameWindow();
        if (target == IntPtr.Zero) return false;
        SetForegroundForced(target);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool DemoteFromForegroundCore(IntPtr userWindow)
    {
        if (userWindow == IntPtr.Zero) return false;
        var target = FindGameWindow();
        if (target == IntPtr.Zero) return false;
        if (Native.GetForegroundWindow() != target) return false;
        // Only act when GMod actually holds the foreground; restore the user's window. The
        // forced set is essential here — a plain call is blocked by the foreground lock during
        // GMod's startup grab (one forced restore sticks where dozens of plain calls didn't).
        SetForegroundForced(userWindow);
        return true;
    }

    // Force `target` to the foreground, beating Windows' foreground lock by briefly attaching
    // our input queue to the *current* foreground window's thread for the call. A plain
    // SetForegroundWindow from this background host is silently dropped whenever another process
    // holds/asserts the foreground — GMod grabbing it at startup, OR a window the user is
    // actively clicking — which is exactly when both the background watcher and the stuck-focus
    // flicker need it. With the attach the call takes effect (it may even still report false).
    [SupportedOSPlatform("windows")]
    private static void SetForegroundForced(IntPtr target)
    {
        var fg = Native.GetForegroundWindow();
        var fgThread = fg == IntPtr.Zero ? 0u : Native.GetWindowThreadProcessId(fg, out _);
        var myThread = Native.GetCurrentThreadId();
        var attached = fgThread != 0 && myThread != fgThread
            && Native.AttachThreadInput(myThread, fgThread, true);
        Native.SetForegroundWindow(target);
        Native.BringWindowToTop(target);
        if (attached) Native.AttachThreadInput(myThread, fgThread, false);
    }

    [SupportedOSPlatform("windows")]
    private static class Native
    {
        public const uint WM_SYSCOMMAND = 0x0112;
        public static readonly IntPtr SC_CLOSE = (IntPtr)0xF060;
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint PM_NOREMOVE = 0x0000;
        public const int VK_MENU = 0x12;
        public const int VK_LMENU = 0xA4;
        public const int VK_RMENU = 0xA5;

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll")]
        public static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint filterMin, uint filterMax, uint removeMsg);

        [DllImport("user32.dll")]
        public static extern bool GetKeyboardState(byte[] keyState);

        [DllImport("user32.dll")]
        public static extern bool SetKeyboardState(byte[] keyState);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
    }
}

/// <summary>
/// The detected game process. <see cref="CommandLine"/> is its real command line read via WMI:
/// null off-Windows, when the game isn't running, or on any WMI failure.
/// </summary>
public sealed record ProcessSnapshot(bool Running, int? Pid, string? Name, TimeSpan? Uptime, string LastArgs, string? CommandLine);

/// <summary>One process running under a game image name. ParentPid and CommandLine are null when WMI is unavailable.</summary>
internal sealed record GameProcessInfo(int Pid, string Name, int? ParentPid, string? CommandLine, bool HasMainWindow);

public sealed record CloseResult(CloseMethod Method, TimeSpan Elapsed);

public enum CloseMethod
{
    NotRunning,
    CleanWindowClose,
    KilledAfterTimeout,
    Killed,
}
