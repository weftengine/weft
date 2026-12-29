#include "weft_exr.h"

#include <stdlib.h>
#include <string.h>

#include "openexr.h"

/* The most a part may hold, all its channels as the file stores them: a small file can say and unpack to far more. */
#define MAX_SAMPLE_BYTES ((uint64_t)1 << 30)

struct ExFile
{
    exr_context_t context;
    const uint8_t* bytes;
    uint64_t size;
};

static int64_t query_size(exr_const_context_t context, void* user)
{
    (void)context;
    return (int64_t)((const ExFile*)user)->size;
}

static int64_t read_bytes(exr_const_context_t context, void* user, void* buffer, uint64_t size, uint64_t offset, exr_stream_error_func_ptr_t error)
{
    (void)context;
    (void)error;
    const ExFile* file = (const ExFile*)user;
    if (offset >= file->size)
    {
        return 0;
    }

    uint64_t left = file->size - offset;
    uint64_t take = size < left ? size : left;
    memcpy(buffer, file->bytes + offset, (size_t)take);
    return (int64_t)take;
}

/* The library prints to stderr unless it is given this; the caller gets the code. */
static void ignore_error(exr_const_context_t context, exr_result_t code, const char* message)
{
    (void)context;
    (void)code;
    (void)message;
}

ExFile* ex_open(const uint8_t* bytes, size_t size, int32_t* error)
{
    ExFile* file = bytes ? (ExFile*)calloc(1, sizeof(ExFile)) : NULL;
    exr_result_t result = !bytes ? EXR_ERR_INVALID_ARGUMENT : !file ? EXR_ERR_OUT_OF_MEMORY : EXR_ERR_SUCCESS;
    if (result == EXR_ERR_SUCCESS)
    {
        file->bytes = bytes;
        file->size = size;
        exr_context_initializer_t with = EXR_DEFAULT_CONTEXT_INITIALIZER;
        with.user_data = file;
        with.read_fn = read_bytes;
        with.size_fn = query_size;
        with.error_handler_fn = ignore_error;
        /* A file that was not written to its end is damaged: its blocks are not searched for. */
        with.flags = EXR_CONTEXT_FLAG_SILENT_HEADER_PARSE | EXR_CONTEXT_FLAG_DISABLE_CHUNK_RECONSTRUCTION;
        result = exr_start_read(&file->context, "memory", &with);
    }

    if (error)
    {
        *error = (int32_t)result;
    }

    if (result != EXR_ERR_SUCCESS)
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

    if (file->context)
    {
        exr_finish(&file->context);
    }

    free(file);
}

int32_t ex_part_count(const ExFile* file)
{
    int count = 0;
    return file && exr_get_count(file->context, &count) == EXR_ERR_SUCCESS ? count : 0;
}

static ExWindow window_of(exr_attr_box2i_t box)
{
    ExWindow window = { box.min.x, box.min.y, 0, 0 };
    int64_t width = (int64_t)box.max.x - box.min.x + 1;
    int64_t height = (int64_t)box.max.y - box.min.y + 1;
    if (width > 0 && height > 0 && width <= INT32_MAX && height <= INT32_MAX)
    {
        window.width = (int32_t)width;
        window.height = (int32_t)height;
    }

    return window;
}

static const exr_attr_chlist_t* channels_of(const ExFile* file, int32_t part)
{
    const exr_attr_chlist_t* channels = NULL;
    return file && part >= 0 && part < ex_part_count(file) && exr_get_channels(file->context, part, &channels) == EXR_ERR_SUCCESS ? channels : NULL;
}

bool ex_part(const ExFile* file, int32_t part, ExPart* out)
{
    const exr_attr_chlist_t* channels = channels_of(file, part);
    if (!channels || !out)
    {
        return false;
    }

    exr_attr_box2i_t data;
    exr_attr_box2i_t display;
    exr_compression_t compression;
    exr_storage_t storage;
    if (exr_get_data_window(file->context, part, &data) != EXR_ERR_SUCCESS || exr_get_display_window(file->context, part, &display) != EXR_ERR_SUCCESS
        || exr_get_compression(file->context, part, &compression) != EXR_ERR_SUCCESS || exr_get_storage(file->context, part, &storage) != EXR_ERR_SUCCESS)
    {
        return false;
    }

    memset(out, 0, sizeof(*out));
    out->data = window_of(data);
    out->display = window_of(display);
    out->compression = (ExCompression)compression;
    out->channelCount = channels->num_channels;
    out->deep = storage == EXR_STORAGE_DEEP_SCANLINE || storage == EXR_STORAGE_DEEP_TILED;

    exr_attr_chromaticities_t colours;
    if (exr_attr_get_chromaticities(file->context, part, "chromaticities", &colours) == EXR_ERR_SUCCESS)
    {
        const float values[8] = { colours.red_x, colours.red_y, colours.green_x, colours.green_y, colours.blue_x, colours.blue_y, colours.white_x, colours.white_y };
        memcpy(out->chromaticities, values, sizeof(values));
        out->hasChromaticities = true;
    }

    return true;
}

