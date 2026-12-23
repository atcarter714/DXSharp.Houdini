# Scene pipeline v0.5 — qualification slice

Development branch: `feature/scene-pipeline`. Baseline: DXSharp 0.4.0-preview.5, original Houdini 22.0.514 qualification target, Windows x64, .NET 10. Installed Houdini versions are now discovered dynamically; see [qualification](qualification.md). All changes require a Windows build and interactive Houdini test. No changes to the private Arkaen-Houdini package.

## Build and start

```powershell
git switch feature/scene-pipeline
git pull
dotnet restore DXSharp.Houdini.slnx --force-evaluate
pwsh -File eng/build.ps1
dotnet run --project samples/HoudiniStudio -c Release --no-build
# optional WARP:
dotnet run --project samples/HoudiniStudio -c Release --no-build -- --warp
```

Review/commit updated lockfiles before using locked restore. Restart Houdini (or disconnect, reload the bridge script and reconnect) to get the new request handlers. Existing package installation points at the repo; no reinstall needed if that registration is intact.

In Studio, use the Scene explorer's context picker to browse Objects & Geometry, Solaris, Compositing, Materials, and Output. **Find Houdini selection** switches to the context of the selected node. The inspector shows the node path and links to upstream inputs. On a SOP, **Attributes → Read attributes** groups up to eight samples per attribute by geometry owner. BGEO and DXAM actions are in **Project**.

Studio previews SOP `Cd`, `N`, and `uv` in owner order (vertex, point, primitive, detail). The composed Solaris preview reads the corresponding USD `displayColor`, `normals`, and `st`, including indexed face-varying data. Open **Viewport options** in Scene to select **Vertex color**, **Normals**, or **UV checker**. The Scene layout picker can focus on the viewport, graph, inspector, or activity. **Library** discovers the SOP catalog and available SideFX Engine sample HDAs from the connected Houdini installation.

Select a Copernicus node in Scene Explorer to open **Composition**. The viewer displays the cooked output at its current frame. Choose an output index and select **Cook image** to refresh. The preview displays linear RGB as sRGB and shows single-channel images in grayscale. It fits the image in the viewer and caps the display bitmap at 2048 pixels per side. **Project → Compositing** exports the original RGBA32F buffer.

The Houdini launcher shows process and bridge status. Click its icon to launch Houdini or right-click to open a HIP scene with an installed version. Drag either viewport divider to resize its side panel. **Ground grid** draws the world XZ plane in the CPU reference view and follows orbit, pan, and zoom.

**Network** shows the current Houdini network as clickable nodes wired in dependency order. Select a card to update the explorer and inspector. Use the gear in the upper right for settings.

## Houdini content in the repository

| Path | Contents |
| --- | --- |
| `samples/scenes/<scene>/` | Curated demo HIP files and the USD, textures, geometry, and other inputs they need. Use `$HIP`-relative paths for dependencies. |
| `tests/fixtures/houdini/<case>/` | Small, deterministic Houdini scenes used in validation. |
| `houdini/otls/` | HDAs distributed by the DXSharp Houdini package. Keep authored asset definitions here and use versioned operator names for incompatible revisions. |
| `artifacts/` | Generated renders, exports, caches, and working copies. |

Keep each scene's Houdini edition extension. Add curated binaries deliberately and use Git LFS if the repository adopts it for large assets. The current `tests/testscene01.hiplc` working scene can stay in place until it is ready to become a fixture.

## Native viewport

Uses the public DXSharp.Framework.WinUI 0.4.0-preview.5 adapter and frame-owned depth buffer. Mesh and texture uploads share the draw queue. Scene resources remain caller-owned and the host drains before disposal. Settings controls the preferred renderer and CPU resolution. Attribute visualization is under **Viewport options**, and exposure, roughness and metallic are under **Project → Material preview**. Shaded mode uses the native path. The ground grid, wireframe, shaded edges, matched Houdini camera, and point-only geometry use the CPU preview. Interactive preview fans polygons for display. The compiler requires triangles.

The PBR preview uses a single directional light, GGX specular and approximate ambient term, linear shading with SDR output. It is NOT a Karma match. No shadow maps, IBL, OCIO configuration, transmission, normal textures or MSAA yet. Native viewport is orthographic with local auto-framing, not a full camera import. CPU fallback does not sample textures.

