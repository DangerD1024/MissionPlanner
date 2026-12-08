using System.Numerics;
using Silk.NET.OpenGL;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// The sky (gradient by sun elevation, sun disc and glow, moon, stars), the cloud deck (stacked
/// noise layers, sorted from the camera) and rain or snow streaks around the camera. Render thread.
/// All of it reads the <see cref="EnvironmentBlock"/>.
/// </summary>
internal sealed unsafe class AtmosphereRenderer : IDisposable
{
    private const string Version = "#version 330 core\n";

    private const string SkyVs = """
        out vec2 v_ndc;
        void main() {
            vec2 p[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            v_ndc = p[gl_VertexID];
            gl_Position = vec4(p[gl_VertexID], 0.0, 1.0);
        }
        """;

    private const string SkyFs = """
        in vec2 v_ndc;
        uniform mat4 u_invVp;
        out vec4 o_color;
        float hash(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453); }
        void main() {
            vec4 a = u_invVp * vec4(v_ndc, -1.0, 1.0);
            vec4 b = u_invVp * vec4(v_ndc, 1.0, 1.0);
            vec3 dir = normalize(b.xyz / b.w - a.xyz / a.w);
            vec3 c;
            if (dir.y >= 0.0) {
                c = mix(env_fog.rgb, env_zenith.rgb, smoothstep(0.0, 0.55, dir.y));
                // stars: a few cells of a direction grid, faded near the horizon haze
                if (env_sunDir.w > 0.0) {
                    vec3 cell = floor(dir * 220.0);
                    float h = hash(cell);
                    if (h > 0.9965) {
                        vec3 centre = normalize((cell + 0.5) / 220.0);
                        float s = smoothstep(0.99996, 0.99999, dot(dir, centre)) * (h - 0.9965) / 0.0035;
                        c += vec3(0.9, 0.92, 1.0) * s * env_sunDir.w * smoothstep(0.02, 0.2, dir.y);
                    }
                }
                // the moon: a disc, brighter the fuller
                float m = dot(dir, env_moonDir.xyz);
                float dark = 1.0 - clamp(dot(env_zenith.rgb, vec3(0.2126, 0.7152, 0.0722)) * 2.5, 0.0, 1.0);
                if (env_moonDir.y > -0.01) {
                    float disc = smoothstep(0.99993, 0.99996, m);
                    vec3 moon = vec3(0.92, 0.92, 0.86) * (0.25 + 0.75 * env_zenith.w);
                    c = mix(c, moon, disc * (0.25 + 0.75 * dark) * (1.0 - env_lightDir.w));
                    c += vec3(0.5, 0.55, 0.7) * pow(max(m, 0.0), 2000.0) * 0.15 * env_zenith.w * dark;
                }
            } else {
                vec3 ground = vec3(0.47, 0.5, 0.42) * dot(env_ambient.rgb + env_lightColor.rgb * 0.5, vec3(0.2126, 0.7152, 0.0722)) / 0.92;
                c = mix(env_fog.rgb, ground, smoothstep(0.0, 0.08, -dir.y));
            }
            // the sun: disc, a tight corona and a wide warm glow (also over the horizon haze)
            float d = max(dot(dir, env_sunDir.xyz), 0.0);
            vec3 sun = env_sunDisc.rgb;
            c += sun * (smoothstep(0.99996, 0.99998, d) * 4.0 + pow(d, 900.0) * 0.6 + pow(d, 24.0) * 0.18 + pow(d, 4.0) * 0.06 * (1.0 - abs(dir.y)));
            // seen from inside a cloud: all cloud
            c = mix(c, env_fog.rgb, env_ambient.w);
            o_color = vec4(c, 1.0);
        }
        """;

    private const string CloudVs = """
        uniform mat4 u_vp;
        uniform vec3 u_eye;
        uniform float u_layerY;
        uniform float u_half;
        out vec3 v_world;
        void main() {
            vec2 c[6] = vec2[](vec2(-1.0, -1.0), vec2(1.0, -1.0), vec2(1.0, 1.0), vec2(-1.0, -1.0), vec2(1.0, 1.0), vec2(-1.0, 1.0));
            vec2 q = c[gl_VertexID];
            vec3 p = vec3(u_eye.x + q.x * u_half, u_layerY, u_eye.z + q.y * u_half);
            v_world = p;
            gl_Position = u_vp * vec4(p, 1.0);
        }
        """;

