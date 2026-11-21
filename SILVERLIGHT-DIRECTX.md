# DirectX in a Windows Phone 8.1 *Silverlight* app: what works, what does not, what needs C++

Status: measured on a Lumia 1020 (WP8.1, Silverlight 8.1 app) on 2026-11-13. Every line marked **[V]** was run on the device;
lines marked **[U]** come from SDK headers or documentation and were not run.

The test code lives in the GpxSkiTracker solution (`GpxSkiTracker\Experiments\SlNativeTest`, not in this repo):

| Project | What it proves |
|---|---|
| `ProbeD3D`, `ProbeDWrite`, `ProbeD2D`, `ProbeCompiler` | each native API on its own, one DLL per API, so a missing system DLL only breaks its own test |
| `ProbeHybrid` + `SlNativeTest\HybridRenderer.cs` | the full chain: native `DrawingSurface` content provider, managed SharpDX 2.6.3 drawing, native Direct2D/DirectWrite drawing into a SharpDX texture on the same device |

## 1. Why this matters

The tracker (GpxSkiTracker) has to keep logging GPS every second with the phone locked or the app in the background. A WinRT (wpa81)
app is suspended in that situation; a Silverlight 8.1 app is not (`ExecutionType LocationTracking`, `RunningInBackground`). The
WinRT alternatives were tried on the same phone and failed (Geolocator, silent-audio keep-alive, `DeviceUseTrigger`). So the
vector map renderer has to run **inside a Silverlight 8.1 app**.

## 2. What works

### Native code (C++/CX WinRT component loaded by the Silverlight app)

| API | Result | Notes |
|---|---|---|
| `D3D11CreateDevice` with `BGRA_SUPPORT` | **[V]** OK | feature level `0x9300` (9_3). Request `{9_3, 9_1}`. |
| `DWriteCreateFactory`, system font collection | **[V]** OK | 43 families; "Segoe WP" present; `CreateTextFormat`/`CreateTextLayout` with Czech text; `GetMetrics` returns sensible sizes |
| `D2D1CreateFactory(ID2D1Factory1)` | **[V]** OK | single-threaded factory |
| `ID2D1Factory1::CreateDevice(IDXGIDevice)` + `CreateDeviceContext` | **[V]** OK | D2D 1.1 device context, same recipe as `D2DDeviceHost` |
| `CreateBitmapFromDxgiSurface` onto a D3D11 texture | **[V]** OK | `D2D1_BITMAP_OPTIONS_TARGET \| CANNOT_DRAW`, `B8G8R8A8_UNORM`, premultiplied |
| Fill, `DrawGeometry` with custom dash stroke style, round caps/joins, `DrawText` | **[V]** OK | read back through a staging texture: red fill pixel `0xFFFF0000`, 9019 non-empty pixels, 2258 of them in the text band |
| 500 dashed `DrawGeometry` calls in one `BeginDraw` | **[V]** 297.7 ms | CPU submit time only, GPU not waited for; not compared with the WinRT build |
| `D3DCompile` (`vs_4_0_level_9_3`, `ps_4_0_level_9_3`) at run time | **[V]** OK | 1116 B / 928 B of bytecode |
| `d3d11_1.h`, `d2d1_1.h`/`d2d1_2.h`, `dwrite_1.h`/`dwrite_2.h`, `d3dcompiler.h` + import libs | **[V]** build | all resolve in the Silverlight 8.1 C++ project type; Microsoft's own D3DInterop template links `d2d1.lib` and `dwrite.lib` |

### DrawingSurface (how D3D output gets on screen)

| Item | Result | Notes |
|---|---|---|
| Native content provider (`IDrawingSurfaceContentProviderNative`) | **[V]** OK | `Connect` -> `PrepareResources` -> `GetTexture` per frame; `Disconnect` not seen during the test |
| `IDrawingSurfaceRuntimeHostNative::CreateSynchronizedTexture` | **[V]** OK **only if** the texture has `D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX \| SHARED_NTHANDLE` | without those flags it returns `E_INVALIDARG` (0x80070057) |
| `BeginDraw`/`EndDraw` on the synchronized texture, `RequestAdditionalFrame` | **[V]** OK | continuous rendering, about 45 fps with a trivial managed scene |
| Surface size | **[V]** | first `Connect` happens before layout (surface 0x0); real size arrived in `GetTexture` as 768x1280 on the 1020 |
| Calling a managed delegate from the render thread | **[V]** OK | no deadlock; every callback returned |

### Managed code (SharpDX **2.6.3**, `Bin\DirectX11_1-WP8-ARM` / `-x86` from the NuGet package)

| Item | Result | Notes |
|---|---|---|
| `SharpDX.dll`, `SharpDX.DXGI.dll`, `SharpDX.Direct3D11.dll` in a Silverlight 8.1 project | **[V]** OK | target `WindowsPhone`, mscorlib 2.0.5.0 |
| Wrapping native pointers: `new Device(IntPtr)`, `DeviceContext`, `RenderTargetView` | **[V]** OK | the native side AddRefs before the call, managed disposes |
| Creating shaders from `byte[]`, `InputLayout`, vertex buffer, `SamplerState`, `RasterizerState`, `Texture2D`, `ShaderResourceView`; `Draw` | **[V]** OK | |
| Sharing a managed-created texture with native D2D (`device.NativePointer`, `texture.NativePointer` as `int64`) | **[V]** OK | native D2D drew into it, managed sampled it |

