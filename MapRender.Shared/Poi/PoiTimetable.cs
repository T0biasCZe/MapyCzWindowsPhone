using System.Collections.Generic;

namespace MapRender.Poi {
    /// <summary>One departure-time superscript letter (a footnote reference into
    /// PoiTimetableInterval.ExceptionList), e.g. {letter: "a"} - hours[].minutes[].departureExc[].</summary>
    public sealed class PoiTimetableDepartureExc {
        public string Letter;
    }

    /// <summary>One departure within an hour - hours[].minutes[].</summary>
    public sealed class PoiTimetableMinute {
        public int Minute;
        public List<PoiTimetableDepartureExc> Exceptions = new List<PoiTimetableDepartureExc>();
    }

    /// <summary>One hour row - intervals[].timeTables[].hours[]. Service-day ordered, NOT
    /// clock-sorted (a night line's array can run e.g. 22,23,0,1,2,3 - see
    /// POI-TRANSIT-STOPS-PLAN.md's "Next-departure highlight" section). Minutes can be entirely
    /// absent for an hour with no departures - modeled as an empty list rather than throwing.</summary>
    public sealed class PoiTimetableHour {
        public int Hour;
        public List<PoiTimetableMinute> Minutes = new List<PoiTimetableMinute>();
    }

    /// <summary>One day-type tab (title is either a weekday-class name like "Pracovní dny"/
    /// "Sobota"/"Neděle", or a specific holiday date like "28.9.") -
    /// intervals[].timeTables[].</summary>
    public sealed class PoiTimetableDayType {
        public string Title;
        /// <summary>Which tab the server suggests opening by default.</summary>
        public bool Active;
        public List<string> TimeTableExc = new List<string>();
        public List<PoiTimetableHour> Hours = new List<PoiTimetableHour>();
    }

    /// <summary>One stop along the route - intervals[].stopList[].</summary>
    public sealed class PoiTimetableStop {
        public long Id;
        /// <summary>Always the station-GROUP typeId (6506 in every real capture), NOT a per-stop
        /// id - Id above is the real per-stop identifier.</summary>
        public long PoiId;
        public string Title;
        public List<string> StopExc = new List<string>();
        /// <summary>The sign this whole sheet was requested for. Confirmed the only reliable
        /// marker of "current stop" - TimeRunMinutes is absent both on this entry AND on every
        /// entry before it, so do not try to infer the current stop from HasTimeRun instead.</summary>
        public bool IsStart;
        /// <summary>Minutes from the current (IsStart) stop - only meaningful, and only present
        /// on the wire, for stops AFTER it. Check HasTimeRun before using TimeRunMinutes.</summary>
        public bool HasTimeRun;
        public int TimeRunMinutes;
    }

    /// <summary>One footnote in the legend under the grid - intervals[].exceptionList[]. Letters
    /// aren't always single lowercase letters - "♿" and "1-2" (a fare-zone code) both appear as
    /// real Letter values in captures, so treat this as an opaque short string key, not an enum.</summary>
    public sealed class PoiTimetableExceptionEntry {
        public string Letter;
        public string Text;
    }

    /// <summary>One validity period - intervals[]. Every real capture so far has exactly one;
    /// PlacePage/ConnectionPage should only show a validity picker when Count > 1, per
    /// TRANSIT-UI-PLAN.md's own note.</summary>
    public sealed class PoiTimetableInterval {
        public string ValidFromIso;
        public string ValidToIso;
        public List<PoiTimetableStop> StopList = new List<PoiTimetableStop>();
        public List<PoiTimetableDayType> TimeTables = new List<PoiTimetableDayType>();
        public List<PoiTimetableExceptionEntry> ExceptionList = new List<PoiTimetableExceptionEntry>();
    }

    public sealed class PoiTimetableAgency {
        public string Name;
        public string Url;
    }

    /// <summary>The full decoded "sheet" struct from a sheetIntervals(signId, lineId, direction)
    /// response - see PoiTimetableProtocol and br4-research/poidata/POI-TRANSIT-STOPS-PLAN.md's
    /// "The full timetable: sheetIntervals on a DIFFERENT endpoint" section.</summary>
    public sealed class PoiTimetable {
        public List<PoiTimetableAgency> Agencies = new List<PoiTimetableAgency>();
        /// <summary>Echoes the request's own direction (1 or -1).</summary>
        public int Direction;
        /// <summary>Rider-facing route number, e.g. "19" - same value as
        /// PoiTransportLine.Title.</summary>
        public string RouteTitle;
        public bool RouteNight;
        public List<long> StopId = new List<long>();
        /// <summary>The requested sign's own designated title (a second source for the same
        /// value PoiDetail.Title already carries for that sign).</summary>
        public string StopTitle;
        public List<PoiTimetableInterval> Intervals = new List<PoiTimetableInterval>();

        public static PoiTimetable FromFrpc(IDictionary<string, object> sheet) {
            var timetable = new PoiTimetable();

            object v;
            if (sheet.TryGetValue("direction", out v)) timetable.Direction = (int)ToLong(v);
            if (sheet.TryGetValue("routeTitle", out v)) timetable.RouteTitle = v as string;
            if (sheet.TryGetValue("routeNight", out v) && v is bool) timetable.RouteNight = (bool)v;
            if (sheet.TryGetValue("stopTitle", out v)) timetable.StopTitle = v as string;

            object stopIdObj;
            if (sheet.TryGetValue("stopID", out stopIdObj)) {
                var list = stopIdObj as List<object>;
                if (list != null) foreach (object item in list) timetable.StopId.Add(ToLong(item));
            }

            object agenciesObj;
            if (sheet.TryGetValue("agencies", out agenciesObj)) {
                var list = agenciesObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var entry = item as IDictionary<string, object>;
                        if (entry == null) continue;
                        var agency = new PoiTimetableAgency();
                        object name, url;
                        if (entry.TryGetValue("name", out name)) agency.Name = name as string;
                        if (entry.TryGetValue("url", out url)) agency.Url = url as string;
                        timetable.Agencies.Add(agency);
                    }
                }
            }

