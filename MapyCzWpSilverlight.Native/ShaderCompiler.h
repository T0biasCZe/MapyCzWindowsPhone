#pragma once

#include "pch.h"

namespace MapRender { namespace Native
{
    /// <summary>
    /// HLSL compiler for the managed side: SharpDX 2.6.3 (the only SharpDX with a Silverlight build) has no D3DCompiler, but D3DCompile itself works from a native
    /// Silverlight component (measured, SILVERLIGHT-DIRECTX.md). The engine compiles each layer's shader source at start-up with profiles vs_4_0_level_9_3 / ps_4_0_level_9_3.
    /// </summary>
    public ref class ShaderCompiler sealed
    {
    public:
        /// <summary>Compiles <paramref name="source"/> and returns the bytecode. Throws (message = the compiler's error text) when it does not compile.</summary>
        static Platform::Array<uint8>^ Compile(Platform::String^ source, Platform::String^ entryPoint, Platform::String^ profile);
    };
} }
