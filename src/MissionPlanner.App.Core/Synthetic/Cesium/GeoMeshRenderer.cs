using System.Numerics;
using Silk.NET.OpenGL;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// The GL side of streamed tiles (render thread): uploads <see cref="GeoMesh"/>es (vertex buffer, indices,
/// mipmapped textures) and draws them placed by <see cref="SceneFrame.ModelMatrix"/>, with the scene's fog.
/// Photogrammetry is drawn unlit (its light is in the pictures); terrain and buildings get the sun.
/// </summary>
internal sealed unsafe class GeoMeshRenderer : IDisposable
{
    private const string Vs = """
        #version 330 core
        layout(location = 0) in vec3 a_pos;
        layout(location = 1) in vec3 a_normal;
        layout(location = 2) in vec2 a_uv;
        uniform mat4 u_model;
        uniform mat4 u_vp;
        out vec3 v_world;
        out vec3 v_normal;
        out vec2 v_uv;
        void main() {
            vec4 w = u_model * vec4(a_pos, 1.0);
            v_world = w.xyz;
            v_normal = mat3(u_model) * a_normal;
            v_uv = a_uv;
            gl_Position = u_vp * w;
        }
        """;

    private const string Fs = """
        #version 330 core
        in vec3 v_world;
        in vec3 v_normal;
        in vec2 v_uv;
        uniform sampler2D u_tex;
        uniform int u_hasTex;
        uniform int u_lit;
        uniform vec4 u_colour;
        uniform vec3 u_eye;
        uniform vec3 u_fog;
        uniform float u_fogRange;
        uniform vec3 u_sun;
        out vec4 o_color;
        void main() {
            vec4 base = u_colour;
            if (u_hasTex == 1)
                base *= texture(u_tex, v_uv);
            else if (u_lit == 1 && u_colour == vec4(1.0))
                base = vec4(0.82, 0.8, 0.76, 1.0); // untextured buildings: light stone
            if (base.a < 0.05)
                discard;
            vec3 c = base.rgb;
            if (u_lit == 1) {
                vec3 n = normalize(v_normal);
                c *= 0.62 + 0.5 * max(dot(n, u_sun), 0.0);
            }
            float d = length(v_world - u_eye) / u_fogRange;
            float fog = clamp(1.0 - exp(-d * d * 2.2), 0.0, 1.0);
            o_color = vec4(mix(c, u_fog, fog), 1.0);
        }
        """;

    private readonly GL _gl;
    private readonly uint _program;
    private readonly float _anisotropy;
    private readonly int _uModel, _uVp, _uTex, _uHasTex, _uLit, _uColour, _uEye, _uFog, _uFogRange, _uSun;

    public sealed class GpuMesh
    {
        public required GeoMesh Mesh { get; init; }
        public uint Vao, Vbo, Ebo;
        public uint[] Textures = Array.Empty<uint>();
        public long Bytes;
    }

    public GeoMeshRenderer(GL gl)
    {
        _gl = gl;
        _program = Program(Vs, Fs);
        _uModel = gl.GetUniformLocation(_program, "u_model");
        _uVp = gl.GetUniformLocation(_program, "u_vp");
        _uTex = gl.GetUniformLocation(_program, "u_tex");
        _uHasTex = gl.GetUniformLocation(_program, "u_hasTex");
        _uLit = gl.GetUniformLocation(_program, "u_lit");
        _uColour = gl.GetUniformLocation(_program, "u_colour");
        _uEye = gl.GetUniformLocation(_program, "u_eye");
        _uFog = gl.GetUniformLocation(_program, "u_fog");
        _uFogRange = gl.GetUniformLocation(_program, "u_fogRange");
        _uSun = gl.GetUniformLocation(_program, "u_sun");
        if (gl.IsExtensionPresent("GL_EXT_texture_filter_anisotropic") || gl.IsExtensionPresent("GL_ARB_texture_filter_anisotropic"))
        {
            gl.GetFloat((GetPName)0x84FF, out var max);
            _anisotropy = Math.Min(max, 8f);
        }
    }

