# android-camera project site (gh-pages)

One-page site for [jf3tt/android-camera](https://github.com/jf3tt/android-camera), served by GitHub Pages from this
branch at <https://jf3tt.github.io/android-camera/>.

- `index.html`, `style.css`: the page. Plain HTML and CSS.
- `latest.js`: fills the release details from the GitHub API (`releases/latest`); the HTML keeps a static fallback.
- `img/`: app screenshots copied from `docs/images` on `main`. The person in them is AI-generated.
- `fonts/`: Archivo variable font, self-hosted (SIL Open Font Licence, `OFL.txt`).
- `og.png`, `og/og.html`: Open Graph image and its source. `favicon.svg`, `favicon.png`, `apple-touch-icon.png`: icons.
- `DESIGN.md`: the design contract (tokens, direction, refused defaults). Read it before changing the page.

No analytics, cookies or external fonts. This branch is independent of `main`; it shares no history with the code.
