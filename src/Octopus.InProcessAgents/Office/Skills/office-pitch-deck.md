# Build a fundraising presentation

For a capital raise, confirm the round, amount, currency, target date, investors, business model, prior round, current cash, metrics and next milestone. Record the reporting cutoff, sources and assumptions. Request missing facts before making investor-facing claims.

## Establish the visual language

Match any existing deck and brand guidance. Use a new filename. Replace **all fictional examples** below with verified information.

```text
office create funding.pptx
office add funding.pptx / --type slide --prop layout=blank --prop background=102746
office add funding.pptx /slide[1] --type shape --prop name=Company --prop text="Northline" --prop x=2cm --prop y=4cm --prop width=29.8cm --prop height=4cm --prop font=Georgia --prop size=54 --prop bold=true --prop color=FFFFFF --prop align=center --prop fill=none
office add funding.pptx /slide[1] --type shape --prop name=Tagline --prop text="Route planning for independent delivery fleets" --prop x=2cm --prop y=9cm --prop width=29.8cm --prop height=2cm --prop font=Calibri --prop size=24 --prop color=D8E9FA --prop align=center --prop fill=none
office add funding.pptx /slide[1] --type shape --prop name=Round --prop text="Series A · $8M USD · June 2026" --prop x=2cm --prop y=13cm --prop width=29.8cm --prop height=2cm --prop font=Calibri --prop size=18 --prop color=FFFFFF --prop align=center --prop fill=none
office view funding.pptx text
office validate funding.pptx
```

## Choose the proof for this round

Adapt these ranges to the founder's stage and time budget.

- **Seed, 10–12 slides.** Concentrate on insight, the customer problem, the solution, the founders' relevant experience and timing. Label early interviews, design partners, pilots and paying customers separately.
- **Series A, 12–16.** Demonstrate product fit with retention, repeated use, renewal or conversion. Explain the initial segment and a bottom-up market estimate. Mark estimates derived from small cohorts.
- **Series B, 18–22.** Show how growth repeats. Include acquisition costs, payback, gross margin, retention cohorts, competitive comparisons and a plan to deploy capital efficiently.
- **Series C, 20–24.** Reconcile multiyear financials, operating leverage, defensibility, geographic expansion and leadership depth. Explain which constraints scale adds.
- **Bridge or extension, 8–10.** Start with progress since the previous raise, the remaining gap and the specific milestone. Distinguish committed capital from interest. Show the runway with and without the bridge.

## Write the investment argument

Plan the cover, problem, solution, market, product, business model, traction, team, financial plan and ask. Give each slide one claim.

1. Quantify a real customer's pain with two or three dated, sourced facts. Include a “why now” page where a change in cost, behavior, technology or regulation creates the opportunity.
2. Explain the product in one sentence. Show the mechanism in three steps with directional arrows or use an authorized product image. Compare against actual alternatives, including the current manual process, using the same evaluation criteria.
3. Size the market from a consistent method. Show total addressable market (TAM), reachable segment (SAM) and obtainable share (SOM) for a stated period. For a bottom-up estimate, multiply eligible accounts by annual spend, apply segment filters and constrain adoption by distribution capacity. Cite the source, year and assumptions. Confirm SOM ≤ SAM ≤ TAM.
4. State who pays, for what unit and how often. Choose evidence that fits the business. Separate commercial traction, contracts, bookings, cash collected, recurring run rate and recognized revenue.
5. Give each team member a role, a relevant former employer or project and one substantiated result. Use approved logos and distinguish customers from partners.
6. Present historical periods and forecasts distinctly. For a four-year model, reconcile revenue, gross profit, operating results and cash with the source model. Show the assumptions that drive acquisition, expansion, churn, cost and hiring. Include a downside case if supplied.
7. End on the amount, instrument if known, allocation, runway and next measurable milestone. A typical allocation separates engineering, go-to-market, administration and reserve. Reflect the actual operating plan. Check percentages sum to 100% and amounts to the raise. For steady positive net burn, available cash divided by monthly net burn estimates runway. Use a monthly cash plan for changing burn.

## Match evidence to the business

- For subscriptions, annualize recurring monthly revenue only when representative. Net revenue retention compares the same starting customer cohort after expansion, contraction and losses, excluding new customers. CAC uses fully loaded acquisition costs divided by acquired customers over a matched window. Divide CAC by monthly gross profit per new customer for payback in months. A simple LTV estimate uses monthly revenue per account × gross margin fraction ÷ monthly customer churn fraction. Explain instability for small samples and omit the estimate when churn is zero.
- For consumer products, show the experience, active use, repeat rate and retention by cohort. Hardware also needs contribution margin and shipped units. For marketplaces, pair GMV with take rate, time to match and liquidity on both sides.
- For frontier technology, compare measured benchmarks with a dated baseline and identify milestones, commercialization evidence and defensibility. For regulated products, show pipeline stages, evidence status, regulatory dependencies and the cash required to reach the next milestone. Separate completed events from projections.

## Show traction without exaggeration

Use even periods, explicit units and dated sources. Anchor nonnegative traction at zero. Keep losses visible. This example isolates the traction slide.

```text
office help pptx add chart
office add funding.pptx / --type slide --prop layout=blank --prop background=FFFFFF
office add funding.pptx /slide[2] --type shape --prop name=Trend --prop text="Recurring revenue reached $2M ARR" --prop x=1.5cm --prop y=1.3cm --prop width=30cm --prop height=2.5cm --prop font=Georgia --prop size=36 --prop bold=true --prop color=102746 --prop fill=none
office add funding.pptx /slide[2] --type chart --prop chartType=line --prop series1.name="ARR (USD millions)" --prop series1.values=0.8,1.1,1.6,2 --prop series1.color=075A71 --prop categories="Q2 2025,Q3 2025,Q4 2025,Q1 2026" --prop axismin=0 --prop x=2cm --prop y=4.8cm --prop width=28cm --prop height=10cm
office add funding.pptx /slide[2] --type shape --prop text="Illustrative data · quarter-end subscription run rate" --prop x=2cm --prop y=16cm --prop width=28cm --prop height=1cm --prop font=Calibri --prop size=14 --prop color=36454F --prop fill=none
office add funding.pptx /slide[2] --type notes --prop text="Explain how active contracts are annualized and which revenue is excluded."
office get funding.pptx /slide[2]/chart[1] --json
```

## Review before sharing

On widescreen slides use 1.5 cm margins, at least 0.76 cm gaps, titles of 36 pt or more, 18 pt body copy and high contrast. Alternate a three-stat row, a chart beside commentary, a comparison table and a product view. Add speaking notes on every content page.

```text
office view funding.pptx text
office query funding.pptx chart --json
office view funding.pptx issues
office view funding.pptx html --page 2
office validate funding.pptx
```

Review every page for clipped labels, unsupported claims, inconsistent currencies, dates, units or denominators, missing sources and leftover examples. Confirm the chart's `axisMin`, the ask on both cover and closing, team credentials and the funding calculation. Fix and recheck. Report any unverified numbers or presentation-viewer details explicitly.
