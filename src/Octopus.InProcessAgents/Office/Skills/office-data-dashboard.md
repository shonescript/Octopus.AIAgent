# Turn tabular data into an Excel dashboard

Build one workbook that opens on the Dashboard sheet and answers the user's most important question at a glance. Identify the audience, period, units, comparisons and decisions first. Reserve a simpler table for requests that need only a filtered list or a single total.

## Start with linked cells

The example uses three sample months. It should produce total sales of 950 and an average of approximately 316.67. Replace the illustrative records with the actual data. Keep the source cells visible so the chart and formulas can be inspected.

```text
office create metrics.xlsx
office set metrics.xlsx /Sheet1 --prop name=Data
office batch metrics.xlsx --commands '[{"op":"import","parent":"/Data","text":"Month,Sales\nJan,240\nFeb,320\nMar,390","props":{"header":"true"}}]'
office set metrics.xlsx /Data/A1:B1 --prop fill=1F3864 --prop font.color=FFFFFF --prop font.bold=true
office set metrics.xlsx /Data/col[A] --prop width=16
office set metrics.xlsx /Data/col[B] --prop width=16
office add metrics.xlsx / --type sheet --prop name=Dashboard
office set metrics.xlsx /Dashboard/A1 --prop value="Total sales (USD)"
office set metrics.xlsx /Dashboard/A2 --prop formula="SUM(Data!B2:B4)" --prop numFmt="#,##0"
office set metrics.xlsx /Dashboard/C1 --prop value="Average per month (USD)"
office set metrics.xlsx /Dashboard/C2 --prop formula="AVERAGE(Data!B2:B4)" --prop numFmt="#,##0.00"
office set metrics.xlsx /Dashboard/col[A] --prop width=26
office set metrics.xlsx /Dashboard/col[C] --prop width=28
office set metrics.xlsx /Dashboard/row[2] --prop height=32
office set metrics.xlsx /Dashboard/A1:C1 --prop font.size=9 --prop font.bold=true --prop font.color=666666
office set metrics.xlsx /Dashboard/A2:C2 --prop font.size=20 --prop font.bold=true --prop fill=F0F4FF
office set metrics.xlsx / --prop activeTab=Dashboard --prop calc.fullCalcOnLoad=true
office get metrics.xlsx /Dashboard/A2 --json
office validate metrics.xlsx
```

## Prepare the data and choose the layout

1. For an existing workbook, inspect its outline, header row, last row and a sample of records. For a workspace CSV or TSV, import into an empty Data sheet using `--file` and `--header`. Check separator, date types, leading zeros, missing periods, duplicates and whether a total row is already present. Confirm what each row represents before aggregating.
2. Keep raw records on Data. If more than one record contributes to a point, build a visible Summary sheet with one row per period or category. Use bounded `SUMIFS` or `COUNTIFS` ranges of equal length. For dates use actual dates and explicit period boundaries. For weighted metrics aggregate the numerator and denominator separately and handle zero denominators. A helper column plus `SUMIF` can simplify array calculations.
3. Apply header fills, number formats and column widths to every source sheet. A frozen header helps on tall tables. Give ten or more records a useful scanning aid, such as data bars on a numeric column. Keep the rules tied to a business threshold or the actual distribution.
4. Build Dashboard last, after the data and summary formulas are final. Link every KPI to a cell or a range. For an executive view place three to five key figures across the top, a wide trend below and smaller comparisons underneath. For operations put KPIs down the left and trends to the right. When metrics have equal weight, use a two-by-three scorecard.

Scale to the evidence. Fewer than ten rows usually merit one or two KPIs and a single chart. For 10–50 records consider two or three KPIs and two charts. Larger sets can support three to five KPIs and two or three charts if each answers a distinct question. Label the reporting period and unit on the dashboard itself.

## Connect the visuals

Use a descriptive title and series name. Supply matching category and value ranges, with headers excluded from both. Use the same preset and color meaning throughout. Add charts outside the KPI area and check the returned anchor and series after each addition.

```text
office help xlsx add chart
office add metrics.xlsx /Dashboard --type chart --prop chartType=line --prop title="Monthly sales (USD)" --prop series1.name=Sales --prop series1.values=Data!B2:B4 --prop series1.categories=Data!A2:A4 --prop preset=dashboard --prop anchor=A5:K20
office get metrics.xlsx /Dashboard/chart[1] --depth 1
office help xlsx sparkline
office set metrics.xlsx /Dashboard/col[B] --prop width=14
office add metrics.xlsx /Dashboard --type sparkline --prop cell=B2 --prop range=Data!B2:B4 --prop type=line --prop color=4472C4 --prop highPoint=true --prop highMarkerColor=2E7D32
office help xlsx add databar
office add metrics.xlsx /Data --type databar --prop sqref=B2:B4 --prop color=4472C4
```

- Choose a line for ordered time, columns for category comparisons, stacked columns for additive components and a doughnut for a small number of shares. Use scatter for paired numeric data with horizontal values in `series1.categories`. For budget versus actual, choose a combo and set `combosplit` at creation.
- Keep chart sources visible and linked. For a rectangular source set `dataRange=Summary!A1:C13` with category labels and a series header row. Use separate `seriesN` properties for noncontiguous ranges. Set a distinct name and verify both ends of each series. Shorten long titles or expand the anchor.
- Use sparklines only for ordered sequences. Allow a row height of at least 20 points. A highlighted point needs a boolean switch and a separate marker color. Use conditional formatting for magnitude, thresholds or exceptions. Pair color with a number or label, and check whether higher values actually indicate improvement.
- Size each KPI column to the widest formatted value. Start at 22–24 characters for short numbers and 30–36 for large currency figures. Leave more space for bold type, signs, separators and print scaling.

## Verify the opening view and handoff

After all sheet additions or moves, select the dashboard by name. For a short print-ready page, constrain the print area to the occupied rectangle and fit both dimensions. Use width-only scaling on long data sheets. Printing every visible worksheet can still produce additional pages. Preserve access to the supporting data in the working copy.

```text
office set metrics.xlsx /Dashboard --prop printArea=A1:K20 --prop orientation=landscape --prop fitToPage=1x1
office set metrics.xlsx / --prop calc.fullCalcOnLoad=true --prop activeTab=Dashboard
office query metrics.xlsx sheet --json
office get metrics.xlsx / --depth 0 --json
office query metrics.xlsx 'cell:has(formula)' --json
office query metrics.xlsx chart --json
office get metrics.xlsx /Data/cf[1] --json
office get metrics.xlsx /Dashboard/sparkline[1]
office get metrics.xlsx /Dashboard --depth 0 --json
office get metrics.xlsx /Dashboard/C2 --json
office view metrics.xlsx issues
office view metrics.xlsx html --range 'Dashboard!A1:K20'
office validate metrics.xlsx
```

Check the zero-based active tab against sheet order. A missing index can mean the first sheet. Count KPI formulas at their planned addresses. Reconcile each value to the source and inspect `format.cachedValue` and `computedValue`. Reapply stale formulas from upstream to downstream. Check for unexpected zeros, formula errors, placeholders, `###`, overlapping anchors, clipped titles, blank charts and generic series names. If preview output is truncated, request smaller ranges. Recheck after corrections and report anything the available preview cannot establish.
