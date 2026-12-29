// What the forward pass and the terrain's pass share: the texture feedback, the sampling of a material's textures, and the lighting of a surface (shadeForward). It is included after the includes of
// forward.slang (common.slang, the BSDF, the environment, the light probes, the shadows and, for the variant that traces rays, the ray-traced shadows and reflections) and after the includer's push constants: they
// are a struct whose first two members are the frame (FrameData*) and, for the debug view of the clusters, the first command of an indirect draw (uint*, 0 for a direct one), and are named `push`.

// The widest anisotropic filtering the materials' samplers allow (GpuModel.MaxAnisotropy): the hardware samples a sharper level than the pixel's footprint is wide when the footprint is long and thin, by
// up to this ratio, and the feedback below has to ask for the level it samples.
static const float MAX_ANISOTROPY = 8.0;

// Which pixels record the texture feedback this frame, and where.
struct Feedback
{
    bool enabled;       // the same for every pixel of the frame: derivatives are taken only when it is set
    bool sampled;       // this pixel is one of the sparse subset that records, which varies with the frame so that every pixel has its turn
};

Feedback makeFeedback(FrameData* frame, float2 pixel)
{
    Feedback feedback;
    feedback.enabled = frame->counts.w != 0;
    uint2 p = uint2(pixel);
    uint h = (p.x * 0x9E3779B1u) ^ (p.y * 0x85EBCA77u) ^ (frame->counts.z * 0xC2B2AE3Du);
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    feedback.sampled = feedback.enabled && (h & frame->postMaps.y) == 0;
    return feedback;
}

// The level of detail the sampler uses for a footprint of `dx` and `dy` (the derivatives of the texture coordinates over a pixel), taken in texels of the texture's FULL size (`size`, level 0), so that it
// is the same whatever the levels the image has resident. The footprint is the ellipse of the two vectors: its longer axis is the isotropic footprint, and the anisotropic filtering takes as many samples along
// it as the ratio of the longer to the shorter axis, at most MAX_ANISOTROPY, each seen at the footprint of the longer axis over their number: the level of the SHORTER axis, unless the ratio is over the limit,
// where it is the longer axis over the limit. (The hardware rounds the number of samples in ways that differ from one GPU to another; this is the finest of them, which is the safe one to load for.)
// Returns false for a footprint without width (the coordinates do not vary).
bool footprintLevel(float2 dx, float2 dy, float2 size, out float lod)
{
    float2 tx = dx * size;
    float2 ty = dy * size;
    float lx = dot(tx, tx);
    float ly = dot(ty, ty);
    float major = sqrt(max(lx, ly));
    float minor = sqrt(min(lx, ly));
    lod = 0.0;
    if (!(major > 1e-10) || major > 1e10)
        return false;

    lod = log2(max(minor, major / MAX_ANISOTROPY));
    return true;
}

// Records that a streamed texture (its stream id) was sampled at the level `lod`: the buffer keeps the finest of the frame. The derivatives were taken by the caller, in control flow every pixel of the
// quad reaches.
void recordFeedback(Feedback feedback, uint id, uint packedSize, float2 dx, float2 dy)
{
    float lod;
    if (!footprintLevel(dx, dy, float2(packedSize & 0xFFFFu, packedSize >> 16), lod))
        return;

    uint level = lod <= 0.0 ? 0u : uint(min(lod, 30.0));
    InterlockedMin(push.frame->feedback[id], level);   // the buffer: the finest level each streamed texture was sampled at, a uint for each stream id (cleared to 0xFFFFFFFF each frame)
}

// A texture of the material, at the texture coordinates of the set that its texCoord names (the second when its bit is set in the mask, the first otherwise), transformed by its KHR_texture_transform. A
// streamed texture's level is recorded for some of the frame's pixels (Feedback): the derivatives are taken for all of them first, and only the pixels that record go on.
float4 sampleTexture(Material material, uint slot, uint texture, uint sampler, float2 uv0, float2 uv1, Feedback feedback)
{
    float2 uv = ((material.textures1.z >> slot) & 1u) != 0 ? uv1 : uv0;
    float2 transformed = transformUv(material.transforms[slot * 2], material.transforms[slot * 2 + 1], uv);
    if (feedback.enabled)
    {
        float2 dx = ddx(transformed);
        float2 dy = ddy(transformed);
        uint id = material.streamIds[slot >> 2][slot & 3];
        if (feedback.sampled && id != 0)
            recordFeedback(feedback, id, material.streamSizes[slot >> 2][slot & 3], dx, dy);
    }

    return gTextures[texture].Sample(gSamplers[sampler], transformed);
}

