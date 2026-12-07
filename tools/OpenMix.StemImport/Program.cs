// StemImport: fills OpenMix's samples folders from a stem library you supply.
//
// Every song in OpenMix's audio_unpacked folder has .fusion patches whose sample_path lines name the stems
// it plays (e.g. "../samples/Superfreak_SAX_Am_132.mogg"). OpenMix plays <same name>.ogg or .wav from that
// samples folder when it exists. This tool finds a library file with the same name (loose, or inside .7z /
// .zip / .rar archives, any subfolder such as "Major Loops"), converts it to Ogg Vorbis with FFmpeg and puts
// it there. Only the files OpenMix asks for are extracted. Existing .ogg/.wav stems are left alone.
//
//   dotnet run --project tools\OpenMix.StemImport -- --library "C:\path\to\library" [--dry-run]
//
// Options:
//   --library <dir>      the stem library (required)
//   --content <dir>      OpenMix's audio_unpacked folder (default: %LOCALAPPDATA%\OpenMix\content\audio_unpacked)
//   --dry-run            only report what would be converted
//   --force              replace stems that are already there
//   --only <text>        only songs whose folder name contains <text>
//   --skip <name>        skip library folders starting with <name> (repeatable; default: "`OBB", "`BNK")
//   --quality <0-10>     Ogg Vorbis quality (default 6)
//   --jobs <n>           archives processed at once (default: half the CPU cores)
//   --7z <path>          7z.exe if it isn't in Program Files or on PATH
//   --ffmpeg <path>      ffmpeg.exe if it isn't on PATH

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

var opt = Options.Parse(args);
if (opt == null) return 2;

Console.OutputEncoding = Encoding.UTF8;
var sw = Stopwatch.StartNew();

// ---- 1. what OpenMix wants -----------------------------------------------------------------------------
if (!Directory.Exists(opt.Content)) { Console.WriteLine($"OpenMix content folder not found: {opt.Content}"); return 1; }
var wanted = Needs.Scan(opt.Content, opt.Only);
int already = wanted.Count(w => w.Exists);
var todo = wanted.Where(w => opt.Force || !w.Exists).ToList();
Console.WriteLine($"OpenMix asks for {wanted.Count} stems across {wanted.Select(w => w.Song).Distinct().Count()} card folders; {already} already in place.");
if (todo.Count == 0) { Console.WriteLine("Nothing to do."); return 0; }

// ---- 2. what the library has ---------------------------------------------------------------------------
if (!Directory.Exists(opt.Library)) { Console.WriteLine($"Library folder not found: {opt.Library}"); return 1; }
string? sevenZip = Tools.Find7z(opt.SevenZip);
string? ffmpeg = opt.DryRun ? null : Tools.FindFfmpeg(opt.Ffmpeg);
var library = new Library(opt, sevenZip);
library.Scan();
Console.WriteLine($"Library: {library.Count} audio files ({library.ArchiveCount} archives{(library.Skipped > 0 ? $", {library.Skipped} skipped" : "")}).");
if (library.ArchiveCount > 0 && sevenZip == null)
    Console.WriteLine("  Archives were skipped: 7-Zip not found. Install it (winget install -e --id 7zip.7zip) or pass --7z <path>.");

// ---- 3. match --------------------------------------------------------------------------------------------
var plan = new List<(Need need, LibFile src, bool fuzzy)>();
var missing = new List<Need>();
var ambiguous = new List<string>();
foreach (var n in todo)
{
    var (src, fuzzy, choices) = library.Match(n.Name);
    if (src == null) { missing.Add(n); continue; }
    if (choices > 1) ambiguous.Add($"{n.Name}: {choices} files, using {src.Display}");
    plan.Add((n, src, fuzzy));
}
Console.WriteLine($"Matched {plan.Count} of {todo.Count} missing stems ({plan.Count(p => p.fuzzy)} by a looser name match); {missing.Count} not in the library.");

