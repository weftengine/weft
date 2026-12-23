# Import pipeline

`AssetImporter` ([asset import](../../manual/assets/import.md) is what a game maker sees) turns each source into an artifact with the importer that takes its extension. Most importers are one function from bytes to bytes. A model is not:
its textures are most of the work, and they are imported by jobs.

## A model's textures are jobs

`ModelImporter` reads the glTF with `ContentOptions.DeferTextures`: the loader makes the meshes and the materials and leaves each image undecoded, as a `DeferredTexture` (name, colour space, sampler and a function that reads
the file of the image) in `ModelData.DeferredTextures`, with an empty `TextureData` in `ModelData.Textures` so that the materials' indices still mean something. The importer then runs one **texture job** for each:

1. **Read** the image file (on the thread that dispatches, so that two files are never read at once) and work out from its header what the job will need.
2. **Decode** with stb_image into native memory, make it fit `maxSize` (`ImageDecoder.Downscale`, an area filter that averages sRGB in linear light) straight into a `PixelPyramid`, free the decoder's picture, and build the mip levels into the same block.
3. **Encode** the pyramid with libktx's UASTC encoder (`BasisEncoder`), rewrap the KTX 2 output as a `.wtex` (`WtexFile.FromKtx2`), and free the pyramid.

A `PixelPyramid` is the levels of a texture in one block of native memory (`NativeMemory`), so that a 4K picture (64 MB, a third more with its mips) is never a managed array: nothing waits for the garbage collector, and the memory
a job holds is the memory it says it holds. The image file itself is a managed array (the virtual file system reads files that way); the job forces a collection once it has dropped it, so that its block of the large object heap
does not stay for the next collection.

## Bounded parallelism and a memory budget

`ImportJobs` runs the jobs. It takes an `ImportParallelism`: how many jobs run at once (the default is one less than the processors) and how many bytes they may **hold together** (1 GiB by default). Each job says what it needs
before it starts and may say it needs less later (`ImportJobs.Lease.Shrink`):

| Stage | What the job holds | Estimated as |
| --- | --- | --- |
| Decoding | the file, the decoder's picture, the pyramid | `file + width x height x 4 + the pyramid` |
| Encoding | the pyramid, libktx's copy of it, the encoder's data for every block | 8 times the pyramid (measured on 2048 x 2048 colour textures: about 180 MB) |

Jobs start in the order of the model, and a job waits (on the dispatching thread, not on a worker) until the budget has room, so a texture that needs more than the whole budget runs alone and no job starves. With 4K images and the
default budget about five jobs are in flight; `WEFT_IMPORT_JOBS` and `WEFT_IMPORT_MEMORY` (see `ImportParallelism.Default`) change the limits for a machine. When a job throws, no job starts after it, the others are waited for, and the
exception of the job with the lowest number is the import's failure (so the message does not depend on timing).

glibc's allocator keeps freed blocks of the sizes involved (4 to 64 MB, from a dozen threads) in its heaps and counts them in the size of the process: a model import measured 2.8 GB of resident memory against a 1 GiB budget.
`NativeHeap.ReturnBigBlocks` (Linux only, called once by `ImportJobs`) sets `M_MMAP_THRESHOLD` so that big blocks are mapped and unmapped, which gave 1.6 GB; where there is no glibc it does nothing.

## What does not depend on the schedule

The files are the same bytes with one job and with sixteen, with a big budget and a tiny one, on any machine. What makes it so:

- A job's result goes to the place of its texture (`files[i]`), and the sub-asset list is built in the order of the model afterwards. Nothing is appended in the order jobs finish.
- **Without RDO the encoder's bytes do not depend on the number of threads.** Measured with libktx 4.4.2 on a 512 x 256 and a 2048 x 2048 colour texture, 1, 2, 3, 4, 8 and 16 threads all make the same file, so a job is given
  `max(1, processors / jobs)` threads (`BasisEncoder.MinimumThreadsFor`). With RDO (`rdo="true"`) the rate-distortion pass splits the blocks between the threads: a UASTC texture then had other bytes when the encoder ran on one, two or
  three threads, and on Linux the same bytes on four, eight, sixteen and 28; on Windows, sixteen threads sometimes made other bytes than four. The importer therefore gives each RDO job exactly four threads
  (`BasisEncoder.MinimumThreads`), whatever the machine has, so an RDO texture is the same bytes everywhere (textures imported with RDO before this rule, which ran on more threads, may differ from a new import by
  those bytes, not in quality). A normal map never uses RDO, so it takes the one-thread minimum.
