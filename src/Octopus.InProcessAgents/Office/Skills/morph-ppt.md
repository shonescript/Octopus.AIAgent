# Choreograph PowerPoint Morph transitions

Use Morph when a shared object changes across adjacent slides and the movement explains a relationship. For a single reveal, use a short entrance on one slide. A Morph transition belongs to the **destination** slide. The presentation viewer interpolates matching objects. The saved document contains the two end states.

## Plan the story and object pairs first

Summarize the audience, purpose, conclusion and evidence. Mark inferred details and respect the requested duration. A short demonstration often needs 3–5 frames, a talk 5–8 and a deeper review 10–15. Write titles in order. A sales sequence might move from problem to solution to proof to action. A review might lead with an insight, unpack evidence and end with a decision. A lesson can start with an example and end with a worked exercise.

For each frame, list its objective, exact content, evidence, layout, reading order, speaker cue and connection to the next frame. Then design a table for each adjacent pair. Record start and end bounds, rotation, fill, what persists, what enters and what exits. Give each object one unique, stable name per slide. Plan exits before copying any slide.

| Name family | Purpose | Lifetime |
|---|---|---|
| `!!scene-` | Repeated visual structure such as a grid or a boundary | Persists across the sequence |
| `!!actor-` | A moving element that carries meaning | Same name until its scheduled exit |
| `#s1-`, `#s2-` | Words or captions for one frame | Fresh name on each slide |

A pair must have exactly matching names including case and punctuation. The two exclamation marks force a match. Assign the full name when creating a persistent object. Applying Morph can add this prefix to other names on both slides. A caption may then read back as `!!#s1-caption`. Compare stored names, and use the actual paths returned by the tool. Never reuse one name for two elements on a slide.

## Build a two-frame sequence

The example changes an unordered set of three steps into a left-to-right process. The headings explain the meaning even in a static view. Use a new workspace file. Read the first frame and the cloned slide before using positional indices.

```text
office create sequence.pptx
office add sequence.pptx / --type slide --prop layout=blank --prop background=0C1B33
office add sequence.pptx /slide[1] --type shape --prop name=!!actor-observe --prop preset=roundRect --prop text=Observe --prop x=22cm --prop y=4cm --prop width=9cm --prop height=3cm --prop font=Calibri --prop size=24 --prop align=center --prop valign=middle --prop fill=D9EEFA --prop color=123047
office add sequence.pptx /slide[1] --type shape --prop name=!!actor-test --prop preset=roundRect --prop text=Test --prop x=2cm --prop y=9cm --prop width=9cm --prop height=3cm --prop font=Calibri --prop size=24 --prop align=center --prop valign=middle --prop fill=C4EBE2 --prop color=123047
office add sequence.pptx /slide[1] --type shape --prop name=!!actor-decide --prop preset=roundRect --prop text=Decide --prop x=12cm --prop y=14cm --prop width=9cm --prop height=3cm --prop font=Calibri --prop size=24 --prop align=center --prop valign=middle --prop fill=FBE2AA --prop color=123047
office add sequence.pptx /slide[1] --type shape --prop name=!!actor-title --prop text="Three steps in an experiment" --prop x=1.5cm --prop y=1.3cm --prop width=30cm --prop height=2.5cm --prop font=Calibri --prop size=40 --prop bold=true --prop fill=none --prop color=FFFFFF
office get sequence.pptx /slide[1] --depth 1
office add sequence.pptx / --from /slide[1]
office set sequence.pptx /slide[2] --prop transition=morph
office get sequence.pptx /slide[2] --depth 1
office batch sequence.pptx --commands '[{"op":"set","path":"/slide[2]/shape[1]","props":{"x":"1.5cm","y":"8cm"}},{"op":"set","path":"/slide[2]/shape[2]","props":{"x":"12.4cm","y":"8cm"}},{"op":"set","path":"/slide[2]/shape[3]","props":{"x":"23.3cm","y":"8cm"}}]'
office add sequence.pptx /slide[2] --type shape --prop name=#s2-caption --prop text="Test the observation before deciding." --prop x=1.5cm --prop y=13cm --prop width=30cm --prop height=2cm --prop font=Calibri --prop size=22 --prop fill=none --prop color=FFFFFF
office add sequence.pptx /slide[1] --type notes --prop text="Ask the audience which step should come first."
office add sequence.pptx /slide[2] --type notes --prop text="Follow the three labels from left to right. Give one example of each step."
office validate sequence.pptx
```

