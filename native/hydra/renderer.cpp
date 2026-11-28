#include <windows.h>

#include <pxr/base/gf/half.h>
#include <pxr/imaging/hd/camera.h>
#include <pxr/imaging/hd/renderBuffer.h>
#include <pxr/imaging/hd/renderIndex.h>
#include <pxr/imaging/hd/renderPass.h>
#include <pxr/imaging/hd/renderPassState.h>
#include <pxr/imaging/hd/rendererPlugin.h>
#include <pxr/imaging/hd/rendererPluginRegistry.h>
#include <pxr/imaging/hd/resourceRegistry.h>
#include <pxr/imaging/hd/tokens.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <vector>

PXR_NAMESPACE_OPEN_SCOPE
namespace {
bool IsColorAov(const TfToken& name) {
    // husk uses the product channel name for its AOV binding.
    static const TfToken beauty("C");
    return name == HdAovTokens->color || name == beauty;
}

class AovLibrary {
public:
    using Readback = int (*)(uint32_t, uint32_t, uint8_t*, size_t, int);

    AovLibrary() {
        HMODULE ownModule = nullptr;
        static int moduleAnchor;
        wchar_t path[32768];
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                    GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                reinterpret_cast<LPCWSTR>(&moduleAnchor), &ownModule)) {
            return;
        }
        const DWORD length = GetModuleFileNameW(ownModule, path, ARRAYSIZE(path));
        if (!length || length == ARRAYSIZE(path)) {
            return;
        }
        const auto dll = std::filesystem::path(path).parent_path() / L"DXSharp.HydraProbe.dll";
        // NativeAOT libraries remain loaded for the lifetime of the process.
        const HMODULE library = LoadLibraryExW(dll.c_str(), nullptr,
                                             LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR |
                                                 LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (library) {
            const auto abi = reinterpret_cast<int (*)()>(GetProcAddress(library, "dxsharp_probe_abi"));
            if (abi && abi() == 1) {
                readback = reinterpret_cast<Readback>(GetProcAddress(library, "dxsharp_probe_rgba"));
            }
        }
    }

    Readback readback = nullptr;
};

const AovLibrary& GetAovLibrary() {
    static const AovLibrary library;
    return library;
}

class RenderBuffer final : public HdRenderBuffer {
public:
    explicit RenderBuffer(const SdfPath& id) : HdRenderBuffer(id) {}

    bool Allocate(const GfVec3i& size, HdFormat format, bool multisampled) override {
        if (size[0] <= 0 || size[1] <= 0 || size[0] > 2048 || size[1] > 2048 ||
            size[2] != 1 ||
            (format != HdFormatUNorm8Vec4 && format != HdFormatFloat32Vec4 &&
             format != HdFormatFloat32Vec3 && format != HdFormatFloat32 &&
             format != HdFormatFloat16Vec4 && format != HdFormatFloat16Vec3)) {
            TF_RUNTIME_ERROR("DXSharp cannot allocate a %d x %d x %d AOV with format %d",
                             size[0], size[1], size[2], static_cast<int>(format));
            return false;
        }
        std::scoped_lock lock(_mutex);
        if (_maps) {
            return false;
        }
        _size = size;
        _format = format;
        _multisampled = multisampled;
        const auto count = static_cast<size_t>(size[0]) * size[1];
        const auto components = count * HdGetComponentCount(format);
        const bool half = format == HdFormatFloat16Vec4 || format == HdFormatFloat16Vec3;
        _bytes.assign(format == HdFormatUNorm8Vec4 ? count * 4 : 0, 0);
        _halves.assign(half ? components : 0, GfHalf(0.0f));
        _floats.assign(half || format == HdFormatUNorm8Vec4 ? 0 : components, 0);
        _converged = false;
        return true;
    }

    unsigned int GetWidth() const override { return _size[0]; }
    unsigned int GetHeight() const override { return _size[1]; }
    unsigned int GetDepth() const override { return _size[2]; }
    HdFormat GetFormat() const override { return _format; }
    bool IsMultiSampled() const override { return _multisampled; }
    // A constant clear has identical samples, so the buffer stores the resolved value directly.
    void Resolve() override {}
    bool IsConverged() const override { return _converged; }

    void* Map() override {
        std::scoped_lock lock(_mutex);
        ++_maps;
        if (_format == HdFormatUNorm8Vec4) {
            return _bytes.data();
        }
        if (_format == HdFormatFloat16Vec4 || _format == HdFormatFloat16Vec3) {
            return _halves.data();
        }
        return _floats.data();
    }
    void Unmap() override {
        std::scoped_lock lock(_mutex);
        --_maps;
    }
    bool IsMapped() const override {
        std::scoped_lock lock(_mutex);
        return _maps != 0;
    }

    bool Render(const TfToken& name) {
        std::scoped_lock lock(_mutex);
        if (_converged) {
            return true;
        }
        if (_maps) {
            return false;
        }
        if (_format == HdFormatInvalid) {
            _converged = true;
            return true;
        }
        if (IsColorAov(name) && _format != HdFormatFloat32) {
            const auto readback = GetAovLibrary().readback;
            const auto pixels = static_cast<size_t>(GetWidth()) * GetHeight();
            std::vector<uint8_t> rgba(_bytes.empty() ? pixels * 4 : 0);
            auto* output = _bytes.empty() ? rgba.data() : _bytes.data();
            const int result = readback ? readback(GetWidth(), GetHeight(), output, pixels * 4, 1) : -1;
            if (result != 0) {
                TF_RUNTIME_ERROR("DXSharp D3D12 AOV readback failed (0x%08x)", static_cast<unsigned int>(result));
            } else if (!rgba.empty()) {
                const auto channels = HdGetComponentCount(_format);
                for (size_t pixel = 0; pixel < pixels; ++pixel) {
                    for (size_t channel = 0; channel < channels; ++channel) {
                        const auto index = pixel * channels + channel;
                        const float value = rgba[pixel * 4 + channel] / 255.0f;
                        if (_halves.empty()) {
                            _floats[index] = value;
                        } else {
                            _halves[index] = GfHalf(value);
                        }
                    }
                }
            }
        } else if (name == HdAovTokens->depth || name == HdAovTokens->depthStencil) {
            std::fill(_floats.begin(), _floats.end(), 1.0f);
        }
        _converged = true;
        return true;
    }

private:
    void _Deallocate() override {
        std::scoped_lock lock(_mutex);
        _size = GfVec3i(0);
        _format = HdFormatInvalid;
        _multisampled = false;
        _bytes.clear();
        _halves.clear();
        _floats.clear();
        _converged = false;
    }

