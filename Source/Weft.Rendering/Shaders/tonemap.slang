// Turns the HDR image into what the screen shows: a tone mapper (Gran Turismo 7's, or the Khronos PBR Neutral one) and the sRGB transfer function (the swapchain is UNORM, so the encoding
// is done here). The HDR image holds exposed values (the forward pass applied the camera's exposure): 1.0 is the luminance that saturates the sensor, and the GT7 tone mapper
// shows it at the SDR display's paper white.
//
// The GT7 part is a port of Polyphony Digital's gt7_tone_mapping.cpp (version 1.0, MIT licence, Copyright (c) 2025 Polyphony Digital Inc.): the notice is in Legal/THIRD_PARTY_NOTICES.md.
// Weft.Rendering/Gt7ToneMapping.cs is its twin on the CPU and the tests compare the two. The functions keep the original's names and order.
#include "common.slang"

static const uint GRADE_WHITE_BALANCE = 1;
static const uint GRADE_CONTRAST = 2;
static const uint GRADE_LIFT_GAIN = 4;
static const uint GRADE_GAMMA = 8;
static const uint GRADE_SATURATION = 16;
static const uint GRADE_VIGNETTE = 32;
static const uint GRADE_LUT = 64;
static const uint GRADE_GRAIN = 128;
static const uint GRADE_LINEAR_MASK = GRADE_WHITE_BALANCE | GRADE_CONTRAST | GRADE_LIFT_GAIN | GRADE_GAMMA | GRADE_SATURATION | GRADE_VIGNETTE;
static const uint GRADE_DISPLAY_MASK = GRADE_LUT | GRADE_GRAIN;

// Per-frame colour grading parameters (GpuTonemapGrading in GpuStructs.cs, 112 bytes: seven 16-byte rows).
struct TonemapGrading
{
    float4 whiteBalance0;   // xyz: row 0 of white balance matrix; w: contrast exponent
    float4 whiteBalance1;   // xyz: row 1 of white balance matrix; w: saturation factor (1 + saturation)
    float4 whiteBalance2;   // xyz: row 2 of white balance matrix; w: vignette strength
    float4 lift;            // xyz: lift (-1..1); w: vignette softness (0.01..1)
    float4 gain;            // xyz: 1 + gain; w: LUT fade (0..1)
    float4 invGamma;        // xyz: 1 / max(1 + gamma, 0.1); w: grain strength (0..1)
    uint4 lut;              // x: LUT bindless texture index; y: linear clamp sampler index; z: LUT size (16 or 32); w: frame index for grain
};

struct TonemapPush
{
    uint texture;
    uint sampler;
    uint tonemapper;    // 0: GT7, 1: Khronos PBR Neutral, 2: none (the debug views that show data write what the display gets)
    uint bloomTexture;
    uint bloomSampler;
    float bloomIntensity;
    uint gradeFlags;    // GRADE_* bits; 0 skips all grading and does not read grading
    uint pad0;
    TonemapGrading* grading;
};
[[vk::push_constant]] ConstantBuffer<TonemapPush> push PUSH_SLOT;

struct FullscreenOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
FullscreenOutput fullscreenVs(uint id : SV_VertexID)
{
    float2 uv = float2((id << 1) & 2, id & 2);
    FullscreenOutput output;
    output.position = clipPosition(float4(uv * 2.0 - 1.0, 0.0, 1.0));
    output.uv = uv;
    return output;
}

// ---- Khronos PBR Neutral ----------------------------------------------------------------------------------------------------------

float3 neutralTonemap(float3 color)
{
    const float startCompression = 0.8 - 0.04;
    const float desaturation = 0.15;

    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;

    float peak = max(color.r, max(color.g, color.b));
    if (peak < startCompression)
        return color;

    const float d = 1.0 - startCompression;
    float newPeak = 1.0 - d * d / (peak + d - startCompression);
    color *= newPeak / peak;

    float g = 1.0 - 1.0 / (desaturation * (peak - newPeak) + 1.0);
    return lerp(color, newPeak * float3(1.0, 1.0, 1.0), g);
}

