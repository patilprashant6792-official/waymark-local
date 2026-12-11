# Writing MCP tool descriptions

Rules for the `[Description]` on every Waymark tool and parameter. Target: 5/5 on each dimension of Glama's Tool Definition Quality Score (TDQS) — Purpose, Usage Guidelines, Behavior, Parameters, Completeness, Conciseness — with no more tokens than needed, because every description is sent to the model on each connection.

## Layout

One fixed order, so agents scan the same places on every tool. Labels are plain caps words ending in a colon; drop a block that has nothing to say.

```
<Verb> <resource> <scope>. <What sets it apart from the nearest sibling.>
USE: <when to call it>. Not for <case> (→ sibling_tool).
PARAMS: name: <meaning the schema cannot give>; name: ...
BEHAVIOR: <limits, paging, refusals, partial failure and retry, timing, freshness>.
RETURNS: <shape of the reply, including the empty and error cases>.
```

A tool with actions (cmd_project, memory_recall) puts an `ACTIONS:` block after PARAMS: one line per action with its options and effect.

## Per dimension

| Dimension | What earns 5 |
|---|---|
| Purpose | First sentence: verb + resource + scope. Second: how it differs from the sibling an agent might confuse it with. |
| Usage | `USE:` names the trigger; `Not for` routes each near miss to the right tool by name. |
| Behavior | Only what annotations cannot say: limits and caps, paging, refusals and their reasons, per-item vs all-or-nothing, whether a failed call is safe to retry, timing (first call slow, later instant), freshness (read from disk each call). Never restate annotations ("Reads only", "changes nothing", "destructive"). |
| Parameters | The schema already holds each parameter's format, range and default (TDQS baseline 3). `PARAMS:` adds what the schema cannot: how to choose a value, how parameters combine or exclude each other, what a value changes in the reply. Cover every parameter in a few words each, except `guide`: its schema description (`GuideRules.PropertyDescription`) already says when to set it, and repeating that on every tool costs tokens on every turn. |
| Completeness | `RETURNS:` gives the reply's shape, its empty case and its error case, so no output schema is needed. |
| Conciseness | Short complete clauses. No fact twice, in the description or between description and schema. No examples that repeat a parameter description. No emphasis words (CRITICAL, MUST, PREFERRED) beyond the block labels. |

## One fact, one place

| Fact | Lives in |
|---|---|
| A parameter's format, range, default, example value | the parameter's `[Description]` |
| How parameters relate, when to set one, what it changes | the tool's `PARAMS:` |
| Shared rules (approval, guide flag) | the approval rule: one short clause per tool; the guide flag: its schema description only; the detail lives in the group guide |

## Check before merging

1. Every behavior the old description stated is still stated, in the description or the schema.
2. No sentence restates an annotation or a parameter description.
3. Build, then compare a few descriptions against the latest TDQS feedback on Glama (Admin → TDQS); a new release is needed for a new score.
