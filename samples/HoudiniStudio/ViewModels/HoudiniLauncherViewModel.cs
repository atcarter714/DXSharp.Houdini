using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DXSharp.Houdini.Studio;

public enum BridgeConnectionState { Disconnected, Connecting, Connected }

public sealed partial class HoudiniLauncherViewModel : ObservableObject {
    public sealed record Installation(string Label, string Executable);

    public Func<Task<string?>>? PickSceneAsync { get; set; }
    public Action<string>? ReportError { get; set; }
    public IReadOnlyList<Installation> Installations { get; } = FindInstallations();
    private Installation? _selectedInstallation;
    [ObservableProperty] public partial string ProcessStatus { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStatus), nameof(IsConnected), nameof(IsConnecting))]
    public partial BridgeConnectionState ConnectionState { get; set; }

    public string ConnectionStatus => ConnectionState switch {
        BridgeConnectionState.Connected => "Connected",
        BridgeConnectionState.Connecting => "Connecting…",
        _ => "Disconnected"
    };
    public bool IsConnected => ConnectionState == BridgeConnectionState.Connected;
    public bool IsConnecting => ConnectionState == BridgeConnectionState.Connecting;

    public HoudiniLauncherViewModel() {
        ProcessStatus = "Houdini closed";
    }

    public void Refresh(bool connected) {
        var processes = Process.GetProcesses();
        try {
            bool open = processes.Any(p => p.ProcessName is "houdini" or "houdinifx" or "houdinicore" or "hindie" or "happrentice");
            ProcessStatus = open || connected ? "Houdini open" : "Houdini closed";
        } finally {
            foreach (var process in processes) process.Dispose();
        }
    }

    [RelayCommand]
    private void Launch() => Start(_selectedInstallation ?? Installations.FirstOrDefault(), null);

    [RelayCommand]
    private async Task OpenWithAsync(Installation? installation) {
        if (PickSceneAsync is null) return;
        try {
            if (await PickSceneAsync() is string path) {
                _selectedInstallation = installation ?? _selectedInstallation ?? Installations.FirstOrDefault();
                Start(_selectedInstallation, path);
            }
        } catch (Exception error) { ReportError?.Invoke(error.Message); }
    }

    private void Start(Installation? installation, string? path) {
        if (installation is null) {
            ReportError?.Invoke("No Houdini installation found. Set HFS for a custom installation.");
            return;
        }
        try {
            var start = new ProcessStartInfo(installation.Executable) { UseShellExecute = false };
            if (path is not null) start.ArgumentList.Add(path);
            using var process = Process.Start(start);
            if (process is null) throw new InvalidOperationException("Windows did not start Houdini.");
            ProcessStatus = "Houdini starting";
        } catch (Exception error) { ReportError?.Invoke(error.Message); }
    }

    private static IReadOnlyList<Installation> FindInstallations() {
        var roots = new List<string>();
        foreach (string variable in new[] { "DXSHARP_HOUDINI_ROOT", "HFS" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: >0 } root) roots.Add(root);
        string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Side Effects Software");
        if (Directory.Exists(standard)) {
            roots.AddRange(Directory.EnumerateDirectories(standard, "Houdini *")
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(path)["Houdini ".Length..], out var version) ? version : new Version()));
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(root => new Installation(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), Path.Combine(root, "bin", "houdini.exe")))
            .Where(installation => File.Exists(installation.Executable)).ToArray();
    }
}
