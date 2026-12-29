# OpenEXR pictures

Read by `OpenExrTests`. Written with OpenEXR 3.5.5 (its Python module, and `exrmaketiled -m -t 16 16 -z piz` for `tiled-mipmap.exr`), so that the reader is tested against files of the reference library and not against its own writer.

Unless its name says otherwise, a picture is 64 x 32 half floats with ZIP compression. The pixel at column `x` and row `y` is red `1 + x / 16`, green `1 + y / 8`, and blue `0.5` or `20` in squares of 8 x 8 pixels.

| File | What it has |
| --- | --- |
| `none`, `rle`, `zips`, `zip`, `piz`, `pxr24`, `b44`, `b44a` | that compression |
| `dwaa`, `dwab`, `htj2k32`, `htj2k256`, `zstd` | a compression that is refused |
| `float`, `uint` | 32-bit floats; whole numbers (the values cut to those) |
| `tiled-mipmap` | tiles of 16 x 16 and smaller levels |
| `rows-from-below` | the last rows first in the file |
| `alpha-and-depth` | `A` and `Z` too |
| `layers` | `sky.R`, `sky.G`, `sky.B`, and `aov.G`, `aov.R` without a blue |
| `parts` | a part with a depth, then one with the colours |
| `piece` | the pixels are at (10, -4) of a picture of 80 x 40 |
| `grey` | `Y` only |
| `aces` | the primaries of ACES 2065-1: the left half is (0.5, 0.25, 0.125), the right half 0.5 |
| `no-colours` | chromaticities that are all zero |
| `not-numbers` | red in four columns of 16: not a number, -3, infinite, 2 |
| `vectors`, `deep` | `X`, `Y` and `Z`; deep pixels: both are refused |
