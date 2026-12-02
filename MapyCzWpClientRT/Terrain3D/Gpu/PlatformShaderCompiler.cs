using System;
using SharpDX.D3DCompiler;

namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>The WinRT app's HLSL compiler (SharpDX 4.2 D3DCompiler). MapRender.Engine's ShaderLibrary calls this; the Silverlight library has its own
    /// class of the same name that goes through the native component.</summary>
    internal static class PlatformShaderCompiler
    {
        public static byte[] Compile(string source, string entryPoint, string profile)
        {
            CompilationResult result = ShaderBytecode.Compile(source, entryPoint, profile, ShaderFlags.None, EffectFlags.None);
            if (result.HasErrors || result.Bytecode == null)
                throw new InvalidOperationException("HLSL [" + entryPoint + "/" + profile + "] compile failed: " + result.Message);
            using (result.Bytecode) return result.Bytecode.Data;
        }
    }
}
