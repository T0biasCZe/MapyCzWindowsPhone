#include "pch.h"
#include "TextRenderer.h"
#include <d3d11_1.h>
#include <d2d1_1.h>
#include <dwrite.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "d2d1.lib")
#pragma comment(lib, "dwrite.lib")
#pragma comment(lib, "dxgi.lib")

using namespace Microsoft::WRL;

namespace MapRender { namespace Native
{
    static void Check(HRESULT hr)
    {
        if (FAILED(hr)) throw ref new Platform::COMException(hr);
    }

    static const int LabelTargetWidth = 640;
    static const int LabelTargetHeight = 160;
    static const float PaddingPx = 4.0f;
    static const float HaloPx = 2.0f;
    static const float BottomGapPx = 10.0f;

    struct TextRenderer::Impl
    {
        ComPtr<IDWriteFactory> dwrite;
        std::mutex facesLock;
        std::map<std::wstring, ComPtr<IDWriteFontFace>> faces;

        // Offscreen target for labels (created on first use).
        std::mutex labelLock;
        bool labelReady = false;
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11Texture2D> target;
        ComPtr<ID3D11Texture2D> staging;
        ComPtr<ID2D1Factory1> factory;
        ComPtr<ID2D1Device> d2dDevice;
        ComPtr<ID2D1DeviceContext> dc;
        ComPtr<ID2D1Bitmap1> targetBitmap;
        ComPtr<ID2D1SolidColorBrush> brush;

        void EnsureLabelTarget()
        {
            if (labelReady) return;
            D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_9_3, D3D_FEATURE_LEVEL_9_1 };
            D3D_FEATURE_LEVEL got;
            Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 2, D3D11_SDK_VERSION, &device, &got, &context));
            D3D11_TEXTURE2D_DESC desc = {};
            desc.Width = LabelTargetWidth;
            desc.Height = LabelTargetHeight;
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET;
            Check(device->CreateTexture2D(&desc, nullptr, &target));
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            Check(device->CreateTexture2D(&desc, nullptr, &staging));

