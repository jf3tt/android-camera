# Android USB Camera and the Windows 11 design

A short design brief: which Microsoft guidelines apply to this app and what the app does about them.
Only primary sources (learn.microsoft.com) are used. The interface language is English.

The app uses native WinUI 3 controls (Windows App SDK): Mica (`MicaBackdrop`), the system theme, accent
colour and contrast themes, Segoe UI Variable and the type ramp, a 4 px grid, `SettingsCard` and
`NavigationView`, `InfoBar` for errors, `ToggleSwitch` for settings that apply immediately, keyboard and
Narrator support (`AutomationProperties`), per-monitor DPI and a notification-area icon with a native menu.
The controls (source, video quality, phone camera, picture and background) live in a pane on the right of the main
window (`SplitView`, `PanePlacement="Right"`): beside the preview when the page is at least 880 epx wide, over
it (Acrylic, light dismiss) in a narrow window; five collapsible sections (`Expander`) in the order the picture
travels (Source, Video quality, Phone camera, Picture, Background), the set-once ones collapsed with their values in the
header; a Reset picture button; changes apply immediately.

## 1. What the Windows 11 guidelines say

| Topic | Rule | Source |
|---|---|---|
| Principles | Effortless, calm, personal: the app should feel native to Windows | [Design principles](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/design-principles) |
| Grid and spacing | Multiples of 4 epx; 8 between buttons and between a header and its control; 12 between areas and between a control and its label; 16 from a surface edge to text | [Content layout and spacing](https://learn.microsoft.com/en-us/windows/apps/design/style/spacing) |
| Font | Segoe UI Variable, Regular for text, Semibold for headings (no Bold, no Italic), sentence case everywhere | [Typography](https://learn.microsoft.com/en-us/windows/apps/design/style/typography) |
| Type ramp | Caption 12/16, Body 14/20, Body Strong 14/20 Semibold, Subtitle 20/28 Semibold, Title 28/36 Semibold | same |
| Colour | Theme and accent come from the system; accent only for what is important and interactive; text contrast at least 4.5:1; colour is never the only cue | [Color](https://learn.microsoft.com/en-us/windows/apps/design/style/color), [Theming](https://learn.microsoft.com/en-us/windows/apps/develop/ui/theming), [Accessible text](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/accessible-text-requirements) |
| Contrast themes | Use system colours; check in Settings → Accessibility → Contrast themes | [Contrast themes](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/high-contrast-themes) |
| Materials | Mica is the opaque window base (tinted by the wallpaper) and shows whether the window is active; Acrylic only for transient surfaces | [Materials](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/materials) |
| Geometry | Windows, flyouts and dialogs 8 px; in-page elements (buttons, fields, cards) 4 px; tooltips 4 px; no rounded corners on a maximized window | [Geometry](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/geometry) |
| Icons | Segoe Fluent Icons, 1 epx monoline, icon size equals the font size (16 epx) | [Iconography](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/iconography) |
| Motion | Quick and restrained (83–167 ms); respect "Animation effects" | [Motion](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/motion) |
| Title bar | 32 px, Mica, 16 px icon; colours follow the theme and contrast settings | [Title bar](https://learn.microsoft.com/en-us/windows/apps/design/basics/titlebar-design) |
| Buttons | One primary (accent) button per area, the others standard | [Buttons](https://learn.microsoft.com/en-us/windows/apps/design/controls/buttons) |
| Toggles and check boxes | ToggleSwitch when the change applies immediately; CheckBox when an extra step (Apply) follows | [Toggle switches](https://learn.microsoft.com/en-us/windows/apps/design/controls/toggles), [CheckBox](https://learn.microsoft.com/en-us/windows/apps/design/controls/checkbox) |
| Drop-downs | ComboBox for secondary values; radio buttons for fewer than 5 options | [ComboBox](https://learn.microsoft.com/en-us/windows/apps/design/controls/combo-box) |
| Sliders | For relative values, with immediate feedback and value labels | [Slider](https://learn.microsoft.com/en-us/windows/apps/design/controls/slider) |
| Navigation | Top navigation (NavigationView Top) in wide windows | [NavigationView](https://learn.microsoft.com/en-us/windows/apps/design/controls/navigationview) |
| InfoBar | Inline message about an app state change (connection lost, error), levels Informational/Success/Warning/Error, does not cover content | [InfoBar](https://learn.microsoft.com/en-us/windows/apps/design/controls/infobar) |
| Dialogs | For blocking information; the system `MessageBox` stays acceptable outside a window | [Dialogs](https://learn.microsoft.com/en-us/windows/apps/design/controls/dialogs-and-flyouts/dialogs) |
| Keyboard | Keyboard is a primary input: full Tab order, visible focus, arrow keys inside groups | [Keyboard accessibility](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/keyboard-accessibility) |
| Notification area | Single click does the most useful thing (the window); right click opens the context menu; notifications only when worth an interruption | [Notification area](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area), [UX guidelines](https://learn.microsoft.com/en-us/windows/win32/uxguide/winenv-notification) |

## 2. Decisions for this app

1. Mica on the window, with a custom title bar (`ExtendsContentIntoTitleBar`); WinUI falls back to a solid
   background where Mica is unavailable.
2. Light or dark theme, accent colour and contrast themes come from the system and change live (WinUI theme
   resources, no custom palette).
3. Segoe UI Variable and the WinUI type ramp; Segoe Fluent Icons; 4 px grid; 4 / 8 px corner radii.
4. Header: the title bar holds the icon and the app name; the page shows the state as a dot plus text, so colour
   is not the only cue.
5. Start is the accent button, Stop a standard one.
6. Errors and warnings are inline `InfoBar`s; system message boxes remain only for `--check`, `--unregister` and
   fatal startup errors.
7. Settings apply immediately, so they are `ToggleSwitch`es, `ComboBox`es and sliders without an Apply button;
   only changes that affect the stream restart it.
8. Top `NavigationView` between the camera page and the settings; the controls are a side pane (see above).
9. Per-monitor DPI: the initial size (1120×735, minimum width 650) scales with the monitor's DPI.
10. Tray: single click shows the window, right click opens the native popup menu (through H.NotifyIcon), which
    follows the system theme. It cannot show the default command in bold (see *Known limitations* in the README).
