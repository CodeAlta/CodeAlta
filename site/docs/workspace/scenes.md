---
title: Session scenes
---

# Session scenes

A **scene** is a backdrop behind the new-session page and the conversations of CodeAlta Desktop: a picture, an animation, or both. The timeline and the prompt become translucent over it, so that the text stays readable. No scene is shown until you choose one, and none costs anything while it is off.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-session.webp" alt="CodeAlta Desktop showing a Markdig session with the Crystal Grotto scene behind translucent conversation cards and prompt bar" loading="lazy">
  <figcaption class="small text-secondary mt-2">A conversation over <strong>Crystal Grotto</strong>: the crystals glow and spores drift up while you work.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-new-session.webp" alt="The New session page of CodeAlta Desktop over the Northern Lights scene, with the aurora above snowy peaks and a frozen lake" loading="lazy">
  <figcaption class="small text-secondary mt-2">A new session over <strong>Northern Lights</strong>.</figcaption>
</figure>

## Choose a scene

Type `/scene`, or open **Settings > Appearance > Scene** and click **Choose scene…**. Filter the scenes by category, search them, and click one to try it on the preview at the right. **Preview in window** shows it in the window behind the picker. Nothing changes until you click **Apply**.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-picker.webp" alt="The Choose a scene window in CodeAlta Desktop showing the gallery of built-in scenes on the left and a live preview stage with opacity and animation controls on the right" loading="lazy">
  <figcaption class="small text-secondary mt-2">The scene picker, with <strong>Crystal Grotto</strong> on the preview of a conversation.</figcaption>
</figure>

## The built-in scenes

CodeAlta Desktop comes with 24 scenes, dark and light:

| Category | Scenes |
| --- | --- |
| **Scenic** | Autumn Foliage, Cherry Blossom, Desert Dunes, Misty Pines, Mountain Sunset, Night Sky, Northern Lights, Ocean Tide, Rainy Day, Winter Snowfall |
| **Illustrated** | Crystal Grotto, Cyber Rain, Lighthouse Storm, Orbital Horizon, Sky Lanterns, Sunlit Atelier |
| **Shaders** | Aurora Veil, Deep Starfield, Liquid Mesh, Synth Grid, Topographic Flow |
| **Minimal** | Bamboo Grove, Blueprint Grid, Circuit Trace |

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scenes-gallery.webp" alt="Six built-in session scenes in CodeAlta Desktop: Sky Lanterns, Cyber Rain, Sunlit Atelier, Circuit Trace, Synth Grid and Autumn Foliage" loading="lazy">
  <figcaption class="small text-secondary mt-2">Sky Lanterns, Cyber Rain and Sunlit Atelier (top), Circuit Trace, Synth Grid and Autumn Foliage (bottom).</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scenes-gallery-nature.webp" alt="Six more built-in session scenes in CodeAlta Desktop: Winter Snowfall, Desert Dunes, Orbital Horizon, Mountain Sunset, Misty Pines and Ocean Tide" loading="lazy">
  <figcaption class="small text-secondary mt-2">Winter Snowfall, Desert Dunes and Orbital Horizon (top), Mountain Sunset, Misty Pines and Ocean Tide (bottom).</figcaption>
</figure>

## A scene per space, project or session

**Apply to** in the picker says where the scene shows. The narrowest choice wins:

| Apply to | Where it shows |
| --- | --- |
| **Global** | Every session without a scene of its own |
| **Space** | The sessions of a [space](../spaces.md); also on the **Appearance** tab of the space |
| **Project** | The sessions of a project; also in **Appearance…** of its menu in the Explorer |
| **This session** | The session in front, until CodeAlta closes or you run `/clear_session_scene` |

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-split.webp" alt="A SharpYaml session over the Sky Lanterns scene beside a Markdig session over the Lighthouse Storm scene in CodeAlta Desktop" loading="lazy">
  <figcaption class="small text-secondary mt-2">Two sessions side by side: <strong>Sky Lanterns</strong> and <strong>Lighthouse Storm</strong>.</figcaption>
</figure>

A space or a project can also have its own theme, color scheme and opacity. To share the appearance of a project with everyone who clones it, save it in the `[appearance]` table of its `.alta/config.toml`: CodeAlta asks each of them before it applies it.

## Theme, animation and opacity

- **Match scene theme** shows the scene with the theme and the colors made for it. It is on by default, and your own palette is kept: turn it off, or pick a theme, to go back to it.
- **Scene animations** has **Auto** (follows the reduced-motion setting of the system), **Play** and **Paused**. `/scene_animation` switches between playing and paused.
- **Custom surface opacity** makes the timeline and the prompt more or less transparent than the scene suggests. High contrast always restores opaque surfaces.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-cherry-blossom.webp" alt="A Markdig session in CodeAlta Desktop over the Cherry Blossom scene, in the light theme with pink colors" loading="lazy">
  <figcaption class="small text-secondary mt-2"><strong>Cherry Blossom</strong> brings the light theme and its pink palette with it.</figcaption>
</figure>

`/scene_off` turns every scene off and keeps your choices. `alta --no-scenes` starts CodeAlta Desktop without them.

## Create a scene

Click **Create with CodeAlta…** in the picker: an agent asks for the mood and the colors you want, then draws the picture, checks it and shows it in your session. It uses the built-in `codealta-scenes` skill and the `alta scene` commands.

A scene is a folder of two to five files (`scene.json`, a thumbnail, a picture, a mask and a shader), in `~/.alta/scenes`, in a space or in `.alta/scenes` of a project. `alta scene export` packs one as a [skill](settings.md#skills-management) to share.

> [!IMPORTANT]
> A shader is a program that runs on your graphics card. When a scene that does not ship with CodeAlta has a shader of its own, the picker shows its source, and the shader runs only after you choose **Approve & enable shader**. A change of the shader asks again.
