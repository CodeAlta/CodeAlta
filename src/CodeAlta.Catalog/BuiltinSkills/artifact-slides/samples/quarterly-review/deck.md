---
slides: 1
title: Northstar Cloud — Q4 Business & Platform Review
theme: warm-canvas
lang: en
defaults:
  mode: light
  transition: fade
chrome:
  header: NORTHSTAR CLOUD · Q4 2026
  footer: BOARD & ENGINEERING REVIEW · ARCHIVAL EDITION
  number: true
---

<!-- slide id="cover" layout="title" section="Executive Summary" chrome="hide" -->
::: slot {name=kicker}
<span class="exec-pill">Q4 2026 Quarterly Review</span>
:::

# Northstar Cloud<br>Business &amp; Platform Review

Strong enterprise expansion, record gross margins, and our multi-region edge runtime launch.

::: slot {name=meta}
<div class="exec-meta"><span>Prepared by Product &amp; Platform Leadership</span><span>·</span><span>December 2026</span></div>
:::

::: notes
Welcome everyone to our Q4 2026 Business and Platform Review. We will walk through headline ARR performance, regional unit economics, the new multi-region routing architecture, and Q1 priorities.
:::

---

<!-- slide id="kpis" layout="content" section="Executive Summary" -->
# Quarter in numbers

::: block {.kpi-grid}
<div class="kpi-card" data-enter="rise">
  <span class="kpi-label">Annual Recurring Revenue</span>
  <span class="kpi-value">$48.6M</span>
  <span class="kpi-delta">+34% YoY</span>
  <p>Added $4.2M net-new ARR in Q4, led by Enterprise expansions.</p>
</div>
<div class="kpi-card" data-enter="rise" style="--enter-delay:70ms">
  <span class="kpi-label">Net Dollar Retention</span>
  <span class="kpi-value">124%</span>
  <span class="kpi-delta">+3 pts QoQ</span>
  <p>Multi-product adoption crossed 62% across accounts over $100K.</p>
</div>
<div class="kpi-card" data-enter="rise" style="--enter-delay:140ms">
  <span class="kpi-label">Global Availability</span>
  <span class="kpi-value">99.98%</span>
  <span class="kpi-delta">Zero Sev-1</span>
  <p>Active-active failover cut planned maintenance windows to zero.</p>
</div>
<div class="kpi-card" data-enter="rise" style="--enter-delay:210ms">
  <span class="kpi-label">Edge p99 Latency</span>
  <span class="kpi-value">18 ms</span>
  <span class="kpi-delta">&minus;41% YoY</span>
  <p>Regional read replicas now serve 94% of traffic locally.</p>
</div>
:::

::: notes
Highlight the balance between commercial growth ($48.6M ARR, 124% NRR) and platform efficiency (18ms p99 latency with zero Sev-1 incidents all quarter).
:::

---

<!-- slide id="revenue-chart" layout="content-chart" section="Financials & Growth" -->
# Enterprise led $48.6M ARR growth

- **Enterprise** grew **46% YoY** to $28.4M, now 58% of total ARR.
- **Mid-Market** reached $14.1M with 78% self-assisted onboarding.
- **Self-Serve** remained our primary pipeline engine at $6.1M ARR.
- Gross margin expanded to **82.4%** as compute utilization improved.

:::: slot {name=media}
::: chart {type=bar title="Quarterly ARR by Segment ($M)" legend=top unit="$M"}
| Quarter | Enterprise | Mid-Market | Self-Serve |
| --- | ---: | ---: | ---: |
| Q1 2026 | 20.8 | 11.4 | 5.2 |
| Q2 2026 | 23.1 | 12.2 | 5.5 |
| Q3 2026 | 25.6 | 13.1 | 5.8 |
| Q4 2026 | 28.4 | 14.1 | 6.1 |
:::
::::

::: notes
Call attention to the accelerating Enterprise slope between Q3 and Q4. Every quarter is native chart data so finance can edit the figures directly in PowerPoint or Word after export.
:::

---

