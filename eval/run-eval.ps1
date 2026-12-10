<#
.SYNOPSIS
  Asks a set of questions with known answers through the codegraph MCP server, once per model and per variant
  (a variant is one codegraph.exe, e.g. the build before and after a change to the instructions), and scores the
  answers. See README.md in this folder.

.EXAMPLE
  ./eval/run-eval.ps1 -Questions eval/local/questions.json -Out eval/local/results/2026-01-31-instructions `
      -Variants @{ old = 'C:\old\publish\codegraph.exe'; new = '.\publish\codegraph.exe' }

.EXAMPLE
  ./eval/run-eval.ps1 -Questions eval/local/questions.json -Out eval/local/results/2026-01-31-instructions -ScoreOnly
#>
param(
    [Parameter(Mandatory)][string]$Questions,
    [Parameter(Mandatory)][string]$Out,
    [hashtable]$Variants = @{},
    [string[]]$Models = @('claude-haiku-5-5', 'claude-sonnet-5-5', 'claude-fable-5-2'),
    [string]$Config = (Join-Path $PSScriptRoot '..\codegraph.json'),
    [string]$Claude = (Join-Path $HOME '.local\bin\claude.exe'),
    [int]$Parallel = 3,
    [double]$MaxUsd = 2,
    # only these question ids (default: all)
    [string[]]$Only = @(),
    [switch]$ScoreOnly
)
$ErrorActionPreference = 'Stop'

# the read-only tools; `remember` writes knowledge files, so the runs may not call it
$tools = 'search', 'show', 'impact', 'path', 'source', 'db_usage', 'report', 'text_search', 'status' |
    ForEach-Object { "mcp__codegraph__$_" }

$qs = @(Get-Content -Raw $Questions | ConvertFrom-Json)
if ($Only.Count -gt 0) { $qs = @($qs | Where-Object { $Only -contains $_.id }) }
$runs = Join-Path $Out 'runs'
New-Item -ItemType Directory -Force $runs | Out-Null
$Out = (Resolve-Path $Out).Path
$runs = Join-Path $Out 'runs'

if (-not $ScoreOnly) {
    if ($Variants.Count -eq 0) { throw 'Give -Variants @{ name = "path\to\codegraph.exe"; ... }' }
    $config = (Resolve-Path $Config).Path
    # an empty folder to run in, so no CLAUDE.md, skill or project setting takes part
    $cwd = Join-Path $Out 'cwd'
    New-Item -ItemType Directory -Force $cwd | Out-Null
    $jobs = foreach ($v in $Variants.Keys) {
        $exe = (Resolve-Path $Variants[$v]).Path
        $mcp = Join-Path $Out "mcp-$v.json"
        @{ mcpServers = @{ codegraph = @{ command = $exe; args = @('mcp', '-c', $config) } } } |
            ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $mcp
        foreach ($m in $Models) {
            foreach ($q in $qs) {
                [pscustomobject]@{ Id = $q.id; Prompt = $q.question; Variant = $v; Model = $m; Mcp = $mcp
                                   File = Join-Path $runs "$($q.id)__${v}__$m.json" }
            }
        }
    }
    $todo = @($jobs | Where-Object { -not (Test-Path $_.File) -or (Get-Item $_.File).Length -eq 0 })
    Write-Host "$($todo.Count) run(s) to do, $($jobs.Count - $todo.Count) already there"
    $todo | ForEach-Object -ThrottleLimit $Parallel -Parallel {
        $j = $_
        Set-Location $using:cwd
        $started = Get-Date
        $text = & $using:Claude -p $j.Prompt --model $j.Model --output-format json --mcp-config $j.Mcp `
            --strict-mcp-config --tools '' --allowedTools @($using:tools) --no-session-persistence `
            --max-budget-usd $using:MaxUsd 2>&1 | Out-String
        Set-Content -Encoding utf8 -Path $j.File -Value $text
        Write-Host ("{0,-22} {1,-4} {2,-18} {3,4:0}s" -f $j.Id, $j.Variant, $j.Model, ((Get-Date) - $started).TotalSeconds)
    }
}

# ---- score ----
$expect = @{}
foreach ($q in $qs) { $expect[$q.id] = @($q.expect) }
$rows = foreach ($f in Get-ChildItem $runs -Filter *.json) {
    $id, $variant, $model = $f.BaseName -split '__'
    if (-not $expect.ContainsKey($id)) { continue }
    $raw = Get-Content -Raw $f.FullName
    $r = $null
    # the CLI may print warnings before the JSON object
    $at = $raw.IndexOf('{')
    if ($at -ge 0) { try { $r = $raw.Substring($at) | ConvertFrom-Json } catch { } }
    $answer = if ($r) { [string]$r.result } else { '' }
    $norm = $answer.Replace('\', '/')
    $missing = @($expect[$id] | Where-Object { $norm.IndexOf($_.Replace('\', '/'), [StringComparison]::OrdinalIgnoreCase) -lt 0 })
    [pscustomobject]@{
        question = $id; variant = $variant; model = $model
        correct  = [int]($r -and -not $r.is_error -and $missing.Count -eq 0)
        missing  = $missing -join '; '
        turns    = if ($r) { $r.num_turns } else { $null }
        cost_usd = if ($r) { [math]::Round([double]$r.total_cost_usd, 4) } else { $null }
        seconds  = if ($r) { [math]::Round($r.duration_ms / 1000) } else { $null }
        out_tokens = if ($r) { $r.usage.output_tokens } else { $null }
        error    = if (-not $r) { 'no result' } elseif ($r.is_error) { [string]$r.subtype } else { '' }
    }
}
$rows | Sort-Object question, model, variant | Export-Csv -Encoding utf8 (Join-Path $Out 'scores.csv')

$md = [System.Text.StringBuilder]::new()
[void]$md.AppendLine("| Model | Variant | Correct | Turns (mean) | Cost per question | Seconds (mean) |")
[void]$md.AppendLine("|---|---|---|---|---|---|")
foreach ($g in $rows | Group-Object model, variant | Sort-Object Name) {
    $n = $g.Group.Count
    [void]$md.AppendLine(("| {0} | {1} | {2} of {3} | {4:0.0} | `${5:0.000} | {6:0} |" -f $g.Group[0].model, $g.Group[0].variant,
        ($g.Group | Measure-Object correct -Sum).Sum, $n,
        ($g.Group | Measure-Object turns -Average).Average,
        ($g.Group | Measure-Object cost_usd -Average).Average,
        ($g.Group | Measure-Object seconds -Average).Average))
}
[void]$md.AppendLine()
$cols = @($rows | ForEach-Object { "$($_.model) / $($_.variant)" } | Sort-Object -Unique)
[void]$md.AppendLine("| Question | " + ($cols -join ' | ') + " |")
[void]$md.AppendLine("|---|" + ('---|' * $cols.Count))
foreach ($g in $rows | Group-Object question | Sort-Object Name) {
    $cells = foreach ($c in $cols) {
        $r = $g.Group | Where-Object { "$($_.model) / $($_.variant)" -eq $c } | Select-Object -First 1
        if (-not $r) { '-' } elseif ($r.error) { "error" } elseif ($r.correct) { "ok ($($r.turns))" } else { "wrong ($($r.turns))" }
    }
    [void]$md.AppendLine("| $($g.Name) | " + ($cells -join ' | ') + " |")
}
Set-Content -Encoding utf8 (Join-Path $Out 'summary.md') $md.ToString()
Write-Host $md.ToString()
