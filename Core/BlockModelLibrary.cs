using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SE2SaveEditor.Core;

// ============================================================================
// BlockModelLibrary - resolves block-definition GUIDs to the game's baked model
// files and extracts their triangle geometry for the 3D viewer (issue #33).
//
// Resolution chain (verified end-to-end by the asset probe):
//   block entity -> DefinitionGuidOf -> contentcache-mapping.tsv (GUID -> relative
//   path) -> scan the resolved folder (and its parent) for a *.def whose
//   $Value.Model is a GUID string -> tsv lookup -> model file.
//
// Two model container families exist:
//   *.vrm       root chunk Keen.VRage.Core.Model.Data.ModelData  -> baked triangle
//               mesh in LOD chunks Vertex_0..3 (positions + triangle indices).
//   *.armblock  root chunk Keen.VRage.Game.Armor.Data.ArmorBlockModel -> procedural,
//               NO baked mesh (armor CSG reconstruction is a follow-up ticket), so
//               these resolve to HasMesh=false and the viewer draws the box fallback.
//
// Extraction reads only Vertex_<i> chunks: Vertices is a typed Vector3[] (public
// Single X/Y/Z fields) and TriangleIndices an int[], so the fast path is a direct
// array copy - no per-element reflection. Everything is cached per definition GUID.
// The GUI consumes the neutral BlockModel DTOs and never touches game assemblies.
// ============================================================================

public sealed class BlockModelLibrary
{
    private readonly string _contentRoot;

    private Dictionary<string, string> _tsv;            // definition/model GUID -> relative path
    private readonly Dictionary<string, string> _resolved = new();   // defGuid -> model path ("" = none)
    private readonly Dictionary<string, string> _reasons = new();    // defGuid -> miss reason ("" = ok)
    private readonly Dictionary<string, BlockModel> _models = new(); // defGuid -> parsed model
    private bool _contextPushed;

    public BlockModelLibrary(string contentRoot = null)
    {
        _contentRoot = contentRoot ?? ResolveContentRoot();
    }

    /// <summary>True when a content root (with the mapping TSV) was found.</summary>
    public bool Available => _contentRoot != null && File.Exists(Path.Combine(_contentRoot, "contentcache-mapping.tsv"));

    /// <summary>Derive the content root from CoreEnv.GameDir: &lt;parent&gt;\GameData\Vanilla\Content,
    /// falling back to any GameData\*\Content that carries the mapping TSV. Null if absent.</summary>
    public static string ResolveContentRoot()
    {
        var parent = Path.GetDirectoryName(CoreEnv.GameDir);
        if (parent == null) return null;
        var vanilla = Path.Combine(parent, "GameData", "Vanilla", "Content");
        if (File.Exists(Path.Combine(vanilla, "contentcache-mapping.tsv"))) return vanilla;
        var gd = Path.Combine(parent, "GameData");
        if (Directory.Exists(gd))
        {
            foreach (var sub in Directory.GetDirectories(gd))
            {
                var c = Path.Combine(sub, "Content");
                if (File.Exists(Path.Combine(c, "contentcache-mapping.tsv"))) return c;
            }
        }
        return null;
    }

    /// <summary>Resolve + parse the model for one block-definition GUID (cached). HasMesh is
    /// false when the definition is unknown, resolves to an armor block, or fails to parse -
    /// the caller falls back to box rendering.</summary>
    public BlockModel GetModel(string defGuid)
    {
        string key = defGuid ?? "?";
        if (_models.TryGetValue(key, out var cached)) return cached;

        var model = new BlockModel { Guid = key };
        string path = ResolveModelPath(key);
        if (path != null)
        {
            model.SourceFile = Path.GetFileName(path);
            if (Path.GetExtension(path).Equals(".vrm", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = ParseVrm(path, key);
                if (parsed != null) model = parsed;
            }
            // .armblock / other: leave HasMesh=false (box fallback).
        }
        model.Guid = key;
        _models[key] = model;
        return model;
    }

    /// <summary>Why a definition has no extractable mesh ("": resolved ok, or not attempted).
    /// Useful for the CLI 'models' diagnostics.</summary>
    public string GetMissReason(string defGuid)
    {
        string key = defGuid ?? "?";
        GetModel(key); // ensure resolution ran
        return _reasons.TryGetValue(key, out var r) ? r : "";
    }

    // ---------------------------------------------------------------- resolution

    private Dictionary<string, string> LoadTsv()
    {
        var tsv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_contentRoot == null) return tsv;
        var path = Path.Combine(_contentRoot, "contentcache-mapping.tsv");
        if (!File.Exists(path)) return tsv;
        foreach (var line in File.ReadLines(path))
        {
            int t1 = line.IndexOf('\t'); if (t1 < 0) continue;
            int t2 = line.IndexOf('\t', t1 + 1); if (t2 < 0) continue;
            tsv[line.Substring(0, t1)] = line.Substring(t2 + 1);
        }
        return tsv;
    }

