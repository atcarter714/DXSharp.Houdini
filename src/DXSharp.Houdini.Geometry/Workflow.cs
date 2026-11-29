namespace DXSharp.Houdini.Geometry;

public sealed record WorkflowStep(string Node, string Argument);
public sealed record WorkflowDocument(int Version, WorkflowStep[] Steps) {
    public const int CurrentVersion = 1;
}

/// <summary>A registered operation receives the C# output of its predecessor, or null for a source.</summary>
public sealed record WorkflowNode(string Id, Type? InputType, Type OutputType,
    Func<object?, string, CancellationToken, Task<object>> ExecuteAsync);

public sealed class WorkflowRunner(IEnumerable<WorkflowNode> nodes) {
    private readonly Dictionary<string, WorkflowNode> _nodes = nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);

    public async Task<object?> RunAsync(WorkflowDocument workflow, IProgress<string>? progress, CancellationToken token) {
        if (workflow.Version != WorkflowDocument.CurrentVersion || workflow.Steps is not { Length: > 0 and <= 100 })
            throw new InvalidDataException("Expected a version 1 workflow with 1 to 100 steps.");
        var plan = new List<(WorkflowStep Step, WorkflowNode Node)>();
        Type? previous = null;
        foreach (var step in workflow.Steps) {
            if (step?.Node is null || !_nodes.TryGetValue(step.Node, out var node))
                throw new InvalidDataException($"Unknown workflow node '{step?.Node}'.");
            if (node.InputType is Type input && (previous is null || !input.IsAssignableFrom(previous)))
                throw new InvalidDataException($"Step {plan.Count + 1} ({node.Id}) expects {input.Name} from the preceding step.");
            plan.Add((step, node));
            previous = node.OutputType;
        }
        object? value = null;
        foreach (var (step, node) in plan) {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Running {node.Id}");
            value = await node.ExecuteAsync(node.InputType is null ? null : value, step.Argument ?? "", token);
            if (!node.OutputType.IsInstanceOfType(value))
                throw new InvalidOperationException($"{node.Id} did not produce {node.OutputType.Name}.");
            progress?.Report($"Completed {node.Id}");
        }
        return value;
    }
}
