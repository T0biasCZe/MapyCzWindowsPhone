using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;

namespace MapRender.Style
{
    /// <summary>
    /// Streaming parser for map_tourist.xml (BR4-FORMAT-SPEC.md section 11). Forward-only
    /// XmlReader, not XDocument/XmlSerializer - the real file is 5.2MB with ~22.5k &lt;m&gt;
    /// entries and ~11.7k symbolizer definitions, which is a real memory concern on WP8.1.
    ///
    /// Deliberately does NOT parse: &lt;colorModTables&gt; - not needed by anything built so
    /// far. Root-level &lt;rasterLayer&gt;/&lt;source&gt; definitions,
    /// &lt;rasterDataProcessors&gt;/&lt;hillshadeAndSlope&gt;, and now &lt;fontsets&gt;/
    /// &lt;textsymbolizer&gt; ARE parsed (Phase 4 raster backgrounds, Phase 4b's real-time GPU
    /// hillshade, Phase 6a's upright text engine), in addition to the &lt;rl&gt; references
    /// inside a &lt;mapping&gt; that were already kept. Plain XmlReader.Read() just
    /// walks past the still-unparsed subtrees node-by-node since nothing in this reader's
    /// switch matches their element names - simple and correct, if not maximally fast; not
    /// worth the Skip()-then-continue bookkeeping for a handful of small subtrees in an
    /// otherwise one-pass reader.
    /// </summary>
    public static class StyleReader
    {
        public static MapStyle Load(Stream stream)
        {
            var style = new MapStyle();
            ZoomMapping currentMapping = null;
            RasterLayer currentRasterLayer = null;
            TextSymbolizer currentTextSymbolizer = null;
            string currentFontSetName = null;

            var settings = new XmlReaderSettings
            {
                IgnoreComments = true,
                IgnoreWhitespace = true,
                DtdProcessing = DtdProcessing.Prohibit,
            };

            using (var reader = XmlReader.Create(stream, settings))
            {
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.EndElement)
                    {
                        if (reader.Name == "mapping" && currentMapping != null)
                        {
                            currentMapping.BuildIndex();
                            style.MappingsByZoom[currentMapping.Zoom] = currentMapping;
                            currentMapping = null;
                        }
                        else if (reader.Name == "rasterLayer" && currentRasterLayer != null)
                        {
                            style.RasterLayers[currentRasterLayer.Name] = currentRasterLayer;
                            currentRasterLayer = null;
                        }
                        else if ((reader.Name == "textsymbolizer" || reader.Name == "shieldsymbolizer") && currentTextSymbolizer != null)
                        {
                            AddSymbolizer(style, currentTextSymbolizer);
                            currentTextSymbolizer = null;
                        }
                        else if (reader.Name == "fontset")
                        {
                            currentFontSetName = null;
                        }
                        continue;
                    }

                    // A <textsymbolizer>'s label expression is its INNER TEXT content, not an
                    // attribute (e.g. "[text2]", or "[name] " followed by a nested <format>
                    // run) - captured here as the reader walks past it. Only the FIRST text
                    // node is kept (the primary run before any <format>); a later text node
                    // arriving after a nested <format> start tag is a rich-text sub-run, not
                    // yet supported (see TextSymbolizer.Template's doc comment) and left
                    // unread, which is harmless since it's outside this switch's element names.
                    if (reader.NodeType == XmlNodeType.Text)
                    {
                        if (currentTextSymbolizer != null && currentTextSymbolizer.Template == LabelTemplate.Empty)
                            currentTextSymbolizer.Template = LabelTemplate.Parse(reader.Value);
                        continue;
                    }

                    if (reader.NodeType != XmlNodeType.Element) continue;

                    switch (reader.Name)
                    {
                        case "map":
                            style.MinZoom = ParseInt(reader.GetAttribute("minZoom"), 2);
                            style.MaxZoom = ParseInt(reader.GetAttribute("maxZoom"), 19);
                            break;

                        case "background":
                            style.BackgroundColor = ParseColor(reader.GetAttribute("color")) ?? 0xFFFFFFFFu;
                            break;

                        case "linesymbolizer": AddSymbolizer(style, ParseLine(reader)); break;
                        case "polygonsymbolizer": AddSymbolizer(style, ParsePolygon(reader)); break;
                        case "polygonpatternsymbolizer": AddSymbolizer(style, ParsePolygonPattern(reader)); break;
                        case "circlesymbolizer": AddSymbolizer(style, ParseCircle(reader)); break;
                        case "buildingsymbolizer": AddSymbolizer(style, ParseBuilding(reader)); break;
                        case "markerssymbolizer": AddSymbolizer(style, ParseMarkers(reader)); break;
                        case "textsymbolizer":
                            currentTextSymbolizer = ParseText(reader, style);
                            // A self-closing <textsymbolizer .../> (no label expression at
                            // all) never fires a separate EndElement - finalize right away
                            // rather than leaving it pending and silently losing it to the
                            // next textsymbolizer's start. Every real one seen so far has
                            // inner text, but this is cheap defensive coding, not a case that
                            // needs to actually occur to be worth guarding.
                            if (reader.IsEmptyElement)
                            {
                                AddSymbolizer(style, currentTextSymbolizer);
                                currentTextSymbolizer = null;
                            }
                            break;
                        case "shieldsymbolizer":
                            // A shield is a text label on a sprite: parsed as a text symbolizer that also carries the sprite.
                            currentTextSymbolizer = ParseShield(reader, style);
                            if (reader.IsEmptyElement)
                            {
                                AddSymbolizer(style, currentTextSymbolizer);
                                currentTextSymbolizer = null;
                            }
                            break;

                        case "fontset":
                            currentFontSetName = reader.GetAttribute("name");
                            break;

                        case "font":
                            // Only meaningful nested inside a <fontset> - first <font> wins
                            // (the rest are script fallbacks, out of scope - see MapStyle.
                            // FontSets' doc comment), so a fontset already resolved is left
                            // alone rather than overwritten by a later fallback font.
                            if (currentFontSetName != null && !style.FontSets.ContainsKey(currentFontSetName))
                            {
                                string faceName = reader.GetAttribute("face-name");
                                if (faceName != null) style.FontSets[currentFontSetName] = faceName;
                            }
                            break;

                        case "mapping":
                            currentMapping = new ZoomMapping
                            {
                                Zoom = ParseInt(reader.GetAttribute("zoom"), 0),
                                DataGrid = ParseInt(reader.GetAttribute("dataGrid"), 0),
                            };
                            break;

                        case "rl":
                            currentMapping?.Entries.Add(new RasterLayerDrawEntry { Name = reader.GetAttribute("name") });
                            break;

                        case "rasterLayer":
                            currentRasterLayer = new RasterLayer { Name = reader.GetAttribute("name") };
                            break;

                        case "source":
                            // Only meaningful nested inside a <rasterLayer> - the top-level
                            // <source format="br4" url="..."/> (the main BR4 tile source
                            // declaration) appears before any rasterLayer and is still
                            // deliberately unparsed.
                            if (currentRasterLayer != null)
                            {
                                int srcZoom = ParseInt(reader.GetAttribute("zoom"), -1);
                                if (srcZoom >= 0)
                                {
                                    int dataZoom = ParseInt(reader.GetAttribute("dataZoom"), srcZoom);
                                    currentRasterLayer.SourcesByZoom[srcZoom] = new RasterLayerSource
                                    {
                                        DataZoom = dataZoom,
                                        Type = reader.GetAttribute("type"),
                                        Path = reader.GetAttribute("path"),
                                        TileZoom = ParseInt(reader.GetAttribute("tileZoom"), dataZoom),
                                        RasterProcessor = reader.GetAttribute("rasterProcessor"),
                                        Overlap = ParseInt(reader.GetAttribute("overlap"), 0),
                                    };
                                }
                            }
                            break;

                        case "hillshadeAndSlope":
                        {
                            string procName = reader.GetAttribute("name");
                            if (procName != null)
                            {
                                string slopeEnabled = reader.GetAttribute("slope-enabled");
                                style.HillshadeProcessors[procName] = new HillshadeProcessorConfig
                                {
                                    Name = procName,
                                    Precision = ParseFloat(reader.GetAttribute("precision"), 0.1f),
                                    ShadeZFactor = ParseFloat(reader.GetAttribute("shade-zFactor"), 1f),
                                    CenterOpacity = ParseFloat(reader.GetAttribute("center-opacity"), 0.275f),
                                    MaxOpacity = ParseFloat(reader.GetAttribute("max-opacity"), 0.45f),
                                    ShadeEnabled = reader.GetAttribute("shade-enabled"),
                                    SlopeConfigured = slopeEnabled != null && slopeEnabled != "false",
                                    SlopeZFactor = ParseFloat(reader.GetAttribute("slope-zFactor"), 1f),
                                };
                            }
                            break;
                        }

                        case "m":
                            if (currentMapping != null)
                            {
                                string symName = reader.GetAttribute("symbolizerName");
                                int typeId = ParseInt(reader.GetAttribute("type"), -1);
                                if (symName != null && typeId >= 0 && style.Symbolizers.TryGetValue(symName, out var sym))
                                    currentMapping.Entries.Add(new SymbolizerDrawEntry { TypeId = typeId, Symbolizer = sym });
                                // A miss here (symName not yet in style.Symbolizers) would mean
                                // <mappings> referenced a symbolizer before <symbolizers> was
                                // fully read - confirmed NOT the case in the real file
                                // (<symbolizers> is always the earlier sibling of <mappings>),
                                // but silently dropping rather than throwing is deliberate: a
                                // single bad reference in a 5MB hand-maintained style file
                                // shouldn't take down the whole load.
                            }
                            break;
                    }
                }
            }

