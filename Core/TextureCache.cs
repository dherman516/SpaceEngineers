using System.Security.Cryptography;
using System.Text;

namespace SE2SaveEditor.Core;

// ============================================================================
// TextureCache - local DDS texture cache for the GPU renderer (issue #43 part 2).
//
// The offline "prepare" step resolves each block material's DDS files (via
// BlockModelLibrary) and copies them under %LOCALAPPDATA%\SE2SaveEditor\texture-cache
// so later sessions and the renderer read them without re-walking the game content
// tree. Entries are keyed by texture GUID and invalidated by a hash of the source
// file, so a game update re-caches changed textures automatically. The manifest is a
// plain TSV (guid, cacheFile, sourcePath, sourceHash, width, height, mipCount,
// dxgiFormat, bytes) - easy to inspect and diff.
// ============================================================================

public sealed class TextureCache
{
    public string CacheDir { get; }

    private readonly Dictionary<string, Entry> _manifest = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _manifestPath;

    /// <summary>One cached texture: where it came from, where it is cached, and the DDS surface
    /// facts the GPU renderer needs to upload it.</summary>
    public sealed class Entry
    {
        public string Guid = "";
        public string CacheFile = "";
        public string SourcePath = "";
        public string SourceHash = "";
        public int Width;
        public int Height;
        public int MipCount;
        public int DxgiFormat;   // DXGI_FORMAT value; 0 = unknown / legacy pixel format
        public long Bytes;
    }

    public TextureCache(string cacheDir = null)
    {
        CacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SE2SaveEditor", "texture-cache");
        _manifestPath = Path.Combine(CacheDir, "manifest.tsv");
        LoadManifest();
    }

    public int CachedCount => _manifest.Count;
    public IEnumerable<Entry> Entries => _manifest.Values;

    private void LoadManifest()
    {
        try
        {
            if (!File.Exists(_manifestPath)) return;
            foreach (var line in File.ReadLines(_manifestPath))
            {
                if (line.Length == 0) continue;
                var c = line.Split('\t');
                if (c.Length < 8) continue;
                int.TryParse(c[4], out int w);
                int.TryParse(c[5], out int h);
                int.TryParse(c[6], out int mips);
                int.TryParse(c[7], out int fmt);
                long.TryParse(c.Length > 8 ? c[8] : "0", out long bytes);
                _manifest[c[0]] = new Entry
                {
                    Guid = c[0],
                    CacheFile = c[1],
                    SourcePath = c[2],
                    SourceHash = c[3],
                    Width = w,
                    Height = h,
                    MipCount = mips,
                    DxgiFormat = fmt,
                    Bytes = bytes,
                };
            }
        }
        catch { /* corrupt or missing manifest; start fresh */ }
    }

    public void SaveManifest()
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var sb = new StringBuilder();
            foreach (var e in _manifest.Values)
                sb.Append(string.Join('\t', new object[]
                    { e.Guid, e.CacheFile, e.SourcePath, e.SourceHash,
                      e.Width, e.Height, e.MipCount, e.DxgiFormat, e.Bytes })).Append('\n');
            File.WriteAllText(_manifestPath, sb.ToString());
        }
        catch { /* best-effort persistence */ }
    }

    /// <summary>Ensure one source DDS is present in the cache and return its entry, or null when
    /// the source is missing/unreadable. Re-copies only when the source hash changed, so unchanged
    /// textures are never rewritten.</summary>
    public Entry EnsureCached(string textureGuid, string sourcePath)
    {
        if (string.IsNullOrEmpty(textureGuid) || string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            return null;

        string hash = HashFile(sourcePath);
        if (_manifest.TryGetValue(textureGuid, out var existing)
            && existing.SourceHash == hash
            && File.Exists(Path.Combine(CacheDir, existing.CacheFile)))
            return existing;

        try
        {
            Directory.CreateDirectory(CacheDir);
            string cacheFile = textureGuid + ".dds";
            File.Copy(sourcePath, Path.Combine(CacheDir, cacheFile), true);

            var info = DdsHeader.Read(sourcePath);
            var entry = new Entry
            {
                Guid = textureGuid,
                CacheFile = cacheFile,
                SourcePath = sourcePath,
                SourceHash = hash,
                Width = info.Width,
                Height = info.Height,
                MipCount = info.MipCount,
                DxgiFormat = info.DxgiFormat,
                Bytes = info.Length,
            };
            _manifest[textureGuid] = entry;
            return entry;
        }
        catch { return null; }
    }

    private static string HashFile(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            byte[] h = sha.ComputeHash(fs);
            var sb = new StringBuilder(h.Length * 2);
            foreach (byte b in h) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
        catch { return ""; }
    }
}

/// <summary>Reads the DDS surface facts the GPU renderer needs: dimensions, mip count and the
/// DXGI format. Handles the legacy 124-byte header plus the 20-byte DX10 extension the game ships
/// (FourCC "DX10"); for those the DXGI_FORMAT sits at file offset 128 (verified against the game's
/// own textures: 98 = BC7_UNORM, 99 = BC7_UNORM_SRGB). Only the first 144 bytes are read.</summary>
public sealed class DdsHeader
{
    public int Width;
    public int Height;
    public int MipCount;
    public int DxgiFormat;   // DXGI_FORMAT enum value; 0 = unknown / legacy pixel format
    public long Length;

    public static DdsHeader Read(string path)
    {
        var h = new DdsHeader();
        try { h.Length = new FileInfo(path).Length; } catch { }
        try
        {
            byte[] b = new byte[144];
            int got = 0;
            using (var fs = File.OpenRead(path))
                while (got < 144)
                {
                    int n = fs.Read(b, got, 144 - got);
                    if (n <= 0) break;
                    got += n;
                }
            if (got < 132) return h;
            if (b[0] != (byte)'D' || b[1] != (byte)'D' || b[2] != (byte)'S' || b[3] != (byte)' ') return h;
            h.Height = U32(b, 12);
            h.Width = U32(b, 16);
            h.MipCount = U32(b, 28);
            if (b[84] == (byte)'D' && b[85] == (byte)'X' && b[86] == (byte)'1' && b[87] == (byte)'0')
                h.DxgiFormat = U32(b, 128);
        }
        catch { }
        return h;
    }

    private static int U32(byte[] b, int o) =>
        b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
}