using System;
using System.Collections.Generic;
using System.Globalization;

namespace MapRender.Poi {
    /// <summary>One entry of PoiDetail.Facts. Most facts are plain text (a firm's
    /// keyval_tags[].text, or a base POI's keyval[] when its value is itself a string) - Url is
    /// only set for a keyval[] entry whose value is a nested struct that ALSO carries a link
    /// (confirmed on a real device: a monument's "Připomíná" fact points at a Wikipedia-backed
    /// entity, rendered as a green link in mapy.cz's own UI). Best-effort extraction (the exact
    /// wire shape of that nested struct hasn't been captured directly, only observed indirectly
    /// via the bug it caused - see PoiDetail.ExtractFactUrl's own doc comment) - Url is simply
    /// null when nothing recognizable is found, same graceful-miss contract as everywhere else.</summary>
    public sealed class PoiFact {
        public string Text;
        public string Url;
    }

    /// <summary>One weekday's opening hours - PoiDetail.OpeningWeek.</summary>
    public sealed class PoiOpeningDay {
        /// <summary>ISO weekday: 1=Monday .. 7=Sunday.</summary>
        public int Weekday;
        public bool Closed;
        /// <summary>Already-formatted "HH:mm–HH:mm" ranges, one per interval - more than one
        /// means a split schedule (e.g. a lunch-break gap). Empty when Closed.</summary>
        public List<string> Intervals = new List<string>();
    }

    /// <summary>
    /// One decoded /poiagg "detail" response's "poi" struct - the place-detail panel's data.
    /// Field presence differs by Source ("base" vs "firm") per the real captures documented in
    /// br4-research/poidata/POI-DETAIL-PROTOCOL.md; every field below defaults to a graceful
    /// empty/zero value when absent rather than throwing, same convention as PoiMarker.FromFrpc.
    /// </summary>
    public sealed class PoiDetail {
        public string Source;
        public long Id;
        public long TypeId;
        public string TypeName;
        public string Title;
        public double Lat;
        public double Lon;

        public string Description;

        /// <summary>Formatted from extend.address's separate street/house_num/zip/city/country
        /// fields (which fields exist depends on Source - a "firm" has house_num/zip, a "base"
        /// point POI usually doesn't) - joined into one display line rather than exposing the
        /// raw parts, since nothing in this app needs them separately yet.</summary>
        public string AddressText;

        public bool HasPhone;
        public string PhoneCountryCode;
        public string PhoneNumber;

        public bool HasEmail;
        public string Email;

        public bool HasWeb;
        public string WebUrl;

        public bool HasOpening;
        /// <summary>"Otevřeno"/"Zavřeno" - opening.actualStateCaption.</summary>
        public string OpeningStateCaption;
        /// <summary>A short freeform hint like "otevírá zítra od 7" - opening.actual. Empty when
        /// the place is currently open (nothing more useful to say).</summary>
        public string OpeningActualText;
        /// <summary>The full weekly schedule - extend.opening.seasons[0].days (a struct keyed
        /// "1".."7", ISO weekday - confirmed against a real capture: key "1" carried a Monday's
        /// own date). Only the FIRST season is used; a real capture with more than one entry
        /// (e.g. distinct summer/winter hours) hasn't been seen yet to confirm how to pick
        /// between them - see FromFrpc's own comment at the parse site. Empty when the place has
        /// no structured schedule at all (HasOpening can still be true from just the summary
        /// state/text).</summary>
        public List<PoiOpeningDay> OpeningWeek = new List<PoiOpeningDay>();

        /// <summary>Short facts to show near the description - a firm's extend.poi.keyval_tags[].text
        /// (e.g. "Platba kartou") or a base POI's extend.poi.keyval entries (each a single-key
        /// struct, formatted here as "key: value", e.g. "nadmořská výška: 231 m").</summary>
        public List<PoiFact> Facts = new List<PoiFact>();

        /// <summary>titleVars.specification - a short rider-facing subtitle ("Zastávka autobusu",
        /// "Zastávka tramvaje, autobusu"). Only populated for Source == "pubt" so far, but parsed
        /// generically since the field isn't source-specific on the wire.</summary>
        public string Specification;

