using System.Numerics;
using System.Text;
using System.Text.Json;
using StbImageSharp;

namespace VRoidMasonSwap.Core.Vrm;

/// <summary>A decoded RGBA8 image.</summary>
public sealed class RgbaImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; } // RGBA, row-major, top row first

    public RgbaImage(int w, int h, byte[]? pixels = null)
    {
        Width = w;
        Height = h;
        Pixels = pixels ?? new byte[w * h * 4];
    }

    /// <summary>Bilinear sample with wrap-around, uv in texture space (0..1, v down). Returns 0..1 RGBA.</summary>
    public Vector4 Sample(float u, float v)
    {
        var x = u * Width - 0.5f;
        var y = v * Height - 0.5f;
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)MathF.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        var a = Texel(x0, y0); var b = Texel(x0 + 1, y0);
        var c = Texel(x0, y0 + 1); var d = Texel(x0 + 1, y0 + 1);
        return Vector4.Lerp(Vector4.Lerp(a, b, fx), Vector4.Lerp(c, d, fx), fy);
    }

    public Vector4 Texel(int x, int y)
    {
        x = ((x % Width) + Width) % Width;
        y = ((y % Height) + Height) % Height;
        var o = (y * Width + x) * 4;
        return new Vector4(Pixels[o], Pixels[o + 1], Pixels[o + 2], Pixels[o + 3]) / 255f;
    }
}

public sealed class VrmMaterial
{
    public string Name = "";
    public string AlphaMode = "OPAQUE"; // OPAQUE, MASK, BLEND
    public float AlphaCutoff = 0.5f;
    public Vector4 BaseColorFactor = Vector4.One;
    public int ImageIndex = -1;
    public Vector2 UvOffset = Vector2.Zero;
    public Vector2 UvScale = Vector2.One;
    public float UvRotation;
    public bool IsTransparent => AlphaMode != "OPAQUE";

    public Vector2 TransformUv(Vector2 uv)
    {
        if (UvRotation == 0) return uv * UvScale + UvOffset;
        var c = MathF.Cos(UvRotation); var s = MathF.Sin(UvRotation);
        var scaled = uv * UvScale;
        return new Vector2(c * scaled.X + s * scaled.Y, -s * scaled.X + c * scaled.Y) + UvOffset;
    }
}

public sealed class VrmNode
{
    public int Index;
    public string Name = "";
    public int Parent = -1;
    public List<int> Children = new();
    public Matrix4x4 Local = Matrix4x4.Identity;
    public Matrix4x4 World = Matrix4x4.Identity;
    public Vector3 WorldPosition => World.Translation;
}

/// <summary>One drawable piece of the avatar, already skinned into the rest pose in world space.</summary>
public sealed class VrmPrimitive
{
    public int Material;
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Vector3[] Normals = Array.Empty<Vector3>();
    public Vector2[] Uvs = Array.Empty<Vector2>();
    /// <summary>Up to four (node index, weight) influences per vertex.</summary>
    public (int node, float weight)[][] Influences = Array.Empty<(int, float)[]>();
    public int[] Indices = Array.Empty<int>(); // triangle list, glTF winding (counter-clockwise front)
}

