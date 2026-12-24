---
name: "end-to-end-code-completion"
description: "Use when the user asks to implement code fully in one pass, built until it compiles with zero errors and with unit tests written, so they can run and test once and return all bugs in one batch to fix together."
---

# End-to-End Completion

The user wants finished code, not a staged rollout. In one pass you write the whole implementation and its unit tests, then build until it compiles with zero errors. That is the hand-off point: the user only has to run the code and test it. They send back every bug at once, and you fix them all in one pass.

The bar is what a strong senior developer would accept in code review: every flow is wired from where it starts to where it ends, nothing is stubbed, the build is clean, and reading the code is enough to say it will run.

## Ground rules

- **Done = clean build + unit tests written.** The code and its tests compile with zero errors (Step 4). Building, restoring packages and type-checking are part of your job.
- **Build; don't run.** Don't start the app, run migrations, or run the test suite unless the user asks: running and testing is the user's step.
- **Phases don't exist.** Don't stop after "phase 1", don't ask "shall I continue?", don't leave "next steps" for yourself. Finish all the work in this run.
- **No placeholders.** No `TODO`, `NotImplementedException`, `pass`, `// existing code`, mock returns, hard-coded sample data standing in for real logic, or "wire this up later".
- **Don't guess APIs.** Check every external package call (names, parameters, return types, async or not) against the version the project pins, with Waymark `pkg_*` tools when connected, otherwise the official docs. Check every internal call against the real code.
- **Follow the codebase.** Use its patterns, naming, layering, DI style, error handling, logging and config conventions before your own defaults.
- **Ask only when it would change the design.** For a real ambiguity in the data model, public contract or anything hard to undo, ask before you write code. For anything smaller, take the conventional choice, note the assumption and keep going.

## Step 1: Map the system before writing

Read enough of the codebase to answer these:

1. Entry points: routes and controllers, MCP tools, jobs, CLI commands, UI pages, event handlers.
2. How a request moves through the layers (endpoint → service → repository/client → storage) and where each piece is registered (DI container, router, module index, tool registry, menu or nav config).
3. Config sources (appsettings, env vars, `.env`, secrets, feature flags) and how they bind to typed options.
4. Data: schemas, migrations, Mongo collections, indexes, seed data.
5. Shared contracts: DTOs, API clients, frontend types, OpenAPI specs, enums that have to stay in sync across layers.

Then write down, in your reasoning, the **flow inventory**: every user-visible and system flow this change touches, including error, empty and permission-denied paths. This list is your definition of done.

## Step 2: Implement every layer of every flow

For each flow in the inventory, write every layer it touches in the same pass:

- **Data:** model or entity, migration or collection setup, indexes, repository methods and the queries they actually run.
- **Domain/service:** business logic, validation, authorization checks, transactions and rollback, idempotency where it matters.
- **Integration:** external calls with timeouts, cancellation, bounded retries for idempotent calls only, and error mapping.
- **API:** endpoint, request and response DTOs, input validation, status codes, the same error shape as existing endpoints, auth attributes or policies.
- **Client/UI:** API client method, types, state, and the loading, empty, error and success states, plus form validation, disabled states during submit, and navigation or menu entries so the page can be reached.
- **Wiring:** DI registrations, route registration, module exports and imports, tool or handler registration, config keys added to **every** environment file plus the options binding, and feature flags.
- **Observability:** structured logs on failures and key business events with correlation IDs, and no secrets or personal data in them.
- **Tests:** unit tests for every new or changed service, domain, validation and mapping unit: happy path, error paths and edge cases (empty, invalid, missing, unauthorized, huge), with dependencies replaced in the codebase's existing mocking style. Follow the repo's test framework, layout and naming. If it has no tests, add a test project with the ecosystem's standard framework (xUnit for .NET, Vitest or Jest for JS/TS, pytest for Python) and note it as an assumption. Tests are built in Step 4, not run.

In existing code, keep the current behaviour unless the task changes it. If you change a signature, update **every** caller.

## Step 3: Close the loop (static verification)

Run every check below against the code you wrote, before the first build and again after each round of build fixes. The compiler can't see wiring, config, flow or contract errors; these checks do. Catching compile errors here also saves build rounds.

### Compile-level checks (by reading)
- Every new symbol is defined, imported or `using`-ed, and spelled the same everywhere.
- Every signature change has been made at all call sites; search for each one, don't rely on memory.
- Types line up across boundaries: nullability, async (`Task<T>` / `Promise<T>` awaited, no sync-over-async), generics, enum values.
- Interfaces are fully implemented; abstract members are overridden.
- No duplicate definitions, no circular imports, no missing package references (`.csproj`, `package.json`, `requirements.txt` / `pyproject.toml`).
- Language rules: C# `async` methods return `Task`; Python awaits inside `async def`; TS strict-null rules; React hooks follow the rules of hooks.

