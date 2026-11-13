it hone English localization (cs + en)

Status: **PLAN ONLY - written 2026-09-12, not started.** User's explicit request: add English
alongside the existing Czech UI, with a stated preference for keeping the XAML readable rather
than turning every string into an opaque key.

## Direct answer to the "can I hardcode one language in the XAML?" question

**Yes - that is exactly how WinRT's `x:Uid` mechanism already works**, and it is not a hack.
`x:Uid` resource values are applied *after* the XAML-declared attribute values, overriding them.
A property with no matching resource key keeps whatever the XAML set. So:

```xml
<!-- Czech stays visible and readable right here; en-US overrides it at runtime -->
<Button x:Uid="RoutePlanSearchButton" Content="Hledat" />
```

```
Strings/en-US/Resources.resw:
  RoutePlanSearchButton.Content = "Search"
```

A Czech phone finds no `cs` resource → keeps `"Hledat"` from the XAML. An English phone finds the
`en-US` one → shows `"Search"`. One resw file, one language's worth of translation to maintain,
XAML stays legible. This is the design the rest of this plan assumes.

**But there is a landmine that must be fixed first** (found while surveying, not assumed):

```xml
MapyCzWpClientRT.csproj line 12:
  <DefaultLanguage>en-US</DefaultLanguage>
```

The project currently declares **en-US** as its default/neutral language while the entire UI is
Czech. `Package.appxmanifest` carries `<Resource Language="x-generate" />`, which derives from
that setting. If an `en-US` resw is added while `DefaultLanguage` still says `en-US`, then en-US
becomes the *default resource set*, and a Czech phone - finding no `cs` candidate - falls back to
the default and gets **English**, silently defeating the whole scheme. `DefaultLanguage` has to
become `cs-CZ` (or `cs`) as part of this work.

And even with that fixed, MRM's exact behaviour when only ONE non-default language ships is the
kind of platform detail this codebase has repeatedly been burned by (see
[[wp81-appbar-runtime-failure]], [[wp81-navigate-from-input-handler]]). Hence Stage 0.

## Scope - what actually needs translating (surveyed, not estimated)

Four genuinely separate axes. A plan that only does the first one is half a localization.

| # | Axis | Size | Mechanism |
|---|------|------|-----------|
| 1 | XAML UI strings | **54** across 8 real pages/controls | `x:Uid` + one `en-US` resw |
| 2 | Code-behind UI strings | ~310 literal candidates, realistically ~150 user-facing | `Loc.S(key, czechDefault)` helper |
| 3 | Server-returned content | **8 call sites** sending `lang: ["cs","sk","en"]` | reorder the list per UI language |
| 4 | Map tile labels | 2 static fields | `AttributeValueDecoder.ApplicationLanguage/SystemLanguage` |

### Axis 1 - XAML (54 strings)

Per-file counts of literal `Text=`/`Content=`/`Header=`/`PlaceholderText=` attributes:

```
17  Pages/SettingsPage.xaml
14  Pages/RoutePlanPage.xaml
 7  Pages/ConnectionPage.xaml
 6  Map/MapView.xaml
 4  Pages/PlacePage.xaml
 3  Controls/NavigationPanel.xaml
 2  Controls/SearchPanel.xaml
 1  Pages/PlaceGalleryPage.xaml
(26  SpikePageRT.xaml - DEV SPIKE, deliberately out of scope)
```

Not all 54 need a `x:Uid` - glyph-only values (`"○"`, `"⇅"`, `"+"`, `"-"`, `"OK"`) are already
language-neutral. Realistically ~40.

### Axis 2 - code-behind (the bigger half)

This app deliberately builds a lot of UI in code-behind (`NavigationPanel.UpdateTransitDetail`,
`PoiModule.ShowChooser`, `RoutePlanPage`'s itinerary rows, `PlacePage`'s review/timetable rows),
so `x:Uid` cannot reach most of the user-visible text. Heaviest files:

```
21  Pages/PlacePage.xaml.cs           18  Controls/NavigationPanel.xaml.cs
 8  Pages/SettingsPage.xaml.cs         8  Pages/ConnectionPage.xaml.cs
 4  Pages/RoutePlanPage.xaml.cs        4  Pages/PlaceGalleryPage.xaml.cs
(counts above are accented-Czech literals only - the true total including unaccented strings
 like "Trasa"/"Start"/"Hledat" is higher)
```

