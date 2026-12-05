using CodeGraph.Output;
using CodeGraph.Scan;

namespace CodeGraph.Tests.Output;

public class ViewsReportTests
{
    [Fact]
    public void Views_roll_up_files_and_db_use()
    {
        var v = new Views(SampleGraph.Create());
        Assert.Equal(SampleGraph.FMain, v.FileOf[SampleGraph.Save]);
        Assert.Equal(1, v.FileOut[SampleGraph.FMain][SampleGraph.FDb]);
        Assert.Equal(1, v.FileIn[SampleGraph.FDb][SampleGraph.FMain]);
        Assert.Equal(2, v.FileDb[SampleGraph.FMain][("db:Orders", "writes", null)]);
        Assert.Equal(1, v.DbUsers["db:Orders"][("db:usp_Save", "writes")]);
        Assert.Equal(2, v.DbUsers["db:Orders"][(SampleGraph.FMain, "writes")]);
        Assert.Equal([SampleGraph.FMain, SampleGraph.FDb], v.ProjectFiles(SampleGraph.Proj));
        Assert.Equal([SampleGraph.TForm, SampleGraph.Save], v.FileSymbols(SampleGraph.FMain));
        Assert.Equal(2, v.ProjectDb(SampleGraph.Proj)[("db:Orders", "writes")]);
    }

    [Fact]
    public void Counter_most_common_is_stable()
    {
        var c = new Counter<string>();
        c.Add("a"); c.Add("b", 2); c.Add("c");
        Assert.Equal(["b", "a", "c"], c.MostCommon().Select(kv => kv.Key));
        Assert.Equal(["b"], c.MostCommon(1).Select(kv => kv.Key));
    }

    [Fact]
    public void Report_has_all_sections()
    {
        var stats = new Dictionary<string, int> { ["files_vb6"] = 3, ["refs_total"] = 4000, ["refs_resolved"] = 1000, ["odd"] = 5 };
        var unresolved = new Dictionary<string, int> { ["exec:usp_Missing"] = 3, ["call:x"] = 9 };
        var errors = new[] { new ParseError("Shop", "Sales/bad.frm", "boom | pipe") };
        var md = Report.BuildReport(SampleGraph.Create(), stats, unresolved, errors, ["something odd"]);
        Assert.StartsWith("# Codegraph Report\n\n## Summary", md);
        Assert.Contains("- Source files: 3  |  nodes: 13  |  edges: 10", md);
        Assert.Contains("1,000 of 4,000 (25.0%)", md);
        Assert.Contains("| vb6 | 3 |", md);
        Assert.Contains("**Other counters**", md);
        Assert.Contains("| Order Entry | exe | vb6 | 1.2.3 | Sales | 2 | 150 | 1 |", md);
        Assert.Contains("| Orders | table | 1 | 1 |", md);
        Assert.Contains("## Possibly unused database objects (1)", md);
        Assert.Contains("| table | Unused |", md);
        Assert.Contains("## Stored procedures called from code but not found (1)", md);
        Assert.Contains("| usp_Missing | 3 |", md);
        Assert.Contains("## Orphan source files (1)", md);
        Assert.Contains("| Shop | Sales/Old.bas | 7 |", md);
        Assert.Contains("### Order Entry (1)", md);
        Assert.Contains("- `Gone.bas`", md);
        Assert.Contains("## Parse errors (1)", md);
        Assert.Contains("- `Shop` `Sales/bad.frm`: boom | pipe", md);
        Assert.Contains("## Warnings (1)", md);
        Assert.Contains("- something odd", md);
        Assert.EndsWith("\n", md);
    }

    [Fact]
    public void Report_ranks_by_importance_and_lists_clusters_across_folders_once_measured()
    {
        var empty = new Dictionary<string, int>();
        var g = SampleGraph.Create();
        Assert.DoesNotContain("Most important", Report.BuildReport(g, empty, empty, [], []));
        CodeGraph.Analysis.Metrics.Apply(g);
        var md = Report.BuildReport(g, empty, empty, [], []);
        Assert.Contains("## Most important code files (top 25)", md);
        Assert.Contains("| Sales/modDb.bas | Shop | 1 | 1 |  |", md);        // frmMain uses it; no cluster
        Assert.DoesNotContain("| Sales/frmMain.frm |", md);                   // nothing uses it: no rank
        Assert.Contains("## Most important database objects (top 25)", md);
        Assert.Contains("| Orders | table | 2 | 1 |", md);
        Assert.True(md.IndexOf("| Orders | table", StringComparison.Ordinal) < md.IndexOf("| usp_Save | proc", StringComparison.Ordinal));
        Assert.Contains("## Most important projects (top 15)", md);
        Assert.Contains("0 clusters of 3+ files (0 files); 0 of them cross folders.", md);

        var c = CodeGraph.Tests.MetricsTests.CrossRepoCluster();
        CodeGraph.Analysis.Metrics.Apply(c);
        md = Report.BuildReport(c, empty, empty, [], []);
        Assert.Contains("5 clusters of 3+ files (21 files); 1 of them cross folders.", md);
        Assert.Contains("| 1 | Api/Ctl + Web/src (a1.cs) | 5 | 2 | Api/Ctl (3), Web/src (2) | a1.cs, a2.cs, a3.cs |", md);
    }

    [Fact]
    public void Report_does_not_count_uncounted_users()
    {
        var empty = new Dictionary<string, int>();
        var g = SampleGraph.Create();
        Assert.DoesNotContain("| proc | usp_Save |", Report.BuildReport(g, empty, empty, [], []));
        g.GetNode(SampleGraph.FDb)!.Data["uncounted"] = true;
        var md = Report.BuildReport(g, empty, empty, [], []);
        Assert.Contains("## Possibly unused database objects (2)", md);
        Assert.Contains("| proc | usp_Save |", md);   // only modDb.Load (uncounted) executes it
        Assert.Contains("Uncounted files and items (see \"uncounted\" in the config) may touch them.", md);
        Assert.Contains("| usp_Save | proc | 0 | 0 |", md);
        Assert.Contains("| Sales/modDb.bas | Shop | 1 |", md);          // used by frmMain, which counts
        g.GetNode(SampleGraph.FDb)!.Data.Remove("uncounted");
        g.GetNode(SampleGraph.FMain)!.Data["uncounted"] = true;
        Assert.DoesNotContain("| Sales/modDb.bas | Shop |", Report.BuildReport(g, empty, empty, [], []));   // its only user does not count
    }

    [Fact]
    public void Report_without_problems_says_none()
    {
        var md = Report.BuildReport(new CodeGraph.Model.Graph(), new Dictionary<string, int>(), new Dictionary<string, int>(), [], []);
        Assert.Contains("## Parse errors (0)\n\n_none_", md);
        Assert.Contains("## Warnings (0)\n\n_none_", md);
        Assert.DoesNotContain("Stored procedures called", md);
    }
}
