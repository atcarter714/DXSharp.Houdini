using System.Text.Json;
using System.Numerics;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DXSharp.Houdini.Geometry;

namespace DXSharp.Houdini.Studio;
internal sealed partial class StudioWindow {
    private readonly TextBox _lopPath=new(){PlaceholderText="/stage/OUT"};
    private readonly TextBox _usdPrim=new(){PlaceholderText="/World/mesh"};
    private readonly TextBox _copPath=new(){PlaceholderText="/img/copnet/OUT"};
    private readonly NumberBox _copOutput=new(){Minimum=0,Maximum=255,Value=0,Header="COP output index"};
    private readonly ComboBox _materials=new(){PlaceholderText="Choose translated material",DisplayMemberPath="Path"};
    private readonly CheckBox _textureSrgb=new(){Content="Decode texture as sRGB",IsChecked=true};
    private readonly CheckBox _flipV=new(){Content="Flip texture V"};
    private readonly CheckBox _useVertexColor=new(){Content="Multiply by vertex color",IsChecked=true};
    private TexturePayload? _texturePreview;
    private Vector3 _materialTint=Vector3.One,_materialEmission=Vector3.Zero;
    private readonly TextBlock _pipelineReport=new(){TextWrapping=TextWrapping.Wrap};
    private sealed record StagePrim(string Path, string Type) {
        public override string ToString() => $"{Type} · {Path}";
    }
    private readonly ListView _stagePrims = new() { MaxHeight=240, SelectionMode=ListViewSelectionMode.Single };
    private static readonly JsonSerializerOptions ReportOptions=new(){WriteIndented=true,IncludeFields=true};
    private StackPanel BuildPipelinePanel() {
        var panel = new StackPanel { Spacing=8 };
        var stage = new StackPanel { Spacing=8 };
        stage.Children.Add(StudioText("Solaris stage","StudioControlTitleStyle"));
        _lopPath.Header = "Source LOP";
        _usdPrim.Header = "USD mesh prim";
        stage.Children.Add(_lopPath);
        var stageActions = new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
        stageActions.Children.Add(Button("Inspect stage", () => InspectStageAsync(saveReport:false)));
        stageActions.Children.Add(Button("Save report…", () => InspectStageAsync(saveReport:true)));
        stageActions.Children.Add(Button("Export DXSharp materials…", ExportMaterialsAsync));
        stage.Children.Add(new ScrollViewer { Content=stageActions, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollMode=ScrollMode.Auto, VerticalScrollMode=ScrollMode.Disabled });
        stage.Children.Add(_pipelineReport);
        stage.Children.Add(_stagePrims);
        _stagePrims.SelectionChanged += (_, _) => {
            if (_stagePrims.SelectedItem is StagePrim { Type:"Mesh" } prim)
                _usdPrim.Text = prim.Path;
        };
        stage.Children.Add(_usdPrim);stage.Children.Add(Button("Compile USD mesh…",CompileUsdAsync));
        panel.Children.Add(StudioPanel(stage));
        var material = new StackPanel { Spacing=8 };
        material.Children.Add(_materials);
        material.Children.Add(_textureSrgb);material.Children.Add(_flipV);material.Children.Add(_useVertexColor);
        _useVertexColor.Checked+=(_,_)=>Draw();_useVertexColor.Unchecked+=(_,_)=>Draw();
        _flipV.Checked+=(_,_)=>Draw();_flipV.Unchecked+=(_,_)=>Draw();
        material.Children.Add(Button("Preview selected material",PreviewMaterialAsync));
        material.Children.Add(Button("Load base-color texture…",LoadTextureAsync));
        material.Children.Add(Button("Clear material / texture",()=>{_texturePreview=null;_materialTint=Vector3.One;_materialEmission=Vector3.Zero;_useVertexColor.IsChecked=true;_roughness.Value=.5;_metallic.Value=0;Draw();return Task.CompletedTask;}));
        foreach (var slider in new[] { _exposure, _roughness, _metallic }) material.Children.Add(slider);
        panel.Children.Add(new Expander { Header="Material preview", Content=material, HorizontalAlignment=HorizontalAlignment.Stretch });
        var cop = new StackPanel { Spacing=8 };
        _copPath.Header = "Copernicus node";
        cop.Children.Add(_copPath);cop.Children.Add(_copOutput);cop.Children.Add(Button("Export COP RGBA32F…",ExportCopAsync));
        panel.Children.Add(new Expander { Header="Compositing", Content=cop, HorizontalAlignment=HorizontalAlignment.Stretch });
        return panel;
    }
    private async Task<string?> SaveAssetAsync(string description,string extension,string name) {
        var picker=new Windows.Storage.Pickers.FileSavePicker{SuggestedFileName=name};
        picker.FileTypeChoices.Add(description,new List<string>{extension});
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSaveFileAsync())?.Path;
    }
    private async Task CompileSopAsync() {
        string path=Selected??throw new InvalidOperationException("Select a triangulated SOP.");
        var data=await Request(new{action="compile_sop",path});
        await SaveCompiledAsync(data,"mesh");
    }
    private async Task CompileUsdAsync() {
        var data=await Request(new{action="compile_usd_mesh",path=_lopPath.Text.Trim(),prim=_usdPrim.Text.Trim()});
        await SaveCompiledAsync(data,"usd-mesh");
    }
    private async Task SaveCompiledAsync(JsonElement data,string suggestedName) {
        var mesh=await Task.Run(()=>SceneJson.CompileMesh(data),_lifetime.Token);
        string? output=await SaveAssetAsync("DXSharp mesh blob",".dxam",suggestedName);
        if(output==null)return;
        await Task.Run(()=>MeshBlob.Write(output,mesh),_lifetime.Token);
        // Keep source transform/units external to the local-coordinate mesh blob.
        var metadata=new Dictionary<string,JsonElement>();
        foreach(string key in new[]{"path","localToWorld","upAxis","metersPerUnit"})
            if(data.TryGetProperty(key,out var value))metadata.Add(key,value);
        await File.WriteAllTextAsync(output+".json",JsonSerializer.Serialize(metadata,ReportOptions),_lifetime.Token);
        _pipelineReport.Text=_status.Text=$"Compiled {mesh.Vertices.Length:N0} vertices, {mesh.Indices.Length:N0} indices, {mesh.Ranges.Length} material ranges → {output}";
    }
    private async Task InspectStageAsync(bool saveReport) {
        var data=await Request(new{action="inspect_stage",path=_lopPath.Text.Trim()});
        var mats=SceneJson.TranslateMaterials(data);
        _materials.ItemsSource=mats;
        var prims = data.GetProperty("objects").EnumerateArray()
            .Select(prim => new StagePrim(prim.GetProperty("path").GetString()!, prim.GetProperty("type").GetString()!))
            .ToArray();
        _stagePrims.ItemsSource = prims;
        _pipelineReport.Text=$"{prims.Length:N0} prims · {mats.Length} materials · {mats.Sum(m=>m.Diagnostics.Length)} translation diagnostics";
        if (!saveReport) return;
        string? file=await SaveAssetAsync("Solaris scene report",".json","stage-report");
        if(file!=null)await File.WriteAllTextAsync(file,JsonSerializer.Serialize(new{stage=data,translatedMaterials=mats},ReportOptions),_lifetime.Token);
    }
    private async Task<string?> OpenAssetAsync(params string[] extensions) {
        var picker=new Windows.Storage.Pickers.FileOpenPicker();
        foreach(string extension in extensions)picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task ExportMaterialsAsync() {
        var stage = await Request(new { action="inspect_stage", path=_lopPath.Text.Trim() });
        var materials = SceneJson.TranslateMaterials(stage);
        if (materials.Length == 0) {
            _pipelineReport.Text = _status.Text = "The composed stage contains no USD Material prims.";
            return;
        }
        string? path = await SaveAssetAsync("DXSharp material manifest", ".json", "materials.dxmaterials");
        if (path is null) return;
        var manifest = new MaterialManifest(MaterialManifest.CurrentVersion, materials);
        using (var json = new MemoryStream()) {
            manifest.Write(json);
            await File.WriteAllBytesAsync(path, json.ToArray(), _lifetime.Token);
        }
        _materials.ItemsSource = materials;
        _pipelineReport.Text = _status.Text = $"Exported {materials.Length} materials · {materials.Sum(m => m.Diagnostics.Length)} diagnostics → {path}";
    }
    private async Task LoadCompiledAsync() {
        string? path=await OpenAssetAsync(".dxam");
        if(path==null)return;
        var result = await Task.Run(() => {
            MeshBlob.TryRead(path, out var mesh, out var error);
            return (Mesh: mesh, Error: error);
        }, _lifetime.Token);
        if (result.Mesh is not CompiledMesh mesh) {
            _pipelineReport.Text = _status.Text = $"{Path.GetFileName(path)} · {result.Error}";
            return;
        }
        if (_pending.Count != 0) {
            _pipelineReport.Text = _status.Text = "Sync or discard parameter edits before switching to an offline mesh.";
            return;
        }
        _live.IsOn=false;_previewPath=null;_nodeId=-1;_pending.Clear();_parameters.Children.Clear();DetachView();
        _nodes.SelectedNode = null;
        UpdateContext();
        _networkToggle.IsChecked = false;
        _panX = _panY = 0;
        _zoom.Value = 1;
        _points=mesh.Vertices.Select(v=>v.Position).ToArray();
        _normals=mesh.Vertices.Select(v=>v.Normal).ToArray();_uvs=mesh.Vertices.Select(v=>v.UV).ToArray();
        _colors=mesh.Vertices.Select(v=>new Vector3(v.Color.X,v.Color.Y,v.Color.Z)).ToArray();
        _triangles=mesh.Indices.Select(i=>checked((int)i)).ToArray();
        var edges=new HashSet<(int,int)>();
        for(int i=0;i<_triangles.Length;i+=3)for(int j=0;j<3;j++){
            int a=_triangles[i+j],b=_triangles[i+(j+1)%3];edges.Add((Math.Min(a,b),Math.Max(a,b)));
        }
        _edges=edges.ToArray();_compiledPreview=mesh;_compiledPoints=_points;
        _shading.SelectedIndex=1;_backend.SelectedIndex=0;
        _workspaceState.SelectedPage = 0;
        _pipelineReport.Text=_status.Text=$"Offline DXAM preview: {mesh.Vertices.Length:N0} vertices; reselect a SOP to return to live data.";Draw();
    }
    private async Task<TexturePayload> ReadTextureAsync(string path,bool srgb) {
        if(!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\",StringComparison.Ordinal)||!File.Exists(path))
            throw new InvalidDataException("Only resolved local image files are supported by this preview.");
        if(path.EndsWith(".rgba32f",StringComparison.OrdinalIgnoreCase))
            return await Task.Run(()=>TexturePayload.ReadCop(path,srgb),_lifetime.Token);
        var file=await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        using var stream=await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
        var decoder=await BitmapDecoder.CreateAsync(stream);
        if(decoder.PixelWidth>2048||decoder.PixelHeight>2048)throw new InvalidDataException("Preview texture limit: 2048 × 2048.");
        var pixels=await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8,BitmapAlphaMode.Straight,new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
        var result=new TexturePayload((int)decoder.PixelWidth,(int)decoder.PixelHeight,TextureEncoding.Rgba8,pixels.DetachPixelData(),srgb);
        result.Validate();return result;
    }
    private async Task LoadTextureAsync() {
        string? path=await OpenAssetAsync(".png",".jpg",".jpeg",".bmp",".tif",".tiff",".rgba32f");
        if(path==null)return;
        _texturePreview=await ReadTextureAsync(path,_textureSrgb.IsChecked==true);
        _pipelineReport.Text=$"Base-color preview: {_texturePreview.Width} × {_texturePreview.Height}";Draw();
    }
    private async Task PreviewMaterialAsync() {
        var m=_materials.SelectedItem as RuntimeMaterial??throw new InvalidOperationException("Inspect a stage and choose a material first.");
        TexturePayload? texture=null;
        if(m.Textures.TryGetValue("baseColor",out var binding)&&binding.Texture is {} a) {
            string path=a.ResolvedPath??throw new InvalidOperationException("Base-color reference is unresolved; export or bake it first.");
            bool srgb=a.ColorSpace?.Equals("sRGB",StringComparison.OrdinalIgnoreCase)==true||
                ((a.ColorSpace is null or "auto")&&_textureSrgb.IsChecked==true);
            texture=await ReadTextureAsync(path,srgb);
        }
        _texturePreview=texture;_useVertexColor.IsChecked=false;
        _materialTint=new(m.BaseColor.X,m.BaseColor.Y,m.BaseColor.Z);_materialEmission=m.Emission;
        _roughness.Value=m.Roughness;_metallic.Value=m.Metallic;
        _pipelineReport.Text="Preview material: "+m.Path+" (single material override)\n"+string.Join("\n",m.Diagnostics);Draw();
    }
    private async Task ExportCopAsync() {
        if (string.IsNullOrWhiteSpace(_copPath.Text)) throw new InvalidOperationException("Select a Copernicus node or enter its path.");
        string scratch = Path.Combine(Path.GetTempPath(), $"dxsharp-cop-{Guid.NewGuid():N}.rgba32f");
        try {
            var data = await Request(new { action="export_cop", path=_copPath.Text.Trim(), output=(int)_copOutput.Value, file=scratch });
            string? file = await SaveAssetAsync("Raw RGBA float texture", ".rgba32f", "cop-layer");
            if (file == null) return;
            File.Move(scratch, file, overwrite:true);
            await File.WriteAllTextAsync(file+".json",JsonSerializer.Serialize(data,ReportOptions),_lifetime.Token);
            _pipelineReport.Text=_status.Text=$"Exported {data.GetProperty("width").GetInt32()} × {data.GetProperty("height").GetInt32()} RGBA32F → {file}";
        } finally {
            File.Delete(scratch);
        }
    }
}
