using System.Numerics;
using Silk.NET.OpenGL;

namespace MissionPlanner.App.Core.Synthetic.Replay;

/// <summary>
/// Draws <see cref="OverlayGeometry"/> over a frame <see cref="SceneRenderer"/> has drawn (render thread):
/// the depth buffer is still there, so hills hide the path behind them. Core profile GL has no wide
/// lines, so lines are quads widened to their pixel width in the vertex shader.
/// </summary>
internal sealed unsafe class OverlayRenderer : IDisposable
{
    private const string LineVs = """
        #version 330 core
        layout(location = 0) in vec3 a_a;
        layout(location = 1) in vec3 a_b;
        layout(location = 2) in float a_end;
        layout(location = 3) in float a_side;
        layout(location = 4) in vec4 a_color;
        layout(location = 5) in float a_width;
        uniform mat4 u_vp;
        uniform vec2 u_viewport;
        out vec4 v_color;
        void main() {
            vec4 ca = u_vp * vec4(a_a, 1.0);
            vec4 cb = u_vp * vec4(a_b, 1.0);
            const float eps = 0.05;
            v_color = a_color;
            if (ca.w < eps && cb.w < eps) { gl_Position = vec4(0.0, 0.0, 2.0, 1.0); return; }
            // a segment through the camera plane is cut at it, so its direction on screen holds
            if (ca.w < eps) ca = mix(ca, cb, (eps - ca.w) / (cb.w - ca.w));
            if (cb.w < eps) cb = mix(cb, ca, (eps - cb.w) / (ca.w - cb.w));
            vec2 sa = ca.xy / ca.w * u_viewport;
            vec2 sb = cb.xy / cb.w * u_viewport;
            vec2 d = sb - sa;
            float len = length(d);
            vec2 dir = len > 1e-4 ? d / len : vec2(1.0, 0.0);
            vec2 n = vec2(-dir.y, dir.x);
            vec4 p = a_end < 0.5 ? ca : cb;
            float ext = a_end < 0.5 ? -0.5 : 0.5;
            p.xy += (n * a_side + dir * ext) * a_width / u_viewport * p.w;
            p.z -= 0.0004 * p.w;
            gl_Position = p;
        }
        """;

    private const string ColorFs = """
        #version 330 core
        in vec4 v_color;
        out vec4 o_color;
        void main() { o_color = v_color; }
        """;

    private const string FillVs = """
        #version 330 core
        layout(location = 0) in vec3 a_pos;
        layout(location = 1) in vec4 a_color;
        uniform mat4 u_vp;
        out vec4 v_color;
        void main() {
            v_color = a_color;
            gl_Position = u_vp * vec4(a_pos, 1.0);
        }
        """;

    private const string MarkerVs = """
        #version 330 core
        layout(location = 0) in vec3 a_centre;
        layout(location = 1) in vec2 a_corner;
        layout(location = 2) in vec4 a_color;
        layout(location = 3) in float a_size;
        uniform mat4 u_vp;
        uniform vec2 u_viewport;
        out vec4 v_color;
        out vec2 v_corner;
        void main() {
            vec4 c = u_vp * vec4(a_centre, 1.0);
            v_color = a_color;
            v_corner = a_corner;
            if (c.w < 0.05) { gl_Position = vec4(0.0, 0.0, 2.0, 1.0); return; }
            c.xy += a_corner * a_size / u_viewport * c.w;
            c.z -= 0.001 * c.w;
            gl_Position = c;
        }
        """;

    private const string MarkerFs = """
        #version 330 core
        in vec4 v_color;
        in vec2 v_corner;
        out vec4 o_color;
        void main() {
            float r = length(v_corner);
            if (r > 1.0)
                discard;
            // a dark ring round a coloured disc reads on any imagery
            o_color = r > 0.72 ? vec4(0.05, 0.06, 0.08, v_color.a) : v_color;
        }
        """;

    private readonly GL _gl;
    private readonly uint _lineProgram, _fillProgram, _markerProgram;
    private readonly Batch _lines, _fills, _markers, _top;

    private sealed class Batch
    {
        public uint Vao, Vbo;
        public int Vertices;
    }

    public OverlayRenderer(GL gl)
    {
        _gl = gl;
        _lineProgram = Program(LineVs, ColorFs);
        _fillProgram = Program(FillVs, ColorFs);
        _markerProgram = Program(MarkerVs, MarkerFs);
        _lines = NewBatch([3, 3, 1, 1, 4, 1]);
        _fills = NewBatch([3, 4]);
        _markers = NewBatch([3, 2, 4, 1]);
        _top = NewBatch([3, 2, 4, 1]);
    }

