using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Openize.Drako;
using StbImageSharp;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// 3D Tiles content into <see cref="GeoMesh"/>es: b3dm (1.0, feature table RTC_CENTER), cmpt, and glTF 2.0
/// binary (1.1 content): node hierarchy (matrix or TRS), triangles / strips / fans, positions, normals,
/// first texture coordinates, indices, base-colour factor and texture (JPEG, PNG and anything else stb
/// decodes; WebP and KTX2 images fall back to the colour), KHR_draco_mesh_compression (managed Draco
/// decoder), KHR_mesh_quantization, KHR_materials_unlit, CESIUM_RTC. glTF is y-up: it is turned to the
/// tiles' z-up before the tile transform, as the 3D Tiles specification says.
/// </summary>
public static class GltfReader
{
    /// <summary>Image types met so far ("image/jpeg", "image/webp (not decoded)"…), counted: what the data uses.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ImageTypes = new();

    /// <summary>Content of a tile in ECEF: <paramref name="tileTransform"/> is the tile's accumulated transform.</summary>
    public static List<GeoMesh> ReadContent(ReadOnlySpan<byte> data, D4 tileTransform, bool yUp = true)
    {
        var magic = data.Length >= 4 ? Encoding.ASCII.GetString(data[..4]) : "";
        switch (magic)
        {
            case "b3dm":
            {
                var (rtc, offset, length) = ReadB3dm(data);
                var t = rtc is { } c ? tileTransform * D4.Translation(c) : tileTransform;
                return new List<GeoMesh> { ReadGlb(data.Slice(offset, length), t, yUp) };
            }
            case "glTF":
                return new List<GeoMesh> { ReadGlb(data, tileTransform, yUp) };
            case "cmpt":
            {
                var list = new List<GeoMesh>();
                var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
                var pos = 16;
                for (var i = 0; i < count && pos + 12 <= data.Length; i++)
                {
                    var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[(pos + 8)..]);
                    var inner = data.Slice(pos, len);
                    var innerMagic = Encoding.ASCII.GetString(inner[..4]);
                    if (innerMagic is "b3dm" or "glTF" or "cmpt")
                        list.AddRange(ReadContent(inner, tileTransform, yUp));
                    pos += len;
                }

                return list;
            }
            default:
                // i3dm (instances) and pnts (point clouds) are not drawn
                return new List<GeoMesh>();
        }
    }

    /// <summary>A b3dm's RTC_CENTER (if any) and where its embedded glb is.</summary>
    public static (D3? RtcCentre, int GlbOffset, int GlbLength) ReadB3dm(ReadOnlySpan<byte> b)
    {
        var byteLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[8..]);
        var ftJson = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
        var ftBin = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        var btJson = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        var btBin = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[24..]);
        var header = 28;
        // legacy headers (before 1.0): batchLength in place of the JSON lengths
        if (btJson >= 570425344)
        {
            header = 20;
            ftJson = ftBin = 0;
            btJson = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
            btBin = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        }

        D3? rtc = null;
        if (ftJson > 0)
        {
            var json = Encoding.UTF8.GetString(b.Slice(header, ftJson)).TrimEnd(' ', '\0');
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("RTC_CENTER", out var c))
            {
                if (c.ValueKind == JsonValueKind.Array)
                    rtc = new D3(c[0].GetDouble(), c[1].GetDouble(), c[2].GetDouble());
                else if (c.TryGetProperty("byteOffset", out var off))
                {
                    var bin = b.Slice(header + ftJson, ftBin)[off.GetInt32()..];
                    rtc = new D3(BinaryPrimitives.ReadSingleLittleEndian(bin), BinaryPrimitives.ReadSingleLittleEndian(bin[4..]),
                        BinaryPrimitives.ReadSingleLittleEndian(bin[8..]));
                }
            }
        }

        var start = header + ftJson + ftBin + btJson + btBin;
        return (rtc, start, Math.Min(byteLength, b.Length) - start);
    }

    /// <summary>A glb (binary glTF 2.0) through the given transform into one mesh (a part per primitive).</summary>
    public static GeoMesh ReadGlb(ReadOnlySpan<byte> glb, D4 transform, bool yUp = true)
    {
        if (glb.Length < 20 || Encoding.ASCII.GetString(glb[..4]) != "glTF")
            throw new InvalidDataException("not a glb");
        var length = Math.Min((int)BinaryPrimitives.ReadUInt32LittleEndian(glb[8..]), glb.Length);
        var pos = 12;
        string? json = null;
        byte[] bin = Array.Empty<byte>();
        while (pos + 8 <= length)
        {
            var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb[pos..]);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(glb[(pos + 4)..]);
            var chunk = glb.Slice(pos + 8, Math.Min(len, length - pos - 8));
            if (type == 0x4E4F534A)
                json = Encoding.UTF8.GetString(chunk);
            else if (type == 0x004E4942)
                bin = chunk.ToArray();
            pos += 8 + len;
        }

        if (json == null)
            throw new InvalidDataException("glb without JSON");
        using var doc = JsonDocument.Parse(json);
        return new Gltf(doc.RootElement, bin).Build(transform, yUp);
    }

    private sealed class Gltf(JsonElement root, byte[] bin)
    {
        private readonly Dictionary<int, MeshTexture?> _images = new();

        private JsonElement Arr(string name, int i) => root.GetProperty(name)[i];

        public GeoMesh Build(D4 transform, bool yUp)
        {
            var positions = new List<D3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var indices = new List<uint>();
            var parts = new List<MeshPart>();
            var textures = new List<MeshTexture>();
            var textureOf = new Dictionary<int, int>();
            var anyNormals = false;
            var allNormals = true;
            var unlit = false;

            // CESIUM_RTC (glTF 1.0-era tilesets, still in some b3dm): a translation in tile space
            var baseTransform = transform;
            if (root.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("CESIUM_RTC", out var rtc) &&
                rtc.TryGetProperty("center", out var c))
                baseTransform = transform * D4.Translation(new D3(c[0].GetDouble(), c[1].GetDouble(), c[2].GetDouble()));
            if (yUp)
                baseTransform = baseTransform * D4.YUpToZUp;

            void Node(int n, D4 parent)
            {
                var node = Arr("nodes", n);
                var m = parent * Local(node);
                if (node.TryGetProperty("mesh", out var mesh))
                {
                    foreach (var prim in Arr("meshes", mesh.GetInt32()).GetProperty("primitives").EnumerateArray())
                        Primitive(prim, m);
                }

                if (node.TryGetProperty("children", out var children))
                {
                    foreach (var ch in children.EnumerateArray())
                        Node(ch.GetInt32(), m);
                }
            }

            void Primitive(JsonElement prim, D4 m)
            {
                var mode = prim.TryGetProperty("mode", out var md) ? md.GetInt32() : 4;
                if (mode is not (4 or 5 or 6))
                    return;
                float[] pos;
                float[]? nor = null, tex = null;
                uint[] idx;
                if (prim.TryGetProperty("extensions", out var pe) && pe.TryGetProperty("KHR_draco_mesh_compression", out var draco))
                {
                    (pos, nor, tex, idx) = DecodeDraco(draco);
                }
                else
                {
                    var attrs = prim.GetProperty("attributes");
                    pos = ReadAccessor(attrs.GetProperty("POSITION").GetInt32(), out _);
                    if (attrs.TryGetProperty("NORMAL", out var na))
                        nor = ReadAccessor(na.GetInt32(), out _);
                    if (attrs.TryGetProperty("TEXCOORD_0", out var ta))
                        tex = ReadAccessor(ta.GetInt32(), out _);
                    idx = prim.TryGetProperty("indices", out var ia)
                        ? ReadAccessor(ia.GetInt32(), out _).Select(f => (uint)f).ToArray()
                        : Enumerable.Range(0, pos.Length / 3).Select(i => (uint)i).ToArray();
                }

                idx = Triangulate(idx, mode);
                var count = pos.Length / 3;
                var first = (uint)positions.Count;
                for (var i = 0; i < count; i++)
                    positions.Add(m.Point(new D3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2])));
                if (nor != null && nor.Length >= count * 3)
                {
                    anyNormals = true;
                    for (var i = 0; i < count; i++)
                    {
                        var v = m.Vector(new D3(nor[i * 3], nor[i * 3 + 1], nor[i * 3 + 2]));
                        var l = v.Length;
                        normals.Add(l > 0 ? new Vector3((float)(v.X / l), (float)(v.Y / l), (float)(v.Z / l)) : Vector3.UnitZ);
                    }
                }
                else
                {
                    allNormals = false;
                    for (var i = 0; i < count; i++)
                        normals.Add(Vector3.Zero);
                }

                for (var i = 0; i < count; i++)
                    uvs.Add(tex != null && tex.Length >= (i + 1) * 2 ? new Vector2(tex[i * 2], tex[i * 2 + 1]) : Vector2.Zero);

                var colour = Vector4.One;
                var texture = -1;
                if (prim.TryGetProperty("material", out var mi))
                {
                    var mat = Arr("materials", mi.GetInt32());
                    if (mat.TryGetProperty("extensions", out var me) && me.TryGetProperty("KHR_materials_unlit", out _))
                        unlit = true;
                    if (mat.TryGetProperty("pbrMetallicRoughness", out var pbr))
                    {
                        if (pbr.TryGetProperty("baseColorFactor", out var f))
                            colour = new Vector4(f[0].GetSingle(), f[1].GetSingle(), f[2].GetSingle(), f[3].GetSingle());
                        if (tex != null && pbr.TryGetProperty("baseColorTexture", out var bt) && Texture(bt.GetProperty("index").GetInt32()) is { } img)
                        {
                            if (!textureOf.TryGetValue(img, out texture))
                            {
                                var decoded = Image(img);
                                if (decoded != null)
                                {
                                    texture = textures.Count;
                                    textures.Add(decoded);
                                }
                                else
                                {
                                    texture = -1;
                                }

                                textureOf[img] = texture;
                            }
                        }
                    }
                }

                parts.Add(new MeshPart(indices.Count, idx.Length, texture, colour));
                foreach (var i in idx)
                    indices.Add(first + i);
            }

            var sceneIndex = root.TryGetProperty("scene", out var s) ? s.GetInt32() : 0;
            if (root.TryGetProperty("scenes", out var scenes) && scenes.GetArrayLength() > sceneIndex)
            {
                foreach (var n in scenes[sceneIndex].GetProperty("nodes").EnumerateArray())
                    Node(n.GetInt32(), baseTransform);
            }
            else if (root.TryGetProperty("nodes", out var nodes))
            {
                for (var n = 0; n < nodes.GetArrayLength(); n++)
                    Node(n, baseTransform);
            }

            if (positions.Count == 0)
                return GeoMesh.Build(transform.Point(new D3(0, 0, 0)), positions, null, null, Array.Empty<uint>());

            var centre = new D3(0, 0, 0);
            foreach (var p in positions)
                centre += p;
            centre *= 1.0 / positions.Count;
            var idxArr = indices.ToArray();
            // photogrammetry (Google) has no normals and its light is in the pictures: drawn unlit
            var textured = parts.Any(p => p.Texture >= 0);
            var lit = !unlit && (anyNormals || !textured);
            Vector3[] nrm;
            if (lit && !allNormals)
            {
                var computed = GeoMesh.ComputeNormals(positions, centre, idxArr);
                nrm = normals.Select((v, i) => v == Vector3.Zero ? computed[i] : v).ToArray();
            }
            else
            {
                nrm = normals.ToArray();
            }

            var copyright = root.TryGetProperty("asset", out var asset) && asset.TryGetProperty("copyright", out var cr) ? cr.GetString() : null;
            return GeoMesh.Build(centre, positions, nrm, uvs, idxArr, parts, textures, lit, copyright);
        }

        private static D4 Local(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out var m))
                return D4.FromColumnMajor(m.EnumerateArray().Select(e => e.GetDouble()).ToArray());
            var t = node.TryGetProperty("translation", out var tt) ? new D3(tt[0].GetDouble(), tt[1].GetDouble(), tt[2].GetDouble()) : new D3(0, 0, 0);
            var r = node.TryGetProperty("rotation", out var rr) ? (rr[0].GetDouble(), rr[1].GetDouble(), rr[2].GetDouble(), rr[3].GetDouble()) : (0, 0, 0, 1.0);
            var sc = node.TryGetProperty("scale", out var ss) ? new D3(ss[0].GetDouble(), ss[1].GetDouble(), ss[2].GetDouble()) : new D3(1, 1, 1);
            return D4.Trs(t, r, sc);
        }

        private static uint[] Triangulate(uint[] idx, int mode)
        {
            if (mode == 4)
                return idx;
            var list = new List<uint>();
            for (var i = 2; i < idx.Length; i++)
            {
                if (mode == 5)
                {
                    if (i % 2 == 0)
                        list.AddRange(new[] { idx[i - 2], idx[i - 1], idx[i] });
                    else
                        list.AddRange(new[] { idx[i - 1], idx[i - 2], idx[i] });
                }
                else
                {
                    list.AddRange(new[] { idx[0], idx[i - 1], idx[i] });
                }
            }

            return list.ToArray();
        }

        private static int Components(string type) => type switch
        {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            "MAT4" => 16,
            _ => 1,
        };

        /// <summary>An accessor as floats (integers converted, normalised ones to 0..1 / −1..1).</summary>
        public float[] ReadAccessor(int index, out int components)
        {
            var a = Arr("accessors", index);
            components = Components(a.GetProperty("type").GetString()!);
            var count = a.GetProperty("count").GetInt32();
            var type = a.GetProperty("componentType").GetInt32();
            var normalized = a.TryGetProperty("normalized", out var nz) && nz.GetBoolean();
            var result = new float[count * components];
            if (!a.TryGetProperty("bufferView", out var bvi))
                return result;
            var bv = Arr("bufferViews", bvi.GetInt32());
            if (bv.TryGetProperty("buffer", out var bi) && bi.GetInt32() != 0)
                throw new InvalidDataException("glb with external buffers");
            var size = type switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
            var offset = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (a.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            var stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : size * components;
            var span = bin.AsSpan();
            for (var i = 0; i < count; i++)
            {
                for (var c = 0; c < components; c++)
                {
                    var p = offset + i * stride + c * size;
                    result[i * components + c] = type switch
                    {
                        5126 => BinaryPrimitives.ReadSingleLittleEndian(span[p..]),
                        5125 => BinaryPrimitives.ReadUInt32LittleEndian(span[p..]),
                        5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(span[p..]) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(span[p..]),
                        5122 => normalized ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(span[p..]) / 32767f, -1) : BinaryPrimitives.ReadInt16LittleEndian(span[p..]),
                        5121 => normalized ? span[p] / 255f : span[p],
                        5120 => normalized ? Math.Max((sbyte)span[p] / 127f, -1) : (sbyte)span[p],
                        _ => 0,
                    };
                }
            }

            return result;
        }

        private ReadOnlySpan<byte> BufferView(int index)
        {
            var bv = Arr("bufferViews", index);
            var offset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
            return bin.AsSpan(offset, bv.GetProperty("byteLength").GetInt32());
        }

        private (float[] Pos, float[]? Nor, float[]? Tex, uint[] Idx) DecodeDraco(JsonElement ext)
        {
            var data = BufferView(ext.GetProperty("bufferView").GetInt32()).ToArray();
            var cloud = Draco.Decode(data) ?? throw new InvalidDataException("Draco: nothing decoded");
            var attrs = ext.GetProperty("attributes");
            float[]? Read(string name, int comps)
            {
                if (!attrs.TryGetProperty(name, out var id))
                    return null;
                PointAttribute? attr = null;
                for (var i = 0; i < cloud.NumAttributes; i++)
                {
                    if (cloud.Attribute(i).UniqueId == id.GetInt32())
                        attr = cloud.Attribute(i);
                }

                if (attr == null)
                    return null;
                var n = cloud.NumPoints;
                var outv = new float[n * comps];
                var tmp = new float[Math.Max(comps, attr.ComponentsCount)];
                for (var p = 0; p < n; p++)
                {
                    attr.GetValue(attr.MappedIndex(p), tmp);
                    for (var c = 0; c < comps; c++)
                        outv[p * comps + c] = tmp[c];
                }

                return outv;
            }

            var pos = Read("POSITION", 3) ?? throw new InvalidDataException("Draco: no positions");
            uint[] idx;
            if (cloud is DracoMesh mesh)
            {
                idx = new uint[mesh.NumFaces * 3];
                var f = new int[3];
                for (var i = 0; i < mesh.NumFaces; i++)
                {
                    mesh.ReadFace(i, f);
                    idx[i * 3] = (uint)f[0];
                    idx[i * 3 + 1] = (uint)f[1];
                    idx[i * 3 + 2] = (uint)f[2];
                }
            }
            else
            {
                idx = Array.Empty<uint>();
            }

            return (pos, Read("NORMAL", 3), Read("TEXCOORD_0", 2), idx);
        }

        /// <summary>The image a texture shows (its WebP / KTX2 source only if that is all it has).</summary>
        private int? Texture(int index)
        {
            if (!root.TryGetProperty("textures", out var all) || index >= all.GetArrayLength())
                return null;
            var t = all[index];
            if (t.TryGetProperty("source", out var s))
                return s.GetInt32();
            if (t.TryGetProperty("extensions", out var e))
            {
                foreach (var name in new[] { "EXT_texture_webp", "KHR_texture_basisu", "EXT_texture_avif" })
                {
                    if (e.TryGetProperty(name, out var x) && x.TryGetProperty("source", out var xs))
                        return xs.GetInt32();
                }
            }

            return null;
        }

        private MeshTexture? Image(int index)
        {
            if (_images.TryGetValue(index, out var cached))
                return cached;
            MeshTexture? result = null;
            try
            {
                var img = Arr("images", index);
                byte[]? bytes = null;
                var mime = img.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "?" : "?";
                if (img.TryGetProperty("bufferView", out var bv))
                    bytes = BufferView(bv.GetInt32()).ToArray();
                else if (img.TryGetProperty("uri", out var uri) && uri.GetString() is { } u && u.StartsWith("data:", StringComparison.Ordinal))
                    bytes = Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                if (bytes != null)
                {
                    try
                    {
                        var decoded = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                        result = new MeshTexture(decoded.Data, decoded.Width, decoded.Height);
                        ImageTypes.AddOrUpdate(mime, 1, (_, n) => n + 1);
                    }
                    catch (Exception)
                    {
                        ImageTypes.AddOrUpdate(mime + " (not decoded)", 1, (_, n) => n + 1);
                        throw;
                    }
                }
            }
            catch (Exception)
            {
                // WebP, KTX2 and broken images: the material colour instead
            }

            _images[index] = result;
            return result;
        }
    }
}