            // The <map minZoom/maxZoom> attributes turned out to be unreliable - the real
            // file declares maxZoom="19" but still has a real <mapping zoom="20"> block.
            // Trust the mapping keys actually parsed instead, so GetMapping()'s clamp never
            // discards a real mapping that's present in the file.
            if (style.MappingsByZoom.Count > 0)
            {
                style.MinZoom = style.MappingsByZoom.Keys.Min();
                style.MaxZoom = style.MappingsByZoom.Keys.Max();
            }

            return style;
        }

        private static void AddSymbolizer(MapStyle style, Symbolizer sym)
        {
            if (sym.Name != null) style.Symbolizers[sym.Name] = sym;
        }

        private static LineSymbolizer ParseLine(XmlReader r) => new LineSymbolizer
        {
            Name = r.GetAttribute("symbolizerName"),
            Stroke = ParseColor(r.GetAttribute("stroke")) ?? 0xFF000000u,
            StrokeWidth = ParseFloat(r.GetAttribute("stroke-width"), 1f),
            StrokeOpacity = ParseFloat(r.GetAttribute("stroke-opacity"), 1f),
            RoundCap = r.GetAttribute("stroke-linecap") == "round",
            RoundJoin = r.GetAttribute("stroke-linejoin") == "round",
            DashArray = ParseFloatList(r.GetAttribute("stroke-dasharray")),
            OffsetExpr = OffsetExpression.Parse(r.GetAttribute("offset")),
        };

        private static PolygonSymbolizer ParsePolygon(XmlReader r) => new PolygonSymbolizer
        {
            Name = r.GetAttribute("symbolizerName"),
            Fill = ParseColor(r.GetAttribute("fill")) ?? 0xFF000000u,
            FillOpacity = ParseFloat(r.GetAttribute("fill-opacity"), 1f),
        };

        private static PolygonPatternSymbolizer ParsePolygonPattern(XmlReader r) => new PolygonPatternSymbolizer
        {
            Name = r.GetAttribute("symbolizerName"),
            ImgSrc = r.GetAttribute("imgSrc"),
            Width = ParseFloat(r.GetAttribute("width"), 0f),
            Height = ParseFloat(r.GetAttribute("height"), 0f),
        };

        private static CircleSymbolizer ParseCircle(XmlReader r)
        {
            string outline = r.GetAttribute("outlineColor");
            return new CircleSymbolizer
            {
                Name = r.GetAttribute("symbolizerName"),
                Color = ParseColor(r.GetAttribute("color")) ?? 0xFF000000u,
                OutlineColor = outline == null || outline == "none" ? (uint?)null : ParseColor(outline),
                OutlineWidth = ParseFloat(r.GetAttribute("outlineWidth"), 0f),
                Radius = ParseFloat(r.GetAttribute("radius"), 0f),
            };
        }

        private static BuildingSymbolizer ParseBuilding(XmlReader r) => new BuildingSymbolizer
        {
            Name = r.GetAttribute("symbolizerName"),
            Fill = ParseColor(r.GetAttribute("fill")) ?? 0xFF000000u,
            FillOpacity = ParseFloat(r.GetAttribute("fill-opacity"), 1f),
            ShadowAngleDegrees = ParseFloat(r.GetAttribute("shadow-angle"), 0f),
            ShadowLength = ParseFloat(r.GetAttribute("shadow-length"), 0f),
        };

        private static MarkersSymbolizer ParseMarkers(XmlReader r)
        {
            string spacing = r.GetAttribute("spacing");
            return new MarkersSymbolizer
            {
                Name = r.GetAttribute("symbolizerName"),
                ImgSrc = r.GetAttribute("imgSrc"),
                Width = ParseFloat(r.GetAttribute("width"), 0f),
                Height = ParseFloat(r.GetAttribute("height"), 0f),
                Spacing = spacing == null ? (float?)null : ParseFloat(spacing, 0f),
                OffsetExpr = OffsetExpression.Parse(r.GetAttribute("offset")),
                // direction="up" keeps the sprite upright; anything else (the attribute is absent on most markers, e.g. all the lift and one-way
                // markers of the winter style) follows the line, as in the real engine
                DirectionAuto = r.GetAttribute("direction") != "up",
                Transform = r.GetAttribute("transform"),
            };
        }

        /// <summary>Face resolves via `face-name` directly, or via `fontset-name` looked up in
        /// style.FontSets (already populated by the time any real textsymbolizer is reached -
        /// &lt;fontsets&gt; appears before &lt;symbolizers&gt; in the real file, confirmed).
        /// The element's inner-text label expression is captured separately by the main
        /// Read() loop's Text-node handling (not here - XmlReader.GetAttribute only sees
        /// attributes, not child text, and this method runs at the Start-element node before
        /// any of the element's text content has been read yet).</summary>
        private static TextSymbolizer ParseText(XmlReader r, MapStyle style)
        {
            string faceName = r.GetAttribute("face-name");
            if (faceName == null)
            {
                string fontSetName = r.GetAttribute("fontset-name");
                if (fontSetName != null) style.FontSets.TryGetValue(fontSetName, out faceName);
            }

            string halo = r.GetAttribute("halo-fill");
            return new TextSymbolizer
            {
                Name = r.GetAttribute("symbolizerName"),
                FaceName = faceName ?? "Liberation Sans Narrow Bold",
                Size = ParseFloat(r.GetAttribute("size"), 12f),
                Fill = ParseColor(r.GetAttribute("fill")) ?? 0xFF000000u,
                Dx = OffsetExpression.Parse(r.GetAttribute("dx")),
                Dy = OffsetExpression.Parse(r.GetAttribute("dy")),
                VerticalAlignment = r.GetAttribute("vertical-alignment"),
                HorizontalAlignment = r.GetAttribute("horizontal-alignment"),
                HaloFill = ParseColor(halo),
                HaloRadius = ParseFloat(r.GetAttribute("halo-radius"), 0f),
                WrapWidth = ParseFloat(r.GetAttribute("wrap-width"), 0f),
                JustifyAlignment = r.GetAttribute("justify-alignment"),
                MaxCharAngleDelta = ParseFloat(r.GetAttribute("max-char-angle-delta"), 30f),
                Spacing = ParseFloat(r.GetAttribute("spacing"), 300f),
                RepeatDistance = ParseFloat(r.GetAttribute("repeat-distance"), 0f),
                Margin = ParseFloat(r.GetAttribute("margin"), 0f),
            };
        }

        private static TextSymbolizer ParseShield(XmlReader r, MapStyle style)
        {
            TextSymbolizer t = ParseText(r, style);
            t.ShieldImgSrc = r.GetAttribute("imgSrc");
            t.ShieldWidth = ParseFloat(r.GetAttribute("width"), 0f);
            t.ShieldHeight = ParseFloat(r.GetAttribute("height"), 0f);
            t.ShieldTransform = r.GetAttribute("transform");
            string spacing = r.GetAttribute("spacing");
            t.ShieldSpacing = spacing == null ? 0f : ParseFloat(spacing, 0f);
            if (t.HorizontalAlignment == null) t.HorizontalAlignment = "middle";
            return t;
        }

        private static int ParseInt(string s, int fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        private static float ParseFloat(string s, float fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        private static float[] ParseFloatList(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var parts = s.Split(',');
            var result = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++) result[i] = ParseFloat(parts[i].Trim(), 0f);
            return result;
        }

        /// <summary>"#rrggbb" -> packed 0xFFrrggbb. Returns null for "none"/empty/malformed -
        /// callers decide the right fallback for their own attribute (e.g. background
        /// defaults to opaque white, a fill defaults to opaque black, outlineColor="none"
        /// means "no outline" rather than a colour at all).</summary>
        private static uint? ParseColor(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "none") return null;
            if (s.Length == 7 && s[0] == '#'
                && byte.TryParse(s.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
                && byte.TryParse(s.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
                && byte.TryParse(s.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            }
            return null;
        }
    }
}
