# Changelog

All notable changes to codegraph are listed here. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). While the version is 0.x, minor versions may change
the config format or `graph.json` layout; such changes are called out below.

Sections: ✨ Added · 🔄 Changed · ⚠️ Deprecated · 🗑️ Removed · 🐛 Fixed · 🔒 Security

## [Unreleased]

## [0.8.0] - 2026-12-10

### ✨ Added
- 🧾 `--json` on `search`, `show`, `impact`, `path` and `db-usage`: the answer as one JSON object, the same one the
  MCP tools return (indented, a field per line), so scripts can ask many questions in one go.
- 💾 `--out <file>` on the same commands: writes the whole answer to a file - no default `--limit`, no caps on the
  JSON lists - and prints only its first line and where it went. Big answers can be searched instead of read.

### 🔄 Changed
- 🧭 MCP server instructions describe what each tool answers instead of an order to call them in, and now name
  `text_search`, `status` and `report` too; the `source` and `status` descriptions say when to use them.
- 📏 MCP `impact`, `db_usage` and `text_search` no longer flood the caller on a busy node (a table with hundreds of
  users gave answers of 350,000+ characters): they take `limit` and `offset`, always return the totals for the whole
  answer (`impact`: a `summary` by distance, kind and project; `text_search`: linked / not linked and the files with
  the most matches) and list one page - 50, 25 and 40 entries by default instead of up to 2,000. `truncated` says
  there is more. `text_search` also takes `only_unlinked`; `db_usage` lists users in the same order in text and JSON
  (application code, SQL scripts, database objects, then possible) and names at most 3 users per entry point over MCP
  (`through_total` has the count).
- 🚦 `show`, `impact` and `path` end with exit code 1 when a name matches nothing or several things (as `db-usage`
  already did); with `--json` the candidates come as an object with `error` and `candidates`.

### 🐛 Fixed
- 🧵 C# raw string literals (`"""..."""`, also `$"""` and four or more quotes) are read as strings. Their content
  was taken for code, so SQL written that way - the usual form in newer repository classes - gave no `reads` /
  `writes` links at all, and stray "calls" to SQL words. Rebuild to pick it up (the parse cache is refreshed).

## [0.7.1] - 2026-12-05

### ✨ Added
- 🏷️ Clusters have names, built from their structure: their main folders and their most important file, e.g.
  "Web/src + Lib/core + 2 more folders (api.ts)". Files carry them as `cluster_name`; the report's cluster table, the
  "Same cluster" section of file notes, the vault frontmatter and `show` include them.

## [0.7.0] - 2026-12-05

📊 The graph now measures itself: what carries the load, how far a change reaches, and which files belong
together. Plus `impact` filtered by relation, and a way to keep copies such as patch scripts from counting as users.
No parser changes: the first build after upgrading uses the cache. `graph.json` gains new node attributes
(`importance`, `importance_rank`, `dependent_files`, `dependent_projects`, `cluster`, `uncounted`).

### ✨ Added
- ⭐ **Importance**: files, projects and database objects get an importance score (PageRank over the dependency
  links, so a thing counts more when important things use it), stored as `importance` (percentile 0-100) and
  `importance_rank`. The report lists the most important code files, database objects and projects.
- 🌊 **Dependents over every step**: `dependent_files` and `dependent_projects` count everything that depends on a
  file, project or database object without a depth limit, computed once per build (well under a second).
  `impact` and `show` print them, and the MCP `impact` result has them as `all_steps`.
- 🧩 **Clusters**: files that use each other more than they use the rest are grouped (Louvain community detection)
  and numbered in `cluster`. The report lists clusters that span several folders or repositories, and each file's
  vault note links to the rest of its cluster.
- 🔎 **`impact --relation R1,R2`** (MCP: `relations`) follows only the given relations, e.g. `writes` for what
  writes a table, or `calls_api` for the screens that call an endpoint.
