using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The Pet widget's characters: instead of the slime, a character drawn from PNG frames, one file per frame named
/// <c>&lt;animation&gt;_&lt;n&gt;.png</c> (idle_0.png, idle_1.png, thinking_0.png…). They come from a folder the user puts in
/// <c>&lt;config dir&gt;/pets/&lt;name&gt;/</c>, or from the characters built into the agent (<c>pets/</c> in this project,
/// embedded like widgets.json so every installer carries them); a folder of the user's wins over a built-in one of the same
/// name. Nothing has to be built: the panel asks for the frame list (<c>/api/pets/&lt;name&gt;</c>) and then for the frames
/// it needs. An optional <c>pet.json</c> sets the pace and the transitions: <c>{"fps": 6, "anchor": "bottom",
/// "anims": {"working": {"fps": 8}}, "transitions": {"idle&gt;listening": "headphones-on", "sleeping&gt;*": "wake-up"}}</c>.
/// Read-only: plain names only, no subfolders, PNG and that one JSON file.
/// </summary>
public static partial class PetSprites
{
    public const int MaxAnims = 64, MaxFrames = 240;
    private const long MaxFrameBytes = 4 * 1024 * 1024;
    /// <summary>A frame wider or taller than this is left out (as one that is not a PNG): a small file can still decode to
    /// hundreds of megabytes.</summary>
    public const int MaxSide = 2048;
    private const string ResourcePrefix = "pets/";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,39}\z")]   // \z: "$" would let a final line break through
    private static partial Regex PetName();

    // animation names are lower case with dashes; the frame number follows the last underscore
    // (no leading zeros: the panel asks for idle_1.png, never idle_01.png)
    [GeneratedRegex(@"^([a-z0-9][a-z0-9-]{0,39})_(0|[1-9]\d{0,2})\.png\z")]
    private static partial Regex FrameFile();

    /// <summary>One file of a character: its name, size, a stamp that changes with it, and how to read it.</summary>
    internal sealed record PetFile(string Name, long Length, string Stamp, Func<Stream> Open);

    public static bool ValidName(string? name) => name != null && PetName().IsMatch(name);

    private static bool Wanted(string file) => file == "pet.json" || FrameFile().IsMatch(file);

    // the built-in characters, by name: resources named "pets/<name>/<file>" (Windows builds may write "\")
    private static readonly Lazy<Dictionary<string, List<PetFile>>> BuiltIn = new(() => BuiltInFrom(typeof(PetSprites).Assembly));

    internal static Dictionary<string, List<PetFile>> BuiltInFrom(Assembly asm)
    {
        var pets = new Dictionary<string, List<PetFile>>(StringComparer.Ordinal);
        var version = asm.GetName().Version?.ToString() ?? "0";
        foreach (var res in asm.GetManifestResourceNames())
        {
            var parts = res.Replace('\\', '/').Split('/');
            if (parts.Length != 3 || parts[0] + "/" != ResourcePrefix || !ValidName(parts[1]) || !Wanted(parts[2])) continue;
            using var probe = asm.GetManifestResourceStream(res);
            if (probe is null) continue;
            if (!pets.TryGetValue(parts[1], out var list)) pets[parts[1]] = list = [];
            list.Add(new PetFile(parts[2], probe.Length, version, () => asm.GetManifestResourceStream(res)!));
        }
        return pets;
    }

    /// <summary>The files of one character: the user's folder when it holds a frame, else the built-in one, else null.</summary>
    internal static List<PetFile>? Files(string petsDir, string name, Dictionary<string, List<PetFile>>? builtIn = null)
    {
        if (!ValidName(name)) return null;
        var dir = Path.Combine(petsDir, name);
        if (Directory.Exists(dir))
        {
            var own = Directory.EnumerateFiles(dir).Select(p => new FileInfo(p)).Where(f => Wanted(f.Name))
                .Select(f => new PetFile(f.Name, f.Length, f.LastWriteTimeUtc.Ticks.ToString(), () => File.OpenRead(f.FullName))).ToList();
            if (own.Any(f => f.Name != "pet.json")) return own;
        }
        return (builtIn ?? BuiltIn.Value).TryGetValue(name, out var list) ? list : null;
    }

    /// <summary>The characters there are, the user's folders and the built-in ones, sorted by name.</summary>
    internal static List<string> List(string petsDir, Dictionary<string, List<PetFile>>? builtIn = null)
    {
        var names = new SortedSet<string>((builtIn ?? BuiltIn.Value).Keys, StringComparer.Ordinal);
        if (Directory.Exists(petsDir))
            foreach (var dir in Directory.EnumerateDirectories(petsDir))
                if (Path.GetFileName(dir) is { } n && ValidName(n) && Directory.EnumerateFiles(dir, "*.png").Any(f => FrameFile().IsMatch(Path.GetFileName(f))))
                    names.Add(n);
        return [.. names];
    }

    /// <summary>
    /// The frame list of one character, or null when there is none of that name:
    /// { w, h, fps, anchor, v, anims: { name: { n, fps } }, transitions }. An animation counts its frames from 0 up to the
    /// first gap. v changes whenever a frame or pet.json changes, so the panel can keep the frames until then.
    /// </summary>
    internal static Dictionary<string, object>? Manifest(string petsDir, string name, Dictionary<string, List<PetFile>>? builtIn = null)
    {
        if (Files(petsDir, name, builtIn) is not { } files) return null;
        var numbers = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var stamp = new StringBuilder();
        PetFile? options = null;
        var byName = new Dictionary<string, PetFile>(StringComparer.Ordinal);
        var pixels = new Dictionary<string, long>(StringComparer.Ordinal);   // each frame's width x height
        foreach (var f in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            stamp.Append(f.Name).Append(f.Length).Append(f.Stamp).Append('|');
            if (f.Name == "pet.json") { options = f; continue; }
            if (f.Length > MaxFrameBytes || PngSize(f) is var size1 && !Fits(size1)) continue;
            pixels[f.Name] = (long)size1.w * size1.h;
            var m = FrameFile().Match(f.Name);
            byName[f.Name] = f;
            if (!numbers.TryGetValue(m.Groups[1].Value, out var set)) numbers[m.Groups[1].Value] = set = [];
            set.Add(int.Parse(m.Groups[2].Value));
        }

        var opts = ReadOptions(options);
        double fps = Fps(opts, "fps") ?? 6;
        var anims = new SortedDictionary<string, object>(StringComparer.Ordinal);
        (int w, int h) size = (0, 0);
        // the cap counts animations that have frames from 0, in name order, so stray files cannot push a real one out
        foreach (var (anim, set) in numbers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (anims.Count >= MaxAnims) break;
            var n = 0;
            while (n < MaxFrames && set.Contains(n)) n++;
            if (n == 0) continue;
            if (size.w == 0) size = PngSize(byName[$"{anim}_0.png"]);
            double? own = opts is { } o && o.TryGetProperty("anims", out var a) && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty(anim, out var x) ? Fps(x, "fps") : null;
            // the largest frame's pixels: the panel's memory budget counts with it, whatever size the first frame is
            long px = 0;
            for (var i = 0; i < n; i++) px = Math.Max(px, pixels[$"{anim}_{i}.png"]);
            anims[anim] = new { n, fps = own ?? fps, px };
        }
        if (anims.Count == 0) return null;

        var transitions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (opts is { } p && p.TryGetProperty("transitions", out var t) && t.ValueKind == JsonValueKind.Object)
            foreach (var link in t.EnumerateObject())
                if (link.Value.ValueKind == JsonValueKind.String && anims.ContainsKey(link.Value.GetString()!) && link.Name.Length <= 90)
                    transitions[link.Name] = link.Value.GetString()!;
        var anchor = opts is { } q && q.TryGetProperty("anchor", out var an) && an.ValueKind == JsonValueKind.String && an.GetString() == "center" ? "center" : "bottom";
        var v = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(stamp.ToString())))[..12].ToLowerInvariant();
        return new() { ["w"] = size.w, ["h"] = size.h, ["fps"] = fps, ["anchor"] = anchor, ["v"] = v, ["anims"] = anims, ["transitions"] = transitions };
    }

    /// <summary>One frame of a character, or null when the name is not a frame of it.</summary>
    internal static PetFile? Frame(string petsDir, string name, string file, Dictionary<string, List<PetFile>>? builtIn = null) =>
        FrameFile().IsMatch(file) && Files(petsDir, name, builtIn)?.FirstOrDefault(f => f.Name == file) is { } f
        // the same checks as the manifest's: a file it leaves out is not served either
        && f.Length <= MaxFrameBytes && Fits(PngSize(f)) ? f : null;

    private static JsonElement? ReadOptions(PetFile? file)
    {
        if (file is null || file.Length > 64 * 1024) return null;
        try
        {
            using var s = file.Open();
            using var doc = JsonDocument.Parse(s);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static double? Fps(JsonElement? e, string key) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.GetDouble() is > 0 and <= 60 and var f ? f : null;

    private static bool Fits((int w, int h) s) => s.w > 0 && s.h > 0 && s.w <= MaxSide && s.h <= MaxSide;

    private static ReadOnlySpan<byte> PngStart => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    /// <summary>Width and height from a PNG's header (0, 0 when it is not a PNG, or too short to hold its header).</summary>
    internal static (int w, int h) PngSize(PetFile file)
    {
        try
        {
            Span<byte> head = stackalloc byte[24];
            using var s = file.Open();
            // the signature, a 13-byte IHDR first, and room for that chunk's CRC: a file cut inside its header is no frame
            if (file.Length < 33 || s.ReadAtLeast(head, 24, throwOnEndOfStream: false) < 24 || !head[..16].SequenceEqual(PngStart)) return (0, 0);
            return ((int)BinaryPrimitives.ReadUInt32BigEndian(head[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(head[20..]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, 0); }
    }

    public static void MapPetSprites(this WebApplication app, string configDir)
    {
        var petsDir = Path.Combine(configDir, "pets");
        app.MapGet("/api/pets", () => Results.Json(new { pets = List(petsDir) }));
        app.MapGet("/api/pets/{name}", (string name, HttpResponse res) =>
        {
            res.Headers.CacheControl = "no-store";
            return Manifest(petsDir, name) is { } m ? Results.Json(m) : Results.NotFound();
        });
        // with ?v= (the frame list's stamp) a frame is the same bytes for good; the panel asks again once v changes
        app.MapGet("/api/pets/{name}/{file}", (string name, string file, string? v, HttpResponse res) =>
        {
            if (Frame(petsDir, name, file) is not { } frame) return Results.NotFound();
            res.Headers.CacheControl = string.IsNullOrEmpty(v) ? "no-cache" : "private, max-age=31536000, immutable";
            res.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(frame.Open(), "image/png");
        });
    }
}
