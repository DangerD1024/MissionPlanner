using System.Numerics;
using Silk.NET.OpenGL;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// The shared lighting / sky / fog state of a frame as an OpenGL uniform block (std140, binding
/// point <see cref="Binding"/>), so every render pass — terrain, models, buildings, 3D tiles, sky,
/// clouds — lights and fogs its pixels the same way.
/// <para>To use it in a pass: put <see cref="Glsl"/> right after the <c>#version</c> line of the
/// shaders, call <see cref="Attach"/> once after linking, and use <c>envLit(albedo, normal)</c> and
/// <c>envFog(colour, distance)</c> (or the <c>env_*</c> values) in the fragment shader. The block is
/// uploaded by <see cref="SceneRenderer"/> before any pass of a view is drawn.</para>
/// </summary>
internal sealed unsafe class EnvironmentBlock : IDisposable
{
    /// <summary>Uniform buffer binding point of the block.</summary>
    public const uint Binding = 0;

    private const int Vec4Count = 12;

    /// <summary>The GLSL declaration and helpers (GLSL 3.30).</summary>
    public const string Glsl = """
        layout(std140) uniform SceneEnvironment {
            vec4 env_sunDir;     // xyz towards the sun (x east, y up, z south); w stars 0..1
            vec4 env_lightDir;   // xyz towards the key light (sun, or moon at night); w overcast 0..1
            vec4 env_lightColor; // rgb direct light; w time (s)
            vec4 env_ambient;    // rgb ambient light; w camera inside cloud 0..1
            vec4 env_zenith;     // rgb sky overhead; w moon illuminated fraction
            vec4 env_horizon;    // rgb sky at the horizon; w sun elevation (deg)
            vec4 env_fog;        // rgb fog colour; w visibility (m)
            vec4 env_sunDisc;    // rgb sun disc/glow colour (0: hidden); w haze range (m, from the draw distance)
            vec4 env_moonDir;    // xyz towards the moon; w cloud cover 0..1
            vec4 env_cloud;      // x cloud base, y cloud top (m, scene height = MSL); z quality 0 off 1 low 2 high; w precipitation 0..1
            vec4 env_wind;       // xy cloud drift (east, north m); zw vehicle position from a fixed anchor (east, north m)
            vec4 env_misc;       // x precipitation kind 0 none 1 rain 2 snow; y wind m/s; z wind from (deg); w unused
        };
        vec3 envLit(vec3 albedo, vec3 n) {
            return albedo * (env_ambient.rgb + env_lightColor.rgb * max(dot(normalize(n), env_lightDir.xyz), 0.0));
        }
        float envFogAmount(float dist) {
            float d = dist / env_sunDisc.w;
            float haze = 1.0 - exp(-d * d * 2.2);
            float vis = 1.0 - exp(-3.0 * dist / env_fog.w);
            return clamp(max(haze, vis), 0.0, 1.0);
        }
        vec3 envFog(vec3 c, float dist) { return mix(c, env_fog.rgb, envFogAmount(dist)); }

        """;

    private readonly GL _gl;
    private readonly uint _buffer;
    private readonly float[] _data = new float[Vec4Count * 4];

    public EnvironmentBlock(GL gl)
    {
        _gl = gl;
        _buffer = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.UniformBuffer, _buffer);
        gl.BufferData(BufferTargetARB.UniformBuffer, (nuint)(_data.Length * sizeof(float)), null, BufferUsageARB.DynamicDraw);
        gl.BindBuffer(BufferTargetARB.UniformBuffer, 0);
        gl.BindBufferBase(BufferTargetARB.UniformBuffer, Binding, _buffer);
    }

    /// <summary>Points a linked program's <c>SceneEnvironment</c> block (if it uses it) at the shared buffer.</summary>
    public static void Attach(GL gl, uint program)
    {
        var index = gl.GetUniformBlockIndex(program, "SceneEnvironment");
        if (index != uint.MaxValue)
            gl.UniformBlockBinding(program, index, Binding);
    }

    /// <summary>The block's floats for an environment seen with the given haze range (also for tests).</summary>
    public static float[] Pack(SceneEnvironment e, float hazeRange)
    {
        var d = new float[Vec4Count * 4];
        var i = 0;

        void Put(Vector3 v, float w)
        {
            d[i++] = v.X;
            d[i++] = v.Y;
            d[i++] = v.Z;
            d[i++] = w;
        }

        Put(e.SunDirection, e.Stars);
        Put(e.LightDirection, e.Overcast);
        Put(e.LightColor, e.Time);
        Put(e.Ambient, e.InsideCloud);
        Put(e.SkyZenith, (float)e.MoonIllumination);
        Put(e.SkyHorizon, (float)e.Sun.Elevation);
        Put(e.FogColor, float.IsFinite(e.Visibility) ? e.Visibility : 1e9f);
        Put(e.SunDiscColor, Math.Max(hazeRange, 1));
        Put(e.MoonDirection, e.CloudQuality == CloudQuality.Off ? 0 : e.CloudCover);
        Put(new Vector3(e.CloudBase, e.CloudTop, (float)e.CloudQuality), e.PrecipitationIntensity);
        d[i++] = e.CloudDrift.X;
        d[i++] = e.CloudDrift.Y;
        d[i++] = e.WorldOrigin.X;
        d[i++] = e.WorldOrigin.Y;
        Put(new Vector3((float)e.Precipitation, e.WindSpeed, e.WindFrom), 0);
        return d;
    }

    public void Upload(SceneEnvironment e, float hazeRange)
    {
        var packed = Pack(e, hazeRange);
        Array.Copy(packed, _data, packed.Length);
        _gl.BindBuffer(BufferTargetARB.UniformBuffer, _buffer);
        fixed (float* p = _data)
            _gl.BufferSubData(BufferTargetARB.UniformBuffer, 0, (nuint)(_data.Length * sizeof(float)), p);
        _gl.BindBuffer(BufferTargetARB.UniformBuffer, 0);
        _gl.BindBufferBase(BufferTargetARB.UniformBuffer, Binding, _buffer);
    }

    public void Dispose() => _gl.DeleteBuffer(_buffer);
}
