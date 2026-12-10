# Using codegraph with AI coding agents

AI coding agents (Claude Code, Cursor, Copilot, Codex, Gemini CLI, Aider, ...) normally learn a codebase by
searching it file by file. That works inside one project, but falls apart for questions like "what breaks if I
change this stored procedure?" when the answer is spread over VB6 forms, a C# API, a Vue front end and SQL scripts
in several repositories - the agent greps for a name, misses SQL inside strings, can't see which app a shared file
is compiled into, and burns a lot of context doing it.

codegraph gives the agent the answer in one command: every caller, reader, writer and app, with file and line
numbers to check. The agent then reads only the few files that matter.

## How an agent should use it

1. **Ask the graph first**, through the [MCP server](#mcp-server-the-graph-as-tools) when it is set up, otherwise
   with the command line (from the folder with `codegraph.json`):

   | Question | Command |
   |---|---|
   | What is it called exactly (find its id)? | `codegraph search "part of the name" [--kind K] [--repo R]` |
   | What is X, where is it defined, what does it use, what uses it? | `codegraph show "X" [--relation R] [--direction in\|out] [--ids]` |
   | What breaks if I change X? (grouped by application) | `codegraph impact "X" --depth 3` |
   | How does A reach B? | `codegraph path "A" "B"` |

   `X` can be a project, file, routine (`frmOrder.cmdPlace_Click`, `OrderRepository.GetById`), table, stored
   procedure, view, API route or installer. The name must match exactly (id, name, qualified name or path, any
   case), or use `*` as a wildcard. If it matches several things (many apps have a `frmMain`) or nothing, the tool
   answers nothing and lists the candidates with their ids - repeat the command with the right one.

   For many questions at once, script it: every query command takes `--json` (the same object the MCP tool
   returns; exit code 1 with `error` and `candidates` when the name picks no node) and `--out <file>` (the whole
   answer in a file, without the default limits, to search instead of reading it all), e.g.
   `foreach ($p in $procs) { codegraph impact $p --json --out "impact\$p.json" }`.
2. **Verify in the source.** Every result has `path:line`. Open the important ones before answering or editing:
   the parsers are pattern-based, so a link can occasionally be wrong, and some links are missing (see below).
3. **Mention the blind spots** when they matter: calls through untyped variables (VB6 `Object`/`Variant`, late
   binding, reflection), SQL or URLs assembled at runtime, and anything ambiguous (skipped, never guessed).
4. **Rebuild after changing code**: `codegraph build` takes a few seconds when little changed.
5. **Record what the graph didn't know.** When the agent establishes something the graph can't show - a call made
   through a URL built at runtime, what a table or setting is for, a rule the user explains - it offers to record it
   as a fact or note with the `remember` tool (or by editing the knowledge file). Facts about a repo's nodes go to
   that repo's `.codegraph/knowledge.json`, committed with its code, so the next session and everyone else who
   graphs that repo know it too. Only checked facts belong there; a link that is missing again and again points
   to a parser gap instead.
6. **Keep the knowledge current.** The report's *Knowledge to review* section lists entries that lost their node
   (renamed or removed) or that the graph now links by itself. Now and then, re-check the entries against the code
   (oldest first; `remember` dates each one) and propose fixes or removals to the user.

## MCP server: the graph as tools

`codegraph mcp` is a [Model Context Protocol](https://modelcontextprotocol.io) server. Any MCP client (Claude
Code, Claude Desktop, Cursor, VS Code / Copilot, Codex, Gemini CLI, ...) can then query the graph through tools
instead of running the executable and reading its output. The client starts the server and talks to it over
stdin/stdout. Nothing listens on the network. The server reads the graph, the report, and the source files that
the `source` tool shows; the only thing it writes is a fact or note added with `remember`, to a knowledge file.

| Tool | Arguments | Returns |
|---|---|---|
| `search` | `query`, `kind?`, `repo?`, `limit?` | matching nodes with their ids: exact matches first, then names starting with the text |
| `show` | `name`, `relation?`, `direction?` (`in`/`out`/`both`), `limit?` | the node and its connections, each with the neighbour's id; e.g. who writes a table: `relation=writes, direction=in` |
| `impact` | `name`, `depth?`, `relations?`, `limit?`, `offset?` | everything that depends on it, grouped by project and file; when there is more than `limit` (50), the totals by distance, kind and project and the nearest `limit` |
| `path` | `from`, `to`, `max_len?` | the shortest chain connecting two nodes; one-way chains first, a chain that changes direction only as a marked fallback |
| `source` | `name`, `context?`, `max_lines?` | the definition's source lines with line numbers, read from the repository |
| `db_usage` | `name`, `depth?`, `possible?`, `limit?`, `offset?` | who uses a table, view, procedure or column: direct users with read / write / exec and file:line (linked), possible users (strings and SQL naming it that were not linked), and the forms, components, views, routes and API endpoints above them |
| `report` | `section?` | the summary of `GRAPH_REPORT.md` and its list of sections, or one section (e.g. `orphan`, `not found`) |
| `text_search` | `text`, `repo?`, `whole_word?`, `limit?`, `offset?`, `only_unlinked?` | plain text matches of a name in the scanned files (ignore rules respected), each with the routine it is in and whether the graph already links that routine to something of that name - for dynamic SQL the graph missed |
| `status` | - | when the graph was built, its size, and each repository's branch and commit then and now (`changed`: rebuild to catch up) |
| `remember` | `subject`, `relation?` + `object?` or `note?`, `source` | adds a fact or note to the subject's repo knowledge file (`repo_knowledge`), or to the first `knowledge` file for anything else; comments and entries already there are kept, `source` is written as a comment, and it shows up after the next build |

`search` is the fuzzy step; the other tools act on one node and never guess. Their `name` is a node id (printed in
`{braces}`), an exact name, qualified name or path (any case), or a pattern with `*` as wildcard (`db:order*`,
`*OrderLine*`). A name that matches several things or nothing returns the candidates with their ids, and the agent
calls again with the id it means. The server loads
`graph.json` on first use and loads it again after a `codegraph build`, so it never has to be restarted. Output
longer than 40,000 characters is cut, with a hint to narrow the query.

A busy node (a table hundreds of routines use) does not flood the caller: `impact`, `db_usage` and `text_search`
always return the totals for the whole answer - `impact` a `summary` by distance, kind and project, `db_usage` its
`counts` and `entry_points_by_project`, `text_search` `linked_total`, `unlinked_total` and the `files` with the most
matches - and list `limit` entries (50, 25 and 40 by default; text and structured result hold the same ones).
`truncated` says there are more: call again with `offset`, raise `limit` (up to 2,000), or narrow the question
(`relations`, a smaller `depth`, `repo`, `only_unlinked`). The command line has `--out <file>` for the whole answer.

Register it with Claude Code. The config path tells the server where the graph is, and `--scope user` makes it
available in every session, whatever folder it starts in:

```powershell
claude mcp add codegraph --scope user -- C:\src\codegraph\publish\codegraph.exe mcp --config C:\src\codegraph\codegraph.json
```

Other clients take the same command in their MCP settings, usually as JSON like this (`.mcp.json` for a project in
Claude Code, `.cursor/mcp.json` in Cursor, `.vscode/mcp.json` with `"servers"` in VS Code):

```json
{
  "mcpServers": {
    "codegraph": {
      "command": "C:\\src\\codegraph\\publish\\codegraph.exe",
      "args": ["mcp", "--config", "C:\\src\\codegraph\\codegraph.json"]
    }
  }
}
```

The server logs to stderr; the MCP client shows those lines in its server log.

### Structured results (for programs)

Besides the text, every tool returns the same answer as JSON in `structuredContent`, and `tools/list` gives each
tool's `outputSchema`. A program that runs `codegraph mcp` as a child process can read that instead of parsing text.
Two shapes recur everywhere:

- **node**: `{ id, kind, name, qual?, repo?, file?, file_id?, path?, line? }` - `file` is the repository-relative
  path of the node's file (a file's own path for a file), `file_id` that file's node id.