bool ex_channel(const ExFile* file, int32_t part, int32_t channel, ExChannel* out)
{
    const exr_attr_chlist_t* channels = channels_of(file, part);
    if (!channels || !out || channel < 0 || channel >= channels->num_channels)
    {
        return false;
    }

    out->name = channels->entries[channel].name.str;
    out->xSampling = channels->entries[channel].x_sampling;
    out->ySampling = channels->entries[channel].y_sampling;
    return true;
}

/* Where the blocks of a part are read into: three floats a pixel, the data window's rows one after the other. */
typedef struct Target
{
    float* rgb;
    ExWindow window;
    int32_t wanted[3];
} Target;

/* Unpacks one block, whose first pixel is `column` and `row` of the data window. */
static exr_result_t read_block(ExFile* file, int32_t part, const exr_chunk_info_t* block, int64_t column, int64_t row, const Target* target, exr_decode_pipeline_t* decoder, bool* ready)
{
    if (column < 0 || row < 0 || block->width < 0 || block->height < 0 || column + block->width > target->window.width || row + block->height > target->window.height)
    {
        return EXR_ERR_BAD_CHUNK_LEADER;
    }

    bool first = !*ready;
    exr_result_t result = first ? exr_decoding_initialize(file->context, part, block, decoder) : exr_decoding_update(file->context, part, block, decoder);
    if (result != EXR_ERR_SUCCESS)
    {
        return result;
    }

    *ready = true;
    float* corner = target->rgb + (((size_t)row * (size_t)target->window.width) + (size_t)column) * 3;
    for (int c = 0; c < decoder->channel_count; c++)
    {
        /* A channel that is not wanted is skipped; one that is wanted twice (grey) is read once. */
        exr_coding_channel_info_t* channel = &decoder->channels[c];
        channel->decode_to_ptr = NULL;
        for (int i = 2; i >= 0; i--)
        {
            if (target->wanted[i] == c)
            {
                channel->decode_to_ptr = (uint8_t*)(corner + i);
            }
        }

        channel->user_data_type = (uint16_t)EXR_PIXEL_FLOAT;
        channel->user_bytes_per_element = (int16_t)sizeof(float);
        channel->user_pixel_stride = (int32_t)(3 * sizeof(float));
        channel->user_line_stride = target->window.width * (int32_t)(3 * sizeof(float));
    }

    if (first)
    {
        result = exr_decoding_choose_default_routines(file->context, part, decoder);
    }

    return result == EXR_ERR_SUCCESS ? exr_decoding_run(file->context, part, decoder) : result;
}

static exr_result_t read_tiles(ExFile* file, int32_t part, const Target* target, exr_decode_pipeline_t* decoder, bool* ready)
{
    int32_t width = 0;
    int32_t height = 0;
    int32_t across = 0;
    int32_t down = 0;
    exr_result_t result = exr_get_tile_sizes(file->context, part, 0, 0, &width, &height);
    if (result == EXR_ERR_SUCCESS)
    {
        result = exr_get_tile_counts(file->context, part, 0, 0, &across, &down);
    }

    for (int32_t y = 0; y < down && result == EXR_ERR_SUCCESS; y++)
    {
        for (int32_t x = 0; x < across && result == EXR_ERR_SUCCESS; x++)
        {
            exr_chunk_info_t block;
            result = exr_read_tile_chunk_info(file->context, part, x, y, 0, 0, &block);
            if (result == EXR_ERR_SUCCESS)
            {
                result = read_block(file, part, &block, (int64_t)x * width, (int64_t)y * height, target, decoder, ready);
            }
        }
    }

    return result;
}

