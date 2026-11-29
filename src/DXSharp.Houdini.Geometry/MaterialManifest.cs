using System.Text.Json;

namespace DXSharp.Houdini.Geometry;

/// <summary>Translated Solaris materials keyed by the USD prim paths in DXAM draw ranges.</summary>
public sealed record MaterialManifest(int Version, RuntimeMaterial[] Materials) {
    public const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        IncludeFields = true,
        WriteIndented = true
    };

    public static MaterialManifest Read(Stream stream) {
        var manifest = JsonSerializer.Deserialize<MaterialManifest>(stream, Options)
            ?? throw new InvalidDataException("Missing DXSharp material manifest.");
        manifest.Validate();
        return manifest;
    }

    public void Write(Stream stream) {
        Validate();
        JsonSerializer.Serialize(stream, this, Options);
    }

    private void Validate() {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported DXSharp material manifest version {Version}.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (Materials is null || Materials.Any(material => material is null ||
            string.IsNullOrWhiteSpace(material.Path) || !paths.Add(material.Path) ||
            material.Textures is null || material.Diagnostics is null))
            throw new InvalidDataException("Expected materials with unique prim paths, textures and diagnostics.");
    }
}
