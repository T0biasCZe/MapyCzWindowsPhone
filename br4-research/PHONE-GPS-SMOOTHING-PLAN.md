# Phone GPS smoothing plan

**Status: IMPLEMENTED (2026-09-14), all four build-order steps. Builds + packages clean, all six
desktop gates pass, NOT yet device-verified.** What is left is measurement, not code — see
"The main risk" below and "On-device checklist" at the end.

Shipped: `MapRender.Shared/Gps/GpsSmoother.cs` (portable maths),
`Br4Decoder`'s `gpssmoothtest` (7 scenarios), `Modules/Gps/GpsSmoothingModule.cs` (Bus plumbing +
tick), `GpsSmoothedPositionChanged` in `Core/Messages.cs`, and the `GpsMarkerModule` /
`MapView` consumers including the rotation slew.

Prerequisite (500ms polling) also DONE — see `GpsMarkerModule.StartLocation`.

## Problem

The marker jumps once per fix. It used to be 1 Hz; as of 2026-09-14 `GpsMarkerModule` polls
`GetGeopositionAsync` every 500ms, so it now jumps twice a second. Still a visible step, and
during navigation the whole viewport steps with it, which looks worse than the dot alone.

## Approach: predict, then reconcile

Render the marker at **now** by extrapolating from recent fixes, and absorb each correction
smoothly rather than snapping to it. Two approaches were rejected first, and the reasons matter:

- **Snapping the marker onto the route polyline.** Rejected: the user often genuinely isn't on the
  line (walking a pavement, cutting a corner), so this displays a position that is knowably wrong.
  It also only works during navigation, and smoothing should apply whenever the marker is visible.
- **Fixed-lag interpolation** (render at `now - L`, always between two real fixes). Honest and
  trivially smooth, but its error is `speed x L` — unbounded in speed. Extrapolation's error is
  roughly `0.5 x a x L^2`, bounded by what a person or car can physically do, and self-correcting
  in the favourable direction because you slow down before changing direction sharply. At 500ms
  polling both are small when walking; extrapolation stays small in a car and lag does not.
  A Catmull-Rom variant needs a control point *after* the rendered segment, costing another whole
  fix interval on top — 1-1.5s of visible latency, which defeats the point.

So: extrapolate to now. Wrong only for one fix interval after a sudden direction change, and
bounded even then.

### The part that actually has to be right

Not the prediction — the **reconciliation**. When a new fix disagrees, do NOT re-evaluate the
curve from that fix and move the dot onto it; that is the snap, and it would look worse than the
honest step we have today.

Instead, on every fix arrival build the next segment as a **Hermite anchored on the current
rendered state**:

- start point   = where the dot is being drawn right now
- start tangent = the velocity it is currently moving at
- end point     = new fix extrapolated one interval forward
- end tangent   = new velocity

The rendered path is then C1 continuous across every fix boundary: it converges onto the corrected
truth over the following interval instead of teleporting. Position and velocity stay continuous;
only acceleration is discontinuous, and the eye does not see that. (This is client-side prediction
+ reconciliation, the shape game netcode uses.)

### Parameters

- **Velocity source:** `Geocoordinate.Speed` / `.Heading` if they project on this profile —
  Doppler-derived and far cleaner than differencing. **Check this first**; presence in the winmd
  string table is not proof of projection ([[frpc-field-types-must-be-checked]] and the
  `TryGetItemAsync` case). Fallback: difference the buffered fixes with smoothing over 3-4 of
  them, and shorten the horizon to compensate for the noisier estimate.
- **Standstill gate:** below ~0.5 m/s, predict nothing and hold. At rest the velocity estimate is
  nearly all noise, and extrapolating it would make the dot visibly wander — which reads as
  broken in a way an occasional honest jump does not.
- **Horizon cap:** extrapolate at most ~1-1.5s past the last fix, then freeze. Prevents the dot
  sailing off on a stale velocity into a tunnel. Well inside the existing
  `StaleAfterSeconds = 10` gray-glyph threshold.

## Wiring

- **`GpsFixChanged` stays raw and unchanged**, at the poll cadence. `SearchPanel` (distance
  labels), `RouteModule` (full route-progress recompute), `GpsButtonModule` (last-known cache) all
  keep working exactly as now. Turn prompts and off-route detection therefore have **zero added
  latency** — only the dot's pixel position is predicted.
- **New `GpsSmoothedPositionChanged`** (lat/lon/bearing), with exactly two subscribers:
  `GpsMarkerModule` (dot + accuracy circle) and `MapView.ApplyFollowGps` (viewport).
- **New `Modules/Gps/GpsSmoothingModule.cs`** — subscribes `GpsFixChanged`, owns the buffer and
  the tick, publishes the smoothed message. No route dependency at all, so it is simpler than the
  route-snapping version would have been, and it works outside navigation.
- **Always-on for the dot**; the viewport only moves when `_followGps` is armed, exactly as now.
  Idle the tick when the dot has converged and is not moving, so standing still costs nothing.

## The main risk