        /// <summary>extend.signs[] - EVERY physical sign/pole at this station (Source == "pubt"
        /// only). Empty for every other source. See PoiSign's own doc comment for why sibling
        /// titles must not be trusted for the stand designation.</summary>
        public List<PoiSign> Signs = new List<PoiSign>();

        /// <summary>extend.transportlines[] - this station's bus/tram/trolleybus lines grouped by
        /// mode (Source == "pubt" only). Empty for every other source.</summary>
        public List<PoiTransportLineGroup> TransportLines = new List<PoiTransportLineGroup>();

        /// <summary>gallery[0].media[0].urls.default - STILL has the literal "{width}"/"{height}"
        /// tokens in it (see PoiIconCatalog.IconUrl for the same substitution pattern used
        /// elsewhere in this app) - caller substitutes whatever pixel size it actually wants
        /// rendered at. Null when the POI has no photo at all.</summary>
        public string GalleryPreviewUrlTemplate;
        /// <summary>Real total photo count (gallery[0].total) - can exceed the single preview
        /// URL above; a caller wanting the rest fetches PoiPhotosProtocol's own endpoint using
        /// this POI's own Source/Id.</summary>
        public int GalleryTotal;

        public bool HasReview;
        /// <summary>0-100 (review.review_rating).</summary>
        public int ReviewRatingPercent;
        /// <summary>0-5, one decimal (review.review_rating_stars).</summary>
        public double ReviewStars;
        /// <summary>"Výborné"/... (review.review_rating_caption).</summary>
        public string ReviewCaption;
        public int ReviewTotal;

        /// <summary>The full decoded struct, untouched - escape hatch for any field not modeled
        /// above, same convention as PoiMarker.RawFields.</summary>
        public IDictionary<string, object> RawFields;