var report = new StringBuilder();
report.AppendLine($"StemImport report {DateTime.Now:yyyy-MM-dd HH:mm}");
report.AppendLine($"library: {opt.Library}");
report.AppendLine($"content: {opt.Content}");
report.AppendLine();
if (plan.Any(p => p.fuzzy))
{
    report.AppendLine("Matched by a looser name (check these sound right):");
    foreach (var p in plan.Where(p => p.fuzzy)) report.AppendLine($"  {p.need.Song}: {p.need.Name}  <-  {p.src.Display}");
    report.AppendLine();
}
if (ambiguous.Count > 0)
{
    report.AppendLine("Several library files had the same name:");
    foreach (var a in ambiguous) report.AppendLine("  " + a);
    report.AppendLine();
}
if (missing.Count > 0)
{
    report.AppendLine("Not found in the library (OpenMix keeps playing these parts as MIDI):");
    foreach (var g in missing.GroupBy(m => m.Song).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        report.AppendLine($"  {g.Key}: {string.Join(", ", g.Select(m => m.Name))}");
    report.AppendLine();
}

if (opt.DryRun)
{
    foreach (var g in plan.GroupBy(p => p.need.Song).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Take(15))
        Console.WriteLine($"  {g.Key}: {string.Join(", ", g.Select(p => p.need.Name))}");
    if (plan.Select(p => p.need.Song).Distinct().Count() > 15) Console.WriteLine("  …");
    File.WriteAllText(opt.ReportPath, report.ToString());
    Console.WriteLine($"Dry run: nothing converted. Details: {opt.ReportPath}");
    return 0;
}
if (plan.Count == 0) { File.WriteAllText(opt.ReportPath, report.ToString()); Console.WriteLine($"Details: {opt.ReportPath}"); return 0; }
if (ffmpeg == null) { Console.WriteLine("FFmpeg not found. Install it (winget install -e --id Gyan.FFmpeg), open a new window, or pass --ffmpeg <path>."); return 1; }

// ---- 4. extract + convert, one archive at a time per worker ---------------------------------------------
var tempRoot = Path.Combine(Path.GetTempPath(), "openmix-stemimport-" + Environment.ProcessId);
Directory.CreateDirectory(tempRoot);
int done = 0, failed = 0;
var failures = new ConcurrentBag<string>();
var groups = plan.GroupBy(p => p.src.Archive ?? "").ToList();
var outLock = new object();
try
{
    Parallel.ForEach(groups, new ParallelOptions { MaxDegreeOfParallelism = opt.Jobs }, (g, _) =>
    {
        string? work = null;
        var sources = new Dictionary<LibFile, string>();
        try
        {
            if (g.Key.Length == 0)
                foreach (var p in g) sources[p.src] = p.src.Path;                 // loose files
            else
            {
                work = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                var inner = g.Select(p => p.src.Inner!).Distinct().ToList();
                string err = Tools.Extract(sevenZip!, g.Key, inner, work);
                foreach (var p in g)
                {
                    var f = Path.Combine(work, p.src.Inner!.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(f)) sources[p.src] = f;
                    else failures.Add($"{p.need.Name}: couldn't extract from {Path.GetFileName(g.Key)} {err}".TrimEnd());
                }
            }
            foreach (var p in g)
            {
                if (!sources.TryGetValue(p.src, out var src)) { Interlocked.Increment(ref failed); continue; }
                string err = Tools.Convert(ffmpeg, src, p.need.TargetOgg, opt.Quality);
                if (err.Length == 0)
                {
                    int n = Interlocked.Increment(ref done);
                    if (n % 25 == 0 || n == plan.Count) lock (outLock) Console.WriteLine($"  {n}/{plan.Count} converted…");
                }
                else { Interlocked.Increment(ref failed); failures.Add($"{p.need.Name}: {err}"); }
            }
        }
        catch (Exception ex) { foreach (var p in g) failures.Add($"{p.need.Name}: {ex.Message}"); Interlocked.Add(ref failed, g.Count()); }
        finally { if (work != null) try { Directory.Delete(work, true); } catch { } }
    });
}
finally { try { Directory.Delete(tempRoot, true); } catch { } }

if (!failures.IsEmpty)
{
    report.AppendLine("Failed:");
    foreach (var f in failures.OrderBy(x => x)) report.AppendLine("  " + f);
}
File.WriteAllText(opt.ReportPath, report.ToString());
Console.WriteLine($"Done in {sw.Elapsed.TotalSeconds:0}s: {done} stems converted, {failures.Count} failed, {missing.Count} not in the library.");
Console.WriteLine($"Details: {opt.ReportPath}");
Console.WriteLine("Restart OpenMix (or replay the cards) to hear them.");
return failures.IsEmpty ? 0 : 1;

// ==========================================================================================================

sealed record Need(string Song, string Name, string TargetOgg)
{
    public bool Exists => File.Exists(TargetOgg) || File.Exists(Path.ChangeExtension(TargetOgg, ".wav"));
}

static class Needs
{
    static readonly Regex SamplePath = new(@"sample_path\s+""([^""]+)""", RegexOptions.Compiled);

    /// <summary>Every stem named by a .fusion under the content folder, once per target file.</summary>
    public static List<Need> Scan(string content, string? only)
    {
        var byTarget = new Dictionary<string, Need>(StringComparer.OrdinalIgnoreCase);
        foreach (var fusion in Directory.EnumerateFiles(content, "*.fusion", SearchOption.AllDirectories))
        {
            string song = Path.GetRelativePath(content, fusion).Split(Path.DirectorySeparatorChar, '/')[0];
            if (only != null && song.IndexOf(only, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (song.StartsWith("_")) continue;                                  // _obb and other internal folders
            string text;
            try { text = File.ReadAllText(fusion); } catch { continue; }
            string dir = Path.GetDirectoryName(fusion)!;
            foreach (Match m in SamplePath.Matches(text))
            {
                string rel = m.Groups[1].Value.Replace('\\', '/');
                string name = Path.GetFileNameWithoutExtension(rel);
                if (name.Length == 0) continue;
                string target = Path.GetFullPath(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar)));
                target = Path.ChangeExtension(target, ".ogg");
                byTarget.TryAdd(target, new Need(song, name, target));
            }
        }
        return byTarget.Values.ToList();
    }
}

sealed record LibFile(string Path, string? Archive, string? Inner)
{
    public string Display => Archive == null ? Path : $"{System.IO.Path.GetFileName(Archive)} › {Inner}";
    public string Ext => System.IO.Path.GetExtension(Inner ?? Path).ToLowerInvariant();
}

sealed class Library
{
    static readonly string[] AudioExt = { ".flac", ".wav", ".ogg", ".mp3", ".aif", ".aiff", ".m4a" };
    static readonly string[] ArchiveExt = { ".7z", ".zip", ".rar" };
    readonly Options _opt; readonly string? _7z;
    readonly Dictionary<string, List<LibFile>> _exact = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<LibFile>> _loose = new();
    public int Count { get; private set; }
    public int ArchiveCount { get; private set; }
    public int Skipped { get; private set; }

    public Library(Options opt, string? sevenZip) { _opt = opt; _7z = sevenZip; }

    /// <summary>Letters and digits only, lower case: "BangarangPerc_6" and "Bangarang Perc 6" agree.</summary>
    public static string Key(string name) => new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    void Add(LibFile f, string fileName)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(fileName);
        (_exact.TryGetValue(name, out var a) ? a : _exact[name] = new()).Add(f);
        string k = Key(name);
        (_loose.TryGetValue(k, out var b) ? b : _loose[k] = new()).Add(f);
        Count++;
    }

    public void Scan()
    {
        var archives = new List<string>();
        var stack = new Stack<string>(); stack.Push(_opt.Library);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> subdirs, files;
            try { subdirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var d in subdirs)
            {
                string n = System.IO.Path.GetFileName(d);
                if (_opt.Skip.Any(s => n.StartsWith(s, StringComparison.OrdinalIgnoreCase))) { Skipped++; continue; }
                stack.Push(d);
            }
            foreach (var f in files)
            {
                string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                if (AudioExt.Contains(ext)) Add(new LibFile(f, null, null), f);
                else if (ArchiveExt.Contains(ext)) archives.Add(f);
            }
        }
        ArchiveCount = archives.Count;
        if (_7z == null || archives.Count == 0) return;
        Console.Write($"Reading {archives.Count} archives");
        var listed = new ConcurrentBag<(string archive, List<string> entries)>();
        int read = 0;
        Parallel.ForEach(archives, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, _opt.Jobs) }, a =>
        {
            listed.Add((a, Tools.List(_7z, a)));
            if (Interlocked.Increment(ref read) % 50 == 0) Console.Write(".");
        });
        Console.WriteLine();
        foreach (var (a, entries) in listed.OrderBy(x => x.archive, StringComparer.OrdinalIgnoreCase))
            foreach (var e in entries)
                if (AudioExt.Contains(System.IO.Path.GetExtension(e).ToLowerInvariant()))
                    Add(new LibFile(a + "|" + e, a, e), e.Replace('\\', '/').Split('/').Last());
    }

    /// <summary>Exact name (any case) first, then letters-and-digits only. Prefers FLAC, then the shortest path.</summary>
    public (LibFile? file, bool fuzzy, int choices) Match(string name)
    {
        if (_exact.TryGetValue(name, out var a) && a.Count > 0) return (Best(a), false, a.Count);
        if (_loose.TryGetValue(Key(name), out var b) && b.Count > 0) return (Best(b), true, b.Count);
        return (null, false, 0);
    }

    static LibFile Best(List<LibFile> files) => files
        .OrderBy(f => f.Ext == ".flac" ? 0 : f.Ext == ".wav" ? 1 : 2)
        .ThenBy(f => (f.Inner ?? f.Path).Length)
        .First();
}

