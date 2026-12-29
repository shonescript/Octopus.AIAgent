# Create, inspect and revise PowerPoint slides

Start by identifying the audience, the decision or lesson, the source material and the presentation time. Write the titles in order. They should tell the story on their own. Give each slide one main idea and a visual that explains it. Put supporting detail and a speaking cue in notes. For an existing deck, inspect its masters, dimensions, language and recurring layouts before changing anything. Preserve brand conventions and untouched slides.

## A first editable slide

This example creates a short process diagram from two named shapes. Choose a new workspace filename. Use one command per call and check each result before referring to the new object.

```text
office create handoff.pptx
office add handoff.pptx / --type slide --prop layout=blank --prop background=F5F8FC
office add handoff.pptx /slide[1] --type shape --prop name=Heading --prop text="How a change reaches review" --prop x=1.5cm --prop y=1.5cm --prop width=30cm --prop height=3cm --prop font=Calibri --prop size=40 --prop bold=true --prop color=163553 --prop fill=none
office add handoff.pptx /slide[1] --type shape --prop name=Draft --prop preset=roundRect --prop text="Draft the change" --prop x=2cm --prop y=7cm --prop width=12cm --prop height=4cm --prop fill=163553 --prop color=FFFFFF --prop font=Calibri --prop size=22 --prop align=center --prop valign=middle
office add handoff.pptx /slide[1] --type shape --prop name=Review --prop preset=roundRect --prop text="Request review" --prop x=19cm --prop y=7cm --prop width=12cm --prop height=4cm --prop fill=095750 --prop color=FFFFFF --prop font=Calibri --prop size=22 --prop align=center --prop valign=middle
office add handoff.pptx /slide[1] --type connector --prop from=/slide[1]/shape[2] --prop to=/slide[1]/shape[3] --prop shape=straight --prop color=163553 --prop tailEnd=triangle
office add handoff.pptx /slide[1] --type notes --prop text="Walk through a small change. Show where the reviewer sees the evidence."
office get handoff.pptx /slide[1] --depth 1
office validate handoff.pptx
```

## Find the right target

Start with the outline and counts. Use annotated or text views for a narrow range, then inspect a specific slide or query a repeated element. A blank layout with a drawn title can appear untitled in the outline. Use a title placeholder when navigation and accessibility require it.

```text
office view handoff.pptx outline
office view handoff.pptx stats
office view handoff.pptx annotated --start 1 --end 1
office query handoff.pptx shape --find review --json
office query handoff.pptx '*' --compact --fields x,y,width,height
office get handoff.pptx /slide[1]/shape[@name=Heading] --depth 2 --json
office help pptx shape
office help pptx add connector
```

Structured reads put nodes under `data.results`. Inspect the returned path, children and format. Paths count from 1. An insertion position supplied via `--index` counts from 0. Re-read after inserting, removing, moving or changing stacking order. Use descriptive, unique names for shapes and keep connector endpoints attached to the intended frames. Give directed flows a visible arrowhead and label both branches of a decision.

## Edit at the smallest useful level

Modify text or formatting on the chosen shape, paragraph or run. A whole-shape text replacement can discard mixed formatting. A paragraph break in a text property is `\n`. Use small batches for coordinated edits. The default batch rolls back on failure. Check warnings for unsupported properties even on a successful call.

```text
office set handoff.pptx /slide[1]/shape[@name=Heading] --prop text="From draft to review"
office batch handoff.pptx --commands '[{"op":"set","path":"/slide[1]/shape[@name=Draft]","props":{"text":"Prepare the change"}},{"op":"set","path":"/slide[1]/shape[@name=Review]","props":{"text":"Choose a reviewer"}}]'
office get handoff.pptx /slide[1]/shape[@name=Review] --depth 2
office query handoff.pptx comment --json
```

Copy an existing slide in the same presentation to reuse its composition. Review copied notes, comments, links and animations. When adapting a template, keep placeholders and string lengths compatible with the original. Use short batches of explicit operations for repeated edits. For tables, populate row text before applying final table typography. Check header formatting at the table level. Use the relevant element help before choosing unfamiliar properties.

```text
office add handoff.pptx / --from /slide[1]
office get handoff.pptx /slide[2] --depth 1
office set handoff.pptx /slide[2]/shape[@name=Heading] --prop text="How reviewers respond"
office set handoff.pptx /slide[2]/shape[@name=Draft] --prop text="Check the evidence"
office set handoff.pptx /slide[2]/shape[@name=Review] --prop text="Give feedback"
office set handoff.pptx /slide[2] --prop notes="Explain which evidence matters and how to leave actionable feedback."
office help pptx table
office help pptx chart
```

## Design each frame

- For a 33.87 × 19.05 cm widescreen canvas, leave at least 1.27 cm around the edges, 0.76 cm between blocks and about 20% open space. Compute a column width as `(canvas width − 2 × margin − (count − 1) × gap) / count`. Add backgrounds first and text last.
- Mark a cover with the title, subject, presenter or client, and date when known. Use one consistent visual motif. Alternate diagrams, comparisons, evidence, image spreads and concise closing actions. Avoid filler statistics, decorative rules under titles, arbitrary accent stripes and emoji icons.
- Choose at most two typefaces with the required glyphs. Use 36–44 pt bold titles, 20–24 pt subtitles and 18–22 pt body copy. Aim for a title twice the body size. Reserve 10–12 pt for captions and axes. Allow at least 0.05 cm of box height per point per line, plus padding. Left-align paragraphs. Enlarge the box or simplify the slide when text wraps awkwardly.
- Use one dominant color, a supporting tone and an accent. Put near-white text and clearly visible chart marks on dark fills. Preserve image proportions. Fit screenshots and logos in full, crop photos only where safe, add descriptive alt text and separate text from busy imagery with a backing shape.
- Compare categories with bars or columns, trends with lines, relationships with scatter plots and two to five shares with a pie or doughnut. A single KPI can use a 60–72 pt number with a short unit label. Split dense charts or use a table. Keep visuals editable. Use a brief entrance only when it helps comprehension. Every static frame must make sense.

## Review every slide

```text
office validate handoff.pptx
office view handoff.pptx issues
office view handoff.pptx text
office query handoff.pptx 'picture:no-alt'
office view handoff.pptx html --page 1
office view handoff.pptx svg --page 1 --out handoff-slide-1.svg
```

Compare slide order, claims, units, notes and captions against the brief. Remove leftover template text. Check page bounds, clipping, uneven spacing, overlap, tiny labels, source lines and contrast. Repeat the preview for each page and recheck after fixes. Use a fresh output filename for each export. HTML and SVG can miss font substitutions, chart colors, gradients and runtime interactions. Report viewer-dependent details as unverified until reviewed in the target presentation viewer. If repeated fixes fail, identify the slide and remaining issue.
