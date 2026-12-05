using System.Text.Json.Nodes;
using CodeGraph.Analysis;
using CodeGraph.Model;
using CodeGraph.Query;
using CodeGraph.Tests.Output;

namespace CodeGraph.Tests;

/// <summary>Whole-graph measures: dependents over all steps, importance (PageRank) and file clusters.</summary>
public class MetricsTests
{
    [Fact]
    public void Dependents_count_files_and_projects_over_every_step()
    {
        var g = SampleGraph.Create();
        Metrics.Apply(g);
        // Orders <- usp_Save <- modDb.Load <- frmMain.Save, and frmMain.Save writes it too
        Assert.Equal(2, g.GetNode("db:Orders")!.Int(Metrics.DependentFiles));
        Assert.Equal(1, g.GetNode("db:Orders")!.Int(Metrics.DependentProjects));
        Assert.Equal(1, g.GetNode(SampleGraph.FDb)!.Int(Metrics.DependentFiles));   // frmMain calls it
        Assert.Equal(0, g.GetNode(SampleGraph.FMain)!.Int(Metrics.DependentFiles));
        Assert.Equal(0, g.GetNode(SampleGraph.Proj)!.Int(Metrics.DependentFiles));  // only its own files use it
        Assert.Equal(0, g.GetNode(SampleGraph.Proj)!.Int(Metrics.DependentProjects));
        Assert.Equal(0, g.GetNode("db:Unused")!.Int(Metrics.DependentFiles));
        // routines get none
        Assert.Null(g.GetNode(SampleGraph.Load)!.Int(Metrics.DependentFiles));
        Assert.Equal("Over all steps: 2 files in 1 project depend on it; importance 100/100",
            Metrics.TotalLine(g.GetNode("db:Orders")!));
        Assert.Null(Metrics.TotalLine(g.GetNode(SampleGraph.Load)!));
    }

    [Fact]
    public void Uncounted_files_use_nothing_and_get_no_measures()
    {
        var g = SampleGraph.Create();
        g.GetNode(SampleGraph.FDb)!.Data["uncounted"] = true;   // modDb.bas, say a copy
        Metrics.Apply(g);
        // frmMain.Save still writes Orders; modDb.Load (in the uncounted file) no longer counts, nor anything through it
        Assert.Equal(1, g.GetNode("db:Orders")!.Int(Metrics.DependentFiles));
        Assert.Equal(0, g.GetNode("db:usp_Save")!.Int(Metrics.DependentFiles));
        Assert.Equal(0, g.GetNode("db:usp_Save")!.Int(Metrics.Importance));
        Assert.Null(g.GetNode(SampleGraph.FDb)!.Int(Metrics.DependentFiles));
        Assert.Null(g.GetNode(SampleGraph.FDb)!.Int(Metrics.Importance));
        Assert.True(Metrics.IsUncounted(g, g.GetNode(SampleGraph.Load)!));
        Assert.False(Metrics.IsUncounted(g, g.GetNode(SampleGraph.Save)!));
        Assert.False(Metrics.IsUncounted(g, g.GetNode("db:usp_Save")!));
    }