<!-- slide id="unit-economics" layout="table" section="Financials & Growth" -->
# Regional unit economics

| Region | Q4 ARR | YoY Growth | Gross Margin | Net Retention | Payback |
| --- | ---: | ---: | ---: | ---: | ---: |
| North America | $29.8M | +32% | 83.6% | 126% | 11 mo |
| EMEA | $12.9M | +39% | 81.1% | 122% | 13 mo |
| APAC | $5.9M | +35% | 79.4% | 119% | 14 mo |
| **Total / Weighted** | **$48.6M** | **+34%** | **82.4%** | **124%** | **12 mo** |

::: slot {name=caption}
Audited management figures for Q4 2026. Gross margin includes multi-region replication and dedicated edge POPs.
:::

::: notes
EMEA was our fastest-growing theater at +39% YoY after opening our Frankfurt and Dublin regional clusters.
:::

---

<!-- slide id="tech-architecture" layout="two-column" section="Platform & Architecture" -->
# Routing pipeline, SLA math &amp; policy engine

::: slot {name=left}
```mermaid
flowchart LR
  Client[Edge Client] --> Router[Geo Router]
  Router --> Primary[Region A · 12ms]
  Router --> Failover[Region B · 18ms]
  Primary --> Ledger[(Replicated Store)]
  Failover --> Ledger
```

Effective availability across $R$ independent regions scales geometrically ($O(\log R)$ failover):

$$
A_{\text{eff}} = 1 - \prod_{r=1}^{R}\left(1 - a_r\right) = 99.984\%
$$
:::

::: slot {name=right}
```csharp
public sealed class RegionRouter
{
    // Picks the lowest-latency healthy region
    public RegionRoute Select(
        ReadOnlySpan<RegionHealth> regions,
        double maxMs)
    {
        RegionHealth? best = null;
        foreach (var r in regions)
        {
            if (r.Healthy && r.P99Ms <= maxMs &&
                (best is null || r.P99Ms < best.P99Ms))
                best = r;
        }
        return best is not null
            ? RegionRoute.Direct(best.Id, best.P99Ms)
            : RegionRoute.Fallback("eu-west-1");
    }
}
```

- Deterministic routing keeps tail latency bounded at $p_{99} \le 20\text{ ms}$.
- Zero heap allocations on the hot path using `ReadOnlySpan<T>`.
:::

::: notes
This slide demonstrates three technical building blocks compiled directly from Markdown: a theme-matched Mermaid routing flowchart, KaTeX SLA availability math, and light-mode C# syntax highlighting that exports as native colored runs in PowerPoint and Word.
:::

---

<!-- slide id="roadmap" layout="content" section="Roadmap" -->
# Q1 2027 strategic priorities

::: steps
- **Dedicated Enterprise VPC peering** — private AWS PrivateLink and Azure Private Link endpoints in 6 regions.
- **Automated workload tiering** — cut cold-storage COGS by an estimated 18% while preserving $p_{99} < 25\text{ ms}$.
- **SOC 2 Type II &amp; ISO 27001 renewal** — continuous compliance telemetry wired into customer trust portals.
- **Self-serve usage forecasting** — real-time seat and compute projections inside the customer billing console.
:::

::: notes
Walk through each step sequentially using click builds so the board focuses on one initiative at a time.
:::

---

<!-- slide id="appendix-pricing" layout="content" section="Roadmap" skip="true" -->
# Appendix · Draft FY27 enterprise rate card

- Proposed Tier 1 floor: $42,000/yr (up from $36,000/yr).
- Volume discount cap at 18% without CFO sign-off.
- Kept skipped for the board deck until Finance finalizes Q1 packaging.

::: notes
This slide is intentionally skipped so it appears dimmed in Sorter and is stripped from audience exports by default.
:::

---

<!-- slide id="closing" layout="quote" section="Roadmap" tone="inverted" chrome="hide" -->
> Predictable growth comes from engineering discipline at every layer of the stack.

::: slot {name=attribution}
Thank you · Questions &amp; Discussion
:::

::: notes
Open the floor for Q&A.
:::
