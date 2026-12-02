namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>Textured, sun-lit 3D models standing on the map (vehicles, figures, later buildings and lift cars). The vertices stay in the model's own
    /// metres (uploaded once; a skinned mesh is re-skinned on the CPU only when its animation frame changes); each instance's place - position,
    /// heading, scale - comes in a small constant buffer and is applied here. Only the ground height gets the same curvature drop and vertical
    /// exaggeration as the terrain, so the model sits on the ground without being stretched by the exaggeration.</summary>
    internal static class ModelHlsl
    {
        public const string Source = @"
// ---- 3D models ----
cbuffer ModelPlace : register(b1)
{
    float4 PlacePos;    // x, z: world metres of the model's origin; y: real altitude of the ground there; w: scale
    float4 PlaceRot;    // x: cos(heading), y: sin(heading), z: opacity of what is drawn (1 = opaque)
    float4 PlaceMat;    // x: how much it reflects the sky looking straight at it (0 = not at all), y: how much of the reflection takes its own colour (metallic),
                        // z: metres driven (wrapped at 1024), w: slow clock for the clouds (wrapped at 209.4395 s)
};

struct MVSIn
{
    float3 pos    : POSITION;    // model metres; y up from the ground
    float3 nrm    : NORMAL;
    float2 uv     : TEXCOORD0;
    float  baseY  : TEXCOORD1;   // unused (0)
    float4 color  : COLOR0;      // rgb: the material colour, a: how much of the texture to use instead
};

struct MVSOut
{
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
    float3 nrm : TEXCOORD1;
    float4 color : TEXCOORD2;
    float3 wpos : TEXCOORD3;
};

MVSOut VSModel(MVSIn i)
{
    MVSOut o;
    float c = PlaceRot.x, s = PlaceRot.y;
    // The models come out of right-handed FBX files; the world here is left-handed, so x is negated (otherwise everything is mirrored: a
    // part on the car's right showed up on its left). Culling is off, so the flipped winding does not matter.
    float3 mp = float3(-i.pos.x, i.pos.y, i.pos.z);
    float3 mn = float3(-i.nrm.x, i.nrm.y, i.nrm.z);
    float3 p = mp * PlacePos.w;
    // turned clockwise from north (the model's +z is its front), then moved to the place
    float wx = PlacePos.x + p.x * c + p.z * s;
    float wz = PlacePos.z - p.x * s + p.z * c;
    float y = (PlacePos.y - CurveDrop(wx, wz)) * Exaggeration + p.y;
    o.pos = mul(float4(wx, y, wz, 1.0), ViewProj);
    o.wpos = float3(wx, y, wz);
    o.uv = i.uv;
    o.nrm = float3(mn.x * c + mn.z * s, mn.y, -mn.x * s + mn.z * c);
    o.color = i.color;
    return o;
}

Texture2D ModelTex : register(t0);
SamplerState ModelSampler : register(s0);

// A made-up world to reflect (no texture): a sky with slowly drifting clouds, and two rows of trees / buildings along the road that
// slide past as the metres driven grow (the rays are intersected with two vertical planes beside the car, so the sliding has real parallax).
float3 WorldEnv(float3 r, float2 rot, float odo, float t)
{
    // contrasty on purpose: a bright hazy horizon under a deep blue sky, white clouds, dark ground - big differences are what read as reflections
    float3 horizon = float3(1.00, 1.00, 1.00);
    float3 zenith = float3(0.12, 0.32, 0.80);
    float3 ground = float3(0.07, 0.07, 0.06);
    float3 env = lerp(horizon, zenith, pow(saturate(r.y), 0.5));
    float az = atan2(r.x, r.z);
    float clouds = sin(az * 3.0 + t * 0.03) * sin(r.y * 9.0 + az * 2.0 - t * 0.03);
    env = lerp(env, float3(1.2, 1.2, 1.2), smoothstep(0.2, 0.7, clouds) * saturate(r.y * 4.0) * 0.8);
    env = lerp(env, ground, saturate(-r.y * 12.0));

    // the car's own axes in the ground plane (the model's front is +z, turned by the heading)
    float2 fwd = float2(rot.y, rot.x);
    float2 right = float2(rot.x, -rot.y);
    float side = abs(dot(r.xz, right));
    float lon = dot(r.xz, fwd);
    float inFront = smoothstep(0.1, 0.3, side);

    // row 1: trees 9 m from the road, every 16 m; row 2: buildings 22 m away, every 32 m
    float k1 = 9.0 / max(side, 0.05);
    float f1 = frac((lon * k1 + odo) / 16.0);
    float tree = smoothstep(0.15, 0.25, f1) * (1.0 - smoothstep(0.6, 0.7, f1));
    tree *= step(-1.2, r.y * k1) * step(r.y * k1, 7.0);
    env = lerp(env, float3(0.18, 0.24, 0.17), tree * inFront * 0.75);

    float k2 = 22.0 / max(side, 0.05);
    float f2 = frac((lon * k2 + odo) / 32.0);
    float house = smoothstep(0.1, 0.15, f2) * (1.0 - smoothstep(0.55, 0.6, f2));
    house *= step(-1.2, r.y * k2) * step(r.y * k2, 12.0);
    env = lerp(env, float3(0.55, 0.52, 0.50), house * inFront * (1.0 - tree) * 0.6);
    return env;
}

float4 PSModel(MVSOut i) : SV_TARGET
{
    float3 n = normalize(i.nrm);
    // Half-Lambert on a lifted floor: faces turned from the sun stay readable instead of going black.
    float lit = dot(n, -SunDir) * 0.5 + 0.5;
    float3 albedo = lerp(i.color.rgb, ModelTex.Sample(ModelSampler, i.uv).rgb, i.color.a);
    float3 shaded = albedo * (0.45 + 0.8 * lit);

    // Reflection of the sky: weak looking straight at the surface, strong at a glancing angle (Schlick), tinted by the surface colour for metal.
    float f0 = PlaceMat.x;
    float on = step(0.001, f0);
    float3 v = normalize(CameraPos - i.wpos);
    float fres = pow(1.0 - saturate(dot(n, v)), 3.0);
    float refl = on * saturate(f0 + (1.0 - f0) * fres);
    float3 r = reflect(-v, n);
    float3 envRaw = WorldEnv(r, PlaceRot.xy, PlaceMat.z, PlaceMat.w);
    float3 env = envRaw * lerp(float3(1.0, 1.0, 1.0), albedo, PlaceMat.y);
    // Glossy look: a sharp sun highlight plus a broad soft one, and a clear coat over the paint - an untinted reflection of the surroundings
    // on top of the coloured one (what makes a car body look wet instead of flat).
    float sunDot = saturate(dot(r, -SunDir));
    float glint = (pow(sunDot, 300.0) * 2.5 + pow(sunDot, 28.0) * 0.4) * on;
    float coat = on * PlaceMat.y * (0.15 + 0.55 * fres);
    float3 colour = lerp(shaded, env, refl) + envRaw * coat + SunColor * glint;
    float opacity = PlaceRot.z;
    return float4(colour, opacity + (1.0 - opacity) * refl);
}
";
    }
}
