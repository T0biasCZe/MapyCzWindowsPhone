# Mapy.com location sharing + Seznam login: reverse-engineered from the Android app

STATUS 2026-11-17: login, token, creating a `device` sharing, uploading a position and reading it back were all **verified live from a desktop
Python script** with a throw-away Seznam account (section 6). Sections 1 to 5 are from reading the Android code; section 6 supersedes them where they differ.

Source: `Mapy.com_+Offline+Outdoor+Maps_26.11.0` (xapk, package `cz.seznam.mapy`), decompiled with jadx 1.5.6
(R8-obfuscated Kotlin; class names below are the obfuscated names of THIS build and will change between releases).
Nothing here was verified against the live server yet. Everything comes from static reading of the app.
Confidence: **[code]** read directly in code, **[inferred]** deduced from surrounding code, **[unknown]** not found.

Goal behind this document: let the WP8.1 client (a) sign in to a Seznam account, (b) share its own position,
(c) see positions shared with it, (d) show "find my phone" (the phone's own position seen from another device).
Use a separate throw-away Seznam account for any experiment.

---

## 1. Concepts

| Term | Meaning |
|---|---|
| **Sharing** | "I share my position." Owned by the sharer, identified by `sharingId`. Has a type, status, expiry, flags. |
| **Invitation** | Link to a sharing (`invitationId`, `url`, `validTill`). Whoever opens and accepts it becomes a subscriber. |
| **Subscription** | "Somebody shares with me." Identified by `subscriptionId`. Carries last position, route info, device info. UI tab "Shared with me". |
| **Device** | `deviceId` + `deviceName` of the phone that uploads positions. A sharing is bound to one device; `sharings/me/transfer` moves all of an account's sharings to the calling device. |
| **Virtual (anonymous) user** | A user without a Seznam account, created on the server on demand (see 3.3). |

### 1.1 Sharing types (`SharingTypeApiModel`, JSON `generic` / `navigation` / `device`) [code]

Meaning taken from the UI strings (`composeResources/com.mapy.ui.resources/values/translatable_strings.commonMain.cvr`, base64 values):

| Type | What it is | UI text |
|---|---|---|
| `generic` | Manual sharing with chosen people. Optional duration (hours) or indefinite. Optional flags: share navigation route, request mutual sharing. | "New share", "For a set time / Indefinitely", "Share navigation route", "Request mutual sharing" |
| `navigation` | Sharing started from navigation ("Share from navigation"). Anyone with the link sees position, route, destination, ETA. Ends when the destination is reached or navigation stops. | "Anyone with the link can see my location." "The person has either reached the destination or stopped sharing" |
| `device` | **"Find phone"**. The phone shares its own position with its own account; after signing in on another device the account owner sees the phone. Not an invitation to other people. | "Find phone: Turn on this feature in case you lose your phone. Once you log in on another device, you'll see the location of the lost phone." |

Local DB detail [code, `o78`]: sharings of type `device` are only stored while `Active`; the other types are always stored.

### 1.2 Flags (`InvitationFlagApiModel`) [code]
JSON values `allow_anonymous`, `share_navigation_data`, `mutual_sharing`.
`allow_anonymous` is what makes a link usable by people without a Seznam account (section 3.3).

### 1.3 Statuses [code]
`SharingStatusApiModel` and `InvitationStatusApiModel`: `active`, `expired`, `canceled`.

---

## 2. Seznam account login (OAuth2 authorization code + PKCE) [code]

Public values taken from the xapk itself (official client):

| Item | Value | Where |
|---|---|---|
| `client_id` | `4a7b6634de9fb1d3ba636053b3834be23fc2b283c69345f7` | `res/xml/szn_authenticator.xml` (`szn:sznClientId`) |
| environment | `prod` | same file |
| redirect protocol | `sznmapy` -> redirect URI `sznmapy://szn.auth.login/result` | `strings.xml` `sznauth_redirect_protocol` + `b5e` |
| base | `https://ucet.seznam.cz` (enum `zig.Prod`) + `/api/v1/oauth/` | `zig`, `cz/seznam/auth/app/login/viewmodel/g.java` |

### 2.1 Authorization request (opened in a WebView / browser)
`GET https://ucet.seznam.cz/api/v1/oauth/auth?` with:

```
lang=<cs|en|...>  response_type=code  relogin=1  scope=<scope>  client_id=<client_id>
state=<md5 of Date().toString(), stored locally as "oas_<state>" with a timestamp, checked on return>
redirect_uri=<sznmapy://szn.auth.login/result>  username=  title=  source=  source-component=
code_challenge=<BASE64URL-no-pad(SHA256(code_verifier))>
```

`code_verifier` = 32 random bytes, base64url without padding (kept in saved state `codeVerifier`).
No `code_challenge_method` parameter is sent (server presumably defaults to S256) [inferred].
The login ends with a redirect to the custom scheme carrying `code` and `state` (class `Code{code,state}`).
**The custom scheme [code]:** `sznmapy` (`strings.xml` `sznauth_redirect_protocol`). In the Android manifest the login activity has an intent filter
`VIEW`/`DEFAULT`/`BROWSABLE` with `<data android:scheme="sznmapy"/>` only (no host, no path). The app handles any URL that **starts with**
the redirect URI `sznmapy://szn.auth.login/result` (`SznAccountActivity.p`), then reads only the `code` and `state` query parameters (`qs7.H`).
So the scheme is nothing special: it is simply the string the login page redirects the browser to; the app intercepts it.
On WP8.1 do the same by intercepting the navigation instead of registering a protocol: `WebAuthenticationBroker.AuthenticateAsync` with
`sznmapy://szn.auth.login/result` as the end URI, or (more robust, [unverified]) a `WebView` and cancel in `NavigationStarting` when the URI
starts with that prefix, then parse `code` and `state`.
Whether the server insists on the registered redirect URI for this `client_id` is [unknown but likely: the same exact value is sent in both requests, so reuse it exactly].
(Also note: `username`, `title`, `source`, `source-component` can be sent empty/omitted.)

### 2.2 Token exchange [code]
**First exchange after login** (`o38` case 17, uses the PKCE verifier):
`POST https://ucet.seznam.cz/api/v1/oauth/token`, `Accept: application/json`, form body
`grant_type=authorization_code & code=<code from redirect> & client_id=<client_id> & redirect_uri=<redirect URI, same value as in the auth request> & code_verifier=<the verifier whose SHA-256 was sent as code_challenge>`.
The redirect URI there is `sznmapy://szn.auth.login/result`, plus `?install_id=<id>` when an install id is set (identical to the auth request).
Before this, the app checks `state` against the locally stored `oas_<state>` entry (must exist, and be younger than 1 hour).
Response -> `Token{accessToken, expirationTime, tokenType, refreshToken, userId, accountName}`, stored with the account (`ohg.a`).

**Later refresh** (`znc.u`): `POST .../token` with `grant_type=refresh_token&code=<refresh token>` only (no client_id, no verifier).
Response is the same `Token`.

### 2.3 Other OAuth calls [code]
* `GET /api/v1/oauth/scopes?grant_type=access_token`, `Authorization: Bearer <access token>` -> `{"scopes":[...]}`.
* `POST /api/v1/oauth/weaken`, `Authorization: Bearer <refresh token>`, form `scope=<s>&grant_type=refresh_token&action=preserve`
  -> `{"refresh_token": "<token limited to scope>"}`. This looks like how a narrowly scoped token is made for a service.

### 2.3.1 Request authentication for Mapy services (`SeznamAuthPlugin`, class `agf`) [code]
For a logged-in account the Ktor client plugin asks the account manager (`hp.b` -> `ohg.m(user, scopes)`) for a token string and
sends it as a **cookie `ds=<access token>`** (Cookie header, `ds=<value>`; if a Cookie header already exists it is appended with `; `).
share-position asks for an empty scope set (`ld4` = empty set). If the token is empty and auth is required, the request fails with "No auth token for <account>".

What the string is (traced through `ohg.m` -> `vx9` -> `ohg.p` -> `znc.B/u`):
* The account store keeps one record (`u8`) per account: scopes (`c`), a refresh-type token (`d`, replaced by `Token.refreshToken` after each refresh),
  the **access token (`e`)**, its expiry (`h`, epoch ms) and a long-term token (`k`).
* `ohg.m(user, scopes)` returns `u8.e` = the **access token** (`Token.accessToken`). It is reused while `e` is non-empty, expiry `h` is in the future
  and the stored scopes already contain all requested ones.
* Otherwise `ohg.p` refreshes: scopes = requested ∪ stored ∪ `r:ucet,rus-login`; then
  1. if `d` is non-empty: `POST /api/v1/oauth/token` `grant_type=refresh_token&code=<d>`;
  2. else if `k` is non-empty: `POST /api/v1/oauth/weaken` (`Authorization: Bearer <k>`, `scope=<scopes>&grant_type=refresh_token&action=preserve`) returns a
     scoped `refresh_token`, then `POST /api/v1/oauth/token` with `code=<that token>`;
  3. the new `Token` (`accessToken`, `refreshToken`, `expirationTime`) is stored (access token into `e`, refresh into `d`, expiry into `h`).
* If both `d` and `k` are empty the account is unauthorized and the user must log in again.
* After login the first token exchange uses the authorization `code` from the redirect (step 1 above, `u8.d` initially holds it).

### 2.3.2 Scopes requested at login (Mapy app) [code]
`scope` = `r:mapy,r:firmy,rus-login,r:adminfirmy,r:cmp` (from `ahg`) ∪ `r:ucet,rus-login` ∪ `mobileapps`, comma separated, de-duplicated.
The login form also carries header `X-Instance-Id: <install id>` (a per-install identifier `ohg.d`; also sent in the `install_id` redirect parameter when set).

---

## 3. share-position REST service

Client class `t68` (one method per endpoint), request builders in lambda classes `vs7`, `yb`, `b68`, `a68`.
**Base URL: `https://pro.mapy.com`** [VERIFIED LIVE, section 6]. (An earlier guess of `api.mapy.com` was wrong: that host returns 404 for these paths.
The web client uses `PI.requestUrl` = `https://pro.mapy.com` from the inline bootstrap JSON of `https://mapy.com/`, with `credentials: "include"`.)
**No `X-Mapy-Api-Key` is needed** for share-position (calls succeeded without it); that header belongs to other `api.mapy.com` services
(`MapyHttpClient.GetMediaApiKey` already covers those).
The web client also sends `X-Correlation-Id: <uuid>` and `Content-Type: application/json`; the live test needed neither a correlation id nor an API key. All paths below are relative to the base and start with `share-position/`.
JSON via kotlinx.serialization. Errors: JSON with a `detail` field; `"Not authorized"` means re-login.

### 3.0 `deviceId` [code]
Used in `POST login` (virtual user), in `InvitationRequest`, `AcceptMutualSharing`, `TransferSharings`, and (inferred) as the path segment of the position upload.
The app builds it as a **UUID string (8-4-4-4-12, lowercase hex)** from the Android `ANDROID_ID` (16 hex chars parsed as an unsigned 64-bit `j`):
`msb = ((j & 0xFFFF000000000000) >>> 32) | 0x4000`, `lsb = (j & 0x0000FFFFFFFFFFFF) | 0x8000000000000000` (so it looks like a version-4 UUID).
If `ANDROID_ID` is unavailable the app falls back to a locale-derived string (`pv.b()`).
Nothing indicates the server checks how it was produced: for our client generate **one random v4 GUID once and persist it** (it identifies the phone; keep it
stable, because "transfer" and the `device` sharing are bound to it).

### 3.1 Endpoints

| # | Call (t68 method) | Method + path | Body -> response |
|---|---|---|---|
| 1 | `e` virtual user login | `POST login` | `{deviceId, userName:"Anonymous user"}` -> `{sessionId}` |
| 2 | `c` create sharing/invitation | `POST sharings` | `InvitationRequest` -> `InvitationResponse` |
| 3 | `n` **upload position** (one per device, covers several sharings) | `POST sharings/{deviceId}` [inferred: the offline-retry queue `jv` case 22 stores `{user, deviceId, request}`] | `UpdateRequest` (its `sharing` field is a **list of sharingId strings** the position applies to) -> `UpdateLocationResponse{description,result}` |
| 4 | `o` edit sharing | `POST sharings/{a}/{b}` (b is probably the device id) | `UpdateSharingParams{duration, permanentDuration, shareNavigationData}` -> unit |
| 5 | `f` delete/stop sharing | `DELETE sharings/{a}/{b}` | - |
| 6 | `m` unauthorize (revoke) | `POST sharings/{a}/{b}/unauthorize`, header `x-mapy-revoke-token: <revokeToken>` | - (no account auth needed, the token is the credential) |
| 7 | `l` transfer all my sharings to this device | `POST sharings/me/transfer` | `TransferSharings{deviceInfo, deviceName, deviceId, items[{sharingId, deviceId}]}` -> `[TransferSharingResponse{sharingId,status}]` |
| 8 | `j` my invitations | `GET invitations/me` | -> `{items:[InvitationInfo]}` |
| 9 | `a` accept invitation | `POST invitations/{invitationId}` | -> `{subscriptionId, mutual}` (anonymous user allowed, auth plugin creates the virtual user) |
| 10 | `d` accept mutual request | `POST sharings/{id}/mutual` (logged-in account only) | `AcceptMutualSharing{deviceId, deviceName, name, deviceInfo, routeInfo, routeParts, routePartsHash}` -> `InvitationResponse` |
| 11 | `i` all my subscriptions | `GET subscriptions/me` | -> `{items:[SubscriptionInfo], timestamp}` |
| 12 | `h` position updates | `GET subscriptions/me/current?since=<timestamp>` | -> `{items:[PositionUpdate], timestamp}` (polling, pass back the last `timestamp`) |
| 13 | `k` one subscription | `GET subscriptions/{id}` | -> `SubscriptionInfo` |
| 14 | `p` subscription attributes | `POST subscriptions/{id}` | `{showOnMap}` -> unit |
| 15 | `g` remove subscription | `DELETE subscriptions/{id}` | - |

Methods 4, 5 second path segment and the exact request/response classes of 4/5 were not fully traced.
Server-side push (OneSignal / FCM) exists for sharing events; not analysed, polling (12) is enough for a first version.

### 3.2 Models (JSON field names) [code]

```
Position            {lon, lat, accuracy, azimuth}
DeviceInfo          {os?, battery?, authorized?}
RouteInfo           {navigationStart, arrivalTime, totalDistance, remainingDistance, routeIndex, segmentIndex, offTheRoad, destinationReached}
RoutePart           {geometry, poi{id,lat,lon}, routeSettings{criterion}}
InvitationRequest   {deviceId, deviceName, name, sharingType, deviceInfo, routeInfo?, routeParts?, routePartsHash?,
                     flags[], duration?:Int, position?, positionTime?}
InvitationResponse  {invitationId, expires, url, sharingId, revokeToken, invitationValidTill}
UpdateRequest       {route?, routeParts?, routePartsHash?, position, positionTime, deviceInfo, sharing:[sharingId,...]}
                    (route* only filled while a sharing with navigation data is active; "sharing" = the ids this position is for)
UpdateSharingParams {duration?, permanentDuration?, shareNavigationData?}   (used by "edit sharing", call 4)
InvitationInfo      {invitationId, invitationStatus, created, validTill, url, sharing}
SharingInfo         {sharingId, deviceId, deviceName, name, deviceInfo, sharingType, sharingStatus, expires, flags, user, subscribers}
SubscriptionInfo    {subscriptionId, name, sharingType, sharingStatus, user{name,profileUrl,avatarUrl}, position, positionTime,
                     routeInfo, routeParts, deviceName, deviceInfo, deviceId, attributes{showOnMap}}
PositionUpdate      {subscriptionId, sharingStatus, position, positionTime, routeInfo, routeParts, routePartsTime, deviceName, deviceInfo, attributes}
```
Time fields (`positionTime`, `created`, `validTill`, `expires`, `navigationStart`, `arrivalTime`...) are `OffsetDateTime` [code, `n3b`/`m3b`]:
serialised as a **JSON string, ISO-8601 local date-time plus UTC offset**, e.g. `2026-11-17T08:30:00.123+01:00` or `2026-11-17T07:30:00Z`
(fraction optional). When parsing, an offset (`Z`, `+hh:mm` or `-hh:mm`) is **mandatory**; a string without one is rejected.
`duration` is an `Int`, unit unknown (UI offers hours) [unknown].
The Android app also sends route data only when navigation is shared and uses `routePartsHash` so unchanged route geometry is not re-sent.

### 3.3 Anonymous (virtual user) sharing [code]

What it is: a server-side user without a Seznam account.
* The ktor plugin `LocationSharingAnonymousAuth` (`y58`, `z58`) runs for calls that allow it (request attribute `location-sharing-anonymous-auth-create-user`).
* It keeps a `sessionId` in a local DataStore (`wc8`). If none is stored it calls `POST share-position/login` with
  `{deviceId, userName:"Anonymous user"}` and stores the returned `sessionId`.
* Every following request then carries `Auth-Source: mapy` and a **cookie `sds=<sessionId>`** (logged-in users send `ds=<token>` instead).
* If there is no session and creation is not allowed for that call (e.g. accepting a mutual request, which takes a logged-in account), the call fails with an authorization error.
* The sharer controls it with the invitation flag `allow_anonymous`: only then a person without account can open the link,
  accept (`POST invitations/{id}`) and see the position. Navigation sharing is meant to be viewable by "anyone with the link".
  The analytics code also names an `anonymous` outcome for an invitation that could not be accepted without account.
* An anonymous session can also be the uploader (`ed8` is `cd8` Anonymous or `dd8` LoggedIn(Account) in `t68`), so even a phone
  with no Seznam account can share its position through the same endpoints.

Consequence for experiments: **no Seznam account is needed for a first test**: create a virtual user, create a `generic` sharing with
`allow_anonymous`, upload positions, and read them through a second virtual user. This is a good first spike.

---

## 4. Typical flows

**Find phone (`device`)**: logged in, `POST sharings` with `sharingType=device` (flags none) -> remember `sharingId`/`revokeToken`;
then every few seconds `POST sharings/{sharingId}` with `UpdateRequest`. On another device `GET subscriptions/me` lists it (it is the user's own device).
The Android app uploads from a foreground service / WorkManager job (`GenericLocationUploadWorker`, `GenericLocationForegroundService`).

**Share with a person (`generic`)**: `POST sharings` (flags `allow_anonymous` optional, `mutual_sharing` to request the other side) -> `url` to send
(messenger share intent), uploads as above. Recipient: opens the link, app calls `POST invitations/{invitationId}` -> subscription -> `GET subscriptions/me/current?since=`.
If `mutual` was requested the recipient is asked and answers with `POST sharings/{id}/mutual`.

**Stop**: `DELETE sharings/{a}/{b}` or `POST .../unauthorize` with the revoke token.

---

## 6. Live test results (2026-11-17, desktop Python, throw-away account) [VERIFIED]

### 6.1 The login page is a normal web page, not a native form
The Android app does **not** have its own login form and does not post credentials to an API: it opens the authorization URL in a
**Chrome Custom Tab** (`rgg`, `LoginFormRequest(url, headers)`), the Seznam login web app (`login.seznam.cz`, JS) runs there,
and finishes by redirecting to `sznmapy://szn.auth.login/result?code=..&state=..&iss=https://login.seznam.cz`, which Android hands to the app.
A headless client must therefore replay the calls the page's JS makes (cookie jar required, same session for all steps):

1. `GET https://ucet.seznam.cz/api/v1/oauth/auth?...` (section 2.1) -> 302 to `login.seznam.cz/?...&return_url=sznmapy://...` -> 302 -> 200 login page (sets cookies `lps`, `user-flags`, `regbrowserident2`).
   The server accepted the official `client_id`, scopes and the `sznmapy://` redirect URI.
2. `POST https://login.seznam.cz/api/v1/auth/password`, JSON `{"username":"<email>","password":"<pw>"}` -> `{"token":"known_...","status":200,"message":"ok"}`.
   (Other flows exist for 2FA / weak passwords / SMS; not exercised. The JS also sends `browser_id` + `signature` when a remembered-device key is stored.)
3. `POST https://login.seznam.cz/api/v1/session`, JSON `{"token":"<token from 2>","client_id":"<client_id>"}` -> `{"uid":<int>, "secure_invoke":false, "refresh_secure":false, "resident_key_nudge":false, "weak_password":null,...}`.
   From here on the page appends `?uid=<uid>` to every API call.
4. `GET https://login.seznam.cz/api/v1/oauth/grant?client_id=<client_id>&uid=<uid>` -> `{"scopes":[], "client_name":"Mapy.com (Android)", "consent":false, ...}`.
   If `consent` were true a consent screen would be shown; for this client it is false.
5. `POST https://login.seznam.cz/api/v1/oauth/grant?uid=<uid>`, JSON `{"client_id":..., "redirect_uri":"sznmapy://szn.auth.login/result", "code_challenge":"<same as in step 1>", "scope":"<same scope string as step 1>"}` -> `{"authorization_code":"..."}`.
   The page then navigates to `redirect_uri?code=<authorization_code>&state=<state from step 1>&iss=https://login.seznam.cz`.
6. `POST https://ucet.seznam.cz/api/v1/oauth/token` (form, section 2.2) with `grant_type=authorization_code`, the code, `client_id`, `redirect_uri` and the **matching `code_verifier`** ->
   `{"token_type":"bearer","access_token":"...","refresh_token":"...","expires_in":3599,"scopes":["mobileapps"],"account_name":"<email>","oauth_user_id":"<hex>","user_id":<int>}`.
   Server-side PKCE verification works with S256 and no `code_challenge_method` parameter.

The access token lives about **1 hour** (`expires_in` 3599); the app refreshes it as described in 2.3.1. (The refresh path itself was not tested live yet.)

### 6.2 Authentication of share-position calls
`Cookie: ds=<access_token>` is accepted by `https://pro.mapy.com/share-position/...` (HTTP 200 on `subscriptions/me`, `invitations/me`). No `Authorization` header needed.

### 6.3 Calls that worked (all against `https://pro.mapy.com/share-position/`)
| Call | Result observed |
|---|---|
| `GET subscriptions/me` | `{"items":[...],"timestamp":"2026-11-17T09:07:50+00:00"}` |
| `GET invitations/me` | `{"items":[...]}` (each item embeds the `sharing` object, including `sharingId`, `deviceId`, `flags`, `expires`, `user`) |
| `POST sharings` with `sharingType:"device"`, `flags:[]`, `duration:null`, `routeInfo/routeParts/routePartsHash:null`, `position`, `positionTime`, `deviceInfo`, `deviceId`, `deviceName`, `name` | `200 {"invitationId","expires":"3000-11-11T00:00:00+00:00" (= no expiry),"invitationValidTill","url":"https://mapy.com/?share-position=<invitationId>","sharingId","revokeToken"}` |
| `POST sharings/<deviceId>` body `{"route":null,"routeParts":null,"routePartsHash":null,"position":{lon,lat,accuracy,azimuth:null},"positionTime":"2026-11-17T10:08:22+01:00","deviceInfo":{...},"sharing":["<sharingId>"]}` | `200 {"description":"Update position done","result":{"<sharingId>":200}}` (per-sharing status map; confirms deviceId in the path and the list of sharingIds) |

`positionTime` was accepted as `...+01:00`. `azimuth` may be `null`. `name` is a display name (used e.g. for the user).

### 6.4 What a `device` sharing looks like to its owner
After the create + upload above, **the owner's own `GET subscriptions/me` lists it** (the "Find phone" entry):
`{"subscriptionId":"...","name":"<name>","sharingType":"device","sharingStatus":"active","position":{lon,lat,accuracy},"positionTime":"...","user":{"name","profileUrl","avatarUrl","userSource":"rus"},"deviceInfo":{...},"deviceName":"Test PC","deviceId":"...","attributes":{"showOnMap":false}}`.
So the same account (and the Mapy.com web, whose code renders `sharingType=="device"` using `deviceName`) can see the phone's position; no second account or invitation acceptance is needed for "find my phone".
It is also listed in `invitations/me` (as the sharing's invitation).

### 6.5 `generic` and `navigation` sharings (owner side) [VERIFIED]
* **`duration` is in HOURS.** `duration:2` created at 09:19:25Z gave `expires` = 11:19:25Z. `duration:null` for `device` gave `expires` year 3000 (= none).
  `invitationValidTill` for `generic` equalled `expires` here (2 h), i.e. the invitation lives as long as the sharing.
* **`allow_anonymous` is rejected for `generic`**: `422 {"detail":[{"loc":["body","__root__"],"msg":"Generic sharing cant have \"allow_anonymous\" flag"}]}`.
  Anonymous (link-only) viewing therefore belongs to **`navigation`** sharings. A `navigation` sharing with `flags:["allow_anonymous"]`, `duration:null`,
  `routeInfo/routeParts/routePartsHash:null` was accepted: default `expires` = +12 h, `invitationValidTill` = +48 h.
* Validation errors are FastAPI style: HTTP 422 with `{"detail":[{"loc":[...],"msg":...,"type":...}]}`.
* **One position upload serves several sharings:** `POST sharings/<deviceId>` with `sharing:["<id1>","<id2>"]` returned `{"result":{"<id1>":200,"<id2>":200}}`
  (a `device` sharing and a `generic` one updated by a single request).
* A `generic` sharing needs a **real second Seznam account** to accept it (the owner cannot accept their own invitation), so accepting was not tested.
  Anonymous acceptance (`POST login` -> `sessionId`, then `POST invitations/<id>` with `Cookie: sds=<sessionId>` + `Auth-Source: mapy`) is the only route without a second account and
  only works for `navigation` + `allow_anonymous`; it was deliberately NOT run (the account owner declined anonymous users).

### 6.6 Not yet tested live
Refresh of an expired access token; accepting an invitation (`POST invitations/{id}`) from a second account or anonymously; mutual sharing;
`GET subscriptions/me/current?since=`; stopping a sharing (`DELETE sharings/{a}/{b}` vs `.../unauthorize`); 2FA accounts.

---

## 5. Open questions / next steps (superseded by 6 where noted)

1. Locate the source of `X-MAPY-API-KEY` and confirm the real base host (also check whether `share-position` is on `mapy.com` rather than `api.mapy.com`).
2. (done, see 2.3.1) `ds` = access token. Not yet verified live.
3. (done for the verifier, see 2.2) Still open: whether a non-Android host can use the `client_id` with the `sznmapy://` redirect.
4. Resolve the second path segment of methods 4 and 5, units of `duration`, the time format.
5. First live spike with a throw-away setup: `POST login` -> `POST sharings` (`generic`, `allow_anonymous`) -> `POST sharings/{id}` -> second virtual user accepts -> `GET subscriptions/me/current`.
   This needs no Seznam login and no traffic capture; failures will also reveal the missing headers (API key).
6. WP8.1 notes: background position upload needs a background task (the app has 2 cores and tight memory); TLS to `api.mapy.com` / `ucet.seznam.cz`
   should work (only `vectmap.mapy.cz` needs the built-in TLS), but check. `WebAuthenticationBroker` for the login page.

Terms of service: this is an unofficial client of Seznam's service. Use throw-away accounts only, keep the request rate low, do not publish the
client id / key beyond what ships in the official app.
