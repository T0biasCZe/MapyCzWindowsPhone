using System;
using System.Diagnostics;
using SharpDX.D3DCompiler;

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

        public static ShaderBytecode Compile(string layerSource, string entryPoint, string profile)
        {
            var sw = Stopwatch.StartNew();
            CompilationResult result = ShaderBytecode.Compile(HlslCommon.Source + layerSource, entryPoint, profile, ShaderFlags.None, EffectFlags.None);
            Terrain3DLog.Write("HLSL compile " + entryPoint + " (" + profile + "): " + sw.ElapsedMilliseconds + " ms");
            if (result.HasErrors || result.Bytecode == null)
                throw new InvalidOperationException("HLSL [" + entryPoint + "/" + profile + "] compile failed: " + result.Message);
            return result.Bytecode;
        }
    }
}
