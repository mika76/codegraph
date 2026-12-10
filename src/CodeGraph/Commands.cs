using System.Diagnostics;
using System.Text.Json.Nodes;
using CodeGraph.Analysis;
using CodeGraph.Build;
using CodeGraph.Knowledge;
using CodeGraph.Model;
using CodeGraph.Output;
using CodeGraph.Query;
using CodeGraph.Scan;

namespace CodeGraph;

/// <summary>
/// How a query command answers: as text or as JSON (the MCP tools' structured result), on the console or - in full,
/// without the console's limits - in a file.
/// </summary>
public sealed record QueryOutput(bool Json = false, string? File = null);

/// <summary>The work behind each CLI command.</summary>
public static class Commands
{
    private static string GraphPath(Config cfg) => System.IO.Path.Combine(cfg.Output, "graph.json");

    public static int Build(Config cfg, bool full, bool noVault)
    {
        var sw = Stopwatch.StartNew();
        if (full) File.Delete(System.IO.Path.Combine(cfg.Output, Scanner.CacheFileName));
        Console.WriteLine($"Scanning {cfg.Repos.Count} repo(s)...");
        var files = Scanner.Discover(cfg);
        var (records, errors) = Scanner.ParseAll(cfg, files);
        Console.WriteLine("Linking...");
        var (g, stats, unresolved) = Builder.BuildGraph(cfg, records);
        var warnings = new List<string>();
        if (cfg.ReleasesFromBranches) KnowledgeLoader.ApplyBranchReleases(g);
        KnowledgeLoader.ApplyReleases(g, cfg.Releases, warnings);
        string statePath = System.IO.Path.Combine(cfg.Output, KnowledgeReview.FileName);
        var review = KnowledgeReview.Load(statePath);
        KnowledgeLoader.ApplyKnowledge(g, KnowledgeLoader.KnowledgeFiles(cfg), warnings, review);
        var msw = Stopwatch.StartNew();
        Metrics.Apply(g);
        Console.WriteLine($"Measures (dependents, importance, clusters) in {msw.Elapsed.TotalSeconds:0.0}s");
        g.Meta["generated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        g.Meta["repos"] = new JsonArray(cfg.Repos
            .Select(r => (JsonNode?)new JsonObject { ["name"] = r.Name, ["path"] = r.Path }).ToArray());
        Directory.CreateDirectory(cfg.Output);
        g.Save(GraphPath(cfg));
        review.Save(statePath);

        string reportPath = System.IO.Path.Combine(cfg.Output, "GRAPH_REPORT.md");
        string md = Report.BuildReport(g, stats, unresolved, errors, warnings, review.Items);
        File.WriteAllText(reportPath, md);
        if (!string.IsNullOrEmpty(cfg.Vault) && !noVault)
        {
            var res = Obsidian.WriteVault(g, cfg, md);
            Console.WriteLine($"Obsidian vault: {cfg.Vault}  {res}");
        }

        var kinds = g.Nodes.GroupBy(n => n.Kind).ToDictionary(x => x.Key, x => x.Count());
        Console.WriteLine($"Done in {sw.Elapsed.TotalSeconds:0}s: {g.Nodes.Count} nodes, {g.Edges.Count} edges " +
                          $"({kinds.GetValueOrDefault("project")} projects, {kinds.GetValueOrDefault("file")} files, " +
                          $"{kinds.Where(k => k.Key.StartsWith("db_")).Sum(k => k.Value)} DB objects)");
        Console.WriteLine($"Graph: {GraphPath(cfg)}\nReport: {reportPath}");
        foreach (var w in warnings.Take(20)) Console.WriteLine($"  warning: {w}");
        if (review.Items.Count > 0)
            Console.WriteLine($"  {review.Items.Count} knowledge entr{(review.Items.Count == 1 ? "y" : "ies")} to review - see \"Knowledge to review\" in the report.");
        if (errors.Count > 0)
            Console.WriteLine($"  {errors.Count} file(s) could not be parsed - see the report.");
        return 0;
    }

    private static Graph LoadGraph(Config cfg)
    {
        string p = GraphPath(cfg);
        if (!File.Exists(p)) throw new CodeGraphException($"No graph yet at {p}. Run:  codegraph build");
        return Graph.Load(p);
    }

    public static int Search(Config cfg, string query, string? kind, string? repo, int limit, QueryOutput? output = null)
    {
        var g = LoadGraph(cfg);
        var text = new StringWriter { NewLine = "\n" };
        var hits = GraphQuery.WriteSearch(g, query, text, kind, repo, limit);
        return Deliver(output, w => w.Write(text.ToString()), () => Structured.Search(g, query, hits, limit));
    }

    public static int Show(Config cfg, string name, string? relation = null, string direction = "both", int limit = 40, bool ids = false,
        QueryOutput? output = null)
    {
        var g = LoadGraph(cfg);
        if (Pick(g, name, output) is not { } id) return 1;
        return Deliver(output, w => GraphQuery.Show(g, id, w, limit, relation, direction, ids),
            () => Structured.Show(g, id, limit, relation, direction));
    }

    public static int Impact(Config cfg, string name, int depth, bool ids = false, string? relations = null, QueryOutput? output = null)
    {
        var g = LoadGraph(cfg);
        var only = GraphQuery.Relations(g, relations);
        if (Pick(g, name, output) is not { } id) return 1;
        return Deliver(output, w => GraphQuery.Impact(g, id, w, depth, ids, only),
            () => Structured.Impact(g, id, depth, only, MaxItems(output)));
    }