// ---- Gran Turismo 7 tone mapping ---------------------------------------------------------------------------------------------------

// In the frame-buffer space of the operator 1.0 is REFERENCE_LUMINANCE cd/m2, and the SDR display's white (GRAN_TURISMO_SDR_PAPER_WHITE cd/m2) is 2.5.
static const float REFERENCE_LUMINANCE = 100.0;
static const float GRAN_TURISMO_SDR_PAPER_WHITE = 250.0;

// The curve's parameters for the SDR display, and the blend between the per-channel and the chroma-preserving result.
static const float GT7_CURVE_ALPHA = 0.25;
static const float GT7_CURVE_GRAY_POINT = 0.538;
static const float GT7_CURVE_LINEAR_SECTION = 0.444;
static const float GT7_CURVE_TOE_STRENGTH = 1.280;
static const float GT7_BLEND_RATIO = 0.6;
static const float GT7_FADE_START = 0.98;
static const float GT7_FADE_END = 1.16;

// Derived from the above for the SDR peak (250 cd/m2, 2.5 in frame-buffer units): the shoulder's constants, and the lightness I of ICtCp of a gray at the peak. The original computes them once on
// the CPU; here they are literals so that every pixel does not recompute them. (The last one is the single-precision value, as the original computes it; in double it is 0.6025592.)
static const float GT7_SDR_SHOULDER_A = 2.963333333;
static const float GT7_SDR_SHOULDER_B = -3.373351238;
static const float GT7_SDR_SHOULDER_C = -0.5395683453;
static const float GT7_SDR_PEAK_ICTCP = 0.602560759;

// 0 below edge0, 1 above edge1, a cubic smoothstep between. The value comes first, as in the original.
float gtSmoothStep(float x, float edge0, float edge1)
{
    if (x < edge0)
        return 0.0;
    if (x > edge1)
        return 1.0;

    float t = (x - edge0) / (edge1 - edge0);
    return t * t * (3.0 - 2.0 * t);
}

float gtChromaCurve(float x, float a, float b)
{
    return 1.0 - gtSmoothStep(x, a, b);
}

// SMPTE ST 2084 (PQ): a code value in 0..1 to a frame-buffer luminance value.
float eotfSt2084(float n)
{
    const float m1 = 0.1593017578125;       // (2610 / 4096) / 4
    const float m2 = 78.84375;              // (2523 / 4096) * 128
    const float c1 = 0.8359375;             // 3424 / 4096
    const float c2 = 18.8515625;            // (2413 / 4096) * 32
    const float c3 = 18.6875;               // (2392 / 4096) * 32
    const float pqC = 10000.0;              // the most luminance PQ can encode, in cd/m2

    n = clamp(n, 0.0, 1.0);
    float np = pow(n, 1.0 / m2);
    float l = max(np - c1, 0.0);
    l = l / (c2 - c3 * np);
    l = pow(l, 1.0 / m1);
    return l * pqC / REFERENCE_LUMINANCE;
}

// A frame-buffer luminance value to its PQ code value.
float inverseEotfSt2084(float v)
{
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    const float pqC = 10000.0;

    float y = v * REFERENCE_LUMINANCE / pqC;
    float ym = pow(y, m1);
    return exp2(m2 * (log2(c1 + c2 * ym) - log2(1.0 + c3 * ym)));
}

// Linear Rec.2020 to ICtCp (ITU-T T.302): x is the lightness I, y and z the chroma Ct and Cp.
float3 rgbToICtCp(float3 rgb)
{
    float l = (rgb.r * 1688.0 + rgb.g * 2146.0 + rgb.b * 262.0) / 4096.0;
    float m = (rgb.r * 683.0 + rgb.g * 2951.0 + rgb.b * 462.0) / 4096.0;
    float s = (rgb.r * 99.0 + rgb.g * 309.0 + rgb.b * 3688.0) / 4096.0;

    float lPQ = inverseEotfSt2084(l);
    float mPQ = inverseEotfSt2084(m);
    float sPQ = inverseEotfSt2084(s);

    return float3(
        (2048.0 * lPQ + 2048.0 * mPQ) / 4096.0,
        (6610.0 * lPQ - 13613.0 * mPQ + 7003.0 * sPQ) / 4096.0,
        (17933.0 * lPQ - 17390.0 * mPQ - 543.0 * sPQ) / 4096.0);
}

