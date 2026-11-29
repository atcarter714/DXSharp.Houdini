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
        thumb.DragDelta += (_, args) => resize(args.HorizontalChange);
        thumb.KeyDown += (_, args) => {
            if (args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
            resize(args.Key == VirtualKey.Left ? -12 : 12);
            args.Handled = true;
        };
        return thumb;
    }
}