    private string ResolveModelPath(string defGuid)
    {
        if (_resolved.TryGetValue(defGuid, out var hit)) return hit.Length == 0 ? null : hit;
        _tsv ??= LoadTsv();

        string reason;
        string path = ResolveModelPathInternal(defGuid, out reason);
        _resolved[defGuid] = path ?? "";
        _reasons[defGuid] = reason ?? "";
        return path;
    }

    private string ResolveModelPathInternal(string defGuid, out string reason)
    {
        reason = "";
        if (string.IsNullOrEmpty(defGuid) || defGuid == "?") { reason = "no definition GUID"; return null; }
        if (_contentRoot == null) { reason = "content root not found"; return null; }
        if (!_tsv.TryGetValue(defGuid, out var rel)) { reason = "def GUID not in TSV"; return null; }

        string defPath = Path.Combine(_contentRoot, rel);
        if (!File.Exists(defPath)) { reason = "TSV path missing on disk"; return null; }

        // The model reference lives in a sibling .def whose file name varies per block
        // family. Scan the resolved file's folder, then the parent folder, for any .def
        // whose $Value.Model is a GUID string.
        string folder = Path.GetDirectoryName(defPath);
        for (int level = 0; level < 2 && !string.IsNullOrEmpty(folder); level++)
        {
            string[] defs;
            try { defs = Directory.GetFiles(folder, "*.def"); }
            catch { folder = Path.GetDirectoryName(folder); continue; }
            foreach (string d in defs)
            {
                string modelGuid = TryReadModelGuid(d);
                if (modelGuid == null) continue;
                if (!_tsv.TryGetValue(modelGuid, out var rel2)) { reason = "model GUID not in TSV"; return null; }
                string modelPath = Path.Combine(_contentRoot, rel2);
                if (!File.Exists(modelPath)) { reason = "model file missing on disk"; return null; }
                return modelPath;
            }
            folder = Path.GetDirectoryName(folder);
        }
        reason = "no .def with $Value.Model in folder or parent";
        return null;
    }

    private static string TryReadModelGuid(string defPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(defPath));
            if (!doc.RootElement.TryGetProperty("$Value", out var value) || value.ValueKind != JsonValueKind.Object) return null;
            if (!value.TryGetProperty("Model", out var m)) return null;
            string s = m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (string.IsNullOrEmpty(s)) return null;
            return s.StartsWith("{G}") ? s.Substring(3) : s;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- .vrm parsing

