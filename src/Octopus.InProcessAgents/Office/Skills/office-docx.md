# Write and revise Word documents

Start with the purpose and audience. A decision memo should lead with the decision, a letter with its request, a report with its findings. Preserve a supplied template's paragraph styles, margins, language, numbering and review history. For an existing document skip creation and inspect its structure first. The examples build a new review in the workspace.

```text
office create readiness.docx
office add readiness.docx /body --type paragraph --prop text="Launch readiness" --prop style=Title --prop size=26pt --prop spaceAfter=12pt
office add readiness.docx /body --type paragraph --prop text="Recommendation" --prop style=Heading1 --prop size=18pt --prop bold=true
office add readiness.docx /body --type paragraph --prop text="Schedule the pilot after the support team reviews the checklist." --prop style=Normal --prop size=11pt --prop lineSpacing=1.15x --prop spaceAfter=8pt
office add readiness.docx / --type footer --prop type=default --prop align=center --prop text="Page " --prop field=page
office view readiness.docx outline
office validate readiness.docx
```

## Inspect the source

Use `outline` and `stats` to find sections, heading levels, tables and styles. Read sample paragraphs in `annotated` mode. Check the root for protection and page setup. Check the embedded element help whenever a property, parent or unit is uncertain. A successful add may still carry unsupported-property warnings.

```text
office view readiness.docx stats
office view readiness.docx annotated --start 1 --end 3
office get readiness.docx / --depth 0
office get readiness.docx '/styles/Heading1'
office query readiness.docx 'paragraph[style=Heading1]' --json
office help docx set paragraph
```

Copy the returned stable `@paraId` when available. Positional paths start at 1 and count elements of that type. Re-query after insertion, deletion or a section break. Use `--before` or `--after` with a known anchor, or a zero-based `--index`. Each insertion at the same index pushes earlier inserts down.

## Shape the page

Use real Title, Heading1 and Heading2 styles so the outline works. For a new business report, aim for 18–20 pt bold first-level headings, 14 pt bold second-level headings and 12 pt bold third-level headings. Set body paragraphs explicitly to Normal, with one readable font at 11–12 pt and 1.15–1.5 line spacing. Use one accent color and choose fonts that contain the document's scripts.

Use paragraph spacing and indents, including `spaceBefore=12pt` and `spaceAfter=6pt`. Start a chapter with `pageBreakBefore=true` on the heading. A second break at that boundary may create an empty page. Use `listStyle=bullet` on paragraphs for short lists. For nested numbering, inspect `/numbering` and use the actual definition IDs with `numId` and `ilvl`. A tab leader needs both a tab stop and a tab character.

```text
office add readiness.docx /body --type paragraph --prop text="Open items" --prop style=Heading1 --prop spaceBefore=12pt
office add readiness.docx /body --type paragraph --prop text="Confirm support coverage." --prop style=Normal --prop listStyle=bullet
office add readiness.docx /body --type paragraph --prop text="Owners" --prop style=Heading1 --prop spaceBefore=12pt
office add readiness.docx /body --type table --prop rows=2 --prop cols=2 --prop width=100%
office set readiness.docx '/body/tbl[1]/tr[1]' --prop header=true --prop c1=Task --prop c2=Owner
office set readiness.docx '/body/tbl[1]/tr[2]' --prop c1="Review checklist" --prop c2=Support
office set readiness.docx '/body/tbl[1]/tr[1]/tc[1]/p[1]/r[1]' --prop bold=true
office set readiness.docx '/body/tbl[1]/tr[1]/tc[2]/p[1]/r[1]' --prop bold=true
office get readiness.docx '/body/tbl[1]' --depth 3
```

Fill cells before formatting the runs. Use cell properties for fill and borders, paragraph alignment for numeric columns, run formatting for emphasis. In a paragraph's `text` value, `\n` starts another paragraph, `\v` adds a soft break and `\t` inserts a tab. A row shorthand such as `c1` uses newlines for breaks within the cell. Add distinct child paragraphs for multiple bullets. In batch JSON use real JSON escapes, including `\u000b` for a soft break.

Use a local picture with descriptive `alt` text or a native editable chart for data. Size it to the available width. Check captions against the source figures. Inspect actual heading sources before inserting a live table of contents in a longer report with three or more headings. Custom heading styles need an outline level. Insert the contents at a deliberate position after the cover.

## Edit without losing surrounding content

Use runs for character formatting and paragraphs for block layout. Replacing an entire paragraph can discard mixed formatting, bookmarks or fields. Narrow the search and verify the match count. For review work, keep a revision author consistent with the requested identity. Preserve existing comments and tracked changes unless explicitly asked to resolve, accept or reject them.

```text
office query readiness.docx paragraph --find pilot
office set readiness.docx '/body/p[3]' --find pilot --prop bold=true
office add readiness.docx '/body/p[3]' --type comment --prop author=Reviewer --prop text="Confirm the pilot window."
office query readiness.docx comment
office add readiness.docx /body --type toc --prop levels=1-3 --prop title=Contents --prop hyperlinks=true --index 1
office set readiness.docx /settings --prop updateFields=true
office get readiness.docx '/footer[1]' --depth 3
```

For tracked replacements use `revision.author` with find and replace. Inspect changes with `query` selectors `ins` and `del`. Resolve individual comments with `done=true` after checking their paths. Prefer typed properties, then documented dotted properties such as `pbdr.bottom`. If a raw edit is unavoidable, preserve run formatting, element order, whitespace and paired markers. Validate the result immediately.

## Check the saved file

```text
office view readiness.docx outline
office view readiness.docx text --max-lines 200
office query readiness.docx 'image:no-alt'
office view readiness.docx issues --limit 30
office view readiness.docx html --page 1 --out readiness-page.html
office validate readiness.docx
```

Check for skipped heading levels, missing content, template instructions, accidental escape sequences, overflow and blank pages. Review each relevant section. Treat indentation warnings in centered headings or block-style letters in context. Inspect the PAGE field chain in the footer and the TOC field structure. Page numbers can remain stale until a compatible viewer updates them. Report any unverified pagination or layout. After a repair, recheck the affected elements, the outline and validation.