Every `ApplyFollowGps` ends in `NotifyViewChanged()`, which fans out `OnViewChanged` to **every**
module. Driving that at 15-20 Hz is precisely the load pattern [[phone-label-threading-plan]]
already had to fight — `RendererModule.OnViewChangedCore` once consumed up to 100% of UI-busy time
during quiescent panning. The fix there was a canvas group-transform plus a **debounced tile-grid
recompute (300ms quiet / overscan-exceeded / 4s safety valve)**, and a continuous view change never
satisfies that 300ms quiet window — recompute would fire only on overscan-exceeded or the 4s valve.
Probably fine (overscan-exceeded is the condition that matters when moving), but **measure, don't
assume**: build at 5 Hz, read the UI-busy log, then raise.

Fallback if the fan-out is the ceiling: dot at 20 Hz, viewport at 5-8 Hz. The eye tolerates
viewport cadence far better than marker cadence.

## Rotation

`ApplyFollowBearing` currently snaps once past a 5 degree deadband. Next to a smooth pan that will
stand out badly. Slew toward the desired angle at ~60-90 deg/s in the same tick, keep the deadband
so it does not hunt, and write rotation + centre with a **single** `NotifyViewChanged` per tick —
today it does two (`ApplyFollowBearing` re-calls `ApplyFollowGps`).

## Desktop gate

Maths goes in `MapRender.Shared` (portable, no `Geolocator`), driven by a new `Br4Decoder`
command `gpssmoothtest`. Synthetic fix sequences: constant speed, hard stop, sharp 90 degree
corner, 3s dropout, off-route jump. Assertions:

1. **Continuity** — no rendered step larger than `speed x tick` across a fix boundary. This is the
   one that protects the feature; a naive "recompute from the newest fix" implementation fails it.
2. Converges to within noise of each real fix within one interval of that fix arriving.
3. Freezes after the dropout rather than flying.
4. Bounded overshoot on the corner.

The `GeoPoint(lon, lat)` argument-order bug in `RouteProgress.Interpolate` was caught by exactly
this kind of gate and by nothing else.

## Build order — all done

1. ~~Confirm `Geocoordinate.Speed`/`.Heading` project.~~ `get_Speed`/`get_Heading` are both in the
   WP8.1 winmd, but they are **not plumbed through** — `GpsFixChanged` carries no velocity, so
   `GpsSmoothingModule` passes `-1/-1` and the smoother differences consecutive fixes instead.
   That path is a first-class case in the gate (`straight line (derived velocity)`), so this is a
   working configuration, not a stopgap. Adding the chip values later is a small, isolated change
   — two fields on `GpsFixChanged` and two arguments at the `AddFix` call — and would mainly help
   the standstill gate and sharp corners.
2. ~~Portable predictor + reconciler + `gpssmoothtest`.~~ Done.
3. ~~`GpsSmoothingModule` + new message, 5 Hz, dot only.~~ Done.
4. ~~Viewport + rotation slew.~~ Done. Tick rate deliberately left at 5 Hz — see the risk section.

## Device finding: no Geolocator event subscriptions at all

First on-device run failed outright with the marker disabled:

```
[GpsMarker] Geolocator unavailable - location marker disabled - System.Exception: Operation aborted
You must set the MovementThreshold property or the ReportInterval property before adding event handlers.
   at Windows.Devices.Geolocation.Geolocator.add_StatusChanged(...)
```

WP8.1 requires one of those properties before **any** handler is attached — the message names
position-shaped properties, but `StatusChanged` triggers it too. The interim version had dropped
both properties while keeping `StatusChanged`.

Fix: subscribe to **nothing**, and set neither property. `StatusChanged` only reported
location-off / consent-withdrawn, and a poll discovers the same by throwing, which `PollPosition`
already handles by going stale. The `Geolocator` is now just
`new Geolocator { DesiredAccuracyInMeters = 10 }` plus `GetGeopositionAsync` on a timer.

## Device finding: the accuracy circle was capped in the wrong domain

A debug readout added at the user's request (bottom-left, `ShowAccuracyDebugLabel` in
`GpsMarkerModule`) showed:

```
ACC 50707m (CAP)  R 243px  MPP 1.03  Z16
```

So the conversion was right all along and the **cap** was the bug: `MaxAccuracyMeters = 250` drew
a tidy 243px circle claiming "about 250m" while the fix was a 50km cell/wifi one and the marker
sat over a kilometre from the user. A circle that cannot express "I have no idea where you are"
is worse than no circle.

Fixed by clamping the radius **in pixels** (to the viewport diagonal) rather than in metres. That
keeps the original intent — never build a 49000px ellipse — while letting a hopeless fix flood the
screen, which is the honest rendering. Plus accuracy-coloured circles at the user's thresholds:
blue under 200m, yellow over 200m, red over 400m.

**Still open:** why the fix is a 50km cell/wifi one at all. Worth considering that with NO event
subscription the platform may not keep a location session warm between polls, so every
`GetGeopositionAsync` risks a cold start that settles for cell/wifi before GPS can lock. Cheap
test: watch whether ACC falls over a minute of continuous running, and whether a larger
`PollMaximumAge` (reusing a good fix rather than forcing a fresh one every 500ms) helps.