public sealed class VrmModel
{
    public int SpecVersion { get; private set; } // 0 or 1
    public string Title { get; private set; } = "";
    public string Author { get; private set; } = "";
    public List<string> LicenseNotes { get; } = new();
    public List<VrmNode> Nodes { get; } = new();
    public List<VrmMaterial> Materials { get; } = new();
    public List<VrmPrimitive> Primitives { get; } = new();
    /// <summary>VRM humanoid bone name (camelCase, VRM 1.0 naming) to node index.</summary>
    public Dictionary<string, int> Humanoid { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<byte[]?> _imageBytes = new();
    private readonly Dictionary<int, RgbaImage?> _images = new();

    public int VertexCount => Primitives.Sum(p => p.Positions.Length);
    public int TriangleCount => Primitives.Sum(p => p.Indices.Length / 3);

    public RgbaImage? Image(int index)
    {
        if (index < 0 || index >= _imageBytes.Count) return null;
        if (_images.TryGetValue(index, out var cached)) return cached;
        RgbaImage? img = null;
        var bytes = _imageBytes[index];
        if (bytes != null)
        {
            try
            {
                var r = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                img = new RgbaImage(r.Width, r.Height, r.Data);
            }
            catch
            {
                img = null; // unsupported image encoding; the material falls back to its flat colour
            }
        }
        _images[index] = img;
        return img;
    }

    public static VrmModel Load(string path) => Load(File.ReadAllBytes(path));

    public static VrmModel Load(byte[] file)
    {
        if (file.Length < 20 || Encoding.ASCII.GetString(file, 0, 4) != "glTF")
            throw new InvalidDataException("This is not a VRM/GLB file. Export your avatar from VRoid Studio with \"Export as VRM\".");
        var length = (int)BitConverter.ToUInt32(file, 8);
        var p = 12;
        JsonDocument? json = null;
        byte[] bin = Array.Empty<byte>();
        while (p + 8 <= Math.Min(length, file.Length))
        {
            var chunkLength = (int)BitConverter.ToUInt32(file, p);
            var chunkType = BitConverter.ToUInt32(file, p + 4);
            var data = file.AsMemory(p + 8, chunkLength);
            if (chunkType == 0x4E4F534A) json = JsonDocument.Parse(data);
            else if (chunkType == 0x004E4942) bin = data.ToArray();
            p += 8 + chunkLength;
        }
        if (json == null) throw new InvalidDataException("The VRM file has no glTF JSON chunk.");
        var m = new VrmModel();
        m.Parse(json.RootElement, bin);
        return m;
    }

    private void Parse(JsonElement root, byte[] bin)
    {
        var buffers = new List<byte[]>();
        if (root.TryGetProperty("buffers", out var bufs))
        {
            foreach (var b in bufs.EnumerateArray())
            {
                if (b.TryGetProperty("uri", out var uri) && uri.GetString() is { } u && u.StartsWith("data:"))
                    buffers.Add(Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]));
                else buffers.Add(bin);
            }
        }
        var acc = new Accessors(root, buffers);

        // ---- nodes ----
        var nodesJson = root.GetProperty("nodes");
        var i = 0;
        foreach (var n in nodesJson.EnumerateArray())
        {
            var node = new VrmNode { Index = i++, Name = n.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "" };
            if (n.TryGetProperty("matrix", out var mat))
            {
                var a = mat.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                node.Local = new Matrix4x4(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);
            }
            else
            {
                var t = n.TryGetProperty("translation", out var tj) ? Vec3(tj) : Vector3.Zero;
                var r = n.TryGetProperty("rotation", out var rj) ? Quat(rj) : Quaternion.Identity;
                var s = n.TryGetProperty("scale", out var sj) ? Vec3(sj) : Vector3.One;
                node.Local = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
            }
            if (n.TryGetProperty("children", out var ch)) node.Children.AddRange(ch.EnumerateArray().Select(x => x.GetInt32()));
            Nodes.Add(node);
        }
        foreach (var node in Nodes)
            foreach (var c in node.Children)
                Nodes[c].Parent = node.Index;
        foreach (var node in Nodes.Where(x => x.Parent < 0)) ComputeWorld(node.Index, Matrix4x4.Identity);

        // ---- images / textures / materials ----
        if (root.TryGetProperty("images", out var images))
        {
            foreach (var img in images.EnumerateArray())
            {
                byte[]? bytes = null;
                if (img.TryGetProperty("bufferView", out var bv)) bytes = acc.BufferViewBytes(bv.GetInt32());
                else if (img.TryGetProperty("uri", out var uri) && uri.GetString() is { } u && u.StartsWith("data:"))
                    bytes = Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                _imageBytes.Add(bytes);
            }
        }
        var textureSources = new List<int>();
        if (root.TryGetProperty("textures", out var textures))
            foreach (var t in textures.EnumerateArray())
                textureSources.Add(t.TryGetProperty("source", out var s) ? s.GetInt32() : -1);

        if (root.TryGetProperty("materials", out var materials))
        {
            foreach (var mj in materials.EnumerateArray())
            {
                var mat = new VrmMaterial
                {
                    Name = mj.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "",
                    AlphaMode = mj.TryGetProperty("alphaMode", out var am) ? am.GetString() ?? "OPAQUE" : "OPAQUE",
                    AlphaCutoff = mj.TryGetProperty("alphaCutoff", out var ac) ? ac.GetSingle() : 0.5f,
                };
                if (mj.TryGetProperty("pbrMetallicRoughness", out var pbr))
                {
                    if (pbr.TryGetProperty("baseColorFactor", out var bcf)) mat.BaseColorFactor = Vec4(bcf);
                    if (pbr.TryGetProperty("baseColorTexture", out var bct))
                    {
                        var ti = bct.GetProperty("index").GetInt32();
                        mat.ImageIndex = ti >= 0 && ti < textureSources.Count ? textureSources[ti] : -1;
                        if (bct.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("KHR_texture_transform", out var tt))
                        {
                            if (tt.TryGetProperty("offset", out var off)) mat.UvOffset = Vec2(off);
                            if (tt.TryGetProperty("scale", out var sc)) mat.UvScale = Vec2(sc);
                            if (tt.TryGetProperty("rotation", out var rot)) mat.UvRotation = rot.GetSingle();
                        }
                    }
                }
                Materials.Add(mat);
            }
        }