            D2D1_FACTORY_OPTIONS options = {};
            Check(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof(ID2D1Factory1), &options, reinterpret_cast<void**>(factory.GetAddressOf())));
            ComPtr<IDXGIDevice> dxgiDevice;
            Check(device.As(&dxgiDevice));
            Check(factory->CreateDevice(dxgiDevice.Get(), &d2dDevice));
            Check(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &dc));
            ComPtr<IDXGISurface> surface;
            Check(target.As(&surface));
            D2D1_BITMAP_PROPERTIES1 bp = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96.0f, 96.0f);
            Check(dc->CreateBitmapFromDxgiSurface(surface.Get(), &bp, &targetBitmap));
            dc->SetTarget(targetBitmap.Get());
            dc->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            Check(dc->CreateSolidColorBrush(D2D1::ColorF(1, 1, 1, 1), &brush));
            labelReady = true;
        }

        TextBitmap^ ReadBack(int width, int height)
    {
        context->CopyResource(staging.Get(), target.Get());
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        auto pixels = ref new Platform::Array<int>(static_cast<unsigned>(width) * static_cast<unsigned>(height));
        const unsigned char* src = static_cast<const unsigned char*>(mapped.pData);
        for (int row = 0; row < height; row++)
        {
            memcpy(pixels->Data + static_cast<size_t>(row) * width, src, static_cast<size_t>(width) * 4);
            src += mapped.RowPitch;
        }
        context->Unmap(staging.Get(), 0);
        auto result = ref new TextBitmap();
        result->Width = width;
        result->Height = height;
        result->Pixels = pixels;
        return result;
    }

        ComPtr<IDWriteFontFace> SystemFace(bool bold, bool italic)
        {
            ComPtr<IDWriteFontCollection> collection;
            Check(dwrite->GetSystemFontCollection(&collection, FALSE));
            UINT32 index = 0;
            BOOL exists = FALSE;
            collection->FindFamilyName(L"Segoe WP", &index, &exists);
            if (!exists) collection->FindFamilyName(L"Segoe UI", &index, &exists);
            if (!exists) index = 0;
            ComPtr<IDWriteFontFamily> family;
            Check(collection->GetFontFamily(index, &family));
            ComPtr<IDWriteFont> font;
            Check(family->GetFirstMatchingFont(bold ? DWRITE_FONT_WEIGHT_BOLD : DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL, &font));
            ComPtr<IDWriteFontFace> face;
            Check(font->CreateFontFace(&face));
            return face;
        }

        ComPtr<IDWriteFontFace> Resolve(Platform::String^ nameHandle)
        {
            std::wstring name = nameHandle != nullptr ? std::wstring(nameHandle->Data()) : std::wstring();
            std::lock_guard<std::mutex> guard(facesLock);
            auto it = faces.find(name);
            if (it != faces.end()) return it->second;
            // Not registered (or its file did not open): the system font, bold / italic by the name.
            ComPtr<IDWriteFontFace> face = SystemFace(name.find(L"Bold") != std::wstring::npos, name.find(L"Italic") != std::wstring::npos);
            faces[name] = face;
            return face;
        }
    };

    TextRenderer::TextRenderer()
    {
        m_impl = new Impl();
        try
        {
            Check(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory), reinterpret_cast<IUnknown**>(m_impl->dwrite.GetAddressOf())));
        }
        catch (...)
        {
            delete m_impl;
            m_impl = nullptr;
            throw;
        }
    }

    TextRenderer::~TextRenderer()
    {
        delete m_impl;
        m_impl = nullptr;
    }

    bool TextRenderer::LoadFace(Platform::String^ name, Platform::String^ path)
    {
        try
        {
            ComPtr<IDWriteFontFile> file;
            if (FAILED(m_impl->dwrite->CreateFontFileReference(path->Data(), nullptr, &file))) return false;
            BOOL supported = FALSE;
            DWRITE_FONT_FILE_TYPE fileType;
            DWRITE_FONT_FACE_TYPE faceType;
            UINT32 count = 0;
            if (FAILED(file->Analyze(&supported, &fileType, &faceType, &count)) || !supported) return false;
            IDWriteFontFile* files[] = { file.Get() };
            ComPtr<IDWriteFontFace> face;
            if (FAILED(m_impl->dwrite->CreateFontFace(faceType, 1, files, 0, DWRITE_FONT_SIMULATIONS_NONE, &face))) return false;
            std::lock_guard<std::mutex> guard(m_impl->facesLock);
            m_impl->faces[std::wstring(name->Data())] = face;
            return true;
        }
        catch (Platform::Exception^)
        {
            return false;
        }
    }

    GlyphResult^ TextRenderer::Rasterize(Platform::String^ faceName, float size, int codepoint)
    {
        if (size <= 0.0f || codepoint <= 32) return nullptr;
        ComPtr<IDWriteFontFace> face = m_impl->Resolve(faceName);

        UINT32 cp = static_cast<UINT32>(codepoint);
        UINT16 glyph = 0;
        if (FAILED(face->GetGlyphIndices(&cp, 1, &glyph)) || glyph == 0) return nullptr;

        DWRITE_FONT_METRICS fontMetrics;
        face->GetMetrics(&fontMetrics);
        DWRITE_GLYPH_METRICS gm;
        if (FAILED(face->GetDesignGlyphMetrics(&glyph, 1, &gm, FALSE))) return nullptr;
        float advance = gm.advanceWidth * size / fontMetrics.designUnitsPerEm;

        DWRITE_GLYPH_RUN run = {};
        run.fontFace = face.Get();
        run.fontEmSize = size;
        run.glyphCount = 1;
        run.glyphIndices = &glyph;
        run.glyphAdvances = &advance;
        run.glyphOffsets = nullptr;
        run.isSideways = FALSE;
        run.bidiLevel = 0;

        ComPtr<IDWriteGlyphRunAnalysis> analysis;
        if (FAILED(m_impl->dwrite->CreateGlyphRunAnalysis(&run, 1.0f, nullptr, DWRITE_RENDERING_MODE_NATURAL, DWRITE_MEASURING_MODE_NATURAL, 0.0f, 0.0f, &analysis)))
            return nullptr;

        // ClearType 3x1 averaged to grayscale is the combination that gives real antialiasing (see the WinRT rasteriser's notes).
        RECT bounds = {};
        DWRITE_TEXTURE_TYPE type = DWRITE_TEXTURE_CLEARTYPE_3x1;
        int bytesPerPixel = 3;
        if (FAILED(analysis->GetAlphaTextureBounds(type, &bounds)))
        {
            type = DWRITE_TEXTURE_ALIASED_1x1;
            bytesPerPixel = 1;
            if (FAILED(analysis->GetAlphaTextureBounds(type, &bounds))) return nullptr;
        }
        int w = bounds.right - bounds.left;
        int h = bounds.bottom - bounds.top;
        if (w <= 0 || h <= 0) return nullptr;

        std::vector<BYTE> raw(static_cast<size_t>(w) * h * bytesPerPixel);
        if (FAILED(analysis->CreateAlphaTexture(type, &bounds, raw.data(), static_cast<UINT32>(raw.size())))) return nullptr;

        auto result = ref new GlyphResult();
        auto coverage = ref new Platform::Array<uint8>(static_cast<unsigned>(w) * h);
        uint8* dst = coverage->Data;
        for (int i = 0; i < w * h; i++)
        {
            if (bytesPerPixel == 3) dst[i] = static_cast<uint8>((raw[i * 3] + raw[i * 3 + 1] + raw[i * 3 + 2]) / 3);
            else dst[i] = raw[i];
        }
        result->Width = w;
        result->Height = h;
        result->BearingX = static_cast<float>(bounds.left);
        result->BearingY = static_cast<float>(-bounds.top);
        result->Advance = advance;
        result->Coverage = coverage;
        return result;
    }

    float TextRenderer::MeasureAdvance(Platform::String^ faceName, float size, int codepoint)
    {
        ComPtr<IDWriteFontFace> face = m_impl->Resolve(faceName);
        UINT32 cp = static_cast<UINT32>(codepoint);
        UINT16 glyph = 0;
        if (FAILED(face->GetGlyphIndices(&cp, 1, &glyph)) || glyph == 0) return 0.0f;
        DWRITE_FONT_METRICS fontMetrics;
        face->GetMetrics(&fontMetrics);
        DWRITE_GLYPH_METRICS gm;
        if (FAILED(face->GetDesignGlyphMetrics(&glyph, 1, &gm, FALSE))) return 0.0f;
        return gm.advanceWidth * size / fontMetrics.designUnitsPerEm;
    }

    static ComPtr<IDWriteTextFormat> MakeFormat(IDWriteFactory* dwrite, DWRITE_FONT_WEIGHT weight, float size)
    {
        ComPtr<IDWriteTextFormat> format;
        Check(dwrite->CreateTextFormat(L"Segoe WP", nullptr, weight, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, size, L"cs-cz", &format));
        return format;
    }

    static ComPtr<IDWriteTextLayout> MakeLayout(IDWriteFactory* dwrite, Platform::String^ text, IDWriteTextFormat* format, DWRITE_TEXT_METRICS* metrics)
    {
        ComPtr<IDWriteTextLayout> layout;
        Check(dwrite->CreateTextLayout(text->Data(), text->Length(), format, 600.0f, 100.0f, &layout));
        Check(layout->GetMetrics(metrics));
        return layout;
    }

    // Halo = the text drawn in 8 directions in white behind the ink, so the label reads over any terrain colour (the same trick as the 2D map's labels).
    static void DrawHaloed(ID2D1DeviceContext* dc, ID2D1SolidColorBrush* brush, IDWriteTextLayout* layout, float x, float y)
    {
        brush->SetColor(D2D1::ColorF(1, 1, 1, 1));
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (dx != 0 || dy != 0)
                    dc->DrawTextLayout(D2D1::Point2F(x + dx * HaloPx, y + dy * HaloPx), layout, brush);
        brush->SetColor(D2D1::ColorF(0.10f, 0.10f, 0.12f, 1.0f));
        dc->DrawTextLayout(D2D1::Point2F(x, y), layout, brush);
    }

    TextBitmap^ TextRenderer::RenderLabel(Platform::String^ title, Platform::String^ altitude, float titleSizePx, float altitudeSizePx)
    {
        std::lock_guard<std::mutex> guard(m_impl->labelLock);
        m_impl->EnsureLabelTarget();

        bool hasTitle = title != nullptr && title->Length() > 0;
        ComPtr<IDWriteTextFormat> titleFormat = MakeFormat(m_impl->dwrite.Get(), DWRITE_FONT_WEIGHT_BOLD, titleSizePx);
        ComPtr<IDWriteTextFormat> altitudeFormat = MakeFormat(m_impl->dwrite.Get(), DWRITE_FONT_WEIGHT_NORMAL, altitudeSizePx);
        DWRITE_TEXT_METRICS tm = {}, am = {};
        ComPtr<IDWriteTextLayout> titleLayout;
        if (hasTitle) titleLayout = MakeLayout(m_impl->dwrite.Get(), title, titleFormat.Get(), &tm);
        ComPtr<IDWriteTextLayout> altitudeLayout = MakeLayout(m_impl->dwrite.Get(), altitude, altitudeFormat.Get(), &am);

        float titleW = hasTitle ? tm.width : 0.0f, titleH = hasTitle ? tm.height : 0.0f;
        float contentW = (std::max)(titleW, am.width);
        float contentH = titleH + am.height;
        int width = static_cast<int>(ceilf(contentW + 2 * (PaddingPx + HaloPx)));
        int height = static_cast<int>(ceilf(contentH + 2 * (PaddingPx + HaloPx) + BottomGapPx));
        width = (std::min)(width, LabelTargetWidth);
        height = (std::min)(height, LabelTargetHeight);

        m_impl->dc->BeginDraw();
        m_impl->dc->Clear(D2D1::ColorF(0, 0, 0, 0));
        float top = PaddingPx + HaloPx;
        if (hasTitle) DrawHaloed(m_impl->dc.Get(), m_impl->brush.Get(), titleLayout.Get(), (width - titleW) * 0.5f, top);
        DrawHaloed(m_impl->dc.Get(), m_impl->brush.Get(), altitudeLayout.Get(), (width - am.width) * 0.5f, top + titleH);
        Check(m_impl->dc->EndDraw());
        return m_impl->ReadBack(width, height);
    }

    TextBitmap^ TextRenderer::RenderSingleLine(Platform::String^ text, float sizePx)
    {
        std::lock_guard<std::mutex> guard(m_impl->labelLock);
        m_impl->EnsureLabelTarget();

        ComPtr<IDWriteTextFormat> format = MakeFormat(m_impl->dwrite.Get(), DWRITE_FONT_WEIGHT_SEMI_BOLD, sizePx);
        DWRITE_TEXT_METRICS tm = {};
        ComPtr<IDWriteTextLayout> layout = MakeLayout(m_impl->dwrite.Get(), text, format.Get(), &tm);
        const float gap = 4.0f;
        int width = static_cast<int>(ceilf(tm.width + 2 * (PaddingPx + HaloPx)));
        int height = static_cast<int>(ceilf(tm.height + 2 * (PaddingPx + HaloPx) + gap));
        width = (std::min)(width, LabelTargetWidth);
        height = (std::min)(height, LabelTargetHeight);

        m_impl->dc->BeginDraw();
        m_impl->dc->Clear(D2D1::ColorF(0, 0, 0, 0));
        DrawHaloed(m_impl->dc.Get(), m_impl->brush.Get(), layout.Get(), (width - tm.width) * 0.5f, PaddingPx + HaloPx);
        Check(m_impl->dc->EndDraw());
        return m_impl->ReadBack(width, height);
    }
} }
