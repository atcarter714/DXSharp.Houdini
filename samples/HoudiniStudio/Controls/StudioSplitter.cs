using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;

namespace DXSharp.Houdini.Studio;

internal static class StudioSplitter {
    public static Thumb Create(string name, Action<double> resize) {
        var thumb = new Thumb { Style = (Style)Application.Current.Resources["StudioSplitterStyle"] };
        AutomationProperties.SetName(thumb, name);
        ToolTipService.SetToolTip(thumb, $"{name}. Drag or use the Left and Right arrow keys.");
        var normal = thumb.Background;
        var accent = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["StudioAccentBrush"];
        thumb.PointerEntered += (_, _) => thumb.Background = accent;
        thumb.PointerExited += (_, _) => { if (!thumb.IsDragging) thumb.Background = normal; };
        thumb.DragStarted += (_, _) => thumb.Background = accent;
        thumb.DragCompleted += (_, _) => thumb.Background = normal;
        thumb.DragDelta += (_, args) => resize(args.HorizontalChange);
        thumb.KeyDown += (_, args) => {
            if (args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
            resize(args.Key == VirtualKey.Left ? -12 : 12);
            args.Handled = true;
        };
        return thumb;
    }
}
