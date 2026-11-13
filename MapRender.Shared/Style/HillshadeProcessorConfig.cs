namespace MapRender.Style
{
    /// <summary>
    /// One &lt;rasterDataProcessors&gt;&lt;hillshadeAndSlope name="has_N" .../&gt; entry - the
    /// real per-zoom shading constants confirmed exact in BR4-FORMAT-SPEC.md section 11.4a
    /// (elevation precision, the two independent zFactors, the opacity ramp endpoints).
    /// ShadeEnabled/SlopeEnabled are style-config tokens (e.g. "[hillshade]"/"[hillslope]") in
    /// the real file, not literal booleans - this project has no style-config engine, so those
    /// are exposed as raw strings and it's up to the caller (the viewer's own Hillshade/Slope
    /// toggle) to decide whether to apply them; a literal "false" (real for slope below zoom
    /// has_8) is the one value worth checking directly.
    /// </summary>
    public sealed class HillshadeProcessorConfig
    {
        public string Name;
        public float Precision;
        public float ShadeZFactor;
        public float CenterOpacity;
        public float MaxOpacity;
        public string ShadeEnabled;

        /// <summary>Real literal "false" below has_8 (slope-color not offered at coarse
        /// zooms) - true here means "genuinely configurable", not "on".</summary>
        public bool SlopeConfigured;
        public float SlopeZFactor;
    }
}
