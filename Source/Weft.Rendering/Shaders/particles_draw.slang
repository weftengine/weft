// Drawing the particles (Docs/engine/graphics/particles.md): one indirect draw for each range, six vertices for each particle that is alive. The vertex shader finds the particle by the vertex's number (the index buffer counts up,
// so that is the number it is given) through the range's current list, and makes a quad of the size it has at its age: facing the camera and turned by its rotation, or stretched along its velocity as it appears on the screen,
// or lying flat in the world's horizontal plane. The light of a lit emitter's particle is worked out per corner here, from the scene's lights. Nothing is drawn into depth, and the depth buffer is not an attachment
// of the pass: the fragment shader reads the frame's depth at its pixel and drops what the scene hides, and fades what is close in front of a surface (soft particles). The picture is the HDR one, after the anti-aliasing, so the
// particles are not jittered and no history is blended into them: they are drawn with the projection that has no jitter.
#include "particles_common.slang"
#include "environment.slang"
#include "fog.slang"
#include "gi.slang"
#include "shadows.slang"

struct ParticleOutput
{
    float4 position : SV_Position;
    float4 uvs : TEXCOORD0;                      // xy: the texture coordinates (inside the flipbook's frame), zw: those of the whole quad, 0 to 1
    float4 color : TEXCOORD1;                    // the colour of the particle at its age (exposed), alpha included
    float viewDepth : TEXCOORD2;                 // its distance from the camera, along the view
    nointerpolation uint emitter : TEXCOORD3;
    float3 fogLight : TEXCOORD4;                 // what the air in front of it adds (exposed), for a particle that hides what is behind it
};

// The light that reaches a particle's corner, as the factor its colour (an albedo) is multiplied by, in cd/m2 per unit of albedo: the ambient light (the volumes of light probes where the point is in one, else the environment
// or the hemisphere), the sun with its shadow map, and the lights of the point's cluster without shadows. The particle is a flat sheet turned to the camera, so its normal is the direction to the camera, and every light
// is wrapped around it (half Lambert, squared): the side turned from a light is dim, not black.
float3 particleLight(FrameData* frame, float3 position, float viewDepth, float2 pixel)
{
    float3 N = -normalize(position);
    float3 open = frame->environment.w != 0 ? environmentIrradiance(frame, N) : lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, N.y * 0.5 + 0.5);
    float3 light = giIrradiance(frame, position, N, N, open);

    float sunWrap = dot(N, frame->sunDirection.xyz) * 0.5 + 0.5;
    sunWrap *= sunWrap;
    if (sunWrap > 0.0)
    {
        float visibility = 1.0;
        if (frame->shadowMaps.w > 0)
        {
            uint cascade;
            visibility = evaluateSunShadow(frame, position, N, frame->sunDirection.xyz, viewDepth, cascade);
        }

        light += frame->sunColor.rgb * (sunWrap * visibility / PI);
    }

    uint cx = min(uint(pixel.x * frame->screen.z * float(CLUSTERS_X)), CLUSTERS_X - 1);
    uint cy = min(uint(pixel.y * frame->screen.w * float(CLUSTERS_Y)), CLUSTERS_Y - 1);
    uint cluster = (clusterSlice(frame, viewDepth) * CLUSTERS_Y + cy) * CLUSTERS_X + cx;
    uint* list = frame->clusterLights + cluster * CLUSTER_STRIDE;
    uint count = list[0];
    for (uint i = 0; i < count; i++)
    {
        Light local = frame->lights[list[1 + i]];
        float3 L;
        float lightDistance;
        float attenuation = localLightAttenuation(local, position, L, lightDistance);
        float wrap = dot(N, L) * 0.5 + 0.5;
        light += local.colorType.rgb * (attenuation * wrap * wrap / PI);
    }

    return light;
}