- **connection**: `{ relation, direction, id, node, count, mode?, line?, via?, dynamic?, version? }` - `direction` is
  `out` (this node points at the neighbour) or `in`; `id` and `node` are the neighbour; `mode` is `read`, `write`,
  `exec`, `alter`, `define`, `reference` or `trigger` on links to a database object or column; `line` is the first
  place the link was seen; `dynamic` marks SQL built in a string.

| Tool | `structuredContent` |
|---|---|
| `search` | `{ query, total, results: [node], truncated }` |
| `show` | `{ node, attributes, connections: [connection], groups: [{ relation, direction, total, listed }] }` |
| `impact` | `{ node, depth, total, summary: { by_distance, by_kind, projects, by_project }, offset, truncated, affected: [node + { distance, projects }] }` (`limit` listed, nearest first) |
| `path` | `{ from, to, found, one_way, steps: [{ relation, direction, id, node }] }` |
| `source` | `{ node, full_path, start_line, end_line, lines: [text], more_lines }` or `{ node, problem }` |
| `report` | `{ section?, text, sections: [heading] }` |
| `db_usage` | `{ target, depth, possible_checked, counts, users: [user], entry_points: [entry], entry_points_by_project, offset, truncated }` (see below) |
| `text_search` | `{ query, total, files_searched, files_with_hits, linked_total?, unlinked_total?, files: [{ repo, file, hits, unlinked? }], offset, truncated, hits: [{ repo, file, file_id, line, column, text, confidence: "text", node?, linked? }] }` |
| `status` | `{ version, graph: { path, generated, modified_utc, nodes, edges }, report, cache, repos: [{ name, path, exists, branch, commit, current_branch, current_commit, changed }] }` |
| `remember` | `{ recorded, message }` |