        public static PoiDetail FromFrpc(IDictionary<string, object> dict) {
            var detail = new PoiDetail { RawFields = dict };

            object v;
            if (dict.TryGetValue("source", out v)) detail.Source = v as string;
            if (dict.TryGetValue("id", out v)) detail.Id = ToLong(v);
            if (dict.TryGetValue("typeId", out v)) detail.TypeId = ToLong(v);
            if (dict.TryGetValue("typeName", out v)) detail.TypeName = v as string;
            if (dict.TryGetValue("title", out v)) detail.Title = v as string;
            if (dict.TryGetValue("description", out v)) detail.Description = v as string;

            IDictionary<string, object> mark = GetDict(dict, "mark");
            if (mark != null) {
                object lat, lon;
                if (mark.TryGetValue("lat", out lat)) detail.Lat = ToDouble(lat);
                if (mark.TryGetValue("lon", out lon)) detail.Lon = ToDouble(lon);
            }

            IDictionary<string, object> extend = GetDict(dict, "extend");
            IDictionary<string, object> address = GetDict(extend, "address");
            if (address != null) detail.AddressText = FormatAddress(address);

            IDictionary<string, object> contact = GetDict(extend, "contact");
            if (contact != null) {
                IDictionary<string, object> phone = GetDict(contact, "phone");
                object phoneValueObj = phone != null ? GetFirstListItem(phone, "value") : null;
                IDictionary<string, object> phoneEntry = phoneValueObj as IDictionary<string, object>;
                if (phoneEntry != null) {
                    object number, cc;
                    if (phoneEntry.TryGetValue("number", out number) && number is string) {
                        detail.PhoneNumber = (string)number;
                        detail.HasPhone = true;
                    }
                    if (phoneEntry.TryGetValue("countrycode", out cc)) detail.PhoneCountryCode = cc as string;
                }

                IDictionary<string, object> email = GetDict(contact, "email");
                object emailValueObj = email != null ? GetFirstListItem(email, "value") : null;
                if (emailValueObj is string) {
                    detail.Email = (string)emailValueObj;
                    detail.HasEmail = true;
                }

                IDictionary<string, object> www = GetDict(contact, "www");
                object wwwValueObj = www != null ? GetFirstListItem(www, "value") : null;
                IDictionary<string, object> wwwEntry = wwwValueObj as IDictionary<string, object>;
                if (wwwEntry != null) {
                    object url;
                    if (wwwEntry.TryGetValue("url", out url) && url is string) {
                        detail.WebUrl = (string)url;
                        detail.HasWeb = true;
                    }
                }
            }

            // Lives under extend.opening, NOT the root poi.opening (confirmed against a real
            // store's own detail() capture) - the old "GetDict(dict, ...)" here silently found
            // nothing (a null dict, not a thrown error) and left HasOpening false for every
            // place, even ones with real opening-hours data.
            IDictionary<string, object> opening = GetDict(extend, "opening");
            if (opening != null) {
                object stateCaption, actual;
                detail.HasOpening = true;
                if (opening.TryGetValue("actualStateCaption", out stateCaption)) detail.OpeningStateCaption = stateCaption as string;
                if (opening.TryGetValue("actual", out actual)) detail.OpeningActualText = actual as string;

                // Only seasons[0] - a real capture with more than one season entry (distinct
                // summer/winter hours, say) hasn't been seen yet, so there's nothing to confirm
                // a selection rule against. The one capture available has a single season
                // spanning the whole year (start:101, end:1231 = Jan 1 - Dec 31).
                object seasonsObj;
                if (opening.TryGetValue("seasons", out seasonsObj)) {
                    var seasonsList = seasonsObj as List<object>;
                    IDictionary<string, object> season = seasonsList != null && seasonsList.Count > 0
                        ? seasonsList[0] as IDictionary<string, object> : null;

                    object daysObj;
                    IDictionary<string, object> days = season != null && season.TryGetValue("days", out daysObj)
                        ? daysObj as IDictionary<string, object> : null;

                    if (days != null) {
                        for (int weekday = 1; weekday <= 7; weekday++) {
                            object dayObj;
                            if (!days.TryGetValue(weekday.ToString(), out dayObj)) continue;
                            var dayDict = dayObj as IDictionary<string, object>;
                            if (dayDict == null) continue;

                            var openingDay = new PoiOpeningDay { Weekday = weekday };
                            object specId;
                            openingDay.Closed = dayDict.TryGetValue("specificationId", out specId) &&
                                string.Equals(specId as string, "closed", StringComparison.OrdinalIgnoreCase);

                            if (!openingDay.Closed) {
                                object intervalObj;
                                if (dayDict.TryGetValue("interval", out intervalObj)) {
                                    var intervalList = intervalObj as List<object>;
                                    if (intervalList != null) {
                                        foreach (object rangeObj in intervalList) {
                                            var range = rangeObj as List<object>;
                                            if (range == null || range.Count != 2) continue;
                                            string startText = FormatHourMinute(range[0] as List<object>);
                                            string endText = FormatHourMinute(range[1] as List<object>);
                                            if (startText != null && endText != null)
                                                openingDay.Intervals.Add(startText + "–" + endText);
                                        }
                                    }
                                }
                            }

                            detail.OpeningWeek.Add(openingDay);
                        }
                    }
                }
            }

            IDictionary<string, object> extendPoi = GetDict(extend, "poi");
            if (extendPoi != null) {
                // Firm: keyval_tags[] = {icon, text, ...}. Base: keyval[] = a list of single-key
                // structs (odd shape, but that's what a real capture showed) - format each as
                // "key: value" since there's no separate label/value split like keyval_tags has.
                object keyvalTagsObj;
                if (extendPoi.TryGetValue("keyval_tags", out keyvalTagsObj)) {
                    var list = keyvalTagsObj as List<object>;
                    if (list != null) {
                        foreach (object item in list) {
                            var entry = item as IDictionary<string, object>;
                            object text;
                            if (entry != null && entry.TryGetValue("text", out text) && text is string)
                                detail.Facts.Add(new PoiFact { Text = (string)text });
                        }
                    }
                }

                object keyvalObj;
                if (extendPoi.TryGetValue("keyval", out keyvalObj)) {
                    var list = keyvalObj as List<object>;
                    if (list != null) {
                        foreach (object item in list) {
                            var entry = item as IDictionary<string, object>;
                            if (entry != null) {
                                foreach (KeyValuePair<string, object> kv in entry) {
                                    string text = ExtractFactText(kv.Value);
                                    if (string.IsNullOrEmpty(text)) continue;
                                    detail.Facts.Add(new PoiFact { Text = kv.Key + ": " + text, Url = ExtractFactUrl(kv.Value) });
                                }
                            }
                        }
                    }
                }
            }

            object galleryObj;
            if (dict.TryGetValue("gallery", out galleryObj)) {
                var galleryList = galleryObj as List<object>;
                if (galleryList != null && galleryList.Count > 0) {
                    var firstEntry = galleryList[0] as IDictionary<string, object>;
                    if (firstEntry != null) {
                        object total;
                        if (firstEntry.TryGetValue("total", out total)) detail.GalleryTotal = (int)ToLong(total);

                        object mediaObj;
                        if (firstEntry.TryGetValue("media", out mediaObj)) {
                            var mediaList = mediaObj as List<object>;
                            if (mediaList != null && mediaList.Count > 0) {
                                var firstMedia = mediaList[0] as IDictionary<string, object>;
                                IDictionary<string, object> urls = firstMedia != null ? GetDict(firstMedia, "urls") : null;
                                object urlDefault;
                                if (urls != null && urls.TryGetValue("default", out urlDefault))
                                    detail.GalleryPreviewUrlTemplate = urlDefault as string;
                            }
                        }
                    }
                }
            }

            IDictionary<string, object> review = GetDict(dict, "review");
            if (review != null) {
                // A "pubt" (transit stop) review struct is present but inert on the wire
                // (review_rating: 0, use_rating: false, use_total: false) - see
                // POI-TRANSIT-STOPS-PLAN.md. Absent on a source that predates this flag, both
                // default true so existing base/firm behaviour is unchanged.
                bool useRating = true, useTotal = true;
                object useRatingObj, useTotalObj;
                if (review.TryGetValue("use_rating", out useRatingObj) && useRatingObj is bool) useRating = (bool)useRatingObj;
                if (review.TryGetValue("use_total", out useTotalObj) && useTotalObj is bool) useTotal = (bool)useTotalObj;
                detail.HasReview = useRating || useTotal;

                object rating, stars, caption, total;
                if (review.TryGetValue("review_rating", out rating)) detail.ReviewRatingPercent = (int)ToLong(rating);
                if (review.TryGetValue("review_rating_stars", out stars)) detail.ReviewStars = ToDouble(stars);
                if (review.TryGetValue("review_rating_caption", out caption)) detail.ReviewCaption = caption as string;
                if (review.TryGetValue("total", out total)) detail.ReviewTotal = (int)ToLong(total);
            }

            IDictionary<string, object> titleVars = GetDict(dict, "titleVars");
            if (titleVars != null) {
                object specification;
                if (titleVars.TryGetValue("specification", out specification)) detail.Specification = specification as string;
            }

            if (extend != null) {
                object signsObj;
                if (extend.TryGetValue("signs", out signsObj)) {
                    var signsList = signsObj as List<object>;
                    if (signsList != null) {
                        foreach (object item in signsList) {
                            var entry = item as IDictionary<string, object>;
                            if (entry == null) continue;
                            var sign = new PoiSign();
                            object signId, signTitle, signTypeId;
                            if (entry.TryGetValue("id", out signId)) sign.Id = ToLong(signId);
                            if (entry.TryGetValue("title", out signTitle)) sign.Title = signTitle as string;
                            if (entry.TryGetValue("typeId", out signTypeId)) sign.TypeId = ToLong(signTypeId);

                            IDictionary<string, object> signMark = GetDict(entry, "mark");
                            if (signMark != null) {
                                // Documented wire quirk: extend.signs[].mark uses "x"/"y" (lon/lat)
                                // instead of "lat"/"lon" like every other mark struct in this app -
                                // try the normal names first in case a future capture differs.
                                object lat, lon;
                                if (signMark.TryGetValue("lat", out lat)) sign.Lat = ToDouble(lat);
                                else if (signMark.TryGetValue("y", out lat)) sign.Lat = ToDouble(lat);
                                if (signMark.TryGetValue("lon", out lon)) sign.Lon = ToDouble(lon);
                                else if (signMark.TryGetValue("x", out lon)) sign.Lon = ToDouble(lon);
                            }
                            detail.Signs.Add(sign);
                        }
                    }
                }

                object transportLinesObj;
                if (extend.TryGetValue("transportlines", out transportLinesObj)) {
                    var groupList = transportLinesObj as List<object>;
                    if (groupList != null) {
                        foreach (object groupItem in groupList) {
                            var groupEntry = groupItem as IDictionary<string, object>;
                            if (groupEntry == null) continue;
                            var group = new PoiTransportLineGroup();
                            object label, type, primary;
                            if (groupEntry.TryGetValue("label", out label)) group.Label = label as string;
                            if (groupEntry.TryGetValue("type", out type)) group.Type = type as string;
                            if (groupEntry.TryGetValue("primary", out primary) && primary is bool) group.Primary = (bool)primary;

                            object linesObj;
                            if (groupEntry.TryGetValue("lines", out linesObj)) {
                                var lineList = linesObj as List<object>;
                                if (lineList != null) {
                                    foreach (object lineItem in lineList) {
                                        var lineEntry = lineItem as IDictionary<string, object>;
                                        if (lineEntry == null) continue;
                                        var line = new PoiTransportLine();
                                        object lineId, lineTitle, night;
                                        if (lineEntry.TryGetValue("id", out lineId)) line.Id = lineId as string;
                                        if (lineEntry.TryGetValue("title", out lineTitle)) line.Title = lineTitle as string;
                                        if (lineEntry.TryGetValue("night", out night) && night is bool) line.Night = (bool)night;

                                        object departuresObj;
                                        if (lineEntry.TryGetValue("departures", out departuresObj)) {
                                            var depList = departuresObj as List<object>;
                                            if (depList != null) {
                                                foreach (object depItem in depList) {
                                                    var depEntry = depItem as IDictionary<string, object>;
                                                    if (depEntry == null) continue;
                                                    var departure = new PoiTransportDeparture();
                                                    object direction, terminus;
                                                    if (depEntry.TryGetValue("direction", out direction)) departure.Direction = (int)ToLong(direction);
                                                    if (depEntry.TryGetValue("terminus", out terminus)) departure.Terminus = terminus as string;

                                                    object signIdObj;
                                                    if (depEntry.TryGetValue("signId", out signIdObj)) {
                                                        var signIdList = signIdObj as List<object>;
                                                        if (signIdList != null) {
                                                            foreach (object sid in signIdList) departure.SignIds.Add(ToLong(sid));
                                                        }
                                                    }

                                                    object timesObj;
                                                    if (depEntry.TryGetValue("times", out timesObj)) {
                                                        var timesList = timesObj as List<object>;
                                                        if (timesList != null) {
                                                            foreach (object timeItem in timesList) {
                                                                var timeEntry = timeItem as IDictionary<string, object>;
                                                                if (timeEntry == null) continue;
                                                                var time = new PoiTransportTime();
                                                                object timeIso, trip;
                                                                if (timeEntry.TryGetValue("time", out timeIso)) time.TimeIso = timeIso as string;
                                                                if (timeEntry.TryGetValue("trip", out trip)) time.Trip = ToLong(trip);
                                                                departure.Times.Add(time);
                                                            }
                                                        }
                                                    }

                                                    line.Departures.Add(departure);
                                                }
                                            }
                                        }

                                        group.Lines.Add(line);
                                    }
                                }
                            }

                            detail.TransportLines.Add(group);
                        }
                    }
                }
            }

            return detail;
        }