    [Fact]
    public void Clusters_are_named_after_their_main_folders_and_most_important_file()
    {
        var g = CrossRepoCluster();
        Metrics.Apply(g);
        Assert.Equal("Api/Ctl + Web/src (a1.cs)", g.GetNode("file:Api:Ctl/a2.cs")!.Str(Metrics.ClusterName));
        Assert.Equal("Lib/m0 (g0_0.cs)", g.GetNode("file:Lib:m0/g0_3.cs")!.Str(Metrics.ClusterName));
        Assert.Null(g.GetNode("file:Web:src/x1.ts")!.Str(Metrics.ClusterName));   // in no cluster

        // folders with a fifth of the files or more are named (at most three), the rest counted; a root file is its repo
        var files = new List<Node>();
        void F(string repo, string area, int n)
        {
            for (int i = 0; i < n; i++)
            {
                var f = new Node(new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = $"file:{repo}:{area}/f{files.Count}", ["kind"] = "file", ["name"] = $"f{files.Count}.cs", ["repo"] = repo, ["area"] = area,
                    ["importance_rank"] = 100 - files.Count,
                });
                files.Add(f);
            }
        }
        F("A", "x", 5); F("B", "y", 2); F("C", "(root)", 1); F("D", "z", 1); F("A", "(root)", 1);
        Assert.Equal("A/x + B/y + 3 more folders (f9.cs)", Metrics.ClusterNameOf(files));
        Assert.Equal("C (f0.cs)", Metrics.ClusterNameOf([new Node(new System.Text.Json.Nodes.JsonObject
            { ["id"] = "file:C:a", ["kind"] = "file", ["name"] = "f0.cs", ["repo"] = "C", ["area"] = "(root)" })]));
    }

    [Fact]
    public void Uncounted_files_are_in_no_cluster()
    {
        var g = CrossRepoCluster();
        g.GetNode("file:Api:Ctl/a1.cs")!.Data["uncounted"] = true;
        Metrics.Apply(g);
        Assert.Null(g.GetNode("file:Api:Ctl/a1.cs")!.Int(Metrics.Cluster));
        Assert.Equal(1, g.GetNode("file:Api:Ctl/a2.cs")!.Int(Metrics.Cluster));
    }

    [Fact]
    public void Dependents_match_impact_without_a_depth_limit_on_random_graphs()
    {
        for (int seed = 1; seed <= 40; seed++)
        {
            var g = RandomGraph(new Random(seed));
            Metrics.Apply(g);
            foreach (var n in g.Nodes.Where(Metrics.IsSubject))
            {
                if (Metrics.IsUncounted(g, n))
                {
                    Assert.Null(n.Int(Metrics.DependentFiles));
                    continue;
                }
                var (files, projects) = Expected(g, n.Id);
                Assert.True(files == n.Int(Metrics.DependentFiles), $"seed {seed}, {n.Id}: files {files} != {n.Int(Metrics.DependentFiles)}");
                Assert.True(projects == n.Int(Metrics.DependentProjects),
                    $"seed {seed}, {n.Id}: projects {projects} != {n.Int(Metrics.DependentProjects)}");
            }
        }
    }

    [Fact]
    public void Importance_ranks_what_important_things_use()
    {
        var g = new Graph();
        string File(string name, params string[] calls)
        {
            string f = $"file:R:{name}.cs", s = $"sym:R:{name}.cs#{name}.Run";
            g.Node(f, ("kind", "file"), ("name", name + ".cs"), ("path", name + ".cs"), ("repo", "R"));
            g.Node(s, ("kind", "method"), ("name", "Run"), ("file", f));
            g.AddEdge(f, s, "contains");
            return s;
        }
        string core = File("Core");
        string util = File("Util");
        string a = File("A"), b = File("B"), c = File("C"), lone = File("Lone");
        foreach (var x in new[] { a, b, c }) g.AddEdge(x, core, "calls");
        g.AddEdge(a, util, "calls");
        Metrics.Apply(g);
        Node F(string n) => g.GetNode($"file:R:{n}.cs")!;
        Assert.Equal(1, F("Core").Int(Metrics.ImportanceRank));
        Assert.Equal(100, F("Core").Int(Metrics.Importance));
        Assert.Equal(2, F("Util").Int(Metrics.ImportanceRank));
        Assert.True(F("Util").Int(Metrics.Importance) > 0);
        // nothing uses these: importance 0 and no rank
        foreach (var n in new[] { "A", "Lone" })
        {
            Assert.Equal(0, F(n).Int(Metrics.Importance));
            Assert.Null(F(n).Int(Metrics.ImportanceRank));
        }
        _ = lone; _ = b; _ = c;
    }

    [Fact]
    public void Installers_shipping_everything_do_not_make_files_important()
    {
        var g = new Graph();
        g.Node("file:R:a.cs", ("kind", "file"), ("name", "a.cs"));
        g.Node("file:R:b.cs", ("kind", "file"), ("name", "b.cs"));
        g.Node("file:R:Setup.wxs", ("kind", "file"), ("name", "Setup.wxs"));
        g.AddEdge("file:R:Setup.wxs", "file:R:a.cs", "ships");
        g.AddEdge("file:R:Setup.wxs", "file:R:b.cs", "ships");
        Metrics.Apply(g);
        Assert.Equal(0, g.GetNode("file:R:a.cs")!.Int(Metrics.Importance));
        // but the installer does depend on them
        Assert.Equal(1, g.GetNode("file:R:a.cs")!.Int(Metrics.DependentFiles));
    }

    [Fact]
    public void Louvain_splits_two_groups_joined_by_one_link()
    {
        var edges = new Dictionary<(int, int), double>
        {
            [(0, 1)] = 1, [(0, 2)] = 1, [(1, 2)] = 1,
            [(3, 4)] = 1, [(3, 5)] = 1, [(4, 5)] = 1,
            [(2, 3)] = 1,
        };
        var c = Metrics.Louvain(7, edges);
        Assert.Equal(c[0], c[1]);
        Assert.Equal(c[0], c[2]);
        Assert.Equal(c[3], c[4]);
        Assert.Equal(c[3], c[5]);
        Assert.NotEqual(c[0], c[3]);
        Assert.NotEqual(c[6], c[0]);   // node 6 has no links: alone
        Assert.NotEqual(c[6], c[3]);
        Assert.Equal(c, Metrics.Louvain(7, edges));  // deterministic
        Assert.Equal(new int[3], Metrics.Louvain(3, []).Select(_ => 0).ToArray());
    }

    [Fact]
    public void Files_get_numbered_clusters_by_size_and_small_groups_none()
    {
        var g = new Graph();
        void Link(string a, string b)
        {
            foreach (var x in new[] { a, b })
                g.Node($"file:R:{x}", ("kind", "file"), ("name", x), ("path", x), ("repo", "R"));
            g.AddEdge($"file:R:{a}", $"file:R:{b}", "imports");
        }
        // four files that all import each other, three that do, two that do (in a graph this small a file at the end
        // of a single link to another group would rather be alone, at the resolution used)
        string[] big = ["a1", "a2", "a3", "a4"], mid = ["b1", "b2", "b3"];
        foreach (var grp in new[] { big, mid })
            foreach (var x in grp)
                foreach (var y in grp)
                    if (string.CompareOrdinal(x, y) < 0) Link(x, y);
        Link("c1", "c2");
        Metrics.Apply(g);
        int? C(string f) => g.GetNode($"file:R:{f}")!.Int(Metrics.Cluster);
        Assert.All(big, f => Assert.Equal(1, C(f)));
        Assert.All(mid, f => Assert.Equal(2, C(f)));
        Assert.Null(C("c1"));
        Assert.Null(C("c2"));
    }

    [Fact]
    public void Scc_lists_components_with_every_edge_pointing_back()
    {
        // 0 -> 1 -> 2 -> 0 is a cycle, 2 -> 3, 4 alone
        int[][] succ = [[1], [2], [0, 3], [], []];
        var (comp, order) = Metrics.Scc(succ);
        Assert.Equal(comp[0], comp[1]);
        Assert.Equal(comp[0], comp[2]);
        Assert.NotEqual(comp[0], comp[3]);
        Assert.Equal(3, order.Count);
        for (int v = 0; v < succ.Length; v++)
            foreach (int w in succ[v])
                Assert.True(comp[w] <= comp[v], $"{v}->{w} points forward");
    }

    [Fact]
    public void Apply_replaces_old_values_and_is_deterministic()
    {
        var g = SampleGraph.Create();
        g.GetNode(SampleGraph.Load)!.Data[Metrics.Cluster] = 99;
        Metrics.Apply(g);
        Assert.Null(g.GetNode(SampleGraph.Load)!.Int(Metrics.Cluster));
        var again = SampleGraph.Create();
        Metrics.Apply(again);
        Metrics.Apply(again);
        Assert.Equal(string.Join("\n", g.Nodes.Select(n => n.Data.ToJsonString())),
            string.Join("\n", again.Nodes.Select(n => n.Data.ToJsonString())));
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Five files in two repositories that all import each other (one cluster crossing repos), four groups of four in
    /// one folder each, and a pair. (Modularity compares with the whole graph: in a graph of one group alone, even a
    /// tight group is not a cluster at the resolution used.)
    /// </summary>
    internal static Graph CrossRepoCluster()
    {
        var g = new Graph();
        string File(string repo, string area, string name)
        {
            string id = $"file:{repo}:{area}/{name}";
            g.Node("repo:" + repo, ("kind", "repo"), ("name", repo), ("path", "C:/x/" + repo));
            g.Node(id, ("kind", "file"), ("name", name), ("path", $"{area}/{name}"), ("repo", repo), ("area", area));
            return id;
        }
        void AllImport(List<string> fs)
        {
            foreach (var a in fs)
                foreach (var b in fs)
                    if (a != b) g.AddEdge(a, b, "imports");
        }
        AllImport([File("Api", "Ctl", "a1.cs"), File("Api", "Ctl", "a2.cs"), File("Api", "Ctl", "a3.cs"),
            File("Web", "src", "w1.ts"), File("Web", "src", "w2.ts")]);
        for (int k = 0; k < 4; k++)
            AllImport(Enumerable.Range(0, 4).Select(i => File("Lib", $"m{k}", $"g{k}_{i}.cs")).ToList());
        g.AddEdge(File("Web", "src", "x1.ts"), File("Web", "src", "x2.ts"), "imports");
        return g;
    }

    /// <summary>What <c>impact</c> without a depth limit says depends on a node: files and projects, as the measures count them.</summary>
    internal static (int Files, int Projects) Expected(Graph g, string id)
    {
        var n = g.GetNode(id)!;
        var (start, seen) = GraphQuery.Reach(g, id, int.MaxValue / 2);
        string? FileOf(Node x) => x.Kind == "file" ? x.Id
            : !x.Kind.StartsWith("db_", StringComparison.Ordinal) && x.Str("file") is { Length: > 0 } f && g.HasNode(f) ? f : null;
        var files = new HashSet<string>();
        var projects = new HashSet<string>();
        foreach (var a in GraphQuery.Split(g, seen.Keys.Where(k => !start.Contains(k))).Counted)
        {
            var an = g.GetNode(a)!;
            if (FileOf(an) is { } f) files.Add(f);
            if (an.Kind == "project") projects.Add(a);
        }
        if (n.Kind == "file") files.Remove(id);
        if (n.Kind == "project")
            foreach (var e in g.Edges.Where(e => e.Source == id && e.Relation == "contains"))
                files.Remove(e.Target);
        foreach (var f in files)
            if (g.GetNode(f)!.Data["projects"] is JsonArray pa)
                foreach (var p in pa) if (g.HasNode(p!.ToString())) projects.Add(p!.ToString());
        if (n.Kind == "project") projects.Remove(id);
        return (files.Count, projects.Count);
    }

    /// <summary>Projects, files (some in two projects), classes with routines that call each other in cycles, DB objects.</summary>
    internal static Graph RandomGraph(Random r)
    {
        var g = new Graph();
        var projs = Enumerable.Range(0, 3).Select(i => $"proj:R:P{i}").ToList();
        foreach (var p in projs) g.Node(p, ("kind", "project"), ("name", p[7..]), ("repo", "R"));
        var syms = new List<string>();
        for (int i = 0; i < 9; i++)
        {
            string f = $"file:R:f{i}.cs";
            var mine = projs.Where(_ => r.Next(3) == 0).ToList();
            g.Node(f, ("kind", "file"), ("name", $"f{i}.cs"), ("repo", "R"),
                ("projects", new JsonArray(mine.Select(p => (JsonNode?)p).ToArray())));
            if (r.Next(6) == 0) g.GetNode(f)!.Data["uncounted"] = true;
            foreach (var p in mine) g.AddEdge(p, f, "contains");
            string cls = $"sym:R:f{i}.cs#C{i}";
            g.Node(cls, ("kind", "class"), ("name", $"C{i}"), ("file", f));
            g.AddEdge(f, cls, "contains");
            int members = 1 + r.Next(3);
            for (int k = 0; k < members; k++)
            {
                string s = $"{cls}.M{k}";
                g.Node(s, ("kind", k == 0 && r.Next(2) == 0 ? "constructor" : "method"), ("name", $"M{k}"), ("file", f));
                g.AddEdge(cls, s, "contains");
                syms.Add(s);
            }
        }
        var dbs = new[] { "db:T1", "db:T2", "db:P1" };
        g.Node("db:T1", ("kind", "db_table"), ("name", "T1"));
        g.Node("db:T2", ("kind", "db_table"), ("name", "T2"));
        g.Node("db:P1", ("kind", "db_proc"), ("name", "P1"));
        g.AddEdge("db:P1", "db:T1", "writes");
        string[] rels = ["calls", "calls", "calls", "instantiates", "uses_type", "mentions", "renders", "reads"];
        for (int k = 0; k < 18; k++)
        {
            string a = syms[r.Next(syms.Count)], b = syms[r.Next(syms.Count)];
            g.AddEdge(a, b, rels[r.Next(rels.Length)]);
        }
        for (int k = 0; k < 6; k++)
            g.AddEdge(syms[r.Next(syms.Count)], dbs[r.Next(dbs.Length)], r.Next(2) == 0 ? "reads" : "executes");
        g.AddEdge(projs[0], projs[1], "depends_on");
        if (r.Next(2) == 0) g.AddEdge(projs[1], projs[0], "depends_on");
        return g;
    }
}
