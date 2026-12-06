# Skill catalog routing (#518)

This opt-in experiment spends real Claude Code and Codex CLI tokens. `CodeAlta.Evals` runs Code Mode tasks and adaptive model scenarios through `altacli`; that host defaults to Full. This experiment instead renders the three catalog bodies with `AgentInstructionTemplateProvider`, supplies them to fresh CLI sessions, and gives each a read-only fixture `alta` MCP tool. No settings in a real CodeAlta or CLI profile are edited. Use signed-in CLIs, .NET 11 and Python 3.

```powershell
$fixture = (New-Item -ItemType Directory (Join-Path $env:TEMP (New-Guid))).FullName
dotnet run -c Debug --file benchmarks/skill-catalog/render.cs -- $fixture
python benchmarks/skill-catalog/run.py $fixture --repeat 2
```

The fixture's CodeAlta-only `profile/skills` is outside the sessions' working directories and the CLIs' native skill roots. All skills are non-preferred, have the same generic heading, and describe distinct conditions after character 100. Only reading the instructions reveals the opaque disposition. Every fresh session receives one matching or negative prompt; order is shuffled with seed 518. At **13** and **61** entries old Auto was byte-for-byte Compact. Full is the positive control. Budgeted Auto uses the default unknown-window floor (8,000 characters) for **both** CLIs to exercise degradation on identical inputs. The CLI's own context length and ordinary instructions still apply.

`results.jsonl` has one record per attempt, including errors (do not score those as misses). `*.txt` are the actual catalogs. `*.log` are private local CLI transcripts; do not publish them. `correct` on a match means the target alone was selected, evidenced by activation or returning its disposition (e.g. after `show`); on a negative it means no skill was selected. `false_selection` means any wrong skill was selected. `lookups` counts all `skill list` and `skill show` calls, including a `show` used in lieu of activation. `tokens` is the CLI-reported **whole-turn input** across requests, including cache reads/writes; it is not just the tokens for the catalog. Treat two repeats as a routing smoke test, not a population estimate.

## December 6, 2026 run

Claude Code 2.1.292 (Haiku 4.5, `claude-haiku-4-5-20251001`) and Codex CLI 0.161.0 (`gpt-6.1-sol`, low effort). All 48 sessions completed. Each row represents two matching and two negative prompts **per provider**. Every provider and mode got both matches right and made zero false selections. The measurable difference was discovery cost, not accuracy.

| Visible | Catalog | Catalog chars | Claude show/list | Claude mean input tokens | Codex show/list | Codex mean input tokens |
|---:|---|---:|---:|---:|---:|---:|
| 13 | Old Auto | 3,107 | 4 | 17,946 | 4 | 42,618 |
| 13 | Full | 5,014 | 0 | 13,397 | 2 | 30,769 |
| 13 | Budgeted Auto | 5,014 | 0 | 13,390 | 2 | 30,498 |
| 61 | Old Auto | 705 | 2 | 17,044 | 4 | 45,324 |
| 61 | Full | 21,766 | 0 | 20,306 | 2 | 41,159 |
| 61 | Budgeted Auto | 7,942 | 0 | 14,240 | 2 | 31,759 |

At 13, Full and budgeted Auto were identical. At 61, budgeted Auto kept all 61 names and shortened 43 descriptions. Show/list counts are totals across four sessions; mean input is rounded to the nearest token. Counts exclude `search`, which the fixture implements as a word lookup rather than CodeAlta's search index. This comparison tests catalog-driven routing, not end-to-end performance of the Desktop host or a sweep of context-window sizes.