        // ---- VRM extension: humanoid, meta, VRM 0.x material fallbacks ----
        if (root.TryGetProperty("extensions", out var exts))
        {
            if (exts.TryGetProperty("VRMC_vrm", out var vrm1))
            {
                SpecVersion = 1;
                if (vrm1.TryGetProperty("humanoid", out var hum) && hum.TryGetProperty("humanBones", out var hb))
                    foreach (var prop in hb.EnumerateObject())
                        if (prop.Value.TryGetProperty("node", out var nodeIdx)) Humanoid[prop.Name] = nodeIdx.GetInt32();
                if (vrm1.TryGetProperty("meta", out var meta))
                {
                    Title = Str(meta, "name");
                    if (meta.TryGetProperty("authors", out var authors)) Author = string.Join(", ", authors.EnumerateArray().Select(x => x.GetString()));
                    AddLicense(meta, "avatarPermission", "Who may use this avatar");
                    AddLicense(meta, "commercialUsage", "Commercial use");
                    AddLicense(meta, "allowRedistribution", "Redistribution allowed");
                    AddLicense(meta, "allowExcessivelyViolentUsage", "Violent usage allowed");
                    AddLicense(meta, "licenseUrl", "License");
                }
            }
            else if (exts.TryGetProperty("VRM", out var vrm0))
            {
                SpecVersion = 0;
                if (vrm0.TryGetProperty("humanoid", out var hum) && hum.TryGetProperty("humanBones", out var hb))
                    foreach (var bone in hb.EnumerateArray())
                        if (bone.TryGetProperty("bone", out var bn) && bone.TryGetProperty("node", out var nodeIdx))
                            Humanoid[Vrm0To1(bn.GetString() ?? "")] = nodeIdx.GetInt32();
                if (vrm0.TryGetProperty("meta", out var meta))
                {
                    Title = Str(meta, "title");
                    Author = Str(meta, "author");
                    AddLicense(meta, "allowedUserName", "Who may use this avatar");
                    AddLicense(meta, "violentUssageName", "Violent usage");
                    AddLicense(meta, "commercialUssageName", "Commercial use");
                    AddLicense(meta, "licenseName", "License");
                    AddLicense(meta, "otherPermissionUrl", "More terms");
                }
                if (vrm0.TryGetProperty("materialProperties", out var mprops))
                {
                    foreach (var mp in mprops.EnumerateArray())
                    {
                        var name = Str(mp, "name");
                        var mat = Materials.FirstOrDefault(x => x.Name == name);
                        if (mat == null) continue;
                        if (mat.ImageIndex < 0 && mp.TryGetProperty("textureProperties", out var tp) && tp.TryGetProperty("_MainTex", out var mt))
                        {
                            var ti = mt.GetInt32();
                            mat.ImageIndex = ti >= 0 && ti < textureSources.Count ? textureSources[ti] : -1;
                        }
                    }
                }
            }
        }

        // ---- meshes: skin every primitive into the rest pose ----
        var skins = new List<(int[] joints, Matrix4x4[] inverseBind)>();
        if (root.TryGetProperty("skins", out var skinsJson))
        {
            foreach (var s in skinsJson.EnumerateArray())
            {
                var joints = s.GetProperty("joints").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                Matrix4x4[] ibm;
                if (s.TryGetProperty("inverseBindMatrices", out var ibmIdx))
                {
                    var f = acc.ReadFloats(ibmIdx.GetInt32(), out _);
                    ibm = new Matrix4x4[joints.Length];
                    for (var j = 0; j < joints.Length; j++)
                    {
                        var o = j * 16;
                        ibm[j] = new Matrix4x4(f[o], f[o + 1], f[o + 2], f[o + 3], f[o + 4], f[o + 5], f[o + 6], f[o + 7],
                            f[o + 8], f[o + 9], f[o + 10], f[o + 11], f[o + 12], f[o + 13], f[o + 14], f[o + 15]);
                    }
                }
                else ibm = Enumerable.Repeat(Matrix4x4.Identity, joints.Length).ToArray();
                skins.Add((joints, ibm));
            }
        }