- 📝 Vault notes carry the new measures in their frontmatter (for Dataview queries) and a line with the totals.
- 🙈 **`uncounted`** (config, global or per repo, and `"uncounted": true` on an extractor): files and items that
  stay in the graph but don't count as using anything, such as patch scripts that copy the database's own scripts.
  They are left out of importance, dependents, clusters and the report's usage counts ("Most used", "Possibly
  unused", hubs); `impact` counts them in one line instead of listing them and doesn't follow through them.

## [0.6.0] - 2026-11-13

🗂️ Repositories get their own vault pages, so notes and facts about a repository are finally visible in Obsidian.
No parser changes: the first build after upgrading uses the cache.

### ✨ Added
- 🗂️ **Repository pages in the vault**: every repository gets a note under `Repos/` with its path, branch, release,
  areas, solutions, projects, knowledge notes and facts. Links to a repository (from `Home`, areas, solutions and
  concept relations) now open that page instead of `Home`.

## [0.5.0] - 2026-10-30

🎯 Fixes from real-world use: VB6 prepared commands reach their real callers, impact follows knowledge facts, a
tidier `db_usage`, and `search` and `show` filters on the command line. The parsers changed, so the first build
after upgrading reads every file again.

### ✨ Added
- 🔎 **`codegraph search <text>`** (`--kind`, `--repo`, `--limit`): find nodes by part of a name, path or id from
  the terminal, with their ids - as the MCP `search` tool does. `show` takes `--relation`, `--direction in|out|both`,
  `--limit` and `--ids`; `impact` and `db-usage` take `--ids`.
- ✳️ `search` (CLI and MCP) takes `*` patterns like `show`: `*order*line*` finds `Order_Line` and
  `orderLineService`. A search of several words suggests the pattern, since code often joins the words.
- 🧷 **Prepared ADO commands in VB6**: a module-level `X As [New] ADODB.Command` is a `command` node. The procedure
  named in `X.CommandText = "..."` (also inside `With X`) is executed by the command, the routine that sets it up
  `prepares` it (impact does not follow that), and every routine that runs it (`X.Execute`, `rs.Open X`) executes it
  and its procedure (`via` the command). Before, the setup routine was credited with every procedure, and the real
  callers were missing from `impact` and `db_usage`.

### 🔄 Changed
- 🗂️ `db_usage` folds more than 20 entry points into one line per project (count and the first few names), so a
  busy column no longer answers with a page of screens. The JSON result still lists each one and adds
  `entry_points_by_project`.
- 🧠 `impact` (and the entry points of `db_usage`) follow knowledge facts: the subject of a fact depends on its
  object, so a link recorded to fill a gap in the code (a call made at runtime) now counts.

### 🐛 Fixed
- ⌨️ An unknown command-line option is reported as one (`Unknown option for show: --dir`) instead of "Expected one
  name, got 3"; a bad number (`--depth two`) is an error instead of being ignored.
- 🧭 A router push written in a Vue template's event handler (`@click="router.push({ name: 'x' })"`,
  `v-on:click='$router.push("/x")'`) links to its route like one in the script.
- 🧠 `remember` writes a routine as `Type.Member` (or its node id when that is not unique), not as its bare name, which
  breaks once another routine gets the same name; knowledge files can name routines that way.
- 🗃️ `db_usage` counts extractor items that carry SQL (a patch in a patch list, a report definition) and the files
  they come from with the SQL scripts instead of application code.
- ✏️ A column assigned through an accessor (`rs.Fields("x").Value = 1`, `row["x"] = 1`) is a write: `db_usage`
  lists it as "column written by name" with mode `write`, not as a read. Comparisons (`If rs.Fields("x") = 1`) stay
  reads.

## [0.4.0] - 2026-10-29

🧩 MCP for programs and for learning: structured results, database usage with entry points, text search, status,
and knowledge that agents record and review.

### ✨ Added
- 🧩 **Structured MCP results**: every MCP tool also returns its answer as JSON in `structuredContent`, with an
  `outputSchema` per tool in `tools/list`, so a program can use the server without parsing text. Nodes and
  connections have one shape everywhere (id, kind, name, repo, file, line; relation, direction, neighbour, mode,
  line, via). A failed lookup returns the candidate nodes. The text answers are unchanged.