    public static int Path(Config cfg, string a, string b, int maxLen, QueryOutput? output = null)
    {
        var g = LoadGraph(cfg);
        if (Pick(g, a, output) is not { } s || Pick(g, b, output) is not { } t) return 1;
        return Deliver(output, w => GraphQuery.Path(g, s, t, w, maxLen), () => Structured.Path(g, s, t, maxLen));
    }

    public static int DbUsage(Config cfg, string name, int depth, bool ids = false, QueryOutput? output = null)
    {
        var g = LoadGraph(cfg);
        if (Pick(g, name, output) is not { } id) return 1;
        if (!Query.DbUsage.IsDbNode(g.GetNode(id)!))
            throw new CodeGraphException($"{GraphQuery.Label(g, id)} is not a database object or column. Use impact for other things.");
        var refs = RefIndex.Load(g, System.IO.Path.Combine(cfg.Output, Scanner.CacheFileName));
        var res = Query.DbUsage.Find(g, id, depth, refs);
        int max = MaxItems(output);
        return Deliver(output, w => Query.DbUsage.Write(g, res, w, ids, output?.File is null ? Query.DbUsage.MaxListed : max),
            () => Query.DbUsage.ToJson(g, res, max));
    }

    /// <summary>Most items in one JSON list: everything when the answer goes to a file, the usual cap on the console.</summary>
    private static int MaxItems(QueryOutput? output) => output?.File is null ? Structured.MaxItems : int.MaxValue;

    /// <summary>
    /// The node a name means. Otherwise null, after printing why (unknown, or several matches) with the candidates -
    /// as JSON (<c>error</c>, <c>candidates</c>) when JSON was asked for. Always on the console, never in the file.
    /// </summary>
    private static string? Pick(Graph g, string name, QueryOutput? output)
    {
        var m = GraphQuery.Resolve(g, name);
        if (m.Id is not null) return m.Id;
        string problem = GraphQuery.Problem(g, name, m)!;
        if (output is { Json: true })
            Console.Out.WriteLine(Json(new JsonObject
            {
                ["error"] = problem.TrimEnd(),
                ["candidates"] = Structured.Arr((m.Matches.Count > 0 ? m.Matches : m.Near).Take(25)
                    .Select(c => (JsonNode?)Structured.NodeJson(g, c))),
            }));
        else
            Console.Out.Write(problem);
        return null;
    }

    /// <summary>Prints the answer (text or JSON), or writes it to the file and prints where it went.</summary>
    private static int Deliver(QueryOutput? output, Action<TextWriter> text, Func<JsonObject> json)
    {
        output ??= new QueryOutput();
        string content;
        if (output.Json)
            content = Json(json()) + "\n";
        else
        {
            var w = new StringWriter { NewLine = "\n" };
            text(w);
            content = w.ToString();
        }
        if (output.File is null)
        {
            Console.Out.Write(content);
            return 0;
        }
        string path = System.IO.Path.GetFullPath(output.File);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new CodeGraphException($"Could not write {path}: {ex.Message}");
        }
        // the headline of a text answer says how much there is, so the file need not be opened to know
        string? headline = output.Json ? null : content.Split('\n').FirstOrDefault(l => l.Trim().Length > 0);
        if (headline is not null) Console.Out.WriteLine(headline.TrimEnd());
        int lines = content.Count(c => c == '\n');
        Console.Out.WriteLine($"Wrote {lines} line{(lines == 1 ? "" : "s")} to {path}");
        return 0;
    }

    /// <summary>Indented JSON, one field per line (so a file of it can be searched by line), non-ASCII left readable.</summary>
    private static string Json(JsonObject o)
    {
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions
               { Indented = true, NewLine = "\n", Encoder = JsonOpts.Relaxed }))
            o.WriteTo(w);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Serve the graph over MCP on stdin/stdout until the client closes stdin.</summary>
    public static int Mcp(Config cfg)
    {
        var utf8 = new System.Text.UTF8Encoding(false);
        var input = new StreamReader(Console.OpenStandardInput(), utf8);
        var output = new StreamWriter(Console.OpenStandardOutput(), utf8);
        // stdout carries only protocol messages; anything else written to Console.Out goes to stderr
        Console.SetOut(Console.Error);
        Console.Error.WriteLine($"codegraph mcp {Cli.Version}: serving {GraphPath(cfg)}");
        new Mcp.McpServer(GraphPath(cfg), System.IO.Path.Combine(cfg.Output, "GRAPH_REPORT.md"), knowledge: KnowledgeTargets.From(cfg),
            config: cfg)
            .Run(input, output, Console.Error);
        return 0;
    }

    public static int ReleaseSnapshot(Config cfg, string version, string? date)
    {
        if (string.IsNullOrEmpty(cfg.Releases))
            throw new CodeGraphException("Set \"releases\": \"./releases.json\" in the config first.");
        int n = KnowledgeLoader.ReleaseSnapshot(LoadGraph(cfg), version, date, cfg.Releases);
        Console.WriteLine($"Added release {version} with {n} projects to {cfg.Releases}. " +
                          "Edit it (remove modules not shipped, fill notes), then run build again. " +
                          "Note: the file was rewritten, so any comments in it were lost.");
        return 0;
    }
}