    private BlockModel ParseVrm(string path, string defGuid)
    {
        var model = new BlockModel { Guid = defGuid ?? "?", SourceFile = Path.GetFileName(path) };
        try
        {
            if (!_contextPushed) { _contextPushed = true; SaveEngine.PushGameMetadataContext(); }

            using var fs = File.OpenRead(path);
            using var ctx = SaveEngine.MakeReadContext(fs);
            var readerType = FindType("BinaryArchiveReader", "Keen.VRage");
            if (readerType == null) return model;
            var ctor = PickReaderCtor(readerType, ctx);
            if (ctor == null) return model;
            var reader = ctor.Invoke(BuildReaderArgs(ctor, ctx));

            // Main chunk type by extension; on a mismatch the serializer names the real
            // chunk type in its message - retry once with that type.
            string ext = Path.GetExtension(path).ToLowerInvariant();
            Type modelType = ext == ".armblock"
                ? FindType("ArmorBlockModel", "Keen.VRage")
                : FindType("ModelData", "Keen.VRage.Core");
            var readMain = readerType.GetMethods().FirstOrDefault(m =>
                m.Name == "ReadMainChunk" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (modelType == null || readMain == null) return model;

            object mainChunk;
            try { mainChunk = readMain.MakeGenericMethod(modelType).Invoke(reader, null); }
            catch (Exception ex)
            {
                var inner = Unwrap(ex);
                var mm = Regex.Match(inner.Message, @"chunk type ([\w\.]+)");
                Type retry = mm.Success ? FindType(mm.Groups[1].Value.Split('.').Last(), null) : null;
                if (retry == null || retry == modelType) return model;
                mainChunk = readMain.MakeGenericMethod(retry).Invoke(reader, null);
            }
            // Procedural armor blocks carry no baked mesh -> box fallback.
            if (mainChunk == null || mainChunk.GetType().Name == "ArmorBlockModel") return model;

            var vertexType = FindType("VertexData", "Keen.VRage.Core");
            var readChunk = readerType.GetMethods().FirstOrDefault(m =>
                m.Name == "ReadChunk" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            if (vertexType == null || readChunk == null) return model;

            for (int lod = 0; lod <= 3; lod++)
            {
                try
                {
                    var vd = readChunk.MakeGenericMethod(vertexType).Invoke(reader, new object[] { "Vertex_" + lod });
                    var mesh = ExtractMesh(vd);
                    if (mesh != null && mesh.Indices.Length >= 3)
                    {
                        ReCenter(mesh);
                        model.Lods.Add(mesh);
                    }
                }
                catch { /* LOD chunk absent for this model */ }
            }
            model.HasMesh = model.Lods.Count > 0;
        }
        catch { /* leave HasMesh=false; caller falls back to the box */ }
        return model;
    }

    private static BlockModelMesh ExtractMesh(object vertexData)
    {
        if (vertexData == null) return null;
        var vcol = GetMember(vertexData, "Vertices");
        var tcol = GetMember(vertexData, "TriangleIndices");
        if (vcol == null || tcol == null) return null;

        double[] positions;
        if (vcol is Keen.VRage.Library.Mathematics.Vector3[] v3)   // fast path: typed array
        {
            positions = new double[v3.Length * 3];
            for (int i = 0; i < v3.Length; i++)
            {
                positions[3 * i] = v3[i].X;
                positions[3 * i + 1] = v3[i].Y;
                positions[3 * i + 2] = v3[i].Z;
            }
        }
        else positions = ReadPositionsReflect(vcol);
        if (positions == null) return null;

        int[] indices = tcol is int[] ia ? ia : ReadIndicesReflect(tcol);
        if (indices == null || indices.Length < 3) return null;

        return new BlockModelMesh { Positions = positions, Indices = indices };
    }

    private static double[] ReadPositionsReflect(object col)
    {
        if (col is not System.Collections.IEnumerable en) return null;
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo xf = null, yf = null, zf = null;
        PropertyInfo xp = null, yp = null, zp = null;
        var list = new List<double>();
        foreach (object e in en)
        {
            if (e == null) { list.Add(0); list.Add(0); list.Add(0); continue; }
            if (xf == null && xp == null)
            {
                var t = e.GetType();
                xf = t.GetField("X", F); xp = t.GetProperty("X", F);
                yf = t.GetField("Y", F); yp = t.GetProperty("Y", F);
                zf = t.GetField("Z", F); zp = t.GetProperty("Z", F);
            }
            list.Add(Coord(xf, xp, e)); list.Add(Coord(yf, yp, e)); list.Add(Coord(zf, zp, e));
        }
        return list.ToArray();
    }

    private static double Coord(FieldInfo f, PropertyInfo p, object e)
    {
        try
        {
            object v = f != null ? f.GetValue(e) : (p != null ? p.GetValue(e) : null);
            return v == null ? 0 : Convert.ToDouble(v);
        }
        catch { return 0; }
    }

    private static int[] ReadIndicesReflect(object col)
    {
        if (col is int[] ia) return ia;
        if (col is not System.Collections.IEnumerable en) return null;
        var list = new List<int>();
        foreach (object e in en) list.Add(e == null ? 0 : Convert.ToInt32(e));
        return list.ToArray();
    }

    /// <summary>Shift a mesh so its bounding-box center sits at the origin and record the
    /// bounding-sphere radius. The viewer aligns this center to each block's box center.</summary>
    private static void ReCenter(BlockModelMesh m)
    {
        if (m.Positions.Length == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i < m.Positions.Length; i += 3)
        {
            double x = m.Positions[i], y = m.Positions[i + 1], z = m.Positions[i + 2];
            if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
            if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
        }
        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
        double r2 = 0;
        for (int i = 0; i < m.Positions.Length; i += 3)
        {
            m.Positions[i] -= cx; m.Positions[i + 1] -= cy; m.Positions[i + 2] -= cz;
            double x = m.Positions[i], y = m.Positions[i + 1], z = m.Positions[i + 2];
            double d = x * x + y * y + z * z;
            if (d > r2) r2 = d;
        }
        m.Radius = Math.Sqrt(r2);
    }

    // ---------------------------------------------------------------- reflection helpers

    private static Type FindType(string simpleName, string preferredNamespacePrefix)
    {
        Type fallback = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            catch { continue; }
            foreach (var t in types)
            {
                if (t.Name != simpleName) continue;
                if (preferredNamespacePrefix == null || (t.Namespace ?? "").StartsWith(preferredNamespacePrefix)) return t;
                fallback ??= t;
            }
        }
        return fallback;
    }

    private static object GetMember(object obj, string name)
    {
        var t = obj.GetType();
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var f = t.GetField(name, F);
        if (f != null) return f.GetValue(obj);
        var p = t.GetProperty(name, F);
        return p?.GetValue(obj);
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;

    private static ConstructorInfo PickReaderCtor(Type readerType, object ctx)
    {
        foreach (var c in readerType.GetConstructors())
        {
            var ps = c.GetParameters();
            if (ps.Length >= 1 && ps[0].ParameterType.IsInstanceOfType(ctx)) return c;
        }
        return null;
    }

    private static object[] BuildReaderArgs(ConstructorInfo ctor, object ctx)
    {
        var ps = ctor.GetParameters();
        var args = new object[ps.Length];
        args[0] = ctx;
        for (int i = 1; i < ps.Length; i++)
            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue
                : (ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null);
        return args;
    }
}