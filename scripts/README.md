# Scripts

The build script for StoryForge X. `build.ps1` (or double-click `build.cmd`) makes the next stable
version in `E:\StableVersion`, or in the folder this PC has set (below), the same way CodeSwitchX does.
Full help: `Get-Help .\scripts\build.ps1 -Full`.

## build.ps1 / build.cmd

Type `build.cmd`, not `build.ps1`: it takes the same switches, and Windows does not run a `.ps1` file typed
at a prompt until that is allowed, which a fresh PC does not.

The stable build:

1. Bumps the version.
2. Builds in Release and runs the tests. A red suite stops everything before anything is published.
3. Publishes into `E:\StableVersion\StoryForgeX-<version>`.
4. Points the `E:\StableVersion\StoryForgeX` junction at the new folder and writes a `StoryForge X`
   Start Menu shortcut through that junction, so a taskbar pin always opens the newest build.
5. Commits the one-line bump to `Directory.Build.props` and pushes `main`.

Older versions stay beside the new one; delete them by hand when you like. The version is only
written back once the publish succeeds, so the recorded number never runs ahead of a build that
broke halfway through.

### Another folder on this PC

`E:\StableVersion` is the default. A PC without that drive names another folder in the user environment
variable `STABLE_VERSION_ROOT`. Every app with these scripts goes by it. Set it in CodeSwitchX under
Settings > Yard, or with:

```powershell
[Environment]::SetEnvironmentVariable('STABLE_VERSION_ROOT', 'C:\StableVersion', 'User')
```

The scripts read the saved value, so a terminal that was open before the change uses the new folder too.
The build stops before it builds anything when the folder is on a drive this PC does not have, inside the
repo, or on a drive that cannot hold a folder link (a network share, an exFAT drive), and when a real folder
named `StoryForgeX` stands in it, such as a clone of this repo: that name is the link's. The folder to set is the one that holds the versions;
a version itself, or the link to it, is refused too. Versions that exist already are not moved.

After the first build into the new folder, unpin StoryForge X from the taskbar and pin it again from the
Start Menu: an old pin keeps opening the version in the old folder.

### The same version again: `-NoBump`

`.\scripts\build.cmd -NoBump` builds the latest `main` under the version it has. Nothing is committed or
pushed; all checks and the tests stay. That is the build for a second PC, where the version is in the repo
but not on the disk yet. When the version is installed already, the build goes into the next free folder
beside it (`StoryForgeX-<version>-2`, `-3`, ...) and becomes the current one.

### What a build needs on a fresh PC

- git and the .NET 10 SDK.
- For the tests: PowerShell 7 (`winget install --id Microsoft.PowerShell --source winget`) and Python, as
  `python` on the PATH. Without PowerShell 7 the build stops at once and says so; without Python it stops
  when the tests fail. `-SkipTests` builds without both.
- ffmpeg is not needed. Without it, the tests that render a video are passed over.

### While a build runs

A build takes some minutes. Do not commit or switch branches in this repo meanwhile. A stable build looks
again before it makes the new version current: when the branch or the commit changed, it stops, nothing is
committed or pushed, and the version that was current stays. With `-NoBump`, a new branch at the same commit
is no problem.

### What else to know

The app keeps its database, settings and reference files in `%LOCALAPPDATA%\StoryForgeX`, whichever
version runs. A new version opens the same projects as the old one.

It only runs from a `main` that has no uncommitted or untracked files and is level with origin
(neither behind nor ahead). On a feature branch it stops before building anything: the bump would
land on the branch, the next branch would hand out the same number, and the stable folder would
hold unmerged code. To try a branch's build, give it an `-InstallDir`. That is a one-off build
stamped `<version>-oneoff.g<commit>`, with `.dirty` on the end when it holds uncommitted changes:
nothing is bumped, committed or pushed, and no shortcut is written.

A running StoryForge X is not closed, because it may be in the middle of a run. It keeps running the
version it was started from, and the script says so at the end. Close it before you start the new
version: both use the same database, and a new version may update it when it starts. The one exception is a one-off build
into a folder StoryForge X is running from: that build refuses to start until you close it.

A stable folder that was made current is never republished over. If the bump of the last build was
committed but not pushed (a rejected push, say), the next build stops and tells you to push it. If
that commit is gone and the next number's version is already installed, the build stops and tells you to
record that version by hand. A version whose folder you deleted by hand is not installed any more, and
can be built again.

A `build.cmd` double-clicked in Explorer waits for a key when it ends, so the window stays readable.
Started from PowerShell, Git Bash, an open Command Prompt or a task it only waits after a failure.
Another file manager is not Explorer, so a double click there closes the window after a good build.
Set `STORYFORGEX_BUILD_PAUSE=never` for a caller that must never wait, or `=always` to force the wait.

Every folder the script publishes into gets a `storyforgex-install.json` marker. Nothing is ever
deleted from a folder without one, so a mistyped `-InstallDir` cannot take out a neighbouring release.

The published folder is framework-dependent: the machine needs the .NET 10 desktop runtime. It
holds `StoryForge.App.exe` and `StoryForge.ResearchServer.exe`, which the app starts for every
Research run. A publish that lacks either one stops the build before anything is bumped.

| Parameter | What it does |
|---|---|
| `-Part major\|minor\|patch\|build` | Which part to bump. Default `build`: `0.1.0 -> 0.1.0.1`, the "another build of the same release" case. A release bump zeroes everything to its right and drops the fourth part: `0.1.0.4 -Part minor -> 0.2.0`. |
| `-NoBump` | Build under the version as it is: no bump, no commit, no push. Not together with `-Part`. |
| `-InstallDir <path>` | A one-off build into a folder of your own, from any branch. Must be outside the repo and the stable root. |
| `-Clean` | With `-InstallDir`: wipe that folder first (only if it carries the marker). |
| `-SkipTests` | Skip the test run (for when you just ran it). |
| `-NoShortcut` | Leave the Start Menu shortcut as it is. |

```powershell
.\scripts\build.cmd                                                     # 0.1.0 -> 0.1.0.1, build, test, publish, commit, push
.\scripts\build.cmd -NoBump                                             # the latest main as 0.1.0.1 again, nothing committed or pushed
.\scripts\build.cmd -Part minor                                         # 0.1.0.1 -> 0.2.0, an actual release
.\scripts\build.cmd -InstallDir C:\Builds\StoryForgeX-test -SkipTests   # try this branch, repo untouched
```

Tags stay manual. The script prints the command at the end:

```powershell
git tag v<next>; git push origin v<next>
```
