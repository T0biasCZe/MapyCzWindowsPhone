using System;
using System.Collections.Generic;

namespace MapRender.Raster
{
    /// <summary>
    /// Deliberately basic PackBits-style run-length codec over 24bpp (3-byte, no alpha) pixel
    /// data, operating on whole PIXELS rather than individual bytes - a solid-color run (a flat
    /// background fill, a building fill) compresses as one repeat record regardless of channel
    /// values, which per-byte RLE would only do by accident. Not a real image codec (no
    /// prediction, no entropy coding) - this exists purely to get a real, measured
    /// compression-ratio/CPU-cost number for map tiles (SPIKE-TILE-COMPRESSION, see SpikePageRT's
    /// S10) to compare against JPEG before committing DiskTileCache to either.
    ///
    /// Wire format: a sequence of records, each starting with one header byte h:
    ///   h in 0..127   - a LITERAL run: the next (h+1) pixels (3 bytes each) follow verbatim.
    ///   h in 128..255 - a REPEAT run: the next 3 bytes are ONE pixel, repeated (257-h) times
    ///                   (so h=255 -&gt; repeat 2x, h=128 -&gt; repeat 129x - classic PackBits).
    /// Runs are capped at 128 pixels each (fits the single header byte) - a fully-flat tile still
    /// compresses extremely well, just as several repeat records back to back rather than one.
    /// </summary>
    public static class SimpleRlePixelCodec
    {
        private const int MaxRun = 128;

        /// <summary>Encodes pixelCount pixels' worth of 24bpp data (rgb.Length must be exactly
        /// pixelCount*3).</summary>
        public static byte[] Encode(byte[] rgb, int pixelCount)
        {
            var output = new List<byte>(rgb.Length / 2); // most map tiles compress well - a
                                                          // reasonable starting capacity, just
                                                          // avoiding a few reallocations.
            int i = 0;
            while (i < pixelCount)
            {
                int runLen = 1;
                while (i + runLen < pixelCount && runLen < MaxRun && PixelEquals(rgb, i, i + runLen))
                    runLen++;

                if (runLen >= 2)
                {
                    output.Add((byte)(257 - runLen));
                    int p = i * 3;
                    output.Add(rgb[p]); output.Add(rgb[p + 1]); output.Add(rgb[p + 2]);
                    i += runLen;
                }
                else
                {
                    int litStart = i;
                    int litLen = 0;
                    while (i < pixelCount && litLen < MaxRun)
                    {
                        // Stop accumulating literals the moment the NEXT pixel starts a real
                        // repeat run (>=2) - that run gets its own record on the next outer pass.
                        if (i + 1 < pixelCount && PixelEquals(rgb, i, i + 1)) break;
                        litLen++;
                        i++;
                    }
                    output.Add((byte)(litLen - 1));
                    for (int k = 0; k < litLen; k++)
                    {
                        int p = (litStart + k) * 3;
                        output.Add(rgb[p]); output.Add(rgb[p + 1]); output.Add(rgb[p + 2]);
                    }
                }
            }
            return output.ToArray();
        }

        /// <summary>Decodes back to exactly pixelCount*3 bytes of 24bpp data. Consumes the
        /// WHOLE array - see the offset/count overload below for reading an RLE run that is
        /// only one section of a larger file.</summary>
        public static byte[] Decode(byte[] encoded, int pixelCount)
        {
            return Decode(encoded, 0, encoded.Length, pixelCount);
        }

        /// <summary>Decodes the RLE run occupying encoded[offset .. offset+count), ignoring
        /// anything before or after it.
        ///
        /// Exists because DiskTileCache's on-disk tile is no longer just an RLE blob - it's
        /// [version][rleByteCount][RLE pixels][label blob] (see PHONE-LABEL-DISK-CACHE-PLAN.md),
        /// so the pixel decode has to stop at a known byte count rather than at the end of the
        /// array. The 2-arg overload's "run until encoded.Length" would walk straight into the
        /// label blob and treat it as pixel records. Taking offset/count here rather than
        /// making the caller Buffer.BlockCopy a slice out first avoids copying ~57 KB per tile
        /// on the hot cache-hit path, which is the whole point of the cache.</summary>
        public static byte[] Decode(byte[] encoded, int offset, int count, int pixelCount)
        {
            var result = new byte[pixelCount * 3];
            int outIdx = 0, i = offset;
            int end = offset + count;
            while (i < end)
            {
                byte header = encoded[i++];
                if (header <= 127)
                {
                    int litLen = header + 1;
                    for (int k = 0; k < litLen; k++)
                    {
                        result[outIdx++] = encoded[i++];
                        result[outIdx++] = encoded[i++];
                        result[outIdx++] = encoded[i++];
                    }
                }
                else
                {
                    int runLen = 257 - header;
                    byte r = encoded[i++], g = encoded[i++], b = encoded[i++];
                    for (int k = 0; k < runLen; k++)
                    {
                        result[outIdx++] = r; result[outIdx++] = g; result[outIdx++] = b;
                    }
                }
            }
            if (outIdx != result.Length)
                throw new InvalidOperationException("SimpleRlePixelCodec.Decode: pixel count mismatch - encoder/decoder are out of sync");
            return result;
        }

        private static bool PixelEquals(byte[] rgb, int a, int b)
        {
            int pa = a * 3, pb = b * 3;
            return rgb[pa] == rgb[pb] && rgb[pa + 1] == rgb[pb + 1] && rgb[pa + 2] == rgb[pb + 2];
        }
    }
}
