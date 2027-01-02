# Connectors

A connector joins one outside app to Waymark. The app gets **an agent of its own**, or [several](#several-agents-for-one-app), and only they use it. Claude never receives the app's tools: it asks an agent, reads a short answer, and asks more in the same conversation.

```text
Claude ── agents(run / ask) ──► wm-context7 ── the app's tools ──► Context7
```

Waymark connects **open apps**: no account, no key, no sign-in. Databases and apps with a sign-in are [planned, not built](design/connections-with-sign-in.md).

## Connect an app

1. Save a model provider key on the **Setup** page: the agents need it. You can connect apps before that. Their agents then say **No provider key**, what they are asked waits in the queue, and it starts by itself once the key is saved.
2. Open **Connectors**, choose **Add an app**, pick one and choose **Install** or **Connect**. The search looks through connected apps and apps to add.
3. The last step shows the exact line Claude is told about it, and things to try.

Claude knows which apps you have not added yet. When a task needs one, a browser for example, it says so and gives you the link; only you can add it.

### Apps that run on this computer

| App | Ask it about | Also needs |
|---|---|---|
| Playwright (Microsoft) | A page in a real browser, also on localhost: what it shows, its console and network | Google Chrome |
| Chrome DevTools (Google) | Speed, Lighthouse scores, accessibility, console errors | Google Chrome |
| Mobile devices (Mobile Next) | The screen, apps and crashes of a simulator, emulator or connected phone | Xcode, or the Android SDK |
| Angular (Google) | Angular's documentation and best practices | |
| Primer (GitHub) | GitHub's design system: components, tokens, icons | |

Waymark installs them itself, one click each, below its data folder:

- **Exactly what was tested.** One version of the app, and its dependencies as they were on the day of the test. The whole list is compared with a checksum before anything is downloaded; a list that differs is not installed.
- **No install scripts.** npm runs no script of any package, and reads none of your npm settings.
- **Node.js is taken care of.** Yours is used when it is new enough. Otherwise Waymark downloads a copy for itself (about 50 MB, checked) and leaves yours alone.
- **It runs only while it is needed.** Waymark starts the program when an agent uses it and ends it after ten quiet minutes. It gets none of Waymark's own environment.
- **Updates are yours to make.** A newer Waymark can bring a newer version; the app's page offers it, and your choices stay.
- **The browsers are separate from yours.** They have no sign-ins and forget everything when they close, and each agent has its own. They can open pages on localhost, but never Waymark's own ports: an agent there could approve its own requests.
- **You can watch a browser.** Playwright and Chrome DevTools work out of sight. Switch on **Show the browser window** on the app's page and a window opens on this computer when an agent uses it. Leave the window alone while the agent works in it; it closes after ten quiet minutes. Waymark's own ports stay blocked.

Such an app is still a program with your rights. Waymark asks before its changes, but cannot limit what the program itself does; that is why this list is short and tested.

### Apps on the internet

| App | Ask it about |
|---|---|
| Context7 | Current documentation of a programming library |
| Microsoft Learn | .NET, Azure and other Microsoft documentation |
| MDN Web Docs | HTML, CSS, JavaScript, web APIs and browser support |
| DeepWiki | How a public GitHub repository works |
| Grep | How real projects use an API: code from public repositories |
| OpenAI Docs | The OpenAI API and its schemas |
| Cloudflare Docs | Workers, DNS, tunnels and storage |
| Svelte, Astro, Bun | The documentation of each |
| Hugging Face | Public models, datasets and papers |
| Exa Web Search | Release notes, issues and articles on the web |

These only look. They are run by their vendors, who may limit how often they answer without an account, or change them.

### Another app

Connects any open MCP server by its address. You give its agent a name and one line on what it is for. Waymark has not tested such an app, and refuses one that asks for a sign-in.

| Where it runs | Address | What Waymark makes sure of |
|---|---|---|
| On the internet | `https` only | It never leads to this computer or your network, also when a public name points there |
| On this computer | `http` or `https`, with `localhost`, `127.0.0.1` or `[::1]` | It uses that one port and nothing else, follows no redirect, and refuses Waymark's own two ports |

For an app on this computer:

- **Start it first**, with MCP over HTTP (streamable HTTP; not stdio, and not the older SSE). Waymark does not start or stop it.
- **Connect only what you trust.** It is a program with your rights. Changes wait for you as always, but whether a tool changes something is the program's own word, and Waymark cannot limit what it does. A browser you run yourself can open Waymark's own pages; the Playwright on the list cannot.
- Other computers on your network are refused.

## What an agent may do

Open the app and choose **Permissions**. Its tools are in two groups, those that look and those that change something; a long group opens with a click. Each agent's own settings have the same choices under **Permissions**, with a search and one switch for all tools of a group; there they are saved together with **Save**. Beside them you read what the agent may do in short, and exactly what Claude is told about it. **Its app** shows the connection, and who else works in it.

| Setting | Effect |
|---|---|
| Look only (default) | The agent does not have the tools that change something |
| Look and change | It has them, and each change waits in the bell until you set a tool to **Run at once** |
| A tool: Off, On, Ask me first, Run at once | Your choice for that one tool |

- The review shows a change **whole**, field by field.
- A tool counts as a change unless the app, or Waymark's own list, says it only reads.
- Waymark reads the app's tool list again when it is over an hour old. A tool that is **new or changed** stays off until you choose.
- A look that fails on a broken connection is tried once more. A change never is: the agent is told it may have happened and looks first. When the app was not reached or refused the call, the agent is told that nothing was changed.
- A call ends after 50 seconds without an answer.
- A waiting change is refused after 10 minutes, like every agent call.

## Several agents for one app

Open the connector and choose **Add an agent**. All of an app's agents work at the same time, so one can answer questions while another prepares a report.

```text
Exa Web Search
 ├─ wm-exa           comes with the connection: general questions
 ├─ exa-releases     every Monday: new releases of the packages you name
 └─ exa-security     looks for known problems of one package at a time
```

| Each agent has its own | They share |
|---|---|
| Name, purpose and instructions | The connection |
| Access, and the choice for each tool | The app's tool list |
| Model, budget, schedule | |
| Conversations and history | |

- **Claude picks by purpose**, so say in one line what makes each one different.
- You write only the agent's job. The rules every agent of an app follows are added when it runs.
- A tool the app adds or changes stays off for each agent until you choose for that agent.
- Two agents that may change things can touch the same item. They are told to look at its state first, but only one should own a kind of change.
- At most 20 agents for one app. How many run at once is `Waymark:Agents:MaxConcurrent` (4 by default) for agents of all kinds.
- You can delete the ones you added. The first goes only with the connection.
- Claude can make one too, for a single piece of work or to stay, when you allow it: see [Agents that Claude creates](agents.md#agents-that-claude-creates). It only looks unless the request asks for changes and you approve that, and then each change still asks you first.

## What is stored

| What | Where, how long |
|---|---|
| What an agent asks the app | Sent to the app's vendor. The agents are told to leave private code, names and keys out of a search, but what you ask can carry them |
| What the app returned | Sent to the agent's model provider. In the transcript and the audit trail only its length; in the conversation's history, encrypted, for 7 days after its last use |
| What the agent asked for | The arguments of each call in the audit trail, like every tool call, and shortened in the transcript |
| The agent's answers | With its tasks, 30 days by default. They can quote what it read |

Claude is told an app's name, what it is for and whether it may change things: never your account.

## When something is wrong

| You see | It means | Do |
|---|---|---|
| "No provider key" | No model provider key is saved, so the agents cannot work | **Add a key** on the page, or **Setup > Agent providers**. Waiting work starts by itself |
| "This app asks for a sign-in" | It is not open to everyone | Not supported yet |
| "Something answers at this address, but not as an MCP server does", "No MCP server answers at this address" | The address is another page of the app | Use the address its documentation names, often one that ends in `/mcp` |
| "The name in the address is not known" | A typing mistake, or no internet connection | Correct it, or check the connection |
| "No secure connection could be made" | The certificate is not valid, or the app does not use https | For an app on this computer, try `http://` |
| "The app did not answer in time" | It took the connection and stayed silent for 30 seconds | Check that it runs, then try again |
| Tools to check | The app added or changed tools | Choose for each under **Permissions** on the app's page |
| "Nothing answers on port ..." | The app on this computer is not running, or uses another port | Start it, or connect its new address |
| "not on the public internet" | The address leads to a private network | Not supported |
| "It needs Node.js ..." | Yours is too old, and there is no copy for this system | Update it from nodejs.org |
| "npm offered other packages than the ones tested" | The list of packages has changed since the test | Nothing was installed. Report it: a new version of Waymark is needed |
| "Its program is not on this computer any more" | Its folder was deleted | **Install again** on the app's page |
| "Port ... is Waymark itself" | An agent's browser tried to open Waymark, which it never may | Open the page yourself |

**Disconnect** stops the app's agents and forgets what you chose for their tools. An app Waymark installed is deleted, with the files it saved. A shipped app keeps its agents, switched off: connecting again switches its first one on, and you switch the others on yourself. An app added by address loses its agents and their conversations.

## For authors: adding an app to the list

One JSON file in `src/Waymark.Connectors/Manifests` per app, read strictly: an unknown field or a broken rule leaves that app out, with the reason in the log. The fields are documented on the records in `src/Waymark.Core/Connectors/ConnectorManifest.cs`.

- Only open apps (`"signIn": { "kind": "none" }`) for now. Try its server without any credentials first: its tool list **and** one call.
- Give it a picture: its logo through `tools/connector-logos/generate.mjs` when Simple Icons has it, otherwise a symbol in `ConnectorIcons.cs`.
- Name every tool under `tools` with its kind. Many servers do not say that a tool only reads, and one nobody describes counts as a change.

**An app that runs here** has a `local` part instead of an `address` (the record `LocalApp`):

| Check before adding one | Why |
|---|---|
| It needs no key, and works without install scripts | Keys wait for the sign-in design; scripts never run |
| It cannot reach Waymark's ports: a browser takes `{blockWaymark}` | Its agent could approve its own requests |
| It writes files only below `{files}`, and its usage reports can be switched off | It runs with the owner's rights |
| Tools that run code outside a page, or return only pictures, have `"hide": true` | An approval could not show what they do; an agent cannot see pictures |
| `node` holds versions it was really started with | What a package claims can be wrong |
| A browser works out of sight by the argument `--headless` or `"headless": true` in its `config` | That is what **Show the browser window** switches off |

For `digest`, resolve the package as of the day in `resolvedOn` (`npm install --package-lock-only --ignore-scripts --before=<day>T00:00:00Z`) and hash the lock with `LocalAppRules.DigestOf`. Then run the live check, which installs every shipped app for real, compares its tools with the manifest and tries to reach a blocked port:

```text
dotnet run --project tests/Waymark.Tests -- -explicit only -class Waymark.Tests.Connectors.ShippedAppsLiveTests
```

A connector Waymark builds itself (a database, say) is another `IConnectorGateway`: the agents, the tool switches, approvals, audit and what Claude is told stay the same.