            object intervalsObj;
            if (sheet.TryGetValue("intervals", out intervalsObj)) {
                var list = intervalsObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var entry = item as IDictionary<string, object>;
                        if (entry != null) timetable.Intervals.Add(ParseInterval(entry));
                    }
                }
            }

            return timetable;
        }

        private static PoiTimetableInterval ParseInterval(IDictionary<string, object> entry) {
            var interval = new PoiTimetableInterval();

            object v;
            if (entry.TryGetValue("validFromISO", out v)) interval.ValidFromIso = v as string;
            if (entry.TryGetValue("validToISO", out v)) interval.ValidToIso = v as string;

            object stopListObj;
            if (entry.TryGetValue("stopList", out stopListObj)) {
                var list = stopListObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var stopEntry = item as IDictionary<string, object>;
                        if (stopEntry != null) interval.StopList.Add(ParseStop(stopEntry));
                    }
                }
            }

            object timeTablesObj;
            if (entry.TryGetValue("timeTables", out timeTablesObj)) {
                var list = timeTablesObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var dayEntry = item as IDictionary<string, object>;
                        if (dayEntry != null) interval.TimeTables.Add(ParseDayType(dayEntry));
                    }
                }
            }

            object exceptionListObj;
            if (entry.TryGetValue("exceptionList", out exceptionListObj)) {
                var list = exceptionListObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var excEntry = item as IDictionary<string, object>;
                        if (excEntry == null) continue;
                        var exc = new PoiTimetableExceptionEntry();
                        object letter, text;
                        if (excEntry.TryGetValue("letter", out letter)) exc.Letter = letter as string;
                        if (excEntry.TryGetValue("text", out text)) exc.Text = text as string;
                        interval.ExceptionList.Add(exc);
                    }
                }
            }

            return interval;
        }

        private static PoiTimetableStop ParseStop(IDictionary<string, object> entry) {
            var stop = new PoiTimetableStop();
            object v;
            if (entry.TryGetValue("id", out v)) stop.Id = ToLong(v);
            if (entry.TryGetValue("poiId", out v)) stop.PoiId = ToLong(v);
            if (entry.TryGetValue("title", out v)) stop.Title = v as string;
            if (entry.TryGetValue("isStart", out v) && v is bool) stop.IsStart = (bool)v;

            object timeRun;
            if (entry.TryGetValue("time_run", out timeRun)) {
                stop.HasTimeRun = true;
                stop.TimeRunMinutes = (int)ToLong(timeRun);
            }

            object stopExcObj;
            if (entry.TryGetValue("stopExc", out stopExcObj)) {
                var list = stopExcObj as List<object>;
                if (list != null) foreach (object item in list) stop.StopExc.Add(item as string);
            }

            return stop;
        }

        private static PoiTimetableDayType ParseDayType(IDictionary<string, object> entry) {
            var dayType = new PoiTimetableDayType();
            object v;
            if (entry.TryGetValue("title", out v)) dayType.Title = v as string;
            if (entry.TryGetValue("active", out v) && v is bool) dayType.Active = (bool)v;

            object excObj;
            if (entry.TryGetValue("timeTableExc", out excObj)) {
                var list = excObj as List<object>;
                if (list != null) foreach (object item in list) dayType.TimeTableExc.Add(item as string);
            }

            object hoursObj;
            if (entry.TryGetValue("hours", out hoursObj)) {
                var list = hoursObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var hourEntry = item as IDictionary<string, object>;
                        if (hourEntry != null) dayType.Hours.Add(ParseHour(hourEntry));
                    }
                }
            }

            return dayType;
        }

        private static PoiTimetableHour ParseHour(IDictionary<string, object> entry) {
            var hour = new PoiTimetableHour();
            object v;
            if (entry.TryGetValue("hour", out v)) hour.Hour = (int)ToLong(v);

            object minutesObj;
            if (entry.TryGetValue("minutes", out minutesObj)) {
                var list = minutesObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var minuteEntry = item as IDictionary<string, object>;
                        if (minuteEntry == null) continue;
                        var minute = new PoiTimetableMinute();
                        object minuteV;
                        if (minuteEntry.TryGetValue("departureMinute", out minuteV)) minute.Minute = (int)ToLong(minuteV);

                        object excObj;
                        if (minuteEntry.TryGetValue("departureExc", out excObj)) {
                            var excList = excObj as List<object>;
                            if (excList != null) {
                                foreach (object excItem in excList) {
                                    var excEntry = excItem as IDictionary<string, object>;
                                    object letter;
                                    if (excEntry != null && excEntry.TryGetValue("letter", out letter))
                                        minute.Exceptions.Add(new PoiTimetableDepartureExc { Letter = letter as string });
                                }
                            }
                        }

                        hour.Minutes.Add(minute);
                    }
                }
            }

            return hour;
        }

        private static long ToLong(object value) {
            return value == null ? 0 : System.Convert.ToInt64(value);
        }
    }
}