// Blue at 0, then cyan, green, yellow, and red at 1.
float3 viewRamp(float t)
{
    t = saturate(t);
    return float3(saturate(1.5 - abs(4.0 * t - 3.0)), saturate(1.5 - abs(4.0 * t - 2.0)), saturate(1.5 - abs(4.0 * t - 1.0)));
}

// How many lights a cluster has: nothing is dark, then blue, cyan, green, yellow and red from one light to eight or more.
float3 heatmap(uint count)
{
    if (count == 0)
        return float3(0.02, 0.02, 0.02);

    return viewRamp(float(count - 1) / 7.0);
}

// The geometric frame of the pixel: the normal and, when the material uses a normal map, a clearcoat normal map or anisotropy, the tangent and bitangent that go with it. Seen from behind (a

// ---- The debug views that show data in place of light (DEBUG_DATA and up): the colours are what the display gets, not light ----

float3 displayColor(float3 c)
{
    c = saturate(c);
    return select(c <= 0.0031308, c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055);
}

// Every level of detail its own colour: 0 (the mesh or the ground as it is) white, then red, orange, yellow, green, cyan, blue, violet, and dark from there.
float3 levelColor(uint level)
{
    static const float3 COLORS[8] = {
        float3(0.92, 0.92, 0.92), float3(0.90, 0.22, 0.20), float3(0.95, 0.55, 0.15), float3(0.93, 0.86, 0.25),
        float3(0.30, 0.75, 0.30), float3(0.25, 0.75, 0.85), float3(0.25, 0.40, 0.90), float3(0.60, 0.30, 0.80) };
    return level < 8 ? COLORS[level] : float3(0.35, 0.35, 0.40) / float(level - 7);
}

// DEBUG_TEXTURE_DENSITY and DEBUG_MIP_LEVELS: the base color texture at `uv` (the coordinates it is sampled at), whose full size is `packedSize` when it is streamed. A surface without the texture is grey.
float3 textureView(uint view, uint texture, uint packedSize, float2 uv, float3 worldPosition)
{
    float2 dx = ddx(uv);
    float2 dy = ddy(uv);
    float3 px = ddx(worldPosition);
    float3 py = ddy(worldPosition);
    if (texture == 0)
        return float3(0.25, 0.25, 0.25);

    uint width;
    uint height;
    uint levels;
    gTextures[NON_UNIFORM(texture)].GetDimensions(0, width, height, levels);
    float2 loaded = float2(float(width), float(height));
    float2 size = packedSize != 0 ? float2(float(packedSize & 0xFFFFu), float(packedSize >> 16)) : loaded;
    if (view == DEBUG_TEXTURE_DENSITY)
    {
        // Texels a metre: the root of the texels over the square metres that the pixel covers. 32 is blue, 256 green, 2048 red.
        float2 tx = dx * size;
        float2 ty = dy * size;
        float texels = abs(tx.x * ty.y - tx.y * ty.x);
        float area = length(cross(px, py));
        return viewRamp((log2(sqrt(texels / max(area, 1e-20)) + 1e-6) - 5.0) / 6.0);
    }

    float wanted;
    if (!footprintLevel(dx, dy, size, wanted))
        return float3(0.25, 0.25, 0.25);

    // Magenta: the level the pixel needs is not loaded yet (or does not fit in the budget), so it is blurred.
    float missing = log2(max(size.x, 1.0) / max(loaded.x, 1.0));
    if (missing > max(floor(wanted), 0.0) + 0.5)
        return float3(1.0, 0.0, 1.0);

    return levelColor(uint(clamp(wanted, 0.0, 15.0)));
}