static class Tools
{
    public static string? Find7z(string? given)
    {
        var candidates = new List<string?> { given };
        foreach (var pf in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            if (!string.IsNullOrEmpty(pf)) candidates.Add(Path.Combine(pf, "7-Zip", "7z.exe"));
        candidates.Add(OnPath("7z"));
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    public static string? FindFfmpeg(string? given)
    {
        if (!string.IsNullOrEmpty(given) && File.Exists(given)) return given;
        var p = OnPath("ffmpeg");
        if (p != null) return p;
        // winget's Gyan.FFmpeg package unpacks under %LOCALAPPDATA%\Microsoft\WinGet\Packages (PATH updates need a new window)
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winget))
            foreach (var d in Directory.GetDirectories(winget, "Gyan.FFmpeg*"))
                foreach (var f in Directory.EnumerateFiles(d, "ffmpeg.exe", SearchOption.AllDirectories)) return f;
        return null;
    }

    static string? OnPath(string exe)
    {
        var names = OperatingSystem.IsWindows() ? new[] { exe + ".exe" } : new[] { exe };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in names)
            {
                try { var f = Path.Combine(dir.Trim('"'), n); if (File.Exists(f)) return f; } catch { }
            }
        return null;
    }

    static (int code, string stdout, string stderr) Run(string exe, IEnumerable<string> args, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (cwd != null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, err.Result);
    }

    /// <summary>File paths inside an archive (7z -slt listing).</summary>
    public static List<string> List(string sevenZip, string archive)
    {
        var (code, output, _) = Run(sevenZip, new[] { "l", "-slt", "-ba", "-sccUTF-8", archive });
        var list = new List<string>();
        if (code != 0) return list;
        string? path = null; bool folder = false;
        void Flush() { if (path != null && !folder) list.Add(path); path = null; folder = false; }
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Path = ")) { Flush(); path = line[7..]; }
            else if (line.StartsWith("Folder = ")) folder = line.EndsWith("+");
            else if (line.StartsWith("Attributes = ") && line.Length > 13 && line[13] == 'D') folder = true;
        }
        Flush();
        return list;
    }

    /// <summary>Extract the listed entries (keeping their paths) into dest. Returns 7-Zip's error text, if any.</summary>
    public static string Extract(string sevenZip, string archive, List<string> inner, string dest)
    {
        string listFile = Path.Combine(dest, "_files.txt");
        File.WriteAllLines(listFile, inner, new UTF8Encoding(false));
        var (code, _, err) = Run(sevenZip, new[] { "x", "-y", "-sccUTF-8", "-scsUTF-8", "-o" + dest, archive, "@" + listFile });
        return code == 0 ? "" : $"(7-Zip: {err.Trim().Split('\n').LastOrDefault()?.Trim()})";
    }

    /// <summary>Convert to Ogg Vorbis next to the target, then move it into place. Returns an error, or "".</summary>
    public static string Convert(string ffmpeg, string src, string target, int quality)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + ".part.ogg";
        var (code, _, err) = Run(ffmpeg, new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", src, "-vn", "-map_metadata", "-1",
                                                 "-c:a", "libvorbis", "-q:a", quality.ToString(), tmp });
        if (code != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
        {
            try { File.Delete(tmp); } catch { }
            return "FFmpeg: " + (err.Trim().Split('\n').LastOrDefault()?.Trim() ?? $"exit {code}");
        }
        File.Move(tmp, target, overwrite: true);
        return "";
    }
}