- The import key is made from the hashes of the files the jobs read: `ImportContext.ReadFile` hashes what it returns (any thread, under a lock for the list) and the key uses those hashes instead of reading every file again, so it is
  the hash of what was encoded, not of what is on disk a minute later, and a 2 GB model is not read twice.
- `ImportContext.Depend` and `ReadFile` are safe to call from any thread; an importer that runs jobs may use them from its jobs.

`Tests/Weft.Content.Tests/ParallelImportTests.cs` imports the same model with one job and with eight and compares every file, with a budget of one byte (each job alone), and against `ImageDecoder.Decode` + `BasisEncoder.Encode`.

## Progress

`AssetImporter.Progress` is called, from any thread, with a short line (`texture 12/72: floor.png`) each time a job is done (`ImportContext.Report`). The editor's import job shows it after the asset's name in the status line
(`Importing res://models/sponza.gltf (texture 12/72: floor.png)`), and `Weft.Runtime --import` prints it.

## Where the time goes

Sponza (72 textures of 4096 x 4096, `maxSize="2048"`), Release, Linux, 28 threads, with other builds and tests running on the machine (the numbers are noisy: the load average was 8 to 35; the phase rows are from a run with timers in the code, 227 s and 1632 MB, and the files of every run were the same bytes as the one-at-a-time import). A second `--import` with nothing changed takes 1.3 s.

| Phase | One at a time (seconds) | Parallel (seconds, summed over jobs) |
| --- | --- | --- |
| glTF parse, meshes, meshopt | 1.6 | 0.7 |
| PNG decode (stb_image, 4096 x 4096) | 13.7 | 17.4 |
| Make it fit 2048 (area filter) | 10.4 | 13.5 |
| Mip chain | 1.8 | 2.6 |
| Hand the levels to libktx | 0.3 | 0.3 |
| UASTC encode (level 2, with RDO, as it was made then) | 510.6 | 992.4 (5 to 6 jobs, 4 threads each) |
| zstd 18 over the levels | 56.3 | 45.9 |
| Import key (hash of 2 GB of PNGs) | 1.1 | 0 (done by the jobs) |
| Write the files | 0.5 | 0.5 |
| **Wall time** | **608** | **219** |
| **Peak resident memory** | **4527 MB** | **1612 MB** |

### RDO is off by default

The table was measured with RDO, which was on for every colour texture then. It is most of the encoder's time (measured on one 2048 x 2048 colour texture, 4 threads: 8.1 s with RDO, 2.1 s without), and the files it makes are only a little smaller, so
`rdo` is a setting of the asset and of the game's `<ImportDefaults>` and is off unless it says `true` (`ImportSettings.Rdo`, `GameManifest.ImportRdo`; the key of an asset that takes the game's default has a `game rdo` line when the game turns it on, like `game maxSize`).
Sponza again, the same files with `maxSize="2048"` (Release build, 28 threads, a machine busy with other work: the load average was 8 to 40, so the wall times mean little and the CPU time is the number to read), imported once with the default and once with `<ImportDefaults rdo="true"/>`:

| | RDO off (default) | RDO on |
| --- | --- | --- |
| CPU time (user + system) | 1956 s | 4677 s |
| Wall time (noisy) | 415 s | 354 s |
| Peak resident memory | 1607 MB | 1616 MB |
| The 74 `.wtex` files | 361.5 MB | 349.9 MB (3.2% smaller) |

Four colour textures of Sponza, decoded back from the files and compared with the 2048 x 2048 picture they were made from (RGB, mip 0): with RDO off the PSNR is 47.4, 48.2, 50.1 and 58.0 dB, with RDO on 46.9, 45.8, 48.1 and 49.2 dB, and the files of the RDO ones are
1.1% to 12% smaller. Both are far above what is visible; RDO trades a little of the quality for the size, and without it the encoder gives the quality of its level. `BasisEncoder.Settings` and the importers' fingerprints changed with this, so the textures
imported before it (all with RDO) are imported again once.
