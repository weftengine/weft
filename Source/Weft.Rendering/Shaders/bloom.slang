// Physically based bloom mip chain (Jimenez 2014): 13-tap energy-preserving downsample with
// soft-knee threshold + Karis average on mip 0, and 9-tap 3x3 tent filter progressive upsample.
#include "common.slang"

#ifdef WEFT_METAL
#define gBloomOutput gStorage
#else
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gBloomOutput[256];
#endif

struct BloomPush
{
    uint sourceTexture;
    uint additiveTexture;
    uint outputStorage;
    uint sampler;
    uint width;
    uint height;
    uint isFirstPass;
    float threshold;
    float softKnee;
    float filterRadius;
    uint sourceWidth;
    uint sourceHeight;
};
[[vk::push_constant]] ConstantBuffer<BloomPush> push PUSH_SLOT;

float3 bloomSanitize(float3 color)
{
    float3 clean = float3(isnan(color.x) ? 0.0 : color.x, isnan(color.y) ? 0.0 : color.y, isnan(color.z) ? 0.0 : color.z);
    return clamp(clean, float3(0.0, 0.0, 0.0), float3(65504.0, 65504.0, 65504.0));
}

float3 softKneePrefilter(float3 color, float threshold, float softKnee)
{
    color = max(color, float3(0.0, 0.0, 0.0));
    if (threshold <= 0.0)
        return color;

    float brightness = max(color.r, max(color.g, color.b));
    if (brightness <= 0.0)
        return float3(0.0, 0.0, 0.0);

    float knee = max(threshold * saturate(softKnee), 1e-5);
    float soft = clamp(brightness - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee);
    float contribution = max(soft, brightness - threshold);
    return color * (contribution / max(brightness, 1e-5));
}

float karisWeight(float3 c)
{
    float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
    return 1.0 / (1.0 + max(luma, 0.0));
}

float3 sampleSource(float2 uv)
{
    float3 c = gTextures[push.sourceTexture].SampleLevel(gSamplers[push.sampler], saturate(uv), 0).rgb;
    return bloomSanitize(c);
}

[shader("compute")] [numthreads(8, 8, 1)]
void bloomDownsample(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    float2 uv = (float2(id.xy) + 0.5) / float2(push.width, push.height);
    float2 texel = 1.0 / float2(max(push.sourceWidth, 1u), max(push.sourceHeight, 1u));
    float x = texel.x;
    float y = texel.y;

    float3 a = sampleSource(uv + float2(-2.0 * x, 2.0 * y));
    float3 b = sampleSource(uv + float2(0.0, 2.0 * y));
    float3 c = sampleSource(uv + float2(2.0 * x, 2.0 * y));
    float3 d = sampleSource(uv + float2(-2.0 * x, 0.0));
    float3 e = sampleSource(uv);
    float3 f = sampleSource(uv + float2(2.0 * x, 0.0));
    float3 g = sampleSource(uv + float2(-2.0 * x, -2.0 * y));
    float3 h = sampleSource(uv + float2(0.0, -2.0 * y));
    float3 i = sampleSource(uv + float2(2.0 * x, -2.0 * y));
    float3 j = sampleSource(uv + float2(-x, y));
    float3 k = sampleSource(uv + float2(x, y));
    float3 l = sampleSource(uv + float2(-x, -y));
    float3 m = sampleSource(uv + float2(x, -y));

    if (push.isFirstPass != 0)
    {
        a = softKneePrefilter(a, push.threshold, push.softKnee);
        b = softKneePrefilter(b, push.threshold, push.softKnee);
        c = softKneePrefilter(c, push.threshold, push.softKnee);
        d = softKneePrefilter(d, push.threshold, push.softKnee);
        e = softKneePrefilter(e, push.threshold, push.softKnee);
        f = softKneePrefilter(f, push.threshold, push.softKnee);
        g = softKneePrefilter(g, push.threshold, push.softKnee);
        h = softKneePrefilter(h, push.threshold, push.softKnee);
        i = softKneePrefilter(i, push.threshold, push.softKnee);
        j = softKneePrefilter(j, push.threshold, push.softKnee);
        k = softKneePrefilter(k, push.threshold, push.softKnee);
        l = softKneePrefilter(l, push.threshold, push.softKnee);
        m = softKneePrefilter(m, push.threshold, push.softKnee);

        float3 g0 = (a + b + d + e) * 0.25;
        float3 g1 = (b + c + e + f) * 0.25;
        float3 g2 = (d + e + g + h) * 0.25;
        float3 g3 = (e + f + h + i) * 0.25;
        float3 g4 = (j + k + l + m) * 0.25;

        float w0 = karisWeight(g0) * 0.125;
        float w1 = karisWeight(g1) * 0.125;
        float w2 = karisWeight(g2) * 0.125;
        float w3 = karisWeight(g3) * 0.125;
        float w4 = karisWeight(g4) * 0.5;
        float3 result = (g0 * w0 + g1 * w1 + g2 * w2 + g3 * w3 + g4 * w4) / max(w0 + w1 + w2 + w3 + w4, 1e-6);
        gBloomOutput[push.outputStorage][id.xy] = float4(bloomSanitize(result), 1.0);
        return;
    }

    float3 result = e * 0.125;
    result += (a + c + g + i) * 0.03125;
    result += (b + d + f + h) * 0.0625;
    result += (j + k + l + m) * 0.125;
    gBloomOutput[push.outputStorage][id.xy] = float4(bloomSanitize(result), 1.0);
}

[shader("compute")] [numthreads(8, 8, 1)]
void bloomUpsample(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    float2 uv = (float2(id.xy) + 0.5) / float2(push.width, push.height);
    float2 texel = push.filterRadius / float2(max(push.sourceWidth, 1u), max(push.sourceHeight, 1u));
    float x = texel.x;
    float y = texel.y;

    float3 a = sampleSource(uv + float2(-x, y));
    float3 b = sampleSource(uv + float2(0.0, y));
    float3 c = sampleSource(uv + float2(x, y));
    float3 d = sampleSource(uv + float2(-x, 0.0));
    float3 e = sampleSource(uv);
    float3 f = sampleSource(uv + float2(x, 0.0));
    float3 g = sampleSource(uv + float2(-x, -y));
    float3 h = sampleSource(uv + float2(0.0, -y));
    float3 i = sampleSource(uv + float2(x, -y));

    float3 upsampled = (e * 4.0 + (b + d + f + h) * 2.0 + (a + c + g + i)) * (1.0 / 16.0);
    float3 additive = bloomSanitize(gTextures[push.additiveTexture].Load(int3(int2(id.xy), 0)).rgb);
    gBloomOutput[push.outputStorage][id.xy] = float4(bloomSanitize(additive + upsampled), 1.0);
}
