---
version: alpha
name: Android USB Camera (project site)
description: One-page site for a Windows 11 app that turns an Android phone (USB) or iPhone into a system webcam; it should read like a clear spec sheet for a cable, not like a SaaS landing page.
colors:
  ground: "#F1F3F4"
  surface: "#FFFFFF"
  ink: "#121518"
  muted: "#4B5660"
  signal: "#0067C0"
  rule: "#C9D0D5"
colors-dark:
  ground: "#1C1D1F"
  surface: "#272829"
  ink: "#ECEEF0"
  muted: "#A8B1B9"
  signal: "#6CB6FF"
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

Android USB Camera is a Windows 11 app that takes the video from an Android phone's own camera over a USB cable
(adb + scrcpy server, H.264), decodes it with Media Foundation on the GPU, and exposes it as the Windows 11 virtual
camera "Android USB Camera" that Zoom, Teams, Meet, OBS and the Camera app can pick. An iPhone works over MJPEG/RTSP.
It ships as a Setup.exe on GitHub Releases. The audience is a person at a Windows desk who owns the phone and cable.

**Where the look comes from.** The product is a cable with labelled ends. The page is built around one drawn
object, the **signal path** (phone, app, virtual camera, call app), each segment labelled with what flows through
it. The accent is the Windows 11 accent blue (`#0067C0`), because the app is a native WinUI 3 window that uses it.
Nothing else is coloured.

**Product visuals.** The real app screenshots from `docs/images` on `main` (copied to `img/`), taken in dark mode
through the app's demo mode. The person in them is AI-generated, and the page says so next to the hero shot and
under the gallery. Do not add photos of real people.

**Release slip.** The download lives in a bordered "slip" (version, date, button with size, file name, SHA-256
link) rather than a big floating CTA. `latest.js` fills it from the GitHub API (`releases/latest`); the static HTML
holds the last known release as a fallback, so update it on each release if you can.

## Colors

- **Ground (#F1F3F4):** a cool, neutral light grey, the colour of an unlit monitor bezel. Not cream, not slate.
- **Surface (#FFFFFF):** the app mock and the tables, so the one real product object is the brightest thing.
- **Ink (#121518):** 16.5:1 on ground.
- **Muted (#4B5660):** 6.7:1 on ground, used for secondary copy only.
- **Signal (#0067C0):** one job, "this is the signal path / this is a link or action". 5.1:1 on ground as text.
- **Dark theme:** follows `prefers-color-scheme`. Ground is a neutral dark grey (Windows' own dark surface),
  not navy; signal lifts to `#6CB6FF`.

## Typography

One family used across its width axis, so the hierarchy is real: **Archivo at 78% width, weight 800** for display
(headline, section titles; it reads like a printed cable tag), **Archivo at 100% width, 400/600** for body. Commands
and file names use the Windows terminal's own faces (Consolas / Cascadia Mono), which are not shipped and only
appear in code blocks and inline paths. Scale: 17px body, 1.25 steps up to a ~84px hero. The display treatment is
loud in three places only: the H1, the version number in the slip and the path labels. Section titles are sentence case and carry no eyebrow.

## Layout

Page width 1120px, left-aligned text column of 62ch, asymmetric 4/7 split in the hero (headline and release slip
left, app screenshot right, bleeding slightly past the container on wide screens). The gallery is a 7/5 grid: wide
Camera-app shot, tall narrow-window shot spanning two rows, settings shot inset to the right. Section widths vary by role: the signal path runs the full container width; settings are a 5/7 split of
prose and a spec table; FAQ is a single narrow 70ch column; the footer is two blocks and a line. The one
structural idea: the page reads in the order the signal travels, phone to call app, then "how do I get it".
Below 760px everything collapses to one column and the signal path turns vertical.

## Elevation & Depth

Flat everywhere except the screenshots, which are windows and float (one soft shadow, the only shadow).
Tables and FAQ rows are separated by rules and space, not boxed.

## Shapes

4px on buttons and inline code, 8px on screenshots and the release slip (matches WinUI 3 control and
overlay radii). The signal path uses 2px strokes with round nodes.

## Components

- **Nav:** wordmark left, four text links right; wraps to two lines at 360px. Visible focus ring on every link.
- **Buttons:** primary (filled signal) and secondary (ink outline), 44px minimum height, real hover, active and
  focus-visible states.
- **Release slip:** 2px ink border on surface; filled by `latest.js`, static fallback in the HTML.
- **Path:** an `<ol>` of five stations joined by labelled segments; horizontal at 760px and up, vertical below.
- **Spec table:** a real `<table>` with a caption, used for settings ranges.
- **Steps:** a plain `<ol>`; the markers are the list's own numbers in the display face, not decoration.
- **FAQ:** native `<details>`, no JavaScript.

## Do's and Don'ts

- Do say only what the code and README on `main` say.
- Do label the AI-generated person wherever a screenshot shows them.
- Do add a token here before the page uses it.
- Don't add analytics, cookies, external fonts or CDNs. The GitHub API call is the only third-party request.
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
| Giant gradient download CTA + stats | no users to count; a gradient says nothing | a release slip with version, date, size and checksum, filled from the API |
| Teal/emerald or indigo accent | unchosen | Windows accent blue, because the app UI uses it |

`og.png` (1200x630) is rendered from `og/og.html` (headless Chrome screenshot) with the same tokens and the main app
screenshot; it states that the person is AI-generated.
