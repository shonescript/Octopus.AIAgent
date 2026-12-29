# Build and audit Excel workbooks

Use this workflow for trackers, data cleanup, CSV or TSV imports, templates and workbook analysis. Start with the question the workbook should answer. Preserve the user's sheet order, number formats, formulas and visual conventions when editing an existing file. Keep source data separate from derived values.

## A small working example

This example builds an editable sales table from two illustrative inputs. Replace them with the user's records. The total should be 560. The chart source in the later example excludes the total row.

```text
office create sales.xlsx
office batch sales.xlsx --commands '[{"op":"set","path":"/Sheet1/A1","props":{"value":"Month"}},{"op":"set","path":"/Sheet1/B1","props":{"value":"Sales (USD)"}},{"op":"set","path":"/Sheet1/A2","props":{"value":"Jan"}},{"op":"set","path":"/Sheet1/B2","props":{"value":"240"}},{"op":"set","path":"/Sheet1/A3","props":{"value":"Feb"}},{"op":"set","path":"/Sheet1/B3","props":{"value":"320"}}]'
office set sales.xlsx /Sheet1/A4 --prop value=Total --prop font.bold=true
office set sales.xlsx /Sheet1/B4 --prop formula="SUM(B2:B3)" --prop font.bold=true
office set sales.xlsx /Sheet1/A1:B1 --prop fill=1F3864 --prop font.color=FFFFFF --prop font.bold=true
office set sales.xlsx /Sheet1/B2:B4 --prop 'numFmt=#,##0;(#,##0);"-"'
office set sales.xlsx /Sheet1/col[A] --prop width=22
office set sales.xlsx /Sheet1/col[B] --prop width=16
office set sales.xlsx /Sheet1 --prop freeze=A2
office get sales.xlsx /Sheet1/B4 --json
office validate sales.xlsx
```

## Inspect before changing anything

For an existing workbook, start at the outline. Locate headers, unit conventions, date columns, formula bands, named ranges and totals. Use a bounded rectangle for large sheets. Sparse text output identifies cells by address and omits blanks. Keep those addresses when reconstructing rows. A missing cell and a numeric zero can have different meanings.

```text
office view sales.xlsx outline
office view sales.xlsx text --range 'Sheet1!A1:B4'
office view sales.xlsx annotated --start 1 --end 4 --cols A,B
office view sales.xlsx stats
office get sales.xlsx /Sheet1/A1:B4 --depth 1 --json
office query sales.xlsx 'cell:has(formula)' --json
office query sales.xlsx merge
office help xlsx set cell
office help xlsx add chart
```

Use `get` for a known element and `query` to discover repeated elements. Quote paths containing spaces. Use the returned one-based indices in paths such as `/Sheet1/chart[1]`. Insertion `--index` is zero-based. Re-query after moving or deleting elements because subsequent indices can change. For sheets use `move` to reorder. Check dependent names, validations, charts and formulas before a rename, removal or row shift.

## Import, compute and format

For a delimited file already in the workspace, create a fresh destination sheet and check its first and last records. For example, given a comma-separated `sample.csv` with Month and Sales columns, run these calls.

```text
office add sales.xlsx / --type sheet --prop name=Import
office import sales.xlsx /Import --file sample.csv --header
office view sales.xlsx text --range 'Import!A1:B4'
office set sales.xlsx /Import/col[A] --prop width=22
office set sales.xlsx /Import/col[B] --prop width=16
office set sales.xlsx /Import --prop orientation=landscape --prop fitToPage=1x0
```

- For tab-separated input use `--format tsv`. Regional exports may need a custom `--delimiter` and distinct `--decimal` mark. Use `--start-cell B2` to reserve space. Check quoted fields, embedded newlines, leading zeros, dates, negative signs and decimal separators. Reconcile record counts and control totals to the source. Keep identifiers and years as strings.
- `--header` adds filtering and freezing. Assign widths explicitly. Start near 22 characters for labels, 15 for numbers and 12 for dates. Use a consistent font. Wrap long notes with `wrapText=true` and adjust row height. Use `font.color` for text and `fill` for the background, with six hexadecimal digits.
- Write formulas without a leading equals sign. Use dollar signs to anchor copied inputs and a plain exclamation mark for sheet references. Guard division and state how unavailable values should display. Store editable assumptions in clearly labeled cells. Apply number formats to the actual cells, including `0.0%` for percentage fractions.
- Group related updates in small batches. Use `path` for a set and `parent` plus `type` for an addition. Read each result, including any unsupported properties. A failed default batch rolls back its changes. Correct the failing operation before retrying.

## Add controls and charts

Validate user-entered fields. A short fixed list can live in the rule. For changing lists, define a workbook name referring to an absolute range on a lookup sheet, then use that name in the rule. Use sparing conditional formatting to draw attention to exceptions.

```text
office set sales.xlsx /Sheet1/C1 --prop value=Reviewed --prop font.bold=true
office set sales.xlsx /Sheet1/col[C] --prop width=14
office add sales.xlsx /Sheet1 --type validation --prop sqref=C2:C3 --prop type=list --prop formula1=Yes,No --prop showError=true --prop error="Choose Yes or No"
office get sales.xlsx /Sheet1/validation[1]
office add sales.xlsx /Sheet1 --type chart --prop chartType=column --prop title="Monthly sales" --prop dataRange=Sheet1!A1:B3 --prop anchor=E2:P19
office get sales.xlsx /Sheet1/chart[1] --depth 1
```

A chart's rectangular `dataRange` needs a header row, category column and at least one value column. Alternatively supply `series1.name`, `series1.values` and `series1.categories` for each series with matching lengths. Use a line for time trends, columns for comparisons, scatter for paired numeric observations. Give titles and axis labels room. Inspect axes by role, for example `/Sheet1/chart[1]/axis[@role=value]`. For grouped summaries inspect the pivot table and slicer schemas. For repeated ordered trends consider inline sparklines.

## Verify the workbook

```text
office view sales.xlsx issues
office query sales.xlsx 'cell:contains("#REF!")'
office query sales.xlsx 'cell:contains("{{")'
office view sales.xlsx html --range 'Sheet1!A1:P19'
office validate sales.xlsx
```

Inspect each populated sheet for stale placeholders, empty chart anchors, clipped labels, `###` overflow and consistent units. Use landscape `fitToPage=1x1` for short summaries and `1x0` for tall tables. Look for division, value, name, unavailable-data and reference errors. Check formula ranges against the first and last source rows. Independently recompute sample totals and ratios. In `get --json` compare `format.formula`, `cachedValue`, `computedValue` and `evaluated`. After changing inputs, reapply dependent formulas in calculation order if the cache is stale. Recheck the affected outputs and validate again. Disclose any unverified formula or layout instead of assuming validation proves arithmetic or final print fidelity.
