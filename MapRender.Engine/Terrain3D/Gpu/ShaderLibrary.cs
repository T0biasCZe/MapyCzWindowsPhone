using System;
using System.Diagnostics;

namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>
    /// Compiles HLSL at runtime (the shaders are small strings, one source per layer; this platform ships no
    /// offline compiler step). Each layer's source gets the shared <see cref="HlslCommon"/> block put in front.
    /// A layer compiles its shaders when it is created, so a layer that is never added costs no start time.
    /// </summary>
    internal static class ShaderLibrary
    {
        public const string VertexProfile = "vs_4_0_level_9_3";
        public const string PixelProfile = "ps_4_0_level_9_3";

        /// <summary>Compiled shader bytecode. The compiler itself is platform code: the host project provides <c>PlatformShaderCompiler.Compile</c>
        /// (the WinRT app uses SharpDX.D3DCompiler, the Silverlight library calls D3DCompile through its native component).</summary>
        public static byte[] Compile(string layerSource, string entryPoint, string profile)
        {
            var sw = Stopwatch.StartNew();
            byte[] bytecode = PlatformShaderCompiler.Compile(HlslCommon.Source + layerSource, entryPoint, profile);
            Terrain3DLog.Write("HLSL compile " + entryPoint + " (" + profile + "): " + sw.ElapsedMilliseconds + " ms");
            return bytecode;
        }
    }
}