        /// <summary>"Street houseNum, zip city" style, skipping any part that's absent instead of
        /// leaving stray ", " gaps - a "base" POI (no house_num/zip) still reads fine as
        /// "Street, City".</summary>
        private static string FormatAddress(IDictionary<string, object> address) {
            string street = GetString(address, "street");
            string houseNum = GetString(address, "house_num");
            string zip = GetString(address, "zip");
            string city = GetString(address, "city");

            string line1 = street;
            if (!string.IsNullOrEmpty(houseNum)) line1 = string.IsNullOrEmpty(line1) ? houseNum : line1 + " " + houseNum;

            string line2 = zip;
            if (!string.IsNullOrEmpty(city)) line2 = string.IsNullOrEmpty(line2) ? city : line2 + ", " + city;

            if (!string.IsNullOrEmpty(line1) && !string.IsNullOrEmpty(line2)) return line1 + ", " + line2;
            return !string.IsNullOrEmpty(line1) ? line1 : line2;
        }

        /// <summary>A "base" POI's keyval[] value is USUALLY a plain string ("230 m"), but a
        /// fact that links to something else can carry a nested struct instead - confirmed via a
        /// real device screenshot: a monument's "Připomíná" (commemorates) fact rendered as
        /// "System.Collections.Generic.Dictionary`2[System.String,System.Object]" because the
        /// old code did "kv.Value as string ?? kv.Value" and let string concatenation call
        /// ToString() on whatever fell through - this replaces that with a real, if partial,
        /// extraction: tries the common label-field names this API uses everywhere else
        /// (title/text/name/...) before giving up, recursing into nested structs/arrays. Never
        /// returns a .NET type name - a fact this can't extract anything readable from is
        /// omitted (see the caller's null/empty check) rather than shown as garbage.</summary>
        private static string ExtractFactText(object value) {
            var text = value as string;
            if (text != null) return text;

            var dict = value as IDictionary<string, object>;
            if (dict != null) {
                foreach (string key in new[] { "title", "text", "name", "value", "label" }) {
                    object nested;
                    if (dict.TryGetValue(key, out nested)) {
                        string nestedText = ExtractFactText(nested);
                        if (!string.IsNullOrEmpty(nestedText)) return nestedText;
                    }
                }
                return null;
            }

            var list = value as List<object>;
            if (list != null) {
                var parts = new List<string>();
                foreach (object item in list) {
                    string itemText = ExtractFactText(item);
                    if (!string.IsNullOrEmpty(itemText)) parts.Add(itemText);
                }
                return parts.Count > 0 ? string.Join(", ", parts) : null;
            }

            // A plain number/bool - Convert-free ToString() is fine for those; they're not the
            // "raw .NET type name" problem this method exists to avoid.
            if (value is bool || value is double || value is float || value is long || value is int)
                return value.ToString();

            return null;
        }

