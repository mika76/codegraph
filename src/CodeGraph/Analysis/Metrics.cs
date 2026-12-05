using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using CodeGraph.Model;
using CodeGraph.Query;

namespace CodeGraph.Analysis;

/// <summary>
/// Whole-graph measures computed once per build and stored on file, project and database nodes:
/// <list type="bullet">
/// <item><c>dependent_files</c> / <c>dependent_projects</c>: what depends on the node directly or indirectly, over
/// every step - the same rules as <c>impact</c> without its depth limit (other files; projects other than itself).</item>
/// <item><c>importance</c>: PageRank over the dependency edges (a thing is important when important things use it),
/// summed over the node and everything it contains, as a percentile 0-100 within files, projects or DB objects.</item>
/// <item><c>cluster</c> (files): communities of files that use each other more than chance (Louvain modularity on the
/// file-level code dependencies), numbered by size, and <c>cluster_name</c> (main folders + most important file); clusters smaller than
/// <see cref="MinCluster"/> get none.</item>
/// </list>
/// Everything is deterministic (fixed node order, ties broken by order).
/// </summary>
public static class Metrics
{
    public const string DependentFiles = "dependent_files";
    public const string DependentProjects = "dependent_projects";
    public const string Importance = "importance";
    public const string ImportanceRank = "importance_rank";
    public const string Cluster = "cluster";
    public const string ClusterName = "cluster_name";

    /// <summary>Every attribute the measures write.</summary>
    public static readonly string[] Attributes = [DependentFiles, DependentProjects, Importance, ImportanceRank, Cluster, ClusterName];

    /// <summary>Clusters with fewer files than this are not numbered.</summary>
    public const int MinCluster = 3;

    private const double Damping = 0.85;

    /// <summary>
    /// Louvain resolution: above 1 favours smaller clusters. At 1 a shared library glues every app that uses it into
    /// one cluster; at 2 each app stays apart, with the library files it uses most. (Modularity compares a group with
    /// the whole graph, so in a tiny graph that is little more than one group, that group is not a cluster.)
    /// </summary>
    private const double Resolution = 2.0;

    public static bool IsDb(Node n) => n.Kind.StartsWith("db_", StringComparison.Ordinal);

    /// <summary>The kinds that get measures: files, projects and database objects (unless uncounted).</summary>
    public static bool IsSubject(Node n) => n.Kind is "file" or "project" || IsDb(n);

    /// <summary>The attribute the builder sets on files and items the config marks "uncounted".</summary>
    public const string UncountedKey = "uncounted";

    /// <summary>
    /// Whether a node does not count as using anything: it is marked uncounted, or lives in a file that is (a DB object
    /// is not part of the script that defines it).
    /// </summary>
    public static bool IsUncounted(Graph g, Node n) =>
        n.Bool(UncountedKey)
        || !IsDb(n) && n.Kind != "file" && n.Str("file") is { Length: > 0 } f && g.GetNode(f) is { } fn && fn.Bool(UncountedKey);

    /// <summary>Compute every measure and store it on the nodes (replacing earlier values).</summary>
    public static void Apply(Graph g)
    {
        foreach (var n in g.Nodes)
            foreach (var k in Attributes)
                n.Data.Remove(k);
        var ix = new Index(g);
        Reachability(g, ix);
        PageRank(g, ix);
        Clusters(g);
    }

    /// <summary>"In total N other files in M projects depend on this ..." for a node that has the measures; else null.</summary>
    public static string? TotalLine(Node n)
    {
        if (n.Int(DependentFiles) is not { } files) return null;
        int projects = n.Int(DependentProjects) ?? 0;
        string s = files == 1 ? "" : "s";
        string what = n.Kind == "file" ? $"other file{s}" : n.Kind == "project" ? $"file{s} outside it" : $"file{s}";
        string inProj = projects > 0 ? $" in {N(projects)}{(n.Kind == "project" ? " other" : "")} project{(projects == 1 ? "" : "s")}" : "";
        string imp = n.Int(Importance) is { } i ? $"; importance {i}/100" : "";
        return $"Over all steps: {N(files)} {what}{inProj} depend{(files == 1 ? "s" : "")} on it{imp}";
    }

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ shared index

