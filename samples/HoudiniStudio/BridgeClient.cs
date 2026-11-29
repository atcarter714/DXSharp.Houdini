using System.Text.Json;
namespace DXSharp.Houdini.Studio;

internal sealed class BridgeClient( string directory ) {
    private readonly string _directory = Path.GetFullPath( directory );
    public bool IsAvailable {
        get {
            try {
                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "session.json")));
                using var process = System.Diagnostics.Process.GetProcessById(manifest.RootElement.GetProperty("pid").GetInt32());
                return !process.HasExited;
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException) {
                return false;
            }
        }
    }
    public async Task<JsonElement> RequestAsync( object request, CancellationToken token ) {
        if ( !Directory.Exists( _directory ) ) throw new DirectoryNotFoundException( _directory );
        string key = Guid.NewGuid().ToString( "N" );
        string input = Path.Combine( _directory, key + ".request.json" );
        string output = Path.Combine( _directory, key + ".response.json" );
        string staging = input + ".tmp";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource( token );
        timeout.CancelAfter( TimeSpan.FromSeconds( 60 ) );
        try {
            await File.WriteAllTextAsync( staging, JsonSerializer.Serialize( request ), timeout.Token );
            File.Move( staging, input );
            while ( !File.Exists( output ) ) {
                if (!Directory.Exists(_directory)) throw new IOException("Houdini bridge disconnected.");
                await Task.Delay( 40, timeout.Token );
            }
            using var doc = await ReadResponseAsync( output, timeout.Token );
            var root = doc.RootElement;
            if ( !root.GetProperty( "ok" ).GetBoolean() )
                throw new InvalidOperationException( root.GetProperty( "error" ).GetString() );
            return root.GetProperty( "data" ).Clone();
        }
        finally {
            foreach(string file in new[]{staging,input,output}) {
                try { File.Delete(file); } catch(IOException) { } catch(UnauthorizedAccessException) { }
            }
        }
    }

    // The bridge publishes completed responses with an atomic rename. On
    // Windows, a scanner/indexer or other process may briefly deny access
    // after publication. Retry only opening/reading the same response,
    // never submitting a second request (which could duplicate an edit).
    private static async Task<JsonDocument> ReadResponseAsync( string path, CancellationToken token ) {
        for ( int attempt = 0; ; ++attempt ) {
            token.ThrowIfCancellationRequested();
            try {
                await using var stream = new FileStream( path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan );
                return await JsonDocument.ParseAsync( stream, cancellationToken: token );
            }
            catch ( IOException ex ) when ( attempt < 8 && IsSharingViolation( ex ) ) {
                await Task.Delay( Math.Min( 250, 20 << attempt ), token );
            }
        }
    }

    private static bool IsSharingViolation( IOException ex ) =>
        OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33;
}