**Keep the same readability property here**, rather than switching to bare keys:

```csharp
// Loc.S returns the resource when one exists for the current language, otherwise the inline
// Czech default - so the Czech text stays readable at the call site, exactly like the XAML.
TransitDetailPanel.Children.Add(TextRow(Loc.S("Nav_Alight", "Vystoupit: ") + current.EndStopName, ...));
```

```csharp
public static class Loc
{
    // ResourceLoader.GetString returns "" (does NOT throw) for a missing key - that's what makes
    // the inline-default pattern work. GetForViewIndependentUse, not GetForCurrentView: module
    // code (PoiModule's chooser, RouteModule's logging) can run off the UI thread, and
    // GetForCurrentView throws there.
    private static readonly ResourceLoader Loader = ResourceLoader.GetForViewIndependentUse();

    public static string S(string key, string czechDefault)
    {
        string s = Loader.GetString(key);
        return string.IsNullOrEmpty(s) ? czechDefault : s;
    }
}
```

### Axis 3 - server-returned content (easy to miss, one line each)

mapy.cz's own APIs already take a language preference list, and every call site hardcodes
Czech-first:

```
MapRender.Shared/Poi/PoiDescriptionProtocol.cs:44   { "lang", new List<object> { "cs", "sk", "en" } }
MapRender.Shared/Poi/PoiDetailProtocol.cs:30        (same)
MapRender.Shared/Poi/PoiPhotoBatchProtocol.cs:62    (same)
MapRender.Shared/Poi/PoiTimetableProtocol.cs:29     (same)
MapRender.Shared/Route/RoutePlanProtocol.cs:117     (same)
MapRender.Shared/Poi/PoiAggProtocol.cs:32           conf["lang"] = options.Languages;
MapRender.Shared/Search/SearchProtocol.cs:149       conf["lang"] = options.Languages;
```

Reordering to `["en","cs","sk"]` for an English UI localizes POI descriptions, place detail text
and route notices *server-side*, for free. `PoiAggProtocol`/`SearchProtocol` already take it as
an option (`PoiLookupOptions.Languages`) - the other five hardcode it and need the same seam.

What this does **not** fix, and should not be promised: stop names, line headsigns and agency
names come back in Czech regardless (`"Háj ve Slezsku"`, `"směr Český Těšín"` - they're proper
nouns in the timetable data, not translated strings).

### Axis 4 - map tile labels (2 fields, plus a cache trap)

```
MapRender.Shared/Br4/AttributeValueDecoder.cs:23   public static string ApplicationLanguage = "cs";
MapRender.Shared/Br4/AttributeValueDecoder.cs:29   public static string SystemLanguage = "cs";
```

BR4 tiles carry **multi-language name variants** per feature (`LocalizedString`, with the
cs/en/de/... `ELanguageCode` table), and `LocalizedString.Select` is already a faithful port of
mapy.cz's own `CLanguageSelector::Select` priority chain. Setting these two statics to `"en"`
makes map labels render English names wherever the tile carries one.

**Cache interaction - deliberately NOT solved by a cache key.** Rendered tiles AND their label
candidates are cached on disk ([[phone-label-disk-cache]] - a cache hit skips
`TileRenderer.Render` entirely), so tiles rendered before a language change keep their old
labels. Folding the language into `DiskTileCache`'s key would fix that automatically, the way
[[phone-tile-scale-plan]]'s render scale had to - but render scale is a setting the user changes
*in the app*, freely, expecting to see it immediately, and the phone's system language is not:
it's set once at device setup and rarely touched again. `SettingsPage` already has a manual
"Vymazat vykreslené dlaždice" button covering the rare case. Not worth the threading.

Two consequences to accept knowingly rather than discover:
- **If Stage 5's in-app language picker ever ships**, language *does* become a freely-changed
  in-app setting, and the "rarely touched" argument stops holding. The fix then is one line at
  that one call site (the picker clears the rendered-tile cache), still not a cache-key change.
- **One-time upgrade artifact**: existing users on an English phone already have Czech-rendered
  tiles cached from before this ships. Those stay Czech until LRU eviction or a manual clear.
  Self-healing and harmless - just don't be surprised by it during testing.

## The plural problem (worth deciding up front, not discovering mid-way)

