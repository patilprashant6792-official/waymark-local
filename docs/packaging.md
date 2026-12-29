# The NuGet package

Waymark can be installed without cloning it:

```bash
dotnet tool install -g Waymark.Local
waymark install
```

This page is for whoever publishes it. How to use it is in [install.md](install.md#install-from-nuget).

## What is in it

| Part | Where |
|---|---|
| Package id, command name, description | `packaging/Waymark.Local/Waymark.Local.csproj` |
| The page people see on nuget.org | `packaging/Waymark.Local/README.md` |
| The listing in the MCP registry | `packaging/Waymark.Local/.mcp/server.json` |
| The commands (`install`, `update`, `mcp` and so on) | `src/Waymark.Host/Cli/` |
| The installers, shared with a clone | `scripts/waymark.sh`, `scripts/waymark.ps1` |

The tool is the same program as the installed Waymark. It knows that it runs as the tool by the `DotnetToolSettings.xml` beside it. `waymark install` calls the install script with `--package`: the script copies the built program out of the package instead of building a clone, and everything after that is the same for both. The installed copy keeps the package version in `app/waymark.package`; with it, the update notice follows nuget.org instead of `main`.

There are five packages. `Waymark.Local` is the one people install; it only points to `Waymark.Local.win-x64`, `.win-arm64`, `.osx-x64` and `.osx-arm64`, and `dotnet` picks the right one.

`waymark mcp` is a bridge, not a second Waymark: it passes the messages of a client that can only start a program to the Waymark that already runs, with the access key in `WAYMARK_ACCESS_KEY`.

## Set up once

| What | How |
|---|---|
| nuget.org account | [nuget.org](https://www.nuget.org), the owner of the `Waymark.Local` packages |
| The registry's publisher | `brew install mcp-publisher` |
| GitHub's tool, signed in | `brew install gh`, then `gh auth login` |

## Branches

| Branch | What it holds |
|---|---|
| `main` | The latest release, and nothing newer. Clones update from it. It moves only in step 5, to the commit that was published. |
| `develop` | Finished work that waits for the next release. |
| `feature/...`, `fix/...` | One piece of work, started from `develop` and merged back into it. |
| `release/vX.Y` | Marks the commit being published, so `develop` can go on meanwhile. Deleted after the release; the tag stays. |
| `hotfix/vX.Y.Z` | An urgent fix of the released version, started from `main`. |

Everything is committed on `develop` first, the version number and the changelog too. So `main` never has a commit that `develop` lacks, and a release needs no merge back. Two cases differ: a fix made on the release branch (step 2) and [an urgent fix](#an-urgent-fix-while-develop-is-not-ready).

## Publishing a version

Written for an agent that does this together with the owner. The agent does what is marked **Agent**, one step at a time, and gives the owner each **Owner** step with its commands ready to copy, one command per block, saying where to run it and what they should see. The owner's steps need a password, a key or a decision, so an agent never does them and never asks for a key in a chat.

In short: prepare on `develop`, preview, publish to nuget.org, wait, move `main`, GitHub release, registry, update the computers, tidy up. **A published version can be hidden, but never replaced or deleted**, so nothing is published before the owner says so.

### 1. Prepare (Agent)

1. Agree on the number with the owner. 1.x keeps commands, settings and tool names working, as the README promises: a fix is 1.0.1, something new is 1.1.0, a change that breaks something is 2.0.0.
2. Switch to an up-to-date `develop`: `git switch develop && git pull --ff-only`. The changes below are committed there, not on the release branch.
3. Change the version in all of these. A test fails when the first three do not agree:

   | Where | What |
   |---|---|
   | `Directory.Build.props` | `<Version>` |
   | `packaging/Waymark.Local/.mcp/server.json` | `version`, in two places |
   | `CHANGELOG.md` | The heading `Unreleased` becomes the version: `1.1` for 1.1.0, `1.1.1` for a fix |
   | `README.md` | The status badge, and the number of tests under "Is it stable?" |

4. Check that the registry accepts the listing: `mcp-publisher validate packaging/Waymark.Local/.mcp/server.json`
5. Rebuild with 0 errors and 0 warnings, run the whole test suite, and check the packages with `bash scripts/package.sh`.
6. Read everything this release brings: `git diff main...develop`. Commit and push `develop`, each on the owner's word.
7. Mark that commit with the release branch, `release/vX.Y`, or `release/vX.Y.Z` for a fix:

   ```bash
   git switch -c release/vX.Y develop && git push -u origin release/vX.Y
   ```

### 2. Preview, when the installer changed (both)

The tests run on a Mac, so `scripts/waymark.ps1` is only read there, not run. When it, `scripts/waymark.sh` or `src/Waymark.Host/Cli/` changed, publish a preview first: use `X.Y.Z-rc.1` as the version in step 1 (the changelog and the badge can wait), do steps 3 and 4, tag it, and stop there. `main` stays where it is, and the registry too: the README on `main` would send everyone to a version that is not out. A preview gets a tag, but no release page:

```bash
git tag -a vX.Y.Z-rc.1 -m "Waymark X.Y.Z-rc.1" release/vX.Y && git push origin vX.Y.Z-rc.1
```

The owner then tries it on a real Windows computer, one line at a time:

```bat
dotnet tool install -g Waymark.Local --prerelease
waymark install
waymark status
waymark update
waymark uninstall
waymark install
```

Also after a restart, `waymark status` must say that it runs. Whoever runs a preview gets newer previews and the release with `waymark update`; everyone else never sees one.

Fixes from the preview, and then the final number, are committed on `develop` as in step 1. The release branch already exists, so move it forward instead of making it again:

```bash
git switch release/vX.Y && git merge --ff-only develop && git push
```

When `develop` already has work that does not belong in this release, commit on the release branch instead, and merge that branch into `develop` before step 5.

### 3. Publish to nuget.org (Owner)

1. Make an API key at [nuget.org/account/apikeys](https://www.nuget.org/account/apikeys): scope **Push new packages and package versions**, glob pattern `Waymark.Local*`, a short lifetime. nuget.org shows it once, so leave that page open: copying a command replaces the key in the clipboard.
2. In Terminal on the Mac, in the clone, with the release branch checked out and nothing uncommitted:

   ```bash
   cd ~/waymark/waymark-local
   ```

   ```bash
   read -s "NUGET_API_KEY?Paste the key: " && export NUGET_API_KEY
   ```

   Copy the key again and paste it here. Nothing shows; that is right.

   ```bash
   bash scripts/package.sh --push
   ```

   It ends with "Published." Then close the Terminal window, which forgets the key.

### 4. Wait until it is live (Agent)

nuget.org checks every package before it serves it, which took from 10 to more than 45 minutes. Until then they are under **Unlisted Packages** in the owner's account. That looks unfinished, but there is nothing to fill in. An email comes for each of the five. Then:

```bash
bash scripts/package.sh --live
```

It must say "All five are live." The packages do not come in a fixed order, and an install fails while one is missing, so nobody updates before that. Finally install it from nuget.org into a temporary folder and check its version:

```bash
T="$(mktemp -d)" && dotnet tool install Waymark.Local --tool-path "$T" --no-cache && "$T/waymark" --version; rm -rf "$T"
```

### 5. Move main to the release (Agent, on the owner's word)

The same commit that was published, so nothing is tested twice. Not earlier: the README on `main` tells people to install the version, and the update notice of clones follows `main`. Not with GitHub's merge button: it makes a new commit, which `develop` does not have.

```bash
git fetch origin && git switch main && git merge --ff-only release/vX.Y && git push origin main
```

`--ff-only` refuses when `main` has a commit the release lacks. Stop and ask the owner; do not rewrite the published commit. Then check that `develop` has everything `main` has:

```bash
git merge-base --is-ancestor origin/main origin/develop && echo "develop is complete"
```

### 6. GitHub release (Agent, on the owner's word)

The page and its tag come from the changelog. Look first, then make it:

```bash
bash scripts/github-release.sh --show
bash scripts/github-release.sh
```

### 7. MCP registry (Owner, then Agent)

The sign-in opens GitHub with a short code, and it does not last long, so publish straight after it. The account must be the one in the listing's name.

```bash
mcp-publisher login github
```

```bash
mcp-publisher publish ~/waymark/waymark-local/packaging/Waymark.Local/.mcp/server.json
```

The agent then checks that the new version is there, active and the latest:

```bash
curl -s 'https://registry.modelcontextprotocol.io/v0.1/servers?search=waymark-local' | python3 -m json.tool | grep -E '"version"|"status"|isLatest'
```

### 8. Update the computers and tidy up (Owner)

1. `waymark update`, then `waymark status`, on each computer. An agent that works through Waymark loses its connection for a minute, and clients that use `waymark mcp` on Windows must be restarted.
2. Delete the API key on nuget.org.

The agent deletes the release branch, whose commit the tag keeps, and goes back to `develop`:

```bash
git switch develop && git branch -d release/vX.Y && git push origin --delete release/vX.Y
```

It also corrects the memory notes that name the version as not yet published. The next change that users notice starts a new `Unreleased` heading at the top of the changelog.

### An urgent fix, while develop is not ready

When `develop` can be released, fix it there and release as usual. Otherwise start from the released version:

```bash
git fetch origin && git switch --no-track -c hotfix/vX.Y.Z origin/main
```

Commit the fix, its tests and the version changes of step 1 on this branch, push it, and go through steps 2 to 8 with it in place of the release branch. In step 5 the check of `develop` fails, because the fix is not there yet. Merge it right away:

```bash
git switch develop && git pull --ff-only && git merge main
```

In a conflict, keep the higher version number and both changelog sections. Run the whole test suite, then push `develop`. Skip this, and the next release stops at `--ff-only`.

## Trying a package before it is published

```bash
bash scripts/package.sh
dotnet tool install -g Waymark.Local --version <version> --add-source "$PWD/artifacts/package"
waymark install
```

`waymark install` replaces an installed Waymark and keeps its data, also one that came from a clone. To go back, run `bash install.sh` in the clone. NuGet keeps a copy of every version it has seen: to try a changed package with the same version, remove the tool first (`dotnet tool uninstall -g Waymark.Local`) and add `--no-cache`.
