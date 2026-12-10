using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using CodeGraph.Model;
using CodeGraph.Scan;
using CodeGraph.Text;

namespace CodeGraph.Query;

/// <summary>
/// Plain text search for a name across the configured repositories - the files a build reads, with the same ignore
/// rules - for what the graph cannot link: SQL built at runtime, names in config files, late binding. Every hit is a
/// text match, nothing more; <c>linked</c> says the graph already links the routine it is in to something of that name.
/// </summary>
public static class TextSearch
{
    public sealed record Hit(string Repo, string Rel, int Line, int Column, string Text);

    public sealed record Result(string Query, List<Hit> Hits, int Files, int FilesWithHits);

    public static Result Find(Config cfg, string text, string? repo = null, bool wholeWord = true)
    {
        var files = Scanner.Discover(cfg)
            .Where(f => repo is null || string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)).ToList();
        var hits = new ConcurrentBag<Hit>();
        Parallel.ForEach(files, f =>
        {
            string content;
            try { content = SourceText.Read(f.Abs); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            if (content.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) return;
            var lines = content.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                for (int at = line.IndexOf(text, StringComparison.OrdinalIgnoreCase); at >= 0;
                     at = line.IndexOf(text, at + 1, StringComparison.OrdinalIgnoreCase))
                {
                    if (wholeWord && (Word(line, at - 1) || Word(line, at + text.Length))) continue;
                    string shown = line.TrimEnd('\r').Trim();
                    hits.Add(new Hit(f.Repo, f.Rel, i + 1, at + 1, shown.Length > 300 ? shown[..300] + " ..." : shown));
                    break; // one hit per line
                }
            }
        });
        var sorted = hits.OrderBy(h => h.Repo, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Rel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Line).ToList();
        return new Result(text, sorted, files.Count, sorted.Select(h => (h.Repo, h.Rel)).Distinct().Count());
    }

    private static bool Word(string s, int i) => i >= 0 && i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_');

    /// <summary>The innermost graph symbol around each hit, and whether it already links to a node of that name.</summary>
    private sealed class Places(Graph g, string query)
    {
        private readonly Dictionary<string, List<(int From, int To, string Id)>> _syms = Index(g);
        private readonly HashSet<string> _linkers = Linkers(g, query);

        private static Dictionary<string, List<(int, int, string)>> Index(Graph g)
        {
            var d = new Dictionary<string, List<(int, int, string)>>();
            foreach (var n in g.Nodes)
                if (n.Str("file") is { } f && n.Int("line") is { } line && n.Id.StartsWith("sym:", StringComparison.Ordinal))
                    (d.TryGetValue(f, out var l) ? l : d[f] = []).Add((line, line + Math.Max(1, n.Int("lines") ?? 1) - 1, n.Id));
            return d;
        }

        /// <summary>Nodes with an edge to something named like the query (a table, a procedure, a column).</summary>
        private static HashSet<string> Linkers(Graph g, string query)
        {
            string low = query.ToLowerInvariant();
            var named = g.Nodes.Where(n => n.Kind != "file" && (SqlText.ShortName(n.Name).Equals(low, StringComparison.OrdinalIgnoreCase)
                                                               || n.Name.Equals(low, StringComparison.OrdinalIgnoreCase)))
                .Select(n => n.Id).ToHashSet();
            return g.Edges.Where(e => named.Contains(e.Target) && e.Relation != "contains").Select(e => e.Source).ToHashSet();
        }

        public string? Symbol(string fileId, int line) =>
            _syms.GetValueOrDefault(fileId)?.Where(s => s.From <= line && line <= s.To)
                .OrderByDescending(s => s.From).ThenBy(s => s.To).Select(s => s.Id).FirstOrDefault();

        public bool Linked(string fileId, string? sym) =>
            _linkers.Contains(fileId) || (sym is not null && _linkers.Contains(sym));
    }

    /// <summary>A hit with the symbol it is in and whether the graph links that symbol (null without a graph).</summary>
    public sealed record Placed(Hit Hit, string FileId, string? Symbol, bool? Linked);

    /// <summary>
    /// The hits placed in the graph, the part of them to list (<paramref name="onlyUnlinked"/>, then
    /// <paramref name="offset"/> and <paramref name="limit"/>) and the files with the most matches.
    /// </summary>
    public sealed record View(List<Placed> All, List<Placed> Matching, List<Placed> Page, int Offset,
        List<(string Repo, string File, int Hits, int Unlinked)> Files)
    {
        public int Linked => All.Count(p => p.Linked == true);
        public int Unlinked => All.Count(p => p.Linked == false);
        public bool Truncated => Offset + Page.Count < Matching.Count;
    }

    public static View Place(Graph? g, Result res, int limit, int offset = 0, bool onlyUnlinked = false)
    {
        var places = g is null ? null : new Places(g, res.Query);
        var all = res.Hits.Select(h =>
        {
            string fid = $"file:{h.Repo}:{h.Rel}";
            string? sym = places?.Symbol(fid, h.Line);
            return new Placed(h, fid, sym, places?.Linked(fid, sym));
        }).ToList();
        var matching = onlyUnlinked ? all.Where(p => p.Linked != true).ToList() : all;
        var files = all.GroupBy(p => (p.Hit.Repo, p.Hit.Rel))
            .Select(gr => (gr.Key.Repo, File: gr.Key.Rel, Hits: gr.Count(), Unlinked: gr.Count(p => p.Linked == false)))
            .OrderByDescending(f => onlyUnlinked ? f.Unlinked : f.Hits).ThenBy(f => f.Repo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.File, StringComparer.OrdinalIgnoreCase)
            .Where(f => !onlyUnlinked || f.Unlinked > 0).ToList();
        return new View(all, matching, matching.Skip(offset).Take(limit).ToList(), offset, files);
    }

    public static JsonObject ToJson(Graph? g, Result res, int limit, int offset = 0, bool onlyUnlinked = false) =>
        ToJson(g, res, Place(g, res, limit, offset, onlyUnlinked));

    public static JsonObject ToJson(Graph? g, Result res, View v)
    {
        var items = new JsonArray();
        foreach (var p in v.Page)
        {
            var h = p.Hit;
            var o = new JsonObject
            {
                ["repo"] = h.Repo, ["file"] = h.Rel, ["file_id"] = p.FileId, ["line"] = h.Line, ["column"] = h.Column,
                ["text"] = h.Text, ["confidence"] = "text",
            };
            if (p.Symbol is not null) o["node"] = Structured.NodeJson(g!, p.Symbol);
            if (p.Linked is { } linked) o["linked"] = linked;
            items.Add((JsonNode?)o);
        }
        var o2 = new JsonObject
        {
            ["query"] = res.Query,
            ["total"] = res.Hits.Count,
            ["files_searched"] = res.Files,
            ["files_with_hits"] = res.FilesWithHits,
        };
        if (g is not null)
        {
            o2["linked_total"] = v.Linked;
            o2["unlinked_total"] = v.Unlinked;
        }
        o2["files"] = Structured.Arr(v.Files.Take(Structured.MaxSummary).Select(f =>
        {
            var fo = new JsonObject { ["repo"] = f.Repo, ["file"] = f.File, ["hits"] = f.Hits };
            if (g is not null) fo["unlinked"] = f.Unlinked;
            return (JsonNode?)fo;
        }));
        o2["offset"] = v.Offset;
        o2["hits"] = items;
        o2["truncated"] = v.Truncated;
        return o2;
    }

    public static void Write(Graph? g, Result res, TextWriter w, int limit, int offset = 0, bool onlyUnlinked = false) =>
        Write(g, res, Place(g, res, limit, offset, onlyUnlinked), w);

    public static void Write(Graph? g, Result res, View v, TextWriter w)
    {
        w.WriteLine($"{res.Hits.Count} text match{(res.Hits.Count == 1 ? "" : "es")} for '{res.Query}' in {res.FilesWithHits} " +
                    $"file{(res.FilesWithHits == 1 ? "" : "s")} ({res.Files:N0} searched). Text matches only: check each one." +
                    (g is null ? "" : " [linked] = the graph already links that routine to something of that name."));
        if (v.Truncated || v.Offset > 0)
        {
            // more than is listed: say where the matches are, so the next call can be narrower
            if (g is not null) w.WriteLine($"Linked: {v.Linked}, not linked: {v.Unlinked}.");
            var top = v.Files.Take(15).Select(f => $"{f.Repo}/{f.File} {f.Hits}" + (g is not null && f.Unlinked > 0 ? $" ({f.Unlinked} not linked)" : ""));
            w.WriteLine($"Files with the most matches: {string.Join("; ", top)}" + (v.Files.Count > 15 ? $"; +{v.Files.Count - 15} more files" : ""));
            w.WriteLine($"Listed {v.Offset + (v.Page.Count > 0 ? 1 : 0)}-{v.Offset + v.Page.Count} of {v.Matching.Count}:");
        }
        foreach (var p in v.Page)
        {
            var h = p.Hit;
            string inside = p.Symbol is not null ? $"  (in {g!.GetNode(p.Symbol)?.Str("qual") ?? g.GetNode(p.Symbol)?.Name})" : "";
            string linked = p.Linked == true ? "  [linked]" : "";
            w.WriteLine($"  {h.Repo}/{h.Rel}:{h.Line}{inside}{linked}  {h.Text}");
        }
        int more = v.Matching.Count - v.Offset - v.Page.Count;
        if (more > 0) w.WriteLine($"  ... {more} more (offset={v.Offset + v.Page.Count} for the next ones; narrow with repo or only_unlinked)");
    }
}