sealed class Options
{
    public string Library = "", Content = "", ReportPath = "";
    public string? Only, SevenZip, Ffmpeg;
    public bool DryRun, Force;
    public int Quality = 6, Jobs = Math.Max(2, Environment.ProcessorCount / 2);
    public List<string> Skip = new();

    public static Options? Parse(string[] a)
    {
        var o = new Options();
        bool customSkip = false;
        try
        {
            for (int i = 0; i < a.Length; i++)
                switch (a[i])
                {
                    case "--library": o.Library = a[++i]; break;
                    case "--content": o.Content = a[++i]; break;
                    case "--only": o.Only = a[++i]; break;
                    case "--skip": o.Skip.Add(a[++i]); customSkip = true; break;
                    case "--quality": o.Quality = Math.Clamp(int.Parse(a[++i]), 0, 10); break;
                    case "--jobs": o.Jobs = Math.Max(1, int.Parse(a[++i])); break;
                    case "--7z": o.SevenZip = a[++i]; break;
                    case "--ffmpeg": o.Ffmpeg = a[++i]; break;
                    case "--dry-run": o.DryRun = true; break;
                    case "--force": o.Force = true; break;
                    case "-h": case "--help": Usage(); return null;
                    default: Console.WriteLine($"Unknown option {a[i]}"); Usage(); return null;
                }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException) { Usage(); return null; }
        if (!customSkip) o.Skip.AddRange(new[] { "`OBB", "`BNK" });
        if (o.Library.Length == 0) { Usage(); return null; }
        o.Library = Path.GetFullPath(o.Library);
        if (o.Content.Length == 0)
        {
            string root = Environment.GetEnvironmentVariable("OPENMIX_CONTENT") is { Length: > 0 } env ? env
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMix", "content");
            o.Content = Path.Combine(root, "audio_unpacked");
        }
        o.Content = Path.GetFullPath(o.Content);
        o.ReportPath = Path.Combine(Path.GetDirectoryName(o.Content)!, "stem-import-report.txt");
        return o;
    }

    static void Usage() => Console.WriteLine(
        "Usage: dotnet run --project tools\\OpenMix.StemImport -- --library <folder> [--dry-run] [--force] [--only <text>]\n" +
        "       [--content <audio_unpacked>] [--skip <prefix>] [--quality 0-10] [--jobs n] [--7z <path>] [--ffmpeg <path>]");
}
