# Mapy.com reviews ("hodnocení") and photo upload: protocol and pipeline

Written 2026-11-18. Goal: a 1:1 replica of how Mapy.com (web and Android app) rates places, sends text + stars and uploads review photos.
Sources and how far each can be trusted:

* **[web]** the web client `userweb.2.85.7.js` (readable JS, 4.3 MB, saved in the session scratchpad): exact URLs, JSON bodies, validation rules, UI flow.
* **[android]** jadx output of `cz.seznam.mapy` 26.11.0 (Java layer only: data classes, the submit coroutine `owd`, enums, strings) and the strings of the native library `libsznmap.so`
  (23 MB; all HTTP lives in C++, the Java side only wraps `ReviewProvider` / `PoiImageProvider` through JNI).
* **[live]** calls made with the test account's OAuth access token (cookie `ds=<token>`) against `https://pro.mapy.com`. Only reads and requests that the server rejects
  (nothing was created, no review and no photo was posted).
* **[unknown]** not found / not testable yet (listed in section 8).

Base URL of everything below: `https://pro.mapy.com` (the web calls it `PI.requestUrl`; the web page itself also reaches the same service as `https://mapy.com/api/...`).

## 1. Concepts

* A **review** belongs to one place (`source` + `poi_id`, e.g. `firm` + `13315474`; `source` is the same id type as in the `detail` call: `firm`, `base`, `coor`...) and to one user.
  One user has **at most one review per place**: the create call is an upsert (create and edit use the same POST), the current one is `own_review` in the list response / `myReview` in the detail.
* **Rating** is an integer **0..100** on the wire, stars * 20: `percent = floor(stars / 5 * 100)` (web `aO`), stars come in half steps (UI index 1..10, `percent = index * 10`).
  The server rejects less than **20** (`422 ensure this value is greater than or equal to 20` [live]), so the minimum is one star. Android keeps a double 0..5 (`RatingStars.a()` clamps `fraction * 5` to 0..5).
* **Structured rating** (aspects of the place, only for places that have an attribute list): list of `{key, value}`; `value` = **100** (thumbs up / positive), **0** (thumbs down / negative) or **null** (not answered).
  The attribute list (key, name, label) comes from the place's review data: `structured_rating` in the `GET .../review/poi/...` response (empty `[]` for the sample store [live], so many places have none)
  and `target_stars`. Android: `PoiReviewStructuredRating{rows[{key,name,label,ratingValue Undefined|Positive|Negative}], targetStars}` and `computeHintedStars(...)`
  (a star suggestion computed from the answers). If the place has attributes the "quick star" tap does not post straight away but opens the structured page first.
* **Text** optional, web limit **2500** characters (`maxLength` of the dialog), a bare star rating is a valid review (many reviews have `text:""`).
* **Photos** optional, attached as `media_ids` (numbers) after they were uploaded separately (section 4).
* **Moderation / states**: review `state` `ok` | rejected (with `rejectReason`); photo `status` `approved` | waiting for approval | rejected | uploading (Android strings "Waiting for approval",
  "Rejected", "Uploading", "Upload pending"). The UI says "Seznam.cz does not moderate reviews" but photos are checked against the terms and can be rejected after the fact (e-mail to the author).
* **review_source** (who wrote it): web sends `mapy-web` (also `firmy`, `fulltext`, `sluzby` depending on the embedding service), the Android app reports `mapy-aplikace`
  (Android enum `ReviewSource`: MapyApp 0, MapyWeb 1, Vyhledavani 2, Firmy 3, Zbozi 4, Unspecified 5). Review `type`: `firm` | `generic`.
* **Owner rule**: the owner of a business (`rus_admin`) cannot review it (UI: "You cannot submit a review because you are the owner of this business") and cannot report reviews.
* **Visit based suggestions** (Android): a worker (`ReviewSuggestionWorker`) posts notifications "How did you like it here?" with actions Rate / Later / "I don't know this place" and, after a year,
  "Have you visited X again? Would you still give it N stars?" (`update_request`); backend `review-request/...`, `reviewsuggestion` provider. Not needed for a first replica.