// ICtCp to linear Rec.2020, with negative channels clipped to 0.
float3 iCtCpToRgb(float3 ictCp)
{
    float l = ictCp.x + 0.00860904 * ictCp.y + 0.11103 * ictCp.z;
    float m = ictCp.x - 0.00860904 * ictCp.y - 0.11103 * ictCp.z;
    float s = ictCp.x + 0.560031 * ictCp.y - 0.320627 * ictCp.z;

    float lLin = eotfSt2084(l);
    float mLin = eotfSt2084(m);
    float sLin = eotfSt2084(s);

    return float3(
        max(3.43661 * lLin - 2.50645 * mLin + 0.0698454 * sLin, 0.0),
        max(-0.79133 * lLin + 1.9836 * mLin - 0.192271 * sLin, 0.0),
        max(-0.0259499 * lLin - 0.0989137 * mLin + 1.12486 * sLin, 0.0));
}

// The operator's curve for one channel, with the display's peak (a frame-buffer value): a power-law toe into a linear section, then an exponential shoulder that levels off above the peak.
float gtCurve(float x, float peak)
{
    if (x < 0.0)
        return 0.0;

    // The shoulder kA + kB * exp(x * kC) meets the linear section at LINEAR_SECTION * peak. Its constants are the original's initializeCurve for the SDR peak, written out as literals
    // (the tests check them against Gt7ToneMapping.cs): k = (LINEAR_SECTION - 1) / (ALPHA - 1), kA = peak * (LINEAR_SECTION + k), kB = -peak * k * exp(LINEAR_SECTION / k), kC = -1 / (k * peak).
    if (x >= GT7_CURVE_LINEAR_SECTION * peak)
        return GT7_SDR_SHOULDER_A + GT7_SDR_SHOULDER_B * exp(x * GT7_SDR_SHOULDER_C);

    float weightLinear = gtSmoothStep(x, 0.0, GT7_CURVE_GRAY_POINT);
    float weightToe = 1.0 - weightLinear;
    float toeMapped = GT7_CURVE_GRAY_POINT * pow(x / GT7_CURVE_GRAY_POINT, GT7_CURVE_TOE_STRENGTH);
    return weightToe * toeMapped + weightLinear * x;
}

// Input: linear Rec.2020 in frame-buffer units. Output: tone-mapped, in frame-buffer units up to the peak, divided by the paper white so that the display's white is 1.0 (the SDR mode of the original).
float3 gt7ToneMapSdr(float3 rgb)
{
    const float peak = GRAN_TURISMO_SDR_PAPER_WHITE / REFERENCE_LUMINANCE;
    const float sdrCorrectionFactor = 1.0 / peak;

    float3 ucs = rgbToICtCp(rgb);

    // Each channel through the curve: this "skews" the hue of saturated colors.
    float3 skewedRgb = float3(gtCurve(rgb.r, peak), gtCurve(rgb.g, peak), gtCurve(rgb.b, peak));
    float3 skewedUcs = rgbToICtCp(skewedRgb);

    // The input's chroma, faded out as its lightness nears the peak, on the curved lightness.
    float chromaScale = gtChromaCurve(ucs.x / GT7_SDR_PEAK_ICTCP, GT7_FADE_START, GT7_FADE_END);
    float3 scaledUcs = float3(skewedUcs.x, ucs.y * chromaScale, ucs.z * chromaScale);
    float3 scaledRgb = iCtCpToRgb(scaledUcs);

    float3 blended = (1.0 - GT7_BLEND_RATIO) * skewedRgb + GT7_BLEND_RATIO * scaledRgb;
    return sdrCorrectionFactor * min(blended, float3(peak, peak, peak));
}

// Linear Rec.709 (the renderer's working space) to linear Rec.2020, where the operator works. The rows are the matrix's; a color is a column.
float3 rec709ToRec2020(float3 c)
{
    return mul(float3x3(
        0.6274039, 0.3292830, 0.0433131,
        0.0690973, 0.9195404, 0.0113623,
        0.0163914, 0.0880133, 0.8955953), c);
}

