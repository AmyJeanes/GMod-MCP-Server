using GModMcpServer.Host;

namespace GModMcpServer.Tests;

public class GameProcessDetectionTests
{
    private const string Root = @"""D:\SteamLibrary\steamapps\common\GarrysMod\";
    private const string GameArgs = @" ""-game"" ""garrysmod"" ""-novid"" ""-condebug""";
    private const string HelperArgs = " --type=renderer --autoplay-policy=no-user-gesture-required";

    [TestCase("gmod", true)]
    [TestCase("gmod_win64", true)]
    [TestCase("gmod.exe", true)]
    [TestCase("GMOD_WIN64.EXE", true)]
    [TestCase("hl2", false)]
    [TestCase("gmod_win64_helper", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void IsGameProcessName(string? name, bool expected) =>
        Assert.That(GameProcessManager.IsGameProcessName(name), Is.EqualTo(expected));

    [TestCase("gmod")]
    [TestCase("gmod_win64")]
    public void SelectsEngineOverItsCefHelpers(string name)
    {
        var exe = Root + name + @".exe""";
        var candidates = new List<GameProcessInfo>
        {
            new(23984, name, 27628, exe + " --type=utility --utility-sub-type=network.mojom.NetworkService", false),
            new(27628, name, 16584, exe + GameArgs, true),
            new(75068, name, 27628, exe + HelperArgs, false),
            new(59672, name, 27628, exe + HelperArgs, false),
        };

        Assert.That(GameProcessManager.SelectGameProcess(candidates)?.Pid, Is.EqualTo(27628));
    }

    [Test]
    public void SkipsLauncherThatHasHandedOffToWin64()
    {
        // Mid hand-off: gmod.exe is still alive, and the gmod_win64.exe it started has no window yet.
        var candidates = new List<GameProcessInfo>
        {
            new(16584, "gmod", 900, Root + @"gmod.exe""" + GameArgs, false),
            new(27628, "gmod_win64", 16584, Root + @"gmod_win64.exe""" + GameArgs, false),
        };

        var game = GameProcessManager.SelectGameProcess(candidates);
        Assert.That(game?.Pid, Is.EqualTo(27628));
        Assert.That(game?.Name, Is.EqualTo("gmod_win64"));
    }

    [Test]
    public void FallsBackToMainWindowWithoutProcessDetails()
    {
        // WMI unavailable: no command lines or parents, so only the window tells the engine apart.
        var candidates = new List<GameProcessInfo>
        {
            new(1, "gmod_win64", null, null, false),
            new(2, "gmod_win64", null, null, true),
            new(3, "gmod_win64", null, null, false),
        };

        Assert.That(GameProcessManager.SelectGameProcess(candidates)?.Pid, Is.EqualTo(2));
    }

    [Test]
    public void OrphanedHelpersAreNotTheGame()
    {
        var candidates = new List<GameProcessInfo>
        {
            new(75068, "gmod_win64", 27628, Root + @"gmod_win64.exe""" + HelperArgs, false),
        };

        Assert.That(GameProcessManager.SelectGameProcess(candidates), Is.Null);
    }

    [Test]
    public void NoCandidates() =>
        Assert.That(GameProcessManager.SelectGameProcess(new List<GameProcessInfo>()), Is.Null);
}