## 2. Endpoints (all `Cookie: ds=<access token>`, JSON, `X-Correlation-Id` optional)

| Purpose | Request | Notes |
|---|---|---|
| Reviews of a place | `GET /reviews/v1/review/poi/{source}/{id}?offset=0&limit=10&lang=cs&bestReviewsOnly=false&filterByLang=false&forceTranslation=true[&order=relevance]` | **[live] 200**. Body: `total, caption, review_weight, review_rating (0..100), review_rating_stars, review_rating_caption, badge, use_rating, use_total, review_tier, review_tier_threshold, type, structured_rating[], target_stars, reviews_sorting_selection, reviews[], own_review`. Review item: `id, type, updated, state, rejectReason, lang, rating, weight, text, native, positives, negatives, review_source, actual, update_request, enableEdit, structured_rating[], likes{id:"review.firm.<id>",count,rawCount,voted}, reply, gallery[], topped, user{name,image_url,public_id,review_count,verified,hasPremium,isFanda,bank_id}`. Android order enum: relevance 0, date asc 1, date desc 2, percentage asc 3, percentage desc 4. |
| Reviews of a user | `GET /reviews/v1/review/user/{publicId}?offset&limit&order=latest&lang&state=all|rejected&forceTranslation=true` | **[live] 203** (sic). Body `total, reviews[], totals{all,rejected,ok}, user{...}`. |
| **Create / update my review** | `POST /reviews/v1/review?lang=cs` | body `{"source":"firm","poi_id":13315474,"rating":80,"review_source":"mapy-web","text":"","structured_rating":[{"key":"..","value":100}],"media_ids":[123],"market_offer_id":0}`. **[live]** with `{}` -> `422` listing `source`, `poi_id`, `rating` as required; `rating<20` -> 422. Response `{review:{...my review incl. id, state, gallery}, ...aggregate fields}` (web splits `review` off as `myReview`). Same call is used for the first star tap and for every later edit (upsert). |
| Delete my review | `DELETE /reviews/v1/review/{id}?lang=cs` | body `{}` or `{"reason":"..","text":".."}`; Android archive reasons: 1 outdated, 2 not public, 3 not related, 4 other (text needed, min characters shown in UI), 5 rejected. |
| Owner reply | `POST /reviews/v1/review/{id}/reply?lang=cs` `{text, review_source}` | business owners only. |
| Report a review | `PUT /reviews/v1/review/{id}/report?lang=cs` `{reason, text}` | Android report reasons: 0 inappropriate, 1 not related, 2 conflict of interest, 3 personal data, 4 other, 6 advertising, 7 bad photo quality, 8 bad photo content. |
| Other places at the same spot | `GET /reviews/v1/review/locality/{source}/{id}?lang=cs&forceTranslation=false` | "Review places at this location" alternatives (also the thank-you page). |
| Quick yes/no questions after a review ("stickers") | `POST /reviews/v1/review/poi/{source}/{id}/answer` `{question_id, question_type, answer_id: "yes"|"no"|"dont_know"}` | optional; header `X-Mapy-Api-Key` when an api key is configured. |
| Like a review (or photo) | `POST /likeit/v1/likes/like` `{id:"review.firm.<reviewId>", value:true|false, origin:"mapy-web"}` | id comes from `likes.id`. |
| Review request notifications | `PUT /review-request/notification/{id}` `{state}`; `GET/PUT /events/v1/event...` | the "rate the places you visited" feature (web notification centre). |

The same service answers the Android app's queue: native strings `/reviews/v1/` + `review/poi/`, `review/locality/`, `/review-request/review/`.

## 3. How the web UI drives it (the flow to copy)

1. **Stars tap** on the place card (or the stars in the detail): login first if needed, then `GET` the place's review data. If the user is the owner or already has a review: stop / open edit.
   If the place has `structured_rating` attributes: open the structured page (below). Otherwise **immediately `POST /reviews/v1/review`** with the rating only (`text:""`, `media_ids:[]`, `structured_rating:[]`)
   and show "thank you, add a review and photos" (`rating_add_comment_and_photos_will_help_others`).
