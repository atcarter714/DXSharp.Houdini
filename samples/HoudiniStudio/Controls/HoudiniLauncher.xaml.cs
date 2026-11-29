using Microsoft.UI.Xaml.Controls;

namespace DXSharp.Houdini.Studio;

public sealed partial class HoudiniLauncher : UserControl {
    public HoudiniLauncherViewModel ViewModel { get; } = new();
    internal void SetSessionFlyout(Flyout flyout) => BridgeMenu.Flyout = flyout;
    internal void ShowSessions() => BridgeMenu.Flyout?.ShowAt(BridgeMenu);

    public HoudiniLauncher() {
        InitializeComponent();
        var menu = new MenuFlyout();
        var openWith = new MenuFlyoutSubItem { Text = "Open scene with" };
        foreach (var installation in ViewModel.Installations) {
            openWith.Items.Add(new MenuFlyoutItem {
                Text = installation.Label,
                Command = ViewModel.OpenWithCommand,
                CommandParameter = installation
            });
        }
        openWith.IsEnabled = openWith.Items.Count > 0;
        menu.Items.Add(openWith);
        BridgeMenu.ContextFlyout = menu;
    }
}
