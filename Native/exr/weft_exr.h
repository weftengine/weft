/*
 * Our C API over OpenEXR's C core (ThirdParty/openexr): reads the pixels of OpenEXR files (.exr) from memory. A file has one part or more; a part has channels with names, such as R, G and B.
 *
 * Use: ex_open, look at the parts and their channels, ex_read for the three channels that are red, green and blue, ex_close.
 * The file is untrusted. Look at a part's size before ex_read: ex_open reads headers only. ex_read holds one block of the file at a time, and reads no part with more than 1 GiB of samples.
 * Errors: a code that is not zero; ex_error_text says what it means. An ExFile is used from one thread at a time.
 */
#ifndef WEFT_EXR_H
#define WEFT_EXR_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifndef WEFT_EXR_API
#if defined(_WIN32)
#define WEFT_EXR_API __declspec(dllexport)
#else
#define WEFT_EXR_API __attribute__((visibility("default")))
#endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

/** The code of a part with more than 1 GiB of samples: its channels, all of them, as the file stores them. The library's own codes are above zero. */
#define EX_ERROR_TOO_LARGE (-1)

/** An OpenEXR file that is open: its headers, and the bytes it was opened with, which the caller keeps. */
typedef struct ExFile ExFile;

/** How the pixels of a part are compressed; the numbers are the file format's. A file with a higher one does not open. */
typedef enum ExCompression
{
    EX_COMPRESSION_NONE = 0,
    EX_COMPRESSION_RLE = 1,
    EX_COMPRESSION_ZIPS = 2,
    EX_COMPRESSION_ZIP = 3,
    EX_COMPRESSION_PIZ = 4,
    EX_COMPRESSION_PXR24 = 5,
    EX_COMPRESSION_B44 = 6,
    EX_COMPRESSION_B44A = 7,
    EX_COMPRESSION_DWAA = 8,
    EX_COMPRESSION_DWAB = 9,
    EX_COMPRESSION_HTJ2K256 = 10,
    EX_COMPRESSION_HTJ2K32 = 11,
    /** High-throughput JPEG 2000 that loses a little. */
    EX_COMPRESSION_LJ2K = 12,
    EX_COMPRESSION_ZSTD = 13
} ExCompression;

/** A rectangle of pixels: its first column and row, and its size. The size is zero when the file's rectangle is empty or too large for a number of 32 bits. */
typedef struct ExWindow
{
    int32_t x;
    int32_t y;
    int32_t width;
    int32_t height;
} ExWindow;

typedef struct ExPart
{
    /** The pixels the part holds. */
    ExWindow data;
    /** The picture they are a piece of: it can be larger than the data (the rest is black) or smaller (the rest is not shown). */
    ExWindow display;
    ExCompression compression;
    int32_t channelCount;
    /** The part has a list of samples for each pixel and not one colour. Not read. */
    bool deep;
    /** The file says what its red, green, blue and white are; without that they are those of Rec. 709. */
    bool hasChromaticities;
    /** CIE x and y of red, green, blue and white. */
    float chromaticities[8];
} ExPart;

typedef struct ExChannel
{
    /** The name, UTF-8; it lives as long as the file is open. A dot separates a layer from a channel: `diffuse.R`. */
    const char* name;
    /** One value for this many columns, and rows: 1 is every pixel. */
    int32_t xSampling;
    int32_t ySampling;
} ExChannel;

/** Opens a file and reads its headers. `bytes` has to stay where it is until ex_close. Null when it is not a file this reads: `error` (when it is not null) gets the code. */
WEFT_EXR_API ExFile* ex_open(const uint8_t* bytes, size_t size, int32_t* error);

/** Closes a file; null is fine. */
WEFT_EXR_API void ex_close(ExFile* file);

/** How many parts the file has. */
WEFT_EXR_API int32_t ex_part_count(const ExFile* file);

/** Describes a part; false when there is no such part. */
WEFT_EXR_API bool ex_part(const ExFile* file, int32_t part, ExPart* out);

/** Describes a channel of a part; false when there is no such channel. */
WEFT_EXR_API bool ex_channel(const ExFile* file, int32_t part, int32_t channel, ExChannel* out);

/**
 * Reads three channels of a part (the same one three times for a grey picture) into `rgb`: three floats a pixel for the part's data window, the top row first. Half floats and whole numbers become floats.
 * `floats` is the room in `rgb`, at least 3 x width x height. Values are as the file has them: they can be negative, infinite or not a number. Zero when it worked.
 */
WEFT_EXR_API int32_t ex_read(ExFile* file, int32_t part, int32_t red, int32_t green, int32_t blue, float* rgb, size_t floats);

/** What a code means, in English. Never null. */
WEFT_EXR_API const char* ex_error_text(int32_t error);

#ifdef __cplusplus
}
#endif

#endif
