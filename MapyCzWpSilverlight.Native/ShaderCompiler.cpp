#include "pch.h"
#include "ShaderCompiler.h"
#include <d3dcompiler.h>

#pragma comment(lib, "d3dcompiler.lib")

using namespace Microsoft::WRL;

namespace MapRender { namespace Native
{
    static std::string Narrow(Platform::String^ s)
    {
        std::string r;
        const wchar_t* p = s->Data();
        for (unsigned i = 0; i < s->Length(); i++) r.push_back(p[i] < 128 ? static_cast<char>(p[i]) : '?');
        return r;
    }

    Platform::Array<uint8>^ ShaderCompiler::Compile(Platform::String^ source, Platform::String^ entryPoint, Platform::String^ profile)
    {
        std::string src = Narrow(source);
        std::string entry = Narrow(entryPoint);
        std::string prof = Narrow(profile);

        ComPtr<ID3DBlob> code;
        ComPtr<ID3DBlob> errors;
        HRESULT hr = D3DCompile(src.c_str(), src.size(), "layer.hlsl", nullptr, nullptr, entry.c_str(), prof.c_str(), 0, 0, &code, &errors);
        if (FAILED(hr) || !code)
        {
            std::string text = "HLSL [" + entry + "/" + prof + "] compile failed (0x";
            char hex[16];
            _snprintf_s(hex, sizeof(hex), _TRUNCATE, "%08X", static_cast<unsigned>(hr));
            text += hex;
            text += ")";
            if (errors)
            {
                text += ": ";
                text.append(static_cast<const char*>(errors->GetBufferPointer()), errors->GetBufferSize());
            }
            std::wstring w(text.begin(), text.end());
            throw ref new Platform::FailureException(ref new Platform::String(w.c_str()));
        }

        auto result = ref new Platform::Array<uint8>(static_cast<unsigned int>(code->GetBufferSize()));
        memcpy(result->Data, code->GetBufferPointer(), code->GetBufferSize());
        return result;
    }
} }