## Extend the sequence

- Move a hero into a smaller header to expose evidence. For coordinated motion, change the geometry of at least three meaningful paired objects. Aim for a displacement of 5 cm or more, a rotation of at least 15 degrees or a size change of at least 30%. Count moving objects separately from pinned branding and departing captions.
- All pairs move together. Insert an intermediate slide if one action must finish before another starts. A slide-level duration can use `transition=morph-1500` in milliseconds. Use a brief `animation=fade-entrance-300-with` only for a new element where a secondary entrance helps. A shape animation cannot independently delay a Morph pair.
- Keep content comprehensible at rest. A chart can move as a frame. To grow bars individually, use named editable rectangles with lengths proportional to the same scale and a fixed origin. Include the numbers, units and source. Avoid implying that underlying chart data interpolates.
- In a long deck, use a few Morph transitions at chapter boundaries. In a demonstration, keep the camera direction consistent and vary the layout between statement, comparison, evidence and summary.

## Plan explicit exits

An unmatched item can fade. To slide a departing item out, retain it at the same size and move its matched copy beyond the right edge. On a 33.87 cm canvas, `x=36cm` is a useful exit point. On custom slides compute this from the actual width. For every copy, check inherited objects, move old captions and previous-section actors out of view, and verify that retired elements stay out. Remove redundant copies only after their exit pair is complete. Recheck notes after cloning.

The next example uses the fifth shape, the previous caption, as the outgoing object. Verify that index first. The issues view will flag the caption on slide 3 for extending past the right edge. Confirm that it is the planned exit at 36 cm and investigate any other overflow. Move each label to its own column on the next row and change the narration.

```text
office add sequence.pptx / --from /slide[2]
office set sequence.pptx /slide[3] --prop transition=morph-1500
office get sequence.pptx /slide[3] --depth 1
office set sequence.pptx /slide[3]/shape[5] --prop x=36cm
office batch sequence.pptx --commands '[{"op":"set","path":"/slide[3]/shape[1]","props":{"y":"13cm"}},{"op":"set","path":"/slide[3]/shape[2]","props":{"y":"13cm"}},{"op":"set","path":"/slide[3]/shape[3]","props":{"y":"13cm"}}]'
office set sequence.pptx /slide[3] --prop notes="Ask learners to map their own experiment onto the three steps."
```

## Design and verify

Choose one recurring visual gesture, such as a blueprint grid for engineering or warm, low-contrast circles for an organic theme. Preserve supplied brand styling. Keep scenery behind the content, near the corners, at about 0.12 opacity or less. Reserve high opacity for meaningful objects. Leave margins of 1.27 cm and gaps of 0.76 cm. Use near-white text on dark fills. Limit fonts to two, with wide text boxes, 54–72 pt cover type, 36–40 pt headings, 18–24 pt body text and captions of at least 13 pt. Allow enough width at both ends of a transition to prevent wrapping.

```text
office help pptx transition
office get sequence.pptx /slide[1] --depth 1 --json
office get sequence.pptx /slide[2] --depth 1 --json
office view sequence.pptx text
office view sequence.pptx issues
office view sequence.pptx html --page 1-2
office validate sequence.pptx
```

Repeat for every pair after any reorder. Compare the children under `data.results[0]`. Verify the destination transition, identical names, actual position or size changes, and all planned exits. Check for stale captions, duplicate text, unintended off-slide shapes, clipping and crossings that hide the story. Document deliberate off-slide exits separately. Fix and repeat. Return the presentation and a concise account of the pair plan and checks. HTML shows static structure. Only playback in a compatible presentation viewer can establish whether interpolation, timing and font changes look correct.