    public GpuMesh Upload(GeoMesh m)
    {
        var g = new GpuMesh { Mesh = m, Bytes = m.Bytes };
        g.Vao = _gl.GenVertexArray();
        _gl.BindVertexArray(g.Vao);
        g.Vbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, g.Vbo);
        fixed (float* v = m.Vertices)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(m.Vertices.Length * sizeof(float)), v, BufferUsageARB.StaticDraw);
        g.Ebo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, g.Ebo);
        fixed (uint* i = m.Indices)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(m.Indices.Length * sizeof(uint)), i, BufferUsageARB.StaticDraw);
        var stride = (uint)(GeoMesh.FloatsPerVertex * sizeof(float));
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));
        _gl.EnableVertexAttribArray(2);
        _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)(6 * sizeof(float)));
        _gl.BindVertexArray(0);

        g.Textures = new uint[m.Textures.Count];
        for (var t = 0; t < m.Textures.Count; t++)
        {
            var tex = m.Textures[t];
            var id = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, id);
            _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            fixed (byte* p = tex.Rgba)
                _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)tex.Width, (uint)tex.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            _gl.GenerateMipmap(TextureTarget.Texture2D);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            if (_anisotropy > 1)
                _gl.TexParameter(TextureTarget.Texture2D, (TextureParameterName)0x84FE, _anisotropy);
            g.Textures[t] = id;
        }

        return g;
    }

    public void Free(GpuMesh g)
    {
        _gl.DeleteVertexArray(g.Vao);
        _gl.DeleteBuffer(g.Vbo);
        _gl.DeleteBuffer(g.Ebo);
        foreach (var t in g.Textures)
            _gl.DeleteTexture(t);
    }

    /// <summary>Draws meshes into the bound framebuffer with depth testing (call between terrain and the vehicle).</summary>
    public void Draw(IEnumerable<GpuMesh> meshes, in SceneRenderer.FrameSetup f, SceneFrame frame, Vector3 fog, Vector3 sun)
    {
        var vp = f.View * f.Projection;
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthMask(true);
        _gl.DepthFunc(DepthFunction.Lequal);
        _gl.Disable(EnableCap.CullFace);
        _gl.UseProgram(_program);
        _gl.UniformMatrix4(_uVp, 1, false, (float*)&vp);
        _gl.Uniform3(_uEye, f.Eye.X, f.Eye.Y, f.Eye.Z);
        _gl.Uniform3(_uFog, fog.X, fog.Y, fog.Z);
        _gl.Uniform3(_uSun, sun.X, sun.Y, sun.Z);
        _gl.Uniform1(_uFogRange, f.FogRange);
        _gl.Uniform1(_uTex, 0);
        _gl.ActiveTexture(TextureUnit.Texture0);
        foreach (var g in meshes)
        {
            var model = frame.ModelMatrix(g.Mesh.Centre);
            _gl.UniformMatrix4(_uModel, 1, false, (float*)&model);
            _gl.Uniform1(_uLit, g.Mesh.Lit ? 1 : 0);
            _gl.BindVertexArray(g.Vao);
            foreach (var part in g.Mesh.Parts)
            {
                var tex = part.Texture >= 0 && part.Texture < g.Textures.Length ? g.Textures[part.Texture] : 0u;
                _gl.Uniform1(_uHasTex, tex != 0 ? 1 : 0);
                _gl.Uniform4(_uColour, part.Colour.X, part.Colour.Y, part.Colour.Z, part.Colour.W);
                _gl.BindTexture(TextureTarget.Texture2D, tex);
                _gl.DrawElements(PrimitiveType.Triangles, (uint)part.IndexCount, DrawElementsType.UnsignedInt, (void*)(part.FirstIndex * sizeof(uint)));
            }
        }

        _gl.BindVertexArray(0);
    }

    private uint Program(string vs, string fs)
    {
        uint Shader(ShaderType type, string src)
        {
            var s = _gl.CreateShader(type);
            _gl.ShaderSource(s, src);
            _gl.CompileShader(s);
            _gl.GetShader(s, ShaderParameterName.CompileStatus, out var ok);
            if (ok == 0)
                throw new InvalidOperationException($"3D tiles {type}: " + _gl.GetShaderInfoLog(s));
            return s;
        }

        var v = Shader(ShaderType.VertexShader, vs);
        var f = Shader(ShaderType.FragmentShader, fs);
        var p = _gl.CreateProgram();
        _gl.AttachShader(p, v);
        _gl.AttachShader(p, f);
        _gl.LinkProgram(p);
        _gl.GetProgram(p, ProgramPropertyARB.LinkStatus, out var linked);
        if (linked == 0)
            throw new InvalidOperationException("3D tiles shader link: " + _gl.GetProgramInfoLog(p));
        _gl.DeleteShader(v);
        _gl.DeleteShader(f);
        return p;
    }

    public void Dispose() => _gl.DeleteProgram(_program);
}