## What the gate found

Worth recording, because these were real and were not caught by reading the code:

- **Bearing was being read off the rendered curve's own derivative**, which mid-segment also
  contains the reconciliation transient. Standing still, successive noisy fixes are metres apart
  and the dot eases between them at an implied 10+ m/s, so the marker cheerfully reported a
  bearing while stationary. Fixed by taking bearing from the **fix** velocity instead, which the
  standstill gate already zeroes. The gate's "no bearing while stationary" assertion is what
  surfaced it.
- **Two thresholds were wrong, not the code.** The corner and stop cases overshoot by ~5.3m, and
  the analysis behind the original 2m/5m limits had forgotten that the segment starts from the
  *predicted* (wrong) position, not from the fix. The correct bound is the prediction horizon
  itself — `speed x interval` = 5m — so those assertions now read `predictionError * 1.2`
  (reconciliation must not AMPLIFY the error) rather than a free-floating tolerance. Same number
  appearing in two unrelated scenarios is what gave the cause away.

## Fixes for the bus jump (2026-09-14)

Two changes, after the toggle above proved the raw fixes jump too (so noise is real) and the fix
rate was measured at **1 Hz, not the 500ms being polled for**.

**1. Time fixes by `Geocoordinate.Timestamp`, and drop duplicates.** Polling at 2 Hz against a
1 Hz receiver means roughly every other poll returns the SAME measurement again (`PollMaximumAge`
explicitly permits it). Republishing those was actively harmful: velocity is derived by
differencing consecutive fixes, so a repeat read as "no movement in half a second" (velocity → 0)
and the next real fix read as a full second's travel in half a second (velocity → 2x). That
alternation, once per second, is the reported "glides, then lurches". `GpsMarkerModule` now drops
exact timestamp repeats at the source; `GpsSmoothingModule` maps fix timestamps onto its monotonic
render clock via a single offset, so spacing comes from the GPS and sampling stays monotonic.

**2. Plumb `Geocoordinate.Speed`/`.Heading` through** (`GpsFixChanged.SpeedMps`/`HeadingDegrees`,
negative = unavailable). Confirmed present and projecting on this profile.

New gate scenario `bus: 13 m/s with +/-9m position noise, clean Doppler velocity` runs the same
noise twice, once per velocity path, and the numbers justify the change on their own:

| | mean error from truth |
|---|---|
| raw fixes (the input noise) | 7.28 m |
| smoothed, **differenced** velocity | **9.27 m** |
| smoothed, **chip** velocity | **6.25 m** |

The differenced path was *worse than doing nothing* - differencing divides position noise by dt,
so at sigma≈9m and dt=1s it carries ~12 m/s of noise, about 100% error for a bus. The chip path is
better than the raw fixes. Assertions are expressed as ratios (chip < 0.75x derived, chip < 1.05x
raw noise) rather than fixed distances, so they test the claim rather than a tuned number.

`DefaultSegmentSeconds` also moved 0.5 → 1.0 to match the real production rate.

**Residual:** ~6.25m, which IS the position noise - nothing here filters position, so the marker
faithfully follows noisy fixes. Getting below that needs the accuracy-weighted position filter
(Kalman, measurement variance = accuracy²), still not implemented. `AccuracyMeters` is on
`GpsFixChanged` already and still unused by the smoother.

## Earlier: sideways jump on a bus

Riding a bus, the marker interpolates well but **jumps sideways for about a second every few
seconds** before correcting itself. Two candidate causes that look identical from the outside:
the predictor acting on a bad velocity estimate, or the GPS itself emitting an occasional wild
fix.

Settings now carries **"Vyhlazování polohy GPS" / "GPS position smoothing"**
(`Core/GpsSmoothingSettings.cs`) to separate them: with it off, `GpsSmoothingModule` republishes
the raw fix unchanged, so the marker steps at the poll rate and shows nothing but measured
positions. If it still jumps, the smoother is exonerated and the fix stream is the culprit.

Unlike every other setting in this app, this one is **read per fix, not at Initialize** — MapPage
is `NavigationCacheMode="Required"`, so a load-once setting would need a full app restart to
switch, which is useless for A/B-ing on a moving bus.

If it turns out to be the predictor, the first suspects are the differenced velocity (chip
`Speed`/`Heading` are still not plumbed through — see build order step 1) and
`MaxPlausibleSpeedMps`, which currently clamps a glitch's implied speed but does not reject the
fix outright.

## On-device checklist

1. Does the dot actually glide? (At 2 Hz polling the step was already smaller than it used to be.)
2. **UI-busy log while navigating** — the fan-out risk above. This decides whether the tick rate
   can be raised past 5 Hz.
3. Battery over a real walk, with 500ms polling and a 5 Hz tick both live.
4. Rotation on a junction turn — the slew should read as a turn, not a snap or a crawl.
5. Standing still: the dot must sit still, not wander.
