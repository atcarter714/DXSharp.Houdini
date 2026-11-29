using CommunityToolkit.Mvvm.ComponentModel;

namespace DXSharp.Houdini.Studio;

internal sealed partial class StudioWorkspaceViewModel : ObservableObject {
    [ObservableProperty] public partial double ExplorerWidth { get; set; }
    [ObservableProperty] public partial double InspectorWidth { get; set; }
    [ObservableProperty] public partial bool ShowGroundGrid { get; set; }

    public StudioWorkspaceViewModel() {
        ExplorerWidth = 248;
        InspectorWidth = 420;
    }
}
