using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DXSharp.Houdini.Geometry;

namespace DXSharp.Houdini.Studio;

internal sealed record WorkflowChoice(string Id, string Label, string Hint, string InitialArgument = "");

internal sealed partial class WorkflowStepViewModel(WorkflowChoice node, string argument) : ObservableObject {
    public string Label => node.Label;
    public string Hint => node.Hint;
    public string Node => node.Id;
    [ObservableProperty] public partial string Argument { get; set; } = argument;
}

internal sealed partial class WorkflowViewModel : ObservableObject {
    private sealed class RunProgress(Action<string> append) : IProgress<string> {
        public void Report(string value) => append(value);
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly WorkflowRunner _runner;
    private readonly Func<Task<string?>> _open;
    private readonly Func<Task<string?>> _save;
    public ObservableCollection<WorkflowStepViewModel> Steps { get; } = [];
    public WorkflowChoice[] Catalog { get; } = [
        new("houdini.sop", "Cook Houdini SOP", "SOP path. Produces a compiled triangle mesh.", "/obj/geo1/OUT"),
        new("houdini.attributes", "Pack SOP attributes", "Three lines: SOP path, attribute owner, then comma-separated numeric attributes.", "/obj/geo1/OUT\nPoint\nP,v"),
        new("dxam.read", "Read DXAM", "Input .dxam file. Produces a compiled mesh."),
        new("dxam.write", "Write DXAM", "Output .dxam file for the preceding mesh."),
        new("mesh.pack", "Pack vertex buffer", "Comma-separated Houdini attributes in runtime field order.", "P,N,Cd,uv"),
        new("buffer.write", "Write runtime buffer", "Output path for raw bytes and their JSON layout sidecar."),
        new("hlsl.compute", "Dispatch HLSL", "Compute shader with Main and a single RWStructuredBuffer<uint> at u0. Writes output[0].", StudioWorkflowNodes.ComputeExample),
        new("uint.write", "Write UInt32", "Output path for one little-endian UInt32 from the preceding compute step.")
    ];

    [ObservableProperty] public partial WorkflowChoice? Choice { get; set; }
    [ObservableProperty] public partial WorkflowStepViewModel? SelectedStep { get; set; }
    [ObservableProperty] public partial string Output { get; set; } = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand), nameof(RemoveCommand), nameof(MoveUpCommand),
        nameof(MoveDownCommand), nameof(RunCommand), nameof(OpenCommand), nameof(SaveCommand), nameof(ComputeExampleCommand))]
    public partial bool IsRunning { get; set; }

    public WorkflowViewModel(WorkflowRunner runner, Func<Task<string?>> open, Func<Task<string?>> save) {
        _runner = runner;
        _open = open;
        _save = save;
        Choice = Catalog[0];
        ComputeExample();
    }

    private bool CanEdit() => !IsRunning;
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Add() {
        if (Choice is not { } node) return;
        var step = new WorkflowStepViewModel(node, node.InitialArgument);
        Steps.Add(step);
        SelectedStep = step;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Remove() {
        if (SelectedStep is { } step) Steps.Remove(step);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))] private void MoveUp() => Move(-1);
    [RelayCommand(CanExecute = nameof(CanEdit))] private void MoveDown() => Move(1);
    private void Move(int delta) {
        if (SelectedStep is not { } step) return;
        int index = Steps.IndexOf(step), target = index + delta;
        if (index >= 0 && target >= 0 && target < Steps.Count) Steps.Move(index, target);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ComputeExample() {
        var node = Catalog.Single(item => item.Id == "hlsl.compute");
        Steps.Clear();
        var step = new WorkflowStepViewModel(node, node.InitialArgument);
        Steps.Add(step);
        SelectedStep = step;
        Output = "";
    }

    [RelayCommand(CanExecute = nameof(CanEdit), IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken token) {
        Output = "";
        IsRunning = true;
        try {
            var result = await _runner.RunAsync(Snapshot(), new RunProgress(Append), token);
            Append(result switch {
                uint value => $"Result · {value}",
                CompiledMesh mesh => $"Result · {mesh.Vertices.Length:N0} vertices, {mesh.Indices.Length:N0} indices",
                RuntimeBufferBake buffer => $"Result · {buffer.ElementCount:N0} elements, {buffer.Stride} bytes per element",
                _ => "Workflow complete."
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Append("Canceled between steps."); }
        catch (Exception exception) { Append(exception.Message); }
        finally { IsRunning = false; }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task OpenAsync() {
        try {
            if (await _open() is not string path) return;
            await using var file = File.OpenRead(path);
            var document = await JsonSerializer.DeserializeAsync<WorkflowDocument>(file, JsonOptions);
            if (document?.Version != WorkflowDocument.CurrentVersion || document.Steps is not { Length: <= 100 })
                throw new InvalidDataException("Expected a version 1 workflow with at most 100 steps.");
            var steps = document.Steps.Select(step => new WorkflowStepViewModel(
                Catalog.FirstOrDefault(item => item.Id == step?.Node)
                    ?? throw new InvalidDataException($"Unknown workflow node '{step?.Node}'."), step!.Argument ?? "")).ToArray();
            Steps.Clear();
            foreach (var step in steps) Steps.Add(step);
            SelectedStep = Steps.FirstOrDefault();
            Output = "";
        } catch (Exception exception) { Append(exception.Message); }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync() {
        try {
            if (await _save() is not string path) return;
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(Snapshot(), JsonOptions));
            Append($"Saved {Path.GetFileName(path)}");
        } catch (Exception exception) { Append(exception.Message); }
    }

    private WorkflowDocument Snapshot() =>
        new(WorkflowDocument.CurrentVersion, Steps.Select(step => new WorkflowStep(step.Node, step.Argument)).ToArray());
    private void Append(string message) => Output += (Output.Length == 0 ? "" : Environment.NewLine) + message;
}
