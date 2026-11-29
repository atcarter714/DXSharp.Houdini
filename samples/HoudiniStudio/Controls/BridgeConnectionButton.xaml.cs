using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DXSharp.Houdini.Studio;

public sealed partial class BridgeConnectionButton : UserControl {
    private BridgeConnectionState? _state;

    internal event RoutedEventHandler Click {
        add => ActionButton.Click += value;
        remove => ActionButton.Click -= value;
    }

    public BridgeConnectionButton() {
        InitializeComponent();
        Update(BridgeConnectionState.Disconnected, canConnect: false);
    }

    internal void Update(BridgeConnectionState state, bool canConnect) {
        ActionButton.IsEnabled = state != BridgeConnectionState.Disconnected || canConnect;
        if (_state == state) return;
        _state = state;

        bool connecting = state == BridgeConnectionState.Connecting;
        bool connected = state == BridgeConnectionState.Connected;
        Plug.Visibility = state == BridgeConnectionState.Disconnected ? Visibility.Visible : Visibility.Collapsed;
        Unplug.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        Spinner.Visibility = connecting ? Visibility.Visible : Visibility.Collapsed;
        Spinner.IsActive = connecting;

        string action = connecting ? "Cancel connection" : connected ? "Disconnect" : "Connect";
        AutomationProperties.SetName(ActionButton, action);
        ToolTipService.SetToolTip(ActionButton, action);
        string brush = connected ? "StudioDisconnectBrush" : "StudioConnectBrush";
        ActionButton.Background = (Brush)Application.Current.Resources[brush];
        ActionButton.Foreground = (Brush)Application.Current.Resources["StudioTextBrush"];
    }
}
