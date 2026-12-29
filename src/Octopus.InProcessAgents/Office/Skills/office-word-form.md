# Design and fill structured Word forms

Identify who supplies each value and who consumes it. A person completing an intake form needs editable fields. A mail-merge process needs named fields connected to its input columns. A recipient of a completed letter needs actual text. Keep these three cases separate, even if they share a document.

For a new form, map every label to its field type, machine key, choices, default value, owner and lock state. Collect only information the task requires. Use an unused workspace filename. This example starts a fillable booking form with one editable text control and one legacy checkbox. Continue adding sections before enabling protection.

```text
office create booking.docx
office add booking.docx /body --type paragraph --prop style=Heading1 --prop text="Workshop booking" --prop size=20pt --prop bold=true --prop spaceAfter=12pt
office add booking.docx /body --type paragraph --prop text="Participant name" --prop size=11pt --prop bold=true --prop spaceAfter=4pt
office add booking.docx /body --type sdt --prop type=text --prop alias="Participant name" --prop tag=participant_name --prop lock=sdtLocked
office add booking.docx /body --type paragraph --prop text="Request a printed program" --prop size=11pt --prop bold=true
office add booking.docx /body --type formfield --prop type=checkbox --prop name=print_program --prop checked=false
office view booking.docx forms
office validate booking.docx
```

## Inspect before filling

For an existing form, start with these reads. Record the protection mode and enforcement, the controls in `data.fields` from the forms view and the separate inventory of complex fields. For queries inspect each `format` object in `data.results`. Use exact returned paths. A control may belong to a paragraph or table cell.

```text
office get booking.docx / --depth 0 --json
office view booking.docx forms --json
office query booking.docx sdt --json
office query booking.docx formfield --json
office query booking.docx field --json
office help docx sdt
office help docx formfield
```

Fill only indicated editable controls with supplied values. Never infer consent, attestations or signatures. Preserve the other party's entries. For legacy fields use the stable name, such as `/formfield[print_program]`. For content controls use a stable `@sdtId` if returned. Confirm the alias and tag immediately before changing a positional path. For an inline control inserted by text, verify a unique anchor including punctuation and query the paragraph again after insertion.

## Choose controls and organize the layout

- Use an SDT (structured document tag) with `type=text` for a short answer, `richtext` for a narrative, `date` for a calendar value and `picture` for an image slot. Give every SDT a visible `alias` and a distinct, durable `tag` for data processing. Preserve existing keys when revising a form.
- Use `dropdown` when entries must come from the list and `combobox` when custom input is allowed. Supply comma-separated `items`. The element schema also explains how to pair a display label with a stored code. Setting items replaces the choices, so check whether an earlier selection still belongs.
- Use a real checkbox. A legacy `formfield` works well for older templates. Keep its unique name at most 20 characters. A checkbox SDT supports `checked` plus the usual alias, tag and lock. Use the control family the target workflow expects.
- Set dates with an explicit display format. For supplied date values, verify `date.fullDate`, locale, visible value and calendar. A format alone leaves the answer unset.
- Place labels close to their controls. Use 14 pt bold section headings, 11–12 pt labels and succinct instructions. Prefer 12 pt or larger for accessibility. Provide a separate line for a signature control. Choose appropriate fonts for all languages. Leave out decorative underscore lines and fake checkboxes.

```text
office add booking.docx /body --type paragraph --prop text="Workshop track" --prop bold=true --prop spaceBefore=12pt --prop spaceAfter=4pt
office add booking.docx /body --type sdt --prop type=dropdown --prop alias="Workshop track" --prop tag=track --prop items="Design,Engineering,Research" --prop lock=sdtLocked
office add booking.docx /body --type paragraph --prop text="Preferred date" --prop bold=true --prop spaceAfter=4pt
office add booking.docx /body --type sdt --prop type=date --prop alias="Preferred date" --prop tag=preferred_date --prop format=yyyy-MM-dd --prop lock=sdtLocked
office add booking.docx /body --type paragraph --prop text="Request a reminder" --prop bold=true
office add booking.docx /body --type sdt --prop type=checkbox --prop checked=false --prop alias="Request a reminder" --prop tag=reminder
office get booking.docx '/body/sdt[2]' --json
office view booking.docx forms
```

Order sections by identity, choices, dates, conditional follow-up and confirmation. Place an “If yes, explain” rich-text control directly below its trigger. For repeated fields, use small atomic batches with distinct tags. Re-read each group to catch ignored properties or duplicate keys. Reuse supplied controls for complex custom layouts.

## Apply protection last

Finish static clauses, headers, instructions and labels first. Use `sdtLocked` to prevent deletion while keeping the answer editable, `contentLocked` for read-only contents and `sdtContentLocked` to prevent both operations. For a form with fixed wording, enable forms protection after the structure is complete. Check the permitted controls again. These editing restrictions do not authenticate the person filling a role.

```text
office set booking.docx / --prop protection=forms
office get booking.docx / --depth 0
office query booking.docx editable
office view booking.docx forms
office view booking.docx text
office validate booking.docx
```

For a completed booking, fill only supplied answers. The following example assumes the participant explicitly requested a printed program. Skip these changes for a blank template.

```text
office set booking.docx '/body/sdt[1]' --prop text="Alex Chen"
office set booking.docx '/formfield[print_program]' --prop checked=true
office view booking.docx forms --json
office validate booking.docx
```

## Build a mail-merge template

Use the data source's exact column names. Insert real MERGEFIELD objects into a paragraph with the surrounding text. Use `instruction` for a numeric or date picture when required, then check the saved instruction. This workflow produces a reusable template. The separate `office merge` command substitutes literal double-brace keys from JSON into another document and does not evaluate Word mail-merge fields.

```text
office create invitation.docx
office add invitation.docx /body --type paragraph --prop text="Dear "
office add invitation.docx '/body/p[1]' --type field --prop fieldType=mergefield --prop name=ParticipantName
office add invitation.docx '/body/p[1]' --type run --prop text=","
office query invitation.docx 'field[fieldType=mergefield]' --json
office validate invitation.docx
```

Before handoff, reconcile the field map with the saved controls and merge fields. Confirm names, options, unselected defaults, locks, date formats, labels and expected protection enforcement. Check for stray dummy data or internal instructions. Inspect schema errors and warnings. Form labels often trigger prose indentation warnings, so prioritize actual field behavior. Distinguish structural checks from any interaction in the recipient's viewer that remains untested.
