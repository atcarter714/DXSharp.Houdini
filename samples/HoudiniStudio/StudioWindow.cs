using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI;
using System.Numerics;
using System.Globalization;
using System.Text.Json;
using DXSharp.Graphics;
using DXSharp.Framework.WinUI;
using DXSharp.Houdini.Geometry;

namespace DXSharp.Houdini.Studio;

internal sealed partial class StudioWindow : Window {
    private sealed record SessionEntry(string Directory, int Pid, string Version, string Scene) {
        public override string ToString() => $"Houdini {Version} · PID {Pid} · {System.IO.Path.GetFileName(Scene)}";
    }
    private readonly ComboBox _sessions = new() { PlaceholderText = "Discover Houdini sessions", MinWidth = 220 };
    private readonly PreviewRasterizer _raster = new();
    private readonly D3D12Viewport _nativeView=new() { IsHitTestVisible=false, Visibility=Visibility.Collapsed };
    private readonly ComboBox _backend=new() { ItemsSource=new[]{"Direct3D 12","CPU reference"},SelectedIndex=0 };
    private readonly ComboBox _gpuMode=new() { ItemsSource=new[]{"PBR preview","Vertex color","Normals","UV checker"},SelectedIndex=0 };
    private readonly Slider _exposure=new() { Minimum=-4,Maximum=4,StepFrequency=.1,Value=0 };
    private readonly Slider _roughness=new() { Minimum=.045,Maximum=1,StepFrequency=.01,Value=.5 };
    private readonly Slider _metallic=new() { Minimum=0,Maximum=1,StepFrequency=.01,Value=0 };
    private GraphicsDevice? _gpuDevice;
    private GpuPreview? _gpu;
    private CompiledMesh? _compiledPreview;
    private Vector3[]? _compiledPoints;
    private Vector3[] _normals=[];
    private Vector2[] _uvs=[];
    private bool _gpuFailed,_closing,_closeAllowed,_sceneVisible=true;
    private bool StartGpu() {
        if(_gpuFailed||_closing)return false;
        if(_gpu!=null)return true;
        try {
            _gpuDevice=GraphicsDevice.Create(new(){UseWarp=Environment.GetCommandLineArgs().Contains("--warp")});
            _gpu=new GpuPreview(_gpuDevice);
            _nativeView.RenderFailed+=error=>{
                _gpuFailed=true;_backend.SelectedIndex=1;_status.Text="D3D12 fallback: "+error.Message;Draw();
            };
            _nativeView.Start(_gpuDevice,new(){EnableDepth=true,FramesInFlight=2,ClearColor=new(.063f,.11f,.16f,1)},_gpu.Draw,this);
            return true;
        } catch(Exception error) {
            _gpuFailed=true;_backend.SelectedIndex=1;_status.Text="D3D12 fallback: "+error.Message;
            return false;
        }
    }
    private bool DrawGpu(Matrix4x4 rotation) {
        // The CPU reference retains original polygon edges and Houdini's camera
        // projection until the native wire/clip-space implementation is qualified.
        if(_backend.SelectedIndex!=0||_shading.SelectedIndex!=1||_syncedView.HasValue||_workspaceState.ShowGroundGrid||_triangles.Length==0||!StartGpu())return false;
        var gpu=_gpu!;
        if(!ReferenceEquals(_compiledPoints,_points)) {
            var attrs=new List<FloatAttribute>();
            if(_colors.Length==_points.Length)attrs.Add(new("Cd",AttributeDomain.Point,3,_colors.SelectMany(v=>new[]{v.X,v.Y,v.Z}).ToArray()));
            else attrs.Add(new("Cd",AttributeDomain.Detail,3,[.35f,.58f,.68f]));
            if(_normals.Length==_points.Length)attrs.Add(new("N",AttributeDomain.Point,3,_normals.SelectMany(v=>new[]{v.X,v.Y,v.Z}).ToArray()));
            if(_uvs.Length==_points.Length)attrs.Add(new("uv",AttributeDomain.Point,2,_uvs.SelectMany(v=>new[]{v.X,v.Y}).ToArray()));
            _compiledPreview=GeometryProcessor.Compile(new(_points,_triangles,Enumerable.Repeat(3,_triangles.Length/3).ToArray()),attrs);
            _compiledPoints=_points;
        }
        gpu.Source=_compiledPreview;gpu.Rotation=rotation;gpu.Zoom=(float)_zoom.Value;
        gpu.Pan=new((float)(2*_panX/_viewport.ActualWidth),(float)(-2*_panY/_viewport.ActualHeight));
        gpu.Exposure=(float)_exposure.Value;gpu.Roughness=(float)_roughness.Value;gpu.Metallic=(float)_metallic.Value;
        gpu.DebugMode=Math.Max(0,_gpuMode.SelectedIndex);
        gpu.Texture=_texturePreview;gpu.Tint=_materialTint;gpu.Emission=_materialEmission;gpu.FlipV=_flipV.IsChecked==true;gpu.UseVertexColor=_useVertexColor.IsChecked==true;
        _nativeView.Width=_viewport.ActualWidth;_nativeView.Height=_viewport.ActualHeight;
        _nativeView.Visibility=Visibility.Visible;_nativeView.IsSuspended=!_sceneVisible;
        _preview.Visibility=Visibility.Collapsed;
        _renderTime.Text=(_gpuDevice?.AdapterName??"GPU")+" · D3D12";
        return true;
    }
    private async void CloseGpuOrderly() {
        if(_closing)return;_closing=true;_timer.Stop();_lifetime.Cancel();
        try {
            await _nativeView.StopAsync();_nativeView.Dispose();_gpu?.Dispose();_gpuDevice?.Dispose();
        } catch(Exception error) {System.Diagnostics.Debug.WriteLine(error);}
        finally {_closeAllowed=true;Close();}
    }
    private readonly Image _preview = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly ComboBox _shading = new() { MinWidth = 116 };
    private readonly CheckBox _legacy = new() { Content="Include hidden / deprecated" };
    private readonly TextBlock _catalogCount = new() { FontSize=12, Foreground=Brush(141,177,193) };
    private readonly ComboBox _contextPicker = new() { HorizontalAlignment=HorizontalAlignment.Stretch };
    private readonly TextBlock _context = new() { Text="/obj", TextWrapping=TextWrapping.Wrap };
    private readonly TextBlock _selectionTitle = new() { Text="Node inspector" };
    private readonly TextBlock _selectionPath = new();
    private readonly StackPanel _inputLinks = new() { Spacing=4 };
    private readonly StackPanel _attributeRows = new() { Spacing=8 };
    private readonly TextBlock _attributeStatus = new() { Text="Select a SOP to inspect its attributes." };
    private readonly TextBlock _viewportHint = new() { Text="Select a SOP to preview its geometry.", HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center, IsHitTestVisible=false };
    private static readonly (string Label, string Root)[] Contexts = [
        ("Objects & Geometry", "/obj"), ("Solaris", "/stage"), ("Compositing", "/img"),
        ("Materials", "/mat"), ("Output", "/out")];
    private readonly TextBlock _project = new() { FontFamily=new FontFamily("Consolas"), TextWrapping=TextWrapping.Wrap };
    private readonly CheckBox _autoApply = new() { Content="Auto-apply edits" };
    private readonly Dictionary<(string Path,string Name),object> _pending = [];
    private DateTime _lastEdit;
    private Vector3[] _colors=[];
    private long _nodeId=-1;
    private string? _scene;
    private readonly StudioWorkspaceViewModel _workspaceState = new();
    private readonly HoudiniLauncher _launcher = new();
    private readonly ColumnDefinition _inspectorColumn=new() { Width=new GridLength(420) };
    private readonly ColumnDefinition _explorerColumn = new() { Width = new GridLength(248) };
    private DateTime _lastLauncherRefresh;
    private readonly SemaphoreSlim _operationGate=new(1,1);
    private bool _started;
    private readonly Dictionary<string,TreeViewNode> _treeNodes=new(StringComparer.Ordinal);
    private sealed record SceneEntry(string Path,bool IsSop,string Category="",string Type="",string ChildCategory="",string[]? Inputs=null) {
        public override string ToString()=>Path[(Path.LastIndexOf('/') + 1)..];
    }
    private readonly Dictionary<string,SceneEntry> _sceneEntries=new(StringComparer.Ordinal);
    private readonly ComboBox _operators = new() { PlaceholderText = "Select SOP operator", MaxWidth = 245 };
    private readonly TextBox _operatorFilter = new() { PlaceholderText = "Search operator types..." };
    private readonly ComboBox _tools = new() { PlaceholderText = "SideFX HDA tools", MaxWidth = 245 };
    private readonly List<OperatorEntry> _operatorList = [];
    private int[] _triangles = [];
    private Matrix4x4? _syncedRotation;
    private SyncedView? _syncedView;
    private readonly TextBlock _viewStatus=new() { Text="Local camera", Foreground=Brush(141,177,193), FontSize=12 };
    private bool _drawPending;
    private readonly CheckBox _followView = new() { Content = "Follow Houdini view" };
    private readonly TextBlock _renderTime = new() { FontSize = 12, Foreground = Brush(141,177,193), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _quality = new() { ItemsSource = new[] { "Fast", "Balanced", "Detailed" }, SelectedIndex = 1 };
    private static string SettingsFile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DXSharp", "HoudiniStudio", "settings.json");
    private sealed record Preferences(int Shading, int Quality, bool Live, double InspectorWidth=420, bool AutoApply=false, bool FollowView=false, int Backend=0, int GpuMode=0, double Exposure=0, double Roughness=.5, double Metallic=0, double ExplorerWidth=248, bool ShowGroundGrid=false);
    private void LoadPreferences() {
        try {
            if (!File.Exists(SettingsFile)) return;
            var p=JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsFile));
            if (p==null) return;
            _shading.SelectedIndex=Math.Clamp(p.Shading,0,2);
            _quality.SelectedIndex=Math.Clamp(p.Quality,0,2);
            _backend.SelectedIndex=Math.Clamp(p.Backend,0,1);_gpuMode.SelectedIndex=Math.Clamp(p.GpuMode,0,3);
            _exposure.Value=Math.Clamp(p.Exposure,-4,4);_roughness.Value=Math.Clamp(p.Roughness,.045,1);_metallic.Value=Math.Clamp(p.Metallic,0,1);
            _live.IsOn=p.Live;
            _autoApply.IsChecked=p.AutoApply; _followView.IsChecked=p.FollowView;
            _workspaceState.InspectorWidth=Math.Clamp(p.InspectorWidth,180,720);
            _workspaceState.ExplorerWidth=Math.Clamp(p.ExplorerWidth,170,600);
            _workspaceState.ShowGroundGrid=p.ShowGroundGrid;
        } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (JsonException) { }
    }
    private void SavePreferences() {
        try {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(SettingsFile,JsonSerializer.Serialize(new Preferences(_shading.SelectedIndex,_quality.SelectedIndex,_live.IsOn,_workspaceState.InspectorWidth,_autoApply.IsChecked==true,_followView.IsChecked==true,_backend.SelectedIndex,_gpuMode.SelectedIndex,_exposure.Value,_roughness.Value,_metallic.Value,_workspaceState.ExplorerWidth,_workspaceState.ShowGroundGrid)));
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private sealed record OperatorEntry(string Name, string Label, int Inputs, bool Hidden, bool Deprecated) {
        public override string ToString() => $"{Label} · {Name}"+(Deprecated?" [legacy]":Hidden?" [hidden]":"");
    }
    private sealed record ToolEntry(string Name, string File) {
        public override string ToString() => Name;
    }
    private static SolidColorBrush Brush(byte r, byte g, byte b) => new(ColorHelper.FromArgb(255,r,g,b));
    private static T StudioResource<T>(string key) => (T)Application.Current.Resources[key];
    private static TextBlock StudioText(string text, string style="StudioCaptionStyle") =>
        new() { Text=text, Style=StudioResource<Style>(style) };
    private static Border StudioPanel(UIElement child) =>
        new() { Child=child, Style=StudioResource<Style>("StudioPanelStyle") };
    private readonly TextBox _filter = new() { PlaceholderText = "Find a node" };
    private readonly TextBox _file = new() { PlaceholderText = "Absolute .bgeo or .bgeo.sc path", MinWidth = 280 };
    private readonly ToggleSwitch _live = new() { OnContent="Live cooks", OffContent="Paused", IsOn = true, MinWidth=0 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private string[] _allNodes = [];
    private int _revision = -1;
    private string? _previewPath;
    private Windows.Foundation.Point? _drag;
    private bool _panDrag;
    private double _panX, _panY;
    private readonly TextBox _directory = new() { PlaceholderText = "Paste bridge directory from Houdini Python Shell", MinWidth = 180 };
    private readonly TextBlock _status = new() { Text = "Disconnected", TextWrapping = TextWrapping.Wrap };
    private readonly TreeView _nodes = new() { SelectionMode = TreeViewSelectionMode.Single };
    private readonly NodeNetworkView _networkView = new() { Visibility=Visibility.Collapsed };
    private readonly StackPanel _parameters = new() { Spacing = 6 };
    private readonly Canvas _viewport = new() { Background = new SolidColorBrush( ColorHelper.FromArgb(255, 18, 23, 31) ) };
    private readonly Slider _yaw = new() { Minimum = -180, Maximum = 180, Value = 35, Header = "Orbit yaw" };
    private readonly Slider _pitch = new() { Minimum = -89, Maximum = 89, Value = 25, Header = "Orbit pitch" };
    private readonly Slider _zoom = new() { Minimum = .2, Maximum = 10, Value = 1, StepFrequency = .05, Header = "Zoom" };
    private readonly StackPanel _controls = new() { Spacing = 8 };
    private readonly CancellationTokenSource _lifetime = new();
    private BridgeClient? _bridge;
    private bool _busy;
    private Vector3[] _points = [];
    private (int A, int B)[] _edges = [];
    private string? Selected => _nodes.SelectedNode?.Content is SceneEntry { IsSop:true } n?n.Path:null;
    private string? SelectedStage => _nodes.SelectedNode?.Content is SceneEntry node &&
        node.Path.StartsWith("/stage/", StringComparison.Ordinal) &&
        (node.Category == "Lop" || node.Inputs is { Length: > 0 }) ? node.Path : null;
    private string? Network => _nodes.SelectedNode?.Content is SceneEntry n
        ? (n.IsSop || n.ChildCategory.Length == 0) && n.Path.LastIndexOf('/') > 0 ? n.Path[..n.Path.LastIndexOf('/')] : n.Path
        : null;
    private string ContextRoot => Contexts[Math.Max(0, _contextPicker.SelectedIndex)].Root;
    private void UpdateContext() {
        string network=Network??ContextRoot;
        string category=_sceneEntries.TryGetValue(network,out var entry)?entry.ChildCategory:"";
        _context.Text=(string.IsNullOrEmpty(category)?"Network":category)+" · "+network;
        var selected = _nodes.SelectedNode?.Content as SceneEntry;
        _selectionTitle.Text = selected is null ? "Node inspector" : $"{selected} · {selected.Type}";
        _selectionPath.Text = selected?.Path ?? "Select a node to see its network and inputs.";
        _inputLinks.Children.Clear();
        if (selected is { Inputs.Length: > 0 }) {
            _inputLinks.Children.Add(StudioText("Upstream inputs"));
            foreach (string input in selected.Inputs)
                _inputLinks.Children.Add(Button(input, () => NavigateToAsync(input)));
        }
        if (selected is { Category: "Lop" }) {
            _inputLinks.Children.Add(Button("Inspect Solaris stage", async () => {
                _lopPath.Text = selected.Path;
                _workspace.SelectedIndex = 1;
                await InspectStageAsync(saveReport:false);
            }));
        } else if (selected is { Category: "Cop" }) {
            _inputLinks.Children.Add(Button("Use in COP export", () => {
                _copPath.Text = selected.Path;
                _workspace.SelectedIndex = 1;
                return Task.CompletedTask;
            }));
        }
        UpdateNetworkView();
    }
    private void UpdateNetworkView() {
        if (_networkView.Visibility != Visibility.Visible) return;
        string network = Network ?? ContextRoot;
        string prefix = network + "/";
        var nodes = _sceneEntries.Values
            .Where(node => node.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                !node.Path.AsSpan(prefix.Length).Contains('/'))
            .OrderBy(node => node.Path, StringComparer.Ordinal)
            .Select(node => new NodeNetworkView.Node(node.Path, node.ToString(), node.Type, node.Inputs ?? []))
            .ToArray();
        _networkView.Show(network, network != ContextRoot, nodes, (_nodes.SelectedNode?.Content as SceneEntry)?.Path);
    }
    private readonly TabView _workspace = new() { IsAddTabButtonVisible=false, TabWidthMode=TabViewWidthMode.SizeToContent };
    private async Task NavigateToAsync(string path) {
        int context = Array.FindIndex(Contexts, item => path == item.Root || path.StartsWith(item.Root + "/", StringComparison.Ordinal));
        if (context < 0 || !_sceneEntries.ContainsKey(path))
            throw new InvalidOperationException($"The explorer could not find {path}. Refresh nodes and try again.");
        _contextPicker.SelectedIndex = context;
        _filter.Text = "";
        SelectPath(path);
        await InspectSelectionAsync();
    }
    private async Task FindHoudiniSelectionAsync() {
        var selection = await Request(new { action="project" });
        string? path = selection.GetProperty("selected").EnumerateArray()
            .Select(node => node.GetString())
            .FirstOrDefault(node => node != null && _sceneEntries.ContainsKey(node));
        if (path is null)
            throw new InvalidOperationException("Select a node in a supported Houdini context, then try again.");
        _workspace.SelectedIndex = 0;
        await NavigateToAsync(path);
    }

    private async Task InspectSelectionAsync() {
        _attributeRows.Children.Clear();
        _attributeStatus.Foreground = StudioResource<Brush>("StudioMutedBrush");
        _attributeStatus.Text = Selected is null ? "Geometry attributes are available on SOP nodes." : "Read the cooked attributes on this SOP.";
        _viewportHint.Visibility = Selected is null ? Visibility.Visible : Visibility.Collapsed;
        UpdateContext();
        if (Selected != null) {
            await InspectAsync();
        } else {
            ClearPreview();
            _parameters.Children.Clear();
            _parameters.Children.Add(StudioText("The parameter editor is available on SOP nodes."));
            if (SelectedStage is not null) await ReadStagePreviewAsync();
        }
    }

    private void ClearPreview() {
        _points=[]; _edges=[]; _triangles=[]; _colors=[]; _normals=[]; _uvs=[];
        Draw();
    }

    private async Task ReadStagePreviewAsync() {
        if (SelectedStage is not string path) return;
        _status.Text = $"Reading composed stage at {path}…";
        var data = await Request(new { action="preview_stage", path });
        if (SelectedStage != path) return;
        _points = data.GetProperty("positions").EnumerateArray()
            .Select(p => new Vector3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle())).ToArray();
        _edges = data.GetProperty("edges").EnumerateArray().Select(e => (e[0].GetInt32(), e[1].GetInt32())).ToArray();
        _triangles = data.GetProperty("triangles").EnumerateArray().Select(i => i.GetInt32()).ToArray();
        ReadPreviewAttributes(data);
        _lopPath.Text = data.GetProperty("source").GetString();
        DetachView();
        _panX = _panY = 0;
        _zoom.Value = 1;
        _status.Text = $"{path} · {data.GetProperty("meshes").GetInt32():N0} mesh prims · {_triangles.Length/3:N0} preview triangles";
        Draw();
    }
    private void SelectPath(string? path) {
        if(path!=null && _treeNodes.TryGetValue(path,out var node)) {
            for(var parent=node.Parent;parent!=null;parent=parent.Parent) parent.IsExpanded=true;
            _nodes.SelectedNode=node;
            UpdateContext();
        }
    }

    public StudioWindow() {
        Title = "DXSharp Houdini Studio";
        var root = new Grid { Padding = new Thickness(12), RowSpacing = 0, ColumnSpacing = 8 };
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(_explorerColumn);
        root.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        root.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        root.ColumnDefinitions.Add(_inspectorColumn);
        _shading.ItemsSource = new[] { "Wireframe", "Shaded", "Shaded + edges" };
        _shading.SelectedIndex=1;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_shading,"Viewport shading");
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var brand = StudioText("DXSharp Studio", "StudioTitleStyle");
        brand.Foreground = StudioResource<Brush>("StudioAccentBrush");
        brand.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(brand);
        _launcher.ViewModel.PickSceneAsync = () => OpenAssetAsync(".hip", ".hiplc", ".hipnc");
        _launcher.ViewModel.ReportError = message => _status.Text = message;
        header.Children.Add(_launcher);
        header.Children.Add(_sessions);
        header.Children.Add(Button("Discover", DiscoverAsync));
        var settingsPanel=new StackPanel { Spacing=10, Width=330 };
        settingsPanel.Children.Add(new TextBlock { Text="Connection & preview", FontSize=18 });
        settingsPanel.Children.Add(_directory);
        settingsPanel.Children.Add(new TextBlock { Text="Preview quality" });
        settingsPanel.Children.Add(_quality);
        settingsPanel.Children.Add(new TextBlock {Text="Rendering backend"});settingsPanel.Children.Add(_backend);
        settingsPanel.Children.Add(new TextBlock {Text="Preview shading"});settingsPanel.Children.Add(_gpuMode);
        foreach(var entry in new[]{("Exposure (EV)",_exposure),("Roughness",_roughness),("Metallic",_metallic)}) {
            settingsPanel.Children.Add(new TextBlock{Text=entry.Item1});settingsPanel.Children.Add(entry.Item2);
            entry.Item2.ValueChanged+=(_,_)=>Draw();
        }
        _backend.SelectionChanged+=(_,_)=>Draw();_gpuMode.SelectionChanged+=(_,_)=>Draw();
        _quality.SelectionChanged+=(_,_)=>Draw();
        _sessions.SelectionChanged += (_, _) => {
            if (_sessions.SelectedItem is SessionEntry session) _directory.Text = session.Directory;
        };
        header.Children.Add(Button("Connect", ConnectAsync));
        header.Children.Add(Button("Refresh nodes", RefreshAsync));
        header.Children.Add(Button("Find Houdini selection", FindHoudiniSelectionAsync));
        var headerScroll=new ScrollViewer { Content=header, Padding=new Thickness(12,8,12,4), HorizontalScrollMode=ScrollMode.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollMode=ScrollMode.Disabled };
        _controls.Children.Add(StudioText("Scene explorer","StudioTitleStyle"));
        _contextPicker.ItemsSource = Contexts.Select(item => item.Label).ToArray();
        _contextPicker.SelectedIndex = 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_contextPicker,"Houdini context");
        _controls.Children.Add(_contextPicker);
        _context.Style=StudioResource<Style>("StudioPathStyle");
        _controls.Children.Add(_context);
        _controls.Children.Add(_filter);
        _filter.TextChanged += async (_, _) => {
            var previous = _nodes.SelectedNode;
            FilterNodes();
            if (previous != null && _nodes.SelectedNode == null)
                await InspectSelectionAsync();
        };
        var create = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (string kind in new[] {"box", "sphere", "torus"})
            create.Children.Add(Button(kind, () => CreateAsync(kind)));
        var library = new StackPanel { Spacing = 8, Padding = new Thickness(4) };
        library.Children.Add(StudioText("SOP operator library","StudioTitleStyle"));
        library.Children.Add(create);
        library.Children.Add(_operatorFilter);
        _operatorFilter.TextChanged += (_, _) => FilterOperators();
        library.Children.Add(_legacy);
        _legacy.Checked+=(_,_)=>FilterOperators(); _legacy.Unchecked+=(_,_)=>FilterOperators();
        library.Children.Add(_catalogCount);
        library.Children.Add(_operators);
        library.Children.Add(Button("＋ Add operator", AddOperatorAsync));
        library.Children.Add(_tools);
        library.Children.Add(Button("↓ Install selected HDA", InstallToolAsync));
        library.Children.Add(Button("… Install HDA file", InstallFileAsync));
        library.Children.Add(Button("↻ Load operator catalog", LoadCatalogAsync));
        var left = new Grid { RowSpacing = 8 };
        left.RowDefinitions.Add(new() { Height = GridLength.Auto });
        left.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        left.Children.Add(_controls);
        Grid.SetRow(_nodes, 1); left.Children.Add(_nodes);
        ScrollViewer.SetVerticalScrollBarVisibility(_nodes, ScrollBarVisibility.Visible);
        var leftTabs = new Pivot();
        leftTabs.Items.Add(new PivotItem { Header="Scene", Content=left });
        leftTabs.Items.Add(new PivotItem { Header="Library", Content=new ScrollViewer {
            Content=library, VerticalScrollBarVisibility=ScrollBarVisibility.Visible } });
        var leftPanel = StudioPanel(leftTabs);
        root.Children.Add(leftPanel);
        var center = new Grid { RowSpacing = 8, VerticalAlignment=VerticalAlignment.Stretch };
        center.RowDefinitions.Add(new() { Height = GridLength.Auto });
        center.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        center.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _viewport.Children.Add(_preview);
        _viewport.Children.Add(_nativeView);
        _viewportHint.Style=StudioResource<Style>("StudioCaptionStyle");
        _viewport.HorizontalAlignment=HorizontalAlignment.Stretch;
        _viewport.VerticalAlignment=VerticalAlignment.Stretch;
        var viewportHost = new Grid();
        viewportHost.Children.Add(_viewport);
        viewportHost.Children.Add(_viewportHint);
        viewportHost.Children.Add(_networkView);
        _networkView.NodeInvoked += async path => await RunAsync(() => NavigateToAsync(path));
        _networkView.ParentInvoked += async () => await RunAsync(async () => {
            string network = Network ?? ContextRoot;
            if (network == ContextRoot) return;
            string parent = network[..network.LastIndexOf('/')];
            if (parent == ContextRoot) {
                _nodes.SelectedNode = null;
                await InspectSelectionAsync();
            } else {
                await NavigateToAsync(parent);
            }
        });
        Grid.SetRow(viewportHost,1); center.Children.Add(viewportHost);
        var camera = new StackPanel { Spacing = 4 };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var showNetwork = new ToggleButton { Content="Network" };
        showNetwork.Checked += (_, _) => {
            _networkView.Visibility = Visibility.Visible;
            _nativeView.IsSuspended = true;
            _viewport.Visibility = Visibility.Collapsed;
            _viewportHint.Visibility = Visibility.Collapsed;
            UpdateNetworkView();
        };
        showNetwork.Unchecked += (_, _) => {
            _networkView.Visibility = Visibility.Collapsed;
            _viewport.Visibility = Visibility.Visible;
            Draw();
        };
        tools.Children.Add(showNetwork);
        tools.Children.Add(_shading);
        _shading.SelectionChanged += (_, _) => Draw();
        tools.Children.Add(Button("◎ Frame", () => { DetachView(); _panX = _panY = 0; _zoom.Value = 1; Draw(); return Task.CompletedTask; }));
        tools.Children.Add(Button("Refresh preview", () => SelectedStage is null ? RecookAsync() : ReadStagePreviewAsync()));
        tools.Children.Add(Button("⇄ Match view", MatchViewAsync));
        var gridToggle = new ToggleButton { Content = "Ground grid" };
        gridToggle.SetBinding(ToggleButton.IsCheckedProperty, new Microsoft.UI.Xaml.Data.Binding {
            Source = _workspaceState,
            Path = new PropertyPath(nameof(StudioWorkspaceViewModel.ShowGroundGrid)),
            Mode = Microsoft.UI.Xaml.Data.BindingMode.TwoWay
        });
        _workspaceState.PropertyChanged += (_, args) => {
            if (args.PropertyName == nameof(StudioWorkspaceViewModel.ShowGroundGrid)) Draw();
        };
        ToolTipService.SetToolTip(gridToggle, "Show the world XZ grid in the CPU preview.");
        tools.Children.Add(gridToggle);
        center.Children.Add(new ScrollViewer { Content=tools, HorizontalScrollMode=ScrollMode.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollMode=ScrollMode.Disabled });
        var sync = new StackPanel { Orientation=Orientation.Horizontal, Spacing=10 };
        sync.Children.Add(_live); sync.Children.Add(_followView); sync.Children.Add(_renderTime); sync.Children.Add(_viewStatus);
        camera.Children.Add(new ScrollViewer { Content=sync, HorizontalScrollMode=ScrollMode.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollMode=ScrollMode.Disabled });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(_viewport,
            "Left drag to orbit. Middle or right drag to pan. Scroll to zoom.");
        var io = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        io.Children.Add(_file);
        io.Children.Add(Button("… Browse", BrowseAsync));
        io.Children.Add(Button("Import BGEO", ImportAsync));
        io.Children.Add(Button("Export BGEO", ExportAsync));
        io.Children.Add(Button("Compile DXAM", CompileSopAsync));
        Grid.SetRow(camera, 2); center.Children.Add(camera);
        Grid.SetColumn(center, 2); root.Children.Add(center);
        var inspector = new StackPanel { Spacing = 8 };
        var parmTools=new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
        parmTools.Children.Add(Button("Refresh", InspectAsync));
        parmTools.Children.Add(Button("Sync edits", FlushEditsAsync));
        parmTools.Children.Add(Button("Discard", async()=>{if(Selected is string path){foreach(var key in _pending.Keys.Where(k=>k.Path==path).ToArray())_pending.Remove(key);await InspectAsync();}}));
        inspector.Children.Add(parmTools);
        inspector.Children.Add(_autoApply);
        inspector.Children.Add(_parameters);
        var tabs = new Pivot();
        tabs.Items.Add(new PivotItem { Header = "Parameters" });
        var attrs = new StackPanel { Spacing = 8, Padding = new Thickness(8) };
        attrs.Children.Add(Button("Read attributes", ReadAttributesAsync));
        _attributeStatus.Style=StudioResource<Style>("StudioCaptionStyle");
        attrs.Children.Add(_attributeStatus);
        attrs.Children.Add(_attributeRows);
        tabs.Items.Add(new PivotItem { Header = "Attributes" });
        var right = new Grid { RowSpacing=6 };
        right.RowDefinitions.Add(new() { Height=GridLength.Auto });
        right.RowDefinitions.Add(new() { Height=GridLength.Auto });
        right.RowDefinitions.Add(new() { Height=new GridLength(1,GridUnitType.Star) });
        _selectionTitle.Style=StudioResource<Style>("StudioTitleStyle");
        _selectionPath.Style=StudioResource<Style>("StudioPathStyle");
        var summary = new StackPanel { Spacing=4 };
        summary.Children.Add(_selectionTitle); summary.Children.Add(_selectionPath); summary.Children.Add(_inputLinks);
        right.Children.Add(new ScrollViewer { Content=summary, MaxHeight=150 });
        Grid.SetRow(tabs,1); right.Children.Add(tabs);
        var scroll = new ScrollView { Content=inspector, VerticalScrollBarVisibility=ScrollingScrollBarVisibility.Visible,
            VerticalScrollMode=ScrollingScrollMode.Enabled, HorizontalScrollMode=ScrollingScrollMode.Disabled };
        var immediateScroll = new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
        tabs.SelectionChanged += (_, _) => {
            scroll.Content = tabs.SelectedIndex == 1 ? attrs : inspector;
            scroll.ScrollTo(0,0,immediateScroll);
        };
        Grid.SetRow(scroll,2);
        right.Children.Add(scroll);
        var rightPanel = StudioPanel(right);
        Grid.SetColumn(rightPanel, 4); root.Children.Add(rightPanel);
        void ResizePanels() {
            double available = Math.Max(200, root.ActualWidth - 280);
            double left = Math.Min(_workspaceState.ExplorerWidth, available * .48);
            double rightWidth = Math.Min(_workspaceState.InspectorWidth, available - left);
            _explorerColumn.Width = new GridLength(left);
            _inspectorColumn.Width = new GridLength(rightWidth);
        }
        var explorerSplitter = StudioSplitter.Create("Resize explorer", delta => {
            _workspaceState.ExplorerWidth = Math.Clamp(_explorerColumn.Width.Value + delta, 170, 600);
            ResizePanels();
        });
        var inspectorSplitter = StudioSplitter.Create("Resize inspector", delta => {
            _workspaceState.InspectorWidth = Math.Clamp(_inspectorColumn.Width.Value - delta, 180, 720);
            ResizePanels();
        });
        Grid.SetColumn(explorerSplitter, 1); root.Children.Add(explorerSplitter);
        Grid.SetColumn(inspectorSplitter, 3); root.Children.Add(inspectorSplitter);
        var projectPanel=new StackPanel { Spacing=8, Padding=new Thickness(16) };
        projectPanel.Children.Add(StudioText("Geometry files","StudioTitleStyle"));
        projectPanel.Children.Add(new ScrollViewer { Content=io, HorizontalScrollMode=ScrollMode.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollMode=ScrollMode.Disabled });
        projectPanel.Children.Add(Button("Refresh project", ReadProjectAsync));
        projectPanel.Children.Add(BuildPipelinePanel());
        projectPanel.Children.Add(_project);
        var projectTab=new TabViewItem { Header="Project", IsClosable=false, Content=new ScrollViewer { Content=projectPanel } };
        settingsPanel.Width=420;
        settingsPanel.Children.Add(Button("Save settings",()=>{SavePreferences(); _status.Text="Settings saved: "+SettingsFile; return Task.CompletedTask;}));
        settingsPanel.Children.Add(new TextBlock { Text=SettingsFile, TextWrapping=TextWrapping.Wrap });
        settingsPanel.Children.Add(new TextBlock { Text="Inspector width, shading, preview quality, live edit and camera follow preferences persist on close.", TextWrapping=TextWrapping.Wrap });
        var settingsPage=new ScrollViewer { Content=settingsPanel, Padding=new Thickness(16) };
        var gear = new ToggleButton {
            Style=StudioResource<Style>("StudioIconButtonStyle"),
            Content=new FontIcon { Glyph="\uE713", FontSize=17 },
            VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(0,4,12,0)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(gear,"Settings");
        ToolTipService.SetToolTip(gear,"Settings");
        // Keep the tab strip in an Auto row and the active workspace in a
        // finite Star row. TabView's content presenter must not measure our
        // entire editor at its minimum desired height.
        var shell=new Grid { Background=StudioResource<Brush>("StudioCanvasBrush"), RequestedTheme=ElementTheme.Dark,
            HorizontalAlignment=HorizontalAlignment.Stretch, VerticalAlignment=VerticalAlignment.Stretch };
        shell.RowDefinitions.Add(new() { Height=GridLength.Auto });
        shell.RowDefinitions.Add(new() { Height=GridLength.Auto });
        shell.RowDefinitions.Add(new() { Height=new GridLength(1,GridUnitType.Star) });
        shell.RowDefinitions.Add(new() { Height=GridLength.Auto });
        var commandBar = new Grid { ColumnSpacing=8 };
        commandBar.ColumnDefinitions.Add(new() { Width=new GridLength(1,GridUnitType.Star) });
        commandBar.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
        commandBar.Children.Add(headerScroll);
        Grid.SetColumn(gear,1); commandBar.Children.Add(gear);
        shell.Children.Add(commandBar);
        var workspace=_workspace;
        var sceneTab=new TabViewItem { Header="Scene", IsClosable=false };
        var projectPage=(FrameworkElement)projectTab.Content!;
        projectTab.Content=null;
        workspace.TabItems.Add(sceneTab);
        workspace.TabItems.Add(projectTab);
        Grid.SetRow(workspace,1); shell.Children.Add(workspace);
        var pageHost=new Grid { HorizontalAlignment=HorizontalAlignment.Stretch, VerticalAlignment=VerticalAlignment.Stretch };
        Grid.SetRow(pageHost,2);
        shell.Children.Add(pageHost);
        _status.Style=StudioResource<Style>("StudioCaptionStyle");
        _status.Margin=new Thickness(12,0,12,8);
        _status.IsTextSelectionEnabled=true;
        Grid.SetRow(_status,3); shell.Children.Add(_status);
        FrameworkElement[] pages=[root,projectPage,settingsPage];
        foreach(var page in pages) {
            page.HorizontalAlignment=HorizontalAlignment.Stretch;
            page.VerticalAlignment=VerticalAlignment.Stretch;
            page.Visibility=Visibility.Collapsed;
            pageHost.Children.Add(page);
        }
        void SelectWorkspace() {
            int active = gear.IsChecked==true ? 2 : workspace.SelectedIndex;
            _sceneVisible=active==0;
            _nativeView.IsSuspended=!_sceneVisible||_nativeView.Visibility!=Visibility.Visible||showNetwork.IsChecked==true;
            for(int i=0;i<pages.Length;i++)
                pages[i].Visibility=i==active?Visibility.Visible:Visibility.Collapsed;
        }
        workspace.SelectionChanged+=(_,_)=>{ gear.IsChecked=false; SelectWorkspace(); };
        gear.Checked+=(_,_)=>SelectWorkspace();
        gear.Unchecked+=(_,_)=>SelectWorkspace();
        workspace.SelectedIndex=0;
        SelectWorkspace();
        Content=shell;
        root.SizeChanged += (_, _) => ResizePanels();
        _contextPicker.SelectionChanged += async (_, _) => {
            _nodes.SelectedNode = null;
            FilterNodes();
            await InspectSelectionAsync();
        };
        _viewport.SizeChanged += (_, _) => Draw();
        _yaw.ValueChanged += (_, _) => Draw();
        _pitch.ValueChanged += (_, _) => Draw();
        _zoom.ValueChanged += (_, _) => Draw();
        _nodes.ItemInvoked += async (_,e) => {
            if(e.InvokedItem is TreeViewNode n) _nodes.SelectedNode=n;
            else if(e.InvokedItem is SceneEntry entry) SelectPath(entry.Path);
            await RunAsync(InspectSelectionAsync);
        };
        _viewport.PointerPressed += (_, e) => {
            var p = e.GetCurrentPoint(_viewport);
            DetachView();
            _drag = p.Position;
            _panDrag = p.Properties.IsMiddleButtonPressed || p.Properties.IsRightButtonPressed;
            _viewport.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        _viewport.PointerMoved += (_, e) => {
            if (_drag is not Windows.Foundation.Point previous) return;
            var p = e.GetCurrentPoint(_viewport).Position;
            double dx = p.X - previous.X, dy = p.Y - previous.Y;
            _drag = p;
            if (_panDrag) { _panX += dx; _panY += dy; Draw(); }
            else {
                _syncedRotation = null;
                _yaw.Value = ((_yaw.Value + dx * .5 + 180) % 360 + 360) % 360 - 180;
                _pitch.Value = Math.Clamp(_pitch.Value + dy * .5, -89, 89);
            }
        };
        _viewport.PointerReleased += (_, e) => { _drag = null; _viewport.ReleasePointerCapture(e.Pointer); Draw(); };
        _viewport.PointerCaptureLost += (_, _) => _drag = null;
        _viewport.PointerWheelChanged += (_, e) => {
            if(Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) {
                scroll.ScrollTo(0,Math.Clamp(scroll.VerticalOffset-e.GetCurrentPoint(_viewport).Properties.MouseWheelDelta,0,scroll.ScrollableHeight),immediateScroll); e.Handled=true; return;
            }
            DetachView();
            _zoom.Value = Math.Clamp(_zoom.Value * Math.Pow(1.12, e.GetCurrentPoint(_viewport).Properties.MouseWheelDelta / 120.0), _zoom.Minimum, _zoom.Maximum);
            e.Handled = true;
        };
        _timer.Tick += async (_, _) => {
            if (DateTime.UtcNow - _lastLauncherRefresh >= TimeSpan.FromSeconds(2)) {
                _lastLauncherRefresh = DateTime.UtcNow;
                bool connected = _bridge?.IsAvailable == true;
                if (!connected && !_busy) _bridge = null;
                _launcher.ViewModel.Refresh(connected);
            }
            if (_bridge != null && !_busy && (_followView.IsChecked==true || (_live.IsOn && Selected!=null) || (_autoApply.IsChecked==true && _pending.Count>0)))
                await RunAsync(async ()=>{
                    if (_autoApply.IsChecked==true && _pending.Count>0 && DateTime.UtcNow-_lastEdit>TimeSpan.FromMilliseconds(350)) await FlushEditsAsync();
                    if (_followView.IsChecked==true && _drag==null) await MatchViewAsync();
                    if (_live.IsOn && Selected!=null) await CheckRevisionAsync();
                });
        };
        _followView.Checked+=async (_,_)=>{if(_bridge!=null) await RunAsync(MatchViewAsync);};
        _timer.Start();
        AppWindow.Closing+=(_,args)=>{if(!_closeAllowed){args.Cancel=true;CloseGpuOrderly();}};
        Closed += (_, _) => { SavePreferences(); _timer.Stop(); _lifetime.Cancel(); };
        LoadPreferences();
        _launcher.ViewModel.Refresh(false);
        root.Loaded += async (_, _) => {
            if(_started)return; _started=true;
            await RunAsync(async()=>{await DiscoverAsync(); if(_sessions.Items.Count==1) await ConnectAsync();});
        };
    }


    private Button Button(string label, Func<Task> action) {
        string plain=label.TrimStart('＋','↓','↻','…','◎','⇄','✓',' ');
        string glyph=plain switch {
            "Discover" or "Load operator catalog" => "\uE721",
            "Connect" => "\uE8A7",
            "Refresh" or "Sync edits" or "Refresh nodes" or "Cook" or "Read attributes" or "Read geometry / parameters" => "\uE72C",
            "Add operator" => "\uE710",
            "Install selected HDA" or "Install HDA file" or "Import BGEO" => "\uE8B5",
            "Export BGEO" => "\uE74E",
            "Browse" => "\uE838",
            "Frame" => "\uE739",
            "Match view" => "\uE895",
            "Apply" => "\uE73E",
            "box" => "\uE7B8",
            "sphere" => "\uE909",
            "torus" => "\uE91F",
            _ => ""
        };
        var content=new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
        if(glyph.Length>0) content.Children.Add(new FontIcon { Glyph=glyph, FontFamily=new FontFamily("Segoe MDL2 Assets"), FontSize=15 });
        content.Children.Add(new TextBlock { Text=plain, VerticalAlignment=VerticalAlignment.Center });
        var b = new Button { Content = content, Style=StudioResource<Style>("StudioActionStyle") };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b,plain);
        ToolTipService.SetToolTip(b,plain);
        b.Click += async (_, _) => await RunAsync(action);
        return b;
    }
    private async Task RunAsync(Func<Task> action) {
        try { await _operationGate.WaitAsync(_lifetime.Token); }
        catch(OperationCanceledException) { return; }
        _busy = true;
        try { await action(); }
        catch (Exception e) { _status.Text = e.Message; }
        finally { _busy = false; _operationGate.Release(); }
    }
    private Task<JsonElement> Request(object request) =>
        (_bridge ?? throw new InvalidOperationException("Connect to Houdini first.")).RequestAsync(request, _lifetime.Token);
    private Task DiscoverAsync() {
        var sessions = new List<SessionEntry>();
        foreach (string directory in Directory.EnumerateDirectories(System.IO.Path.GetTempPath(), "dxsharp-houdini-*")) {
            try {
                using var manifest = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(directory, "session.json")));
                var data = manifest.RootElement;
                if (data.GetProperty("protocol").GetInt32() != 1) continue;
                int pid = data.GetProperty("pid").GetInt32();
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited || !process.ProcessName.StartsWith("houdini", StringComparison.OrdinalIgnoreCase)) continue;
                sessions.Add(new(directory, pid, data.GetProperty("version").GetString()!, data.GetProperty("scene").GetString()!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException) { }
        }
        _sessions.ItemsSource = sessions.OrderBy(x => x.Pid).ToArray();
        if (sessions.Count == 1) _sessions.SelectedIndex = 0;
        _status.Text = sessions.Count == 0 ? "No active bridge. Connect from the DXSharp shelf in Houdini." : $"{sessions.Count} Houdini session(s) found.";
        return Task.CompletedTask;
    }
    private async Task ConnectAsync() {
        if (string.IsNullOrWhiteSpace(_directory.Text))
            throw new InvalidOperationException("Start the Houdini bridge, then Discover and select a session.");
        _bridge = null;
        var candidate = new BridgeClient(_directory.Text.Trim());
        var result = await candidate.RequestAsync(new { action = "ping" }, _lifetime.Token);
        _bridge = candidate;
        _launcher.ViewModel.Refresh(true);
        _revision = -1;
        _previewPath = null; _pending.Clear(); _nodeId=-1; _scene=null; _syncedView=null; _syncedRotation=null;
        _status.Text = $"Connected: Houdini {result.GetProperty("version").GetString()} | {result.GetProperty("scene").GetString()}";
        await RefreshAsync();
        await ReadProjectAsync();
        Draw();
    }
    private async Task RefreshAsync() {
        string? selected = _nodes.SelectedNode?.Content is SceneEntry entry?entry.Path:null;
        var result = await Request(new { action = "scene_graph" });
        _sceneEntries.Clear();
        foreach(var n in result.EnumerateArray()) {
            var sceneEntry=new SceneEntry(n.GetProperty("path").GetString()!,n.GetProperty("isSop").GetBoolean(),n.GetProperty("category").GetString()!,
                n.GetProperty("type").GetString()!,n.GetProperty("childCategory").GetString()!,n.GetProperty("inputs").EnumerateArray().Select(i=>i.GetString()!).ToArray());
            _sceneEntries[sceneEntry.Path]=sceneEntry;
        }
        _allNodes = _sceneEntries.Keys.Order(StringComparer.Ordinal).ToArray();
        FilterNodes();
        SelectPath(selected);
    }
    private void FilterNodes() {
        string? selected = _nodes.SelectedNode?.Content is SceneEntry entry?entry.Path:null;
        var expanded=_treeNodes.Where(x=>x.Value.IsExpanded).Select(x=>x.Key).ToHashSet(StringComparer.Ordinal);
        _nodes.RootNodes.Clear(); _treeNodes.Clear();
        string root = ContextRoot;
        foreach(string path in _allNodes.Where(x => (x == root || x.StartsWith(root + "/", StringComparison.Ordinal)) &&
            x.Contains(_filter.Text.Trim(),StringComparison.OrdinalIgnoreCase))) {
            TreeViewNode? parent=null;
            string prefix="";
            foreach(string part in path.Split('/',StringSplitOptions.RemoveEmptyEntries)) {
                prefix+="/"+part;
                if (prefix == root) continue;
                if(!_treeNodes.TryGetValue(prefix,out var node)) {
                    node=new TreeViewNode { Content=_sceneEntries.GetValueOrDefault(prefix)??new SceneEntry(prefix,false), IsExpanded=expanded.Contains(prefix)||!string.IsNullOrWhiteSpace(_filter.Text) };
                    _treeNodes.Add(prefix,node);
                    if(parent==null) _nodes.RootNodes.Add(node); else parent.Children.Add(node);
                }
                parent=node;
            }
        }
        SelectPath(selected);
        UpdateContext();
    }
    private async Task CheckRevisionAsync() {
        string path = Selected!;
        if (_previewPath==path && _parameters.XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(_parameters.XamlRoot) is DependencyObject focused) {
            for (DependencyObject? parent=focused;parent!=null;parent=VisualTreeHelper.GetParent(parent)) if (ReferenceEquals(parent,_parameters)) return;
        }
        if(_pending.Keys.Any(k=>k.Path==path) && _previewPath==path) return;
        var result = await Request(new { action = "revision", path });
        if (Selected == path && (_previewPath != path || _revision != result.GetProperty("cook").GetInt32() || _nodeId!=result.GetProperty("id").GetInt64() || _scene!=result.GetProperty("scene").GetString()))
            await InspectAsync();
    }
    private async Task RecookAsync() {
        string path = Selected ?? throw new InvalidOperationException("Select a SOP first.");
        await Request(new { action = "recook", path });
        await InspectAsync();
    }
    private async Task BrowseAsync() {
        var picker=new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".bgeo");
        picker.FileTypeFilter.Add(".sc");
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file=await picker.PickSingleFileAsync();
        if(file!=null) _file.Text=file.Path;
    }
    private string GeometryFile() {
        string file = _file.Text.Trim().Trim('"');
        if (!System.IO.Path.IsPathFullyQualified(file)) throw new InvalidOperationException("Enter an absolute BGEO file path.");
        return file;
    }
    private async Task ImportAsync() {
        var result = await Request(new { action = "import", file = GeometryFile() });
        _filter.Text = "";
        await RefreshAsync();
        SelectPath(result.GetString());
        await InspectAsync();
    }
    private async Task ExportAsync() {
        string path = Selected ?? throw new InvalidOperationException("Select a SOP first.");
        var result = await Request(new { action = "export", path, file = GeometryFile() });
        _status.Text = $"Exported {result.GetString()}";
    }
    private async Task CreateAsync(string kind) {
        var result = await Request(new { action = "create", kind });
        _filter.Text = "";
        await RefreshAsync();
        SelectPath(result.GetString());
        await InspectAsync();
    }
    private Task InspectAsync()=>InspectAsync(true);
    private async Task InspectAsync(bool rebuildParameters) {
        string path = Selected ?? throw new InvalidOperationException("Select a SOP first.");
        var data = await Request(new { action = "geometry", path });
        if (Selected != path) return;
        _revision = data.TryGetProperty("revision", out var rev) ? rev.GetInt32() : -1;
        _previewPath = path;
        _nodeId=data.GetProperty("nodeId").GetInt64(); _scene=data.GetProperty("scene").GetString();
        _points = data.GetProperty("positions").EnumerateArray().Select(p =>
            new Vector3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle())).ToArray();
        ReadPreviewAttributes(data);
        _triangles = data.TryGetProperty("triangles", out var triangles) ? triangles.EnumerateArray().Select(x => x.GetInt32()).ToArray() : [];
        _edges = data.GetProperty("edges").EnumerateArray().Select(e => (e[0].GetInt32(), e[1].GetInt32())).ToArray();
        Draw();
        int sourcePoints = data.TryGetProperty("sourcePoints", out var source) ? source.GetInt32() : _points.Length;
        int unsupported = data.TryGetProperty("unsupported", out var skipped) ? skipped.GetInt32() : 0;
        _status.Text = $"{path} | {sourcePoints:N0} source points | {data.GetProperty("primitives").GetInt32():N0} primitives | {_edges.Length:N0} preview edges | Cook {_revision}" +
            (unsupported > 0 ? $" | {unsupported} unsupported primitives" : "");
        if(!rebuildParameters || _pending.Keys.Any(k=>k.Path==path)) return;
        var parms = await Request(new { action = "tuples", path });
        if (Selected != path) return;
        _parameters.Children.Clear();
        foreach (var p in parms.EnumerateArray()) AddParameter(path,p);
    }

    private void ReadPreviewAttributes(JsonElement data) {
        Vector3[] ReadVectors(string name) => data.TryGetProperty(name, out var values)
            ? values.EnumerateArray().Select(v => new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle())).ToArray() : [];
        _colors = ReadVectors("colors");
        _normals = ReadVectors("normals");
        _uvs = data.TryGetProperty("uv", out var uv)
            ? uv.EnumerateArray().Select(v => new Vector2(v[0].GetSingle(), v[1].GetSingle())).ToArray() : [];
    }

    private void AddParameter(string path, JsonElement p) {
        string name=p.GetProperty("name").GetString()!, label=p.GetProperty("label").GetString()!;
        string kind=p.GetProperty("kind").GetString()!;
        var group=new StackPanel { Spacing=5, Margin=new Thickness(0,4,0,6) };
        var titleRow=new Grid { ColumnSpacing=6 };
        titleRow.ColumnDefinitions.Add(new() { Width=new GridLength(1,GridUnitType.Star) }); titleRow.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
        titleRow.Children.Add(new TextBlock { Text=label, Foreground=Brush(194,222,232), FontWeight=Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment=VerticalAlignment.Center, TextWrapping=TextWrapping.Wrap });
        group.Children.Add(titleRow);
        var tracked=new List<FrameworkElement>();
        var values=p.GetProperty("values").EnumerateArray().ToArray();
        var readers=new List<Func<object>>();
        var keyReaders=new List<Func<double>>();
        string[] basis=[];
        if(kind=="ramp") {
            var keys=p.GetProperty("keys").EnumerateArray().ToArray();
            basis=p.GetProperty("basis").EnumerateArray().Select(x=>x.GetString()!).ToArray();
            for(int i=0;i<keys.Length;i++) {
                var row=new StackPanel { Orientation=Orientation.Horizontal, Spacing=4 };
                var key=new NumberBox { Value=keys[i].GetDouble(), Minimum=0, Maximum=1, Width=90 };
                tracked.Add(key); keyReaders.Add(()=>key.Value); row.Children.Add(key);
                if(values[i].ValueKind==JsonValueKind.Array) {
                    var components=values[i].EnumerateArray().Select(x=>new NumberBox { Value=x.GetDouble(), Width=65 }).ToArray();
                    foreach(var component in components) { row.Children.Add(component); tracked.Add(component); }
                    readers.Add(()=>components.Select(x=>x.Value).ToArray());
                } else {
                    var value=new NumberBox { Value=values[i].GetDouble(), Width=110 };
                    row.Children.Add(value); tracked.Add(value); readers.Add(()=>value.Value);
                }
                group.Children.Add(row);
            }
            group.Children.Add(new TextBlock { Text="Existing ramp keys · interpolation preserved", FontSize=11, Foreground=Brush(140,164,179) });
        } else if(kind=="toggle") {
            var toggle=new ToggleSwitch { IsOn=values[0].ValueKind==JsonValueKind.True || (values[0].ValueKind==JsonValueKind.Number && values[0].GetInt32()!=0) };
            group.Children.Add(toggle); tracked.Add(toggle); readers.Add(()=>toggle.IsOn?1:0);
        } else if(p.TryGetProperty("labels",out var labels) && labels.GetArrayLength()>0 && values.Length==1) {
            var choices=p.GetProperty("choices").EnumerateArray().Select(x=>x.GetString()!).ToArray();
            var combo=new ComboBox { ItemsSource=labels.EnumerateArray().Select(x=>x.GetString()).ToArray(), HorizontalAlignment=HorizontalAlignment.Stretch };
            combo.SelectedIndex=kind=="string"?Array.IndexOf(choices,values[0].GetString()):values[0].GetInt32();
            group.Children.Add(combo); tracked.Add(combo);
            readers.Add(()=>combo.SelectedIndex<0?throw new InvalidOperationException("Choose a menu value."):kind=="string"?choices[combo.SelectedIndex]:(object)combo.SelectedIndex);
        } else if(kind=="string") {
            foreach(var v in values) {
                var input=new TextBox { Text=v.GetString()??"" };
                group.Children.Add(input); tracked.Add(input); readers.Add(()=>input.Text);
            }
        } else {
            var fields=new Grid { ColumnSpacing=4 };
            var controls=new List<NumberBox>();
            for(int i=0;i<values.Length;i++) {
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
                var input=new NumberBox { Value=values[i].GetDouble(), SmallChange=kind=="int"?1:.1, MinWidth=0,
                    Header=values.Length>1?(kind=="color"?"RGBA"[Math.Min(i,3)].ToString():i<4?"XYZW"[i].ToString():i.ToString()):null };
                controls.Add(input); tracked.Add(input); Grid.SetColumn(input,i); fields.Children.Add(input);
                readers.Add(()=>kind=="int"?(object)(input.Value==Math.Truncate(input.Value)?checked((int)input.Value):throw new InvalidOperationException("Integer value required.")):input.Value);
            }
            group.Children.Add(fields);
            if(kind=="color" && controls.Count>=3) {
                byte Channel(double x)=>(byte)Math.Clamp(Math.Round(x*255),0,255);
                var picker=new ColorPicker { Color=ColorHelper.FromArgb(255,Channel(controls[0].Value),Channel(controls[1].Value),Channel(controls[2].Value)), IsAlphaEnabled=false, IsColorChannelTextInputVisible=false };
                picker.ColorChanged+=(_,e)=>{controls[0].Value=e.NewColor.R/255.0;controls[1].Value=e.NewColor.G/255.0;controls[2].Value=e.NewColor.B/255.0;};
                group.Children.Add(new Button { Content="Color picker", Flyout=new Flyout { Content=picker } });
            }
        }
        long nodeId=_nodeId; string? scene=_scene;
        object Payload() {
            var data=readers.Select(x=>x()).ToArray();
            return kind=="ramp" ? new { action="set_tuple", path, name, nodeId, scene, values=data, keys=keyReaders.Select(x=>x()).ToArray(), basis } : (object)new { action="set_tuple", path, name, nodeId, scene, values=data };
        }
        string? baseline=null;
        try { baseline=JsonSerializer.Serialize(Payload()); } catch(Exception) { }
        void MarkDirty() {
            if(Selected!=path || _previewPath!=path) return;
            try { var payload=Payload(); if(JsonSerializer.Serialize(payload)==baseline && !_pending.ContainsKey((path,name))) return; _pending[(path,name)]=payload; _lastEdit=DateTime.UtcNow; }
            catch(Exception ex) { _status.Text=ex.Message; }
        }
        var apply=Button("Apply",async ()=>{
            if(Selected!=path) throw new InvalidOperationException("Selection changed.");
            _pending[(path,name)]=Payload();
            await FlushEditsAsync();
        });
        apply.Content=new FontIcon { FontFamily=new FontFamily("Segoe MDL2 Assets"), Glyph="\uE72C", FontSize=14 };
        apply.Background=Brush(19,112,123); apply.Padding=new Thickness(7); 
        Grid.SetColumn(apply,1); titleRow.Children.Add(apply);
        foreach(var field in tracked) {
            if(field is NumberBox number) number.ValueChanged+=(_,_)=>MarkDirty();
            else if(field is TextBox text) text.LostFocus+=(_,_)=>MarkDirty();
            else if(field is ComboBox combo) combo.SelectionChanged+=(_,_)=>MarkDirty();
            else if(field is ToggleSwitch toggle) toggle.Toggled+=(_,_)=>MarkDirty();
        }
        _parameters.Children.Add(new Border { Background=Brush(31,46,59), CornerRadius=new CornerRadius(6), Padding=new Thickness(8), Child=group });
    }
    private async Task FlushEditsAsync() {
        if(_pending.Count==0) { _status.Text="No pending parameter edits."; return; }
        foreach(var pair in _pending.ToArray()) {
            await Request(pair.Value);
            if(_pending.TryGetValue(pair.Key,out var current) && ReferenceEquals(current,pair.Value)) _pending.Remove(pair.Key);
        }
        if(Selected!=null) await InspectAsync(false);
    }
    private async Task ReadProjectAsync() {
        var data=await Request(new { action="project" });
        _project.Text=JsonSerializer.Serialize(data,new JsonSerializerOptions { WriteIndented=true });
        _context.Text="Houdini active network: "+data.GetProperty("network").GetString();
    }
    private void FilterOperators() {
        var matches=_operatorList.Where(x=>(_legacy.IsChecked==true||(!x.Hidden&&!x.Deprecated))&&(x.Name.Contains(_operatorFilter.Text,StringComparison.OrdinalIgnoreCase)||x.Label.Contains(_operatorFilter.Text,StringComparison.OrdinalIgnoreCase))).ToArray();
        _operators.ItemsSource=matches; _catalogCount.Text=$"{matches.Length:N0} / {_operatorList.Count:N0} SOP operators";
    }
    private async Task LoadCatalogAsync() {
        var catalog=await Request(new { action="operators" });
        _operatorList.Clear();
        foreach(var x in catalog.EnumerateArray()) _operatorList.Add(new(x.GetProperty("name").GetString()!,x.GetProperty("label").GetString()!,x.GetProperty("inputs").GetInt32(),x.GetProperty("hidden").GetBoolean(),x.GetProperty("deprecated").GetBoolean()));
        FilterOperators();
        var tools=await Request(new { action="tools" });
        _tools.ItemsSource=tools.EnumerateArray().Select(x=>new ToolEntry(x.GetProperty("name").GetString()!,x.GetProperty("file").GetString()!)).ToArray();
        _status.Text=$"{_operatorList.Count:N0} SOP types · search to narrow the catalog";
    }
    private async Task AddOperatorAsync() {
        var op=_operators.SelectedItem as OperatorEntry??throw new InvalidOperationException("Select an operator.");
        if(op.Inputs>1) throw new InvalidOperationException("This operator requires multiple inputs. Wire it in Houdini first.");
        if(op.Inputs>0 && Selected==null) throw new InvalidOperationException("Select a source SOP.");
        var result=await Request(new { action="operator", kind=op.Name, path=Selected, network=Network });
        _filter.Text=""; await RefreshAsync(); SelectPath(result.GetString()); await InspectAsync();
    }
    private async Task InstallFileAsync() {
        var picker=new Windows.Storage.Pickers.FileOpenPicker();
        foreach(string ext in new[]{".hda",".hdalc",".hdanc",".otl"}) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file=await picker.PickSingleFileAsync();
        if(file==null) return;
        var result=await Request(new { action="install_hda",file=file.Path });
        await LoadCatalogAsync();
        _status.Text="Installed: "+string.Join(", ",result.EnumerateArray().Select(x=>x.GetString()));
    }
    private async Task InstallToolAsync() {
        var tool=_tools.SelectedItem as ToolEntry??throw new InvalidOperationException("Select a SideFX tool.");
        var result=await Request(new { action="install_hda", file=tool.File });
        await LoadCatalogAsync();
        _status.Text="Installed: "+string.Join(", ",result.EnumerateArray().Select(x=>x.GetString()));
    }
    private async Task ReadAttributesAsync() {
        if (Selected is not string path) {
            _attributeStatus.Text = "Select a SOP to read its geometry attributes.";
            return;
        }
        _attributeRows.Children.Clear();
        _attributeStatus.Foreground = StudioResource<Brush>("StudioMutedBrush");
        _attributeStatus.Text = "Reading cooked geometry…";
        try {
            var data = await Request(new { action="attributes",path });
            if (Selected != path) return;
            var groups = data.EnumerateArray().GroupBy(attribute => attribute.GetProperty("owner").GetString());
            foreach (var group in groups) {
                _attributeRows.Children.Add(StudioText(group.Key ?? "Attributes", "StudioTitleStyle"));
                foreach (var attribute in group) {
                    var samples = string.Join("\n", attribute.GetProperty("values").EnumerateArray().Select(value => value.GetString()));
                    var row = new Expander {
                        Header = $"{attribute.GetProperty("name").GetString()}   ·   {attribute.GetProperty("type").GetString()} × {attribute.GetProperty("size").GetInt32()}",
                        Content = StudioText(samples.Length > 0 ? samples : "No values in the sample.", "StudioPathStyle"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };
                    _attributeRows.Children.Add(row);
                }
            }
            _attributeStatus.Text = data.GetArrayLength() == 0
                ? "This SOP has no geometry attributes."
                : $"{data.GetArrayLength()} attributes · up to 8 sample values each";
        } catch (Exception error) {
            if (Selected == path && !_closing) {
                _attributeStatus.Foreground = StudioResource<Brush>("StudioErrorBrush");
                _attributeStatus.Text = $"Could not read attributes. {error.Message}";
            }
        }
    }
    private void DetachView() { _followView.IsChecked=false; _syncedView=null; _syncedRotation=null; _viewStatus.Text="Local camera"; }
    private static Matrix4x4 ReadMatrix(JsonElement data) {
        var m=data.EnumerateArray().Select(x=>x.GetSingle()).ToArray();
        if(m.Length!=16) throw new InvalidDataException("Expected a 4x4 matrix.");
        return new(m[0],m[1],m[2],m[3],m[4],m[5],m[6],m[7],m[8],m[9],m[10],m[11],m[12],m[13],m[14],m[15]);
    }
    private async Task MatchViewAsync() {
        string? path = Selected ?? SelectedStage;
        var view=await Request(new { action="view", path });
        if ((Selected ?? SelectedStage) != path) return;
        var m=view.GetProperty("rotation").EnumerateArray().Select(x=>x.GetSingle()).ToArray();
        var rotation=Matrix4x4.Transpose(new Matrix4x4(m[0],m[1],m[2],0,m[3],m[4],m[5],0,m[6],m[7],m[8],0,0,0,0,1));
        SyncedView? projected=null;
        if(view.TryGetProperty("toCamera",out var camera)&&view.TryGetProperty("toPixels",out var pixels)) {
            var size=view.GetProperty("resolution").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            if(size.Length==2 && size[0]>0 && size[1]>0)
                projected=new(ReadMatrix(camera),ReadMatrix(pixels),size[0],size[1],view.GetProperty("perspective").GetBoolean());
        }
        _viewStatus.Text=(_followView.IsChecked==true?"Following ":"Matched ")+(view.GetProperty("viewport").GetString()??"Houdini")+(projected.HasValue?" · camera + projection":" · orientation only");
        if(_syncedRotation!=rotation||_syncedView!=projected) { _syncedRotation=rotation; _syncedView=projected; Draw(); }
    }
    private void Draw() {
        if (_networkView.Visibility == Visibility.Visible) return;
        if(_drawPending || _viewport.ActualWidth<=0 || _viewport.ActualHeight<=0) return;
        _drawPending=true;
        DispatcherQueue.TryEnqueue(()=>{
            _drawPending=false;
            if(_viewport.ActualWidth<=0||_viewport.ActualHeight<=0)return;
            _viewportHint.Visibility = _points.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _viewportHint.Text = _bridge is null ? "Connect to Houdini to browse the scene."
                : SelectedStage is not null ? "This LOP has no visible polygon meshes to preview."
                : Selected is null ? "Select a SOP to preview its geometry." : "The selected SOP has no preview geometry.";
            int limit=_drag!=null?640:_quality.SelectedIndex switch { 0=>640, 2=>1280, _=>960 };
            double factor=Math.Min(1,Math.Min(limit/_viewport.ActualWidth,limit*.75/_viewport.ActualHeight));
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var rotation=_syncedRotation??(Matrix4x4.CreateRotationY((float)(_yaw.Value*Math.PI/180))*Matrix4x4.CreateRotationX((float)(_pitch.Value*Math.PI/180)));
            if(_closing)return;
            try {if(DrawGpu(rotation))return;} catch(Exception error){_gpuFailed=true;_backend.SelectedIndex=1;_status.Text="Preview fallback: "+error.Message;}
            _nativeView.IsSuspended=true;_nativeView.Visibility=Visibility.Collapsed;_preview.Visibility=Visibility.Visible;
            _preview.Width=_viewport.ActualWidth; _preview.Height=_viewport.ActualHeight;
            _preview.Source=_raster.Render((int)(_viewport.ActualWidth*factor),(int)(_viewport.ActualHeight*factor),
                _points,_edges,_triangles,_colors,_normals,_uvs,rotation,_zoom.Value,_panX*factor,_panY*factor,
                Math.Max(0,_shading.SelectedIndex),Math.Max(0,_gpuMode.SelectedIndex),_syncedView,_workspaceState.ShowGroundGrid);
            _renderTime.Text=_points.Length == 0 ? "" : $"{watch.Elapsed.TotalMilliseconds:F0} ms · CPU"+(_workspaceState.ShowGroundGrid?" · Ground grid":_backend.SelectedIndex==0?" fallback":"");
        });
    }
}