    private const string CloudFs = """
        in vec3 v_world;
        uniform vec3 u_eye;
        uniform float u_half;
        uniform float u_t;       // layer height in the slab, 0 base … 1 top
        uniform float u_alpha;   // opacity of one fully dense layer
        uniform int u_octaves;
        out vec4 o_color;
        float hash(vec2 p) { p = fract(p * vec2(123.34, 456.21)); p += dot(p, p + 45.32); return fract(p.x * p.y); }
        float noise(vec2 p) {
            vec2 i = floor(p);
            vec2 f = fract(p);
            vec2 u = f * f * (3.0 - 2.0 * f);
            return mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), u.x), mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), u.x), u.y);
        }
        float fbm(vec2 p) {
            float v = 0.0;
            float a = 0.5;
            for (int i = 0; i < 6; i++) {
                if (i >= u_octaves) break;
                v += a * noise(p);
                p = p * 2.03 + vec2(17.1, 9.2);
                a *= 0.5;
            }
            return v / (1.0 - pow(0.5, float(u_octaves)));
        }
        void main() {
            // the pattern sits on the ground (east, north from a fixed anchor) and drifts with the wind
            vec2 geo = vec2(v_world.x + env_wind.z, -v_world.z + env_wind.w) - env_wind.xy;
            // one pattern for every layer, so the layers stack into solid clouds; finer detail on top
            float n = fbm(geo / 2600.0) * 0.8 + noise(geo / 340.0) * 0.2;
            float cover = env_moonDir.w;
            // puffs: thinner towards the top and bottom of the deck (less so when overcast)
            float shape = pow(abs(2.0 * u_t - 1.0), 2.0) * mix(0.28, 0.05, smoothstep(0.75, 1.0, cover));
            float thr = 1.0 - cover * 1.05 + shape;
            float density = smoothstep(thr - 0.02, thr + 0.16, n);
            if (density <= 0.002) discard;
            float dist = length(v_world - u_eye);
            float horiz = length(v_world.xz - u_eye.xz);
            float alpha = density * u_alpha
                * (1.0 - smoothstep(u_half * 0.6, u_half, horiz))   // the layer's edge
                * smoothstep(4.0, 60.0, dist);                     // no hard sheet at the camera
            // lit from above: bright tops, grey bases; at sunset the tops take the warm light
            float sunUp = clamp(env_lightDir.y * 2.0 + 0.3, 0.0, 1.0);
            vec3 lit = env_ambient.rgb * 1.25 + env_lightColor.rgb * 1.6 * sunUp;
            vec3 shade = env_ambient.rgb * 0.8 + env_lightColor.rgb * 0.25;
            vec3 col = mix(shade, lit, clamp(u_t * 0.8 + (1.0 - density) * 0.35, 0.0, 1.0));
            col = min(col, vec3(1.0));
            col = envFog(col, dist * 0.6);
            o_color = vec4(col, alpha);
        }
        """;

    private const string PrecipVs = """
        uniform mat4 u_vp;
        uniform vec3 u_eye;
        uniform float u_box;
        uniform vec3 u_vel;      // fall + wind, m/s (scene frame)
        uniform float u_streak;  // seconds of travel one streak shows
        uniform int u_snow;
        uniform float u_viewH;   // viewport height, pixels
        out float v_alpha;
        out float v_dist;
        out float v_soft;
        vec3 hash3(float n) { return fract(sin(vec3(n, n + 1.7, n + 3.1) * vec3(43758.5453, 22578.1459, 19642.3490))); }
        void main() {
            int id = gl_VertexID / 2;
            int end = gl_VertexID - id * 2;
            vec3 seed = hash3(float(id) * 0.6180339);
            float t = env_lightColor.w;
            vec3 vel = u_vel;
            if (u_snow == 1) {
                // flakes fall at their own pace and drift on small eddies
                vel.y *= 0.7 + 0.6 * seed.y;
                float ph = seed.x * 40.0;
                vel.xz += vec2(sin(t * (0.6 + seed.z) + ph), cos(t * (0.5 + seed.x) + ph * 1.3)) * 0.6;
            }
            // snow: half the flakes fill a small box close to the camera (what makes a snowfall read on
            // screen), the rest the whole box for depth
            float box = (u_snow == 1 && (id & 1) == 0) ? u_box * 0.25 : u_box;
            vec3 p = seed * box + vel * t;
            vec3 local = mod(p - u_eye, box) - 0.5 * box;
            vec3 world = u_eye + local;
            if (end == 1) world -= vel * u_streak;
            float d = length(local);
            v_dist = d;
            v_alpha = 1.0 - smoothstep(box * 0.3, box * 0.5, d);
            vec4 clip = u_vp * vec4(world, 1.0);
            gl_Position = clip;
            if (u_snow == 1) {
                // a flake sized by perspective (drawn 6..14 cm, a little larger than life so it reads on screen):
                // big and soft near the camera, fine far away
                float size = mix(0.06, 0.14, fract(seed.y * 7.13));
                vec4 up = u_vp * vec4(world + vec3(0.0, size, 0.0), 1.0);
                float px = abs(up.y / up.w - clip.y / clip.w) * 0.5 * u_viewH;
                px = max(px, length((u_vp * vec4(world + vec3(size, 0.0, 0.0), 1.0)).xy / clip.w - clip.xy / clip.w) * 0.5 * u_viewH);
                gl_PointSize = clamp(px, 1.5, 32.0);
                // flakes thinner than a pixel fade instead of shrinking further
                v_alpha *= clamp(px / 1.5, 0.55, 1.0);
                v_soft = clamp((px - 2.0) / 14.0, 0.0, 1.0);
            } else {
                gl_PointSize = 1.0;
                v_soft = 0.0;
            }
        }
        """;

