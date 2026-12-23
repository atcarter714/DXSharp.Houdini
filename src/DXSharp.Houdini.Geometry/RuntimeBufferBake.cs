using System.Runtime.InteropServices;

namespace DXSharp.Houdini.Geometry;

public sealed record VertexBufferField(string Attribute, string Semantic, int SemanticIndex, int Components, string Format, int Offset);
public sealed record RuntimeAttribute(string Name, AttributeDomain Owner, int Components, Array Values);
public sealed record RuntimeBufferBake(byte[] Bytes, int ElementCount, int Stride, VertexBufferField[] Fields, AttributeDomain? SourceOwner) {
    /// <summary>Packs a tightly interleaved little-endian buffer in the requested field order.</summary>
    public static RuntimeBufferBake Pack(CompiledMesh mesh, IEnumerable<string> layout) {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("The runtime buffer stores little-endian floats.");
        var fields = new List<VertexBufferField>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        int stride = 0;
        foreach (string name in layout) {
            int components = name switch { "P" or "N" => 3, "Cd" => 4, "uv" => 2, _ => 0 };
            if (!CanonicalAttributes.TryResolve(name, components, out var attribute) || !names.Add(name))
                throw new ArgumentException($"Expected unique DXAM fields from P, N, Cd and uv. Found '{name}'.", nameof(layout));
            fields.Add(new(name, attribute.Semantic, attribute.SemanticIndex, components, attribute.DxgiFormat, stride));
            stride += components * sizeof(float);
        }
        if (stride == 0) throw new ArgumentException("Choose at least one vertex field.", nameof(layout));
        var bytes = new byte[checked(stride * mesh.Vertices.Length)];
        var output = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        int offset = 0;
        foreach (var vertex in mesh.Vertices) {
            foreach (var field in fields) {
                switch (field.Attribute) {
                    case "P": vertex.Position.CopyTo(output[offset..]); break;
                    case "N": vertex.Normal.CopyTo(output[offset..]); break;
                    case "Cd": vertex.Color.CopyTo(output[offset..]); break;
                    case "uv": vertex.UV.CopyTo(output[offset..]); break;
                }
                offset += field.Components;
            }
        }
        return new(bytes, mesh.Vertices.Length, stride, fields.ToArray(), null);
    }

    /// <summary>Preserves the source owner and element order for a caller-defined runtime record.</summary>
    public static RuntimeBufferBake Pack(AttributeDomain owner, int count, IReadOnlyList<RuntimeAttribute> attributes) {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("The runtime buffer stores little-endian floats.");
        if (count < 0 || attributes.Count is < 1 or > 32) throw new InvalidDataException("Invalid attribute buffer shape.");
        var fields = new List<VertexBufferField>();
        var streams = new List<RuntimeAttribute>(attributes.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        int stride = 0;
        foreach (var source in attributes) {
            if (source.Owner != owner || source.Components is < 1 or > 4 || source.Values is null ||
                source.Values.Length != checked(count * source.Components) || string.IsNullOrWhiteSpace(source.Name) || !names.Add(source.Name))
                throw new InvalidDataException($"Invalid {owner} attribute '{source.Name}'.");
            bool integer = source.Values is int[];
            bool canonical = CanonicalAttributes.TryResolve(source.Name, source.Components, out var format, integer);
            int components = canonical ? format.Components : source.Components;
            string channels = components switch { 1 => "R32", 2 => "R32G32", 3 => "R32G32B32", _ => "R32G32B32A32" };
            string dxgi = canonical ? format.DxgiFormat : channels + (integer ? "_SINT" : "_FLOAT");
            fields.Add(new(source.Name, canonical ? format.Semantic : source.Name,
                canonical ? format.SemanticIndex : 0, components, dxgi, stride));
            if (source.Values is float[] floats) {
                foreach (float value in floats)
                    if (!float.IsFinite(value)) throw new InvalidDataException($"Non-finite float32 value in '{source.Name}'.");
            } else if (source.Values is not int[]) {
                throw new InvalidDataException($"Expected float32 or int32 values for '{source.Name}'.");
            }
            streams.Add(source);
            stride += components * sizeof(float);
        }
        var bytes = new byte[checked(count * stride)];
        var output = MemoryMarshal.Cast<byte,int>(bytes.AsSpan());
        int offset = 0;
        for (int element = 0; element < count; element++) {
            for (int field = 0; field < fields.Count; field++) {
                var source = streams[field];
                int components = fields[field].Components;
                int start = element * source.Components;
                int copied = Math.Min(source.Components, components);
                var target = output.Slice(offset, components);
                if (source.Values is int[] integers) {
                    integers.AsSpan(start, copied).CopyTo(target);
                } else {
                    var floats = (float[])source.Values;
                    MemoryMarshal.Cast<float, int>(floats.AsSpan(start, copied)).CopyTo(target);
                    if (components > copied) target[copied..].Clear();
                    if (source.Name == "Cd" && source.Components == 3 && components == 4)
                        target[3] = BitConverter.SingleToInt32Bits(1f);
                }
                offset += components;
            }
        }
        return new(bytes, count, stride, fields.ToArray(), owner);
    }
}
