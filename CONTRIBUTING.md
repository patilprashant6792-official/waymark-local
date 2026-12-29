# Contributing

Thanks for taking a look. Waymark is a small project, so keep changes small and easy to read.

## Before you start

- Open an issue first for anything bigger than a bug fix, so we can agree on the idea before you spend time on it.
- Security problems go through [SECURITY.md](SECURITY.md), not a public issue.

## Build

You need Windows 10 or 11 or macOS 14 or later, git and the .NET 10 SDK (the installer adds the SDK for you). Waymark runs on both systems; a test that only applies to one system returns early on the other.

```powershell
git clone https://github.com/patilprashant6792-official/waymark-local.git
cd waymark-local
dotnet build Waymark.slnx -c Release
```

The build should finish with 0 errors and 0 warnings. To try your change in a running copy, run `install.cmd`; it builds the working tree and restarts Waymark.

## Branches

`main` is the latest release. Work happens on `develop`, so start there:

```powershell
git switch develop
git switch -c feature/short-name
```

Use `feature/` for something new and `fix/` for a bug. [docs/packaging.md](docs/packaging.md#branches) explains how `develop` becomes a release.

## Tests

Every change comes with unit tests in `tests/Waymark.Tests` (xUnit) that cover its scenarios, error and edge cases included. Run the whole suite before you push; it needs no accounts or keys:

```powershell
dotnet test --solution Waymark.slnx
```

Then use the feature yourself, and say in the pull request what you tried and on which system.

## Pull requests

- Open it against `develop`. GitHub suggests `main`, so change the base branch.
- One idea per pull request, with a short description of what changed and why.
- Follow the style of the code around your change. Prefer plain, readable code over clever code.
- Update the page in `docs/` if your change alters what users see or what a setting does.
- Add a line under `## Unreleased` at the top of [CHANGELOG.md](CHANGELOG.md) if users will notice your change. Leave the version number alone; it changes with the release.
- UI changes: build pages from the `Ui` and `Patterns` components, no inline styles or colours, and run `powershell -ExecutionPolicy Bypass -File scripts/ui-check.ps1` before you push.
- Do not add secrets, personal paths or machine names to code, docs or screenshots.

## License

By contributing you agree that your contribution is released under the [MIT License](LICENSE), like the rest of the project.