### Wiring checks
- Every new service, repository, client and options class is registered with the right lifetime, and no singleton depends on a scoped service.
- Every new endpoint, tool, job or page is registered and reachable, and the UI can actually navigate to it.
- Every config key read in code exists in each environment's config, with the same key name and section path.
- Every DB object the code uses (table, column, collection, index) is created by a migration or setup script.
- Middleware and auth order is correct for the new routes.

### Flow trace (do this for each flow in the inventory)
Walk it from the trigger to the final visible result, one hop at a time:
- **Input:** the UI or caller sends field X → the DTO has X with the same name and casing in serialization → validation accepts valid X and rejects invalid X → the service receives X.
- **Processing:** every branch returns or throws something definite; nothing falls through silently; resources are released on every path.
- **Persistence:** the write lands where the read expects it (same table or collection, key and tenant scoping).
- **Output:** the response shape matches what the client parses → the UI renders it → the state refreshes or invalidates so the change shows up.
- **Failure:** the dependency is down, the input is invalid, the user is unauthorized, the record is missing, or the input is empty or huge → each case gives a defined, user-readable result, and nothing is swallowed.

If a hop can't be traced to real code, the loop is open. Close it.

### Consistency checks
- Names, routes, query keys, event names and config keys are the same on both sides of each boundary.
- Frontend types mirror backend DTOs, enums included.
- Multi-tenant and RBAC scoping is applied on every query and mutation, not only on the main path.
- Search the new code for `TODO`, `FIXME`, `NotImplemented`, `throw new Exception("`, `console.log`, `print(` and leftover debug output.

## Step 4: Build and fix until clean

1. Find the build command: the workspace's build command in Waymark when connected (read that workspace's `waymark_guide`), else the repo's own: `dotnet build` on the solution; the `build` script plus `tsc --noEmit` for JS/TS; the configured type checker (mypy, pyright) for Python, else `python -m compileall`. Build every project the change touches, test projects included. Where there is no compile step, the project's type check and lint count as the build.
2. Restore packages first if needed (`dotnet restore`, `npm ci` / `npm install`, `pip install`). Install only dependencies the project already declares or that this change added.
3. Build. Collect **every** error in the output, not just the first, and group them by root cause.
4. Fix each at its root, then re-run the Step 3 checks on what you changed, since a fix can break a caller.
5. Rebuild. Repeat until zero errors. Also fix warnings your change introduced; leave pre-existing warnings alone and mention them.
6. Never get green by suppressing: no `#pragma warning disable`, `@ts-ignore`, `any`, `# type: ignore`, null-forgiving `!` over a real null risk, deleted code or tests, or loosened compiler settings. These hide the bug until the user's run.

Stop rules:
- The same error survives 3 fix attempts → leave it, keep fixing the others, and report it with the full error text and what you tried.
- The build can't run (no toolchain, no access to the project, a dependency that won't restore) → say so in one line, finish with the Step 3 checks only, and mark the report **not built**.
- An error in code this change didn't touch that existed before → fix it only if it blocks the build, and report it either way.

## Step 5: Report

Keep the report short and shaped like a PR:

1. **Files changed:** a tree or list of every file created or modified, each with one line on why.
2. **Code:** full contents, one block per file headed by its path (or confirm the edits were applied in place).
3. **Flow inventory:** each flow with a ✔ once it has been statically traced end to end.
4. **Build result:** the commands run and the final result (0 errors, N warnings), plus the errors fixed along the way, one line per root cause.
5. **Tests written:** each test file and what it covers. Built, not run.
6. **Assumptions:** each decision you made without asking.
7. **Things to run first:** commands the user must run before testing (migrations, new env vars or secrets, seed scripts), plus the command that runs the unit tests.
8. **Test checklist:** a numbered list of concrete things to try, one or more per flow and including the failure paths, so the user can collect every bug in a single run.
9. **Not verified:** say plainly that the app and the tests were not run (and that nothing was built, if Step 4 couldn't run), and list the spots most likely to break at runtime (unfamiliar APIs, reflection or serialization edge cases, DI lifetimes, environment-specific config).

Don't claim it works. Claim only what the build and the static review established.

## Step 6: Fix the bug batch

When the user sends back the bugs:

1. Number every reported item. Group them by root cause; several symptoms often come from one bug.
2. For each root cause, find the real fault from the error text, stack trace or behaviour plus the code. Don't patch the symptom.
3. **Look for the same fault elsewhere**: the same mistake in sibling files, other flows or other layers. Fix those too, and list them as "found while fixing #N".
4. Apply every fix in one pass. Where a bug can be unit-tested, add or update a test that would have caught it. Re-run the Step 3 checks on everything the fixes touched, callers included, then rebuild to zero errors (Step 4).
5. Report: a table of bug # → root cause → fix → files, then the extra issues found, the build result, and a short re-test checklist covering only what changed.

If an item can't be diagnosed from what you were given, ask for exactly the log, stack trace or reproduction steps you need for that item, and still fix all the others in the same reply.