float3 rec2020ToRec709(float3 c)
{
    return mul(float3x3(
         1.6604910, -0.5876411, -0.0728499,
        -0.1245505,  1.1328999, -0.0083494,
        -0.0181508, -0.1005789,  1.1187297), c);
}

// A channel the operator can take: NaN and negative are 0 (the original assumes valid input), and an infinity, which a half-float image holds above 65 504, is that largest value (an infinity
// would make NaN in the operator's ICtCp, and a NaN is undefined in SPIR-V's min and max).
float gtSanitize(float v)
{
    return isnan(v) ? 0.0 : clamp(v, 0.0, 65504.0);
}

// An exposed color of the HDR image to the linear Rec.709 color the sRGB transfer function encodes.
float3 gt7Display(float3 exposed)
{
    exposed = float3(gtSanitize(exposed.r), gtSanitize(exposed.g), gtSanitize(exposed.b));
    float3 mapped = gt7ToneMapSdr(rec709ToRec2020(exposed * (GRAN_TURISMO_SDR_PAPER_WHITE / REFERENCE_LUMINANCE)));
    return saturate(rec2020ToRec709(mapped));
}

float3 linearToSrgb(float3 c)
{
    float3 low = c * 12.92;
    float3 high = 1.055 * pow(c, float3(1.0 / 2.4, 1.0 / 2.4, 1.0 / 2.4)) - 0.055;
    return float3(c.r <= 0.0031308 ? low.r : high.r, c.g <= 0.0031308 ? low.g : high.g, c.b <= 0.0031308 ? low.b : high.b);
}

// ---- Colour grading (Weft.Rendering/ColorGradingMath.cs is the CPU twin) -----------------------------------------------------------

float safePow(float x, float exponent)
{
    return x > 0.0 ? pow(x, exponent) : 0.0;
}

float3 applyLinearGrading(float3 color, float2 uv, uint gradeFlags, TonemapGrading* grading)
{
    if ((gradeFlags & GRADE_WHITE_BALANCE) != 0)
    {
        color = max(float3(
            dot(grading->whiteBalance0.xyz, color),
            dot(grading->whiteBalance1.xyz, color),
            dot(grading->whiteBalance2.xyz, color)), float3(0.0, 0.0, 0.0));
    }

    if ((gradeFlags & GRADE_CONTRAST) != 0)
    {
        float exponent = grading->whiteBalance0.w;
        color = float3(
            safePow(color.r / 0.18, exponent),
            safePow(color.g / 0.18, exponent),
            safePow(color.b / 0.18, exponent)) * 0.18;
    }

    if ((gradeFlags & GRADE_LIFT_GAIN) != 0)
    {
        color = max(color * grading->gain.xyz + 0.18 * grading->lift.xyz, float3(0.0, 0.0, 0.0));
    }

    if ((gradeFlags & GRADE_GAMMA) != 0)
    {
        float3 invGamma = grading->invGamma.xyz;
        color = float3(safePow(color.r, invGamma.x), safePow(color.g, invGamma.y), safePow(color.b, invGamma.z));
    }

    if ((gradeFlags & GRADE_SATURATION) != 0)
    {
        float luma = dot(color, float3(0.2126, 0.7152, 0.0722));
        color = max(lerp(float3(luma, luma, luma), color, grading->whiteBalance1.w), float3(0.0, 0.0, 0.0));
    }

    if ((gradeFlags & GRADE_VIGNETTE) != 0)
    {
        float2 d = uv * 2.0 - 1.0;
        float r = length(d) * 0.70710678;
        float softness = grading->lift.w;
        float t = saturate((r - (1.0 - softness)) / max(softness, 1e-4));
        float mask = t * t * (3.0 - 2.0 * t);
        color *= 1.0 - grading->whiteBalance2.w * mask;
    }

    return float3(gtSanitize(color.r), gtSanitize(color.g), gtSanitize(color.b));
}