A failed call (`isError: true`) returns `{ error, candidates? }`, with the matching or closest nodes when a name
did not pick exactly one. A capped argument adds `notes`.

`db_usage` (also `codegraph db-usage <name> [--depth N]`) is made for a "used by" panel or a rename / drop preview:

- **user**: `{ id, node, confidence, layer, relation?, mode?, line?, via?, dynamic?, count?, file?, file_id?, text?,
  reason?, projects? }`. `confidence` is `confirmed` (a resolved link in the graph: `relation`, `mode`, first `line`)
  or `possible` (a reference that names the target but was not linked: `file`, `line`, `text` as written, `reason`,
  e.g. "name in a string", "column in SQL with several tables", "column read by name", "column written by name"). Possible users come from the
  parse cache (`cache.json` next to `graph.json`); `possible_checked` is false without it. Routines that already
  have a confirmed link are not repeated as possible. `layer` is `app` (application code), `script` (a SQL file, or an extractor item such as a patch that carries SQL, or the file it comes from) or
  `database` (a procedure, view, trigger or table).
- **entry point**: `{ id, node, kind, distance, confidence, through, through_total?, routes?, projects? }` - `kind` is `form`,
  `component`, `view`, `route` or `api` (a method with routes; `routes` like `GET /orders/{}`). It is found by
  walking up the callers of each user for up to `depth` steps (default 4); `distance` 0 means the user is in that
  form or is that endpoint. `through` lists the users it was reached from; it is `possible` when only possible
  users lead there.
- **entry_points_by_project**: `[{ project, count }]`, most first (an entry in a file of several projects counts in
  each). With more than 20 entry points the text answer shows only these lines, with the first few names.
- **counts**: `{ confirmed, possible, confirmed_app, confirmed_script, confirmed_database, entry_points }`.

A new `graph.json` is picked up automatically, but a new `codegraph.exe` is not: the running server keeps the code
it started with. After installing or publishing a new version, restart the MCP server (or the client session). The
server says so in its next answer when it notices a newer executable on disk.

## Claude Code: the bundled skills

`claude-setup/` contains three skills. Install them into the codegraph folder's `.claude/`:

```powershell
.\claude-setup\install.ps1
```

| Skill | What it does |
|---|---|
| `/graph-ask <question>` | answers "who uses / what breaks / how is it connected" questions with `show` / `impact` / `path`, checks the source lines, and answers grouped by app with `file:line` references and blind spots |
| `/graph-build` | rebuilds the graph and summarises `GRAPH_REPORT.md`: resolved %, parse errors, unmatched API calls, orphan files; proposes ignore patterns for vendored or generated folders |
| `/graph-release <request>` | records or reviews releases: `release-snapshot`, editing `releases.json`, "which version of X is in release Y" |

The installer also adds a `settings.json` that allows `./publish/codegraph.exe *` without a permission prompt.
The skills expect the executable at `publish/codegraph.exe` inside the codegraph folder - where `publish.ps1` puts
it. If you downloaded a release, unzip it into `publish/` (or change the path in the skill files).

Skills only load in sessions started in the codegraph folder. To use the graph from sessions in your code
repositories too, add instructions as described next.

## Any agent: add instructions to the workspace

Agents read an instructions file at the start of a session: `CLAUDE.md` (Claude Code), `AGENTS.md` (Codex,
Cursor, Copilot, Gemini CLI and others), `.cursor/rules/*.mdc` (Cursor), `.github/copilot-instructions.md`
(Copilot). Put a short block like this in the file at the root of the folder that holds your repositories, so
every session opened there knows about the graph:

