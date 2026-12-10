# codegraph

A C# tool (.NET, compiled to one native exe with Native AOT, no NuGet packages at runtime) that parses several
repositories into one cross-repo knowledge graph (`codegraph-out/graph.json`), a report
(`codegraph-out/GRAPH_REPORT.md`) and an Obsidian vault. No LLM calls; deterministic; parse cache in
`codegraph-out/cache.json`. Made for legacy-heavy codebases that tree-sitter tools can't read (VB6, T-SQL, WiX, ...).
Machine- and company-specific context is in `CLAUDE.local.md` (git-ignored) when present.

Build the exe with `.\publish.ps1` (-> `publish\codegraph.exe`; the native link step needs the VS C++ workload and
the script puts `vswhere.exe` on PATH). Run: `.\publish\codegraph.exe build [--full] [--no-vault] | search <text> | show <name> [--relation R] [--direction in|out|both] [--ids] |
impact <name> [--depth N] [--relation R1,R2] | path <a> <b> | db-usage <name> | mcp | release-snapshot <ver> | init`
(the query commands also take `--json` and `--out <file>`: `QueryOutput`, delivered by `Commands.Deliver`). Without the native toolchain:
`dotnet run --project src\CodeGraph -c Release -- <command>`.
Config: `codegraph.json` (JSON with comments: repos, ignores, vault, `releases.json`, `knowledge.json`,
`proc_prefixes`). These three files are the user's own and git-ignored; `codegraph init` writes the examples from
`src/CodeGraph/Examples`. Projects target `net10.0`.

## How to work here
- **Git, commit often**: prefer small, working commits (one logical change each, tests pass, tool still runs).
- **Changelog**: every user-visible change gets a line under `## [Unreleased]` in `CHANGELOG.md` (✨ Added / 🔄 Changed /
  🐛 Fixed / 🗑️ Removed headings; start each line with a fitting emoji). To release: rename it to `## [x.y.z] - date`, add a new empty `[Unreleased]`, update the links at
  the bottom, commit, then tag `vx.y.z` and push - the Release workflow uses that section as the release notes.
- **Save tokens**: hand self-contained subtasks (searching/reading many files, checking parser output, reviewing
  the report) to a subagent on a cheaper model when that is good enough; keep design work here.
  Parallel agents that write code should use worktrees (builds lock `obj/`), then merge their branches.
- **Public repo**: never put real company/product/table/folder names or our version numbers into tracked files
  (code, comments, tests, docs, changelog);
  use neutral examples.

## Architecture (`src/CodeGraph`, tests in `tests/CodeGraph.Tests`)
- `Cli.cs` (argument parsing) -> `Commands.cs` (build / show / impact / path / release-snapshot). `Config.cs` loads
  `codegraph.json` (source-generated System.Text.Json, snake_case keys, paths relative to the config file).
- `Scan/` - `Scanner` walks repos with `IgnoreRules` (built-in + configured, gitignore-ish, case-insensitive, `**/`,
  `!`), picks a parser via `ParserRegistry` (by extension/file name), parses in parallel, caches by size+mtime.
  **Bump `Scanner.ParserVersion` whenever a parser's output changes**, otherwise stale cache is used.
