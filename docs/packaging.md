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

## Before the first release

1. Create an account on [nuget.org](https://www.nuget.org) and an [API key](https://www.nuget.org/account/apikeys) that may push new packages with the pattern `Waymark.Local*`.
2. Install the registry's publisher: `brew install mcp-publisher`, or download it from [its releases](https://github.com/modelcontextprotocol/registry/releases/latest).
3. Try the package on a real Windows computer. The tests here run on a Mac, so `waymark.ps1` is only read there, not run.

## Publishing a version

1. Bump `<Version>` in `Directory.Build.props` and both versions in `packaging/Waymark.Local/.mcp/server.json`. A test fails when they differ. Commit, and merge into `main`.
2. Build and check the packages. Nothing leaves your computer:

   ```bash
   bash scripts/package.sh
   ```

3. Publish them. **A published version can be hidden, but never replaced or deleted.**

   ```bash
   NUGET_API_KEY=your-key bash scripts/package.sh --push
   ```

   The script pushes the package people install last, so nobody can install a version whose parts are not all there.
4. Wait until nuget.org shows the version (some minutes: it checks every package first), then list it in the [MCP registry](https://registry.modelcontextprotocol.io):

   ```bash
   mcp-publisher login github
   mcp-publisher publish packaging/Waymark.Local/.mcp/server.json
   ```

   The registry reads the `mcp-name` line in the package's README to see that both belong to you. The GitHub account you sign in with must be the one in that name, with the same upper and lower case.

## Previews

A version with a dash, such as `1.0.0-rc.1`, is a preview. Publish it the same way, but leave out the MCP registry (step 4) and the merge into `main`: the README there tells everyone to install the release. Only people who ask get it:

```bash
dotnet tool install -g Waymark.Local --prerelease
```

From then on their update notice and `waymark update` follow newer previews, and the release once it is out.
## Trying a package before it is published

```bash
bash scripts/package.sh
dotnet tool install -g Waymark.Local --version <version> --add-source "$PWD/artifacts/package"
waymark install
```

`waymark install` replaces an installed Waymark and keeps its data, also one that came from a clone. To go back, run `bash install.sh` in the clone. NuGet keeps a copy of every version it has seen: to try a changed package with the same version, remove the tool first (`dotnet tool uninstall -g Waymark.Local`) and add `--no-cache`.
