#if !WINDOWS
// Stand-ins for the Windows-only importer on other platforms (the headless --ipad server, e.g. on Linux).
// Content is imported once on Windows and copied over; see docs/LINUX.md.

/// <summary>First-time setup imports from the APK/OBB with Windows tools, so it can't run here.</summary>
static class SetupMode
{
    public static Task RunAsync(int port, bool noWindow, string[] args, Action<string, IHostApplicationLifetime> window)
    {
        Console.WriteLine("No OpenMix content found. Import it on Windows first, then copy the content folder here and");
        Console.WriteLine($"start with --content <folder> or OPENMIX_CONTENT=<folder> (looked in {ContentPaths.Default}). See docs/LINUX.md.");
        Environment.ExitCode = 2;
        return Task.CompletedTask;
    }
}

static class ImportCli
{
    public static int Run(string[] a) { Console.WriteLine("--import needs Windows (it runs the bundled Windows tools)."); return 1; }
}

/// <summary>Card art/music downloads go through the Windows importer; on other platforms the content you copied
/// over is used as-is and the download controls report that they aren't available.</summary>
public sealed class CardContent
{
    public CardContent(string root) { }
    public int Version => 0;
    public Action? Changed { get; set; }
    public object View() => new { state = "idle", error = (string?)null, version = 0, sizeMB = 0.0, doneMB = 0.0, totalMB = 0.0 };
    public object Details() => new { owned = 0, downloaded = 0, storedMB = 0.0 };
    public void Prepare() => Console.WriteLine("cards: downloading card content needs the Windows app; download there and copy the content folder");
    public void Confirm() { }
    public void Cancel() { }
    public void DeleteAll() { }
}
#endif
