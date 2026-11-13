namespace Br4Decoder
{
    /// <summary>Ad-hoc verbose tracing switch for the "debugblock" investigation
    /// mode - not part of the real decode path, just an on/off knob checked by
    /// DataBlockReader/AttributeValueDecoder when set.</summary>
    internal static class Trace
    {
        public static long? VerboseTypeIndex;
        public static long CurrentTypeIndex;
        public static bool On => VerboseTypeIndex.HasValue && VerboseTypeIndex.Value == CurrentTypeIndex;
    }
}
