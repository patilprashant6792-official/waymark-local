# To do: connections that need a sign-in

**Status:** parked by the owner on 25 December 2026. Nothing here is built or promised. Design first, then code.

## The decision

| | |
|---|---|
| **Now** | Waymark ships only connectors to **open apps**: no account, no key, no sign-in. The page for another app takes open ones only |
| **Later** | Connections with a sign-in, designed anew and as a whole: how Waymark identifies itself, signs in, picks an account or site, keeps and renews access, and shows when something is wrong |
| **First of those** | **Connectors Waymark builds itself**: SQL Server, PostgreSQL, MongoDB and the like. Vendor apps (Jira, Slack, Gmail, ...) come after |
| **Separate** | Cloud platforms (AWS, Google Cloud, Azure) have a plan of their own |

**Why.** The first version treated a sign-in as one setting of a connector. Live, that was not enough: with Atlassian, the owner never got to choose a site or app. Signing in the way Claude does it takes deliberate design, not one more field.

## What is known

**Atlassian** (from its documentation and forums, December 2026; not reproduced here):

- Access is given for one site (cloud ID), so choosing a site is part of the sign-in.
- An organisation's admin decides which return addresses may be used. Atlassian lists `localhost` and `127.0.0.1` as supported, but an admin can switch that list off. The owner's failure may be this, or something else: **find out first**.
- Signing in with an API token exists, but an admin has to allow it.

**How Claude connects** (from its documentation):

- It has one fixed, public return address, `https://claude.ai/api/mcp/auth_callback`, which vendors can allow by name.
- It has a published identity: a client ID metadata document. It uses that when the vendor's server supports it, otherwise it registers itself (dynamic client registration), otherwise the user enters a client of their own.
- The sign-in runs on Anthropic's servers, so it works from any device. Claude Code is the exception: it signs in on the user's computer, with an identity of its own and a local return address.

Waymark today resembles Claude Code: a local return address, and it registers itself each time. It has no published identity.

## Questions the design must answer

1. **Identity.** Does Waymark publish a client ID metadata document under a domain of its own? Who keeps that domain running for an open-source program?
2. **Return address.** Only this computer, or also through the owner's tunnel, so a sign-in can be done from a phone? What does each open to attack?
3. **Choosing.** Where does the owner pick the account, site, workspace or database, and can one app be connected twice (work and private)?
4. **Renewing.** Several agents share one sign-in, and many vendors accept a refresh token once. Who renews, and what do the others do meanwhile?
5. **Permissions.** How do the vendor's scopes match "Look only" and "Look and change"? Can Waymark ask for less first and for more later?
6. **Failure.** What does the owner see when an admin blocks Waymark, a sign-in ends, or access is taken back in the app?
7. **Teams.** What changes when several people share one Waymark?

## Waymark's own connectors: questions for databases

- **Connection strings:** a setup page with separate fields, encrypted like every secret, never shown again, never in a log, an answer or a prompt.
- **Look only must be real:** a read-only login plus a read-only transaction, not a check of the SQL text alone.
- **Limits:** time, rows and size per query, and cancelling on the server.
- **Masking:** which columns an agent never sees (passwords, personal data), set by the owner and applied before anything reaches a model.
- **Changes:** the exact statement and the number of rows it would touch, shown before approval.
- **Private networks:** a database is usually on `localhost` or a private address, which vendor connectors refuse on purpose. This needs a rule of its own, not a hole in that one.
- **Shape:** each is another `IConnectorGateway`. The hub takes one gateway today, so choosing between several has to be added.

## What is parked in the code

| Part | State |
|---|---|
| Eight connector files: Better Stack, Gmail, Jira and Confluence, Linear, Notion, Sentry, Slack, SonarQube Cloud | Moved to [parked-connectors](parked-connectors), outside the build. Addresses and instructions are worth reusing; the sign-in parts are not settled |
| Sign-in engine: `McpConnectorGateway` (OAuth), `ConnectorAttempt`, the `/connectors/callback` route, encrypted secrets, renewal in `ConnectorHub` | Still compiled and tested, but nothing Waymark ships or offers leads to it. Keep, change or replace it as part of the design |
| Sign-in fields on the connect page | Still there for the engine, not shown for open apps |

## Before any code

1. Reproduce the Atlassian failure and write down which step fails.
2. Decide the seven questions above, with the owner.
3. Threat model: stolen tokens, a forged return, a vendor's server that lies, an agent talked into a change.
4. Build one database connector end to end, then one vendor app, before adding a second of either.

## Sources

- [Atlassian: control the MCP server's settings](https://support.atlassian.com/security-and-access-policies/docs/control-atlassian-mcp-server-settings/), [supported domains](https://support.atlassian.com/security-and-access-policies/docs/available-atlassian-mcp-server-domains/), [OAuth 2.1](https://support.atlassian.com/atlassian-rovo-mcp-server/docs/configuring-oauth-2-1)
- [Claude: authentication for connectors](https://claude.com/docs/connectors/building/authentication)
