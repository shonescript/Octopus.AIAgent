# Inspect, change and verify Office documents

Choose the smallest operation that answers the request. For extraction, inspect the file without changing it. For a correction, locate the affected element and change just its property. For a new deliverable, plan the structure and reuse the supplied template, terminology and units. Use the format-specific guidance for substantial Word, Excel or PowerPoint work.

The following example records two columns in a new workbook, reads the affected cells and checks the package. Send one line at a time. Substitute the intended workspace file and data throughout.

```text
office create checks.xlsx
office batch checks.xlsx --commands '[{"op":"set","path":"/Sheet1/A1","props":{"value":"Check","bold":"true"}},{"op":"set","path":"/Sheet1/B1","props":{"value":"Result","bold":"true"}}]'
office set checks.xlsx /Sheet1/A2 --prop value="Input verified"
office set checks.xlsx /Sheet1/B2 --prop value=Yes
office view checks.xlsx text --range "Sheet1!A1:B2"
office validate checks.xlsx
```

## Discover the available operations

Start with `office help` for supported commands, then narrow by format, verb and element. Check the allowed parent, properties, units, aliases and readback before a new kind of edit. A value exposed by `get` may be computed or read-only. The element schema can describe features beyond the hosted command set. Follow the tool's available commands and check the actual result.

```text
office help
office help xlsx
office help xlsx set cell
office help docx add paragraph --json
office help pptx shape
office help batch
```

Choose a new name for new output. Use existing workspace directories for documents, source images, CSV files and JSON input. Quote paths with spaces. A document path selects the package on disk, while `/Sheet1/B2` or `/body/p[2]` selects content inside it. Each successful write takes effect immediately. Inspect warnings before continuing. If a call reports failure or truncation, check the current file state before repeating a mutation.

## Read broadly, then narrow the scope

- Use `outline` for structure, `stats` for counts, `annotated` for formatting and `text` for wording. On large files, request specific lines, rows or slides. In Excel, a rectangular range includes the sheet name.
- Use `get` for one node. Depth zero suppresses children. Use `query` for a collection. Look for `data.matches` and `data.results` in JSON. Each result can include `path`, `type`, `text`, `format` and `children`.
- Inspect a query before acting on its results. Selectors can test attributes, text, relationships and position. Use `--find` to narrow matches by text. Word and PowerPoint also offer compact summaries with extra fields in text output.
- Copy stable IDs from results when available. A paragraph path such as `/body/p[@paraId=1A2B3C4D]` survives insertions better than a numeric index. Re-read positional paths after changing structure.

```text
office view checks.xlsx outline
office view checks.xlsx stats
office get checks.xlsx /Sheet1/B2 --json
office query checks.xlsx cell --find verified --json
office view checks.xlsx annotated --start 1 --end 2
```

## Edit at the right level

Prefer editable document objects. Use `add` with a parent and `--type` for new elements, `set` with a precise target for corrections. Pass each attribute as `--prop key=value`. Quote whole values containing spaces, use explicit size units and choose colors such as `1F4E79` consistently. For a targeted replacement, verify the number of matches. A successful command can match zero occurrences.

```text
office create brief.docx
office add brief.docx /body --type paragraph --prop style=Heading1 --prop text="Review notes"
office add brief.docx /body --type paragraph --prop style=Normal --prop text="Review the draft."
office query brief.docx paragraph --find draft
office set brief.docx '/body/p[2]' --find draft --replace proposal
office get brief.docx '/body/p[2]' --depth 1
office validate brief.docx
```

Element positions in brackets start at 1. By default new elements append. Choose one placement option from `--before`, `--after` and `--index`. Insertion indices generally start at 0, with Excel row and column additions using sheet coordinates starting at 1. Use `--from` to clone an existing element within the same file. Use `move` or `swap` to reorder. Confirm dependencies and targets before `remove`. Delete positional siblings from the end to avoid shifting earlier indices.

```text
office create review.pptx
office add review.pptx / --type slide --prop title="Project review"
office get review.pptx '/slide[1]' --depth 1
office add review.pptx / --from '/slide[1]'
office set review.pptx '/slide[2]/shape[1]' --prop text="Next steps"
office view review.pptx text
office validate review.pptx
```

## Repeated work and handoff

Use `batch` for related operations on one file. Supply either an inline JSON array with `--commands` or an existing JSON file with `--input`. Use `op`, `parent` and `type` for additions, `path` for changes and string-valued `props` for properties. A failed item rolls back the batch by default. `--stop-on-error` limits further attempts. `--best-effort` allows partial writes, so reserve it for tasks that permit partial results. Check each output for ignored properties.

Use `import` for tabular CSV or TSV input and `merge` for simple named text substitutions into a separate file of the same type. Check unresolved keys. A `dump` describes replayable operations and can omit unsupported elements. Retain the original document. For an unsupported detail, inspect the relevant part with `raw` and consult format help. Use `raw-set` only for a precisely identified change, then validate immediately.

```text
office view brief.docx issues --limit 20
office view brief.docx html --out brief-preview.html
office view review.pptx svg --page 1 --out review-slide.svg
office dump checks.xlsx --out checks-replay.json
```

Inspect the changed text, formulas, object counts and layout against the request. Validation checks XML structure. It cannot verify factual accuracy, formula results, pagination or visual fit. Use inline HTML or slide SVG to inspect specific regions. Report which files were produced, any unresolved placeholders and any layout or recalculation checks still pending.