// The colour of a data view, from the surface of a pixel. (The overdraw and the wireframe are drawn by view_modes.slang.)
float3 surfaceView(FrameData* frame, uint view, uint instance, uint draw, Material material, float2 uv0, float2 uv1, float3 worldPosition, float3 baseColor, float metallic, float roughness, float occlusion, float3 emissive, float3 N, float3 geometricNormal, float3 V)
{
    switch (view)
    {
    case DEBUG_UNLIT:
        return displayColor(baseColor);
    case DEBUG_NORMALS:
        return N * 0.5 + 0.5;
    case DEBUG_ROUGHNESS:
        return float3(roughness, roughness, roughness);
    case DEBUG_METALLIC:
        return float3(metallic, metallic, metallic);
    case DEBUG_MATERIAL_OCCLUSION:
        return float3(occlusion, occlusion, occlusion);
    case DEBUG_EMISSIVE:
        return displayColor(emissive * sceneExposure(frame));
    case DEBUG_DEPTH:
    {
        // Black at the camera, half at 20 m, white far away.
        float depth = max(-mul(float4(worldPosition, 1.0), frame->view).z, 0.0);
        float shade = depth / (depth + 20.0);
        return float3(shade, shade, shade);
    }
    case DEBUG_LOD_LEVELS:
    {
        uint level = 0;
#ifndef WEFT_METAL
        if (uint64_t(push.commands) != 0)
            level = push.commands[draw * 5u + 3u];      // the cull pass left it there (appendCommand)
#endif
        return levelColor(level) * (0.35 + 0.65 * saturate(dot(geometricNormal, V)));
    }
    case DEBUG_TEXTURE_DENSITY:
    case DEBUG_MIP_LEVELS:
    {
        float2 uv = ((material.textures1.z >> SLOT_BASE_COLOR) & 1u) != 0 ? uv1 : uv0;
        uv = transformUv(material.transforms[SLOT_BASE_COLOR * 2], material.transforms[SLOT_BASE_COLOR * 2 + 1], uv);
        return textureView(view, material.textures0.x, material.streamSizes[0][0], uv, worldPosition) * (0.35 + 0.65 * saturate(dot(geometricNormal, V)));
    }
    default:
        return baseColor;
    }
}