    /// <summary>Nodes as numbers 0..N-1, each node's file (or -1), and what every node contains.</summary>
    private sealed class Index
    {
        public readonly List<Node> Nodes;
        public readonly Dictionary<string, int> Of = new(StringComparer.Ordinal);
        public readonly int[] FileOf;
        public readonly List<int>[] Children;
        /// <summary>Uncounted nodes (and what lives in an uncounted file): never a dependent, a user or a cluster member.</summary>
        public readonly bool[] Skip;

        public Index(Graph g)
        {
            Nodes = [.. g.Nodes];
            for (int i = 0; i < Nodes.Count; i++) Of[Nodes[i].Id] = i;
            FileOf = new int[Nodes.Count];
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i];
                // as in Views: a file is its own; a DB object is not part of the script that defines it
                FileOf[i] = n.Kind == "file" ? i
                    : !IsDb(n) && n.Str("file") is { Length: > 0 } f && Of.TryGetValue(f, out int fi) ? fi : -1;
            }
            Skip = new bool[Nodes.Count];
            for (int i = 0; i < Nodes.Count; i++)
                Skip[i] = Nodes[i].Bool(UncountedKey) || FileOf[i] >= 0 && Nodes[FileOf[i]].Bool(UncountedKey);
            Children = new List<int>[Nodes.Count];
            foreach (var e in g.Edges)
                if (e.Relation == "contains" && Of.TryGetValue(e.Source, out int s) && Of.TryGetValue(e.Target, out int t))
                    (Children[s] ??= []).Add(t);
        }

        /// <summary>The node and everything it contains (what <c>impact</c> starts from).</summary>
        public List<int> StartSet(int i)
        {
            var res = new List<int> { i };
            var seen = new HashSet<int> { i };
            for (int k = 0; k < res.Count; k++)
                foreach (var c in Children[res[k]] ?? [])
                    if (seen.Add(c)) res.Add(c);
            return res;
        }
    }

    // ------------------------------------------------------------------ reachability

    /// <summary>
    /// Transitive dependents of every node at once: the "is depended on by" graph is condensed into its strongly
    /// connected components, and each component's set of dependent files and projects (a bit set) is the union of
    /// its successors' sets, filled in topological order. Small sets are kept as lists to save memory.
    /// </summary>
    private static void Reachability(Graph g, Index ix)
    {
        int n = ix.Nodes.Count;
        // bits: files first, then projects
        var fileBit = new Dictionary<int, int>();
        var projBit = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
            if (ix.Nodes[i].Kind == "file") fileBit[i] = fileBit.Count;
        int nFiles = fileBit.Count;
        foreach (var node in ix.Nodes)
            if (node.Kind == "project") projBit[node.Id] = nFiles + projBit.Count;
        int bits = nFiles + projBit.Count, words = (bits + 63) / 64;

        // what a node itself stands for: its file, or a project itself (a file's projects are added at the end)
        int[][] own = new int[n][];
        for (int i = 0; i < n; i++)
            own[i] = ix.FileOf[i] >= 0 ? [fileBit[ix.FileOf[i]]]
                : projBit.TryGetValue(ix.Nodes[i].Id, out int self) ? [self] : [];
        // file bit -> project bits
        var projectsOfFile = new int[nFiles][];
        foreach (var (node, b) in fileBit)
            projectsOfFile[b] = ix.Nodes[node].Data["projects"] is JsonArray pa
                ? pa.Select(p => p?.ToString() is { } pid && projBit.TryGetValue(pid, out int pb) ? pb : -1).Where(x => x >= 0).ToArray()
                : [];

        // u -> v when v depends on u
        var rev = GraphQuery.ReverseDeps(g);
        var succ = new int[n][];
        for (int i = 0; i < n; i++)
            succ[i] = rev.TryGetValue(ix.Nodes[i].Id, out var srcs)
                ? srcs.Where(ix.Of.ContainsKey).Select(s => ix.Of[s]).Where(s => s != i && !ix.Skip[s]).Distinct().ToArray()
                : [];

        var (comp, order) = Scc(succ);
        // sets per component, in Tarjan's order (successor components come first)
        var sets = new BitSet?[order.Count];
        var scratch = new ulong[words];
        for (int c = 0; c < order.Count; c++)
        {
            Array.Clear(scratch);
            var members = order[c];
            BitSet? single = null;
            int succSets = 0;
            bool ownBits = false;
            foreach (int m in members)
            {
                // members of a cycle depend on each other: they count too
                if (members.Count > 1) foreach (int b in own[m]) { scratch[b >> 6] |= 1UL << b; ownBits = true; }
                foreach (int s in succ[m])
                {
                    int sc = comp[s];
                    if (sc == c) continue;
                    foreach (int b in own[s]) { scratch[b >> 6] |= 1UL << b; ownBits = true; }
                    if (sets[sc] is { } ss && !ReferenceEquals(ss, single))
                    {
                        ss.OrInto(scratch);
                        single = succSets == 0 ? ss : null;
                        succSets++;
                    }
                }
            }
            // one successor's set and nothing new: share it
            if (succSets == 1 && single is not null && (!ownBits || single.Covers(scratch)))
                sets[c] = single;
            else
                sets[c] = BitSet.From(scratch);
        }

        // a subject: the union over everything it contains, without counting itself
        for (int i = 0; i < n; i++)
        {
            var node = ix.Nodes[i];
            if (!IsSubject(node) || ix.Skip[i]) continue;
            Array.Clear(scratch);
            var start = ix.StartSet(i);
            var inStart = start.ToHashSet();
            foreach (int s in start)
            {
                // a start node in a cycle is reached again through its cycle
                if (order[comp[s]].Count > 1) sets[comp[s]]?.OrInto(scratch);
                foreach (int t in succ[s])
                {
                    if (inStart.Contains(t)) continue;
                    foreach (int b in own[t]) scratch[b >> 6] |= 1UL << b;
                    sets[comp[t]]?.OrInto(scratch);
                }
            }
            // not itself: a file is not its own dependent, nor are a project's own files
            if (node.Kind == "file") Clear(fileBit[i]);
            projBit.TryGetValue(node.Id, out int pself);
            if (node.Kind == "project")
                foreach (int c in ix.Children[i] ?? [])
                    if (fileBit.TryGetValue(c, out int fb)) Clear(fb);
            int files = 0;
            var projects = new HashSet<int>();
            for (int w = 0; w < words; w++)
                for (ulong x = scratch[w]; x != 0; x &= x - 1)
                {
                    int b = w * 64 + BitOperations.TrailingZeroCount(x);
                    if (b < nFiles)
                    {
                        files++;
                        projects.UnionWith(projectsOfFile[b]);
                    }
                    else projects.Add(b);
                }
            if (node.Kind == "project") projects.Remove(pself);
            node.Data[DependentFiles] = files;
            node.Data[DependentProjects] = projects.Count;
        }

        void Clear(int b) => scratch[b >> 6] &= ~(1UL << b);
    }

    /// <summary>A set of bit positions: a sorted list while small, a bit array when large. Never changed once made.</summary>
    private sealed class BitSet
    {
        private int[]? _list;
        private ulong[]? _bits;

        public static BitSet? From(ulong[] scratch)
        {
            int count = 0;
            foreach (var x in scratch) count += BitOperations.PopCount(x);
            if (count == 0) return null;
            var s = new BitSet();
            if (count <= 32)
            {
                var l = new int[count];
                int k = 0;
                for (int w = 0; w < scratch.Length; w++)
                    for (ulong x = scratch[w]; x != 0; x &= x - 1)
                        l[k++] = w * 64 + BitOperations.TrailingZeroCount(x);
                s._list = l;
            }
            else s._bits = (ulong[])scratch.Clone();
            return s;
        }

        public void OrInto(ulong[] target)
        {
            if (_bits is not null)
                for (int w = 0; w < _bits.Length; w++) target[w] |= _bits[w];
            else
                foreach (int b in _list!) target[b >> 6] |= 1UL << b;
        }

        /// <summary>Whether every bit of <paramref name="other"/> is in this set.</summary>
        public bool Covers(ulong[] other)
        {
            for (int w = 0; w < other.Length; w++)
            {
                ulong x = other[w];
                if (x == 0) continue;
                ulong mine = 0;
                if (_bits is not null) mine = _bits[w];
                else foreach (int b in _list!) if (b >> 6 == w) mine |= 1UL << b;
                if ((x & ~mine) != 0) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Strongly connected components (iterative Tarjan): each node's component and the components' members, sinks
    /// first - every edge leads to a component listed earlier (or the same one).
    /// </summary>
    internal static (int[] Comp, List<List<int>> Order) Scc(int[][] succ)
    {
        int n = succ.Length, counter = 0;
        var index = new int[n];
        var low = new int[n];
        var comp = new int[n];
        var onStack = new bool[n];
        Array.Fill(index, -1);
        var stack = new Stack<int>();
        var order = new List<List<int>>();
        var call = new Stack<(int Node, int Next)>();
        for (int root = 0; root < n; root++)
        {
            if (index[root] >= 0) continue;
            call.Push((root, 0));
            index[root] = low[root] = counter++;
            stack.Push(root);
            onStack[root] = true;
            while (call.Count > 0)
            {
                var (v, next) = call.Pop();
                if (next < succ[v].Length)
                {
                    call.Push((v, next + 1));
                    int w = succ[v][next];
                    if (index[w] < 0)
                    {
                        index[w] = low[w] = counter++;
                        stack.Push(w);
                        onStack[w] = true;
                        call.Push((w, 0));
                    }
                    else if (onStack[w]) low[v] = Math.Min(low[v], index[w]);
                    continue;
                }
                if (low[v] == index[v])
                {
                    var members = new List<int>();
                    int w;
                    do
                    {
                        w = stack.Pop();
                        onStack[w] = false;
                        comp[w] = order.Count;
                        members.Add(w);
                    } while (w != v);
                    members.Reverse();
                    order.Add(members);
                }
                if (call.Count > 0)
                {
                    int parent = call.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[v]);
                }
            }
        }
        return (comp, order);
    }

    // ------------------------------------------------------------------ PageRank

    /// <summary>
    /// PageRank over the dependency edges (user -> used, once per pair; installers' "ships" left out - they list
    /// everything). A node's score is what it receives above the share every node gets anyway, summed over the node and
    /// what it contains, so a big file is not important just for having many routines.
    /// </summary>
    private static void PageRank(Graph g, Index ix)
    {
        int n = ix.Nodes.Count;
        if (n == 0) return;
        var outs = new HashSet<int>[n];
        foreach (var e in g.Edges)
        {
            bool dep = e.Relation != "ships" && (GraphQuery.DepRels.Contains(e.Relation)
                                                 || e.Data["custom"] is JsonValue cv && cv.TryGetValue(out bool custom) && custom);
            if (dep && ix.Of.TryGetValue(e.Source, out int s) && ix.Of.TryGetValue(e.Target, out int t) && s != t && !ix.Skip[s])
                (outs[s] ??= []).Add(t);
        }
        var adj = outs.Select(o => o is null ? [] : o.Order().ToArray()).ToArray();
        var pr = new double[n];
        var next = new double[n];
        Array.Fill(pr, 1.0 / n);
        double floor = (1 - Damping) / n;
        for (int iter = 0; iter < 100; iter++)
        {
            double dangling = 0;
            for (int i = 0; i < n; i++) if (adj[i].Length == 0) dangling += pr[i];
            floor = (1 - Damping) / n + Damping * dangling / n;
            Array.Fill(next, floor);
            for (int i = 0; i < n; i++)
            {
                if (adj[i].Length == 0) continue;
                double share = Damping * pr[i] / adj[i].Length;
                foreach (int t in adj[i]) next[t] += share;
            }
            double diff = 0;
            for (int i = 0; i < n; i++) diff += Math.Abs(next[i] - pr[i]);
            (pr, next) = (next, pr);
            if (diff < 1e-10) break;
        }

        var groups = new Dictionary<string, List<(int Node, double Score)>>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            var node = ix.Nodes[i];
            if (!IsSubject(node) || ix.Skip[i]) continue;
            double score = 0;
            foreach (int s in ix.StartSet(i)) score += Math.Max(0, pr[s] - floor);
            string grp = IsDb(node) ? "db" : node.Kind;
            (groups.TryGetValue(grp, out var l) ? l : groups[grp] = []).Add((i, score));
        }
        foreach (var l in groups.Values)
        {
            // percentile: the share of the group that scores lower; nodes nothing uses are 0
            var sorted = l.Select(x => x.Score).Order().ToArray();
            foreach (var (i, score) in l)
            {
                int below = LowerBound(sorted, score - Math.Max(1e-15, score * 1e-9));
                int pct = score <= 1e-15 || sorted.Length < 2 ? 0 : (int)Math.Round(100.0 * below / (sorted.Length - 1));
                ix.Nodes[i].Data[Importance] = pct;
            }
            // and the place in the group (1 = most important) for the ones anything uses
            int rank = 0;
            foreach (var (i, score) in l.OrderByDescending(x => x.Score).ThenBy(x => x.Node))
                if (score > 1e-15) ix.Nodes[i].Data[ImportanceRank] = ++rank;
        }
    }

    private static int LowerBound(double[] a, double x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (a[mid] < x) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    // ------------------------------------------------------------------ clusters

    /// <summary>
    /// Louvain community detection on files: two files are linked when code in one uses code in the other (once per
    /// direction). Clusters of at least <see cref="MinCluster"/> files are numbered 1, 2, ... by size.
    /// </summary>
    private static void Clusters(Graph g)
    {
        var files = g.Nodes.Where(n => n.Kind == "file" && !n.Bool(UncountedKey)).Select(n => n.Id).Order(StringComparer.Ordinal).ToList();
        var fi = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < files.Count; i++) fi[files[i]] = i;
        var fileOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in g.Nodes)
            if (n.Kind == "file") { if (fi.ContainsKey(n.Id)) fileOf[n.Id] = n.Id; }
            else if (!IsDb(n) && n.Str("file") is { Length: > 0 } f && fi.ContainsKey(f)) fileOf[n.Id] = f;
        var pairs = new HashSet<(int, int)>();
        var codeRels = Output.Views.CodeRels.ToHashSet(StringComparer.Ordinal);
        foreach (var e in g.Edges)
            if (codeRels.Contains(e.Relation) && fileOf.TryGetValue(e.Source, out var sf) && fileOf.TryGetValue(e.Target, out var tf) && sf != tf)
                pairs.Add((fi[sf], fi[tf]));
        var weights = new Dictionary<(int, int), double>();
        foreach (var (a, b) in pairs)
        {
            var key = a < b ? (a, b) : (b, a);
            weights[key] = weights.GetValueOrDefault(key) + 1;
        }
        var community = Louvain(files.Count, weights, Resolution);
        var groups = community.Select((c, i) => (c, i)).GroupBy(x => x.c)
            .Select(gr => gr.Select(x => x.i).ToList()).Where(l => l.Count >= MinCluster)
            .OrderByDescending(l => l.Count).ThenBy(l => l[0]).ToList();
        for (int k = 0; k < groups.Count; k++)
        {
            var members = groups[k].Select(i => g.GetNode(files[i])!).ToList();
            string name = ClusterNameOf(members);
            foreach (var n in members)
            {
                n.Data[Cluster] = k + 1;
                n.Data[ClusterName] = name;
            }
        }
    }

    /// <summary>A cluster's folders holding at least this share of its files are named (at most three).</summary>
    private const double NamedFolderShare = 0.2;

    /// <summary>
    /// A cluster's name from its structure: its main folders (repo/top folder, biggest first: those holding at least
    /// a fifth of its files, at most three, always the biggest) and its most important file, e.g.
    /// "Web/src + Lib/core + 2 more folders (api.ts)".
    /// </summary>
    internal static string ClusterNameOf(IReadOnlyList<Node> files)
    {
        static string Folder(Node f) =>
            f.Str("area") is { Length: > 0 } a && a != "(root)" ? $"{f.Str("repo")}/{a}" : f.Str("repo") ?? "?";
        var folders = files.GroupBy(Folder).Select(gr => (Name: gr.Key, Count: gr.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
        var named = folders.Take(3).Where((x, i) => i == 0 || x.Count >= NamedFolderShare * files.Count).Select(x => x.Name).ToList();
        int more = folders.Count - named.Count;
        var key = files.OrderBy(f => f.Int(ImportanceRank) ?? int.MaxValue).ThenBy(f => f.Id, StringComparer.Ordinal).First();
        return string.Join(" + ", named) + (more > 0 ? $" + {more} more folder{(more == 1 ? "" : "s")}" : "") + $" ({key.Name})";
    }

    /// <summary>
    /// Louvain modularity optimisation: move each node to the neighbouring community that raises modularity most
    /// (in node order, until nothing moves), merge communities into nodes, repeat. Returns each node's community.
    /// <paramref name="resolution"/> above 1 gives smaller communities.
    /// </summary>
    internal static int[] Louvain(int n, Dictionary<(int A, int B), double> edges, double resolution = 1.0)
    {
        var member = Enumerable.Range(0, n).ToArray();
        // current level: nodes with weighted neighbours and self loops
        int size = n;
        var adj = new List<(int To, double W)>[size];
        var self = new double[size];
        for (int i = 0; i < size; i++) adj[i] = [];
        foreach (var ((a, b), w) in edges.OrderBy(kv => kv.Key))
        {
            adj[a].Add((b, w));
            adj[b].Add((a, w));
        }
        for (int level = 0; level < 20; level++)
        {
            var degree = new double[size];
            double m2 = 0;
            for (int i = 0; i < size; i++)
            {
                degree[i] = 2 * self[i] + adj[i].Sum(x => x.W);
                m2 += degree[i];
            }
            if (m2 == 0) break;
            var comm = Enumerable.Range(0, size).ToArray();
            var tot = (double[])degree.Clone();
            bool movedAny = false;
            var toComm = new Dictionary<int, double>();
            for (int pass = 0; pass < 50; pass++)
            {
                bool moved = false;
                for (int i = 0; i < size; i++)
                {
                    toComm.Clear();
                    foreach (var (to, w) in adj[i])
                        toComm[comm[to]] = toComm.GetValueOrDefault(comm[to]) + w;
                    int cur = comm[i];
                    tot[cur] -= degree[i];
                    double best = toComm.GetValueOrDefault(cur) - resolution * tot[cur] * degree[i] / m2;
                    int bestC = cur;
                    foreach (var (c, w) in toComm.OrderBy(kv => kv.Key))
                    {
                        double gain = w - resolution * tot[c] * degree[i] / m2;
                        if (gain > best + 1e-12) { best = gain; bestC = c; }
                    }
                    tot[bestC] += degree[i];
                    if (bestC != cur) { comm[i] = bestC; moved = true; movedAny = true; }
                }
                if (!moved) break;
            }
            if (!movedAny) break;
            // renumber communities 0..k-1 by first node and merge
            var renum = new Dictionary<int, int>();
            foreach (int c in comm) if (!renum.ContainsKey(c)) renum[c] = renum.Count;
            for (int i = 0; i < n; i++) member[i] = renum[comm[member[i]]];
            int k = renum.Count;
            var nadj = new Dictionary<(int, int), double>();
            var nself = new double[k];
            for (int i = 0; i < size; i++)
            {
                int ci = renum[comm[i]];
                nself[ci] += self[i];
                foreach (var (to, w) in adj[i])
                {
                    int cj = renum[comm[to]];
                    if (ci == cj) { if (i < to) nself[ci] += w; }
                    else if (ci < cj) nadj[(ci, cj)] = nadj.GetValueOrDefault((ci, cj)) + w;
                }
            }
            size = k;
            adj = new List<(int To, double W)>[size];
            for (int i = 0; i < size; i++) adj[i] = [];
            foreach (var ((a, b), w) in nadj.OrderBy(kv => kv.Key))
            {
                adj[a].Add((b, w));
                adj[b].Add((a, w));
            }
            self = nself;
        }
        return member;
    }
}
