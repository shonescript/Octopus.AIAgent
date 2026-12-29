# Present a 3D model with PowerPoint Morph

Use this workflow when a real object should turn, move or change apparent size across slides. Make the model the subject. Each view should reveal something that matters to the audience. Confirm which part the audience needs to see, the target presentation viewer and the intended takeaway. Build static captions that still make sense if the viewer substitutes a placeholder.

## Verify the source model

Use a self-contained binary glTF file with a `.glb` extension in the working directory. Confirm the user owns or has permission to use the asset, and retain any required author credit and license. If several authorized files are available, choose the closest match and check that its materials, proportions and intended front face suit the story. Keep a record of the source filename and credit.

If the user has no suitable model, suggest a concrete object related to the topic, such as the actual device for a product tour or an assembly for an engineering presentation. Request a local GLB with embedded textures. An OBJ, FBX, source scene or separate glTF and texture files need export to GLB first. Changing the extension cannot convert the asset. Until the model is available, prepare a storyboard and clearly label it as such. Do not claim the 3D content is present.

## Create a storyboard

Choose a fresh output path. This short example prepares a four-slide inspection sequence without embedding any model. Adapt the subject, titles and notes to the actual object. The first slide establishes its shape. Each subsequent slide carries the transition into the next view.

```text
office create inspection.pptx
office add inspection.pptx / --type slide --prop layout=blank --prop background=102746
office add inspection.pptx / --type slide --prop layout=blank --prop background=102746 --prop transition=morph
office add inspection.pptx / --type slide --prop layout=blank --prop background=102746 --prop transition=morph
office add inspection.pptx / --type slide --prop layout=blank --prop background=102746 --prop transition=morph
office add inspection.pptx /slide[1] --type shape --prop name=#s1-heading --prop text="An inspection from four angles" --prop x=1.5cm --prop y=1.3cm --prop width=30.8cm --prop height=2.5cm --prop font=Calibri --prop size=40 --prop bold=true --prop color=FFFFFF --prop align=center --prop fill=none
office add inspection.pptx /slide[2] --type shape --prop name=#s2-heading --prop text="Side profile" --prop x=1.5cm --prop y=6cm --prop width=14cm --prop height=3cm --prop font=Calibri --prop size=36 --prop bold=true --prop color=FFFFFF --prop fill=none
office add inspection.pptx /slide[3] --type shape --prop name=#s3-heading --prop text="Upper surface" --prop x=12cm --prop y=6cm --prop width=19cm --prop height=3cm --prop font=Calibri --prop size=36 --prop bold=true --prop color=FFFFFF --prop fill=none
office add inspection.pptx /slide[4] --type shape --prop name=#s4-heading --prop text="Rear view" --prop x=1.5cm --prop y=1.3cm --prop width=30.8cm --prop height=2.5cm --prop font=Calibri --prop size=40 --prop bold=true --prop color=FFFFFF --prop align=center --prop fill=none
office add inspection.pptx /slide[2] --type notes --prop text="Follow the silhouette from front to back. Describe the change in depth."
office add inspection.pptx /slide[3] --type notes --prop text="Use the higher angle to orient the audience to the top surface."
office view inspection.pptx text
office validate inspection.pptx
```

## Plan camera movement

Sketch the positions and rotations before inserting any geometry. The example assumes a 33.87 × 19.05 cm slide. Measure the frame area as width × height. Aim for adjacent areas in a ratio of at least 1.5 or at most 0.67. The example changes from 234 to 132 to 64 to 234 square centimeters. Choose an angle that actually reveals the feature on the supplied model. Treat the model's native orientation as the starting pose.

| Slide | Framing | x, y in cm | width × height in cm | Y orbit | X tilt |
|---|---|---|---|---|---|
| 1 | Centered establishing view | 7.9, 4.8 | 18 × 13 | 0° | 0° |
| 2 | Right side, annotation left | 19, 4 | 12 × 11 | 75° | 10° |
| 3 | Smaller left view, room for evidence | 2, 5 | 8 × 8 | 120° | 30° |
| 4 | Centered closing view | 7.9, 4.8 | 18 × 13 | 180° | 10° |

