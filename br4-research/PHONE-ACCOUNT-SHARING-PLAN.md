# Plan: Seznam account, "Find phone" and location sharing UI (WP8.1)

Protocol facts (endpoints, login flow, models) are in `PHONE-LOCATION-SHARING-FORMAT.md` (section 6 = verified live). This document only plans the app side.
Status: written 2026-11-17; **UI + services implemented the same day (P1-P5), builds clean (ARM Debug), NOT yet tested on the device.**
Code: `MapyCzWpClientRT/Sharing/*` (SharingSettings, AccountStore, SznAuth, SharePositionApi, PositionUploader: plain classes compiled into BOTH the app and the Background component as linked files),
`Core/SharingService.cs`, `Modules/Sharing/*` (SharingModule = foreground upload + polling + markers, ShareSprites, models), `Controls/MyMapsPanel.*` (overlay), `Pages/SettingsPage.Account.cs` (Settings > Účet),
background task `MapyCzWpClientRT.Background/SharePositionTask.cs` (GPS + upload, BuildStamp "3: real upload").
Deviations from the plan: **Windows Phone 8.1 has no Clipboard API** (it is Windows 10 only), so an invitation is accepted by pasting the link into a text box in "Sdílení polohy", not by reading the clipboard;
no Mutex around the token refresh (on failure the other process's fresh tokens are re-read); stop sharing = `DELETE sharings/{deviceId}/{sharingId}` (verified live, status becomes "canceled").

## 1. What the user sees

### 1.1 Settings -> new hub section "Účet" (Account)
```
ÚČET
  [not signed in]
     Přihlaste se Seznam účtem ...............  [Přihlásit]
  [signed in]
     lobikovatumia@seznam.cz ..................  [Odhlásit]
  ------------------------------------------------
  Sdílet polohu tohoto telefonu (Najít telefon)    [ON/OFF]
     Jak často (na pozadí):  (o) 30 min  ( ) 1 h  ( ) 2 h  ( ) 4 h
     [x] Častěji, když je mapa otevřená (každých ~30 s)
     Poslední odeslání: před 12 min, Praha 2   (stav / chyba)
  ------------------------------------------------
  Soukromí: krátký text, co se odesílá (poloha, přesnost, baterie, název telefonu)
```
* Sharing is **opt-in**, OFF by default, switching ON shows a consent dialog (what is sent, to whom: only the signed-in account sees it).
* Switching OFF or signing out calls the server to stop the sharing (`unauthorize`/delete, see FORMAT 6.6, path to be verified) and unregisters the background task.
* Interval is only for the background task. The WinRT `TimeTrigger` minimum is 15 min and on WP8.1 it is effectively scheduled in ~30 min steps, so 30 min is the smallest useful option (the user's finding).
  While the app is in the foreground the GPS already runs; to keep the load on Seznam's servers low the app uploads **at most once every 2 minutes** (optional checkbox, default on when sharing is on).
  (Owner's decision 2026-11-17; note "2m / 10m / 30m" in the owner's messages = minutes.)

### 1.2 Hamburger menu -> "Moje Mapy" (overlay, not a page)
New entry in `MapView`'s `MenuOverlay`, above Baťůžek. Opening it must **not navigate** (a new page would unload the 3D map), it shows a panel over the map,
same technique as the other map-hosted panels (Search/Navigation): a `UserControl` in `MapView`, slide-in from the right, hardware Back closes it one level at a time (`IBackPressOverride`).

Level 0, "Moje Mapy" (tile list, inspired by the web screenshot, simplified for Metro):
```
 (LO)  Lobikovatumia                       avatar circle + name (+ "Odhlásit se" in Settings only)
 ----------------------------------------
 [icon] Sdílení polohy            2 sdílí se mnou
 [icon] Uložené místa (Baťůžek)   -> opens the existing BackpackPage
 [icon] Hodnocení / Fotografie    "brzy" (disabled, later)
```
Level 1, "Sdílení polohy": **two sections one below the other** ("Sdílí se mnou", "Sdílím"), both visible at once while they fit on the screen.
Only when the lists get long (does not fit) it splits into two pages (two text headers in the app's green accent, not a real `Pivot`, which is heavy on this device); the split is automatic
(section heights measured after loading), the default is the stacked view. Sketch of the tabbed variant:
```
 SDÍLÍ SE MNOU     SDÍLÍM                         X
 ---------------------------------------------------
 (LO) Jana Nováková                               (...)
      Praha 2, Hlavní město Praha
      [bat] 83 %   Aktualizováno před 4 min
 (tel1) Test PC          (grey = inactive)         (...)
```
* Row: avatar, name (`user.name`, for `device` type `deviceName`), place text, battery, age ("před N min", computed locally from `positionTime`).
* Tap row = map flies to the person and selects the marker. Row menu (...): "Zobrazit trvale na mapě" (`attributes.showOnMap`), "Přestat sledovat" (delete subscription).
* "Sdílím" tab: my sharings from `invitations/me` (type, expires, state, accepted by whom) with: edit duration, stop. Button **"Sdílet polohu"** at the bottom:
  duration (1 h, 2 h, 8 h, neomezeně), [ ] sdílet trasu navigace, [ ] požádat o vzájemné sdílení -> create (`POST sharings`, type `generic`) ->
  **Windows Phone share dialog** (`DataTransferManager`) with the invitation URL and the text from the Android app
  ("Join me on my travels! ..." translated to Czech/en-GB) so the user picks Messenger/SMS/mail.
* Receiving an invitation: WP8.1 cannot claim `https://mapy.com/...`, so **only the clipboard** (owner's decision): when the app is opened/resumed or the sharing panel is opened it reads the clipboard
  (`Clipboard.GetContent()` text) and, if it contains a `share-position=<guid>` link, offers "Přijmout pozvánku". Accepting = `POST invitations/{id}` (needs a signed-in account;
  one invitation can be accepted by one person only; own invitation is rejected, see FORMAT). No share target and no paste field.

### 1.3 On the map (new module, like `GpsMarkerModule`)
`SharingMarkersModule`: markers for subscriptions that are shown on the map (all of them while the "Sdílení polohy" panel is open, otherwise only `showOnMap == true`):
avatar disc (initials or photo), phone glyph with number for `device`, grey when `sharingStatus != active` or `positionTime` older than **10 min** (the web uses 5 min; 10 min chosen by the owner, fits the 2 min foreground upload), small azimuth arrow,
accuracy circle (reuse the GPS accuracy circle), name label. Text/labels must go through the existing stencil rule so the 3D vehicle still draws above street text.

## 2. Components

| New piece | Responsibility |
|---|---|
| `Modules/Sharing/SznAuthClient` | the login calls (FORMAT 6.1), token exchange and refresh (FORMAT 2.3.1), cookie jar, MapyHttpClient/BuiltInTls for TLS |
| `Core/AccountStore` | tokens in `Windows.Security.Credentials.PasswordVault` (not plain LocalSettings), expiry, "signed in" state, account name |
| `Modules/Sharing/SharePositionClient` | all `pro.mapy.com/share-position` calls, JSON models (FORMAT 3.2), ISO-8601 with offset, 422 error parsing |
| `Core/SharingSettings` | on/off, interval, foreground-faster flag, persistent `deviceId` GUID (generated once), `sharingId` of the device sharing |
| `Modules/Sharing/PositionUploader` | builds `UpdateRequest` (position, accuracy, battery from `Windows.Phone.Devices.Power`/`Battery`, os), one POST to `sharings/<deviceId>` with all active sharing ids |
| `BackgroundTasks` project (WinRT Component) | `TimeTrigger` task: read location once, refresh token if needed, call PositionUploader. Separate project is required by the platform; keep it tiny (no SharpDX, no renderer: the background memory cap is low) |
| `Modules/Sharing/SubscriptionPoller` | `subscriptions/me` once, then `current` every 10 s while the panel is open or markers are shown (15 min otherwise), merge by `subscriptionId`, full reload if the set of ids changed (the web's logic) |
| `Controls/MyMapsPanel`, `SharingPanel`, `ShareDialog` | the overlay UI above, with Loc strings in cs and en-GB (project convention) |
| `Controls/AvatarView` | circle with initials from `user.name` (default avatars are SVG on the server and `Image` cannot show SVG, see below), or a downloaded raster photo clipped to a circle, small cache |

### Decisions that follow from the protocol work
* **Login UI: native form, not WebView (recommended).** The Seznam login page's JS uses modern syntax (classes, `async`) that the WP8.1 IE11-based `WebView` most likely cannot run.
  The four calls the page makes are plain JSON (FORMAT 6.1), so the app shows its own Metro form (e-mail, password) and calls them. Credentials are never stored, only tokens.
  Not supported initially: 2FA/SMS, weak-password forced change, social logins (show "přihlaste se v prohlížeči / jiným způsobem" and the reason).
  A `WebView` fallback can be added later if it turns out to work.
* **Token lifetime and refresh policy (measured 2026-11-17):** the access token lives **1 hour** (`expires_in` 3599, fixed by the server; it cannot be requested longer). The refresh token has no expiry field; its real lifetime is unknown but long
  (the Android app keeps accounts signed in for months). Refresh = one cheap `POST /api/v1/oauth/token` (`grant_type=refresh_token&code=<refresh token>`), and each refresh returns a **new access token and a new refresh token**.
  The Android app refreshes **lazily**: before an authenticated call it checks `expiry = now + expires_in` of the stored token and refreshes only if expired (no timer, no safety margin). We do the same, with a ~2 min margin:
  at most one refresh per hour of activity. With a 30 min background interval that is about one refresh per two uploads, never a periodic refresh.
  Observed: right after a refresh the **previous access token (from the login) was rejected with 403**, so a stale token in another process stops working. Therefore: keep the newest token pair in one shared store, and on 403/401
  re-read the store, refresh if still needed, retry once. (The old refresh token still worked once more; whether rotation invalidates it later is untested.)
* **Refresh-token race:** foreground app and background task both refresh. Serialise with a named `Mutex`, and always store the newest tokens before releasing it.
* **Avatars:** `https://i.im.cz/ac/<id>` returned a 128x128 SVG for an account without a photo; real photos are probably raster (not verified). Always draw own initials disc as fallback and for SVG, cache real photos (server says `max-age=900`).
* **Place text under a name** (web shows "Praha 2, Hlavní město Praha") is a reverse geocode of the position; use the app's existing reverse-geocoder/search client if there is one, otherwise omit in v1 and show the age and battery only.
* **Privacy/battery:** persistent indicator in Settings and a small icon on the map while sharing; stop sharing on sign-out; no sharing without consent.

## 3. Risks to burn down first (spikes, in this order)
1. **TLS from WP8.1 to `login.seznam.cz`, `ucet.seznam.cz`, `pro.mapy.com`** (only `vectmap.mapy.cz` was known to need the built-in TLS; these were not tried on the device).
2. **Native login on the device** end to end (FORMAT 6.1 steps 1 to 6) and storing tokens; plus refresh after one hour (not tested live yet, FORMAT 6.6).
3. **Background task**: `TimeTrigger(30, false)` + lock-screen permission, location read in a background task on a 1020, upload with refreshed token, memory use, whether it keeps firing with battery saver.
4. Accept-invitation path via share target / clipboard.

### 3.1 Measured on the Lumia 1020 (2026-11-17, spike task, Release build, started from VS)
Background task project `MapyCzWpClientRT.Background` (empty task + two probes), CPU time via `GetProcessTimes` (works on WP8.1 through the API-set DLL):

| Item | CPU | Wall |
|---|---|---|
| host process start + empty task | ~190 ms (task body ~60 ms) | ~100 ms |
| **one HTTPS GET to `pro.mapy.com` with the SYSTEM TLS** (new connection, answer 403 without login) | **560 to 625 ms** | 1.1 to 1.3 s |
| one GPS fix (`Geolocator`, accuracy 12 to 21 m, was immediate, age 0 s) | 15 to 46 ms | 80 to 150 ms |
| **whole run** | **800 to 875 ms** of the 2000 ms quota | ~1.4 s |

Conclusions:
* TLS from the background task to `pro.mapy.com` works with the built-in Windows TLS (no BouncyCastle needed there).
* **The TLS handshake dominates the CPU cost (~0.6 s each new connection).** A run that only POSTs the position (token still valid) costs about 0.9 s of CPU: comfortably inside 2 s.
  A run that also refreshes the token (a second host, `ucet.seznam.cz`, = a second handshake) is estimated at ~1.5 s: it fits, but only ~25 % headroom. Therefore: reuse one `HttpClient` per run, refresh only when the access token is
  expired or about to expire (about every other 30-minute run), and when the foreground app is open let the app do the refresh and store the tokens.
* GPS is cheap in CPU; in the real background the wall time of a fresh fix may be several seconds, which does not count against the CPU quota but against the ~30 s wall-clock cap (use the 12 s timeout).
* TLS compatibility checked from a PC with OpenSSL, restricting the client to the cipher groups the phone's schannel can use: `ucet.seznam.cz`, `login.seznam.cz`, `pro.mapy.com`, `api.mapy.com` and `mapy.com`
  all use an **ECDSA certificate** and complete a TLS 1.2 handshake with `ECDHE-ECDSA-AES*-GCM` (the same class that already worked on the device for `pro.mapy.com`); none of them offers or needs RSA+GCM.
  The control `vectmap.mapy.cz` (RSA certificate, accepts only `ECDHE-RSA-*-GCM`) fails with those restricted groups, reproducing the known phone failure. So the system TLS should work for the whole login/sharing flow.
* Not yet measured: handshake CPU to `ucet.seznam.cz`, the task actually firing on the real 30-minute timer, and behaviour with Battery Saver.

## 4. Phases
* **P0** spikes above (console-sized test page, no real UI).
* **P1** Settings "Účet": sign in/out, "Najít telefon" ON/OFF, foreground upload (map open), status line. Already useful: the phone shows on mapy.com.
* **P2** background task + interval setting.
* **P3** "Moje Mapy" overlay + tab "Sdílí se mnou" + markers on the map (read-only side).
* **P4** tab "Sdílím": create invitation, share dialog, stop, edit duration.
* **P5** accept invitations (share target, clipboard, paste), mutual sharing prompt.
* **P6** later: "Uložené" (link existing Baťůžek; check whether the account's saved places/folders API can sync it), ratings, photos (separate API research).

## 5. Open questions for the owner
1. Background interval choices (30 min / 1 h / 2 h / 4 h); foreground upload fixed to every 2 min (decided).
2. "Moje Mapy" as a tile list with "Uložené místa" opening the existing Baťůžek, or only the sharing panel for now?
3. Native login form (recommended) vs WebView first.
4. Czech/English copy for the consent dialog and the invitation text.
