using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DXSharp.Houdini.Studio;

public sealed partial class NodeNetworkView : UserControl {
    internal sealed record Node(string Path, string Name, string Type, IReadOnlyList<string> Inputs);
    internal event Action<string>? NodeInvoked;
    internal event Action? ParentInvoked;

    public NodeNetworkView() => InitializeComponent();

    internal void SetContextPicker(ComboBox picker) => NetworkToolbar.Children.Insert(0, picker);

    private void OnParentClicked(object sender, RoutedEventArgs args) => ParentInvoked?.Invoke();

    internal void Show(string network, bool canNavigateUp, IReadOnlyList<Node> nodes, string? selected) {
        NetworkPath.Text = network;
        ParentButton.IsEnabled = canNavigateUp;
        Graph.Children.Clear();
        Empty.Visibility = nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        const double width = 174, height = 58, gapX = 46, gapY = 26;
        var positions = new Dictionary<string, Point>(StringComparer.Ordinal);
        var byPath = nodes.ToDictionary(node => node.Path, StringComparer.Ordinal);
        var outgoing = nodes.ToDictionary(node => node.Path, _ => new List<string>(), StringComparer.Ordinal);
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var levels = nodes.ToDictionary(node => node.Path, _ => 0, StringComparer.Ordinal);
        foreach (var node in nodes) {
            var inputs = node.Inputs.Distinct().Where(byPath.ContainsKey).ToArray();
            pending[node.Path] = inputs.Length;
            foreach (string input in inputs) outgoing[input].Add(node.Path);
        }
        var ready = new Queue<string>(nodes.Where(node => pending[node.Path] == 0).Select(node => node.Path));
        while (ready.TryDequeue(out string? path)) {
            foreach (string output in outgoing[path]) {
                levels[output] = Math.Max(levels[output], levels[path] + 1);
                if (--pending[output] == 0) ready.Enqueue(output);
            }
        }
        foreach (var group in nodes.GroupBy(node => levels[node.Path])) {
            int row = 0;
            foreach (var node in group) positions[node.Path] = new(group.Key * (width + gapX), row++ * (height + gapY));
        }
        Graph.Width = positions.Count == 0 ? 0 : positions.Values.Max(point => point.X) + width;
        Graph.Height = positions.Count == 0 ? 0 : positions.Values.Max(point => point.Y) + height;
        var resources = Application.Current.Resources;
        foreach (var node in nodes) {
            Point target = positions[node.Path];
            foreach (string input in node.Inputs.Distinct()) {
                if (!positions.TryGetValue(input, out Point source)) continue;
                var start = new Point(source.X + width, source.Y + height / 2);
                var end = new Point(target.X, target.Y + height / 2);
                double tangent = Math.Max(18, (end.X - start.X) * .45);
                var figure = new PathFigure { StartPoint = start };
                figure.Segments.Add(new BezierSegment {
                    Point1 = new(start.X + tangent, start.Y),
                    Point2 = new(end.X - tangent, end.Y),
                    Point3 = end
                });
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                Graph.Children.Add(new Microsoft.UI.Xaml.Shapes.Path {
                    Data = geometry, Stroke = (Brush)resources["StudioMutedBrush"],
                    StrokeThickness = 1.5, Opacity = .65, IsHitTestVisible = false
                });
            }
        }
        foreach (var node in nodes) {
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                Style = (Style)resources["StudioControlTitleStyle"] });
            text.Children.Add(new TextBlock { Text = node.Type, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)resources["StudioMutedBrush"], FontSize = 12 });
            var card = new Button { Content = text, Width = width, Height = height,
                Style = (Style)resources["StudioNodeCardStyle"] };
            if (node.Path == selected) card.BorderBrush = (Brush)resources["StudioAccentBrush"];
            ToolTipService.SetToolTip(card, node.Path);
            card.Click += (_, _) => NodeInvoked?.Invoke(node.Path);
            Canvas.SetLeft(card, positions[node.Path].X);
            Canvas.SetTop(card, positions[node.Path].Y);
            Graph.Children.Add(card);
        }
    }
}
