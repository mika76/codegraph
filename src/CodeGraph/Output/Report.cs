using System.Globalization;
using CodeGraph.Analysis;
using CodeGraph.Model;
using CodeGraph.Scan;

namespace CodeGraph.Output;

/// <summary>Markdown health report: counts, hubs, most-used DB objects and things that look wrong.</summary>
public static class Report
{
    public static readonly string[] DbKinds = ["db_table", "db_view", "db_proc", "db_function", "db_trigger", "db_type", "db_synonym"];

    private static string Cell(object? c) =>
        Convert.ToString(c, CultureInfo.InvariantCulture)!.Replace("|", "\\|").Replace("\n", " ");

    private static List<string> Table(string[] headers, IReadOnlyCollection<object?[]> rows)
    {
        if (rows.Count == 0) return ["_none_", ""];
        var res = new List<string>
        {
            "| " + string.Join(" | ", headers) + " |",
            "|" + string.Join("|", headers.Select(_ => "---")) + "|",
        };
        res.AddRange(rows.Select(r => "| " + string.Join(" | ", r.Select(Cell)) + " |"));
        res.Add("");
        return res;
    }

    private static List<object?[]> Rows<T>(IEnumerable<T> items, Func<T, object?[]> f) => items.Select(f).ToList();

    private static string Fmt(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    public static string BuildReport(Graph g, IReadOnlyDictionary<string, int> stats, IReadOnlyDictionary<string, int> unresolved,
        IReadOnlyList<ParseError> errors, IReadOnlyList<string> warnings, IReadOnlyList<string>? review = null)
    {
        var v = new Views(g);
        var nodes = g.Nodes;
        stats ??= new Dictionary<string, int>();
        var o = StringComparer.Ordinal;
        var outp = new List<string> { "# Codegraph Report", "" };

        void Sec(string title, List<string> lines, string? intro = null)
        {
            outp.Add($"## {title}");
            outp.Add("");
            if (intro is not null) { outp.Add(intro); outp.Add(""); }
            outp.AddRange(lines);
        }

        // ---- summary
        var kinds = new Counter<string>();
        foreach (var n in nodes) kinds.Add(n.Kind);
        var rels = new Counter<string>();
        foreach (var e in g.Edges) rels.Add(e.Relation);
        var langs = stats.Where(kv => kv.Key.StartsWith("files_", StringComparison.Ordinal))
            .Select(kv => (Name: kv.Key[6..], Count: kv.Value)).OrderByDescending(x => x.Count).ToList();
        int tot = stats.GetValueOrDefault("refs_total"), res = stats.GetValueOrDefault("refs_resolved");
        double pct = tot > 0 ? 100.0 * res / tot : 0;
        var lines = new List<string>
        {
            $"- Source files: {langs.Sum(x => x.Count)}  |  nodes: {nodes.Count}  |  edges: {g.Edges.Count}",
            $"- References resolved: {Fmt(res)} of {Fmt(tot)} ({pct.ToString("F1", CultureInfo.InvariantCulture)}%) - the rest are mostly " +
            "framework/library calls and local variables that have no target in the scanned code",
        };
        if (stats.GetValueOrDefault("column_uses") is > 0 and var cu)
            lines.Add($"- Column uses linked: {Fmt(cu)} (procedures, views, code and reports reading or writing a table column)");
        lines.AddRange(["", "**Files per language**", ""]);
        lines.AddRange(Table(["Language", "Files"], Rows(langs, x => [x.Name, x.Count])));
        lines.AddRange(["**Nodes per kind**", ""]);
        lines.AddRange(Table(["Kind", "Count"], Rows(kinds.MostCommon(), kv => [kv.Key, kv.Value])));
        lines.AddRange(["**Edges per relation**", ""]);
        lines.AddRange(Table(["Relation", "Count"], Rows(rels.MostCommon(), kv => [kv.Key, kv.Value])));
        var extra = stats.Where(kv => !kv.Key.StartsWith("files_", StringComparison.Ordinal) && !kv.Key.StartsWith("refs_", StringComparison.Ordinal)
                                      && !kinds.ContainsKey(kv.Key))
            .OrderBy(kv => kv.Key, o).ToList();
        if (extra.Count > 0)
        {
            lines.AddRange(["**Other counters**", ""]);
            lines.AddRange(Table(["Counter", "Value"], Rows(extra, kv => [kv.Key, kv.Value])));
        }
        Sec("Summary", lines);

        // ---- projects
        var prows = new List<object?[]>();
        foreach (var p in nodes.Where(n => n.Kind == "project")
                     .OrderBy(n => n.Str("repo") ?? "", o).ThenBy(n => (n.Str("area") ?? "None").ToLowerInvariant(), o)
                     .ThenBy(n => n.Name.ToLowerInvariant(), o))
        {
            var fs = v.ProjectFiles(p.Id);
            prows.Add([p.Name, p.Str("ptype") ?? "", p.Str("lang") ?? "", p.Str("version") ?? "", p.Str("area") ?? "",
                fs.Count, fs.Sum(f => g.GetNode(f)!.Int("loc") ?? 0), MissingMembers(p).Count]);
        }
        Sec("Projects", Table(["Project", "Type", "Lang", "Version", "Area", "Files", "LOC", "Missing members"], prows));

        // ---- most used DB objects
        // copies the config marks uncounted (patch scripts ...) do not count as users
        bool Counts(string id) => g.GetNode(id) is not { } x || !Metrics.IsUncounted(g, x);
        var use = new List<(int Nf, int Nobj, string Kind, string Name)>();
        foreach (var n in nodes)
        {
            if (!DbKinds.Contains(n.Kind)) continue;
            var srcs = v.DbUsers.TryGetValue(n.Id, out var du) ? du.Keys.Select(k => k.Src).Where(Counts).ToHashSet() : [];
            int nf = srcs.Count(s => s.StartsWith("file:", StringComparison.Ordinal));
            use.Add((nf, srcs.Count - nf, n.Kind[3..], n.Name));
        }
        use = use.OrderBy(x => -x.Nf).ThenBy(x => -x.Nobj).ThenBy(x => x.Name.ToLowerInvariant(), o).ToList();
        Sec("Most used database objects (top 25)",
            Table(["Object", "Kind", "Using files", "Using DB objects"], Rows(use.Take(25), u => [u.Name, u.Kind, u.Nf, u.Nobj])));

        // ---- hubs
        var hubs = v.FileIn.Select(kv => (N: kv.Value.Keys.Count(Counts), F: kv.Key)).Where(x => x.N > 0).OrderBy(x => -x.N).ThenBy(x => x.F, o).Take(25).ToList();
        Sec("Hub code files (top 25 by distinct files using them)",
            Table(["File", "Repo", "Used by files", "LOC"],
                Rows(hubs, h => [g.GetNode(h.F)!.Str("path"), g.GetNode(h.F)!.Str("repo"), h.N, g.GetNode(h.F)!.Int("loc") ?? 0])));

        // ---- importance, dependents, clusters (Analysis/Metrics)
        if (nodes.Any(n => n.Has(Metrics.ImportanceRank)))
        {
            const string intro = "Ranked by importance: PageRank over the dependency links, so a thing counts more when important " +
                                 "things use it. \"Depend on it\" counts every step (what `impact` finds without a depth limit).";
            List<Node> Top(Func<Node, bool> which, int n) => nodes.Where(x => which(x) && x.Int(Metrics.ImportanceRank) is not null)
                .OrderBy(x => x.Int(Metrics.ImportanceRank)).Take(n).ToList();
            static object? Dep(Node x) => x.Int(Metrics.DependentFiles);
            static object? DepP(Node x) => x.Int(Metrics.DependentProjects);
            Sec("Most important code files (top 25)",
                Table(["File", "Repo", "Other files depending on it", "In projects", "Cluster"],
                    Rows(Top(x => x.Kind == "file", 25), x => [x.Str("path"), x.Str("repo"), Dep(x), DepP(x), x.Int(Metrics.Cluster)])), intro);
            Sec("Most important database objects (top 25)",
                Table(["Object", "Kind", "Files depending on it", "In projects"],
                    Rows(Top(Metrics.IsDb, 25), x => [x.Name, x.Kind[3..], Dep(x), DepP(x)])));
            Sec("Most important projects (top 15)",
                Table(["Project", "Repo", "Files outside it depending on it", "Other projects"],
                    Rows(Top(x => x.Kind == "project", 15), x => [x.Name, x.Str("repo"), Dep(x), DepP(x)])));
            Sec("Clusters that cross folders", ClusterLines(nodes),
                "Groups of files that use each other more than they use the rest (community detection on file dependencies). " +
                "A cluster spread over several top-level folders or repositories is coupling the folder layout does not show.");
        }

        // ---- possibly unused DB objects
        var unused = nodes.Where(n => DbKinds.Contains(n.Kind)
                                      && !v.InOf(n.Id).Any(e => e.Relation is not ("defines" or "alters" or "contains") && Counts(e.Source)))
            .Select(n => (Kind: n.Kind[3..], n.Name)).OrderBy(x => x.Kind, o).ThenBy(x => x.Name, o).ToList();
        var ul = Table(["Kind", "Object"], Rows(unused.Take(200), x => [x.Kind, x.Name]));
        if (unused.Count > 200) { ul.Add($"_... and {unused.Count - 200} more_"); ul.Add(""); }
        Sec($"Possibly unused database objects ({unused.Count})", ul,
            "Nothing in the scanned code reads, writes, executes or references these. Treat as candidates only: dynamic SQL, " +
            "other repositories, reports, jobs and external applications may still use them." +
            (nodes.Any(n => n.Bool(Metrics.UncountedKey)) ? " Uncounted files and items (see \"uncounted\" in the config) may touch them." : ""));

        // ---- missing procs
        var ex = (unresolved ?? new Dictionary<string, int>()).Where(kv => kv.Key.StartsWith("exec:", StringComparison.Ordinal))
            .Select(kv => (Name: kv.Key[5..], Count: kv.Value)).OrderBy(x => -x.Count).ThenBy(x => x.Name, o).ToList();
        var seenAt = g.Meta["unresolved_at"] as System.Text.Json.Nodes.JsonObject;
        if (ex.Count > 0)
            Sec($"Stored procedures called from code but not found ({ex.Count})",
                Table(["Procedure", "Calls", "First seen"], Rows(ex.Take(200), x => [x.Name, x.Count, seenAt?["exec:" + x.Name]?.ToString() ?? ""])),
                "These names are executed in code but no CREATE statement was found in the scanned repositories.");

        // ---- extractors (your own file formats)
        var items = nodes.Where(n => n.Str("extractor") is not null)
            .GroupBy(n => (Extractor: n.Str("extractor")!, n.Kind)).OrderBy(gr => gr.Key.Extractor, o).ThenBy(gr => gr.Key.Kind, o)
            .Select(gr => (gr.Key.Extractor, gr.Key.Kind, Count: gr.Count())).ToList();
        if (items.Count > 0)
        {
            var xl = Table(["Extractor", "Kind", "Items"], Rows(items, x => [x.Extractor, x.Kind, x.Count]));
            var miss = (unresolved ?? new Dictionary<string, int>()).Where(kv => kv.Key.StartsWith("extract:", StringComparison.Ordinal))
                .Select(kv => (Name: kv.Key[8..], Count: kv.Value)).OrderBy(x => -x.Count).ThenBy(x => x.Name, o).ToList();
            if (miss.Count > 0)
            {
                xl.AddRange(["", "Links that matched nothing (give the link a `kind` to create nodes for them, or a `to`):", ""]);
                xl.AddRange(Table(["Extractor: link", "Times"], Rows(miss.Take(100), x => [x.Name, x.Count])));
            }
            Sec("Your own file formats", xl, "Items read by the extractors in codegraph.json.");
        }

        // ---- orphans
        var orph = nodes.Where(n => n.Kind == "file" && n.Bool("orphan"))
            .Select(n => (Repo: n.Str("repo") ?? "", Path: n.Str("path") ?? "", Loc: n.Int("loc") ?? 0))
            .OrderBy(x => x.Repo, o).ThenBy(x => x.Path, o).ThenBy(x => x.Loc).ToList();
        var ol = Table(["Repo", "File", "LOC"], Rows(orph.Take(200), x => [x.Repo, x.Path, x.Loc]));
        if (orph.Count > 200) { ol.Add($"_... and {orph.Count - 200} more_"); ol.Add(""); }
        Sec($"Orphan source files ({orph.Count})", ol, "Source files that no project file lists as a member.");

        // ---- missing members
        var mp = nodes.Where(n => n.Kind == "project" && MissingMembers(n).Count > 0)
            .OrderBy(n => -MissingMembers(n).Count).ToList();
        if (mp.Count > 0)
        {
            var ml = new List<string>();
            foreach (var p in mp.Take(50))
            {
                var m = MissingMembers(p);
                ml.Add($"### {p.Name} ({m.Count})");
                ml.Add("");
                ml.AddRange(m.Take(50).Select(x => $"- `{x}`"));
                if (m.Count > 50) ml.Add($"- ... and {m.Count - 50} more");
                ml.Add("");
            }
            if (mp.Count > 50) ml.Add($"_... and {mp.Count - 50} more projects_");
            Sec($"Projects with missing members ({mp.Count})", ml,
                "Files listed in the project file that were not found on disk (not checked out, deleted or excluded).");
        }

        // ---- errors & warnings
        errors ??= [];
        warnings ??= [];
        if (errors.Count > 0)
        {
            var el = errors.Take(200).Select(e => $"- `{e.Repo}` `{e.Rel}`: {e.Message}").ToList();
            el.Add("");
            Sec($"Parse errors ({errors.Count})", el);
        }
        else Sec("Parse errors (0)", ["_none_", ""]);
        review ??= [];
        Sec($"Knowledge to review ({review.Count})", review.Count > 0 ? [.. review.Select(r => $"- {r}"), ""] : ["_none_", ""],
            review.Count > 0
                ? "Facts and notes in your knowledge files that no longer match the code, or that the graph now links by itself. " +
                  "Fix or remove them (or ask an agent to, e.g. with /graph-review-knowledge)."
                : null);
        if (warnings.Count > 0)
        {
            var wl = warnings.Select(w => $"- {w}").ToList();
            wl.Add("");
            Sec($"Warnings ({warnings.Count})", wl);
        }
        else Sec("Warnings (0)", ["_none_", ""]);
        return string.Join("\n", outp).TrimEnd() + "\n";
    }

    /// <summary>A cluster is "mixed" when its biggest folder holds less than this share of its files.</summary>
    private const double MixedShare = 0.8;

    /// <summary>Clusters (with at least 5 files) spread over several folders or repositories, biggest first.</summary>
    private static List<string> ClusterLines(IReadOnlyList<Node> nodes)
    {
        var clusters = nodes.Where(n => n.Kind == "file" && n.Int(Metrics.Cluster) is not null)
            .GroupBy(n => n.Int(Metrics.Cluster)!.Value).ToList();
        var rows = new List<object?[]>();
        int mixed = 0;
        foreach (var c in clusters.OrderByDescending(c => c.Count()).ThenBy(c => c.Key))
        {
            var files = c.ToList();
            var folders = files.GroupBy(f => $"{f.Str("repo")}/{f.Str("area") ?? "?"}")
                .Select(gr => (Name: gr.Key, Count: gr.Count())).OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
            int repos = files.Select(f => f.Str("repo")).Distinct().Count();
            if (files.Count < 5 || (repos == 1 && folders[0].Count >= MixedShare * files.Count)) continue;
            mixed++;
            if (rows.Count >= 30) continue;
            var key = files.Where(f => f.Int(Metrics.ImportanceRank) is not null).OrderBy(f => f.Int(Metrics.ImportanceRank))
                .Take(3).Select(f => f.Name);
            rows.Add([c.Key, files.Select(f => f.Str(Metrics.ClusterName)).FirstOrDefault(s => s is not null), files.Count, repos,
                string.Join(", ", folders.Take(4).Select(x => $"{x.Name} ({x.Count})")) + (folders.Count > 4 ? $" +{folders.Count - 4}" : ""),
                string.Join(", ", key)]);
        }
        var res = new List<string>
        {
            $"{clusters.Count} clusters of {Metrics.MinCluster}+ files ({Fmt(clusters.Sum(c => c.Count()))} files); {mixed} of them cross folders.", "",
        };
        res.AddRange(Table(["Cluster", "Name", "Files", "Repos", "Folders (files)", "Key files"], rows));
        if (mixed > rows.Count) { res.Add($"_... and {mixed - rows.Count} more_"); res.Add(""); }
        return res;
    }

    private static List<string> MissingMembers(Node p) =>
        p.Data["missing_members"] is System.Text.Json.Nodes.JsonArray a ? a.Select(x => x?.ToString() ?? "").ToList() : [];
}