Czech has three plural forms where English has two, and the existing code hardcodes the Czech
rule inline:

```csharp
// NavigationPanel.UpdateTransitDetail
"za " + n + (n == 1 ? " zastávku" : n < 5 ? " zastávky" : " zastávek")
```

WP8.1's resw has no usable plural-form mechanism. Simplest thing that stays honest: a
per-language *rule* rather than a per-language string list -

```csharp
Loc.Plural(n, "zastávku", "zastávky", "zastávek", /*en*/ "stop", "stops")
```

Known instances to sweep: stop counts, "N hodnocení" (reviews), "N fotek" (photos). Small list -
but it must not be discovered one at a time while translating.

## Also locale-dependent, not covered by strings at all

- **Weekday names** - `ConnectionPage` hardcodes `"Pá"`, `"Út"`, `"Čt"`, `"Sobota"`.
- **Dates** - `"31. 10."` / `"d.M. HH:mm"` (Czech order) vs `"10/31"` / `"M/d h:mm tt"`.
- **Currency** - `RoutePlanPage.cs:560` appends `" Kc"` literally.
- **Distance/duration units** - `" m"`/`" km"`/`" min"`/`" h "` in both `NavigationPanel` and
  `RoutePlanPage` (each has its own private copy of `FormatDistance`/`FormatDuration`).

Every one of these currently goes through `CultureInfo.InvariantCulture`, which is *correct* for
`HH:mm` and numeric parsing and must stay - the fix is per-language format strings, not switching
these call sites to `CurrentCulture` (that would also change decimal separators in URLs and FRPC
payloads - a real regression risk, since `"?fl=res,,{h},1"` and price parsing share those helpers).

## Staging

**Stage 0 - the spike that decides the architecture (do this first, ~30 min)**
Put `x:Uid` + a Czech literal on ONE `TextBlock`, ship only `Strings/en-US/Resources.resw`, set
`<DefaultLanguage>cs-CZ</DefaultLanguage>`, deploy, and check on a real device:
1. Czech phone → shows the XAML Czech? (the whole plan rests on this)
2. Phone switched to English → shows the resw English?
3. Phone set to a third language, e.g. German → which one wins?
If (1) fails, fall back to shipping BOTH `cs` and `en` resw files and accept the Czech text living
in two places (XAML literal as designer/doc value, resw as the runtime source).

**Stage 1** - `Loc` helper + `Strings/en-US/Resources.resw` scaffolding, `DefaultLanguage` fix,
csproj entries. No visible change yet.

**Stage 2** - Axis 1: `x:Uid` on the ~40 real XAML strings + their en entries.

**Stage 3** - Axis 2, page by page in dependency order (`NavigationPanel` → `RoutePlanPage` →
`PlacePage` → `ConnectionPage` → `SettingsPage` → module-owned strings). Each page is
independently shippable and independently testable.

**Stage 4** - Axes 3+4: `lang` list threading + `ApplicationLanguage`/`SystemLanguage`. This is
where an English UI stops looking half-translated. No tile-cache work (see Axis 4 above).

**Stage 5 (optional)** - in-app language picker in `SettingsPage` via
`ApplicationLanguages.PrimaryLanguageOverride`. Note it needs a page reload (already-parsed XAML
does not re-resolve `x:Uid`), and *this* is the stage where the picker must also clear the
rendered-tile cache - it's the only thing that turns language into a freely-changed setting.

## Verification

- Desktop gate (Br4Decoder, matching this repo's own discipline): a `loctest` command that walks
  the resw and asserts **every key referenced by `Loc.S` has an en entry** and vice versa (no
  orphans, no missing) - the one class of bug that is otherwise only found by a user seeing Czech
  in an English build.
- On-device: the Stage 0 matrix above, re-run once at the end.
- Per stage: the existing "builds clean, only the known `MSB4086` AppX error" bar.

## Explicitly out of scope

- Languages beyond cs/en. The `Loc.S(key, czechDefault)` shape stays correct for a third language
  (add a `cs` resw then, and the inline defaults become documentation), so this is a deliberate
  deferral rather than a dead end.
- `SpikePageRT.xaml` (26 strings) - a dev spike page, not user-facing.
- Right-to-left / text-expansion layout work. German is ~30% longer than Czech, but English is
  comparable, so no layout reflow is expected for cs+en.
