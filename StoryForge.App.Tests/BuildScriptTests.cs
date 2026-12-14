using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace StoryForge.App.Tests;

/// <summary>
/// scripts\_common.ps1, build.ps1 and build.cmd: the stable build that bumps the version, publishes
/// into E:\StableVersion and pushes main. They are run in a real pwsh and a real cmd, because the
/// rules worth pinning - which version comes next, which folder may be deleted - live in PowerShell,
/// not in C#. The helpers are dot-sourced the way build.ps1 does it; build.ps1 itself runs in a
/// <see cref="FakeRepo"/>.
/// </summary>
public sealed class BuildScriptTests
{
    private const string PauseLine = "Press any key to continue";

    [Theory]
    [InlineData("1.2.2.8", "build", "1.2.2.9")]
    [InlineData("1.2.2", "build", "1.2.2.1")]
    [InlineData("1.2.2.8", "patch", "1.2.3")]
    [InlineData("1.2.2.8", "minor", "1.3.0")]
    [InlineData("1.2.2.8", "major", "2.0.0")]
    public void TheNextVersion_ZeroesEverythingRightOfThePart(string current, string part, string next)
    {
        var result = Pwsh.RunCommon($"Get-NextVersion '{current}' '{part}'");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(next, result.Output.Trim());
    }

    [Fact]
    public void TheVersionWriteBack_ChangesTheNumberAndNothingElse()
    {
        using var temp = new TempFolder();
        var props = Path.Combine(temp.Path, "Directory.Build.props");
        var before = "<Project>\r\n  <!-- 1.0.0 in a comment -->\r\n  <PropertyGroup>\n    <Version>1.2.2.8</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n";
        File.WriteAllBytes(props, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(before)]);

        var result = Pwsh.RunCommon($"$script:PropsPath = '{props}'; Set-PropsVersion '1.2.2.9'");