// The lighting of the forward pass, from the surface of a pixel: the sun and its shadow, the lights of the pixel's cluster, the environment (or the two-colour hemisphere) and the light probes, the layers of the BSDF
// (specular, anisotropy, clearcoat, sheen: read from `material` where its `flags` say it has them), the exposure, and the debug views. The pixel's own surface is what the caller worked out: `baseColor`, `metallic`,
// `roughness`, the material's `occlusion` (and `gtao`, the screen-space one that was already multiplied into it, for the debug view), `emissive`, the normal `N` with its tangent `T` and bitangent `B` (zero when nothing
// reads them), the geometric normal, `V` toward the eye and, for the variant that traces rays, `faceNormal`. `uv0` and `uv1` are the texture coordinate sets the layers' textures read. `instance` and `draw` are
// what the debug view of the clusters colours by. The mesh's fragment shader and the terrain's are the two callers: the light is the same code.
float4 shadeForward(
    float4 fragCoord, float3 worldPosition, uint instance, uint draw, Material material, uint flags, Feedback feedback, float2 uv0, float2 uv1,
    float4 baseColor, float alpha, float metallic, float roughness, float occlusion, float gtao, float3 emissive,
    float3 N, float3 T, float3 B, float3 geometricNormal, float3 V, float3 faceNormal)
{
    FrameData* frame = push.frame;
    uint view = frame->counts.y;
    if (view >= DEBUG_DATA)
    {
        float3 shown = surfaceView(frame, view, instance, draw, material, uv0, uv1, worldPosition, baseColor.rgb, metallic, roughness, saturate(occlusion / max(gtao, 1e-3)), emissive, N, geometricNormal, V);
        return float4(finiteColor(shown), (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);
    }

    if (view >= DEBUG_LIGHTING && view <= DEBUG_REFLECTIONS)
    {
        // The light alone: the surface is a plain grey, or a mirror, without the layers of its material.
        bool mirror = view == DEBUG_REFLECTIONS;
        baseColor.rgb = mirror ? float3(0.95, 0.95, 0.95) : float3(0.5, 0.5, 0.5);
        metallic = mirror ? 1.0 : 0.0;
        roughness = mirror ? 0.045 : 1.0;
        emissive = float3(0.0, 0.0, 0.0);
        flags &= ~(FLAG_SPECULAR | FLAG_ANISOTROPY | FLAG_CLEARCOAT | FLAG_SHEEN);
        if (view == DEBUG_LIGHTING)
            N = geometricNormal;
    }

    BsdfSurface surface;
    if ((flags & FLAG_SPECULAR) != 0)
    {
        // KHR_materials_specular: the colour (a texture's rgb, in sRGB) and the weight (a texture's alpha) of the dielectric's reflection, and KHR_materials_ior's index of refraction.
        float3 specularColor = material.specular.rgb * sampleTexture(material, SLOT_SPECULAR_COLOR, material.textures3.z, material.samplers3.z, uv0, uv1, feedback).rgb;
        float specularWeight = saturate(material.specular.a * sampleTexture(material, SLOT_SPECULAR, material.textures3.y, material.samplers3.y, uv0, uv1, feedback).a);
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness, material.layers.x, specularColor, specularWeight);
    }
    else
    {
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness);
    }

    if ((flags & FLAG_ANISOTROPY) != 0)
    {
        // KHR_materials_anisotropy: the direction is (cos, sin) of the rotation in the tangent frame; a texture replaces it with its red and green (a direction, rotated by the rotation) and its
        // blue scales the strength. Bindless index 0 is the white texel a material without the texture gets.
        float2 direction = material.layers.zw;
        float strength = material.layers.y;
        if (material.textures3.w != 0)
        {
            float4 map = sampleTexture(material, SLOT_ANISOTROPY, material.textures3.w, material.samplers3.w, uv0, uv1, feedback);
            float2 mapped = map.xy * 2.0 - 1.0;
            if (dot(mapped, mapped) > 1e-8)
            {
                mapped = normalize(mapped);
                direction = float2(mapped.x * material.layers.z - mapped.y * material.layers.w, mapped.x * material.layers.w + mapped.y * material.layers.z);
            }

            strength = saturate(strength * map.b);
        }

        if (strength > 0.0)
        {
            // The frame is made perpendicular to the (normal-mapped) normal.
            float3 anisotropyT = orthogonalTangent(T * direction.x + B * direction.y, N);
            bsdfSetAnisotropy(surface, strength, anisotropyT, cross(N, anisotropyT));
        }
    }

    float3 Nc = N;
    if ((flags & FLAG_CLEARCOAT) != 0)
    {
        float clearcoat = saturate(material.clearcoat.x * sampleTexture(material, SLOT_CLEARCOAT, material.textures2.x, material.samplers2.x, uv0, uv1, feedback).r);
        float clearcoatRoughness = clamp(material.clearcoat.y * sampleTexture(material, SLOT_CLEARCOAT_ROUGHNESS, material.textures2.y, material.samplers2.y, uv0, uv1, feedback).g, 0.045, 1.0);
        if (clearcoat > 0.0)
        {
            bsdfSetClearcoat(surface, clearcoat, clearcoatRoughness);
            // The clearcoat's own bumps: its normal map, or none (it does not follow the base layer's normal map: glTF says the geometric normal).
            Nc = geometricNormal;
            if ((flags & FLAG_CLEARCOAT_NORMAL_MAP) != 0)
            {
                float3 coatNormal = decodeTangentNormal(sampleTexture(material, SLOT_CLEARCOAT_NORMAL, material.textures2.z, material.samplers2.z, uv0, uv1, feedback).xy, material.clearcoat.z);
                Nc = normalize(T * coatNormal.x + B * coatNormal.y + geometricNormal * coatNormal.z);
            }
        }
    }

    if ((flags & FLAG_SHEEN) != 0)
    {
        float3 sheenColor = material.sheen.rgb * sampleTexture(material, SLOT_SHEEN_COLOR, material.textures2.w, material.samplers2.w, uv0, uv1, feedback).rgb;
        float sheenRoughness = saturate(material.sheen.a * sampleTexture(material, SLOT_SHEEN_ROUGHNESS, material.textures3.x, material.samplers3.x, uv0, uv1, feedback).a);
        bsdfSetSheen(surface, sheenColor, sheenRoughness);
    }

    float NoV = max(dot(N, V), 1e-4);
    float NoVc = max(dot(Nc, V), 1e-4);
    BsdfEnergy energy = bsdfEnergy(surface, sampleBsdfLookups(frame->dfg, surface, NoV, NoVc), frame->counts.y != DEBUG_SINGLE_SCATTERING);

    float viewDepth = -mul(float4(worldPosition, 1.0), frame->view).z;
    uint sunCascade = 0;
    float3 sunLight = evaluateLight(frame->sunDirection.xyz, frame->sunColor.rgb, N, Nc, V, surface, energy, frame->dfg);
    float sunVisibility = 1.0;
#ifdef WEFT_RT
    // The triangle's normal on the side of the surface that is shaded (the viewer's): the rays leave from there.
    faceNormal = dot(faceNormal, geometricNormal) < 0.0 ? -faceNormal : faceNormal;
    if ((uint(frame->rayShadows.z) & RT_SHADOW_SUN) != 0)
    {
        if (dot(N, frame->sunDirection.xyz) > 0.0 || dot(Nc, frame->sunDirection.xyz) > 0.0)
            sunVisibility = rtSunVisibility(frame, uint2(fragCoord.xy), worldPosition, faceNormal, frame->sunDirection.xyz, viewDepth);
    }
    else