// Trilinear lookup into a 2D strip of N slices of N x N pixels (red right within a slice, green down, blue across slices).
float3 sampleLut(uint textureIndex, uint samplerIndex, uint size, float3 srgb)
{
    float3 c = saturate(srgb);
    float n = float(size);
    float maxIndex = n - 1.0;
    float blue = c.b * maxIndex;
    float slice0 = floor(blue);
    float slice1 = min(slice0 + 1.0, maxIndex);
    float fracB = blue - slice0;

    float rCoord = c.r * maxIndex + 0.5;
    float v = (c.g * maxIndex + 0.5) / n;
    float invWidth = 1.0 / (n * n);
    float u0 = (slice0 * n + rCoord) * invWidth;
    float u1 = (slice1 * n + rCoord) * invWidth;

    float3 sample0 = gTextures[textureIndex].SampleLevel(gSamplers[samplerIndex], float2(u0, v), 0).rgb;
    float3 sample1 = gTextures[textureIndex].SampleLevel(gSamplers[samplerIndex], float2(u1, v), 0).rgb;
    return lerp(sample0, sample1, fracB);
}

uint gradePcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// Zero-mean triangular noise in (-1, 1) from two independent hashes so average brightness does not shift.
float grainNoise(uint2 pixel, uint frameIndex)
{
    uint h0 = gradePcg(pixel.x + gradePcg(pixel.y + gradePcg(frameIndex * 2u + 1u)));
    uint h1 = gradePcg(h0 ^ 0x9E3779B9u);
    float u0 = float(h0 >> 8u) * (1.0 / 16777216.0);
    float u1 = float(h1 >> 8u) * (1.0 / 16777216.0);
    return u0 - u1;
}

float3 applyDisplayGrading(float3 srgb, uint2 pixel, uint gradeFlags, TonemapGrading* grading)
{
    if ((gradeFlags & GRADE_LUT) != 0)
    {
        float3 graded = sampleLut(grading->lut.x, grading->lut.y, grading->lut.z, srgb);
        srgb = lerp(graded, srgb, grading->gain.w);
    }

    if ((gradeFlags & GRADE_GRAIN) != 0)
    {
        float luma = dot(srgb, float3(0.2126, 0.7152, 0.0722));
        float highlightWeight = 1.0 - luma * luma;
        float shadowWeight = saturate(luma * 4.0);
        float amplitude = 0.12 * grading->invGamma.w * highlightWeight * shadowWeight;
        srgb = saturate(srgb + grainNoise(pixel, grading->lut.w) * amplitude);
    }

    return srgb;
}

[shader("fragment")]
float4 tonemapFs(FullscreenOutput input) : SV_Target
{
    float3 hdr = gTextures[push.texture].SampleLevel(gSamplers[push.sampler], input.uv, 0).rgb;
    hdr = float3(gtSanitize(hdr.r), gtSanitize(hdr.g), gtSanitize(hdr.b));     // for both tone mappers: an infinity or a NaN is not a color
    if (push.tonemapper == 2)
        return float4(saturate(hdr), 1.0);

    if (push.bloomTexture != 0 && push.bloomIntensity > 0.0)
    {
        float3 bloom = gTextures[push.bloomTexture].SampleLevel(gSamplers[push.bloomSampler], input.uv, 0).rgb;
        bloom = float3(gtSanitize(bloom.r), gtSanitize(bloom.g), gtSanitize(bloom.b));
        hdr += bloom * push.bloomIntensity;
        hdr = float3(gtSanitize(hdr.r), gtSanitize(hdr.g), gtSanitize(hdr.b));
    }

    if ((push.gradeFlags & GRADE_LINEAR_MASK) != 0)
    {
        hdr = applyLinearGrading(hdr, input.uv, push.gradeFlags, push.grading);
    }

    float3 display = push.tonemapper == 0 ? gt7Display(hdr) : saturate(neutralTonemap(hdr));
    float3 srgb = linearToSrgb(display);
    if ((push.gradeFlags & GRADE_DISPLAY_MASK) != 0)
    {
        srgb = applyDisplayGrading(srgb, uint2(input.position.xy), push.gradeFlags, push.grading);
    }

    return float4(srgb, 1.0);
}