[shader("vertex")]
ParticleOutput particlesVs(uint vertexId : SV_VertexID)
{
    FrameData* frame = push.frame;
    uint ordinal = vertexId / 6u;
    uint corner = vertexId - ordinal * 6u;
    uint emitter = push.jobs[push.job].range.y;
    uint range = push.jobs[push.job].range.x * R_STRIDE;
    uint offset = push.jobs[push.job].first.y;
    uint current = push.ranges[range + R_CURRENT];
    uint slot = push.lists[current * push.budget + offset + ordinal];
    Particle p = push.pool[offset + slot];

    float t = p.positionAge.w / p.velocityLifetime.w;
    float3 center = particleCameraOffset(push.job, p.positionAge.xyz);
    float3 centerView = mul(float4(center, 1.0), frame->view).xyz;

    // The quad's corners, two triangles: (-1, -1), (1, -1), (-1, 1), (-1, 1), (1, -1), (1, 1).
    float2 c = float2((corner == 1u || corner == 4u || corner == 5u) ? 1.0 : -1.0, (corner == 2u || corner == 3u || corner == 5u) ? 1.0 : -1.0);
    float size = p.shape.x * sizeSpeedAt(emitter, t).x;
    float4 flipbook = emitterRow(emitter, ROW_FLIPBOOK);
    uint facing = asuint(flipbook.z);
    float3 cornerView = centerView;
    bool placed = false;
    if (facing == FACING_HORIZONTAL)
    {
        // Flat in the world's horizontal plane, turned about the vertical by the particle's rotation.
        float s = sin(p.shape.y);
        float k = cos(p.shape.y);
        float3 world = center + (float3(k, 0.0, s) * c.x + float3(-s, 0.0, k) * c.y) * (size * 0.5);
        cornerView = mul(float4(world, 1.0), frame->view).xyz;
        placed = true;
    }
    else if (facing == FACING_VELOCITY)
    {
        // The long axis along the velocity as it shows on the screen; its length grows with the speed. A particle that stands still, or comes straight at the camera, has no direction there and faces the camera.
        float3 velocity = p.velocityLifetime.xyz;
        if ((push.jobs[push.job].range.w & JOB_LOCAL) != 0u)
            velocity = rotateByQuaternion(push.jobs[push.job].rotation, velocity);

        float speed = length(velocity);
        float3 velocityView = mul(float4(velocity, 0.0), frame->view).xyz;
        float shown = length(velocityView.xy);
        if (speed > 1e-3 && shown > 1e-4 * speed)
        {
            float2 axis = velocityView.xy / shown;
            float2 across = float2(-axis.y, axis.x);
            // The stretch is foreshortened as the velocity turns toward the view's axis.
            float quadLength = size * (1.0 + flipbook.w * speed * smoothstep(0.02, 0.3, shown / speed));
            cornerView.xy += axis * (c.x * quadLength * 0.5) + across * (c.y * size * 0.5);
            placed = true;
        }
    }

    if (!placed)
    {
        float s = sin(p.shape.y);
        float k = cos(p.shape.y);
        cornerView.xy += float2(c.x * k - c.y * s, c.x * s + c.y * k) * (size * 0.5);
    }

    ParticleOutput output;
    float near = frame->clusterParams.x;
    // Behind the camera's near plane there is nothing to draw: the quad is moved outside the picture (the particle's centre decides). A corner of a particle that straddles the plane is kept at it.
    float w = max(-cornerView.z, near);
    output.position = centerView.z > -near ? float4(2.0, 2.0, 2.0, 1.0) : clipPosition(float4(cornerView.x * frame->projScale.x, cornerView.y * frame->projScale.y, near, w));
    output.viewDepth = -cornerView.z;

    // The flipbook: a frame by the particle's age (frames per second, or over its life), or one it was given; the quad's corner in the frame.
    uint columns = max(asuint(flipbook.x), 1u);
    uint rows = max(asuint(flipbook.y), 1u);
    uint frames = columns * rows;
    uint bits = asuint(emitterRow(emitter, ROW_MOTION).w);
    uint frameIndex = 0u;
    if (frames > 1u)
    {
        float framesPerSecond = emitterRow(emitter, ROW_RENDER).y;
        if ((bits & EMITTER_FRAME_OVER_LIFE) != 0u)
            frameIndex = min(uint(saturate(t) * float(frames)), frames - 1u);
        else
        {
            uint start = (bits & EMITTER_RANDOM_FRAME) != 0u ? min(uint(p.extra.x * float(frames)), frames - 1u) : 0u;
            frameIndex = (start + uint(max(p.positionAge.w * framesPerSecond, 0.0))) % frames;
        }
    }

    float2 whole = float2(c.x * 0.5 + 0.5, 0.5 - c.y * 0.5);
    float2 frameOrigin = float2(float(frameIndex % columns), float(frameIndex / columns));
    output.uvs = float4((whole + frameOrigin) / float2(float(columns), float(rows)), whole);

    // The colour: the emitter's, times the gradient at the particle's age, exposed like the light a surface gives.
    float4 color = emitterRow(emitter, ROW_COLOR) * colorAt(emitter, t);
    float3 cornerWorld = center + mul(frame->view, float4(cornerView - centerView, 0.0)).xyz;      // camera-relative, in the world's axes
    if ((asuint(emitterRow(emitter, ROW_MISC).z) & MISC_LIT) != 0u)
    {
        // The colour is an albedo: the light of the corner lights it.
        float2 ndc = cornerView.xy * frame->projScale.xy / w;
        float2 pixel = clamp((ndc * 0.5 + 0.5) * frame->screen.xy, float2(0.0, 0.0), frame->screen.xy - 1.0);
        color.rgb *= particleLight(frame, cornerWorld, -cornerView.z, pixel);
    }

    output.color = float4(color.rgb * sceneExposure(frame), color.a);
    output.fogLight = float3(0.0, 0.0, 0.0);
    if (hasFog(frame))
    {
        float away = length(cornerWorld);
        FogResult fog = fogBetween(frame, float3(0.0, 0.0, 0.0), cornerWorld / max(away, 1e-6), away, true);
        output.color.rgb *= fog.transmittance;
        output.fogLight = fog.light * sceneExposure(frame);
    }

    output.emitter = emitter;
    return output;
}