- Orbit in one direction by roughly 30–90° per pair. A longer tour can span 180–360°. Tilt within −25° to +40° and change tilt by at most 20° between neighbors. Use roll sparingly. Insert an intermediate frame for a more gradual change.
- Vary the composition. Combine at least three shots, such as an establishing view, a three-quarter view, a profile, a high-angle overview or a low-angle view. For a technical overview prefer a higher angle. For the outline keep the model level. Use a small corner view when a table needs most of the space.
- Close crops and edge bleeds can work for broad surfaces or symmetrical products. Preserve recognizable features and the entire outline for animals and intricate objects. A full backdrop needs an uncluttered text zone with a contrasting backing. Document any intentional crop.

## Insert the live model independently on every slide

The commands below require a real `product.glb` in the workspace. Replace that path consistently with the approved local file. Insert the same asset with the **same unique name** exactly once on each slide. Each insertion embeds a fresh model part. Copying a slide containing a model and then inserting another can leave duplicate names and broken playback. Start each destination with an empty layout, or copy only the two-dimensional structure before adding any models.

```text
office help pptx model3d
office add inspection.pptx /slide[1] --type model3d --prop src=product.glb --prop name=!!model-hero --prop x=7.9cm --prop y=4.8cm --prop width=18cm --prop height=13cm --prop roty=0 --prop rotx=0
office get inspection.pptx /slide[1]/model3d[1] --json
office add inspection.pptx /slide[2] --type model3d --prop src=product.glb --prop name=!!model-hero --prop x=19cm --prop y=4cm --prop width=12cm --prop height=11cm --prop roty=75 --prop rotx=10
office add inspection.pptx /slide[3] --type model3d --prop src=product.glb --prop name=!!model-hero --prop x=2cm --prop y=5cm --prop width=8cm --prop height=8cm --prop roty=120 --prop rotx=30
office add inspection.pptx /slide[4] --type model3d --prop src=product.glb --prop name=!!model-hero --prop x=7.9cm --prop y=4.8cm --prop width=18cm --prop height=13cm --prop roty=180 --prop rotx=10
office query inspection.pptx model3d --json
```

Check the first insertion before continuing. An existing model can be adjusted by its 1-based path. The `rotation` value lists X, Y, Z in degrees. For a more exact side view, adjust the second frame and compare both adjacent transitions.

```text
office set inspection.pptx /slide[2]/model3d[1] --prop rotation=10,90,0
office get inspection.pptx /slide[2]/model3d[1] --json
```

Allow the tool to calculate scale, centering and camera depth from the GLB bounds. Leave the underlying transforms alone. Recheck frame dimensions after a revision. For repeated 2D labels, use identical `!!actor-` names where they should move together. Give slide-specific captions different names. Inspect inherited labels and move a paired exit beyond the right edge if a slide-off is intentional.

## Inspect the result

```text
office query inspection.pptx model3d --json
office get inspection.pptx /slide[2] --depth 1 --json
office view inspection.pptx annotated
office view inspection.pptx issues
office view inspection.pptx html --page 2 --out inspection-slide-2.html
office validate inspection.pptx
```

1. Check `data.results` for one model per intended slide, identical stored names, the planned frame bounds and the expected rotations. Verify the Morph transition on each destination. The model readback omits the source path. Keep the original asset and credit details available. Export each HTML preview to a fresh filename because embedded models can exceed the inline output limit.
2. Inspect every frame. Maintain a 1 cm gap between model and neighboring text. Start body copy at least 0.5 cm below the actual title bottom. Use 36 pt or larger headings, 18 pt or larger body text, high contrast and no more than two typefaces. Keep notes on content slides. Check titles, cropping, labels and overlap after every change.
3. Report the deck path, asset used, shot plan and remaining checks. HTML and static fallbacks cannot verify the real texture, lighting, camera motion or transitions. Request playback in a compatible PowerPoint viewer when live review is unavailable. Distinguish a validated storyboard from a deck with verified model insertions.