2. **Structured page** (only with attributes): per attribute two buttons (positive 100 / negative 0, tap again = unset -> `null`), stars are preselected (hinted from the answers), "Continue" -> `POST` with `rating` + `structured_rating`.
3. **Text + photos page**: text area (2500), photo picker (section 4), consent line ("By sharing your contribution you consent to the terms..."). "Save" -> second `POST` (same body shape, now with `text` and `media_ids`),
   the response carries the review `id` and its `gallery`. Nothing to add -> just the thank-you page.
4. **Thank-you**, optionally the sticker questions (`answer` calls) and the "review places at this location" list.
5. **Edit page** shows stars, structured items, text and the existing photos (`gallery` items become `{mediaId, src: urls.default with {width}/{height} = 80, status}`); saving = the same POST with the full desired
   `media_ids` list (photos not in the list are removed), delete = `DELETE`.
6. Error text on any failed POST: "The review could not be saved" (`putReviewError`); request timeout 30 s.

Android differs in transport only: one screen flow (stars -> structured -> text/photos -> save), everything is queued (section 5) so it works offline.

## 4. Photo pipeline

### 4.1 Web (readable, exact)
1. User picks files (`<input accept="image/png, image/jpeg">`, multiple). Client checks per file (`az`): MIME in `image/jpeg`, `image/pjpeg`, `image/png`; the image must **decode** (`<img>` load) and be at least
   **800 x 600** pixels (`minWidth`/`minHeight`, natural size, either orientation is not swapped: 600x800 fails); at most **20** photos (`count`); **no two files with the same file name**.
   Errors map to texts: wrong type, too small, too many, duplicate, upload failed.
2. A 100 px preview is drawn on a canvas locally (only for the UI).
3. **No resizing and no recompression on the client.** The original `File` is sent as the raw request body, **right away** when selected (not on "Save"), one XHR per photo in parallel,
   with an upload progress bar: **`PUT {base}/mediarpc/v1/reviews`**, `withCredentials`, body = file bytes, response JSON `{"mediaId": <number>}`.
   A failed upload removes the item and reports "upload".
4. On "Save" the successful `mediaId`s go to the review POST as `media_ids`. Photos that are still uploading block the save button (`photoLoading`).
5. Server side: the photo is stored once, shown through the CDN with size templates (`urls.default` = `https://d..-a.sdn.cz/....jpeg?fl=res,{width},{height},1`; see POI-DETAIL-PROTOCOL.md: the resize backend only
   serves a few cached sizes, the bare URL always returns the original). The server may reject / hold the photo for approval (`status`), the author sees it in "My Maps > Photos" with the states above.
6. Other upload routes of the web (other features, same media service): `POST /mediarpc/v1/media/reserve[?no_size_check=1]` raw body -> `{mediaId}` (the "new type", used by place photos / error reports;
   `no_size_check` is used for opening-hours photos, which proves the server checks the size itself), `PUT /mediarpc/v1/upload` raw body -> `{photoId}` (old type), `POST /mediarpc/v1/upload` JSON `{photos:[...]}`.
   Photo ids with a source: native strings say a photo id must have source `foto` or `ffoto`.

### 4.2 Android
* The photo comes from the system picker or the camera (`SelectedPhoto.Gallery|Camera`, camera files are deleted after the batch is finished). Settings has "Only upload photos over Wi-Fi".
* Conversion to bytes (`w0c.a(uri)`): if the MIME extension is **jpg/jpeg the file bytes are passed through untouched** (no resize, no recompress, EXIF kept); **everything else (png, heic, webp...)
  is decoded and re-encoded as JPEG quality 100 at full resolution**. There is **no downscale in the Java layer**, and no size limit check there either. The result is `EncodedImageData(type Jpeg=1, bytes, length)`.
