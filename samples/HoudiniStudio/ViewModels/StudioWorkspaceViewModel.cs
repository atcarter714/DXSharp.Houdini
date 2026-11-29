using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;

namespace DXSharp.Houdini.Studio;

internal sealed partial class StudioWorkspaceViewModel : ObservableObject {
    [ObservableProperty] public partial double ExplorerWidth { get; set; }
    [ObservableProperty] public partial double InspectorWidth { get; set; }
    [ObservableProperty] public partial bool ShowGroundGrid { get; set; }
    [ObservableProperty] public partial int SelectedPage { get; set; }
    [ObservableProperty] public partial bool IsExplorerVisible { get; set; }
    public ObservableCollection<string> RecentActivity { get; } = [];

    public void RecordActivity(string message) {
        if (string.IsNullOrWhiteSpace(message) || RecentActivity.FirstOrDefault() == message) return;
        RecentActivity.Insert(0, message);
        if (RecentActivity.Count > 100) RecentActivity.RemoveAt(100);
    }

    public StudioWorkspaceViewModel() {
        ExplorerWidth = 248;
        InspectorWidth = 420;
    }
}
