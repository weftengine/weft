# Import pipeline

`AssetImporter` ([Asset import](../../manual/assets/import.md)) turns source files into artifacts by extension. Most importers are single-function byte transforms; `ModelImporter` parallelizes texture decode and encode across worker jobs.

## Texture import jobs

`ModelImporter` parses models (glTF; FBX, OBJ and COLLADA [through it](loading.md#fbx-obj-and-collada)) with `ContentOptions.DeferTextures`, placing undecoded images in `ModelData.DeferredTextures` (keeping empty `ModelData.Textures` slots to preserve material indices) and running one **texture job** per image:

1. **Read** bytes on the dispatch thread (serialized disk I/O) and estimate memory from the image header.
2. **Decode** via `stb_image` into native memory, downscale to `maxSize` (`ImageDecoder.Downscale`, linear-light area filter) into a `PixelPyramid`, free the decoded buffer, and generate mips in place.
3. **Encode** with `libktx` UASTC (`BasisEncoder`), wrap as `.wtex` (`WtexFile.FromKtx2`), and free the pyramid.

`PixelPyramid` packs all mip levels into one `NativeMemory` block (avoiding managed LOH pressure for e.g. 64 MB 4K images and matching budget accounting). Each job triggers GC after dropping the managed VFS file buffer.

## Parallelism and memory budget

`ImportJobs` runs under `ImportParallelism`: concurrency defaults to `processors - 1` (`WEFT_IMPORT_JOBS`) and shared memory to 1 GiB (`WEFT_IMPORT_MEMORY`). Jobs reserve peak demand upfront and release excess via `ImportJobs.Lease.Shrink`:

| Stage | Held memory | Estimate |
| --- | --- | --- |
| **Decoding** | Source file, decoded image, pyramid | `file + width * height * 4 + pyramid` |
| **Encoding** | Pyramid, libktx copy, per-block state | `8 * pyramid` (~180 MB for 2048²) |

- **Scheduling & errors:** FIFO dispatch waiting prevents starvation (an oversized texture runs alone; ~5 jobs run concurrently for 4K at default budget). On failure, new jobs stop starting, in-flight jobs finish, and the lowest-index exception is rethrown.
- **Linux glibc RSS:** `NativeHeap.ReturnBigBlocks` sets `M_MMAP_THRESHOLD` so freed 4–64 MB blocks unmap immediately, dropping Sponza RSS from 2.8 GB to 1.6 GB (no-op without glibc).

## Interrupted runs

A run writes the index (`imported/index.xml`) every five seconds, after the asset it is at, and when it is stopped by an error; a run that is killed goes on from there the next time.

## Determinism

Output bytes are identical across concurrency levels, budgets, and machines:

- **Fixed ordering:** Results write to `files[i]` and sub-assets assemble in model order.
- **Encoder threads:** Without RDO, `libktx` 4.4.2 produces identical bytes for 1–16 threads, so jobs get `max(1, processors / jobs)` threads (`BasisEncoder.MinimumThreadsFor`). With RDO (`rdo="true"`), block splits vary by thread count, so jobs use exactly 4 threads (`BasisEncoder.MinimumThreads`). Normal maps never use RDO.
- **Hashing:** Thread-safe `ImportContext.ReadFile` (and `ImportContext.Depend`) hashes bytes during read so the import key matches exact encoded inputs without re-reading multi-GB models.

**Tests:** `Tests/Weft.Content.Tests/ParallelImportTests.cs` verifies bit-identical output across 1 vs 8 jobs, a 1-byte budget, and direct `ImageDecoder.Decode` + `BasisEncoder.Encode`.

## Progress

`AssetImporter.Progress` fires from any thread via `ImportContext.Report` (e.g. `texture 12/72: floor.png`) for the editor status bar and `Weft.Runtime --import`.

## Benchmarks and RDO default

Sponza (72 × 4096² PNGs, `maxSize="2048"`, Release, Linux, 28 threads under load; unchanged re-import: 1.3 s):

| Phase | Serial | Parallel (summed jobs) |
| --- | --- | --- |
| glTF parse, meshes, meshopt | 1.6 s | 0.7 s |
| PNG decode (4096²) + downscale 2048 + mips | 25.9 s | 33.5 s |
| libktx upload + UASTC encode (L2, RDO) + zstd 18 | 567.2 s | 1,038.6 s (5–6 × 4 threads) |
| Import key (2 GB hash) + file writes | 1.6 s | 0.5 s (hashed in jobs) |
| **Wall time** | **608 s** | **219 s** |
| **Peak RSS** | **4,527 MB** | **1,612 MB** |

### Why RDO is off by default

RDO dominates encode time (single 2048² texture, 4 threads: 8.1 s vs 2.1 s) for small savings, so `rdo` defaults to `false` (`ImportSettings.Rdo`, `GameManifest.ImportRdo`; opt in per asset or `<ImportDefaults rdo="true"/>`, which adds `game rdo` to the key):

| Metric (Sponza, `maxSize="2048"`, 28 threads) | RDO off (default) | RDO on |
| --- | --- | --- |
| CPU time (user + sys) | 1,956 s | 4,677 s |
| Wall time (noisy) / Peak RSS | 415 s / 1,607 MB | 354 s / 1,616 MB |
| 74 `.wtex` files | 361.5 MB | 349.9 MB (−3.2%) |

Across four colour textures (mip 0 RGB), PSNR is 47.4–58.0 dB (RDO off) vs 45.8–49.2 dB (RDO on, 1.1%–12% smaller). Changing `BasisEncoder.Settings` bumps importer fingerprints so older textures re-import once.