    GfVec3i _size{0};
    HdFormat _format = HdFormatInvalid;
    bool _multisampled = false;
    std::vector<uint8_t> _bytes;
    std::vector<GfHalf> _halves;
    std::vector<float> _floats;
    mutable std::mutex _mutex;
    unsigned int _maps = 0;
    std::atomic<bool> _converged{false};
};

class RenderPass final : public HdRenderPass {
public:
    using HdRenderPass::HdRenderPass;
    bool IsConverged() const override { return _converged; }

private:
    void _Execute(const HdRenderPassStateSharedPtr& state, const TfTokenVector&) override {
        bool converged = true;
        for (const auto& binding : state->GetAovBindings()) {
            auto* buffer = binding.renderBuffer;
            if (!buffer && !binding.renderBufferId.IsEmpty()) {
                buffer = static_cast<HdRenderBuffer*>(
                    GetRenderIndex()->GetBprim(HdPrimTypeTokens->renderBuffer, binding.renderBufferId));
            }
            if (auto* target = dynamic_cast<RenderBuffer*>(buffer)) {
                converged = target->Render(binding.aovName) && converged;
            }
        }
        _converged = converged;
    }

    std::atomic<bool> _converged{false};
};

class RenderDelegate final : public HdRenderDelegate {
public:
    explicit RenderDelegate(const HdRenderSettingsMap& settings) : HdRenderDelegate(settings) {}

    const TfTokenVector& GetSupportedRprimTypes() const override {
        static const TfTokenVector types;
        return types;
    }
    const TfTokenVector& GetSupportedSprimTypes() const override {
        static const TfTokenVector types{HdPrimTypeTokens->camera};
        return types;
    }
    const TfTokenVector& GetSupportedBprimTypes() const override {
        static const TfTokenVector types{HdPrimTypeTokens->renderBuffer};
        return types;
    }
    HdResourceRegistrySharedPtr GetResourceRegistry() const override { return _registry; }
    HdRenderPassSharedPtr CreateRenderPass(HdRenderIndex* index, const HdRprimCollection& collection) override {
        return std::make_shared<RenderPass>(index, collection);
    }
    HdInstancer* CreateInstancer(HdSceneDelegate*, const SdfPath&) override { return nullptr; }
    void DestroyInstancer(HdInstancer*) override {}
    HdRprim* CreateRprim(const TfToken&, const SdfPath&) override { return nullptr; }
    void DestroyRprim(HdRprim*) override {}
    HdSprim* CreateSprim(const TfToken& type, const SdfPath& id) override {
        return type == HdPrimTypeTokens->camera ? new HdCamera(id) : nullptr;
    }
    HdSprim* CreateFallbackSprim(const TfToken& type) override { return CreateSprim(type, SdfPath()); }
    void DestroySprim(HdSprim* prim) override { delete prim; }
    HdBprim* CreateBprim(const TfToken& type, const SdfPath& id) override {
        return type == HdPrimTypeTokens->renderBuffer ? new RenderBuffer(id) : nullptr;
    }
    HdBprim* CreateFallbackBprim(const TfToken& type) override { return CreateBprim(type, SdfPath()); }
    void DestroyBprim(HdBprim* prim) override { delete prim; }
    void CommitResources(HdChangeTracker*) override {}
    HdAovDescriptor GetDefaultAovDescriptor(const TfToken& name) const override {
        if (IsColorAov(name)) {
            return {HdFormatFloat32Vec4, false, VtValue(GfVec4f(0))};
        }
        if (name == HdAovTokens->depth || name == HdAovTokens->depthStencil) {
            return {HdFormatFloat32, false, VtValue(1.0f)};
        }
        return {};
    }

private:
    HdResourceRegistrySharedPtr _registry = std::make_shared<HdResourceRegistry>();
};
}

class DXSharpRendererPlugin final : public HdRendererPlugin {
public:
    bool IsSupported(const HdRendererCreateArgs&, std::string* reason) const override {
        const bool supported = IsSupported(true);
        if (!supported && reason) {
            *reason = "The DXSharp NativeAOT DLL or its expected ABI is missing.";
        }
        return supported;
    }
    bool IsSupported(bool) const override { return GetAovLibrary().readback != nullptr; }
    HdRenderDelegate* CreateRenderDelegate() override { return CreateRenderDelegate({}); }
    HdRenderDelegate* CreateRenderDelegate(const HdRenderSettingsMap& settings) override {
        return new RenderDelegate(settings);
    }
    void DeleteRenderDelegate(HdRenderDelegate* delegate) override { delete delegate; }
};

TF_REGISTRY_FUNCTION(TfType) {
    HdRendererPluginRegistry::Define<DXSharpRendererPlugin>();
}
PXR_NAMESPACE_CLOSE_SCOPE