## 3. What does not exist, and the workaround

| Missing in Silverlight | Why | Workaround (verified) |
|---|---|---|
| **Managed Direct2D / DirectWrite** | SharpDX 2.6.3 has no `SharpDX.Direct2D1` in its WP8 (Silverlight) builds; the `wp81` builds are the WinRT profile and do not load in Silverlight; SharpDX 4.2.0 has no Silverlight asset at all (NuGet refuses it) | thin C++/CX component (`ProbeD2D`, `ProbeHybrid.TextureDrawer`): C# passes `int64` device/texture pointers and arrays of points, C++ draws |
| **Managed `D3DCompiler`** | same reason | precompile with `fxc` (`/T vs_4_0_level_9_3`) and embed the bytes (`HybridShaders.cs`); native `D3DCompile` also works if run-time compilation is ever needed |
| **`SwapChainPanel` / `SwapChainBackgroundPanel`** | WinRT XAML only | `DrawingSurface` + native content provider (above) |
| **A content provider written in C#** | `IDrawingSurfaceContentProviderNative` is a native COM interface | write it in C++ (about 150 lines, `ProbeHybrid\Probe.cpp`); managed code gets a per-frame delegate |
| **P/Invoke** | blocked in Silverlight 8.1 without interop unlock | not needed: everything goes through WinRT components. `SharpDX.WP8.Interop` is a native shim SharpDX uses to get function pointers (`CoCreateInstanceFromApp`, `GetProcAddress`, ...) |

## 4. Gotchas found

1. **`SharpDX.WP8.Interop` is not registered automatically.** Add to `Package.appxmanifest` (top-level `Extensions`):
   `<Extension Category="windows.activatableClass.inProcessServer"><InProcessServer><Path>SharpDX.WP8.dll</Path><ActivatableClass ActivatableClassId="SharpDX.WP8.Interop" ThreadingModel="both"/></InProcessServer></Extension>`
   and ship `SharpDX.WP8.dll` and `SharpDX.WP8.winmd` as content. References use `$(Platform)` in the path (`DirectX11_1-WP8-ARM` or `-x86`).
2. **Surface texture must be shared** (see above), or `CreateSynchronizedTexture` fails.
3. **Do not size the texture from the first `Connect`**: the surface is still 0x0; use the size passed to `GetTexture` (or the size the page computes: `ActualWidth * ScaleFactor / 100`).
4. **Feature level 9_3 rules for managed code**: samplers need `MaximumLod = float.MaxValue`, rasterizer needs `IsDepthClipEnabled = true`, shaders must be `*_level_9_3`. **[U]** 9_3 limits (4096 textures, no compute/geometry shaders) are from the D3D documentation.
5. **Build**: C++ components use platform toolset `v120` (VS 2013 must be installed) with an application type of "Windows Phone Silverlight 8.1"; the C# host builds with MSBuild 14. A Silverlight host cannot be built with MSBuild 12 (missing `_GetRecursiveResolvedSDKReferences`).
6. **Debug output**: `Debug.WriteLine` appears in the Visual Studio Output window over USB (Debug configuration only).
7. **Do not override `IntermediateOutputPath` for the whole solution**: the C++ projects share it, the unmerged `.winmd` files land in one folder and every component's winmd then contains every other component's classes (CS0433, duplicate types).
8. **Solution layout**: a C# project with a `ProjectReference` to a `vcxproj` needs the vcxproj built for the same platform (ARM). Map "Any CPU" to ARM for the whole chain, otherwise the packager reports APPX0505.

## 5. Not tested yet

* Device lost / suspend / resume of the `DrawingSurface` (does `Disconnect`/`Connect` come again, are textures still valid?).
* Memory: a Silverlight app has a memory cap, and the tracker, accelerometer log and 3D scene would share one process.
* Throughput of D2D tile rasterisation compared with the current WinRT build, and whether D2D on the same device as the 3D scene stalls frames.
* Multi-threaded D2D (the `D2DDeviceHost.Gate` design); only a single-threaded factory was tried.
* Porting `TerrainRenderer` to the SharpDX 2.6.3 API (struct names such as `RawVector2`/`RawColor4` do not exist in 2.6.3 and are used in about 25 places, almost all in the `D2D*` files).
* Whether the Silverlight 8.1 project can use the newer C# language level that `MapRender.Shared` needs (this repo builds with the VS Insiders Roslyn override).
* Interop unlock was not used for anything above.

## 6. Where the pieces would go in the real app

```
Silverlight 8.1 app (GpxSkiTracker, keeps background GPS)
  C#: Analysis, MapRender.Shared (style, br4, labels), streaming, quadtree, TerrainRenderer (ported to SharpDX 2.6.3)
  C++/CX components:
      HybridHost / content provider      owns D3D device + surface texture, calls the C# frame delegate
      Tile rasteriser                    D2DTileSink equivalent: FillPath / StrokePolyline(dash array) / DrawText
  precompiled shaders (fxc)              level_9_3, embedded as byte[]
```