    private const string PrecipFs = """
        in float v_alpha;
        in float v_dist;
        in float v_soft;
        uniform int u_snow;
        out vec4 o_color;
        void main() {
            vec3 light = env_ambient.rgb + env_lightColor.rgb;
            if (u_snow == 1) {
                // soft round flakes: a gaussian blob, blurrier the closer (bigger) it is, tinted by the light and the fog
                vec2 c = gl_PointCoord - vec2(0.5);
                float r2 = dot(c, c) * 4.0;
                if (r2 > 1.0) discard;
                float k = mix(3.5, 1.6, v_soft);
                float a = exp(-k * r2) * (1.0 - r2);
                vec3 col = min(light * vec3(1.02, 1.04, 1.08), vec3(0.97));
                col = mix(col, env_fog.rgb, envFogAmount(v_dist) * 0.5);
                o_color = vec4(col, v_alpha * a * mix(0.95, 0.7, v_soft));
                return;
            }
            // rain reads as grey streaks, a little darker than the sky behind it
            o_color = vec4(min(light * vec3(0.55, 0.58, 0.64), vec3(1.0)), v_alpha * 0.5);
        }
        """;

    private readonly GL _gl;
    private readonly uint _sky, _clouds, _precip, _vao;

    public AtmosphereRenderer(GL gl, Func<string, string, uint> program)
    {
        _gl = gl;
        _sky = Make(program, SkyVs, SkyFs);
        _clouds = Make(program, CloudVs, CloudFs);
        _precip = Make(program, PrecipVs, PrecipFs);
        _vao = gl.GenVertexArray();
    }

    private uint Make(Func<string, string, uint> program, string vs, string fs)
    {
        var p = program(Version + EnvironmentBlock.Glsl + vs, Version + EnvironmentBlock.Glsl + fs);
        EnvironmentBlock.Attach(_gl, p);
        return p;
    }

    public void DrawSky(Matrix4x4 invVp)
    {
        _gl.Disable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.UseProgram(_sky);
        _gl.UniformMatrix4(_gl.GetUniformLocation(_sky, "u_invVp"), 1, false, (float*)&invVp);
        _gl.BindVertexArray(_vao);
        _gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
    }

    /// <summary>Layers of the deck, drawn far to near from the camera.</summary>
    public static IEnumerable<(float Y, float T)> CloudLayers(float cloudBase, float cloudTop, int count, float eyeY)
    {
        var layers = new (float, float)[count];
        for (var i = 0; i < count; i++)
        {
            var t = count == 1 ? 0.5f : (i + 0.5f) / count;
            layers[i] = (cloudBase + (cloudTop - cloudBase) * t, t);
        }

        return layers.OrderByDescending(l => Math.Abs(l.Item1 - eyeY));
    }

