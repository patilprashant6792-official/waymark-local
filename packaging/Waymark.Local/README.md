# Waymark

<!-- mcp-name: io.github.patilprashant6792-official/waymark-local -->

**Give Claude your real codebase, not a guess of it.**

Waymark is a free, open-source MCP server that runs on your own Windows PC or Mac. It gives Claude a memory of how your code flows, the real API of every package at the version you use, and commands that wait for your approval. It works with claude.ai, Claude Desktop, Claude Code and other MCP clients.

It can also run a team of background agents on your Anthropic API key. They keep that memory true, report to you on one wall, and can read a shell script for you before you approve it.

> **Warning:** Waymark gives an AI real access to your computer. There is no sandbox: what you approve runs as you. Read [how you stay in charge](https://github.com/patilprashant6792-official/waymark-local/blob/main/docs/safety.md) before you install.

## Install

You need Windows 10 or 11, or macOS 14 or later, and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet tool install -g Waymark.Local
waymark install
```

**Mac says `command not found: waymark`?** Your terminal does not look in .NET's tools folder yet. Run this once, then `waymark install` again:

```bash
echo 'export PATH="$PATH:$HOME/.dotnet/tools"' >> ~/.zprofile && source ~/.zprofile
```

On Windows, open a new terminal instead.

`waymark install` starts Waymark in the background, makes it start when you sign in, and opens its page at <http://localhost:47100>. Add the folders Claude may work in under **Workspaces**.

## Connect Claude

- **claude.ai**, on any device: follow the steps on Waymark's **Setup** page.
- **Claude Code:** create a key on **Access keys**, then run

  ```bash
  claude mcp add --transport http --scope user waymark http://localhost:47101/mcp --header "Authorization: Bearer YOUR_ACCESS_KEY"
  ```

- **Claude Desktop and other clients that start a command:** create a key on **Access keys**, then add

  ```json
  {
    "mcpServers": {
      "waymark": {
        "command": "waymark",
        "args": ["mcp"],
        "env": { "WAYMARK_ACCESS_KEY": "YOUR_ACCESS_KEY" }
      }
    }
  }
  ```

  If the client does not find `waymark`, give the full path: `~/.dotnet/tools/waymark` on macOS (written out, without `~`), `%USERPROFILE%\.dotnet\tools\waymark.exe` on Windows.

Then give Claude the prompts: **Setup > Prompts for Claude** copies the main one and downloads the skills. They teach Claude to use Waymark well, and Waymark tells you when an update changed them.

## Commands

| Command | What it does |
|---|---|
| `waymark install` | Installs Waymark for you, or puts this version in place of the installed one. Your data stays. |
| `waymark update` | Gets the newest version from nuget.org and installs it |
| `waymark open`, `start`, `stop`, `status` | What they say |
| `waymark mcp` | Connects an MCP client on this computer to the running Waymark |
| `waymark uninstall` | Removes Waymark and keeps your data; `--remove-data` deletes that too |

To remove the command itself as well, run `dotnet tool uninstall -g Waymark.Local` after `waymark uninstall`.

[Documentation, source and issues](https://github.com/patilprashant6792-official/waymark-local)