    private Batch NewBatch(int[] layout)
    {
        var b = new Batch { Vao = _gl.GenVertexArray() };
        _gl.BindVertexArray(b.Vao);
        b.Vbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, b.Vbo);
        var stride = (uint)(layout.Sum() * sizeof(float));
        var offset = 0;
        for (uint i = 0; i < layout.Length; i++)
        {
            _gl.EnableVertexAttribArray(i);
            _gl.VertexAttribPointer(i, layout[i], VertexAttribPointerType.Float, false, stride, (void*)(offset * sizeof(float)));
            offset += layout[i];
        }

        _gl.BindVertexArray(0);
        return b;
    }

    /// <summary>Replaces what is drawn.</summary>
    public void Upload(OverlayGeometry g)
    {
        Fill(_lines, g.Lines, OverlayGeometry.LineFloats);
        Fill(_fills, g.Fills, OverlayGeometry.FillFloats);
        Fill(_markers, g.Markers, OverlayGeometry.MarkerFloats);
        Fill(_top, g.TopMarkers, OverlayGeometry.MarkerFloats);
    }

    private void Fill(Batch b, List<float> data, int floatsPerVertex)
    {
        b.Vertices = data.Count / floatsPerVertex;
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, b.Vbo);
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(data);
        fixed (float* p = span)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(data.Count * sizeof(float)), p, BufferUsageARB.DynamicDraw);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Draws over the bound framebuffer, using the depth the scene left in it.</summary>
    public void Draw(Matrix4x4 vp, int width, int height)
    {
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Lequal);

        // the curtain: see-through, writes no depth (the path behind it still shows)
        if (_fills.Vertices > 0)
        {
            _gl.DepthMask(false);
            _gl.UseProgram(_fillProgram);
            SetMatrix(_fillProgram, "u_vp", vp);
            _gl.BindVertexArray(_fills.Vao);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)_fills.Vertices);
        }

        _gl.DepthMask(true);
        if (_lines.Vertices > 0)
        {
            _gl.UseProgram(_lineProgram);
            SetMatrix(_lineProgram, "u_vp", vp);
            _gl.Uniform2(_gl.GetUniformLocation(_lineProgram, "u_viewport"), (float)width, height);
            _gl.BindVertexArray(_lines.Vao);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)_lines.Vertices);
        }

        _gl.UseProgram(_markerProgram);
        SetMatrix(_markerProgram, "u_vp", vp);
        _gl.Uniform2(_gl.GetUniformLocation(_markerProgram, "u_viewport"), (float)width, height);
        if (_markers.Vertices > 0)
        {
            _gl.BindVertexArray(_markers.Vao);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)_markers.Vertices);
        }

        if (_top.Vertices > 0)
        {
            _gl.Disable(EnableCap.DepthTest);
            _gl.BindVertexArray(_top.Vao);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)_top.Vertices);
            _gl.Enable(EnableCap.DepthTest);
        }

        _gl.BindVertexArray(0);
        _gl.Disable(EnableCap.Blend);
    }

    private void SetMatrix(uint program, string name, Matrix4x4 m) =>
        _gl.UniformMatrix4(_gl.GetUniformLocation(program, name), 1, false, (float*)&m);

    private uint Program(string vs, string fs)
    {
        uint Shader(ShaderType type, string source)
        {
            var s = _gl.CreateShader(type);
            _gl.ShaderSource(s, source);
            _gl.CompileShader(s);
            _gl.GetShader(s, ShaderParameterName.CompileStatus, out var ok);
            if (ok == 0)
                throw new InvalidOperationException($"3D overlay {type}: " + _gl.GetShaderInfoLog(s));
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
            throw new InvalidOperationException("3D overlay shader link: " + _gl.GetProgramInfoLog(p));
        _gl.DeleteShader(v);
        _gl.DeleteShader(f);
        return p;
    }

    public void Dispose()
    {
        foreach (var b in new[] { _lines, _fills, _markers, _top })
        {
            _gl.DeleteVertexArray(b.Vao);
            _gl.DeleteBuffer(b.Vbo);
        }

        _gl.DeleteProgram(_lineProgram);
        _gl.DeleteProgram(_fillProgram);
        _gl.DeleteProgram(_markerProgram);
    }
}