## SOP → runtime mesh

1. In Houdini, append a Divide SOP configured to triangulate (or provide a closed polygon triangle mesh).
2. Select that SOP in Studio. Click **Compile DXAM**.
3. Save a .dxam file. Its companion .json contains the source path and local-to-world transform.
4. In Project, choose **Open DXAM…** and select the compiled blob. Studio opens the mesh in Scene and pauses live cooks. Reselect a SOP and reenable live cooks to return to the bridge. If the old export is zero bytes, compile the source again to regenerate the file.

The DXAM compiler consumes point, corner, primitive and detail-owned N, Cd and uv, with Houdini precedence. Missing normals are area-weighted smooth normals. Render vertices are deduplicated by complete position/normal/color/UV tuples, preserving discontinuous corners. Material ranges retain per-face material names and original index order. The workflow editor can also pack additional SOP streams into a separate runtime buffer.

## Workflow and runtime buffers

1. Open **Workflow** and select **Run workflow** to dispatch the built-in HLSL example. It compiles `Main` for Shader Model 6.0 and dispatches one workgroup using DXSharp. The shader writes a UInt32 to `output[0]` on the `u0` buffer. **Write UInt32** can preserve that result as four little-endian bytes.
2. For mesh data, add **Read DXAM** or **Cook Houdini SOP**, then **Pack vertex buffer**, then **Write runtime buffer**. Layouts such as `P,uv,Cd` choose field order and stride. Use the DXAM for triangle indices and material ranges.
3. For simulation or instancing data, add **Pack SOP attributes** and enter the SOP path, owner, and comma-separated field list on three lines. Follow it with **Write runtime buffer**. Each element preserves the source ordering for that owner. The buffer accepts float32 and signed int32 tuples of one to four components. Built-in mappings include `P`, `N`, `Cd`, `uv`, `v`, `w`, `orient`, `pscale`, `scale`, `id` and `piece`. The application applies the instancing transforms and simulation semantics. [SideFX geometry attributes](https://www.sidefx.com/docs/houdini/model/attributes.html) · [SideFX instancing attributes](https://www.sidefx.com/docs/houdini/copy/instanceattrs.html)
4. Save and reopen the ordered steps as a `.dxworkflow` file. File arguments can be absolute paths. The runtime buffer's JSON sidecar records field offsets, DXGI formats, semantic indices, owner, stride, count and SHA-256. Store it alongside the raw blob.

`WorkflowRunner` accepts managed `WorkflowNode` registrations in an application host. It checks each step's declared input and output types before executing the chain. The Studio editor runs the built-in registry. Branching graphs, app-specific Studio plug-ins, arbitrary GPU resource bindings, matrix or string streams, and material graph equivalence are outside this first implementation.

DXAM v1: little-endian 32-byte header (magic DXAM, version, stride, vertex count, index count, metadata bytes, reserved uint64), 48-byte interleaved vertices (P float3 at 0, N float3 at 12, Cd float4 at 24, UV float2 at 40), UInt32 indices, UTF-8 JSON draw ranges, and SHA-256 of preceding bytes. No process pointers, D3D resources, descriptors or shader bytecode. MeshBlob reads directly into typed managed arrays, validates lengths/indices/ranges and verifies the checksum. It is not zero-copy/memory-mapped or DirectStorage yet. Transforms and material descriptions are currently separate metadata, not embedded in DXAM. No arbitrary code execution from assets.

## Solaris → mesh / material

1. Create or open a Solaris stage containing a polygon mesh with material assignment. Selecting a LOP previews its composed visible polygon meshes, and selecting a USD Render ROP previews its upstream LOP. Use a triangulated, subdivisionScheme=none mesh for strict compilation. The compiler converts left-handed winding and face-varying attributes together.
2. Select the LOP node in the Scene explorer's Solaris context and click **Inspect Solaris stage** in the inspector. You can also enter its path directly in Project. Inspect the prim list and use **Save stage report** to export JSON.
3. The report contains composed prim paths, world transforms, stage up-axis and meters-per-unit, mesh counts, resolved whole-prim material assignments, material subset paths, authored camera/light properties, discovered shader nodes and connections, and translated material metadata.
4. Select a mesh in the prim list or enter its USD path, then click **Compile USD mesh**. Load the DXAM preview.
5. Select a material from the inspected stage and click **Preview selected material**. Return to Scene workspace, choose Shaded and D3D12.

The USD adapter uses Houdini's pxr module and the composed stage. Indexed primvars are flattened and material subsets map per face. DXAM stores mesh-local vertices. The mesh sidecar preserves the transform, up axis, and stage units.

### Author in Solaris and load in a DXSharp app

1. Create a USD Preview Surface or MaterialX Standard Surface in a Material Library LOP. Bind it to a mesh or its material subsets with an Assign Material LOP. Use the downstream LOP as the source in Studio's **Project** tab. [SideFX Solaris MaterialX workflow](https://www.sidefx.com/docs/houdini/solaris/materialx.html)
2. Use **Export DXSharp materials** to write a versioned `.dxmaterials.json` manifest. Use **Compile USD mesh** for each triangulated mesh you want to ship. Keep the DXAM and its transform sidecar with the manifest.
3. In the app, load the mesh with `MeshBlob.Read` and the manifest with `MaterialManifest.Read(stream)` from `DXSharp.Houdini.Geometry`. Look up each `DrawRange.Material` by its USD prim path in the manifest. Apply the runtime constants and bind supported texture channels in the app's shader.

The manifest carries translated PBR constants, direct texture references with authored identifiers and resolved paths when available, and diagnostics for unsupported inputs. Ship the texture files with the app and map those identifiers to packaged assets. The Studio material preview applies a selected material to the entire preview and samples a supported base-color image through Windows imaging codecs. Portable texture packaging, procedural graph baking and per-range material rendering in Studio are follow-on work.

## Copernicus

Enter a Copernicus node path and output index, click **Export COP RGBA32F** and save an .rgba32f file. It contains native HOM buffer order, little-endian four-channel float32 pixels, no mipmaps, plus JSON containing width, height, row pitch, SHA-256 and pixel-scale metadata. Export is capped at 16M pixels. In the same Project panel **Load base-color texture** can load the raw file and sidecar (up to 2048 per dimension) or a conventional WIC-supported image. Set sRGB only for perceptually encoded color data; use Flip V to qualify orientation. Color space is unspecified for COP; do not treat height/normal/roughness data as sRGB. The preview can use the same raw pixels without an image encoding step, but only base-color rendering is implemented. The raw layer API does not claim zero-copy GPU interoperability.

## DXSharp Hydra preview (opt-in)

The delegate builds against the selected Houdini HDK and OpenUSD libraries and uses a package enabled for that Houdini build. Setup can run while Houdini is open. Restart Houdini after setup to load the updated delegate.

Run the local qualification from the repo root in a terminal or through MSBuild:

```powershell
pwsh -NoProfile -File eng/setup-hydra.ps1 -HoudiniVersion 22.0.514
dotnet msbuild eng/Hydra.proj -p:HoudiniVersion=22.0.514 -v:normal
```

Both commands build the delegate and ABI report, publish the NativeAOT DLL, and test WARP and hardware readback in hython. Before updating your package, setup uses a temporary Houdini profile to verify the USD Render ROP menu, the empty-stage green frame, and mesh and camera movement across three husk frames. Omit the version for auto-discovery or pass `-HoudiniRoot` to the PowerShell script for a custom installation. Use `-PreferenceDirectory` or the MSBuild property `HoudiniPreferences` to install to a custom profile.

Restart Houdini and select **DXSharp (Preview)** in the Solaris viewport renderer menu or in the USD Render ROP's **Render Delegate** dropdown. Visible polygon meshes render through the current view with authored `displayColor` and normals, using D3D12 depth testing on WARP. Meshes without those attributes use blue shading and face normals. In Solaris, the delegate leaves the background transparent for Houdini's native guides and requests host depth for overlays. Disk renders use an opaque background, including the green diagnostic frame for empty stages. The color AOV accepts Karma's half-float beauty format and publishes one sample per pixel. The float depth AOV supplies the nearest surface depth in the 0–1 range. The delegate accepts buffers up to 8,192 pixels on either axis with a total limit of 16,777,216 pixels. Materials, authored lights, subdivision evaluation, and instancing are outside the mesh preview. To unregister the delegate, remove the `DXSharp.Hydra.<version>.json` package at the path printed by setup and restart Houdini.

To run the checks individually:

```powershell
# Find local installations (no Houdini process or license checkout):
pwsh -File eng/find-houdini.ps1
# Local Houdini's Python USD version and actual registered renderers:
pwsh -File eng/probe-hydra.ps1
# Native SDK header probe (also builds the staged delegate and other HDK targets):
pwsh -File eng/build.ps1 -HydraProbe
# NativeAOT C ABI clear/readback in ordinary x64 Python, independent of Houdini:
pwsh -File eng/probe-hydra.ps1 -Aov -Standalone
# NativeAOT C ABI clear/readback, executed in a short-lived hython process:
pwsh -File eng/probe-hydra.ps1 -Aov
# After WARP passes, hardware:
pwsh -File eng/probe-hydra.ps1 -Aov -Hardware
```

The C++ probe reports PXR_VERSION, HD_API_VERSION, class sizes and presence of sceneIndex.h. The sizes are diagnostics, not proof of binary ABI compatibility. The NativeAOT project uses the Windows system D3D12 runtime (no Agility selection in the Houdini process), creates a 61x47 offscreen RGBA8 render target, clears it green, reads back the padded footprint, and copies tightly packed RGBA into a caller-owned buffer. The Python host verifies every pixel. This tests native .NET hosting and AOV transport, not a Hydra render delegate or an interactive Houdini GUI. NativeAOT publication requires the Visual Studio Desktop development with C++ workload (default components, including a Windows SDK) and .NET AOT runtime packs. The script discovers MSVC using vswhere and imports the x64 developer environment; it stops on a failed publish or missing Python PASS marker. The script also includes Visual Studio Preview instances in discovery and accepts an already initialized x64 developer shell. If no MSVC component is installed, modify Visual Studio or install Build Tools; the script does not install software automatically. The standalone option requires ordinary x64 Python (optionally specify -Python with its executable path) and tests the D3D12 DLL independently of Houdini. It does not establish Houdini-hosted interoperability. Close any open Houdini sessions if licenses are occupied, and check the License Administrator for a valid server and applicable Indie/Engine entitlement before retrying hython. husk enumeration is separate from a successful license check or rendering test; the discovery command reports a license diagnostic as a failure even if husk exits zero.

The C++ plugin syncs mesh topology, points, visibility, and transforms through Hydra. It sends camera-projected triangles across the C ABI to the NativeAOT DLL and uses CPU readback for the color AOV.

References: [DXSharp WinUI hosting](https://github.com/atcarter714/DXSharp/blob/main/doc/WinUI-Hosting.md), [Houdini USD plugin ABI](https://www.sidefx.com/docs/hdk/_h_d_k__u_s_d.html), [Houdini Hydra integration](https://www.sidefx.com/docs/hdk/_h_d_k__u_s_d_hydra.html), [HOM image layer](https://www.sidefx.com/docs/houdini/hom/hou/ImageLayer.html), [USD material binding](https://openusd.org/release/api/class_usd_shade_material_binding_a_p_i.html).

## Acceptance gates

- Managed verification passes seam, domain precedence, malformed topology, binary round-trip/corruption, material translation and raw texture checks.
- Box, sphere, rock, Tommy: local shaded D3D12 renders, resize and close repeatedly, no device removal; CPU modes remain usable.
- UV seam test: compile, load offline, display UV checker and inspect exact texture orientation.
- Solaris simple Preview Surface and MaterialX test: translated constant/texture values, resolved paths and diagnostics match authored graph.
- COP checkerboard: export RGBA32F and sample on UV mesh, verify orientation and channel values.
- Hydra: collect the ABI report, verify WARP and hardware AOV pixels in isolated hython, and confirm DXSharp appears in husk and the USD Render ROP.

Material equivalence, GPU wireframe, and whole-stage rendering remain outside this qualification.

The Preview 5 migration uses the CI `preview5-lockfiles` artifact to capture the resolved package graph. Commit the generated lockfiles before merging and switch CI back to a locked restore with no forced reevaluation.
