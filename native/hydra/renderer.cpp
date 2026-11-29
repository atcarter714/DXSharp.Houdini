#include <windows.h>

#include <pxr/base/gf/half.h>
#include <pxr/imaging/hd/camera.h>
#include <pxr/imaging/hd/instancer.h>
#include <pxr/imaging/hd/mesh.h>
#include <pxr/imaging/hd/meshUtil.h>
#include <pxr/imaging/hd/renderBuffer.h>
#include <pxr/imaging/hd/renderIndex.h>
#include <pxr/imaging/hd/renderPass.h>
#include <pxr/imaging/hd/renderPassState.h>
#include <pxr/imaging/hd/rendererPlugin.h>
#include <pxr/imaging/hd/rendererPluginRegistry.h>
#include <pxr/imaging/hd/resourceRegistry.h>
#include <pxr/imaging/hd/sceneDelegate.h>
#include <pxr/imaging/hd/tokens.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <vector>

PXR_NAMESPACE_OPEN_SCOPE
namespace {
using Vertex = std::array<float, 7>;
using Vertices = std::vector<Vertex>;

bool IsColorAov(const TfToken& name) {
    // husk uses the product channel name for its AOV binding.
    static const TfToken beauty("C");
    return name == HdAovTokens->color || name == beauty;
}

class AovLibrary {
public:
    using Readback = int (*)(uint32_t, uint32_t, uint8_t*, size_t, int);
    using Draw = int (*)(uint32_t, uint32_t, uint8_t*, size_t, int, const Vertex*, int);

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
            if (abi && abi() == 2) {
                readback = reinterpret_cast<Readback>(GetProcAddress(library, "dxsharp_probe_rgba"));
                draw = reinterpret_cast<Draw>(GetProcAddress(library, "dxsharp_render_triangles"));
                drawDepth = reinterpret_cast<Draw>(GetProcAddress(library, "dxsharp_render_depth"));
                drawViewport = reinterpret_cast<Draw>(GetProcAddress(library, "dxsharp_render_viewport"));
            }
        }
    }

    Readback readback = nullptr;
    Draw draw = nullptr;
    Draw drawDepth = nullptr;
    Draw drawViewport = nullptr;
};

const AovLibrary& GetAovLibrary() {
    static const AovLibrary library;
    return library;
}

class PreviewMesh final : public HdMesh {
public:
    explicit PreviewMesh(const SdfPath& id) : HdMesh(id) {}

    HdDirtyBits GetInitialDirtyBitsMask() const override { return HdChangeTracker::AllDirty; }

    void Sync(HdSceneDelegate* scene, HdRenderParam*, HdDirtyBits* dirtyBits,
              const TfToken&) override {
        const auto bits = *dirtyBits;
        _UpdateVisibility(scene, dirtyBits);
        _UpdateInstancer(scene, dirtyBits);
        if (bits & HdChangeTracker::DirtyPoints) {
            const auto points = GetPoints(scene);
            _points = points.IsHolding<VtVec3fArray>() ? points.UncheckedGet<VtVec3fArray>() : VtVec3fArray();
        }
        if (bits & HdChangeTracker::DirtyTopology) {
            _topology = GetMeshTopology(scene);
            HdMeshUtil(&_topology, GetId()).ComputeTriangleIndices(&_triangles, &_faces);
        }
        if (bits & (HdChangeTracker::DirtyTopology | HdChangeTracker::DirtyPrimvar | HdChangeTracker::DirtyNormals)) {
            static const TfToken color("displayColor");
            _colors = ReadStream(scene, color);
            _normals = ReadStream(scene, HdTokens->normals);
        }
        if (bits & HdChangeTracker::DirtyTransform) {
            _transform = scene->GetTransform(GetId());
        }
        *dirtyBits = HdChangeTracker::Clean;
    }