        Assert.Equal(0, result.ExitCode);
        var expected = before.Replace("<Version>1.2.2.8</Version>", "<Version>1.2.2.9</Version>");
        Assert.Equal([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(expected)], File.ReadAllBytes(props));
    }

    [Theory]
    [InlineData(@"root\StoryForgeX-1.2.2.8", true)]
    [InlineData(@"root", false)]
    [InlineData(@"rootOld\StoryForgeX", false)]
    [InlineData(@"builds\StoryForgeX", false)]
    public void APathIsUnderARoot_OnlyBelowAFolderBoundary(string path, bool under)
    {
        // In a folder of the test's own: the check opens the folders it is asked about, and the real
        // E:\StableVersion is not this test's to open.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        Directory.CreateDirectory(Path.Combine(temp.Path, "rootOld"));

        var result = Pwsh.RunCommon($"Test-PathUnder '{Path.Combine(temp.Path, path)}' '{root}'");

        Assert.Equal(under.ToString(), result.Output.Trim(), ignoreCase: true);
    }

    [Theory]
    [InlineData(@"alias\StoryForgeX-1.2.2.9", true)]
    [InlineData(@"alias", true)]
    [InlineData(@"root\StoryForgeX-1.2.2.9", true)]
    [InlineData(@"rootOld\StoryForgeX-1.2.2.9", false)]
    public void APathThroughAnAliasOfTheRoot_IsStillUnderTheRoot(string path, bool under)
    {
        // E:\STABLE~1\..., a junction or a subst drive leads into E:\StableVersion without matching
        // it as a string. The folder asked about does not exist yet - a new one-off build's target.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{Path.Combine(temp.Path, "alias")}' -Target '{root}' | Out-Null; " +
            $"Test-PathUnder '{Path.Combine(temp.Path, path)}' '{root}' -OrEqual");

        Assert.Equal(under.ToString(), result.Output.Trim(), ignoreCase: true);
    }

    [Fact]
    public void OnlyAFolderWithOurMarker_IsOurs()
    {
        using var temp = new TempFolder();
        var ours = Directory.CreateDirectory(Path.Combine(temp.Path, "ours")).FullName;
        var foreign = Directory.CreateDirectory(Path.Combine(temp.Path, "foreign")).FullName;
        var unmarked = Directory.CreateDirectory(Path.Combine(temp.Path, "unmarked")).FullName;
        File.WriteAllText(Path.Combine(foreign, "storyforgex-install.json"), """{ "app": "CodeSwitchX" }""");
        File.WriteAllText(Path.Combine(unmarked, "keep.txt"), "x");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{ours}' '1.2.2.9'; " +
            $"(Test-OurInstall '{ours}'), (Test-OurInstall '{foreign}'), (Test-OurInstall '{unmarked}') -join ','");

        Assert.Equal("True,False,False", result.Output.Trim());
    }

    [Theory]
    [InlineData("0123456")]
    [InlineData("1234567")]
    [InlineData("f31a120")]
    [InlineData("")]
    public void AOneOffStamp_IsNeverANumericPrereleaseIdentifier(string commit)
    {
        // NuGet's restore rejects a SemVer prerelease identifier that is all digits with a leading
        // zero: -p:Version=1.2.2.8-oneoff.0123456 fails with MSB4181, about 1 commit in 270. The
        // rule itself is checked, not the spelling: every dot-separated part after the dash is a
        // number without a leading zero, or has a letter or a dash in it.
        var result = Pwsh.RunCommon($"Get-OneOffVersion '1.2.2.8' '{commit}'");

        var stamp = result.Output.Trim();
        Assert.StartsWith("1.2.2.8-oneoff.", stamp);
        Assert.EndsWith(commit, stamp);
        Assert.All(
            stamp[(stamp.IndexOf('-') + 1)..].Split('.'),
            identifier => Assert.Matches(@"^(0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)$", identifier));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(128, 1)]
    public void AFailingGitStatus_IsNotACleanTree(int statusExitCode, int expectedExitCode)
    {
        // A corrupt index or a safe.directory refusal makes git status print nothing to stdout and
        // exit non-zero. Empty output on its own reads as "no changes", so the exit code has to be
        // what decides.
        var fakeGit =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) " +
            "$global:LASTEXITCODE = 0; " +
            "switch ($Arguments[0]) { 'rev-parse' { 'main' } " +
            $"'status' {{ $global:LASTEXITCODE = {statusExitCode} }} " +
            "'rev-list' { \"0`t0\" } } }";

        var result = Pwsh.RunCommon($"{fakeGit}; Assert-ReleaseReady");

        Assert.Equal(expectedExitCode, result.ExitCode);
        if (expectedExitCode != 0)
        {
            Assert.Contains("git status failed", result.Output);
        }
    }

    [Theory]
    [InlineData("chore: bump version to 1.2.2.9", "'Directory.Build.props'", true)]
    [InlineData("chore: bump version to 1.2.2.9", "'Directory.Build.props', 'src/Program.cs'", false)]
    [InlineData("feat: something else", "'Directory.Build.props'", false)]
    public void AnUnpushedBump_IsToBePushed_NotResetAway(string subject, string files, bool isTheBump)
    {
        // After a rejected push the bump commit is the one commit main is ahead by. Its build is
        // already installed, so "reset --hard origin/main" - right for any other stray commit - is
        // the advice that hands the same version number out twice.
        var fakeGit =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) " +
            "$global:LASTEXITCODE = 0; " +
            "switch ($Arguments[0]) { 'rev-parse' { 'main' } 'rev-list' { \"1`t0\" } " +
            $"'log' {{ 'abc1234 {subject}' }} 'show' {{ {files} }} }} }}";

        var result = Pwsh.RunCommon($"{fakeGit}; Assert-ReleaseReady");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(isTheBump, result.Output.Contains("was never pushed"));
        Assert.Equal(!isTheBump, result.Output.Contains("reset --hard"));
    }

    [Fact]
    public void AnUnpushedBump_WithOtherCommitsBesideIt_IsStillKept()
    {
        // The push was rejected, and one more commit was made on main before the next run. A plain
        // "reset --hard origin/main" would take the bump away together with that commit.
        var fakeGit =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) " +
            "$global:LASTEXITCODE = 0; " +
            "switch ($Arguments[0]) { 'rev-parse' { 'main' } 'rev-list' { \"2`t0\" } " +
            "'log' { 'def5678 fix: one more thing'; 'abc1234 chore: bump version to 1.2.2.9' } " +
            "'show' { 'Directory.Build.props' } } }";

        var result = Pwsh.RunCommon($"{fakeGit}; Assert-ReleaseReady");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("other commits sit beside it", result.Output);
        Assert.Contains("git cherry-pick abc1234", result.Output);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void AFinishedStableFolder_IsNeverRepublishedOver(bool complete, int expectedExitCode)
    {
        // The junction and the Start Menu shortcut move to the new folder before the bump is
        // committed and pushed. A bump that is then lost hands out the same number again - and its
        // folder is then the one the shortcut opens, possibly running.
        // A folder an interrupted publish left half-done was never made current, so it may go.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "StoryForgeX-1.2.2.9");
        var marker = complete ? "-Complete" : "";

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '1.2.2.9' {marker}; Set-Content '{Path.Combine(folder, "StoryForge.App.exe")}' 'x'; " +
            $"Assert-StableTargetFree '{folder}' '1.2.2.9' '1.2.2.8'");

        Assert.Equal(expectedExitCode, result.ExitCode);
        if (complete)
        {
            Assert.Contains("already published", result.Output);
        }
    }

    [Fact]
    public void TheFolderTheCurrentLinkPointsAt_IsNeverRepublishedOver_WhateverItsMarkerSays()
    {
        // The link moves first and the marker is written second. A run that dies between the two
        // leaves the live folder without its finished mark; the link itself still says it is live.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "StoryForgeX-1.2.2.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '1.2.2.9'; Set-Content '{Path.Combine(folder, "StoryForge.App.exe")}' 'x'; " +
            $"New-Item -ItemType Junction -Path '{Path.Combine(temp.Path, "StoryForgeX")}' -Target '{folder}' | Out-Null; " +
            $"Assert-StableTargetFree '{folder}' '1.2.2.9' '1.2.2.8'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("already published", result.Output);
    }

    [Theory]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    [InlineData("\"false\"", 0)]
    public void OnlyARealTrue_MarksAFolderFinished(string completeJson, int expectedExitCode)
    {
        // A marker edited by hand to "complete": "false" is a non-empty string, which a plain
        // [bool] cast reads as true.
        using var temp = new TempFolder();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "StoryForgeX-1.2.2.9")).FullName;
        File.WriteAllText(
            Path.Combine(folder, "storyforgex-install.json"),
            $$"""{ "app": "StoryForgeX", "version": "1.2.2.9", "complete": {{completeJson}} }""");
        File.WriteAllText(Path.Combine(folder, "StoryForge.App.exe"), "x");

        var result = Pwsh.RunCommon($"Assert-StableTargetFree '{folder}' '1.2.2.9' '1.2.2.8'");

        Assert.Equal(expectedExitCode, result.ExitCode);
    }

    [Theory]
    [InlineData("1.2.2.8", false)]
    [InlineData("1.2.2.8-oneoff.gf31a120", true)]
    public void AOneOffBuild_OnlyReusesAOneOffFolder(string markedVersion, bool reusable)
    {
        // A second line behind the path check: a stable release is never a one-off's folder.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "StoryForgeX-test");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '{markedVersion}' -Complete; Test-OurInstall '{folder}' -OneOff");

        Assert.Equal(reusable.ToString(), result.Output.Trim(), ignoreCase: true);
    }

    [Theory]
    [InlineData(@"\\localhost\")]
    [InlineData(@"\\127.0.0.1\")]
    [InlineData(@"\\?\UNC\localhost\")]
    public void APathThroughAShareToThisPc_IsStillUnderTheRoot(string server)
    {
        // \\localhost\E$\StableVersion\... is E:\StableVersion\..., but Windows keeps a share path a
        // share path, so no spelling of it ever starts with the root. Which folder it is decides.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        Directory.CreateDirectory(Path.Combine(temp.Path, "rootOld"));
        var share = server + temp.Path[0] + "$" + temp.Path[2..];
        if (!Directory.Exists(share))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"Test-PathUnder '{share}\\root\\StoryForgeX-1.2.2.9' '{root}' -OrEqual; " +
            $"Test-PathUnder '{share}\\root' '{root}' -OrEqual; " +
            $"Test-PathUnder '{share}\\root' '{root}'; " +
            $"Test-PathUnder '{share}\\rootOld\\StoryForgeX-1.2.2.9' '{root}' -OrEqual");

        Assert.Equal(["True", "True", "False", "False"], Lines(result.Output));
    }

    [Fact]
    public void TheFolderTheCurrentLinkPointsAt_IsCurrent_HoweverTheLinkSpellsIt()
    {
        // A link remade by hand through another spelling of the root still points at the same
        // folder. "alias" stands in for E:\STABLE~1 or a subst drive.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.9")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.8")).FullName;
        var alias = Path.Combine(temp.Path, "alias");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{alias}' -Target '{root}' | Out-Null; " +
            $"New-Item -ItemType Junction -Path '{Path.Combine(root, "StoryForgeX")}' -Target '{alias}\\StoryForgeX-1.2.2.9' | Out-Null; " +
            $"Test-InstallCurrent '{folder}'; Test-InstallCurrent '{other}'");

        Assert.Equal(["True", "False"], Lines(result.Output));
    }

    [Fact]
    public void ARunningApp_IsFoundByItsRealFolder_HoweverItWasStarted()
    {
        // The real lookup, with a stand-in that keeps running: a copy of ping.exe under the app's
        // name. It is started through the current link, the way the Start Menu starts StoryForgeX, and
        // Windows then reports the link's path - not the version folder's - as where it runs from.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.9")).FullName;
        var neighbour = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.8")).FullName;
        var link = Path.Combine(root, "StoryForgeX");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(folder, "StoryForge.App.exe"));
        Assert.Equal(0, Pwsh.Run($"New-Item -ItemType Junction -Path '{link}' -Target '{folder}' | Out-Null").ExitCode);

        var start = new ProcessStartInfo(Path.Combine(link, "StoryForge.App.exe"), "-n 120 127.0.0.1")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var app = Process.Start(start)!;
        try
        {
            var result = Pwsh.RunCommon(
                $"(Get-AppProcess '{folder}').ProcessId; 'by folder'; " +
                $"(Get-AppProcess -AnyVersion -InstallRoot '{root}').ProcessId; 'by root'; " +
                $"(Get-AppProcess '{neighbour}').ProcessId; 'neighbour'; " +
                $"(Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId; 'other root'");

            Assert.Equal(
                [app.Id.ToString(), "by folder", app.Id.ToString(), "by root", "neighbour", "other root"],
                Lines(result.Output));
        }
        finally
        {
            app.Kill();
            app.WaitForExit();
        }
    }

    [Fact]
    public void ACleanThatStopsHalfWay_LeavesTheMarker_AlsoThroughAShortPath()
    {
        // C:\Users\LITTLE~1\... is what %TEMP% looks like for a user name with a space in it. The
        // folder listing writes that name out long, so a marker looked for by its full path is never
        // found, and goes with everything else.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "a long folder name", "StoryForgeX-1.2.2.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '1.2.2.9'; " +
            $"Set-Content '{folder}\\free.dll' x; Set-Content '{folder}\\zz-held.dll' x; " +
            $"$short = (New-Object -ComObject Scripting.FileSystemObject).GetFolder('{folder}').ShortPath; " +
            $"if ($short -ieq '{folder}') {{ 'no short names here'; return }}; " +
            $"$held = [IO.File]::Open('{folder}\\zz-held.dll', 'Open', 'Read', 'None'); " +
            $"try {{ Remove-InstallFolder $short; 'cleaned' }} catch {{ 'stopped' }} finally {{ $held.Dispose() }}");

        if (result.Output.Trim() == "no short names here")
        {
            return; // The volume keeps no 8.3 names, so there is no short spelling to pass.
        }

        Assert.Equal("stopped", result.Output.Trim());
        Assert.True(File.Exists(Path.Combine(folder, "storyforgex-install.json")));
        Assert.False(File.Exists(Path.Combine(folder, "free.dll")));
    }

    [Fact]
    public void ACleanThatStopsHalfWay_LeavesTheMarker()
    {
        // The marker is what lets the next run clean the folder. A plain recursive delete can take it
        // before it stops at a file somebody holds open - leaving a folder every later run refuses to
        // publish into and refuses to clean.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "StoryForgeX-1.2.2.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '1.2.2.9'; " +
            $"Set-Content '{folder}\\free.dll' x; Set-Content '{folder}\\zz-held.dll' x; " +
            $"$held = [IO.File]::Open('{folder}\\zz-held.dll', 'Open', 'Read', 'None'); " +
            $"try {{ Remove-InstallFolder '{folder}'; 'cleaned' }} catch {{ 'stopped' }} finally {{ $held.Dispose() }}");

        Assert.Equal("stopped", result.Output.Trim());
        Assert.True(File.Exists(Path.Combine(folder, "storyforgex-install.json")));
        Assert.False(File.Exists(Path.Combine(folder, "free.dll")));
    }

    [Fact]
    public void TheStableBuild_HasNoRootOfItsOwnToPointElsewhere()
    {
        // publish-bump.ps1 treated an output root outside E:\StableVersion as a one-off build. Here a
        // different -InstallRoot would still bump, commit and push main and repoint the real Start
        // Menu shortcut - a trap for that habit. -InstallDir is the one way to build somewhere else.
        var buildScript = Path.Combine(Pwsh.ScriptsFolder, "build.ps1");

        var result = Pwsh.Run($"(Get-Command '{buildScript}').Parameters.Keys -join ','");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("InstallDir", result.Output.Split(','));
        Assert.DoesNotContain("InstallRoot", result.Output.Trim().Split(','));
    }

    [Fact]
    public void AStableBuild_BumpsPublishesAndMarksTheFolderFinished()
    {
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build();

        Assert.True(result.ExitCode == 0, result.Output);
        var folder = repo.VersionFolder("1.2.2.9");
        Assert.Equal("1.2.2.9", repo.Version);
        Assert.True(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal(folder, repo.CurrentLinkTarget);
        Assert.Contains("shortcut " + repo.CurrentLink, repo.Calls);
        Assert.Contains("Start it from the Start Menu", result.Output);
        Assert.Contains("git push --quiet origin main", repo.Calls);
        Assert.Equal(
            ["dotnet build StoryForgeX.slnx", "dotnet test StoryForgeX.slnx", "dotnet publish StoryForge.App.csproj"],
            repo.Calls.Where(call => call.StartsWith("dotnet ")));
    }

    [Fact]
    public void AReRunAfterALostBump_LeavesTheInstalledVersionAlone()
    {
        // The whole chain of the bug: the build is published and made current, the push is rejected,
        // and a reset to origin takes the bump commit away. The next run computes the same number.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = repo.VersionFolder("1.2.2.9");
        var rejected = repo.Build(before: "$env:FAKE_PUSH_FAILS = '1'");
        Assert.Contains("the push was rejected", rejected.Output);
        repo.Version = "1.2.2.8";

        var result = repo.Build();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("1.2.2.9 is already published", result.Output);
        Assert.True(File.Exists(Path.Combine(folder, "StoryForge.App.exe")));
        Assert.Equal("1.2.2.8", repo.Version);
    }

    [Fact]
    public void AFolderThatNeverBecameCurrent_IsRebuiltByTheNextRun()
    {
        // Published, but the link could not be made: the folder was never used and the version never
        // bumped. Marked finished at that point, every later run would refuse it for good.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = repo.VersionFolder("1.2.2.9");
        var failed = repo.Build(before: "$env:FAKE_LINK_FAILS = '1'");
        Assert.Contains("the junction could not be made", failed.Output);
        Assert.False(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal("1.2.2.8", repo.Version);

        var result = repo.Build();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal("1.2.2.9", repo.Version);
    }

    [Fact]
    public void AVersionWhoseFolderWasDeletedByHand_IsBuiltAgain()
    {
        // The link outlives the folder it names. It made the version look installed, so every later build of
        // it was refused while the Start Menu entry opened nothing.
        using var repo = new FakeRepo("1.2.2.9");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var folder = repo.VersionFolder("1.2.2.9");
        Directory.Delete(folder, recursive: true);
        repo.Version = "1.2.2.8";

        var result = repo.Build();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(folder, "StoryForge.App.exe")));
        Assert.True(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal(folder, repo.CurrentLinkTarget);
    }

    [Fact]
    public void ARebuildOfADeletedVersionThatStopsHalfWay_DoesNotCountAsInstalled()
    {
        // With the dead link left in place, it would name the half-built folder, and the next run would
        // call that one "already published".
        using var repo = new FakeRepo("1.2.2.9");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var folder = repo.VersionFolder("1.2.2.9");
        Directory.Delete(folder, recursive: true);
        repo.Version = "1.2.2.8";
        var broken = repo.Build(before: "$env:FAKE_PUBLISH_FAILS = '1'");
        Assert.Equal(1, broken.ExitCode);
        Assert.True(File.Exists(Path.Combine(folder, "StoryForge.App.exe")), "the publish got that far");
        Assert.Null(repo.CurrentLinkTarget);

        var result = repo.Build();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(folder, repo.CurrentLinkTarget);
        Assert.True(FakeRepo.IsMarkedComplete(folder));
    }

    [Fact]
    public void ADeadLinkThatCannotBeRemoved_IsNamed()
    {
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        Directory.Delete(repo.VersionFolder("1.2.2.8"), recursive: true);

        var result = repo.Build("-NoBump", before: "$env:FAKE_LINK_STAYS = '1'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"Could not remove the link {repo.CurrentLink}", result.Output);
        Assert.Contains("build.cmd -NoBump", result.Output);
    }

    [Fact]
    public void ABuildWithoutABump_CommitsAndPushesNothing()
    {
        // The second PC (#96): the version is there in the repository, but not on this disk.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump");

        Assert.True(result.ExitCode == 0, result.Output);
        var folder = repo.VersionFolder("1.2.2.8");
        Assert.Equal("1.2.2.8", repo.Version);
        Assert.True(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal(folder, repo.CurrentLinkTarget);
        Assert.Contains("dotnet test StoryForgeX.slnx", repo.Calls);
        Assert.Contains("published with -p:Version=1.2.2.8", repo.Calls);
        Assert.Contains("shortcut " + repo.CurrentLink, repo.Calls);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("git commit") || call.StartsWith("git push"));
        Assert.DoesNotContain("git tag", result.Output);
    }

    [Fact]
    public void ABuildWithoutABump_GoesBesideAnInstalledVersion_NeverOverIt()
    {
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var kept = Path.Combine(repo.VersionFolder("1.2.2.8"), "kept.txt");
        File.WriteAllText(kept, "x");

        var second = repo.Build("-NoBump");
        var third = repo.Build("-NoBump");

        Assert.True(second.ExitCode == 0, second.Output);
        Assert.True(third.ExitCode == 0, third.Output);
        Assert.True(File.Exists(kept));
        Assert.True(FakeRepo.IsMarkedComplete(repo.VersionFolder("1.2.2.8-2")));
        Assert.Contains("\"version\": \"1.2.2.8\"", File.ReadAllText(Path.Combine(repo.VersionFolder("1.2.2.8-2"), "storyforgex-install.json")));
        Assert.Equal(repo.VersionFolder("1.2.2.8-3"), repo.CurrentLinkTarget);
        Assert.Equal("1.2.2.8", repo.Version);
    }

    [Fact]
    public void AVersionTheLinkPointsAt_IsTaken_WhateverItsMarkerSays()
    {
        // A run that died between moving the link and marking the folder: the live version without its mark.
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        File.WriteAllText(
            Path.Combine(repo.VersionFolder("1.2.2.8"), "storyforgex-install.json"),
            """{ "app": "StoryForgeX", "version": "1.2.2.8", "complete": false }""");

        var result = repo.Build("-NoBump");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(repo.VersionFolder("1.2.2.8-2"), repo.CurrentLinkTarget);
    }

    [Fact]
    public void AVersionThatWasCurrent_IsNotCleaned_WhenItsMarkerNeverSaidFinished()
    {
        // The run that made it current died before the marker was written. The link says it is installed, until the next
        // build moves the link on; the one after that took the folder for a half-built one.
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var first = repo.VersionFolder("1.2.2.8");
        var marker = Path.Combine(first, "storyforgex-install.json");
        File.WriteAllText(marker, Regex.Replace(File.ReadAllText(marker), "\"complete\":\\s*true", "\"complete\": false").Replace("abc1234", "def5678"));
        Assert.False(FakeRepo.IsMarkedComplete(first));
        File.WriteAllText(Path.Combine(first, "kept.txt"), "x");

        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var result = repo.Build("-NoBump");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(first, "kept.txt")));
        Assert.True(FakeRepo.IsMarkedComplete(first));
        // The rest of the marker stays: CodeSwitchX's Yard compares by its commit.
        Assert.Contains("def5678", File.ReadAllText(marker));
        Assert.Equal(repo.VersionFolder("1.2.2.8-3"), repo.CurrentLinkTarget);
    }

    [Fact]
    public void AMarkerThatCannotBeFinished_StopsTheBuildBeforeTheLinkMoves()
    {
        // Gone on from here, the version that was current would lose the one sign that it is installed.
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        var first = repo.VersionFolder("1.2.2.8");
        var marker = Path.Combine(first, "storyforgex-install.json");
        File.WriteAllText(marker, """{ "app": "StoryForgeX", "version": "1.2.2.8", "complete": false }""");
        File.SetAttributes(marker, FileAttributes.ReadOnly);
        try
        {
            var result = repo.Build("-NoBump");

            Assert.Equal(1, result.ExitCode);
            Assert.Contains($"as finished in {marker} - ", result.Output);
            Assert.Contains(Lines(result.Output), line => line.EndsWith(@":  .\scripts\build.cmd -NoBump"));
            Assert.Equal(first, repo.CurrentLinkTarget);
        }
        finally
        {
            File.SetAttributes(marker, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ABuildOnAPcWithoutPwsh_StopsBeforeItBuilds_UnlessTheTestsAreLeftOut()
    {
        // build.cmd falls back to Windows PowerShell, but these tests start pwsh: on a fresh PC every build ended
        // at "The test run failed", minutes later.
        using var repo = new FakeRepo("1.2.2.8");

        var stopped = repo.Build("-NoBump", before: "$env:FAKE_NO_PWSH = '1'");
        var untested = repo.Build("-NoBump -SkipTests", before: "$env:FAKE_NO_PWSH = '1'");

        Assert.Equal(1, stopped.ExitCode);
        Assert.Contains("winget install --id Microsoft.PowerShell", stopped.Output);
        Assert.Contains(Lines(stopped.Output), line => line.EndsWith(@":  .\scripts\build.cmd -NoBump"));
        Assert.Contains(Lines(stopped.Output), line => line.EndsWith(@":  .\scripts\build.cmd -NoBump -SkipTests"));
        Assert.True(untested.ExitCode == 0, untested.Output);
        Assert.Single(repo.Calls, call => call.StartsWith("dotnet build"));
    }

    [Fact]
    public void ABuildWithoutABump_UsesTheFolderAnInterruptedOneLeft()
    {
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(1, repo.Build("-NoBump", before: "$env:FAKE_PUBLISH_FAILS = '1'").ExitCode);

        var result = repo.Build("-NoBump");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(repo.VersionFolder("1.2.2.8"), repo.CurrentLinkTarget);
        Assert.False(Directory.Exists(repo.VersionFolder("1.2.2.8-2")));
    }

    [Fact]
    public void ABuildWithoutABump_LeavesAFolderAlone_ThatIsNotItsOwnOrIsInUse()
    {
        using var repo = new FakeRepo("1.2.2.8");
        var foreign = Directory.CreateDirectory(repo.VersionFolder("1.2.2.8")).FullName;
        File.WriteAllText(Path.Combine(foreign, "notes.txt"), "x");
        var used = Directory.CreateDirectory(repo.VersionFolder("1.2.2.8-2")).FullName;
        File.WriteAllText(Path.Combine(used, "storyforgex-install.json"), """{ "app": "StoryForgeX", "version": "1.2.2.8", "complete": false }""");
        var exe = Path.Combine(used, "StoryForge.App.exe");
        File.WriteAllText(exe, "x");

        var result = repo.Build("-NoBump", before: $"$env:FAKE_RUNNING_FROM = '{exe}'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(foreign, "notes.txt")));
        Assert.True(File.Exists(exe));
        Assert.Equal(repo.VersionFolder("1.2.2.8-3"), repo.CurrentLinkTarget);
    }

    [Theory]
    [InlineData("-NoBump", "1.2.2.8", "$env:FAKE_NO_JUNCTION_TO = '<folder>'", false)]
    [InlineData("-Part minor", "1.3.0", "$env:FAKE_NO_JUNCTION_TO = '<folder>'", true)]
    [InlineData("-NoBump -SkipTests", "1.2.2.8", "$env:FAKE_BEHIND = '1'", false)]
    [InlineData("-NoBump -NoShortcut", "1.2.2.8", "$env:FAKE_FETCH_FAILS = '1'", false)]
    [InlineData("-NoBump", "1.2.2.8", "$env:FAKE_BRANCH = 'feature/x'", false)]
    [InlineData("-NoBump", "1.2.2.8", "$env:FAKE_DIRTY = '1'", false)]
    public void ABuildThatStopped_NamesTheCommandThatRunsTheSameBuildAgain(string arguments, string version, string failure, bool bumps)
    {
        // Run without its switch, the build that was to keep the version would raise it and push it.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build(arguments, before: failure.Replace("<folder>", repo.VersionFolder(version)));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(Lines(result.Output), line => line.EndsWith($@":  .\scripts\build.cmd {arguments}"));
        Assert.Equal(bumps, result.Output.Contains("the version is not bumped"));
        Assert.Equal("1.2.2.8", repo.Version);
    }

    [Theory]
    [InlineData(@"C:\it's (a) test\", "\"C:\\it's (a) test\"")]
    [InlineData(@"C:\it's $HOME", @"'C:\it''s $HOME'")]
    [InlineData(@"D:\", @"D:\")]
    public void AFolderInAPrintedCommand_IsQuotedForBothPrompts(string folder, string argument)
    {
        // A Command Prompt does not take single quotes off, and PowerShell changes a $ inside double ones.
        var result = Pwsh.RunCommon($"Format-PathArgument '{folder.Replace("'", "''")}'");

        Assert.Equal([argument], Lines(result.Output));
    }

    [Fact]
    public void TheBackslashAtTheEndOfAFolder_DoesNotReachDotnet()
    {
        // Windows PowerShell hands "C:\a b\" over with the closing quote as part of the name.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Path.Combine(repo.Outside, "a test");

        var result = repo.Build($"-InstallDir '{folder}\\'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains($"published into {folder}", repo.Calls);
    }

    [Fact]
    public void AOneOffBuildThatStopped_NamesItsFolderInTheCommandToRunAgain()
    {
        // Without its folder the same line would make a stable build. The folder is given with a backslash at its end.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Path.Combine(repo.Outside, "it's a (test)");

        var result = repo.Build(
            $"-InstallDir '{folder.Replace("'", "''")}\\' -Clean",
            before: $"$env:FAKE_RUNNING_FROM = '{Path.Combine(folder, "StoryForge.App.exe").Replace("'", "''")}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(Lines(result.Output), line => line.EndsWith($@":  .\scripts\build.cmd -InstallDir ""{folder}"" -Clean"));

        // The line as it is printed, typed into the PowerShell every PC has and then into a Command Prompt: it goes
        // through build.cmd with every switch.
        var command = Lines(result.Output).Single(line => line.EndsWith("-Clean")).Split(":  ")[^1];
        var again = repo.TypedIntoWindowsPowerShell(command);

        Assert.True(again.ExitCode == 0, again.Output);
        Assert.True(File.Exists(Path.Combine(folder, "StoryForge.App.exe")));
        Assert.Contains($"Cleaning {folder}", repo.TypedIntoCommandPrompt(command).Output);
        Assert.Equal("1.2.2.8", repo.Version);
    }

    [Theory]
    [InlineData("-NoBump -Part build", "-NoBump and -Part do not go together")]
    [InlineData("-InstallDir ''", "-InstallDir is empty")]
    [InlineData("-InstallDir ' '", "-InstallDir is empty")]
    [InlineData("-InstallDir '<outside>\\a b\" -Clean'", "-InstallDir holds a quote")]
    public void SwitchesThatCannotBeMeant_StopBeforeAnythingIsBuilt(string arguments, string message)
    {
        // -InstallDir $env:TEST_DIR with the variable unset passes an empty string. Read as "no folder
        // given", that is a full release: bump, publish, Start Menu, push.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build(arguments.Replace("<outside>", repo.Outside));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(message, result.Output);
        Assert.Empty(repo.Calls);
        Assert.Equal("1.2.2.8", repo.Version);
        Assert.Empty(Directory.GetFileSystemEntries(repo.Root));
    }

    [Fact]
    public void TheStableRoot_IsTheOneTheEnvironmentVariableNames()
    {
        // A PC without E: (#96). Every check goes by the same folder.
        using var repo = new FakeRepo("1.2.2.8");
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;
        var saved = repo.SavedRoot(elsewhere);

        var result = repo.Build("-NoBump", before: saved);
        var oneOff = repo.Build($"-InstallDir '{Path.Combine(elsewhere, "test")}'", before: saved);
        var inTheBuiltInRoot = repo.Build($"-InstallDir '{repo.VersionFolder("9.9.9")}'", before: saved);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(elsewhere, "StoryForgeX-1.2.2.8", "StoryForge.App.exe")));
        Assert.Equal(Path.Combine(elsewhere, "StoryForgeX-1.2.2.8"), new DirectoryInfo(Path.Combine(elsewhere, "StoryForgeX")).LinkTarget);
        Assert.Empty(Directory.GetFileSystemEntries(repo.Root));
        Assert.Equal(1, oneOff.ExitCode);
        Assert.Contains($"must be outside the stable root ({elsewhere})", oneOff.Output);
        // The built-in root too: the versions built before the variable was set are still in it.
        Assert.Equal(1, inTheBuiltInRoot.ExitCode);
        Assert.Contains($"must be outside the stable root ({repo.Root})", inTheBuiltInRoot.Output);
    }

    [Fact]
    public void AProcessCopyOfTheVariable_IsNotTheSetting()
    {
        // A terminal that was open before the folder was changed or taken away still has the old one. The build
        // would go there, and CodeSwitchX's Yard look elsewhere.
        var name = "SFX_TEST_" + Guid.NewGuid().ToString("N");

        var result = Pwsh.RunCommon($"$env:{name} = 'D:\\Old'; Get-StableRoot '{name}' 'E:\\Default'");

        Assert.Equal([@"E:\Default"], Lines(result.Output));
    }

    [Theory]
    [InlineData("  ", @"E:\Default")]
    [InlineData(@" D:\Mine ", @"D:\Mine")]
    public void ABlankEnvironmentVariable_MeansTheDefaultRoot(string saved, string root)
    {
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.RunCommon($"Get-StableRoot '{repo.RootVariable}' 'E:\\Default'", before: repo.SavedRoot(saved));

        Assert.Equal([root], Lines(result.Output));
    }

    [Fact]
    public void AStableRootInsideTheRepo_IsRefusedByItsOwnName()
    {
        using var repo = new FakeRepo("1.2.2.8");
        var inside = Path.Combine(repo.Repo, "stable");

        var result = repo.Build("-NoBump", before: repo.SavedRoot(inside));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("which is inside the repo", result.Output);
        Assert.DoesNotContain("-InstallDir", result.Output);
        Assert.False(Directory.Exists(inside));
    }

    [Fact]
    public void AStableRootThatCannotHoldTheCurrentLink_StopsBeforeTheBuild()
    {
        // A network share or an exFAT drive: the build would build, test and publish and only then fail, every time.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump", before: $"$env:FAKE_NO_JUNCTION_TO = '{repo.Root}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("no folder link can be made there", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
        Assert.Empty(Directory.GetFileSystemEntries(repo.Root));
    }

    [Fact]
    public void AStableRootWithACloneInTheLinksPlace_IsRefused()
    {
        // With a root such as D:\Repos a clone of this repo has the link's name. The build would be made and never
        // be opened: no link, and the Yard looks for the stable version through it.
        using var repo = new FakeRepo("1.2.2.8");
        var clone = Directory.CreateDirectory(repo.CurrentLink).FullName;
        File.WriteAllText(Path.Combine(clone, "README.md"), "x");

        var result = repo.Build("-NoBump");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not the link to the newest version", result.Output);
        Assert.Contains("Settings > Yard", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
        Assert.True(File.Exists(Path.Combine(clone, "README.md")));
        Assert.Equal([clone], Directory.GetFileSystemEntries(repo.Root));
    }

    [Theory]
    [InlineData("StoryForgeX", false)]
    [InlineData("StoryForgeX-1.2.2.8", false)]
    [InlineData(@"StoryForgeX-1.2.2.8\sub\deeper", false)]
    [InlineData("OtherApp-1.0.0", false)]
    [InlineData("", true)]
    public void AStableRootInAnInstalledVersion_IsRefused_TheFolderAboveIsNot(string under, bool allowed)
    {
        // E:\StableVersion\StoryForgeX is easily set where E:\StableVersion was meant: the builds would lie inside an old
        // version's folder, and go with it when it is deleted.
        using var repo = new FakeRepo("1.2.2.8");
        var root = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;
        var version = Marked(Path.Combine(root, "StoryForgeX-1.2.2.8"), "1.2.2.8");
        var other = Directory.CreateDirectory(Path.Combine(root, "OtherApp-1.0.0")).FullName;
        File.WriteAllText(Path.Combine(other, "otherapp-install.json"), """{ "app": "OtherApp", "installedAt": "2026-01-01 10:00:00" }""");
        var chosen = under.Length == 0 ? root : Path.Combine(root, under);

        var result = repo.Build(
            "-NoBump",
            before: $"New-Item -ItemType Junction -Path '{Path.Combine(root, "StoryForgeX")}' -Target '{version}' | Out-Null; {repo.SavedRoot(chosen)}");

        if (allowed)
        {
            Assert.True(result.ExitCode == 0, result.Output);
            return;
        }

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"{(under.StartsWith("OtherApp", StringComparison.Ordinal) ? other : version)} is an installed version itself", result.Output);
        Assert.Contains("Settings > Yard", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
        Assert.Equal(2, Directory.GetFileSystemEntries(version).Length);
    }

    [Fact]
    public void AFileThatOnlyEndsLikeAMarker_DoesNotMakeAFolderAnInstalledVersion()
    {
        using var repo = new FakeRepo("1.2.2.8");
        File.WriteAllText(Path.Combine(repo.Outside, "npm-install.json"), """{ "name": "tool" }""");

        var result = repo.Build("-NoBump", before: repo.SavedRoot(Path.Combine(repo.Outside, "stable")));

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public void AStableRootWhoseLinkLeadsNowhere_GetsAReadableMessage()
    {
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        Directory.Delete(repo.VersionFolder("1.2.2.8"), recursive: true);

        var result = repo.Build("-NoBump", before: repo.SavedRoot(repo.CurrentLink));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Settings > Yard", result.Output);
    }

    [Theory]
    [InlineData("", "$env:FAKE_COMMIT = 'def5678'", "now it is on main at def5678")]
    [InlineData("-NoBump", "$env:FAKE_COMMIT = 'def5678'", "now it is on main at def5678")]
    [InlineData("", "$env:FAKE_BRANCH = 'feature/x'", "now it is on feature/x at abc1234")]
    public void ARepoThatChangedWhileTheBuildRan_GetsNothingPushed(string arguments, string change, string message)
    {
        // Another window commits or switches branch during the minutes of a build. The commit went out with the version,
        // and the version landed on the other branch, while the script said it was pushed to main.
        using var repo = new FakeRepo("1.2.2.8");
        Assert.Equal(0, repo.Build("-NoBump").ExitCode);

        var result = repo.Build(arguments, before: $"$env:FAKE_DURING_PUBLISH = \"{change.Replace("$", "`$")}\"");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(message, result.Output);
        Assert.Contains(Lines(result.Output), line => line.EndsWith($@":  .\scripts\build.cmd {arguments}".TrimEnd()));
        Assert.Equal("1.2.2.8", repo.Version);
        Assert.Equal(repo.VersionFolder("1.2.2.8"), repo.CurrentLinkTarget);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("git commit") || call.StartsWith("git push"));
    }

    [Fact]
    public void ABranchStartedDuringABuildWithoutABump_DoesNotStopIt()
    {
        // The commit is the same, so the build is of the right code, and nothing is committed on that branch.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump", before: "$env:FAKE_DURING_PUBLISH = \"`$env:FAKE_BRANCH = 'feature/x'\"");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("git commit") || call.StartsWith("git push"));
    }

    [Fact]
    public void OnlyTheVersion_IsCommitted()
    {
        // What another window has edited or staged meanwhile stays out of the commit.
        using var repo = new FakeRepo("1.2.2.8");

        Assert.Equal(0, repo.Build().ExitCode);

        Assert.EndsWith("1.2.2.9 -- Directory.Build.props", Assert.Single(repo.Calls, call => call.StartsWith("git commit")));
    }

    [Fact]
    public void AnSdkThatDoesNotWork_StopsTheBuild()
    {
        // A PC with only the .NET runtime has a dotnet too. Its failure was printed as "[ok] .NET SDK".
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump", before: "$env:FAKE_NO_SDK = '1'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("dotnet --version failed (exit code 145)", result.Output);
        // What dotnet says itself, with the SDKs it has.
        Assert.Contains("No SDKs were found.", result.Output);
        Assert.DoesNotContain("[ok] .NET SDK", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void TheTrialLink_IsTakenAwayAgain()
    {
        using var repo = new FakeRepo("1.2.2.8");

        Assert.Equal(0, repo.Build("-NoBump").ExitCode);

        Assert.Equal(
            ["StoryForgeX", "StoryForgeX-1.2.2.8"],
            Directory.GetFileSystemEntries(repo.Root).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData("StableVersion", "which is not a full path")]
    [InlineData("<missing drive>:StableVersion", "which is not a full path")]
    [InlineData(@"<missing drive>:\StableVersion", "this PC cannot open")]
    public void AStableRootThatCannotBeUsed_StopsBeforeAnythingIsBuilt(string root, string message)
    {
        // Never a drive that is there: with the check gone, the build would be made on it, outside this test's folder.
        using var repo = new FakeRepo("1.2.2.8");
        if (root.StartsWith('<'))
        {
            if (MissingDrive() is not { } drive)
            {
                return; // Every drive letter is taken: nothing to ask.
            }

            root = root.Replace("<missing drive>", drive[..1]);
        }

        var result = repo.Build("-NoBump", before: repo.SavedRoot(root));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(message, result.Output);
        Assert.Contains("Settings > Yard", result.Output);
        // The folder it suggests is on a drive every PC has. D:\StableVersion can be the one that just failed.
        Assert.Contains($@"'{Environment.GetEnvironmentVariable("SystemDrive")}\StableVersion', 'User'", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AOneOffBuildOntoADriveThatIsNotThere_SaysSo()
    {
        using var repo = new FakeRepo("1.2.2.8") { RealProcessLookup = true };
        if (MissingDrive() is not { } drive)
        {
            return; // Every drive letter is taken: nothing to ask.
        }

        var result = repo.Build($"-InstallDir '{drive}Builds\\test'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"This PC cannot open {drive}", result.Output);
        Assert.Contains($"-InstallDir \"{Environment.GetEnvironmentVariable("SystemDrive")}", result.Output);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AOneOffBuild_WorksOnAPcWithoutTheDriveOfTheStableRoot()
    {
        // The second PC before its folder is set: E:\StableVersion is the root there, and there is no E:. Join-Path
        // fails on such a drive, so the paths under the root are put together without it.
        using var repo = new FakeRepo("1.2.2.8") { RealProcessLookup = true };
        if (MissingDrive() is not { } drive)
        {
            return; // Every drive letter is taken: nothing to ask.
        }
        var root = drive + "StableVersion";

        var result = repo.Build($"-InstallDir '{Path.Combine(repo.Outside, "test")}'", before: repo.SavedRoot(root));
        var paths = Pwsh.RunCommon(
            $"Get-CurrentLinkPath '{root}'; $folder = Get-VersionedInstallDir '{root}' '1.2.2.8'; $folder; " +
            "Test-OurInstall $folder; Test-StableInstalled $folder; @(Get-AppProcess $folder).Count");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal([$@"{root}\StoryForgeX", $@"{root}\StoryForgeX-1.2.2.8", "False", "False", "0"], Lines(paths.Output));
    }

    [Fact]
    public void ABuild_SaysAtItsEnd_ThatAVersionFromAnotherRootStillRuns()
    {
        // After the stable folder was changed, the app still runs from the old one.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump", before: @"$env:FAKE_OTHER_FROM = 'D:\Old\StoryForgeX\StoryForge.App.exe'");

        Assert.True(result.ExitCode == 0, result.Output);
        var lines = Lines(result.Output).ToList();
        var complete = lines.FindIndex(line => line.Contains("Build complete"));
        Assert.True(complete < lines.FindIndex(line => line.Contains(@"still running from D:\Old\StoryForgeX\StoryForge.App.exe")), result.Output);
        Assert.Contains("Close it before you start the new build", result.Output);
    }

    [Fact]
    public void EveryDotnetCall_RunsFromTheRepo_WhereverTheBuildIsStarted()
    {
        // dotnet looks for global.json from the folder it runs in. Started from another repo, that one's file chose
        // the SDK and the test runner.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build("-NoBump", before: $"Set-Location '{repo.Outside}'; $env:FAKE_LOG_FOLDERS = '1'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            new[] { "--version", "build", "test", "publish" }.Select(verb => $"{verb} from {repo.Repo}"),
            repo.Calls.Where(call => call.Contains(" from ")));
    }

    [Fact]
    public void AVersionFromAnotherRoot_IsAStableOneWithOurMarker()
    {
        // A one-off build, a Debug build and a clone are none of a stable build's business, as before. The old
        // root's version is started through its link, as its Start Menu entry did.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(temp.Path, "old")).FullName;
        Marked(Path.Combine(root, "StoryForgeX-1.2.2.9"), "1.2.2.9");
        var version = Marked(Path.Combine(old, "StoryForgeX-1.2.2.8"), "1.2.2.8");
        var oneOff = Marked(Path.Combine(old, "StoryForgeX-1.2.2.7"), "1.2.2.7-oneoff.gabc1234");
        var link = Path.Combine(old, "StoryForgeX");
        var debug = Directory.CreateDirectory(Path.Combine(temp.Path, "repo", "bin", "Debug")).FullName;
        var running = new[] { Path.Combine(root, "StoryForgeX-1.2.2.9"), link, oneOff, debug };

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{version}' | Out-Null; " +
            $"{FakeProcesses(running)}; (Get-OtherAppProcess -InstallRoot '{root}').ProcessId");

        Assert.Equal(["2"], Lines(result.Output));
    }

    [Fact]
    public void AVersionFromAnotherRoot_IsFoundInsideTheNewRootToo()
    {
        // E:\StableVersion before, E:\ now. The old root's version is not directly under the new one, so it is none
        // of the new root's versions - and it was left out here as well, because it runs from below that root.
        using var temp = new TempFolder();
        var running = new[]
        {
            Marked(Path.Combine(temp.Path, "StoryForgeX-1.2.2.9"), "1.2.2.9"),
            Marked(Path.Combine(temp.Path, "StableVersion", "StoryForgeX-1.2.2.8"), "1.2.2.8"),
        };

        var result = Pwsh.RunCommon(
            $"{FakeProcesses(running)}; (Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId; 'this root'; " +
            $"(Get-OtherAppProcess -InstallRoot '{temp.Path}').ProcessId; 'another root'");

        Assert.Equal(["1", "this root", "2", "another root"], Lines(result.Output));
    }

    [Theory]
    [InlineData("StoryForgeX")]
    [InlineData("StoryForgeX-96")]
    [InlineData("StoryForgeX-1.2.2")]
    public void ACloneUnderTheStableRoot_IsNotTheStableBuild(string name)
    {
        // With a root such as D:\Repos the current link's place is taken by a clone of this repo, or a worktree has a
        // version folder's name. The Debug build running from there is not "the old version, still running".
        using var temp = new TempFolder();
        var clone = Directory.CreateDirectory(Path.Combine(temp.Path, name, "bin")).FullName;

        var result = Pwsh.RunCommon(
            $"{FakeProcesses(clone)}; (Get-AppProcess '{clone}').ProcessId; 'by folder'; " +
            $"(Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId; 'by root'");

        Assert.Equal(["1", "by folder", "by root"], Lines(result.Output));
    }

    [Fact]
    public void UntrackedFiles_AreAskedFor_WhateverGitIsSetTo()
    {
        // status.showUntrackedFiles=no hides a new file that was never added, and the SDK builds it all the same.
        using var repo = new FakeRepo("1.2.2.8");

        Assert.Equal(0, repo.Build("-NoBump").ExitCode);
        Assert.Equal(0, repo.Build($"-InstallDir '{Path.Combine(repo.Outside, "test")}'").ExitCode);

        Assert.Contains("git status --porcelain --untracked-files=normal", repo.Calls);
        Assert.DoesNotContain("git status --porcelain", repo.Calls);
    }

    [Fact]
    public void ABuildSomebodyStartedByHandBeforeItWasCurrent_IsNotCleanedUnderThem()
    {
        // The folder is not finished, so the guard would let the next run clean it - and the clean
        // would delete what it can and stop at the locked exe.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = repo.VersionFolder("1.2.2.9");
        var exe = Path.Combine(folder, "StoryForge.App.exe");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "storyforgex-install.json"), """{ "app": "StoryForgeX", "version": "1.2.2.9", "complete": false }""");
        File.WriteAllText(exe, "x");

        var result = repo.Build(before: $"$env:FAKE_RUNNING_FROM = '{exe}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"StoryForgeX is running from {folder}", result.Output);
        Assert.True(File.Exists(exe));
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AOneOffBuild_IsStampedAndLeavesTheRepoAlone()
    {
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Path.Combine(repo.Outside, "StoryForgeX-test");

        var result = repo.Build($"-InstallDir '{folder}'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("\"version\": \"1.2.2.8-oneoff.gabc1234\"", File.ReadAllText(Path.Combine(folder, "storyforgex-install.json")));
        Assert.True(FakeRepo.IsMarkedComplete(folder));
        Assert.Equal("1.2.2.8", repo.Version);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("git commit") || call.StartsWith("git push") || call.StartsWith("shortcut"));
        Assert.Null(repo.CurrentLinkTarget);
    }

    [Fact]
    public void AnOldVersionLeftRunning_IsToBeClosedBeforeTheNewOneStarts()
    {
        // Every version opens the same database in %LOCALAPPDATA%\StoryForgeX, and a new one may
        // migrate it on start - under the old one, which keeps running on the schema it knows.
        using var repo = new FakeRepo("1.2.2.8");
        var old = Path.Combine(repo.VersionFolder("1.2.2.8"), "StoryForge.App.exe");

        var result = repo.Build(before: $"$env:FAKE_RUNNING_FROM = '{old}'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("Close it before you start 1.2.2.9", result.Output);
    }

    [Fact]
    public void AShortcutThatCannotBeWritten_StillLetsTheVersionBeRecorded()
    {
        // The shortcut comes after the folder is made current and marked finished. Had its failure
        // ended the run, the bump would never be recorded, and the next run would refuse the same
        // number as "already published".
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build(before: "$env:FAKE_SHORTCUT_FAILS = '1'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal("1.2.2.9", repo.Version);
        Assert.Contains("git push --quiet origin main", repo.Calls);
        Assert.Contains("Start Menu shortcut could not be written", result.Output);
        // The entry is not there, so the last line must not send anybody to it.
        Assert.DoesNotContain("from the Start Menu", result.Output);
        Assert.Contains("Start it: ", result.Output);
    }

    [Fact]
    public void APublishWithoutTheResearchServer_FailsAndNothingIsBumped()
    {
        // The app starts StoryForge.ResearchServer.exe from its own folder for every Research run.
        // A publish without it would install an app whose first stage cannot run.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build(before: "$env:FAKE_PUBLISH_SKIPS = 'StoryForge.ResearchServer.exe'");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("StoryForge.ResearchServer.exe is missing", result.Output);
        Assert.Equal("1.2.2.8", repo.Version);
        Assert.DoesNotContain(repo.Calls, call => call.StartsWith("git push"));
    }

    [Fact]
    public void AOneOffBuildOfUncommittedChanges_SaysSoInItsStamp()
    {
        // The stamp names the commit the build came from. With edits on top, that commit does not
        // hold the code that was built.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Path.Combine(repo.Outside, "StoryForgeX-test");

        var result = repo.Build($"-InstallDir '{folder}'", before: "$env:FAKE_DIRTY = '1'");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("\"version\": \"1.2.2.8-oneoff.gabc1234.dirty\"", File.ReadAllText(Path.Combine(folder, "storyforgex-install.json")));
    }

    [Fact]
    public void APartGivenToAOneOffBuild_IsReportedAsUnused()
    {
        // A one-off never bumps, so -Part minor changes nothing - which the build has to say, as it
        // does for -NoShortcut and -Clean.
        using var repo = new FakeRepo("1.2.2.8");

        var result = repo.Build($"-InstallDir '{Path.Combine(repo.Outside, "StoryForgeX-test")}' -Part minor");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("-Part has nothing to do", result.Output);
    }

    [Fact]
    public void AnyVersion_MeansAVersionedFolder_NotAnyFolderWithTheAppsName()
    {
        // StoryForgeX-backup is a copy somebody made by hand, marker and all. A build that reports it as "the
        // old version, still running" is wrong about what runs. StoryForgeX-1.2.2.9-2 is what -NoBump makes.
        using var temp = new TempFolder();
        var running = new[] { "StoryForgeX-1.2.2.9", "StoryForgeX-1.2.2.9-2", "StoryForgeX-backup", "StoryForgeX-old", "StoryForgeX-1.2.2.9-copy", "StoryForgeX-2024-backup" }
            .Select(folder => Marked(Path.Combine(temp.Path, folder), "1.2.2.9")).ToArray();

        var result = Pwsh.RunCommon($"{FakeProcesses(running)}; (Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId");

        Assert.Equal(["1", "2"], Lines(result.Output));
    }

    [Fact]
    public void AOneOffBuild_ThroughAnAliasOfTheStableRoot_IsRefused()
    {
        // The folder does not exist yet, so there is no marker to read: only the real path can tell
        // that this one-off would land in the stable root, under the next stable version's name.
        using var repo = new FakeRepo("1.2.2.8");
        var alias = Path.Combine(repo.Outside, "alias");

        var result = repo.Build(
            $"-InstallDir '{Path.Combine(alias, "StoryForgeX-1.2.2.9")}'",
            before: $"New-Item -ItemType Junction -Path '{alias}' -Target '{repo.Root}' | Out-Null");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("must be outside the stable root", result.Output);
        Assert.False(Directory.Exists(repo.VersionFolder("1.2.2.9")));
    }

    [Fact]
    public void ABuildWhoseCleanStopsHalfWay_LeavesAFolderTheNextRunCanClean()
    {
        // build.ps1 itself has to delete the marker last, not only the helper it calls: one file in
        // the folder is held open, the clean stops there, and the next run must still own the folder.
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Path.Combine(repo.Outside, "StoryForgeX-test");
        Assert.Equal(0, repo.Build($"-InstallDir '{folder}'").ExitCode);
        var held = Path.Combine(folder, "zz-held.dll");
        File.WriteAllText(held, "x");

        PwshResult stopped;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            stopped = repo.Build($"-InstallDir '{folder}' -Clean");
        }

        Assert.Equal(1, stopped.ExitCode);
        Assert.Contains("Could not clean", stopped.Output);
        Assert.True(File.Exists(Path.Combine(folder, "storyforgex-install.json")));
        Assert.False(File.Exists(Path.Combine(folder, "StoryForge.App.exe")));

        var result = repo.Build($"-InstallDir '{folder}' -Clean");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.False(File.Exists(held));
    }

    [Fact]
    public void AOneOffBuild_NeverCleansAStableFolder()
    {
        using var repo = new FakeRepo("1.2.2.8");
        var folder = Directory.CreateDirectory(Path.Combine(repo.Outside, "looks-like-a-test-folder")).FullName;
        File.WriteAllText(Path.Combine(folder, "storyforgex-install.json"), """{ "app": "StoryForgeX", "version": "1.2.2.8", "complete": true }""");
        File.WriteAllText(Path.Combine(folder, "StoryForge.App.exe"), "x");

        var result = repo.Build($"-InstallDir '{folder}' -Clean");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not a one-off StoryForgeX build", result.Output);
        Assert.True(File.Exists(Path.Combine(folder, "StoryForge.App.exe")));
    }

    [Fact]
    public void AGoodBuild_DoesNotWaitForAKey_UnlessExplorerStartedIt()
    {
        // PowerShell, Git Bash, a VS Code task and a CI step all run a .cmd as cmd /c "<path>",
        // exactly as a double click does. Their window stays open, or nobody is there - and a caller
        // that leaves stdin open would wait for ever. This test process is such a caller. -? is a
        // quick success.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -?\"");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(PauseLine, result.Output);
    }

    [Fact]
    public void AFailedBuild_WaitsForAKey()
    {
        // -Part takes four values; anything else stops PowerShell before build.ps1 runs a line.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -Part nonsense\"");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(PauseLine, result.Output);
    }

    [Theory]
    [InlineData("always", "-?", true)]
    [InlineData("never", "-Part nonsense", false)]
    [InlineData("never ", "-Part nonsense", false)]
    [InlineData(" Always", "-?", true)]
    public void TheWait_CanBeForcedOrSwitchedOff(string setting, string arguments, bool waits)
    {
        // "always" is what a double click amounts to; "never" is for a caller that must not hang.
        // The space is what "set STORYFORGEX_BUILD_PAUSE=never && build.cmd" stores at the end.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" {arguments}\"", ("STORYFORGEX_BUILD_PAUSE", setting));

        Assert.Equal(waits, result.Output.Contains(PauseLine));
    }

    [Fact]
    public void ThePauseSettingOfWhoeverRunsTheTests_DoesNotReachThem()
    {
        // build.ps1 runs these tests. Started with STORYFORGEX_BUILD_PAUSE=never, it handed that on, and the
        // tests of the wait failed.
        var before = Environment.GetEnvironmentVariable("STORYFORGEX_BUILD_PAUSE");
        Environment.SetEnvironmentVariable("STORYFORGEX_BUILD_PAUSE", "never");
        try
        {
            Assert.Contains(PauseLine, Cmd.Run($"/c \"\"{BuildCmd}\" -Part nonsense\"").Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("STORYFORGEX_BUILD_PAUSE", before);
        }
    }

    [Fact]
    public void ASettingThatIsNeitherWord_IsIgnoredOutLoud()
    {
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -Part nonsense\"", ("STORYFORGEX_BUILD_PAUSE", "off"));

        Assert.Contains("neither never nor always", result.Output);
        Assert.Contains(PauseLine, result.Output);
    }

    [Theory]
    [InlineData("/c", true, 0)]
    [InlineData("/c", false, 1)]
    [InlineData("/k", true, 1)]
    public void StartedByExplorer_MeansACmdSlashC_WhoseParentIsExplorer(string cmdSwitch, bool parentIsTheStarter, int expected)
    {
        // A test cannot have Explorer as its parent, so the helper is told to look for this test
        // process instead. The chain is a double click's: helper, cmd /c "<file>", starter. cmd /k
        // is an open Command Prompt, which runs a typed .cmd inside itself: Explorer's child too,
        // but no double click.
        using var temp = new TempFolder();
        using var self = Process.GetCurrentProcess();
        var starter = parentIsTheStarter ? Path.GetFileName(self.MainModule!.FileName) : "somebody-else.exe";
        var wrapper = Path.Combine(temp.Path, "wrapper.cmd");
        File.WriteAllText(
            wrapper,
            $"@pwsh -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(Pwsh.ScriptsFolder, "_started-by-explorer.ps1")}\" -StarterName \"{starter}\"\r\n" +
            "@echo result=%ERRORLEVEL%\r\n");

        var result = Cmd.Run($"{cmdSwitch} \"\"{wrapper}\"\"");

        Assert.Contains($"result={expected}", result.Output);
    }

    [Fact]
    public void AFolderId_CarriesTheRealVolumeSerial()
    {
        // BY_HANDLE_FILE_INFORMATION packs its FILETIMEs on 4 bytes. Declared as 8-aligned longs,
        // every field after them moved, the serial read as 0 and C:\ and E:\ got the same ID - so
        // folders on two drives could pass for one.
        using var temp = new TempFolder();
        var drive = temp.Path[..2];

        var result = Pwsh.RunCommon(
            $"(Get-FolderId '{temp.Path}').Split(':')[0]; " +
            $"(Get-CimInstance Win32_LogicalDisk -Filter \"DeviceID='{drive}'\").VolumeSerialNumber");

        var lines = Lines(result.Output);
        Assert.Equal(2, lines.Length);
        Assert.Equal(lines[1], lines[0], ignoreCase: true);
    }

    [Fact]
    public void ACurrentLinkThatCannotBeRemade_KeepsPointingAtTheOldVersion()
    {
        // The old link is deleted before the new one is made. When the new one fails - a virus
        // scanner, access denied - the Start Menu entry and every taskbar pin would lead nowhere.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.8")).FullName;
        var link = Path.Combine(root, "StoryForgeX");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{old}' | Out-Null; " +
            $"Set-CurrentLink '{root}' '{Path.Combine(root, "no|such|folder")}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("still opens the previous version", result.Output);
        Assert.Equal(old, new DirectoryInfo(link).LinkTarget);
    }

    [Fact]
    public void AFirstCurrentLinkThatCannotBeMade_DoesNotClaimOneWasLost()
    {
        // On a first build there was no link before and no Start Menu entry yet: nothing is "gone",
        // and pointing at the Start Menu sends the user looking for the wrong fix.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;

        var result = Pwsh.RunCommon($"Set-CurrentLink '{root}' '{Path.Combine(root, "no|such|folder")}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("There was no current link before", result.Output);
        Assert.DoesNotContain("is gone", result.Output);
        Assert.DoesNotContain("Start Menu", result.Output);
    }

    [Fact]
    public void ACurrentLinkThatCannotBePutBack_SaysWhy()
    {
        // When the old link cannot be made again either, the second reason was swallowed, and the
        // message never said why the link is gone. A function wins over the cmdlet New-Item.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.8")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "StoryForgeX-1.2.2.9")).FullName;
        var link = Path.Combine(root, "StoryForgeX");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{old}' | Out-Null; " +
            "function New-Item { throw 'every junction is refused' }; " +
            $"Set-CurrentLink '{root}' '{target}'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("could not be put back (every junction is refused)", result.Output);
        Assert.False(Directory.Exists(link));
    }

    [Fact]
    public void ADriveRootAsTheParent_IsTheRoot_NotTheFolderTheScriptRunsIn()
    {
        // A local $parent was the parameter $Parent (names ignore case), so the ID was asked of "E:",
        // which Windows reads as the current folder on E:. Only a share path gets as far as the ID,
        // and only a run from another folder shows it.
        using var temp = new TempFolder();
        var drive = temp.Path[..2];
        var runFrom = Directory.CreateDirectory(Path.Combine(temp.Path, "runFrom")).FullName;
        var share = @"\\localhost\" + temp.Path[0] + "$" + temp.Path[2..];
        if (!Directory.Exists(share))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"[Environment]::CurrentDirectory = '{runFrom}'; " +
            $"Test-PathUnder '{share}\\root\\StoryForgeX-1.2.2.9' '{drive}\\'; " +
            $"Test-PathUnder '{share}\\root\\StoryForgeX-1.2.2.9' '{runFrom}'");

        Assert.Equal(["True", "False"], Lines(result.Output));
    }

    [Fact]
    public void ADriveRootAsThePath_IsTheRoot_NotTheFolderTheScriptRunsIn()
    {
        // The same trap on the path side: with -OrEqual the ID loop started at "E:". Run from inside the
        // stable root, -InstallDir E:\ was the stable root itself. The share spelling of the root as the
        // parent passes the text check by, so the ID answers the second line.
        using var temp = new TempFolder();
        var drive = temp.Path[..3];
        var shareRoot = @"\\localhost\" + temp.Path[0] + "$";
        if (!Directory.Exists(shareRoot))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"[Environment]::CurrentDirectory = '{temp.Path}'; " +
            $"Test-PathUnder '{drive}' '{temp.Path}' -OrEqual; " +
            $"Test-PathUnder '{drive}' '{shareRoot}' -OrEqual");

        Assert.Equal(["False", "True"], Lines(result.Output));
    }

    /// <summary>A folder with the program and our marker in it, as build.ps1 leaves one.</summary>
    private static string Marked(string folder, string version)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "StoryForge.App.exe"), "x");
        File.WriteAllText(Path.Combine(folder, "storyforgex-install.json"), $$"""{ "app": "StoryForgeX", "version": "{{version}}", "complete": true, "installedAt": "2026-01-01 10:00:00" }""");
        return folder;
    }

    /// <summary>For a script: the app runs from each of these folders, with the process IDs 1, 2, ...</summary>
    private static string FakeProcesses(params string[] folders) =>
        "function Get-CimInstance { " +
        string.Join("; ", folders.Select((folder, i) => $"[pscustomobject]@{{ ProcessId = {i + 1}; ExecutablePath = '{Path.Combine(folder, "StoryForge.App.exe")}' }}")) +
        " }";

    /// <summary>The root of a drive this PC does not have, or null when every letter is taken.</summary>
    private static string? MissingDrive()
    {
        var letter = "QWYZXVUTSRPONMLKJ".FirstOrDefault(l => !Directory.Exists($@"{l}:\"));
        return letter == default ? null : $@"{letter}:\";
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string BuildCmd => Path.Combine(Pwsh.ScriptsFolder, "build.cmd");

    /// <summary>
    /// A throwaway copy of the scripts in a repo-shaped folder, with a stable root of its own. The
    /// copy of _common.ps1 ends with fakes for everything that reaches outside that folder: git, the
    /// SDK, the Start Menu shortcut and the list of running apps. build.ps1 is the real file.
    /// </summary>
    internal sealed class FakeRepo : IDisposable
    {
        private readonly TempFolder _temp = new();

        public FakeRepo(string version)
        {
            Root = Directory.CreateDirectory(Path.Combine(_temp.Path, "stable")).FullName;
            Outside = Directory.CreateDirectory(Path.Combine(_temp.Path, "builds")).FullName;
            var scripts = Directory.CreateDirectory(Path.Combine(Repo, "scripts")).FullName;
            foreach (var script in new[] { "build.ps1", "build.cmd", "_started-by-explorer.ps1" })
            {
                File.Copy(Path.Combine(Pwsh.ScriptsFolder, script), Path.Combine(scripts, script));
            }

            // The root is put in where the script names its default, so what the script makes of it runs too. The variable
            // gets a name of this test's own: on a PC that has the real one set, the build would go to the real stable root.
            var common = Replaced(File.ReadAllText(Path.Combine(Pwsh.ScriptsFolder, "_common.ps1")), @"= 'E:\StableVersion'", $"= '{Root}'");
            common = Replaced(common, "= 'STABLE_VERSION_ROOT'", $"= '{RootVariable}'");
            // What is saved for the user is stood in for: a test must not write to this PC's own environment variables.
            common = Replaced(common, "[Environment]::GetEnvironmentVariable($Variable, 'User')", "[Environment]::GetEnvironmentVariable(\"saved_$Variable\")");
            File.WriteAllText(Path.Combine(scripts, "_common.ps1"), common + Fakes);
            var project = Directory.CreateDirectory(Path.Combine(Repo, "StoryForge.App")).FullName;
            File.WriteAllText(Path.Combine(project, "StoryForge.App.csproj"), "<Project />");
            Version = version;
        }

        /// <summary>The environment variable this repo's scripts read the stable root from.</summary>
        public string RootVariable { get; } = "SFX_TEST_ROOT_" + Guid.NewGuid().ToString("N");

        /// <summary>Looks for running StoryForgeX processes for real. The scripts only ever look: they close nothing.</summary>
        public bool RealProcessLookup { get; init; }

        private string Lookup => RealProcessLookup ? "$env:REAL_PROCESS_LOOKUP = '1'\n" : "";

        /// <summary>For a run's "before": the user has this stable root saved.</summary>
        public string SavedRoot(string folder) => $"$env:saved_{RootVariable} = '{folder}'";

        /// <summary>A default this test could not take out would be the real stable root: no build then.</summary>
        private static string Replaced(string text, string old, string replacement)
        {
            Assert.True(Regex.Count(text, Regex.Escape(old)) == 1, $"_common.ps1 no longer says {old}");
            return text.Replace(old, replacement);
        }

        public string Repo => Path.Combine(_temp.Path, "repo");

        private string Log => Path.Combine(_temp.Path, "calls.log");

        private string Props => Path.Combine(Repo, "Directory.Build.props");

        /// <summary>The stable root: what E:\StableVersion is on the real machine.</summary>
        public string Root { get; }

        /// <summary>A folder outside both the repo and the stable root, for one-off builds.</summary>
        public string Outside { get; }

        public string CurrentLink => Path.Combine(Root, "StoryForgeX");

        public string? CurrentLinkTarget => new DirectoryInfo(CurrentLink).LinkTarget;

        public string[] Calls => File.Exists(Log) ? File.ReadAllLines(Log) : [];

        public string Version
        {
            get => Regex.Match(File.ReadAllText(Props), "<Version>([^<]+)</Version>").Groups[1].Value;
            set => File.WriteAllText(Props, $"<Project>\r\n  <PropertyGroup>\r\n    <Version>{value}</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n");
        }

        public string VersionFolder(string version) => Path.Combine(Root, $"StoryForgeX-{version}");

        public static bool IsMarkedComplete(string folder) =>
            Regex.IsMatch(File.ReadAllText(Path.Combine(folder, "storyforgex-install.json")), "\"complete\":\\s*true");

        /// <summary>
        /// Runs the real build.ps1 against this repo. <paramref name="before"/> sets the fakes' switches. Run from the repo's
        /// folder: a path that is not full, let through by mistake, then stays in this test's folder.
        /// </summary>
        public PwshResult Build(string arguments = "", string before = "") =>
            Pwsh.Run($"Set-Location '{Repo}'\n{Lookup}{before}\n& '{Path.Combine(Repo, "scripts", "build.ps1")}' {arguments}");

        /// <summary>Runs <paramref name="command"/> as somebody types it into Windows PowerShell in this repo's folder.</summary>
        public PwshResult TypedIntoWindowsPowerShell(string command) =>
            Shell.Run(
                "powershell",
                "-NoProfile -NonInteractive -Command -",
                $"Set-Location '{Repo}'\n{command}\nexit $LASTEXITCODE\n",
                ("STORYFORGEX_BUILD_PAUSE", "never"));

        /// <summary>Runs <paramref name="command"/> as somebody types it into a Command Prompt in this repo's folder.</summary>
        public PwshResult TypedIntoCommandPrompt(string command) =>
            Cmd.Run($"/c \"cd /d \"{Repo}\" && {command}\"", ("STORYFORGEX_BUILD_PAUSE", "never"));

        /// <summary>Runs <paramref name="command"/> after this repo's _common.ps1.</summary>
        public PwshResult RunCommon(string command, string before = "") =>
            Pwsh.Run($"{before}\n. '{Path.Combine(Repo, "scripts", "_common.ps1")}'\n{command}");

        public void Dispose() => _temp.Dispose();

        private string Fakes => $$"""


            # --- test fakes: nothing below reaches outside the test's own folder ---
            if ($env:FAKE_NO_PWSH) {
                function Get-Command {
                    if ($args -contains 'pwsh') { return }
                    Microsoft.PowerShell.Core\Get-Command @args
                }
            }
            function Write-FakeCall { param([string]$Line) Add-Content -LiteralPath '{{Log}}' -Value $Line }
            function git {
                $global:LASTEXITCODE = 0
                $rest = @($args | Select-Object -Skip 2)
                Write-FakeCall "git $($rest -join ' ')"
                switch ($rest[0]) {
                    'rev-parse' { if ($rest -notcontains '--abbrev-ref') { if ($env:FAKE_COMMIT) { $env:FAKE_COMMIT } else { 'abc1234' } } elseif ($env:FAKE_BRANCH) { $env:FAKE_BRANCH } else { 'main' } }
                    'rev-list'  { if ($env:FAKE_BEHIND) { "0`t2" } else { "0`t0" } }
                    'fetch'     { if ($env:FAKE_FETCH_FAILS) { $global:LASTEXITCODE = 1 } }
                    'status'    { if ($env:FAKE_DIRTY) { ' M StoryForge.App/App.xaml.cs' } }
                    'push'      { if ($env:FAKE_PUSH_FAILS) { $global:LASTEXITCODE = 1 } }
                }
            }
            function dotnet {
                $global:LASTEXITCODE = 0
                if ($env:FAKE_LOG_FOLDERS) { Write-FakeCall "$($args[0]) from $PWD" }
                if ($args[0] -eq '--version' -and $env:FAKE_NO_SDK) { $global:LASTEXITCODE = 145; return 'No SDKs were found.' }
                if ($args[0] -eq '--version') { return '10.0.0-fake' }
                Write-FakeCall "dotnet $($args[0]) $(Split-Path -Leaf $args[1])"
                if ($args[0] -ne 'publish') { return }
                Write-FakeCall "published with $($args[-1])"
                $out = $args[[array]::IndexOf($args, '--output') + 1]
                Write-FakeCall "published into $out"
                foreach ($file in $RequiredFiles) {
                    if ($file -ne $env:FAKE_PUBLISH_SKIPS) { New-Item -ItemType File -Path (Join-Path $out $file) -Force | Out-Null }
                }
                if ($env:FAKE_PUBLISH_FAILS) { $global:LASTEXITCODE = 1 }
                if ($env:FAKE_DURING_PUBLISH) { Invoke-Expression $env:FAKE_DURING_PUBLISH }
            }
            function Write-StartMenuShortcut {
                param([string]$InstallDir)
                if ($env:FAKE_SHORTCUT_FAILS) { throw 'Access to the Programs folder is denied.' }
                Write-FakeCall "shortcut $InstallDir"; return 'fake.lnk'
            }
            if (-not $env:REAL_PROCESS_LOOKUP) {
            function Get-AppProcess {
                param([string]$InstallDir, [switch]$AnyVersion, [string]$InstallRoot)
                if (-not $env:FAKE_RUNNING_FROM) { return @() }
                if (-not $AnyVersion -and $env:FAKE_RUNNING_FROM -ine (Join-Path (Resolve-FullPath $InstallDir) $AppExeName)) { return @() }
                return @([pscustomobject]@{ ProcessId = 4242; ExecutablePath = $env:FAKE_RUNNING_FROM })
            }
            function Get-OtherAppProcess {
                if ($env:FAKE_OTHER_FROM) { return @([pscustomobject]@{ ProcessId = 4299; ExecutablePath = $env:FAKE_OTHER_FROM }) }
                return @()
            }
            }
            if ($env:FAKE_LINK_FAILS) { function Set-CurrentLink { throw 'the junction could not be made' } }
            if ($env:FAKE_LINK_STAYS) {
                function Remove-DirectoryLink {
                    param([string]$Path)
                    if ((Split-Path -Leaf $Path) -eq $AppName) { throw 'the link is held' }
                    [System.IO.Directory]::Delete($Path, $false)
                }
            }
            if ($env:FAKE_NO_JUNCTION_TO) {
                # The real Set-CurrentLink runs; only its junction to this one folder is refused.
                function New-Item {
                    if ($args -contains 'Junction' -and $args -contains $env:FAKE_NO_JUNCTION_TO) { throw 'the junction is refused' }
                    Microsoft.PowerShell.Management\New-Item @args
                }
            }

            """;
    }

    internal static class Cmd
    {
        public static PwshResult Run(string arguments, params (string Name, string Value)[] environment) =>
            Shell.Run("cmd.exe", arguments, stdin: "", [("STORYFORGEX_BUILD_PAUSE", null), .. environment]);
    }

    internal sealed record PwshResult(int ExitCode, string Output);

    internal static class Pwsh
    {
        public static string ScriptsFolder { get; } = Path.Combine(FindRepoRoot(), "scripts");

        /// <summary>Runs <paramref name="command"/> after dot-sourcing _common.ps1, as build.ps1 does.</summary>
        public static PwshResult RunCommon(string command) =>
            Run($". '{Path.Combine(ScriptsFolder, "_common.ps1")}'\n{command}");

        /// <summary>
        /// An error PowerShell itself raised ends the script with 99: fed through stdin, the lines after the error still ran and
        /// ended with 0, so a script that broke down looked like one that worked. Stdin runs a block at the empty line after it.
        /// </summary>
        public static PwshResult Run(string script) =>
            Shell.Run("pwsh", "-NoProfile -NonInteractive -Command -", $"try {{\n{script}\n}} catch {{ $_ | Out-String; exit 99 }}\n\nexit $LASTEXITCODE\n");

        /// <summary>
        /// The test output can be anywhere - -p:BaseOutputPath is how a build dodges a DLL the running
        /// app holds - so when it is not under the repo, this source file's own path is asked instead.
        /// </summary>
        private static string FindRepoRoot([CallerFilePath] string thisFile = "")
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile) })
            {
                for (var directory = start is null ? null : new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(directory.FullName, "StoryForgeX.slnx")))
                    {
                        return directory.FullName;
                    }
                }
            }

            throw new InvalidOperationException("StoryForgeX.slnx not found above the test output or above this source file.");
        }
    }

    internal static class Shell
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

        public static PwshResult Run(string fileName, string arguments, string stdin, params (string Name, string? Value)[] environment)
        {
            var start = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var (name, value) in environment)
            {
                // No value: the child does not get the caller's either.
                start.Environment.Remove(name);
                if (value is not null)
                {
                    start.Environment[name] = value;
                }
            }

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();

            // A script that waits - a pause reading a console, a real git asking for a login - would
            // otherwise hang the whole test run with nothing to say which test it was.
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(10));
                var soFar = stdout.IsCompleted && stderr.IsCompleted ? stdout.Result + stderr.Result : "(not readable)";
                throw new TimeoutException($"{fileName} did not finish within {Timeout.TotalSeconds:0} s and was killed. Output so far:\n{soFar}");
            }

            return new PwshResult(process.ExitCode, stdout.Result + stderr.Result);
        }
    }

    internal sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "StoryForgeX.BuildScriptTests-" + Guid.NewGuid())).FullName;

        public void Dispose()
        {
            try
            {
                RemoveLinks(new DirectoryInfo(Path));
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup: a lingering handle must not fail the suite.
            }
        }

        /// <summary>A recursive delete refuses a junction, so each one is taken out first - the link, never its target.</summary>
        private static void RemoveLinks(DirectoryInfo folder)
        {
            foreach (var child in folder.EnumerateDirectories())
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    child.Delete();
                }
                else
                {
                    RemoveLinks(child);
                }
            }
        }
    }
}