#endif
    if (frame->shadowMaps.w > 0 && (dot(N, frame->sunDirection.xyz) > 0.0 || dot(Nc, frame->sunDirection.xyz) > 0.0 || frame->counts.y == DEBUG_SHADOW_CASCADES))
        sunVisibility = evaluateSunShadow(frame, worldPosition, geometricNormal, frame->sunDirection.xyz, viewDepth, sunCascade);
    float3 color = sunLight * sunVisibility;

    // The lights of this pixel's cluster.
    uint cx = min(uint(fragCoord.x * frame->screen.z * float(CLUSTERS_X)), CLUSTERS_X - 1);
    uint cy = min(uint(fragCoord.y * frame->screen.w * float(CLUSTERS_Y)), CLUSTERS_Y - 1);
    uint cluster = (clusterSlice(frame, viewDepth) * CLUSTERS_Y + cy) * CLUSTERS_X + cx;
    uint* list = frame->clusterLights + cluster * CLUSTER_STRIDE;
    uint lightCount = list[0];

    for (uint i = 0; i < lightCount; i++)
    {
        Light light = frame->lights[list[1 + i]];
        float3 L;
        float lightDistance;
        float attenuation = localLightAttenuation(light, worldPosition, L, lightDistance);

        float3 contrib = evaluateLight(L, light.colorType.rgb * attenuation, N, Nc, V, surface, energy, frame->dfg);
        if (attenuation > 0.0 && (dot(N, L) > 0.0 || dot(Nc, L) > 0.0))
        {
#ifdef WEFT_RT
            if ((uint(frame->rayShadows.z) & RT_SHADOW_LOCAL) != 0)
            {
                // Every light that casts a shadow is traced (spot.z is 0 for those, -1 for the others): there is no atlas to have a tile in.
                if (light.spot.z >= 0.0)
                    contrib *= rtLocalVisibility(frame, uint2(fragCoord.xy), list[1 + i], light.positionRadius.xyz, light.spot.w, worldPosition, faceNormal, L, viewDepth);
            }
            else
#endif
            contrib *= evaluateLocalShadow(frame, light, worldPosition, geometricNormal, L, lightDistance);
        }

        color += contrib;
    }

    // The light that comes from everywhere: the scene's environment (image-based lighting) when it has one, else a flat two-colour hemisphere. The diffuse lobe sees what is around the normal,
    // the specular lobes what is toward the direction they mostly reflect. Inside a light probe volume (gi.slang) the diffuse lobe's light is the probes' instead (the environment's, or the hemisphere's, at its faces); the
    // occlusion (GTAO, the material's) multiplies it as it does the others, which counts the occlusion of the light twice a little where the probes already see the surroundings.
    float3 R = reflect(-V, N);
    float3 specularDirection = bsdfDominantDirection(N, R, roughness);
    float3 coatDirection = surface.clearcoat > 0.0 ? bsdfDominantDirection(Nc, reflect(-V, Nc), surface.clearcoatRoughness) : specularDirection;
    float specularOcclusion = bsdfSpecularOcclusion(NoV, occlusion, surface.alpha);
    float coatSpecularOcclusion = surface.clearcoat > 0.0 ? bsdfSpecularOcclusion(NoVc, occlusion, surface.clearcoatAlpha) : specularOcclusion;
    float3 ambient;
#ifdef WEFT_RT
    // Ray-traced reflections: the base specular lobe's light of a smooth surface comes from a ray (an anisotropic lobe and the clearcoat keep the environment). Between 0.7 and 1 times the roughness limit the traced light
    // fades into the prefiltered environment, so that no edge shows.
    float tracedWeight = 0.0;
    float3 tracedRadiance = float3(0.0, 0.0, 0.0);
    if (frame->rayReflections.x != 0.0 && !bsdfIsAnisotropic(surface))
    {
        tracedWeight = rtReflectionWeight(frame, roughness);
        if (tracedWeight > 0.0)
            tracedRadiance = rtReflectionRadiance(frame, uint2(fragCoord.xy), worldPosition, faceNormal, N, V, surface.alpha, viewDepth);
    }