* Submit sequence (coroutine `owd`, recovered with jadx fallback mode):
  1. `ReviewProvider.createFirmReviewBatch(account, poi, stars(double 0..5), text, existingPhotos, PoiReviewStructuredRating, boolean flag, statsJson)` -> `OfflineBatchToken`
     (`statsJson` is `RatingStatsParams` serialised with kotlinx JSON: analytics only: source poi type, type id, "is firm twin"...).
  2. for every photo `ReviewProvider.addFirmReviewImage(token, EncodedImageData)`.
  3. `ReviewProvider.finishFirmReviewBatch(token)`.
  4. On failure the app writes the error to Crashlytics and shows a notification "review could not be saved".
* Native layer (not decompilable here): a persistent **offline request queue** (`offline_requests.sqlite`, table `url_requests`: `request_id, account_hash, create_time, due_time, attempts, max_attempts, source, extra_id, data, batch_id, parent_id, state, request_order`)
  with retries and Wi-Fi-only handling; the review request is the parent, each image a child (`missing parent request or different parent batch id`). The image child goes to
  **`/mediarpc/v1/review-image-data`** (probe [live]: that path exists on `pro.mapy.com` and answers an FRPC-style fault `status 400 "xml parsing error"` to a non-XML body, i.e. it is an RPC style endpoint, not the raw `PUT /mediarpc/v1/reviews` of the web).
  Whether the native code resizes/re-encodes before sending is **[unknown]** (no Java-side processing at all, so the server must cope with originals up to full camera size).
  Related native request names: `ReviewProvider_UploadReviewImage`, `PoiImageProvider_UploadImage / DeleteImage / ReportImage`, `PoiFeedback_*AddImage` (`/feedback-image-data`), `unpackReviewImageRequest`.

### 4.3 Server side processing (what can be said)
No compression/resize is done on the client by either client. The service takes the original, stores it, derives the CDN renditions through URL templates and runs moderation. Upload size limits other than the
800x600 client minimum were **not found** in the client code; `no_size_check=1` exists server-side.

## 5. Authentication of the photo service (SOLVED: same token as the rest)
**Correction of an earlier wrong conclusion.** The first probes got `403 {"statusMessage":"<Forbidden> Author is not logged in."}` from `/mediarpc/v1/...` and this document first blamed a missing credential. The real cause was an **expired access token** (1 h lifetime; the probe script reused a stale `tokens.json`). With a fresh token `ds=<OAuth access token>` is enough [live]: `PUT /mediarpc/v1/reviews` and `POST /mediarpc/v1/media/reserve` both answered 200 `{"mediaId": N}`, with and without the extra items below. The 403 text is simply what the service says for any invalid session.

What the Android app sends (disassembly of `libsznmap.so`, `MapApp::Account::CHttpAuthorizer::authorizeClient`, applied to every authorised request incl. the review image upload):
* header `Cookie: sid=<statistics session id>; ds=<OAuth access token>;`
* header `Auth-Source: mapy`
* `sid` is NOT an account token: it comes from the SznStats `SIDProvider` (`POST https://h.seznam.cz/app/sid`, form `gsid_cookie=<previous sid>`, JSON `{"sid": ...}`), a device analytics id kept in SharedPreferences.
* `ds` = `getAccessToken(userId)` from the Seznam auth SDK, the same OAuth access token the share-position and reviews APIs use.
Live test: omitting `Auth-Source` and `sid` still works, so a phone client needs only `Cookie: ds=<token>` (adding `Auth-Source: mapy` is harmless and mirrors Android).

**Side effect of that test:** 6 one-byte junk uploads (`mediaId` 23933651..23933656, body `x`, not an image) were accepted by the media service. They are not attached to any review or place, so they are not public; there is no known delete call for an unattached `mediaId`. Do not repeat probes with the upload endpoints.