static exr_result_t read_rows(ExFile* file, int32_t part, const Target* target, exr_decode_pipeline_t* decoder, bool* ready)
{
    int32_t rows = 0;
    exr_result_t result = exr_get_scanlines_per_chunk(file->context, part, &rows);
    if (result == EXR_ERR_SUCCESS && rows < 1)
    {
        result = EXR_ERR_BAD_CHUNK_LEADER;
    }

    for (int64_t row = 0; row < target->window.height && result == EXR_ERR_SUCCESS; row += rows)
    {
        exr_chunk_info_t block;
        result = exr_read_scanline_chunk_info(file->context, part, (int)(target->window.y + row), &block);
        if (result == EXR_ERR_SUCCESS)
        {
            result = read_block(file, part, &block, 0, (int64_t)block.start_y - target->window.y, target, decoder, ready);
        }
    }

    return result;
}

int32_t ex_read(ExFile* file, int32_t part, int32_t red, int32_t green, int32_t blue, float* rgb, size_t floats)
{
    const exr_attr_chlist_t* channels = channels_of(file, part);
    ExPart about;
    if (!channels || !rgb || !ex_part(file, part, &about))
    {
        return EXR_ERR_INVALID_ARGUMENT;
    }

    if (about.deep)
    {
        return EXR_ERR_FEATURE_NOT_IMPLEMENTED;
    }

    Target target = { rgb, about.data, { red, green, blue } };
    uint64_t pixels = (uint64_t)target.window.width * (uint64_t)target.window.height;
    if (pixels == 0 || pixels > floats / 3)
    {
        return EXR_ERR_INVALID_ARGUMENT;
    }

    for (int i = 0; i < 3; i++)
    {
        if (target.wanted[i] < 0 || target.wanted[i] >= channels->num_channels)
        {
            return EXR_ERR_INVALID_ARGUMENT;
        }

        if (channels->entries[target.wanted[i]].x_sampling != 1 || channels->entries[target.wanted[i]].y_sampling != 1)
        {
            return EXR_ERR_FEATURE_NOT_IMPLEMENTED;
        }
    }

    uint64_t stored = 0;
    for (int c = 0; c < channels->num_channels; c++)
    {
        const exr_attr_chlist_entry_t* channel = &channels->entries[c];
        if (channel->x_sampling < 1 || channel->y_sampling < 1)
        {
            return EXR_ERR_INVALID_ATTR;
        }

        uint64_t samples = ((uint64_t)target.window.width / (uint64_t)channel->x_sampling) * ((uint64_t)target.window.height / (uint64_t)channel->y_sampling);
        if (samples > MAX_SAMPLE_BYTES)
        {
            return EX_ERROR_TOO_LARGE;
        }

        stored += samples * (channel->pixel_type == EXR_PIXEL_HALF ? 2u : 4u);
        if (stored > MAX_SAMPLE_BYTES)
        {
            return EX_ERROR_TOO_LARGE;
        }
    }

    /* A row of the target has to fit the library's 32-bit line stride. */
    if (target.window.width > INT32_MAX / (int32_t)(3 * sizeof(float)))
    {
        return EX_ERROR_TOO_LARGE;
    }

    exr_storage_t storage;
    exr_result_t result = exr_get_storage(file->context, part, &storage);
    exr_decode_pipeline_t decoder = EXR_DECODE_PIPELINE_INITIALIZER;
    bool ready = false;
    if (result == EXR_ERR_SUCCESS)
    {
        result = storage == EXR_STORAGE_TILED ? read_tiles(file, part, &target, &decoder, &ready) : read_rows(file, part, &target, &decoder, &ready);
    }

    if (ready)
    {
        exr_decoding_destroy(file->context, &decoder);
    }

    if (result == EXR_ERR_SUCCESS)
    {
        for (int i = 1; i < 3; i++)
        {
            int from = target.wanted[0] == target.wanted[i] ? 0 : target.wanted[1] == target.wanted[i] ? 1 : i;
            for (uint64_t p = 0; from != i && p < pixels; p++)
            {
                rgb[p * 3 + i] = rgb[p * 3 + from];
            }
        }
    }

    return (int32_t)result;
}

const char* ex_error_text(int32_t error)
{
    if (error == EX_ERROR_TOO_LARGE)
    {
        return "more than 1 GiB";
    }

    const char* text = exr_get_default_error_message((exr_result_t)error);
    return text ? text : "unknown error";
}
