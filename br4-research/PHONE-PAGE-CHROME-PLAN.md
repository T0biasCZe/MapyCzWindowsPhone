# Phone page chrome plan: SettingsPage + shared header style

Status 2026-09-03: **plan only, not started.** Covers SettingsPage (first real consumer,
content empty for now) and the shared header convention every future non-map page (Settings,
and whatever Baťůžek/POI-detail pages come later) should reuse - matches this session's mixed
UI style ([[phone-rotation-plan]]'s note: map page is classic-Android-shaped, everything else
is old-WP-Metro) and the reference screenshots (large title over a photo backdrop, green
accent line beneath, list content under that).

## Control choice: Hub, not Panorama

The user asked for "a WP Panorama page." The classic `Microsoft.Phone.Controls.Panorama`
control is Silverlight-only (Windows Phone 8.0/8.1 Silverlight apps) - this project is a WinRT/
XAML "Windows Phone 8.1 (Runtime)" app (`TargetPlatformIdentifier=WindowsPhoneApp`, confirmed
in the csproj), which has no Panorama control at all, native or via a still-maintained NuGet
package. The WinRT-native equivalent Microsoft shipped specifically to replace Panorama on this
platform is **`Windows.UI.Xaml.Controls.Hub`** - it has the same "wide photo backdrop with
parallax, horizontally-swipeable sections" shape, just wired up as `Hub`/`HubSection` instead
of `Panorama`/`PanoramaItem`. Recommending Hub over hunting for a legacy toolkit package: it's
in the box, it's what real WP8.1-Runtime apps of this era actually used for this exact look,
and it directly supports a background image with built-in parallax (`Hub.Background`), which
is most of what "Panorama page" was actually asking for visually.

If a real swipeable multi-section layout never ends up needed (SettingsPage might end up being
one scrollable list, no sections) a plain `Grid`+`ScrollViewer` with the same header band is a
perfectly fine substitute - Hub only earns its keep once there's an actual reason to swipe
between 2+ sections. Decide per-page; SettingsPage might not need it at all (see below).

## Shared header band design

