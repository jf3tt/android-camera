---
version: alpha
name: Android USB Camera (project site)
description: One-page site for a Windows app that turns an Android phone into a USB webcam; it should read like a clear spec sheet for a cable, not like a SaaS landing page.
colors:
  ground: "#F1F3F4"
  surface: "#FFFFFF"
  ink: "#121518"
  muted: "#4B5660"
  signal: "#0067C0"
  progress: "#8A4B00"
  progress-tint: "#FCEBCF"
  rule: "#C9D0D5"
colors-dark:
  ground: "#1C1D1F"
  surface: "#272829"
  ink: "#ECEEF0"
  muted: "#A8B1B9"
  signal: "#6CB6FF"
  progress: "#F2B866"
  progress-tint: "#3B2C12"
  rule: "#3C3F42"
typography:
  display:
    fontFamily: Archivo (variable, width axis 62-125, weight 100-900), self-hosted
    fontSize: clamp(2.5rem, 1.2rem + 5.5vw, 5.25rem)
    fontWeight: 800
    fontStretch: 78%
    letterSpacing: -0.01em
  body:
    fontFamily: Archivo at normal width (100%)
    fontSize: 1.0625rem
    lineHeight: 1.6
  code:
    fontFamily: Consolas, "Cascadia Mono", ui-monospace (the Windows terminal's own faces, nothing shipped)
rounded:
  sm: 4px
  md: 8px
spacing:
  sm: 8px
  md: 24px
  lg: 72px
components:
  button-primary:
    backgroundColor: "{colors.signal}"
    textColor: "#FFFFFF"
    rounded: "{rounded.sm}"
    padding: 12px 20px
---

## Overview

androidCamera is a Windows tool that takes the video from an Android phone's own camera, sent over a USB cable
(adb + scrcpy-server, H.264), and exposes it as a virtual camera called "Android USB Camera" that Zoom, Teams, OBS
and any other 64-bit application can pick. The audience is a person at a Windows desk who already owns the phone
and the cable and wants a better webcam, plus a developer who will build it from source (there are no releases yet).

**Where the look comes from.** The product is a cable with labelled ends: something goes in on one side, something
different comes out on the other, and the interesting part is what travels in between. The page is therefore built
around one drawn object, the **signal path** (phone, USB, app, virtual camera, call app), in which every *segment*
of the line is labelled with what actually flows through it (H.264 video, decoded frames, a DirectShow device).
The accent is the Windows 11 accent blue (`#0067C0`), because the app's real UI is a native WinUI 3 window that
uses it, and it also lands near the colour of a USB 3 connector. A second hue has a second job: amber marks
work in progress. Nothing else is coloured.

The only product visual is the app's own window, redrawn as HTML from `CameraPage.xaml` with its real strings
("Video monitor", "No video signal", "Camera not open") and an empty black preview. No frame from a phone camera,
no person, no room appears anywhere on the site (owner's privacy rule).

## Colors

- **Ground (#F1F3F4):** a cool, neutral light grey, the colour of an unlit monitor bezel. Not cream, not slate.
- **Surface (#FFFFFF):** the app mock and the tables, so the one real product object is the brightest thing.
- **Ink (#121518):** 16.5:1 on ground.
- **Muted (#4B5660):** 6.7:1 on ground, used for secondary copy only.
- **Signal (#0067C0):** one job, "this is the signal path / this is a link or action". 5.1:1 on ground as text.
- **Progress (#8A4B00 on #FCEBCF):** one job, "in progress / planned", always with the word spelled out.
- **Dark theme:** follows `prefers-color-scheme`. Ground is a neutral dark grey (Windows' own dark surface),
  not navy; signal lifts to `#6CB6FF`, progress to `#F2B866`.

## Typography

One family used across its width axis, so the hierarchy is real: **Archivo at 78% width, weight 800** for display
(headline, section titles; it reads like a printed cable tag), **Archivo at 100% width, 400/600** for body. Commands
and file names use the Windows terminal's own faces (Consolas / Cascadia Mono), which are not shipped and only
appear in code blocks and inline paths. Scale: 17px body, 1.25 steps up to a ~84px hero. The display treatment is
loud in two places only: the H1 and the path labels. Section titles are sentence case and carry no eyebrow.

## Layout

Page width 1120px, left-aligned text column of 62ch, asymmetric 7/5 split in the hero (headline left, app window
right). Section widths vary by role: the signal path runs the full container width; settings are a 5/7 split of
prose and a spec table; FAQ is a single narrow 70ch column; the footer is two blocks and a line. The one
structural idea: the page reads in the order the signal travels, phone to call app, then "how do I get it".
Below 760px everything collapses to one column and the signal path turns vertical.

## Elevation & Depth

Flat everywhere except the app window in the hero, which is a window and floats (one soft shadow, the only shadow).
Tables and FAQ rows are separated by rules and space, not boxed.

## Shapes

4px on buttons and inline code, 8px on the app window and its inner controls (matches WinUI 3 control and
overlay radii). The signal path uses 2px strokes with round nodes.

## Components

- **Nav:** wordmark left, four text links right; wraps to two lines at 360px. Visible focus ring on every link.
- **Buttons:** primary (filled signal) and secondary (ink outline), 44px minimum height, real hover, active and
  focus-visible states.
- **Status mark:** a text label "In progress" or "Planned" in the progress colours. Never colour alone.
- **Path:** an `<ol>` of five stations joined by labelled segments; horizontal at 760px and up, vertical below.
- **Spec table:** a real `<table>` with a caption, used for settings ranges and for the two app versions.
- **FAQ:** native `<details>`, no JavaScript.

## Do's and Don'ts

- Do say only what the code and README say; mark anything unfinished as "In progress" or "Planned".
- Do keep the "Get it" section honest: no releases, build from source.
- Do add a token here before the page uses it.
- Don't show any frame from a phone camera, any person or room, or any old screenshot from the repo history.
- Don't use: SD1 cream and terracotta, SD2 near-black and acid green, SD4 tracked all-caps eyebrows and mono labels,
  SD5 one accented headline word, SD6 decorative 01/02/03, SD9 slate, navy or sand grounds, a purple or indigo accent,
  a centered hero over three cards, stat strips, testimonials, logo walls, fake download buttons, arrows glued to links,
  pill badges, glow blobs, a fade-up on every section.

## Plan review against the defaults (rewrite step 6)

| First instinct for "phone webcam tool" | Why it fails here | What the plan does instead |
|---|---|---|
| Near-black ground with one neon accent (SD2) | the app is a light-by-default Windows 11 window | neutral light grey, system dark as a real second theme |
| Centered hero, then three feature cards | no spatial decision | left-aligned headline against the redrawn app window; the "how it works" is a single drawn path |
| 1-2-3 numbered "how it works" (L5, SD6) | numbering says nothing here | the path is a sequence of places joined by labelled links; no numerals |
| Mono all-caps labels to look technical (SD4) | decoration | the technical content is real: segment labels say what flows (H.264, BGR24 frames) in sentence case |
| Download button + "v1.0" + stats | there are no releases and no users to count | "Get it" says there are no releases and shows the build commands |
| Teal/emerald or indigo accent | unchosen | Windows accent blue, because the app UI uses it; amber only for "in progress" |

`og.png` (1200x630) is rendered from `og/og.html` with the same tokens; it contains no photo or person.