## 6. What a replica needs (phone app)
* Account: already done (Seznam sign-in, token store). Reviews part works with the same token.
* Read side: reuse `GET .../review/poi/...` (already used for the place page), add `own_review`, `structured_rating`, `target_stars`.
* Write side: stars -> `POST /reviews/v1/review` (rating = stars*20, half stars allowed, min 20); text page (2500 chars); structured page when `structured_rating` is non-empty; edit/delete; like.
* Photos: WP8.1 `FileOpenPicker` (continuation, `PickMultipleFilesAndContinue`) + camera capture; client checks as the web (jpeg/png, >= 800x600, <= 20, unique names), send the file stream untouched
  (`HttpStreamContent`, no full copy in memory: the 1020 has 41 MP originals), upload immediately, show progress, keep `mediaId`s, attach on save. Optional: Wi-Fi only switch and an offline queue like the Android app.
* The media service accepts the same `ds=<access token>` cookie (section 5), so photos need no extra credential.

## 7. Verified live today
`GET /reviews/v1/review/user/{id}` 203; `GET /reviews/v1/review/poi/firm/13315474` 200 with the structure in section 2; `POST /reviews/v1/review` with `{}` and with `rating: 0` -> 422 with the field list above;
`PUT /mediarpc/v1/reviews` and `POST /mediarpc/v1/media/reserve` -> 200 `{mediaId}` with a fresh `ds` token (403 only with an expired one); `POST /mediarpc/v1/review-image-data` -> FRPC fault "xml parsing error" (endpoint exists).
No review or photo was created (but 6 orphan junk media ids exist, see section 5).

