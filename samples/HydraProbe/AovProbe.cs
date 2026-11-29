using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Numerics;
using DXSharp.Graphics;
using DXSharp.Shaders;
using Windows.Win32.Graphics.Direct3D12;
using Windows.Win32.Graphics.Dxgi.Common;

namespace DXSharp.HydraProbe;

// The host owns the input triangles and output pixels.
public static unsafe class AovProbe {
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Vertex(Vector4 ClipPosition, Vector3 Color);

    private const string Shader = """
        struct Vertex {
            float4 position : SV_Position;
            float3 color : COLOR;
        };
        Vertex VS(float4 position : POSITION, float3 color : COLOR) {
            Vertex result;
            result.position = position;
            result.color = color;
            return result;
        }
        float4 PS(Vertex input) : SV_Target {
            return float4(input.color, 1.0);
        }
        float4 PSDepth(Vertex input) : SV_Target {
            uint bits = asuint(input.position.z);
            return float4(bits & 255, (bits >> 8) & 255,
                          (bits >> 16) & 255, bits >> 24) / 255.0;
        }
        """;

    private static readonly Lazy<(ShaderBytecode Vertex, ShaderBytecode Pixel, ShaderBytecode Depth)> Shaders =
        new(() => (Compile("VS", "vs_5_0"), Compile("PS", "ps_5_0"), Compile("PSDepth", "ps_5_0")));

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    private static extern int D3DCompile(byte* source, nuint length, nint sourceName,
        nint defines, nint include, [MarshalAs(UnmanagedType.LPStr)] string entry,
        [MarshalAs(UnmanagedType.LPStr)] string target, uint flags1, uint flags2,
        nint* code, nint* errors);