- 🗃️ **`db_usage`** (MCP tool and `codegraph db-usage <name>`): who uses a table, view, procedure or column in one
  answer - the direct users with read / write / exec and file:line, split into application code, SQL scripts and
  database objects; possible users (strings and SQL that name it but were not linked, from the parse cache, marked
  `possible`); and the forms, components, views, client routes and API endpoints above them, found by walking up
  the callers. Made for "used by" panels and rename / drop previews.
- 🔎 **`text_search` MCP tool**: plain text search for a name in the configured repositories (the files a build
  reads, ignore rules respected), for what the graph cannot link - SQL built at runtime, names in config files.
  Each hit is marked as a text match, with the routine it is in and whether the graph already links that routine to
  something of that name.
- 🏷️ **Database names**: `"database"` per repo and `"databases"` per folder in `codegraph.json` put the database a
  script creates on its `db:` / `col:` nodes (`database`, also in `show` and structured results).
- 🩺 **`status` MCP tool**: when the graph was built, its size, and each repository's branch and commit then and now
  (`changed` = rebuild to catch up). Repository nodes now record the `commit` they were built from.
- 📐 Design note for comparing a live database with the repository scripts (`docs/design/live-db-compare.md`):
  the caller takes a catalog snapshot, codegraph compares it with the graph and never connects to a database.
- 📚 **Knowledge files inside each repo**: a repo's own `.codegraph/knowledge.json` (same format as `knowledge.json`)
  is loaded when present, so facts and notes can be committed with the code and are shared by every graph that scans
  that repo. Names in it resolve to that repo's nodes first. `repo_knowledge` in `codegraph.json` sets the file
  names (several allowed, `*` in the file name; `[]` turns it off), so separate graphs can keep separate knowledge.
- 🆔 Facts and notes may name a node by its id (e.g. `db:orders`).
- 🧠 **MCP `remember` tool**: an agent records what it learned and checked - a link the graph misses, what a table
  or setting is for, a rule the user explained - as a fact or note. A node of a repo goes to that repo's knowledge
  file, anything else to the first `knowledge` file. The entry is inserted as text with its source and date as a
  comment, so everything already in the file stays as it was; duplicates are not added, and a second note on a node
  extends the first. The server instructions and the `/graph-ask` skill now tell agents to offer this.
- 🧹 **Knowledge to review**: a new report section lists facts and notes whose name matched a node at the last build
  and matches nothing now (renamed or removed - kept in `codegraph-out/knowledge-state.json`, and listed until the
  entry is fixed), paths that are not in the graph, and facts the graph now links by itself. The build prints how
  many there are, and `/graph-build` mentions them.
- 🔍 **`/graph-review-knowledge` skill**: re-checks every fact and note against the code, oldest first, and proposes
  keep / fix / remove for the user to approve before editing the files.

### 🔄 Changed
- ⚠️ A fact or note naming a path that is not in the graph is skipped and listed under *Knowledge to review*
  instead of becoming a concept note.

## [0.3.0] - 2026-10-25

🤖 MCP server, column-level impact and naming-independent linking.

### ✨ Added
- 🧭 **Client-side routes** (Vue Router style tables): every route is a node (`route:<repo>:<path>`, kind `route`,
  with its name and `meta`, e.g. the permission that guards it) that `routes_to` its component (static or lazy
  import), is contained in its parent route and `redirects_to` its redirect. `<router-link to>`, `:to="{ name }"`
  and `router.push` / `replace` / `navigateTo` (`${...}` matched against `:params`) are `links_to` the route -
  "how does the user get to this screen?" and "which screens link here?"; `impact` does not follow links. A lazy
  `component: () => import(...)` is no longer a function of its own. `show` prints a route's name and meta, and
  `search` finds routes by route name or meta value ("which screens need permission X?").