```markdown
## Code graph
A cross-repo code graph of these repositories is maintained with codegraph in `C:\src\codegraph`.
For "who uses / what breaks / how is X connected" questions, run from `C:\src\codegraph`:
`.\publish\codegraph.exe show "<name>"`, `.\publish\codegraph.exe impact "<name>"`,
`.\publish\codegraph.exe path "<a>" "<b>"` - then verify the important results in the source before answering.
After code changes, rebuild with `.\publish\codegraph.exe build`.
Blind spots: late binding / untyped variables, SQL and URLs built at runtime.
When you establish something the graph doesn't show (a link it misses, what a table or setting is for, a rule the
user explains), offer to record it: the `remember` MCP tool, or by hand in that repo's `.codegraph/knowledge.json`
(facts `[subject, relation, object]`, notes `"name": "text"`; keep the comments, add `// source (date)` above the
entry). Only record what you checked or were told. If the build report lists "Knowledge to review", fix or remove
those entries with the user's approval.
```

Give the agent permission to run the executable without asking (in Claude Code, an `allow` rule such as
`Bash(./publish/codegraph.exe *)` in `.claude/settings.json`), since it only reads code and writes to its own
output folder and vault.

## Reading `graph.json` directly

For questions the commands don't cover, an agent can load `codegraph-out/graph.json` with a short script.
It has three parts:

```jsonc
{
  "meta":  { "generated": "...", "repos": [...], "stats": {...}, "unresolved": {...}, "unresolved_at": {...} },
  "nodes": [ { "id": "db:orders", "kind": "db_table", "name": "Orders", "file": "file:Shop:Database/Tables/dbo.Orders.sql", "line": 1, ... } ],
  "edges": [ { "source": "sym:Shop:OrderEntry/frmOrder.frm#frmOrder.cmdPlace_Click", "target": "db:orders", "relation": "reads", "count": 2, "line": 41 } ]
}
```

- **Node ids**: `repo:<name>`, `area:<repo>:<top folder>`, `proj:<repo>:<project file>`, `sln:<repo>:<file>`,
  `file:<repo>:<path>`, `sym:<repo>:<path>#<Type>.<Member>`, `db:<object>` (lower case, without `dbo.`),
  `ext:<library>`, `rel:<version>`, `concept:<name>`, `col:<table>.<column>` (lower case, kind `column`, named
  `Table.Column`), `route:<repo>:<path>` (a client-side route, kind `route`), `item:<kind>:<name>` and
  `fileref:<name>` (your own file formats).
- **Meta**: `stats` (counts, `refs_total` / `refs_resolved`), `unresolved` (names that matched nothing, by kind:
  `exec:<proc>`, `db:<object>`, `api:<VERB /route>`, ...) and `unresolved_at` (where each missing procedure was first
  called, `Repo: path:line`).
- **Common node fields**: `kind`, `name`, `repo`, `path` (files, projects), `file` + `line` (symbols, DB objects),
  `lang`, `signature`, `projects` (files: the projects that build them), `routes` (controller actions).
- **Edge relations**: `contains`, `calls`, `instantiates`, `uses_type`, `inherits`, `implements` / `overrides`
  (a member to the interface or base member it implements), `calls_native`, `includes`,
  `imports`, `uses_component`, `calls_api`, `renders`, `mentions`, `uses_value` (enum members, constants),
  `reads`, `writes`, `executes`, `references` (foreign key), `triggers_on`, `defines`, `alters`, `depends_on`,
  `uses_library`, `uses_code_of`, `ships`, `released_in`, `links_to` (a page link to an action or a client route -
  not followed by `impact`), `routes_to` / `redirects_to` (client routes), `opens` (a VB6 form shown from code, or one of your
  items named in code), and for your own formats `defined_in` and whatever relations your extractors name. `count` is how often it occurs; `line` the first place; `via` extra detail (e.g. `recordset`,
  `implementation`, the raw URL of an API call).

Example - every routine that writes to the `Orders` table, in PowerShell:

```powershell
$g = Get-Content codegraph-out\graph.json -Raw | ConvertFrom-Json
$g.edges | Where-Object { $_.target -eq 'db:orders' -and $_.relation -eq 'writes' } | Select-Object source, line
```

or with `jq`:

```bash
jq -r '.edges[] | select(.target == "db:orders" and .relation == "writes") | .source' codegraph-out/graph.json
```
