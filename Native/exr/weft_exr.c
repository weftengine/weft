#include "weft_exr.h"

#include <stdlib.h>
#include <string.h>

#include "exr.h"

struct ExFile
{
    exr_context* context;
    exr_reader* reader;
};

static ExWindow window_of(exr_box2i box)
{
    ExWindow window = { box.min_x, box.min_y, 0, 0 };
    int64_t width = (int64_t)box.max_x - box.min_x + 1;
    int64_t height = (int64_t)box.max_y - box.min_y + 1;
    if (width > 0 && height > 0 && width <= INT32_MAX && height <= INT32_MAX)
    {
        window.width = (int32_t)width;
        window.height = (int32_t)height;
    }

    return window;
}

static const exr_header* header_of(const ExFile* file, int32_t part)
{
    return file && part >= 0 && part < exr_reader_num_parts(file->reader) ? exr_reader_part_header(file->reader, part) : NULL;
}

ExFile* ex_open(const uint8_t* bytes, size_t size, int32_t* error)
{
    exr_result result = EXR_ERROR_INVALID_ARGUMENT;
    ExFile* file = NULL;
    if (bytes)
    {
        file = (ExFile*)calloc(1, sizeof(ExFile));
        result = file ? EXR_SUCCESS : EXR_ERROR_OUT_OF_MEMORY;
    }

    if (result == EXR_SUCCESS)
    {
        file->context = exr_context_create(NULL, &result);
    }

    if (result == EXR_SUCCESS)
    {
        result = exr_reader_open_memory_ctx(file->context, bytes, size, NULL, &file->reader);
    }

    if (result == EXR_SUCCESS)
    {
        result = exr_reader_parse_header(file->reader);
    }

    if (error)
    {
        *error = (int32_t)result;
    }

    if (result != EXR_SUCCESS)
    {
        ex_close(file);
        return NULL;
    }

    return file;
}

void ex_close(ExFile* file)
{
    if (!file)
    {
        return;
    }

    if (file->reader)
    {
        exr_reader_close(file->reader);
    }

    if (file->context)
    {
        exr_context_destroy(file->context);
    }

    free(file);
}

int32_t ex_part_count(const ExFile* file)
{
    return file ? exr_reader_num_parts(file->reader) : 0;
}

bool ex_part(const ExFile* file, int32_t part, ExPart* out)
{
    const exr_header* header = header_of(file, part);
    if (!header || !out)
    {
        return false;
    }

    memset(out, 0, sizeof(*out));
    out->data = window_of(header->data_window);
    out->display = window_of(header->display_window);
    out->compression = (ExCompression)header->compression;
    out->channelCount = header->num_channels;
    out->deep = header->part_type == EXR_PART_DEEP_SCANLINE || header->part_type == EXR_PART_DEEP_TILED;
    out->hasChromaticities = header->has_chromaticities != 0;
    memcpy(out->chromaticities, header->chromaticities, sizeof(out->chromaticities));
    return true;
}

bool ex_channel(const ExFile* file, int32_t part, int32_t channel, ExChannel* out)
{
    const exr_header* header = header_of(file, part);
    if (!header || !out || channel < 0 || channel >= header->num_channels)
    {
        return false;
    }

    out->name = header->channels[channel].name;
    out->xSampling = header->channels[channel].x_sampling;
    out->ySampling = header->channels[channel].y_sampling;
    return true;
}

/* A half float as a float: the exponent moves from a bias of 15 to one of 127; a subnormal is scaled into place. */
static float from_half(uint16_t half)
{
    uint32_t sign = (uint32_t)(half & 0x8000u) << 16;
    uint32_t rest = half & 0x7fffu;
    union
    {
        uint32_t bits;
        float value;
    } result;
    if (rest >= 0x7c00u)
    {
        result.bits = sign | 0x7f800000u | ((rest & 0x3ffu) << 13);
    }
    else if (rest >= 0x400u)
    {
        result.bits = sign | ((rest << 13) + 0x38000000u);
    }
    else
    {
        result.value = (float)rest * (1.0f / 16777216.0f); /* 2^-24 */
        result.bits |= sign;
    }

    return result.value;
}

int32_t ex_read(ExFile* file, int32_t part, int32_t red, int32_t green, int32_t blue, float* rgb, size_t floats)
{
    const exr_header* header = header_of(file, part);
    const int32_t wanted[3] = { red, green, blue };
    if (!header || !rgb)
    {
        return EXR_ERROR_INVALID_ARGUMENT;
    }

    if (header->part_type == EXR_PART_DEEP_SCANLINE || header->part_type == EXR_PART_DEEP_TILED)
    {
        return EXR_ERROR_UNSUPPORTED;
    }

    ExWindow window = window_of(header->data_window);
    uint64_t pixels = (uint64_t)window.width * (uint64_t)window.height;
    if (pixels == 0 || pixels > floats / 3)
    {
        return EXR_ERROR_INVALID_ARGUMENT;
    }

    for (int i = 0; i < 3; i++)
    {
        if (wanted[i] < 0 || wanted[i] >= header->num_channels)
        {
            return EXR_ERROR_INVALID_ARGUMENT;
        }

        if (header->channels[wanted[i]].x_sampling != 1 || header->channels[wanted[i]].y_sampling != 1)
        {
            return EXR_ERROR_UNSUPPORTED;
        }
    }

    exr_part read;
    memset(&read, 0, sizeof(read));
    exr_result result = exr_reader_read_part(file->reader, part, &read);
    if (result != EXR_SUCCESS)
    {
        return (int32_t)result;
    }

    if (read.width != window.width || read.height != window.height || read.header.num_channels != header->num_channels || !read.images)
    {
        result = EXR_ERROR_CORRUPT;
    }

    for (int i = 0; i < 3 && result == EXR_SUCCESS; i++)
    {
        const void* from = read.images[wanted[i]];
        float* to = rgb + i;
        if (!from)
        {
            result = EXR_ERROR_CORRUPT;
            break;
        }

        switch (read.header.channels[wanted[i]].pixel_type)
        {
            case EXR_PIXEL_HALF:
                for (uint64_t p = 0; p < pixels; p++)
                {
                    to[p * 3] = from_half(((const uint16_t*)from)[p]);
                }

                break;
            case EXR_PIXEL_FLOAT:
                for (uint64_t p = 0; p < pixels; p++)
                {
                    to[p * 3] = ((const float*)from)[p];
                }

                break;
            case EXR_PIXEL_UINT:
                for (uint64_t p = 0; p < pixels; p++)
                {
                    to[p * 3] = (float)((const uint32_t*)from)[p];
                }

                break;
            default:
                result = EXR_ERROR_CORRUPT;
                break;
        }
    }

    exr_part_free(NULL, &read);
    return (int32_t)result;
}

const char* ex_error_text(int32_t error)
{
    const char* text = exr_result_string((exr_result)error);
    return text ? text : "unknown error";
}
