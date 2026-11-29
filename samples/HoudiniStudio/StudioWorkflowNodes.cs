using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using DXSharp.Graphics;
using DXSharp.Shaders;
using DXSharp.Houdini.Geometry;

namespace DXSharp.Houdini.Studio;

internal static class StudioWorkflowNodes {
    public const string ComputeExample = """
        RWStructuredBuffer<uint> output : register(u0);
        [numthreads(1, 1, 1)]
        void Main() {
            output[0] = 6 * 7;
        }
        """;

    public static WorkflowRunner Create(Func<object, CancellationToken, Task<JsonElement>> request, bool useWarp) => new((WorkflowNode[])[
        new("houdini.sop", null, typeof(CompiledMesh), async (_, path, token) => {
            if (!path.StartsWith('/')) throw new ArgumentException("Enter an absolute Houdini SOP path.");
            var data = await request(new { action="compile_sop", path }, token);
            return await Task.Run(() => SceneJson.CompileMesh(data), token);
        }),
        new("houdini.attributes", null, typeof(RuntimeBufferBake), async (_, argument, token) => {
            var lines = argument.Split('\n', StringSplitOptions.TrimEntries);
            if (lines.Length != 3 || !lines[0].StartsWith('/') ||
                !Enum.TryParse<AttributeDomain>(lines[1], ignoreCase:true, out var owner))
                throw new ArgumentException("Enter three lines: SOP path, attribute owner, and comma-separated attribute names.");
            var names = lines[2].Split(',', StringSplitOptions.TrimEntries);
            var data = await request(new { action="attribute_buffer", path=lines[0], owner=owner.ToString(), names }, token);
            return await Task.Run(() => RuntimeBufferBake.Pack(owner, data.GetProperty("count").GetInt32(),
                SceneJson.ReadRuntimeAttributes(data)), token);
        }),
        Node<CompiledMesh>("dxam.read", null, (_, path) => MeshBlob.Read(path)),
        Node<CompiledMesh>("dxam.write", typeof(CompiledMesh), (input, path) => {
            var mesh = (CompiledMesh)input!;
            MeshBlob.Write(path, mesh);
            return mesh;
        }),
        Node<RuntimeBufferBake>("mesh.pack", typeof(CompiledMesh), (input, layout) =>
            RuntimeBufferBake.Pack((CompiledMesh)input!, layout.Split(',', StringSplitOptions.TrimEntries))),
        Node<RuntimeBufferBake>("buffer.write", typeof(RuntimeBufferBake), (input, path) => {
            var buffer = (RuntimeBufferBake)input!;
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new {
                version=1, buffer.ElementCount, buffer.Stride, buffer.Fields, sourceOwner=buffer.SourceOwner?.ToString(),
                byteLength=buffer.Bytes.Length, sha256=Convert.ToHexString(SHA256.HashData(buffer.Bytes))
            });
            WriteAtomic(path, buffer.Bytes);
            WriteAtomic(path + ".json", metadata);
            return buffer;
        }),
        Node<uint>("hlsl.compute", null, (_, source) => RunCompute(source, useWarp)),
        Node<uint>("uint.write", typeof(uint), (input, path) => {
            uint value = (uint)input!;
            byte[] bytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            WriteAtomic(path, bytes);
            return value;
        })
    ]);

    private static WorkflowNode Node<T>(string id, Type? inputType, Func<object?, string, T> action) where T : notnull =>
        new(id, inputType, typeof(T), (input, argument, token) =>
            Task.Run<object>(() => action(input, argument.Trim()), token));

    private static uint RunCompute(string source, bool useWarp) {
        using var compiler = new ShaderCompiler();
        var shader = compiler.Compile(source, "Main", "cs_6_0").RequireSuccess();
        using var device = GraphicsDevice.Create(new() { UseWarp = useWarp });
        using var root = device.CreateRootSignature(1);
        using var pipeline = device.CreateComputePipeline(root, shader);
        using var queue = device.CreateCommandQueue(QueueKind.Compute);
        using var allocator = device.CreateCommandAllocator(QueueKind.Compute);
        using var commands = device.CreateCommandList(allocator);
        using var output = device.CreateBuffer(sizeof(uint), unorderedAccess: true);
        using var readback = device.CreateBuffer(sizeof(uint), BufferMemory.Readback);
        commands.Transition(output, ResourceState.Common, ResourceState.UnorderedAccess);
        commands.SetComputePipeline(pipeline);
        commands.SetComputeBuffer(0, output);
        commands.Dispatch(1);
        commands.UavBarrier(output);
        commands.Transition(output, ResourceState.UnorderedAccess, ResourceState.CopySource);
        commands.CopyBuffer(output, readback, sizeof(uint));
        commands.Close();
        queue.Wait(queue.Submit(commands));
        Span<uint> result = stackalloc uint[1];
        readback.Read(result);
        return result[0];
    }

    private static void WriteAtomic(string path, byte[] bytes) {
        string output = Path.GetFullPath(path);
        string temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, output, overwrite: true);
        }
        finally {
            File.Delete(temporary);
        }
    }
}