## 8. Open questions (next steps)
1. **Capture a HAR** from mapy.com (web) while the test account posts a star rating, a review with text and one real photo to a throw-away place: shows the response bodies
   (`review` object, `gallery`, photo `status`) and whether the server accepts a given size. (Posting content is public: needs the owner's go-ahead and a place to post on.)
2. (solved, section 5) The media service accepts the `ds` cookie.
3. FRPC signature of `/mediarpc/v1/review-image-data` (method name, arguments: batch id? review id? bytes?). Needs a capture of the Android app (not possible without root) or disassembly of `libsznmap.so`.
4. Does the native code downscale before upload? Server side size/pixel limits and file size limits.
5. Photo `status` values and the moderation latency; whether photos can be attached to an existing review later (edit: send the new full `media_ids` list, expected).
6. Review text min length (none found for new reviews; only the archive reason has a minimum character count), profanity / duplicate checks (server side, would appear as 4xx).
7. `structured_rating` attribute lists: which place categories have them (hotels, restaurants...), the exact key names.

## 9. END-TO-END VERIFIED LIVE (2026-11-18)
With the owner's go-ahead: `PUT /mediarpc/v1/reviews` (raw 3 MB JPEG 4096x3072, `Content-Type: image/jpeg`, `Cookie: ds=<token>`) -> `{"mediaId":23933659}`, then
`POST /reviews/v1/review?lang=cs` `{"source":"pubt","poi_id":15211349,"rating":100,"review_source":"mapy-web","text":"nadraži","structured_rating":[],"media_ids":[23933659]}` -> 200,
review id 5002535504, `state:"waiting"`, `gallery[0].status:"pending"`, `size:[4096,3072]`. The owner confirmed on mapy.com that the review **and the photo are shown immediately** (even while "waiting"/"pending"; a clock icon marks it as unapproved).
Notes: the same `source` strings as place detail work (here `pubt` = public transport stop; `GET .../review/poi/{source}/{id}` answers 200 for any source but only the right one has data; `firm` 404);
server guesses the review language itself (`lang:"hr"` for a Czech word without diacritics); the full-resolution original is accepted (no client resize needed); the review was deleted manually by the owner.

## 10. "My reviews" and "My photos" (Moje Mapy > Hodnocení / Fotografie)
Web entry points: `?moje-mapy&cat=reviews`, `?moje-mapy&cat=fotografie` (internally rewritten to the photo gallery `source=author&id=<userPublicId>`); public profile of any user `?up=<userPublicId>&upc=reviews`, another user's photos `?moje-mapy&cat=fotografie&mid=<userPublicId>`.
`userPublicId` is the id of the form `01-14343971540903632912` (from the mymaps dashboard / `user-info`). The reviews API returns a second, different `user.public_id` hash, but the `01-...` id is accepted by `/reviews/v1/review/user/`.
The "Moje Mapy" front page renders from the dashboard call below; the two tiles show a count and open a list.

### 10.1 Dashboard (the "Moje Mapy" front page) [live 200, `ds` cookie]
`GET https://pro.mapy.com/mymaps/v1/dashboard/{userPublicId}` (`Accept: application/json`, `X-Correlation-Id`, cookie) ->
`{"data":{"reviews_proposal":{"proposalCount","newProposalCount"},"saved_entities":{"placesCount","routesCount","last":[]},"saved_reviews":{"reviewsCount","reviewCounts":{"all","ok","rejected"},"last":[...]},"saved_tracks":{"tracksCount","tracksLength","last":[]},"uploaded_photos":{"owner":true,"totalCount","totalVisits","totalLikes","last":[]},"user":{"authorId","userName","userPublicId","bankId"}}}`.
`reviews_proposal` = places the app suggests to review (`newProposalCount` = badge). `saved_reviews.last[]` items carry `id` + `description` (title) and link to `?moje-mapy&cat=reviews&mid=<id>`.
Related [live 200]: `GET /mymaps/v1/profile/{id}/icon` -> `{"data":{"privateUrl": avatar}}`; `GET /user-info/users/me` -> `{"user":{"id","progressBoundary","totalPhotos","totalReviews",...}}`; `GET /user-info/users/{id}` -> `{"user":{userPublicId, premium, isFanda}}`.

### 10.2 My reviews
* List: `GET /reviews/v1/review/user/{userPublicId}?offset=0&limit=10&order=latest&lang=cs&state=all|rejected&forceTranslation=true` [live 200]. Response `{total, reviews[], totals:{all, ok, rejected}, user:{name, image_url, public_id, review_count, ...}}`.
  `state=rejected` is the "rejected" filter (the web shows `rejectReason` and, when `enableEdit`, an "Edit" button; `totals` gives the tab counters). Android uses the same list: `ReviewProvider.listUserReviews(account, publicId, order(EUserReviewOrder), boolean onlyRejected, offset, limit)`.
* Each item = the review object of section 2 plus the place it belongs to: `id`, `state` (`new | waiting | ok | rejected | manual | deleted | hidden`; Android enum NEW 1, MANUAL 2, OK 3, REJECTED 4, DELETED 5, HIDDEN 6, WAITING 7), `rejectReason`, `enableEdit`, `rating`, `text`, `structured_rating`, `gallery[]` (photos with `status` `pending | approved | rejected`; Android `NoPhoto 0, Pending 1, Approved 2, Rejected 3`), `likes`, `reply`.
* Edit: the same upsert `POST /reviews/v1/review` (section 3), allowed while `enableEdit` is true; for one place the own review comes with `GET /reviews/v1/review/poi/{source}/{id}` (Android `getMyReview(account, poiId, ...)`).
* Delete: `DELETE /reviews/v1/review/{reviewId}?lang=cs`, body `{}` (reason 0) or `{"reason":"...","text":"..."}` (Android `dispatchArchiveReview`: reason enum + free text). The web drops the review from its cache at once.
* Report someone else's review: `PUT /reviews/v1/review/{id}/report` `{reason, text}`.
* The Android offline queue (`getFirmRatingRequestsByUser`, `PoiReviewRequestData`, `PoiReviewRequestPhoto`) lists reviews still waiting in the local send queue.

### 10.3 My photos
* List: **GraphQL** `POST https://pro.mapy.com/mediaagg/gql` (`Content-Type: application/json`, cookie `ds`), body `{"query": "..."}` [live 200]:
  ```
  { gallery: getAuthorGallery(userPublicId: "01-...", sort: createDate, limit: 100, offset: 0) {
      id source name width height userPublicId mark { lat lon } urls { url urlType } date likes { id count voted }
      viewCount language approved wikimedia status isMirrored }
    author: getAuthor(userPublicId: "01-...") { name userSource userPublicId bankId avatarUrl hasPremium isFanda mediaCount viewCount likeSum } }
  ```
  Page size 100 (`offset = page * 100`); `sort` values: `createDate` (default for my own photos), `takeDate`, `viewCount`, `likeCount`, `beauty`. `approved` is meaningful for the owner.
  `urls[0]` = original, `urls[1]` = 400 px variant (sdn.cz template `?fl=res,{w},{h},1`); `mark{lat,lon}` = photo position; `author.galleryBbox` (when present) = map extent.
  A place gallery uses the same endpoint with `getGallery(entitySource: "...", entityId: N, limit, offset, wikimedia: true)`. Counters only: `getAuthor { mediaCount viewCount likeSum }`.
  On the test account (0 photos) the call returns `{"data":{"gallery":[],"author":{"name":"Tobiki ","userSource":"rus",...,"mediaCount":0,"viewCount":0,"likeSum":0}}}`.
* Photo detail: `GET /gateway/szn/v1/media/{mediaId}?lang=cs&segments=author&segments=author_premium&segments=entity&segments=review&segments=exif` (header `X-Mapy-Api-Key`, cookie) -> photo with author, the place (`entity`), the review it belongs to, EXIF.
* Delete a photo: **FRPC** `POST https://pro.mapy.com/mediarpc/`, method `media.del`, args `[mediaId]` (+ `"firm"` as 2nd arg for a firm photo; **verified live, section 12**); Android `PoiImageProvider.dispatchDeleteImage(account, photoId)` (offline queued, `getDeleteRequestsByUser`).
* Upload for a place (not in a review): raw `POST /mediarpc/v1/media/reserve` -> `{mediaId}` plus the metadata step (web `image-uploader`: place, coords, title; Android `dispatchPoiImageUpload(account, str, poiId, str, location, EncodedImageData)`); pending uploads: `getUploadRequestsByUser`.
* Report an image: `dispatchGalleryImageReport` / `/bugreporter` feedback (enum `GalleryImageReportType`).

### 10.4 What a phone replica needs
Moje Mapy > Hodnocení: dashboard counters (`saved_reviews`, `reviews_proposal`) + paged `review/user/{id}` with All / Rejected tabs (counters from `totals`); rows with place name, stars, text, photo thumbnails with status badge; tap = open the place; menu = edit (upsert) / delete.
Moje Mapy > Fotografie: dashboard `uploaded_photos` counters + paged `getAuthorGallery` (100 per page, sort), thumbnail grid (`urls[1]`) with status badge, tap = full photo + place, menu = delete (`media.del`; needs an FRPC writer, the inverse of our FRPC reader).
Not verified live (the test account has no content now): row shapes with real data, the `media.del` call, `DELETE review` body variants, the shape of `reviews_proposal` items.

## 11. Live lifecycle test (2026-11-18, owner-approved): review + photo -> My reviews / My photos -> delete
Sequence on place `pubt/15211349`: raw `PUT /mediarpc/v1/reviews` (3 MB JPEG) -> `{mediaId}`; `POST /reviews/v1/review` with `media_ids` -> 200, review `state:"waiting"`, `gallery[0].status:"pending"`.
* **My reviews** `GET /reviews/v1/review/user/{id}` showed it at once (2 s later): `total 1`, `totals {all 1, ok 1, rejected 0}` (a `waiting` review counts as `ok`), `enableEdit:true`, `actual:true`, and the item carries the place (`description` = full poi description with `source`, `id`, `title`, `typeName`, `address`, `media`; plus `detail_poi` and `review_poi` = `{source, id}`), the photo with `status:"pending"`, `size`, `takeDate`, `urls.default` template.
* **Dashboard** `/mymaps/v1/dashboard/{id}`: `saved_reviews.reviewsCount 1` (+`reviewCounts`, `last[]` with the same review object, `detailPoi`).
* **My photos** (`getAuthorGallery`, any sort, also 5 s later): **empty**, `mediaCount 0`, dashboard `uploaded_photos.totalCount 0`. A photo attached to a review (pending) does NOT appear in the author gallery; this list is for place photos uploaded on their own (section 10.3), and review photos are shown only inside the review. (Not tested: after the review photo is approved it may be listed.)
* The place page `GET /reviews/v1/review/poi/pubt/15211349` returned `own_review` while the review existed (total 15).
* **Delete** `DELETE /reviews/v1/review/{id}?lang=cs` with body `{}` -> 200 with the updated aggregate (`total 14`, `user.review_count 0`, rating fields). Afterwards: my reviews `total 0`, `totals` all 0, the place list (total 14) no longer contains it, dashboard counters 0.
* **Photo after the review delete (corrected):** the media RECORD is deleted together with the review. `GET https://mapy.com/api/gateway/szn/v1/media/23933668` (header `X-Mapy-Api-Key` + `Origin: https://mapy.com`) -> `404 {"detail":"Media not found."}`; the same for the photo deleted by hand on the web (23933659) and for the junk 1-byte uploads; a control with an existing photo id -> 200. So the server cascades the delete. Only the stored file stays reachable for a while: `https://d34-a.sdn.cz/.../eb1f.jpeg` still answers 200 with the 3,028,284 byte original (also with a random query string; headers `X-Timestamp`/`X-Trans-Id` = OpenStack Swift object store, `Cache-Control: public, max-age=94141` = ~26 h), i.e. the CDN/object layer is purged lazily; only the CDN hostname is reachable, the media API no longer knows the id.
* **Android behaviour:** deleting a review calls only `ReviewProvider.dispatchArchiveReview(account, poiId, reviewId[, reason enum], statsJson)` (classes `f00` generic / `d00` firm); on success it emits the review id and refreshes the list. There is NO separate photo delete there: `PoiImageProvider.dispatchDeleteImage` is used only by the photo gallery's own delete action (`ak0`). So no client-side cascade is needed; the server does it.
Leftovers from the tests: only the stored image files may still be served by the CDN for a while (the media records are gone).

## 12. media.del verified, phone implementation (2026-11-18)
**`media.del` [live]:** `POST https://pro.mapy.com/mediarpc/`, `Content-Type`/`Accept: application/x-frpc`, `Cookie: ds=<token>`, body = FRPC call `media.del(<mediaId int>)` (our `FrpcWriter.BuildCall("media.del", [id])`) -> FRPC response struct
`{status: 200, statusMessage: "OK", mediaserver: "new", version: ...}`; an unknown id -> `{status: 404, statusMessage: "Media not found."}`. The call is idempotent for ids that existed (a second delete still answers 200). The optional second argument `"firm"` also answers 200.
It deleted the 6 unattached junk uploads of section 5 (23933651..56) and the cascade-deleted 23933668, so no test leftovers remain on the account.
**Implemented in the app (builds, packages; NOT yet device-tested):**
* `Reviews/ReviewsApi.cs` - all calls above (dashboard `mymaps/v1/dashboard/me` also yields the `01-...` public id, so no hard-coded id), upload, upsert, delete, my reviews, my photos (GraphQL), `media.del`.
* `Pages/ReviewEditPage` (stars, text, photos; edit / delete of an existing review through `own_review`), button "Ohodnotit" in the PlacePage app bar.
* `Pages/MyContributionsPage` (Moje Mapy > Hodnocení a fotografie): reviews with All / Rejected filter, paging, edit, delete, open place; photos grid with delete.
* WP8.1 has no in-process file picker: `FileOpenPicker.PickMultipleFilesAndContinue` leaves the app and returns through `App.OnActivated` (`FileOpenPickerContinuationEventArgs`), possibly into a fresh process, so the editor persists a draft (`Reviews/ReviewDraft.cs`, LocalSettings + private copies in LocalFoldereview_tmp).
* Unverified assumptions: the id key of a gallery item in a review (`mediaId` / `media_id` / `id` are all tried; if none is readable the photos of an existing review are left untouched and "add photos" is disabled), and the exact `urls.default` placeholder names (`{width}`/`{height}`; a fallback builds `?fl=res,400,400,1`).