[shader("fragment")]
float4 particlesFs(ParticleOutput input) : SV_Target
{
    FrameData* frame = push.frame;
    float4 render = emitterRow(input.emitter, ROW_RENDER);
    uint texture = asuint(render.w);
    uint blend = asuint(render.z);
    float4 texel;
    float2 dx = ddx(input.uvs.xy);
    float2 dy = ddy(input.uvs.xy);
    if (texture != NO_TEXTURE)
    {
        texel = gTextures[texture].SampleGrad(gSamplers[push.sampler], input.uvs.xy, dx, dy);
    }
    else
    {
        // The engine's dot: a round soft spot that fades to nothing at the quad's edge (its colour fades too when the blend mode takes the colour as it is: the premultiplied one).
        float edge = saturate(1.0 - length(input.uvs.zw * 2.0 - 1.0));
        float soft = edge * edge * (3.0 - 2.0 * edge);
        texel = float4(blend == BLEND_PREMULTIPLIED ? float3(soft, soft, soft) : float3(1.0, 1.0, 1.0), soft);
    }

    // The frame's depth at this pixel (0 where nothing was drawn: infinitely far). The scene in front of the particle hides it; the scene just behind it fades it, over the softness.
    float depth = gTextures[push.depth].Load(int3(int2(input.position.xy), 0)).x;
    float sceneDepth = depth > 0.0 ? frame->clusterParams.x / depth : 1.0e30;
    float gap = sceneDepth - input.viewDepth;
    float fade = render.x > 0.0 ? saturate(gap / render.x) : (gap > 0.0 ? 1.0 : 0.0);

    // What the target gets by the blend mode: additive adds the light times the coverage (it adds no alpha: light is not coverage), alpha takes the colour as it is, and the premultiplied one is all of it times the alpha.
    float alpha = input.color.a * fade;
    if (frame->counts.y == DEBUG_OVERDRAW)
        return gap > 0.0 ? float4(OVERDRAW_STEP, 0.0) : float4(0.0, 0.0, 0.0, 0.0);

    float3 base = input.color.rgb * texel.rgb;
    if (blend == BLEND_ALPHA)
        return float4(finiteColor(base + input.fogLight), texel.a * alpha);
    if (blend == BLEND_PREMULTIPLIED)
        return float4(finiteColor(base * alpha + input.fogLight * (texel.a * alpha)), texel.a * alpha);
    return float4(finiteColor(base * (texel.a * alpha)), 0.0);
}