    public void DrawClouds(SceneEnvironment env, Matrix4x4 vp, Vector3 eye, float hazeRange)
    {
        if (env.CloudQuality == CloudQuality.Off || env.CloudCover <= 0.01f)
            return;
        var high = env.CloudQuality == CloudQuality.High;
        var count = high ? 12 : 5;
        // a fully dense stack lets about 3% through
        var alpha = 1 - MathF.Pow(0.03f, 1f / count);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _gl.UseProgram(_clouds);
        _gl.UniformMatrix4(_gl.GetUniformLocation(_clouds, "u_vp"), 1, false, (float*)&vp);
        _gl.Uniform3(_gl.GetUniformLocation(_clouds, "u_eye"), eye.X, eye.Y, eye.Z);
        _gl.Uniform1(_gl.GetUniformLocation(_clouds, "u_half"), Math.Max(hazeRange * 2.5f, 6000));
        _gl.Uniform1(_gl.GetUniformLocation(_clouds, "u_alpha"), alpha);
        _gl.Uniform1(_gl.GetUniformLocation(_clouds, "u_octaves"), high ? 5 : 3);
        var layerY = _gl.GetUniformLocation(_clouds, "u_layerY");
        var layerT = _gl.GetUniformLocation(_clouds, "u_t");
        _gl.BindVertexArray(_vao);
        foreach (var (y, t) in CloudLayers(env.CloudBase, env.CloudTop, count, eye.Y))
        {
            _gl.Uniform1(layerY, y);
            _gl.Uniform1(layerT, t);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, 6);
        }

        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(true);
    }

    /// <summary>Streaks to draw for a precipitation intensity (none above the cloud top).</summary>
    public static int PrecipitationCount(SceneEnvironment env, float eyeY)
    {
        if (env.Precipitation == PrecipitationKind.None || env.PrecipitationIntensity <= 0)
            return 0;
        if (env.CloudQuality != CloudQuality.Off && env.CloudCover > 0.01f && eyeY > env.CloudTop)
            return 0;
        var snow = env.Precipitation == PrecipitationKind.Snow;
        var max = (env.CloudQuality == CloudQuality.High ? 10000 : 5000) * (snow ? 4 : 1);
        return (int)(max * Math.Clamp(env.PrecipitationIntensity, 0, 1));
    }

    public void DrawPrecipitation(SceneEnvironment env, Matrix4x4 vp, Vector3 eye)
    {
        var count = PrecipitationCount(env, eye.Y);
        if (count == 0)
            return;
        var snow = env.Precipitation == PrecipitationKind.Snow;
        var to = (env.WindFrom + 180) * MathF.PI / 180;
        var wind = new Vector2(MathF.Sin(to), MathF.Cos(to)) * env.WindSpeed;
        // scene frame: x east, z south
        var vel = snow ? new Vector3(wind.X * 0.8f, -1.3f, -wind.Y * 0.8f) : new Vector3(wind.X * 0.6f, -9f, -wind.Y * 0.6f);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _gl.Enable(EnableCap.ProgramPointSize);
        _gl.UseProgram(_precip);
        _gl.UniformMatrix4(_gl.GetUniformLocation(_precip, "u_vp"), 1, false, (float*)&vp);
        _gl.Uniform3(_gl.GetUniformLocation(_precip, "u_eye"), eye.X, eye.Y, eye.Z);
        _gl.Uniform1(_gl.GetUniformLocation(_precip, "u_box"), snow ? 60f : 36f);
        Span<int> viewport = stackalloc int[4];
        _gl.GetInteger(GetPName.Viewport, viewport);
        _gl.Uniform1(_gl.GetUniformLocation(_precip, "u_viewH"), (float)Math.Max(viewport[3], 1));
        _gl.Uniform3(_gl.GetUniformLocation(_precip, "u_vel"), vel.X, vel.Y, vel.Z);
        _gl.Uniform1(_gl.GetUniformLocation(_precip, "u_streak"), snow ? 0f : 0.09f);
        _gl.Uniform1(_gl.GetUniformLocation(_precip, "u_snow"), snow ? 1 : 0);
        _gl.BindVertexArray(_vao);
        // snow: the two ends coincide, drawn as points
        _gl.DrawArrays(snow ? PrimitiveType.Points : PrimitiveType.Lines, 0, (uint)(count * 2));
        _gl.Disable(EnableCap.ProgramPointSize);
        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(true);
    }

    public void Dispose()
    {
        _gl.DeleteVertexArray(_vao);
        _gl.DeleteProgram(_sky);
        _gl.DeleteProgram(_clouds);
        _gl.DeleteProgram(_precip);
    }
}
