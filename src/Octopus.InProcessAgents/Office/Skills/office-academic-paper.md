# Prepare a scholarly manuscript in Word

Read the venue instructions and supplied template first. Record the citation system, heading levels, page size, margins, column count, figure rules, word limits and anonymization requirements. Keep a map of claims to sources and identifiers. Use only supplied or verified evidence. Flag missing data, citations or permissions without inventing findings, affiliations, quotations, page numbers or identifiers.

The examples build a short mathematical note in a new workspace file. Treat the content as an illustration. For an existing paper, begin with its outline, annotated text and section inventory. Consult the embedded element help before adding unfamiliar properties.

```text
office create entropy.docx
office add entropy.docx /body --type paragraph --prop style=Title --prop text="Entropy of a Fair Coin" --prop align=center --prop bold=true --prop size=20pt
office add entropy.docx /body --type paragraph --prop text="Abstract" --prop align=center --prop bold=true --prop size=12pt
office add entropy.docx /body --type paragraph --prop style=Normal --prop text="This note evaluates the entropy of two equally probable outcomes." --prop size=12pt --prop lineSpacing=2x
office add entropy.docx /body --type paragraph --prop text="Keywords: entropy, probability" --prop italic=true
office add entropy.docx /body --type paragraph --prop style=Heading1 --prop text="Derivation" --prop align=center --prop bold=true
office add entropy.docx /body --type paragraph --prop style=Normal --prop text="For a fair coin, the entropy in bits follows from Shannon (1948)." --prop firstLineIndent=720 --prop lineSpacing=2x
office add entropy.docx /body --type equation --prop mode=display --prop formula='H = -2 \times \frac{1}{2} \log_2 \frac{1}{2} = 1'
office validate entropy.docx
```

## Establish the style before drafting

Use the requested format consistently. Absent a template, start with one readable serif font at 11–12 pt and 1 inch margins. One inch is 1,440 twips. Keep true heading levels. Avoid skipping from Heading1 to Heading3. Where applicable, include a title, authors with affiliation markers, affiliations, target venue and date. Follow blind-review instructions before adding any identifiers, including metadata. Place a single block-style abstract without a first-line indent, followed by keywords. Adapt introduction, methods, results, discussion and conclusions to the discipline. A thesis may also need a live table of contents.

- **APA 7.** Double-space the body and references. Use a half-inch first-line indent for body text, centered bold unnumbered level-one headings and flush-left bold level-two headings. Cite by author and year, including a locator for a direct quotation. Sort References by first author. Use sentence case for article titles and italics for journal and volume.
- **Chicago.** Identify Notes and Bibliography or Author-Date. For the former, use real footnotes or endnotes, full first citations and abbreviated repeats. Order the Bibliography by surname. For Author-Date use parenthetical surname and year without an intervening comma.
- **IEEE.** Number citations by first use and reuse each number. Match bracketed references in this order. Use Roman numerals with uppercase section headings and lettered subsections where specified. Follow the venue's two-column template and its smaller type size. Check Roman table numbers and Arabic figures separately.
- **MLA 9.** Use surname and page in parentheses, double spacing and an alphabetized Works Cited section. Include applicable container, edition and publication details.

## Equations, captions and references

Keep equations editable. Add display math under `/body` and inline math to an existing paragraph, including a paragraph within a table cell. Use simple delimiters with nested scripts. For numbered equations on one line, set center and right tab stops at half and all of the usable column width. Insert a tab, inline equation, second tab and parenthesized sequence field. Compute positions from page width minus margins and column gutters. Inspect the math object and confirm fractions and exponents survived conversion.

Use separate SEQ counters for figures and tables. In a common engineering layout, place figure captions below and table captions above. Follow style-specific exceptions such as APA figure numbers and titles above the image. Provide concise alt text and acknowledge adapted material. Bookmark the actual caption for dynamic page references.

```text
office add entropy.docx /styles --type style --prop id=Caption --prop type=paragraph --prop size=10pt --prop italic=true
office add entropy.docx /body --type paragraph --prop text="Table " --prop style=Caption
office add entropy.docx '/body/p[last()]' --type field --prop fieldType=seq --prop identifier=Table
office add entropy.docx '/body/p[last()]' --type run --prop text=". Outcome probabilities"
office add entropy.docx '/body/p[last()]' --type bookmark --prop name=outcomes
office add entropy.docx /body --type table --prop rows=3 --prop cols=2 --prop width=100%
office set entropy.docx '/body/tbl[1]/tr[1]' --prop header=true --prop c1=Outcome --prop c2=Probability
office set entropy.docx '/body/tbl[1]/tr[2]' --prop c1=Heads --prop c2=0.5
office set entropy.docx '/body/tbl[1]/tr[3]' --prop c1=Tails --prop c2=0.5
office add entropy.docx /body --type paragraph --prop text="The outcomes are listed on page "
office add entropy.docx '/body/p[last()]' --type field --prop fieldType=pageref --prop name=outcomes
office add entropy.docx '/body/p[last()]' --type run --prop text="."
office set entropy.docx / --prop recalcFields=seq
```

For two columns, insert a `section` with `type=continuous` after the full-width abstract. Inspect `query` results for `section` and set `columns=2` and `columnSpace` on the new section. Recheck paragraph paths because the break inserts a paragraph. To restore full width later, add a second continuous break and set the new section to one column. Check each section individually.

Use one paragraph per bibliography entry. For a half-inch hanging indent, combine `indent=720` and `hangingIndent=720`. Set italics on the exact run or text span. Anchor notes to the relevant paragraph and verify them with a footnote or endnote query.

```text
office add entropy.docx /body --type paragraph --prop style=Heading1 --prop text=References --prop align=center --prop bold=true
office add entropy.docx /body --type paragraph --prop style=Normal --prop text="Shannon, C. E. (1948). A mathematical theory of communication. Bell System Technical Journal, 27(3), 379–423." --prop indent=720 --prop hangingIndent=720 --prop lineSpacing=2x
office set entropy.docx '/body/p[last()]' --find "Bell System Technical Journal, 27" --prop italic=true
office add entropy.docx / --type footer --prop type=default --prop field=page --prop align=center
office set entropy.docx /settings --prop updateFields=true
office query entropy.docx field --json
office view entropy.docx outline
office view entropy.docx text
office view entropy.docx issues
office view entropy.docx html --out entropy-preview.html
office validate entropy.docx
```

## Before submission

Reconcile each body citation against an entry, check repeat markers, ordering and any uncited entries. Verify all callouts resolve to captions, bookmarks and notes. Recalculate sequences after reordering and confirm distinct ascending values within each series. Check the abstract appears once, heading hierarchy, math layout, column transitions, figure placement, reference indentation and stray draft text. Fix and repeat the relevant checks. PAGE, PAGEREF and contents page numbers need a compatible viewer to paginate and refresh. Report any remaining layout, field or source checks explicitly.