#endif
    if (frame->environment.w != 0)
    {
        // Inside a light probe volume the environment's specular light is scaled by the share of its diffuse light the probes leave (giSpecularScale): what hides the sky from the point hides its reflection too.
        float3 openIrradiance = environmentIrradiance(frame, N);
        float3 diffuseIrradiance = giIrradiance(frame, worldPosition, N, V, openIrradiance);
        float environmentSpecular = giSpecularScale(diffuseIrradiance, openIrradiance);
        float3 specularRadiance;
        if (bsdfIsAnisotropic(surface))
        {
            // An anisotropic lobe is shown by the isotropic lobe its energy was found for (bsdfLookupRoughness), looking along the reflection of the bent normal. The occlusion takes that roughness too.
            float reflectionRoughness = bsdfLookupRoughness(surface);
            float3 bentNormal = bsdfAnisotropicNormal(surface, N, V);
            specularRadiance = environmentRadiance(frame, bsdfDominantDirection(bentNormal, reflect(-V, bentNormal), reflectionRoughness), reflectionRoughness);
            specularOcclusion = bsdfSpecularOcclusion(NoV, occlusion, reflectionRoughness * reflectionRoughness);
            if (surface.clearcoat <= 0.0)
                coatSpecularOcclusion = specularOcclusion;
        }
        else
        {
            specularRadiance = environmentRadiance(frame, specularDirection, roughness);
        }

        specularRadiance *= environmentSpecular;
#ifdef WEFT_RT
        specularRadiance = lerp(specularRadiance, tracedRadiance, tracedWeight);
        specularOcclusion = lerp(specularOcclusion, 1.0, tracedWeight);   // the ray saw what hides the reflection
#endif
        float3 coatRadiance = surface.clearcoat > 0.0 ? environmentRadiance(frame, coatDirection, surface.clearcoatRoughness) * environmentSpecular : specularRadiance;
        ambient = bsdfImageBased(surface, energy, diffuseIrradiance, specularRadiance, coatRadiance, occlusion, specularOcclusion, coatSpecularOcclusion);
    }
    else
    {
        float3 openRadiance = lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, N.y * 0.5 + 0.5);
        float3 diffuseRadiance = giIrradiance(frame, worldPosition, N, V, openRadiance);
        float hemisphereSpecular = giSpecularScale(diffuseRadiance, openRadiance);
        float3 specularRadiance = lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, specularDirection.y * 0.5 + 0.5) * hemisphereSpecular;
#ifdef WEFT_RT
        specularRadiance = lerp(specularRadiance, tracedRadiance, tracedWeight);
        specularOcclusion = lerp(specularOcclusion, 1.0, tracedWeight);
#endif
        float3 coatRadiance = surface.clearcoat > 0.0 ? lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, coatDirection.y * 0.5 + 0.5) * hemisphereSpecular : specularRadiance;
        ambient = bsdfAmbient(surface, energy, diffuseRadiance, specularRadiance, coatRadiance, occlusion, specularOcclusion, coatSpecularOcclusion);
    }

    // The emission is under the clearcoat, which dims it by what it reflects (the engine's albedo of the coat, like the layers' dimming: see materials.md; KHR_materials_clearcoat says 1 - weight * F(NoVc)).
    color += ambient + emissive * (1.0 - energy.coatAlbedo);

    // The light above is photometric (cd/m2): the camera's exposure brings it to the range of the HDR image. Unlit colors above and the debug heatmap are already display-referred.
    // Kept finite and inside the half floats of the HDR image (65 504): a bright highlight of a point light at a low EV100 would overflow to infinity there, and an infinity turns into NaN in later passes.
    color = finiteColor(applyFog(frame, color * sceneExposure(frame), worldPosition));

    // The debug views are display-referred too, and not measured by the auto-exposure.
    if (frame->counts.y == 1)
    {
        color = lerp(color * 0.25, heatmap(lightCount), 0.85);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_SHADOW_CASCADES && frame->shadowMaps.w > 0 && viewDepth <= frame->shadowParams.z)
    {
        color = lerp(color, cascadeDebugColor(sunCascade), 0.45);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_AMBIENT_OCCLUSION)
    {
        color = float3(gtao, gtao, gtao);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_CLUSTERS)
    {
        // Shaded by the angle to the camera, so the shape shows through the colours.
        // The colour is the cluster's own: from the first index of its command (the same every frame), not the draw's number, which is the place the cull pass gave the command and changes from frame to frame.
        uint key = draw;
#ifndef WEFT_METAL
        if (uint64_t(push.commands) != 0)
            key = push.commands[draw * 5u + 2u];
#endif
        color = drawColor(instance, key) * (0.35 + 0.65 * saturate(dot(geometricNormal, V)));
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }

    return float4(color, alpha);
}