        var meshesJson = root.TryGetProperty("meshes", out var mjs) ? mjs.EnumerateArray().ToList() : new List<JsonElement>();
        foreach (var node in Nodes)
        {
            var nj = nodesJson[node.Index];
            if (!nj.TryGetProperty("mesh", out var meshIdx)) continue;
            var skinIdx = nj.TryGetProperty("skin", out var sk) ? sk.GetInt32() : -1;
            var mesh = meshesJson[meshIdx.GetInt32()];
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                var mode = prim.TryGetProperty("mode", out var md) ? md.GetInt32() : 4;
                if (mode != 4) continue; // only triangle lists are used by avatars
                var attrs = prim.GetProperty("attributes");
                if (!attrs.TryGetProperty("POSITION", out var posAcc)) continue;
                var positions = acc.ReadVec3(posAcc.GetInt32());
                var count = positions.Length;
                var normals = attrs.TryGetProperty("NORMAL", out var nAcc) ? acc.ReadVec3(nAcc.GetInt32()) : new Vector3[count];
                var uvs = attrs.TryGetProperty("TEXCOORD_0", out var uvAcc) ? acc.ReadVec2(uvAcc.GetInt32()) : new Vector2[count];
                int[]? joints = null;
                float[]? weights = null;
                if (skinIdx >= 0 && attrs.TryGetProperty("JOINTS_0", out var jAcc) && attrs.TryGetProperty("WEIGHTS_0", out var wAcc))
                {
                    joints = acc.ReadInts(jAcc.GetInt32());
                    weights = acc.ReadFloats(wAcc.GetInt32(), out _);
                }
                int[] indices = prim.TryGetProperty("indices", out var iAcc)
                    ? acc.ReadInts(iAcc.GetInt32())
                    : Enumerable.Range(0, count).ToArray();
                var material = prim.TryGetProperty("material", out var matIdx) ? matIdx.GetInt32() : -1;
                if (material < 0)
                {
                    Materials.Add(new VrmMaterial { Name = "default" });
                    material = Materials.Count - 1;
                }

                var vp = new VrmPrimitive
                {
                    Material = material,
                    Positions = new Vector3[count],
                    Normals = new Vector3[count],
                    Uvs = uvs,
                    Influences = new (int, float)[count][],
                    Indices = indices,
                };
                for (var v = 0; v < count; v++)
                {
                    if (joints != null && weights != null && skinIdx >= 0)
                    {
                        var (skinJoints, ibm) = skins[skinIdx];
                        var skinM = new Matrix4x4();
                        var infl = new List<(int, float)>(4);
                        float total = 0;
                        for (var k = 0; k < 4; k++)
                        {
                            var w = weights[v * 4 + k];
                            if (w <= 0) continue;
                            var j = joints[v * 4 + k];
                            if (j < 0 || j >= skinJoints.Length) continue;
                            skinM += (ibm[j] * Nodes[skinJoints[j]].World) * w;
                            infl.Add((skinJoints[j], w));
                            total += w;
                        }
                        if (total > 1e-6f)
                        {
                            skinM *= 1f / total;
                            vp.Positions[v] = Vector3.Transform(positions[v], skinM);
                            vp.Normals[v] = SafeNormalize(Vector3.TransformNormal(normals[v], skinM));
                            vp.Influences[v] = infl.Select(x => (x.Item1, x.Item2 / total)).ToArray();
                            continue;
                        }
                    }
                    // Unskinned: attach rigidly to its own node.
                    vp.Positions[v] = Vector3.Transform(positions[v], node.World);
                    vp.Normals[v] = SafeNormalize(Vector3.TransformNormal(normals[v], node.World));
                    vp.Influences[v] = new[] { (node.Index, 1f) };
                }
                Primitives.Add(vp);
            }
        }
        if (Primitives.Count == 0) throw new InvalidDataException("The VRM file contains no meshes.");
        if (Humanoid.Count == 0) throw new InvalidDataException("The file has no VRM humanoid bone map. Please export a VRM (not plain glTF) from VRoid Studio.");
    }

    private static Vector3 SafeNormalize(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitY;

    private void ComputeWorld(int index, Matrix4x4 parent)
    {
        var node = Nodes[index];
        node.World = node.Local * parent;
        foreach (var c in node.Children) ComputeWorld(c, node.World);
    }

    private void AddLicense(JsonElement meta, string key, string label)
    {
        if (!meta.TryGetProperty(key, out var v)) return;
        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.True => "yes",
            JsonValueKind.False => "no",
            _ => v.ToString(),
        };
        if (!string.IsNullOrWhiteSpace(s)) LicenseNotes.Add($"{label}: {s}");
    }

    private static string Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static Vector2 Vec2(JsonElement e) { var a = e.EnumerateArray().Select(x => x.GetSingle()).ToArray(); return new Vector2(a[0], a[1]); }
    private static Vector3 Vec3(JsonElement e) { var a = e.EnumerateArray().Select(x => x.GetSingle()).ToArray(); return new Vector3(a[0], a[1], a[2]); }
    private static Vector4 Vec4(JsonElement e) { var a = e.EnumerateArray().Select(x => x.GetSingle()).ToArray(); return new Vector4(a[0], a[1], a[2], a[3]); }
    private static Quaternion Quat(JsonElement e) { var a = e.EnumerateArray().Select(x => x.GetSingle()).ToArray(); return Quaternion.Normalize(new Quaternion(a[0], a[1], a[2], a[3])); }

    /// <summary>VRM 0.x bone names that differ from VRM 1.0.</summary>
    private static string Vrm0To1(string name) => name switch
    {
        "leftThumbProximal" => "leftThumbMetacarpal",
        "leftThumbIntermediate" => "leftThumbProximal",
        "rightThumbProximal" => "rightThumbMetacarpal",
        "rightThumbIntermediate" => "rightThumbProximal",
        _ => name,
    };

    /// <summary>glTF accessor reading (all component types, normalized integers, strided views, sparse ignored).</summary>
    private sealed class Accessors
    {
        private readonly JsonElement _root;
        private readonly List<byte[]> _buffers;
        public Accessors(JsonElement root, List<byte[]> buffers) { _root = root; _buffers = buffers; }

        public byte[] BufferViewBytes(int view)
        {
            var bv = _root.GetProperty("bufferViews")[view];
            var buffer = _buffers[bv.TryGetProperty("buffer", out var b) ? b.GetInt32() : 0];
            var offset = bv.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            var length = bv.GetProperty("byteLength").GetInt32();
            return buffer.AsSpan(offset, length).ToArray();
        }

        private static int Components(string type) => type switch
        {
            "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT2" => 4, "MAT3" => 9, "MAT4" => 16,
            _ => throw new InvalidDataException($"Unknown accessor type {type}"),
        };

        private static int ComponentSize(int ct) => ct switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };

        public float[] ReadFloats(int accessor, out int components)
        {
            var a = _root.GetProperty("accessors")[accessor];
            var count = a.GetProperty("count").GetInt32();
            components = Components(a.GetProperty("type").GetString()!);
            var ct = a.GetProperty("componentType").GetInt32();
            var normalized = a.TryGetProperty("normalized", out var n) && n.GetBoolean();
            var result = new float[count * components];
            if (!a.TryGetProperty("bufferView", out var bvIdx)) return result;
            var bv = _root.GetProperty("bufferViews")[bvIdx.GetInt32()];
            var buffer = _buffers[bv.TryGetProperty("buffer", out var b) ? b.GetInt32() : 0];
            var start = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (a.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            var cs = ComponentSize(ct);
            var stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : cs * components;
            for (var i = 0; i < count; i++)
            {
                for (var c = 0; c < components; c++)
                {
                    var o = start + i * stride + c * cs;
                    float v = ct switch
                    {
                        5126 => BitConverter.ToSingle(buffer, o),
                        5121 => normalized ? buffer[o] / 255f : buffer[o],
                        5120 => normalized ? Math.Max((sbyte)buffer[o] / 127f, -1f) : (sbyte)buffer[o],
                        5123 => normalized ? BitConverter.ToUInt16(buffer, o) / 65535f : BitConverter.ToUInt16(buffer, o),
                        5122 => normalized ? Math.Max(BitConverter.ToInt16(buffer, o) / 32767f, -1f) : BitConverter.ToInt16(buffer, o),
                        5125 => BitConverter.ToUInt32(buffer, o),
                        _ => throw new InvalidDataException($"Unknown component type {ct}"),
                    };
                    result[i * components + c] = v;
                }
            }
            return result;
        }

        public int[] ReadInts(int accessor) => ReadFloats(accessor, out _).Select(x => (int)x).ToArray();

        public Vector3[] ReadVec3(int accessor)
        {
            var f = ReadFloats(accessor, out var c);
            var r = new Vector3[f.Length / c];
            for (var i = 0; i < r.Length; i++) r[i] = new Vector3(f[i * c], f[i * c + 1], f[i * c + 2]);
            return r;
        }

        public Vector2[] ReadVec2(int accessor)
        {
            var f = ReadFloats(accessor, out var c);
            var r = new Vector2[f.Length / c];
            for (var i = 0; i < r.Length; i++) r[i] = new Vector2(f[i * c], f[i * c + 1]);
            return r;
        }
    }
}
