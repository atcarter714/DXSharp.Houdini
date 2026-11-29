using Microsoft.UI.Xaml.Controls;

namespace DXSharp.Houdini.Studio;

public sealed partial class WorkflowDesigner : UserControl {
    internal WorkflowViewModel ViewModel { get; }

    internal WorkflowDesigner(WorkflowViewModel viewModel) {
        ViewModel = viewModel;
        InitializeComponent();
    }
}
