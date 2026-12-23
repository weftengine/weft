// Drawing the particles (Docs/engine/graphics/particles.md): one indirect draw for each range, six vertices for each particle that is alive. The vertex shader finds the particle by the vertex's number (the index buffer counts up,
// so that is the number it is given) through the range's current list, and makes a quad of the size it has at its age that faces the camera, turned by its rotation. Nothing is drawn into depth, and the depth buffer is not an attachment
// of the pass: the fragment shader reads the frame's depth at its pixel and drops what the scene hides, and fades what is close in front of a surface (soft particles). The picture is the HDR one, after the anti-aliasing, so the
// particles are not jittered and no history is blended into them: they are drawn with the projection that has no jitter.
#include "particles_common.slang"

struct ParticleOutput
{
    float4 position : SV_Position;
    float4 uvs : TEXCOORD0;                      // xy: the texture coordinates (inside the flipbook's frame), zw: those of the whole quad, 0 to 1
    float4 color : TEXCOORD1;                    // the colour of the particle at its age (exposed), alpha included
    float viewDepth : TEXCOORD2;                 // its distance from the camera, along the view
    nointerpolation uint emitter : TEXCOORD3;
};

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
    float4 origin = push.jobs[push.job].origin;
    float3 position = p.positionAge.xyz;
    if ((push.jobs[push.job].range.w & JOB_LOCAL) != 0u)
        position = rotateByQuaternion(push.jobs[push.job].rotation, position);

    float3 view = mul(float4(origin.xyz + position, 1.0), frame->view).xyz;

    // The quad's corners, two triangles: (-1, -1), (1, -1), (-1, 1), (-1, 1), (1, -1), (1, 1).
    float2 c = float2((corner == 1u || corner == 4u || corner == 5u) ? 1.0 : -1.0, (corner == 2u || corner == 3u || corner == 5u) ? 1.0 : -1.0);
    float size = p.shape.x * sizeSpeedAt(emitter, t).x;
    float s = sin(p.shape.y);
    float k = cos(p.shape.y);
    view.xy += float2(c.x * k - c.y * s, c.x * s + c.y * k) * (size * 0.5);

    ParticleOutput output;
    float near = frame->clusterParams.x;
    // Behind the camera's near plane there is nothing to draw: the quad is moved outside the picture. A vertex of a particle that straddles the plane goes there too (the particle's centre decides).
    output.position = view.z > -near ? float4(2.0, 2.0, 2.0, 1.0) : clipPosition(float4(view.x * frame->projScale.x, view.y * frame->projScale.y, near, -view.z));
    output.viewDepth = -view.z;

    // The flipbook: a frame by the particle's age (frames per second, or over its life), or one it was given; the quad's corner in the frame.
    float4 flipbook = emitterRow(emitter, ROW_FLIPBOOK);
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
    output.color = float4(color.rgb * sceneExposure(frame), color.a);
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
    float3 base = input.color.rgb * texel.rgb;
    if (blend == BLEND_ALPHA)
        return float4(finiteColor(base), texel.a * alpha);
    if (blend == BLEND_PREMULTIPLIED)
        return float4(finiteColor(base * alpha), texel.a * alpha);
    return float4(finiteColor(base * (texel.a * alpha)), 0.0);
}