    void AppendVertices(const GfMatrix4d& view, const GfMatrix4d& projection, Vertices& out) const {
        if (!IsVisible() || !GetInstancerId().IsEmpty()) {
            return;
        }
        const auto modelView = _transform * view;
        const GfVec3d light = GfVec3d(-0.35, 0.55, 1.0).GetNormalized();
        const auto normalTransform = modelView.GetInverse().GetTranspose();
        for (size_t face = 0; face < _triangles.size(); ++face) {
            const auto& triangle = _triangles[face];
            if (std::any_of(triangle.data(), triangle.data() + 3, [&](int index) {
                    return index < 0 || static_cast<size_t>(index) >= _points.size();
                })) {
                continue;
            }
            const auto a = modelView.Transform(GfVec3d(_points[triangle[0]]));
            const auto b = modelView.Transform(GfVec3d(_points[triangle[1]]));
            const auto c = modelView.Transform(GfVec3d(_points[triangle[2]]));
            auto normal = GfCross(b - a, c - a).GetNormalized();
            // Orient the flat normal toward the camera for a two-sided preview.
            if (GfDot(normal, -(a + b + c)) < 0) {
                normal = -normal;
            }
            int corner = 0;
            for (const auto& point : {a, b, c}) {
                const int index = triangle[corner];
                const size_t coarseFace = HdMeshUtil::DecodeFaceIndexFromCoarseFaceParam(_faces[face]);
                auto n = normalTransform.TransformDir(GfVec3d(_normals.Sample(index, coarseFace, face * 3 + corner, GfVec3f(0))));
                if (n.GetLengthSq() < 1e-12) n = normal;
                else n.Normalize();
                const auto shade = static_cast<float>(0.24 + 0.76 * std::max(0.0, GfDot(n, light)));
                const auto color = _colors.Sample(index, coarseFace, face * 3 + corner, GfVec3f(.48f, .72f, 1.f)) * shade;
                ++corner;
                const auto clip = GfVec4d(point[0], point[1], point[2], 1.0) * projection;
                // Hydra uses the OpenGL clip depth range. D3D12 uses zero to W.
                out.push_back({static_cast<float>(clip[0]), static_cast<float>(clip[1]),
                               static_cast<float>((clip[2] + clip[3]) * 0.5),
                               static_cast<float>(clip[3]), color[0], color[1], color[2]});
            }
        }
    }

private:
    struct Stream {
        HdInterpolation interpolation = HdInterpolationConstant;
        VtVec3fArray values;
        GfVec3f Sample(size_t point, size_t face, size_t corner, GfVec3f fallback) const {
            size_t index = 0;
            switch (interpolation) {
            case HdInterpolationUniform: index = face; break;
            case HdInterpolationVertex:
            case HdInterpolationVarying: index = point; break;
            case HdInterpolationFaceVarying: index = corner; break;
            default: break;
            }
            return index < values.size() ? values[index] : fallback;
        }
    };
    Stream ReadStream(HdSceneDelegate* scene, const TfToken& name) const {
        for (auto rate : {HdInterpolationFaceVarying, HdInterpolationVertex, HdInterpolationVarying,
                          HdInterpolationUniform, HdInterpolationConstant}) {
            auto descriptors = scene->GetPrimvarDescriptors(GetId(), rate);
            if (std::none_of(descriptors.begin(), descriptors.end(), [&](const auto& d) { return d.name == name; }))
                continue;
            auto value = scene->Get(GetId(), name);
            if (!value.IsHolding<VtVec3fArray>()) continue;
            if (rate == HdInterpolationFaceVarying) {
                const auto& values = value.UncheckedGet<VtVec3fArray>();
                VtValue expanded;
                const auto result = HdMeshUtil(&_topology, GetId()).ComputeTriangulatedFaceVaryingPrimvar(
                    values.cdata(), static_cast<int>(values.size()), HdTypeFloatVec3, &expanded);
                if (result == HdMeshComputationResult::Success &&
                    expanded.IsHolding<VtVec3fArray>()) value = std::move(expanded);
                else if (result != HdMeshComputationResult::Unchanged ||
                    values.size() != _triangles.size() * 3) continue;
            }
            return {rate, value.UncheckedGet<VtVec3fArray>()};
        }
        return {};
    }
    HdDirtyBits _PropagateDirtyBits(HdDirtyBits bits) const override { return bits; }
    void _InitRepr(const TfToken&, HdDirtyBits*) override {}

    GfMatrix4d _transform{1.0};
    VtVec3fArray _points;
    VtVec3iArray _triangles;
    VtIntArray _faces;
    HdMeshTopology _topology;
    Stream _colors, _normals;
};

class RenderBuffer final : public HdRenderBuffer {
public:
    explicit RenderBuffer(const SdfPath& id) : HdRenderBuffer(id) {}