- `Parsers/*Parser.cs` - each `static FileFacts Parse(string relPath, string text)`. `Model/Facts.cs`: `FileFacts`
  (lang, symbols, refs, loc, project, solution), `Symbol` (name, kind, line, parent, visibility, lines, signature),
  `Ref` (from = routine, from_parent = type, kind, name, line, qual/qual_type for member calls, mode for SQL, via),
  `ProjectInfo`/`LibRef`/`SolutionInfo`. Language-specific extras live in `X` (a `JsonObject`, snake_case keys,
  e.g. symbol `routes`/`bases`/`key`, file `imports`/`exports`/`component`/`globals`, ref `verb`/`lib`/`raw`).
  Parsers: Vb6 (frm/bas/cls/ctl, also VB.NET), CSharp (types, methods, routes from attributes), Cpp (+ .def exports),
  Sql (objects, columns, FKs, read/write/exec), JavaScript (TS/JS/Vue SFC, imports, re-exports, HTTP endpoints,
  package.json -> project, tsconfig paths), PowerShell/batch, Project (vbp vbg sln slnx csproj vbproj vcxproj vcproj
  dsp sqlproj wixproj), Wix (installer, features, shipped files, services), Razor (cshtml), Rust.
  `Text/`: `Scrub` (blank comments/strings, same length, returns string literals), `SqlText` (SQL refs in strings,
  `ObjectKey`), `Routes.Normalize`, `LineIndex`, `SourceText.Read` (UTF-8/UTF-16/1252).
  Inline SQL in strings becomes DB refs everywhere (`EXEC name` only when followed by a call shape; parsers join a
  routine's string pieces with `SqlText.PieceSeparator`). Identifier-like strings become `literal` refs;
  `Scan/DbAccess` marks them `X["db"]` when the enclosing routine uses a data-access API (library names only) and
  `X["column"]` when they read a column (`Fields("x")`, `row["x"]`, passed with a DataRow/reader). The builder links
  a literal to a proc only if marked db or it has a `proc_prefixes` prefix. `SqlText.Columns` (Text/SqlColumns.cs)
  splits SQL into statements and yields column candidates (qualified via aliases, read / write in UPDATE SET and
  INSERT lists / alter after ALTER TABLE); every SQL site emits them as `column` refs (`SqlText.ColumnRefs`), and the
  builder links them to `col:` nodes only when the qualified table or exactly one statement table has the column.
  **No naming conventions**: never decide by casing, underscores or name shape of the user's code - use language
  keywords, library/framework APIs and structure. Guesses are "candidates" (`literal`, SQL `x.y(`, endpoints with
  `X["candidate"]`, lower-case TS types): they link only when they resolve, never count as unresolved.
  `ExtractorParser` reads files matched by an `extractors` rule (XPath / JSON paths -> `X["items"]`, embedded SQL via
  the SQL parser); `Scan/CodeStrings` keeps short code string literals (`X["strings"]`) for `opens` links.
- `Build/Builder*.cs` - files -> projects (member lists, SDK-style globbing, project refs, merged duplicate project
  files) -> symbols & indexes -> routes -> libraries (own OCX/COM/DLL/npm outputs become project->project
  `depends_on`) -> reachability -> extractor items (`Builder.Items.cs`: item nodes `item:<kind>:<name>`, their links,
  `fileref:` nodes, releases) -> ref resolution -> `opens` links from code strings -> rollups. `Build/Paths.cs`: case-insensitive path keys
  (`Paths.Key`), Windows semantics everywhere.
  Resolution rule: candidates must be visible (caller's project + referenced projects); prefer same file, then
  same project; ambiguous matches are skipped, never guessed. DB objects are global (`db:<name>`).
  JS: imports resolved to files (relative, tsconfig paths, `@/`->src, internal npm package entry, re-exports).
  HTTP: `endpoint` refs matched to controller routes (`calls_api`); up to 3 leading fixed segments may be dropped
  from the call, or from the route when routes of 2+ controllers share that prefix (a real base path). Razor
  `Url.Action` endpoints (`X["conventional"]`) resolve to `<Ctrl>Controller.<Action>` in the same repo first.
  C# interface calls also link to implementations.
- `Model/Graph.cs` - nodes/edges whose attributes are `JsonObject`s (written as-is to graph.json).
- `Analysis/Metrics.cs` - whole-graph measures run by `build` after knowledge is applied, stored on file / project /
  DB nodes: `dependent_files`/`dependent_projects` (transitive dependents with `impact`'s rules and no depth limit:
  SCC condensation of `GraphQuery.ReverseDeps` + bit sets; tests check it against `Reach` on random graphs),
  `importance`/`importance_rank` (PageRank over `DepRels` minus `ships`, excess over the teleport floor summed over
  contained nodes), `cluster` + `cluster_name` (main folders + most important file) on files (Louvain, resolution 2, on file-level code links). Report sections, vault
  frontmatter/"Same cluster", `show` and `impact` read these attributes. `impact --relation` filters `ReverseDeps`.
  `uncounted` (config patterns, per repo too, and extractors with `uncounted: true`) marks files/items in
  `Builder.Uncounted()`; `Metrics.IsUncounted` (the node or its file) keeps them out of the measures, the report's
  usage counts and impact lists (`Reach` does not follow through them; `GraphQuery.Split` counts them).
- `Knowledge/` (releases.json, releases from git branch names, knowledge.json facts/notes plus per-repo `repo_knowledge` files whose names resolve in that repo first, release-snapshot; `KnowledgeWriter` inserts a fact/note as text so comments survive; `KnowledgeReview` compares names with the last build via `codegraph-out/knowledge-state.json` for the report's "Knowledge to review"),
  `Output/Views.cs` (rollups for output), `Output/Obsidian.cs` (vault: a note per repo, area, project, solution, file,
  DB object, library, release, concept, item; links to a repo open `Repos/<name>`; manifest-based sync, only rewrites
  changed notes, never touches user notes), `Output/Report.cs`, `Query/` (show/impact/path/search/source; names resolve
  exactly - id, name, qual or path, any case - or as a `*` pattern, never by partial match: `GraphQuery.Resolve`).
  `graph.json` is written to a temp file and swapped in (readers like the MCP server never see a partial file).
- `Mcp/McpServer.cs` - `codegraph mcp`: MCP over stdio (JSON-RPC 2.0, one message per line, hand-written, no SDK);
  every tool returns text plus `structuredContent` (built in `Query/Structured.cs`, schemas in `OutputSchema`);
  tools search/show/impact/path/source/db_usage/report/text_search/status wrap `GraphQuery` (`db_usage`: `Query/DbUsage.cs`, possible
  users from the parse cache via `Query/RefIndex.cs`), `remember` writes via `KnowledgeWriter`; reloads graph.json when its mtime changes.
  stdout is protocol only - log to stderr.

Node ids: `repo:`, `area:Repo:TopFolder`, `proj:Repo:relpath`, `sln:`, `file:Repo:rel`, `sym:Repo:rel#Type.Member`,
`db:<object>`, `col:<table>.<column>` (kind `column`), `route:<repo>:<path>` (client routes, Parsers/JsRoutes.cs), `ext:<lib>`, `rel:<version>`, `concept:`, `item:<kind>:<name>`, `fileref:<name>`. Main edge relations: contains, calls, instantiates,
uses_type, inherits, implements, overrides, calls_native, includes, imports, uses_component, calls_api, renders, mentions, uses_value, reads, writes,
executes, prepares (VB6 setup of a module-level ADODB.Command, kind `command`; impact does not follow it), references (FK), triggers_on, defines/alters, depends_on, uses_library, uses_code_of, ships, released_in, routes_to, redirects_to, links_to, opens.

## Working on the tool
- No runtime NuGet packages; everything must work under Native AOT. JSON: source-generated contexts or
  `JsonNode`; never `JsonArray.Add<T>`/`JsonValue.Create<T>` with non-JsonNode values (cast to `(JsonNode?)`).
  IL2026/IL3050 are errors in the app, and tests run with JSON reflection disabled to catch this.
- Regex via `[GeneratedRegex]`. Parsers are regex/lexer based on purpose (no compiler). Precision over recall:
  link only to things that exist.
- After changing anything: `dotnet test CodeGraph.slnx`, then `.\publish.ps1; .\publish\codegraph.exe build` and check
  `GRAPH_REPORT.md` (resolved %, unmatched API calls, orphan files, missing project members, parse errors) and
  spot-check a few notes / `show` results against the source.
- A change to what agents are told (MCP instructions, tool descriptions, skills) can be measured: `eval/README.md`
  (same questions, several models, before/after exe; questions and results stay in the git-ignored `eval/local/`).

## Known gaps / ideas (not done yet)
- URLs built at runtime (string concatenation, jsonp helpers) are not matched to API routes. VB6 late binding
  (Object/Variant) is not followed. CI runs the tests on Windows, Linux and macOS, but real use is on Windows.
- Possible next steps: compare two releases as a diff report; per-release change lists
  from git; HTML viewer.