        /// <summary>Best-effort companion to ExtractFactText - only meaningful for a keyval[]
        /// value that's a nested struct (a plain-string value has nothing to link to). UNCONFIRMED
        /// against a real capture: no wire capture of a "Připomíná"-shaped entry exists yet, only
        /// the bug it caused (see ExtractFactText's own doc comment) and mapy.cz's own UI showing
        /// it as a clickable green link - this tries every plausible key name a Wikipedia-style
        /// link might use. If a real capture ever turns up a different key, add it to this list
        /// rather than guessing again.</summary>
        private static string ExtractFactUrl(object value) {
            var dict = value as IDictionary<string, object>;
            if (dict == null) return null;

            foreach (string key in new[] { "url", "link", "href", "wikiUrl", "wikipediaUrl", "wikiLink", "wikimediaUrl" }) {
                object nested;
                if (dict.TryGetValue(key, out nested)) {
                    var url = nested as string;
                    if (!string.IsNullOrEmpty(url)) return url;
                }
            }
            return null;
        }

        private static IDictionary<string, object> GetDict(IDictionary<string, object> dict, string key) {
            if (dict == null) return null;
            object v;
            return dict.TryGetValue(key, out v) ? v as IDictionary<string, object> : null;
        }

        private static string GetString(IDictionary<string, object> dict, string key) {
            if (dict == null) return null;
            object v;
            return dict.TryGetValue(key, out v) ? v as string : null;
        }

        /// <summary>Every {label, value: [...]} contact sub-struct only ever had one entry in
        /// the samples captured so far - this just grabs value[0], null if value is missing/empty.</summary>
        private static object GetFirstListItem(IDictionary<string, object> dict, string key) {
            object v;
            if (!dict.TryGetValue(key, out v)) return null;
            var list = v as List<object>;
            return list != null && list.Count > 0 ? list[0] : null;
        }

        /// <summary>[hour, minute] (both FRPC ints) -&gt; "HH:mm". Returns null (not a garbage
        /// string) for anything that doesn't parse as a real 2-element pair, matching this
        /// file's own graceful-miss convention elsewhere.</summary>
        private static string FormatHourMinute(List<object> pair) {
            if (pair == null || pair.Count != 2) return null;
            long hour = ToLong(pair[0]);
            long minute = ToLong(pair[1]);
            return hour.ToString("D2", CultureInfo.InvariantCulture) + ":" + minute.ToString("D2", CultureInfo.InvariantCulture);
        }

        private static long ToLong(object value) {
            return value == null ? 0 : Convert.ToInt64(value);
        }

        private static double ToDouble(object value) {
            return value == null ? 0.0 : Convert.ToDouble(value);
        }
    }
}