    bool Allocate(const GfVec3i& size, HdFormat format, bool multisampled) override {
        // The free camera uses the viewport dimensions, which can exceed UHD width.
        if (size[0] <= 0 || size[1] <= 0 || size[0] > 8192 || size[1] > 8192 ||
            static_cast<int64_t>(size[0]) * size[1] > 16 * 1024 * 1024 ||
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
    // The preview stores a single resolved sample per pixel.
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

    bool Render(const TfToken& name, const std::shared_ptr<const Vertices>& vertices, bool viewport) {
        std::scoped_lock lock(_mutex);
        const bool color = IsColorAov(name) && _format != HdFormatFloat32;
        const bool depth = _format == HdFormatFloat32 &&
            (HdAovHasDepthSemantic(name) || HdAovHasDepthStencilSemantic(name));
        if (_converged && ((!color && !depth) || (_renderedVertices == vertices && (!color || _viewport == viewport)))) {
            return true;
        }
        if (_maps) {
            _converged = false;
            return false;
        }
        if (_format == HdFormatInvalid) {
            _converged = true;
            return true;
        }
        if (color) {
            const auto& library = GetAovLibrary();
            const auto pixels = static_cast<size_t>(GetWidth()) * GetHeight();
            std::vector<uint8_t> rgba(_bytes.empty() ? pixels * 4 : 0);
            auto* output = _bytes.empty() ? rgba.data() : _bytes.data();
            const int result = viewport
                ? library.drawViewport(GetWidth(), GetHeight(), output, pixels * 4, 1, vertices->data(),
                                       static_cast<int>(vertices->size()))
                : vertices->empty()
                ? library.readback(GetWidth(), GetHeight(), output, pixels * 4, 1)
                : library.draw(GetWidth(), GetHeight(), output, pixels * 4, 1, vertices->data(),
                               static_cast<int>(vertices->size()));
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
            _renderedVertices = vertices;
            _viewport = viewport;
        } else if (depth) {
            std::fill(_floats.begin(), _floats.end(), 1.0f);
            if (!vertices->empty()) {
                auto* output = reinterpret_cast<uint8_t*>(_floats.data());
                const int result = GetAovLibrary().drawDepth(GetWidth(), GetHeight(), output,
                    _floats.size() * sizeof(float), 1, vertices->data(), static_cast<int>(vertices->size()));
                if (result != 0) {
                    TF_RUNTIME_ERROR("DXSharp depth readback failed (0x%08x)", static_cast<unsigned int>(result));
                }
            }
            _renderedVertices = vertices;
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
        _renderedVertices.reset();
        _converged = false;
    }

    GfVec3i _size{0};
    HdFormat _format = HdFormatInvalid;
    bool _multisampled = false;
    std::vector<uint8_t> _bytes;
    std::vector<GfHalf> _halves;
    std::vector<float> _floats;
    std::shared_ptr<const Vertices> _renderedVertices;
    bool _viewport = false;
    mutable std::mutex _mutex;
    unsigned int _maps = 0;
    std::atomic<bool> _converged{false};
};

class RenderPass final : public HdRenderPass {
public:
    using HdRenderPass::HdRenderPass;
    bool IsConverged() const override { return _converged; }

private:
    void _Execute(const HdRenderPassStateSharedPtr& state, const TfTokenVector& tags) override {
        Vertices vertices;
        const auto view = state->GetWorldToViewMatrix();
        const auto projection = state->GetProjectionMatrix();
        const auto& collection = GetRprimCollection();
        const auto& roots = collection.GetRootPaths();
        const auto& excludes = collection.GetExcludePaths();
        for (const auto& id : GetRenderIndex()->GetRprimIds()) {
            const auto hasPrefix = [&](const SdfPath& path) { return id.HasPrefix(path); };
            if ((!roots.empty() && std::none_of(roots.begin(), roots.end(), hasPrefix)) ||
                std::any_of(excludes.begin(), excludes.end(), hasPrefix)) {
                continue;
            }
            if (const auto* mesh = dynamic_cast<const PreviewMesh*>(GetRenderIndex()->GetRprim(id))) {
                if (tags.empty() || std::find(tags.begin(), tags.end(), mesh->GetRenderTag()) != tags.end()) {
                    mesh->AppendVertices(view, projection, vertices);
                }
            }
        }
        if (!_vertices || *_vertices != vertices) {
            _vertices = std::make_shared<const Vertices>(std::move(vertices));
        }
        bool converged = true;
        static const TfToken viewportSetting("houdini:viewport");
        const auto value = GetRenderIndex()->GetRenderDelegate()->GetRenderSetting(viewportSetting);
        const bool viewport = value.IsHolding<bool>() && value.UncheckedGet<bool>();
        for (const auto& binding : state->GetAovBindings()) {
            auto* buffer = binding.renderBuffer;
            if (!buffer && !binding.renderBufferId.IsEmpty()) {
                buffer = static_cast<HdRenderBuffer*>(
                    GetRenderIndex()->GetBprim(HdPrimTypeTokens->renderBuffer, binding.renderBufferId));
            }
            if (auto* target = dynamic_cast<RenderBuffer*>(buffer)) {
                converged = target->Render(binding.aovName, _vertices, viewport) && converged;
            }
        }
        _converged = converged;
    }

    std::atomic<bool> _converged{false};
    std::shared_ptr<const Vertices> _vertices;
};

class RenderDelegate final : public HdRenderDelegate {
public:
    explicit RenderDelegate(const HdRenderSettingsMap& settings) : HdRenderDelegate(settings) {}

    const TfTokenVector& GetSupportedRprimTypes() const override {
        static const TfTokenVector types{HdPrimTypeTokens->mesh};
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
    HdInstancer* CreateInstancer(HdSceneDelegate* scene, const SdfPath& id) override {
        return new HdInstancer(scene, id);
    }
    void DestroyInstancer(HdInstancer* instancer) override { delete instancer; }
    HdRprim* CreateRprim(const TfToken& type, const SdfPath& id) override {
        return type == HdPrimTypeTokens->mesh ? new PreviewMesh(id) : nullptr;
    }
    void DestroyRprim(HdRprim* mesh) override { delete mesh; }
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
    bool IsSupported(bool) const override {
        const auto& library = GetAovLibrary();
        return library.readback && library.draw && library.drawDepth && library.drawViewport;
    }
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