- 🧱 **Column-level impact**: every column of a table is a node (`col:orders.total`, shown as `Orders.Total`) linked
  to the procedures, views, triggers, code (inline SQL in VB6, C#, JS/TS, C++, PowerShell), report definitions and
  patch scripts that read it, write it (`UPDATE ... SET`, `INSERT (...)`) or alter it (`ALTER TABLE`, also inside
  `IF NOT EXISTS`). `impact Orders.Total` answers "what breaks if I rename or change this column?". A name is
  linked only when it is qualified with a table or alias of its statement, or exactly one table of the statement has
  that column - never guessed. Dynamic SQL a procedure builds in a string (`SET @sql = 'SELECT ...'; EXEC (@sql)`)
  counts too, and `schema.table.column` names resolve. The report shows how many column uses were linked.
- 🤖 **MCP server**: `codegraph mcp` serves the graph to AI assistants (Claude Code, Cursor, VS Code, ...) over
  stdio, with read-only tools `search`, `show` (filter by relation and direction), `impact`, `path`, `source`
  (a definition's code with line numbers) and `report`. Results carry node ids. An ambiguous name returns its
  candidates instead of a guess, an unknown relation or kind lists the valid ones, `report` returns the summary or
  one section, and the graph is reloaded after each `codegraph build`. Setup is in
  `docs/agents.md`.

### 🔄 Changed
- 🎯 `show`, `impact`, `path` (and the MCP tools, `source` too) never guess which node you mean. A name must match
  exactly - node id, name, qualified name or path, ignoring case - or be a pattern with `*` as wildcard
  (`db:order*`, `*OrderLine*`). Several matches, or none, answer nothing and list the candidates with their ids
  (for none: the closest names). Before, a partial name silently picked the first thing that contained it, and an
  ambiguous name was answered for the first match. Use `search` (MCP) to find things by part of their name.
- 📊 "References resolved" in the report only counts guesses - any string that looks like an object name, any
  `x.y(` in SQL - when they link to something, so the rate reflects real references. It is higher than before
  for the same code.
- 📂 The built-in ignores no longer contain `rest-examples`; add it to your own `ignore` if you need it.
- 🧭 `path` follows every relation (also `uses_library`, `released_in`, `opens`, `uses_value`, ...) and prefers a
  one-way chain (A uses ... B, or B uses ... A). A chain that changes direction - two files importing the same
  library - is only shown when there is no one-way chain, and is marked as such. The search stops at `--max-len`
  steps (default 8), not just the output.
- 📦 `impact` lists a file built into more than two projects once, under "(shared files)" with its projects,
  instead of under every project. Reports, patches and other items are grouped by kind under "(other)" instead of
  "(folder ?)".

### 🐛 Fixed
- 🧩 C#: a method right after a `#region`, `#endregion`, `#if` or `#pragma` line was missing from the graph (its
  calls, SQL and implementations were put on the class instead). Preprocessor lines are now ignored when reading
  declarations.
- 📜 In SQL scripts a procedure, view, function or trigger definition ends at its batch's `GO` (as in T-SQL), not at
  the next definition: what a patch script does after the `GO` (e.g. updating a patch-level table) is the script's
  own work and is no longer attributed to the procedure defined before it. Applies to SQL embedded in your own file
  formats too.
- 🗃️ Old-style comma joins (`FROM Orders o, Lines l`) read every listed table, not just the first, and a
  `CREATE TABLE` written on one line keeps all its columns.
- 🧪 .NET test projects (referencing xUnit, NUnit, MSTest or `Microsoft.NET.Test.Sdk`) are marked `test` and are not
  counted as part of a release taken from the branch name.
- 🔗 A .NET reference is only linked to a project that can produce it: `<Reference Include="System" />` (a framework
  assembly, no HintPath) no longer makes every .NET project depend on a VB6 app that happens to be called `System`,
  and assembly/package references only reach .NET projects (or a database project building SQL CLR assemblies),
  native libraries only C/C++ projects.
- 🧭 `path` no longer connects two things through a hub when it has to change direction: two screens in the same
  release, patch, installer or project are not "connected" by that. A chain also never goes down `contains` after a
  call: calling a factory or class does not mean using all of its members (`contains` counts only at the ends - a
  file's own routines first, or a used member's container last). Opening a form or creating an object does run its
  initialisation: after `opens` / `instantiates` a chain continues into the constructor or the VB6 `Form_Load` /
  `Form_Initialize` / `Class_Initialize` events, and `impact` on what those use reaches the code that opens the form.
  A constant used in many places is no hub for mixed chains either.
- 📨 `codegraph mcp` answers a JSON-RPC batch or other non-object with "Invalid request" (-32600), not "Parse error".
- 🆔 A name shaped like a node id (`db:orders`, `sym:...`) is looked up as an id only, ignoring case: one that
  doesn't exist gives "No node has the id ..." instead of silently answering about another node that contains the
  text. MCP `search` reports an unknown `kind` or `repo` as an error with the valid values.
- 🔄 `codegraph mcp` tells you (once, in its next answer) when `codegraph.exe` was updated after the server started,
  since only a restart loads the new code.
- 🗣️ Text such as "Failed to execute backup job" or "Execute the command" no longer counts as a call to a
  procedure named `backup` or `the`: `EXEC name` must be followed by nothing, `;`, a parameter, a comment or the
  next statement. The report's "called but not found" list now shows where each name was first seen.
- 🧮 Column names are no longer reported as missing procedures because they share a procedure prefix: a string read
  through `Fields("x")`, `Item("x")`, `GetOrdinal("x")`, `Field<T>("x")` or `row["x"]` is a column, and so is a
  name that matches a column of a known table, or one passed to a call together with a row, reader or recordset
  variable (your own `GetValue(row, "x")` helper). A string ending in `_` (`"Prefix_" + x`) is not a name.
- 💾 `build` no longer crashes when another program has `graph.json` open (e.g. a running `codegraph mcp`): the
  new graph is written next to it and swapped in, so readers never see a half-written file. If the file is
  locked for good, the build says so instead of printing a stack trace.
- 📂 Built-in ignores no longer skip your own code that merely looks like build output or a library:
  `bin`/`obj` are only skipped next to a project file, `Debug`/`Release`/`x64`/`x86` next to a C++ project or
  solution, and `packages` next to a solution (a JS monorepo's `packages/` is read now). Library copies are matched
  as `jquery.js`, `jquery-*.js`, `jquery.*.js`, so `reactions.js` or `bootstrapper.js` are read, and
  `Reference.cs` is only skipped inside WCF `Service References` folders.
- 🔠 Types and members are found whatever their casing. C#: member access through any field, local or type
  (`orders.Total`, `order.Empty`), casts recognised by their shape `(T)x`, and only C#'s own keywords are skipped.
  C++: `ns::fn()` names its scope whatever the case. TypeScript: lower-case type names link when such a type is
  declared.
- 🔤 Upper-case C functions (`INIT_DEVICE`) are found; macros are recognised by their `#define` or by having no
  return type, not by their casing.
- 🔌 C#: `[DllImport("X.dll")] static extern` is a native call like a VB6 `Declare`: it links to the C/C++ project
  that builds `X.dll` and to the exported function (`EntryPoint` honoured), or to the external library - so "who uses
  this native DLL / function?" covers C# too. A .NET project of the same name is never taken for the native DLL.
- 🌐 C#: calls to an API over `HttpClient` / `WebClient` / RestSharp link to the controller action, also when the
  path is built first (`string query = $"api/Stats/{id}"; client.GetAsync(query)`) - matched against the routes
  like front-end calls, with the verb taken from `GetAsync` / `PostAsync` / ...
- 🧩 C#: type arguments of generic calls are type uses - `services.AddScoped<IOrders, Orders>()` links the startup code
  to both types ("where is this wired up?"), `Query<OrderRow>(...)` to `OrderRow`.
- 🧬 A method that implements an interface method links to it (`implements`), an override to the base method
  (`overrides`): `impact` on an interface method lists the implementations that must change with it.
- 📁 `impact` folds whole files that depend on something (scripts, old patches - no routine names) at the highest
  folder holding 6 or more of them - one line with a count and a few names ("SQL/ (98 files in 22 folders)"); code
  files keep their routine names. MCP says when it capped `depth`, `limit` or another number; "1 thing" instead of
  "1 things".
- 🪟 VB6: `frmOrder.Show` links the caller to the form as `opens` (instead of only "uses type"), and `impact` on a
  form lists where it is opened from.
- 🧭 JS/TS composables and stores: functions defined inside a function (`useOrders() { const load = ... }`) or in a
  store (`defineStore('shop', { actions: { refresh() {} } })`, also setup-style) are its members
  (`useOrders.load`), and `const svc = useOrders(); svc.load()`, `const { load } = useOrders()` and
  `useShop().refresh()` link to them. "Which screens call this API?" now reaches the views through stores and
  services. Shorthand methods in any object literal inside a function are found.
- 🌐 Front-end API calls no longer depend on how functions are named. Calls through well-known HTTP APIs (`fetch`,
  axios/jQuery verbs, `$.ajax`, `url:` options) count as before. A URL passed to any other function - your own
  wrapper such as `orders.create('/orders')` - links when it matches a server route, and is not listed as an
  unmatched call when it doesn't. Router navigation (`router.push`, `navigateTo`, ...) is never an API call, and
  paths like `/2fa/verify` or `/:id/edit` are recognised.
- 🖼️ `impact` includes the views an affected controller action renders: they show its model / ViewBag, so a
  changed action affects the page that displays it.
- 🔗 Razor: a link the user follows (`<a href="@Url.Action(...)">`, `Html.ActionLink`, `<a asp-action>`,
  `location.href = ...`) is `links_to`, not `calls_api`, and `impact` does not follow it - a breadcrumb to the
  dashboard no longer makes every page depend on the dashboard's data. Ajax / fetch URLs, forms and child actions
  stay `calls_api`.
- 🧩 `Url.Action("Edit", "Orders")` in Razor views links to `OrdersController.Edit` by name, also when the action
  has an attribute route that looks different, and never to a controller in another repository.
- 🔗 Front-end calls match API routes whatever the base path (`/api`, `/v1`, `/backend/api`, or a prefix only the
  server has - one that routes of several controllers share), not just a leading `/api`.
- 🌿 More release branch names are understood - `releases/v2.4.1`, `hotfix/2.4.1-rc1`, `R2_4_0`,
  `release/2024-10`, `release-35` - and the branch is also read in git worktrees and submodules (`.git` file).
- 🗃️ SQL functions are found under any schema (`sales.net_total(...)`), not just `dbo`, and a string naming a
  schema-qualified object (`"sales.GetOrders"`) links to it.
- 🎯 A string that only names a stored procedure (`"GetOrders"`, `"cleanup"`) counts as a call only where the
  surrounding routine uses a database API - ADO, ADO.NET, ODBC, Entity Framework, LINQ to SQL, `sqlcmd`/`Invoke-Sqlcmd`, node
  `mssql`/`oracledb` - or when it has one of your `proc_prefixes`. A word like `"test"` in UI code no longer links
  to a procedure that happens to share its name. Works for any naming style.
- 🏷️ A module that both a release branch and `releases.json` put in the same release is counted once (it showed
  as `x2`). A version from `releases.json` replaces the project version taken from the branch.
- 🔓 `publish.ps1` no longer fails while `codegraph mcp` is running: the locked exe is renamed to
  `codegraph.old-*.exe` (removed on a later run) and the new one is copied next to it.
- 🔧 C++ projects take their output file from the linker settings - `/out:` in `.dsp`, the linker's `OutputFile` in
  `.vcproj` and `.vcxproj` (or `TargetName` + `TargetExt`), Release configuration first. An ActiveX control linked as
  `.ocx` is now an `ocx` project and matches the installers and VB6 references that use it.

## [0.2.0] - 2026-10-25

🧱 Your own file formats, enums and constants.

### ✨ Added
- 🧱 **Extractors for your own file formats**: rules in `codegraph.json` (`extractors`) read in-house XML/JSON files -
  report definitions, patch lists, mappings - into graph nodes and links. XPath / JSON paths pick the values; links
  go to existing DB objects, projects, files, symbols or releases, or create nodes; embedded SQL is parsed as T-SQL;
  `pattern`/`replace` rewrite values (e.g. `240100` → release `24.1.0`). Item notes go to `Items/` in the vault and
  the report gets a "Your own file formats" section.
- 🔗 `opens` links from code to extractor items: a string literal naming an item's file (or name) links the routine
  that contains it (`referenced_by`).
- 🏷️ Releases can come from your own files (`"to": "release"`), merged with `releases.json` and release branches.
- 📋 Extractor `lists`: repeated entries shown as a table on an item's note, with the field names as columns - e.g.
  the columns and rows of a lookup table.
- 🔢 **Enums and constants**: VB6 `Enum` blocks; enum members (VB6, VB.NET, C#, TypeScript) and constants (VB6
  `Const`, C# `const`) are nodes with their values. Code that uses them gets a `uses_value` link - including VB6's
  unqualified enum members and public module constants (ambiguous names are skipped). SQL kept in a constant is
  linked from the constant. File notes list their constants and enum values with who uses them.
- 🤖 Guide for using codegraph with AI coding agents (`docs/agents.md`).
- 📝 This changelog; release notes are now taken from it.

### 🔄 Changed
- 📦 Code files now keep their short string literals in the parse cache (for `opens` links); the first build after
  upgrading re-reads every file once.

## [0.1.0] - 2026-10-24

🎉 First public release.

### ✨ Added
- 🔍 **Scanning** of several repositories into one graph, with gitignore-style ignore rules (built-in, per config,
  per repo via `.codegraphignore`), a parse cache keyed by file size and time, and parallel parsing.
- 🧩 **Parsers** for VB6 (`.frm .bas .cls .ctl ...`) and VB.NET, C#, C/C++ (including `.def` exports), T-SQL,
  TypeScript/JavaScript/Vue, Razor, PowerShell/batch, Rust and WiX, plus project and solution files
  (`.vbp .vbg .sln .slnx .csproj .vbproj .vcxproj .vcproj .dsp .sqlproj .wixproj`, `package.json`, `tsconfig`).
- 🔗 **Linking** of calls, instantiation, inheritance and type use; SQL in code strings and stored-procedure names to
  DB objects; procedures/views/triggers to the tables they read and write; foreign keys; VB6 `Declare` to your own
  DLLs; JS/TS imports (relative, `@/`, tsconfig paths, re-exports, your own npm packages); front-end HTTP calls to
  C# controller routes; C# interface calls to implementations; MVC views; installers to what they ship;
  project-to-project dependencies and rollups.
- 📊 **Outputs**: `graph.json`, `GRAPH_REPORT.md` (unused DB objects, orphan files, missing project members,
  procedures called but not found, parse errors) and an Obsidian vault that only rewrites changed notes and
  never touches your own.
- ⌨️ **Commands** `build` (`--full`, `--no-vault`), `show`, `impact` (`--depth`), `path`, `release-snapshot`,
  `init` and `--version`.
- 📚 **Your own knowledge**: `releases.json` (which module versions shipped in which release, also taken from
  release branch names such as `R2.4.0`) and `knowledge.json` (facts and notes shown on generated notes).
- ⚙️ **Configuration** in `codegraph.json` (JSON with comments), including `proc_prefixes` for your stored
  procedure naming.
- 🤖 **Claude Code skills** `/graph-ask`, `/graph-build` and `/graph-release` (`claude-setup/install.ps1`).
- 📦 **Native executables** for Windows, Linux and macOS (x64 and ARM64) on every release; CI runs the tests on all
  three systems.

[Unreleased]: https://github.com/mika76/codegraph/compare/v0.8.0...HEAD
[0.8.0]: https://github.com/mika76/codegraph/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/mika76/codegraph/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/mika76/codegraph/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/mika76/codegraph/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/mika76/codegraph/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/mika76/codegraph/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/mika76/codegraph/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/mika76/codegraph/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/mika76/codegraph/releases/tag/v0.1.0
