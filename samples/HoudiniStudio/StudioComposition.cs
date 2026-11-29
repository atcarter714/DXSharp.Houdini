using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DXSharp.Houdini.Geometry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DXSharp.Houdini.Studio;

internal sealed partial class StudioWindow {
    private readonly ToggleButton _compositionToggle = new() { Content="Composition" };
    private readonly Grid _composition = new() { Visibility=Visibility.Collapsed };
    private readonly Image _composedImage = new() { Stretch=Stretch.Uniform };
    private readonly NumberBox _compositionOutput = new() { Minimum=0, Maximum=255, Value=0, Width=82 };
    private readonly TextBlock _compositionStatus = new() { TextWrapping=TextWrapping.Wrap };
    private string? _compositionPath;

    private void BuildComposition() {
        _composition.Background = StudioResource<Brush>("StudioSurfaceBrush");
        _composition.RowDefinitions.Add(new() { Height=GridLength.Auto });
        _composition.RowDefinitions.Add(new() { Height=new GridLength(1,GridUnitType.Star) });
        _composition.RowDefinitions.Add(new() { Height=GridLength.Auto });
        var controls = new StackPanel { Orientation=Orientation.Horizontal, Spacing=8, Margin=new Thickness(10) };
        controls.Children.Add(new TextBlock { Text="Output", VerticalAlignment=VerticalAlignment.Center });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_compositionOutput,"COP output index");
        controls.Children.Add(_compositionOutput);
        controls.Children.Add(Button("Cook image", CookCompositionAsync));
        _composition.Children.Add(controls);
        _composedImage.Margin = new Thickness(12,0,12,0);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_composedImage,"Cooked Copernicus image");
        Grid.SetRow(_composedImage,1);
        _composition.Children.Add(_composedImage);
        _compositionStatus.Style = StudioResource<Style>("StudioCaptionStyle");
        _compositionStatus.Margin = new Thickness(12);
        _compositionStatus.Text = "Select a Copernicus node in Scene Explorer.";
        Grid.SetRow(_compositionStatus,2);
        _composition.Children.Add(_compositionStatus);
    }

    private async Task ShowCompositionAsync(string path) {
        _compositionPath = path;
        _compositionToggle.IsChecked = true;
        await CookCompositionAsync();
    }

    private async Task CookCompositionAsync() {
        if (_compositionPath is not string path) return;
        int output = double.IsFinite(_compositionOutput.Value) ? (int)_compositionOutput.Value : 0;
        _composedImage.Source = null;
        _compositionStatus.Text = $"Cooking {path} · output {output}…";
        string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dxsharp-cop-{Guid.NewGuid():N}.rgba32f");
        try {
            var metadata = await Request(new { action="export_cop", path, output, file=scratch });
            int channels = metadata.TryGetProperty("channels",out var count) ? count.GetInt32() : 4;
            var display = await Task.Run(() => CompositionPixels(
                TexturePayload.ReadCop(scratch, metadata, dimensionLimit:8192), channels), _lifetime.Token);
            if (_compositionPath != path) return;
            var bitmap = new WriteableBitmap(display.Width, display.Height);
            using var stream = bitmap.PixelBuffer.AsStream();
            stream.Write(display.Bytes);
            bitmap.Invalidate();
            _composedImage.Source = bitmap;
            string format = channels switch { 1 => "Mono", 2 => "RG", 3 => "RGB", _ => "RGBA" };
            _compositionStatus.Text = $"{path} · output {output} · {metadata.GetProperty("width").GetInt32()} × {metadata.GetProperty("height").GetInt32()} · {format}";
        }
        catch (Exception error) {
            if (_compositionPath == path) _compositionStatus.Text = error.Message;
        }
        finally { if (File.Exists(scratch)) File.Delete(scratch); }
    }

    private static (int Width, int Height, byte[] Bytes) CompositionPixels(TexturePayload image, int channels) {
        double scale = Math.Min(1, 2048d / Math.Max(image.Width,image.Height));
        int width = Math.Max(1,(int)(image.Width*scale)), height = Math.Max(1,(int)(image.Height*scale));
        var pixels = new byte[width*height*4];
        var source = MemoryMarshal.Cast<byte,float>(image.Bytes.AsSpan());
        for (int y=0; y<height; y++) {
            int sourceY = image.Height-1-y*image.Height/height;
            for (int x=0; x<width; x++) {
                int input = (sourceY*image.Width + x*image.Width/width)*4;
                int pixel = (y*width+x)*4;
                float alpha = channels == 4 ? Unit(source[input+3]) : 1;
                pixels[pixel] = DisplayByte(channels == 1 ? source[input] : source[input+2], alpha);
                pixels[pixel+1] = DisplayByte(channels == 1 ? source[input] : source[input+1], alpha);
                pixels[pixel+2] = DisplayByte(source[input], alpha);
                pixels[pixel+3] = (byte)MathF.Round(alpha*255);
            }
        }
        return (width,height,pixels);
    }

    private static float Unit(float value) => float.IsNaN(value) ? 0 : Math.Clamp(value,0,1);
    private static byte DisplayByte(float linear, float alpha) {
        float value = Unit(linear);
        float srgb = value <= .0031308f ? 12.92f*value : 1.055f*MathF.Pow(value,1/2.4f)-.055f;
        return (byte)MathF.Round(srgb*alpha*255);
    }
}