Every non-map page gets the same header shape, a band roughly 200-260dip tall (needs a real
device check against the reference screenshots' actual proportions) at the top of the page:

1. **Backdrop image** - see "Backdrop image scope" below for size/coverage.
2. **Title text**, overlaid on the backdrop (large, e.g. FontSize 48-56, white or near-white
   for contrast against a photo, matches "Seznam.cz, a.s." / "Používat mapy o..." in the
   reference screenshots).
3. **Green accent line** directly under the band - a plain XAML `Rectangle`/`Border`, NOT baked
   into the image (see reasoning below), matching this app's existing red accent bar (the
   original 2013 app's own red line) reused as green per whatever this app's own brand color
   is - confirm the exact hex against the reference screenshots' green rather than guessing.
4. Page content below that, plain WP-Metro list/panel style like the rest of this app's planned
   chrome.

This is a genuinely reusable `Page` base/style, not something to hand-roll per page - worth a
small shared resource (a `Style` in `App.xaml`, or a `PageChromeControl` UserControl wrapping
"backdrop + title + green line + content presenter") once there are 2+ real consumers. For
SettingsPage alone, plain inline XAML is enough; revisit sharing once a second page
(Baťůžek?) actually needs the same band.

## Backdrop image scope - answering the direct question

Recommendation: **just the top band (backdrop pattern only, NOT the green line baked in)** -
neither of the other two options.

- **Not full-page (768x1280)**: a single full-bleed raster per page is the least reusable and
  least robust option - every future page needs its own unique full-screen asset, any DPI/
  width mismatch from the exact 768px shows compression/scaling artifacts across the WHOLE
  page (not just a band), and it's the largest asset size for the least payoff, since the
  actual reference screenshots only ever show the image behind the TITLE band - the list
  content below is always a plain flat background, never photo-backed.
- **Not "pattern + green line baked into one image"**: baking the accent line into the PNG
  makes it non-reusable across pages with different backdrop art (every new backdrop asset
  needs the line manually re-drawn at the exact right pixel row), non-adjustable if the exact
  green hex needs tweaking later (a re-export instead of a one-line XAML color change), and
  inconsistent with this app's own established pattern of drawing UI chrome from vector
  primitives rather than baking it into raster assets (every hand-drawn icon this session -
  compass needle, magnifier, hamburger bars, menu icons - follows this exact reasoning).
- **Top band only, no baked line**: smallest asset, most reusable (a shared "generic pattern"
  backdrop could even work across multiple pages that don't have a specific photo, matching
  "Používat mapy o..." in the reference screenshots, which is clearly a generic texture, not a
  page-specific photo like the Seznam.cz office photos), and the green line stays a real XAML
  element - themeable, exact-width-correct on any device, trivially recolored later.

## SettingsPage - first real consumer, empty content

- `Pages/SettingsPage.xaml(.cs)`, header band (backdrop + "Nastavení" title + green line) per
  above, content area empty for now - a single centered `TextBlock` placeholder ("Zatím žádná
  nastavení" or similar) is enough, NOT a Hub with sections yet (nothing to swipe between with
  zero real settings) - start as the plain Grid+ScrollViewer variant, promote to Hub later only
  if/when there's enough real content to warrant sections.
- Wire `MapView.xaml.cs`'s `MenuSettings_Tapped` (currently a stub, see
  [[phone-rotation-plan]]'s hamburger-menu follow-on) to `TryNavigate(typeof(SettingsPage))` -
  same deferred-navigation helper already protecting the Spike menu item from the GPU-render
  teardown race, since Settings is reachable through the exact same menu under the exact same
  conditions.
- The actual tile-scale RadioButton/Slider control ([[phone-tile-scale-plan]]'s deferred
  settings-page task) is a SEPARATE follow-up once this empty shell exists and is confirmed
  navigable/styled correctly - not part of this pass.

## Open question

Exact backdrop asset(s): does the user want ONE shared generic-pattern backdrop reused across
every future page (simplest, matches "Používat mapy o..."'s generic-texture look), or a
per-page image? Blocks nothing about the plan/structure above either way (the header band's
XAML shape is identical regardless) but blocks picking/producing the actual asset - ask before
Stage 2 below.

## Staged implementation (once approved)

1. Header band XAML shape verified on SettingsPage alone (placeholder-color backdrop, no real
   asset yet) - confirms proportions/overlap against a real device before any art is final.
2. Real backdrop asset(s) dropped in `Assets/`, wired in.
3. `MenuSettings_Tapped` wired to navigate there.
4. Revisit sharing the header band as a reusable control/style once a second page needs it.

## Implemented 2026-09-03

User confirmed: ONE shared `backdrop.png` (768x209) for every page, and gave exact specs:
green line 8px thick #4da621, landscape crops the same image to a 1280x170 (=128:17) band
(bottom cropped, portrait uses the image's own native 768:209 ratio uncropped), and confirmed
Hub from the start (not deferred) since "Nastavení" should support adding sub-pages/sections
later without restructuring.

Built:
- `Controls/PageHeaderBand.xaml(.cs)` - reusable header (backdrop + title + accent line).
  Portrait/landscape crop handled in code (`SizeChanged`): the image is always rendered at its
  own true aspect (`768:209`, never distorted); only the visible band height changes - portrait
  band height = width * (209/768) (no crop, matches the image exactly), landscape = width *
  (170/1280) (shorter, so the image's own bottom falls outside `BackdropClipHost`'s explicit
  `RectangleGeometry` Clip - WinRT panels don't auto-clip overflowing children, so this Clip is
  load-bearing, not decoration). `Title` is a plain CLR property (no data-binding need yet);
  `AccentBrush` exposed too since the user noted some of the original app's pages used a red
  line instead of green.
- `Pages/SettingsPage.xaml(.cs)` - `PageHeaderBand` (Title="Nastavení") + a `Hub` with one
  `HubSection` ("Obecné", empty placeholder text for now) - adding a second settings sub-page
  later is just another `HubSection`, no restructuring.
- `MapView.xaml.cs`'s `MenuSettings_Tapped` now calls `TryNavigate(typeof(SettingsPage))` (the
  same deferred-navigation helper protecting the Spike menu item from the GPU-render teardown
  race - see [[phone-rotation-plan]]'s follow-on #5/#6).
- `backdrop.png` added as a csproj `Content` item; `PageHeaderBand.xaml`/`SettingsPage.xaml`
  added as `Page` items.

Builds clean, not yet device-verified - the crop math (especially the landscape band) is the
part most worth checking on a real device/orientation change before trusting it.

## Follow-on fixes 2026-09-03

- **Band too thin in portrait (102px instead of 209px on the real Lumia 1020)**: root cause
  confirmed by the math matching exactly - `768 * (170/1280) = 102`, the LANDSCAPE formula was
  firing even in portrait. Cause: orientation was read from this control's own
  `SizeChanged` args (`e.NewSize.Width > e.NewSize.Height`), but this control's own `Height` is
  circularly derived from the very band it's about to draw (`BackdropClipHost`'s `Auto` Grid
  row) - an early/intermediate layout pass reports a misleadingly small `Height`, making
  `width>height` spuriously true. Fixed by reading orientation from `Window.Current.Bounds`
  instead (the real window/screen size, decoupled from this control's own layout).
- **Colors**: `backdrop.png` turned out to be a white/light pattern, not a photo - the dark
  placeholder `Background` and white title text (both sized for a photo backdrop) were
  mismatched. Backdrop background -> White, title text -> dark (`#FF202020`), SettingsPage's
  own root Background -> White too (was theme-dependent) so the whole page reads consistently
  white, matching backdrop.png.

Builds clean, not yet device-verified.
