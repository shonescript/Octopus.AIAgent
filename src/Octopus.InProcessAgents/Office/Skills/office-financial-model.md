# Build a traceable financial model

Use this workflow for linked statements, valuation, acquisitions, recurring revenue and scenario analysis. Establish the decision, reporting currency and scale, historical cutoff, period frequency and forecast horizon. Record unresolved assumptions explicitly. Keep estimates visibly distinct from supplied actuals.

## Connect inputs, calculations and outputs

Start with a working dependency chain. Here the prior revenue of 120 and the growth rate of 10% are illustrative. The forecast is 132 in the same units. Replace both drivers and the source note with the user's data before delivery.

```text
office create forecast.xlsx
office set forecast.xlsx /Sheet1 --prop name=Inputs --prop tabColor=FFC000
office add forecast.xlsx / --type sheet --prop name=Calc
office add forecast.xlsx / --type sheet --prop name=Summary
office set forecast.xlsx /Calc --prop tabColor=4472C4
office set forecast.xlsx /Summary --prop tabColor=70AD47
office set forecast.xlsx /Inputs/A1 --prop value="Revenue (USD m)"
office set forecast.xlsx /Inputs/B1 --prop value=120 --prop font.color=0000FF
office set forecast.xlsx /Inputs/A2 --prop value="Annual growth"
office set forecast.xlsx /Inputs/B2 --prop value=0.10 --prop numFmt=0.0% --prop font.color=0000FF --prop fill=FFFF00
office add forecast.xlsx /Inputs --type comment --prop ref=B2 --prop text="Illustrative growth assumption"
office set forecast.xlsx /Calc/A1 --prop value="Projected revenue"
office set forecast.xlsx /Calc/B1 --prop formula="Inputs!B1*(1+Inputs!B2)" --prop font.color=008000
office set forecast.xlsx /Summary/A1 --prop value="Forecast sales (USD m)" --prop font.bold=true
office set forecast.xlsx /Summary/B1 --prop formula=Calc!B1 --prop font.color=008000 --prop 'numFmt=#,##0.0;(#,##0.0);"-"'
office set forecast.xlsx /Summary/col[A] --prop width=30
office set forecast.xlsx /Summary/col[B] --prop width=18
office get forecast.xlsx /Summary/B1 --json
office validate forecast.xlsx
```

Build each zone in dependency order. Inputs hold sourced hardcodes in blue `0000FF`, with yellow `FFFF00` fill for decisions requiring review. Cite document, date and page beside each input or in a cell comment. Use black `000000` for local formulas and green `008000` for links to other sheets. Identify existing external links in red `FF0000` and disclose unavailable dependencies. Keep computed outputs live. Write prose as `value`. Quote sheet names containing spaces or punctuation inside formulas, for example `"'P&L'!B3"`.

Use consistent fonts, explicit widths, fixed label columns and frozen headers. Label historical and forecast periods as text such as FY25A and FY26E. Put currency and scale in headings, show negatives in parentheses and zero as a dash. Use `0.0%` for rates and `0.0"x"` for multiples. Document the sign convention and distinguish blank or unavailable values from zero.

## Select the calculation schedule

### Three linked statements

1. Set period columns and sourced opening balances. Project revenue using prior sales and period growth. Derive COGS, gross profit, operating costs, EBITDA, depreciation, EBIT, interest, taxes and net income.
2. Roll receivables, inventory and payables using days and the appropriate sales or cost base. With negative COGS, use its positive magnitude for payables. Roll fixed assets by capital expenditure less depreciation and retained earnings by net income less distributions.
3. Start operating cash flow with net income, add noncash charges and subtract the increase in working capital. Include investing and financing movements once. Opening cash in each forecast period equals prior ending cash. Link balance-sheet cash to the cash flow statement.
4. Calculate assets minus liabilities minus equity and reconcile closing cash independently in **every** period. Both differences should be zero within the stated rounding tolerance. Fix upstream signs or missing flows instead of inserting balancing amounts.

### Discounted cash flow

Forecast unlevered free cash flow from after-tax EBIT plus depreciation less capital expenditure and the increase in operating working capital. Derive WACC from market weights, cost of equity and after-tax cost of debt. Confirm weights sum to one. Require WACC above perpetual growth before using `FCF_last*(1+g)/(WACC-g)`. Mark invalid cases visibly.

Discount explicit yearly cash flows with `NPV`, adding any time-zero flow separately. Discount terminal value from the last forecast date exactly once. For irregular dates use `XNPV` with a defined valuation date. Reconcile enterprise value through net debt and other claims to equity, then divide by positive diluted shares. Tie units throughout.

### Leveraged buyout and recurring revenue

Balance sources against uses including refinanced debt and itemized transaction and financing fees. Choose either stated sponsor equity or a clearly labeled residual. Roll each debt tranche from opening to closing, cap sweeps at available excess cash and principal, and cap revolver draws at remaining capacity. Prefer interest on opening debt when the alternative creates a circular dependency. Avoid writing circular formula chains. Iteration settings cannot establish convergence.

Bridge exit enterprise value to proceeds after debt and cash. Compute MOIC from distributions over invested equity. Use signed flows with `IRR` for regular intervals or `XIRR` for actual dates. Reconcile any preferred return, catch-up and residual split to available proceeds. For subscription forecasts, roll opening ARR through new sales, expansion, contraction and churn. Align monthly and annual units before computing retention, acquisition payback or lifetime value.

## Make scenarios auditable

Give drivers reused three or more times a workbook name. Inspect all users of a name after edits. The following replaces the earlier growth reference with an equivalent named input.

```text
office add forecast.xlsx / --type namedrange --prop name=GrowthRate --prop ref=Inputs!$B$2
office set forecast.xlsx /Calc/B1 --prop formula="Inputs!B1*(1+GrowthRate)" --prop font.color=008000
office set forecast.xlsx /Summary/B1 --prop formula=Calc!B1
office query forecast.xlsx namedrange --json
office get forecast.xlsx /Calc/B1 --json
office set forecast.xlsx / --prop calc.fullCalcOnLoad=true --prop activeTab=Summary
```

Use one scenario selector. A list validation can select Base, Upside or Downside, with `INDEX` and exact `MATCH` reading the corresponding driver column. In a two-axis grid, calculate each result from its own row and column assumptions. For example, `$C15` fixes the discount-rate column and `D$14` fixes the growth row. Reconcile the center to the base valuation and check both directions of change.

## Check the model before delivery

```text
office view forecast.xlsx issues
office query forecast.xlsx 'cell[type=Number]' --json
office query forecast.xlsx 'cell:has(formula)' --json
office get forecast.xlsx /Summary/B1 --json
office view forecast.xlsx html
office validate forecast.xlsx
```

Audit calculation and output sheets for numeric literals, unused names, formula errors and leaked placeholders. Verify each key result against the source and compare `format.formula`, `cachedValue`, `computedValue` and `evaluated`. Reapply stale formulas in dependency order, then repeat balance, sensitivity and cache checks. Recalculation on open alone cannot guarantee today's preview. Disclose any unresolved result. For print, scope the summary with `printArea` and landscape `fitToPage=1x1`, then inspect for clipped text or `###`. Keep supporting schedules accessible in the working model.