    private static ShaderBytecode Compile(string entry, string target) {
        byte[] source = System.Text.Encoding.ASCII.GetBytes(Shader);
        nint blob = 0;
        fixed (byte* code = source) {
            Marshal.ThrowExceptionForHR(D3DCompile(code, (nuint)source.Length, 0, 0, 0,
                entry, target, 0, 0, &blob, null));
        }
        var methods = *(nint**)blob;
        try {
            var data = ((delegate* unmanaged[Stdcall]<nint, byte*>)methods[3])(blob);
            var size = ((delegate* unmanaged[Stdcall]<nint, nuint>)methods[4])(blob);
            return ShaderBytecode.CopyFrom(new ReadOnlySpan<byte>(data, checked((int)size)));
        } finally {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)methods[2])(blob);
        }
    }

    [UnmanagedCallersOnly(EntryPoint="dxsharp_probe_abi",CallConvs=new[] { typeof(CallConvCdecl) })]
    public static int Abi()=>2;

    [UnmanagedCallersOnly(EntryPoint="dxsharp_probe_rgba",CallConvs=new[] { typeof(CallConvCdecl) })]
    public static int Render(uint width,uint height,byte* output,nuint capacity,int warp) =>
        RenderFrame(width, height, output, capacity, warp, []);

    [UnmanagedCallersOnly(EntryPoint="dxsharp_render_triangles", CallConvs=new[] { typeof(CallConvCdecl) })]
    public static int RenderTriangles(uint width, uint height, byte* output, nuint capacity,
        int warp, float* vertices, int vertexCount) {
        if (vertices == null || vertexCount <= 0 || vertexCount % 3 != 0) return -1;
        return RenderFrame(width, height, output, capacity, warp, new ReadOnlySpan<Vertex>(vertices, vertexCount));
    }
    [UnmanagedCallersOnly(EntryPoint="dxsharp_render_viewport", CallConvs=new[] { typeof(CallConvCdecl) })]
    public static int RenderViewport(uint width, uint height, byte* output, nuint capacity,
        int warp, float* vertices, int vertexCount) {
        if (vertexCount < 0 || vertexCount % 3 != 0 || (vertexCount > 0 && vertices == null)) return -1;
        return RenderFrame(width, height, output, capacity, warp, new ReadOnlySpan<Vertex>(vertices, vertexCount),
            transparentBackground: true);
    }
    [UnmanagedCallersOnly(EntryPoint="dxsharp_render_depth", CallConvs=new[] { typeof(CallConvCdecl) })]
    public static int RenderDepth(uint width, uint height, byte* output, nuint capacity,
        int warp, float* vertices, int vertexCount) {
        if (vertices == null || vertexCount <= 0 || vertexCount % 3 != 0) return -1;
        return RenderFrame(width, height, output, capacity, warp, new ReadOnlySpan<Vertex>(vertices, vertexCount), depthOutput: true);
    }

    private static int RenderFrame(uint width, uint height, byte* output, nuint capacity, int warp,
        ReadOnlySpan<Vertex> vertices, bool depthOutput=false, bool transparentBackground=false) {
        if (output == null || width == 0 || height == 0 || width > 8192 || height > 8192 ||
            (ulong)width * height > 16 * 1024 * 1024 || capacity < (nuint)width * height * 4) return -1;
        try {
            using var device=GraphicsDevice.Create(new(){UseWarp=warp!=0,UseAgility=false});
            using var nativeDevice=device.QueryNativeInterface<ID3D12Device>();
            using var queue=device.CreateCommandQueue();
            using var allocator=device.CreateCommandAllocator();
            using var commands=device.CreateCommandList(allocator);
            D3D12_RESOURCE_DESC description=new(){
                Dimension=D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                Width=width,Height=height,DepthOrArraySize=1,MipLevels=1,
                Format=DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,SampleDesc=new(){Count=1},
                Flags=D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET
            };
            D3D12_HEAP_PROPERTIES memory=new(){Type=D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT,CreationNodeMask=1,VisibleNodeMask=1};
            using var color=device.CreateCommittedResource(description,memory,ResourceState.RenderTarget);
            using var heap=device.CreateRenderTargetHeap(1);
            var target=device.CreateRenderTargetView(color,heap,0);
            using var depth = vertices.IsEmpty ? null : device.CreateDepthTarget(width, height);
            using var root = vertices.IsEmpty ? null : device.CreateRootSignature(0);
            using var pipeline = root is null ? null : device.CreateGraphicsPipeline(root,
                Shaders.Value.Vertex, depthOutput ? Shaders.Value.Depth : Shaders.Value.Pixel,
                [new("POSITION", VertexFormat.Float4, 0), new("COLOR", VertexFormat.Float3, 16)],
                depthEnabled: true);
            var indices = new uint[vertices.Length];
            for (uint i = 0; i < indices.Length; i++) indices[i] = i;
            using var mesh = vertices.IsEmpty ? null : device.CreateMesh(commands, vertices, indices);
            // RGBA8 stores the little-endian IEEE float bytes for the depth readback.
            if (depthOutput) commands.Clear(target, 0, 0, 128f/255, 63f/255);
            else if (transparentBackground) commands.Clear(target, 0, 0, 0, 0);
            else if (depth is null) commands.Clear(target, 0, 1, 0, 1);
            else commands.Clear(target, 0.04f, 0.06f, 0.09f, 1.0f);
            if (depth is not null) {
                commands.ClearDepthStencil(depth, DepthStencilClear.Depth, 1, 0);
                commands.SetViewport(width, height);
                commands.SetRenderTarget(target, depth);
                commands.SetGraphicsPipeline(pipeline!);
                commands.DrawMesh(mesh!);
            }
            D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint;
            ulong bytes;
            nativeDevice.Interface.GetCopyableFootprints(&description,0,1,0,&footprint,null,null,&bytes);
            using var readback=device.CreateBuffer(bytes,BufferMemory.Readback);
            commands.Transition(color,ResourceState.RenderTarget,ResourceState.CopySource);
            using(var src=color.QueryNativeInterface<ID3D12Resource>())
            using(var dst=readback.QueryNativeInterface<ID3D12Resource>()) {
                D3D12_TEXTURE_COPY_LOCATION from=new(){pResource=(ID3D12Resource_unmanaged*)src.Pointer,
                    Type=D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX};
                D3D12_TEXTURE_COPY_LOCATION to=new(){pResource=(ID3D12Resource_unmanaged*)dst.Pointer,
                    Type=D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT};
                to.Anonymous.PlacedFootprint=footprint;
                commands.RecordNative(native=>native.CopyTextureRegion(to,0,0,0,from,null),color,readback);
            }
            commands.Close();queue.Wait(queue.Submit(commands));
            byte[] pixels=new byte[checked((int)bytes)];readback.Read<byte>(pixels);
            int row=checked((int)width*4);
            for (uint y = 0; y < height; y++) {
                // Houdini consumes Hydra mesh AOV rows in bottom-up order.
                uint sourceRow = vertices.IsEmpty ? y : height - 1 - y;
                int offset = checked((int)(footprint.Offset + sourceRow * (ulong)footprint.Footprint.RowPitch));
                pixels.AsSpan(offset, row).CopyTo(new Span<byte>(output + checked((int)y * row), row));
            }
            return 0;
        } catch(Exception error) {return error.HResult<0?error.HResult:-2;}
    }
}
