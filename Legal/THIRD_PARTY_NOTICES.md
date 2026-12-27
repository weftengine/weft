# Third-party notices

Weft's own code, tools and documentation are under the Apache License 2.0 (`LICENSE`, `NOTICE`).

Third-party libraries keep their own licenses, listed in `ThirdParty/README.md` as they are vendored. The
Steamworks SDK (Valve) is proprietary and not redistributable beyond what its agreement allows: of it only the
`redistributable_bin` libraries are in this repository (see below).

Libraries must allow closed-source distribution; LGPL libraries are linked dynamically and ship as their own,
replaceable libraries with their license text. A game shipped with the engine includes the notices of the third-party
libraries it uses in its credits or documentation (Luau's team also asks for attribution in user-facing documentation).

This file and the license texts themselves are in the folder `licenses/` beside the published runtime, in the archive of a release, and in every game that is exported: that folder has to stay with the game
(`Tools/Weft.Build/LicenseFiles.cs` is the list of them). Where a section below says that a game includes a notice, that folder does it; the credits are the place for those that ask to be named there (FreeType).

## FreeType

FreeType is used under the FreeType License (`ThirdParty/freetype/docs/FTL.TXT`), which asks that a product that includes it says so in its documentation, such as its
credits, with this text (the year is that of the FreeType version, 2.15.0):

> Portions of this software are copyright © 2026 The FreeType Project (https://freetype.org).  All rights reserved.

## MikkTSpace

The tangents of a model that has a normal map and none of its own are computed by `Source/Weft.Content/MikkTSpace.cs`, a **C# port of the MikkTSpace algorithm** of Morten S. Mikkelsen (`mikktspace.c`, "Simulation of Wrinkled Surfaces Revisited", 2008), the
tangent space the tools that bake normal maps agree on. The original is under the zlib licence, which allows a port and asks that its notice stay with the source; the notice is at the top of the file and here. The port is an altered
source version of the algorithm, plainly marked as such in the file; there is no native code from MikkTSpace in the engine, and nothing of it is linked.

> Copyright (C) 2011 by Morten S. Mikkelsen
>
> This software is provided 'as-is', without any express or implied warranty. In no event will the authors be held liable for any damages arising from the use of this software.
>
> Permission is granted to anyone to use this software for any purpose, including commercial applications, and to alter it and redistribute it freely, subject to the following restrictions:
>
> 1. The origin of this software must not be misrepresented; you must not claim that you wrote the original software. If you use this software in a product, an acknowledgment in the product documentation would be appreciated but is not required.
> 2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original software.
> 3. This notice may not be removed or altered from any source distribution.

A game that ships the engine's source or a modified copy of `MikkTSpace.cs` keeps that notice; one that ships only the compiled engine needs none (an acknowledgment in its credits is appreciated, not required).

## V-HACD

A model's collision shape can be a convex decomposition, which is made by V-HACD (`ThirdParty/vhacd/LICENSE`: BSD-3-Clause, "Copyright (c) 2011, Khaled Mamou"), compiled into the `vhacd` shared library that the engine's importer calls (a game
that ships only imported models does not need it, but the engine's runtime carries it). The BSD-3-Clause text requires the copyright notice, the conditions and the disclaimer to be reproduced in the documentation that comes with a binary:

> BSD 3-Clause License
>
> Copyright (c) 2011, Khaled Mamou (kmamou at gmail dot com). All rights reserved.
>
> Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:
>
> 1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.
> 2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.
> 3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.
>
> THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

The convex hull code in the header is credited in it to Julio Jerez; the header carries the one notice above, which covers the whole file.

## Recast Navigation

Navigation meshes, path queries and crowds are made by Recast Navigation (`ThirdParty/recastnavigation/License.txt`: zlib, "Copyright (c) 2009 Mikko Mononen"), compiled as it is into the `recast` shared library behind the engine's own C API. The zlib licence asks for no
notice in a product that ships the library in binary form (an acknowledgment in the product's documentation is appreciated, not required); a game that ships the source or an altered copy keeps the copyright line and marks its changes as such:

> Copyright (c) 2009 Mikko Mononen memon@inside.org
>
> This software is provided 'as-is', without any express or implied warranty. In no event will the authors be held liable for any damages arising from the use of this software.
>
> Permission is granted to anyone to use this software for any purpose, including commercial applications, and to alter it and redistribute it freely, subject to the following restrictions:
>
> 1. The origin of this software must not be misrepresented; you must not claim that you wrote the original software. If you use this software in a product, an acknowledgment in the product documentation would be appreciated but is not required.
> 2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original software.
> 3. This notice may not be removed or altered from any source distribution.

## Tracy Profiler

The engine's development builds (the editor and the runtime folder that `./build.sh aot` publishes) carry the client of the Tracy profiler (`ThirdParty/tracy/LICENSE`: BSD-3-Clause, "Copyright (c) 2017-2026, Bartosz Taudul"), compiled into the `weft_tracy` shared library.
An exported game does not ship it; a game that does ship it (a development copy) reproduces the notice below in its documentation, as the BSD-3-Clause text requires:

> BSD 3-Clause License
>
> Copyright (c) 2017-2026, Bartosz Taudul <wolf@nereid.pl>. All rights reserved.
>
> Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:
>
> 1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.
> 2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.
> 3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.
>
> THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## OpenAL Soft

The audio system plays through OpenAL Soft (`ThirdParty/openal-soft/COPYING`: GNU Library General Public License, version 2, "or any later version"; its modified PFFFT carries a BSD-style license, `ThirdParty/openal-soft/LICENSE-pffft`).
It is LGPL, so it is used as its own shared library (`libopenal.so.1`, `OpenAL32.dll`, `libopenal.1.dylib`), loaded at run time and never linked statically into the engine or a game. A game that ships it:

- ships the library as a separate file beside the program, so that its user can replace it with another build of OpenAL Soft (or an OpenAL of their own);
- includes OpenAL Soft's license text (`COPYING`) and says where its source is: https://github.com/kcat/openal-soft at the tag named in `ThirdParty/README.md` (we do not modify it);
- does not forbid reverse engineering for debugging such a replacement.

## stb_vorbis and dr_libs

The audio decoders are public domain / MIT (stb_vorbis: Sean Barrett, `ThirdParty/stb/LICENSE.txt`) and public domain / MIT-0 (dr_wav, dr_flac and dr_mp3: David Reid, `ThirdParty/dr_libs/LICENSE.txt`). They need no notice, but the
MIT alternative of stb asks that its copyright line travels with copies of the source.

## GameNetworkingSockets

The network system uses Valve's GameNetworkingSockets (`ThirdParty/gns/LICENSE`: BSD-3-Clause, "Copyright (c) 2018, Valve Corporation"). Its shared library has Google's protobuf (BSD-3-Clause, "Copyright 2008 Google Inc.")
and Abseil (Apache-2.0) linked in, and OpenSSL's libcrypto (Apache-2.0) on Linux and macOS (Windows uses the system's BCrypt). A game that ships it includes these notices in its credits or documentation: the BSD-3-Clause text
requires the copyright notice, the conditions and the disclaimer to be reproduced in the documentation that comes with a binary, and the Apache-2.0 libraries' licenses travel with them (the text of the Apache License 2.0
is the engine's own, `LICENSE`). The license of protobuf:

> Copyright 2008 Google Inc.  All rights reserved.
>
> Redistribution and use in source and binary forms, with or without
> modification, are permitted provided that the following conditions are
> met:
>
>     * Redistributions of source code must retain the above copyright
> notice, this list of conditions and the following disclaimer.
>     * Redistributions in binary form must reproduce the above
> copyright notice, this list of conditions and the following disclaimer
> in the documentation and/or other materials provided with the
> distribution.
>     * Neither the name of Google Inc. nor the names of its
> contributors may be used to endorse or promote products derived from
> this software without specific prior written permission.
>
> THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
> "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
> LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
> A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
> OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
> SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
> LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
> DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
> THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
> (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
> OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
>
> Code generated by the Protocol Buffer compiler is owned by the owner
> of the input file used when generating it.  This code is not
> standalone and requires a support library to be linked with it.  This
> support library is itself covered by the above license.

## Steamworks

`ThirdParty/steamworks/lib` holds the SDK's `redistributable_bin` libraries (`steam_api64.dll`, `libsteam_api.so`, `libsteam_api.dylib`), which the Steamworks SDK Access
Agreement (section 1.1) lets a game distribute in binary form. Nothing else of the SDK is in the repository. Using Steamworks needs a Steamworks partner account and
agreement with Valve; the library does nothing for a game Steam does not know.

`Source/Weft.Native.Steam/Generated` is generated from the SDK's headers, and Valve's terms apply to those files, not the Apache License 2.0 that covers the rest of the repository.

## Dear ImGui, ImGuizmo, ImPlot and imnodes

The dev tools and the editor use Dear ImGui (`ThirdParty/cimgui/imgui/LICENSE.txt`: "Copyright (c) 2014-2026 Omar Cornut"), its C API cimgui (`ThirdParty/cimgui/LICENSE.txt`: "Copyright (c) 2015 Stephan Dilly"), ImGuizmo
(`ThirdParty/imguizmo/LICENSE`: "Copyright (c) 2016 Cedric Guillemet"), ImPlot (`ThirdParty/implot/LICENSE`: "Copyright (c) 2020 Evan Pezent") and imnodes (`ThirdParty/imnodes/LICENSE.md`: "Copyright (c) 2019 Johann
Muszynski"), all MIT-licensed and compiled into the one `cimgui` library. A game that ships it includes the notices in its credits or documentation (a shipped game normally has no dev tools, but the library is
part of the runtime).

## Jolt Physics

Jolt Physics is MIT-licensed (`ThirdParty/jolt/LICENSE`: "Copyright 2021 Jorrit Rouwe"). A game that ships the `jolt` library includes the notice in its credits or documentation.

## RmlUi

RmlUi is MIT-licensed (`ThirdParty/rmlui/LICENSE.txt`: "Copyright (c) 2008-2014 CodePoint Ltd, Shift Technology Ltd, and contributors; Copyright (c) 2019-2026 The RmlUi Team, and contributors"). A game that ships the `rmlui` library
includes the notice. RmlUi carries two third-party parts, whose licenses travel with it: `robin_hood` and `itlib` (MIT; `ThirdParty/rmlui/Include/RmlUi/Core/Containers/LICENSE.txt`), and the fonts of its debugger,
Courier Prime Code and Courier Prime Code Italic (Copyright (c) 2013 Quote-Unquote Apps, with the Reserved Font Name Courier Prime, under the SIL Open Font License 1.1; `ThirdParty/rmlui/Source/Debugger/LICENSE.txt`).
The debugger is part of the library in every build, so a game includes the font notice with it.

## Inter

The engine's default UI font, Inter (`Source/Weft.UI/Fonts`: Regular, Bold and Italic, embedded in `Weft.UI.dll`), is Copyright (c) 2016 The Inter Project Authors (https://github.com/rsms/inter) and licensed under the SIL Open Font
License, Version 1.1 (`Source/Weft.UI/Fonts/Inter-LICENSE.txt`). The license allows bundling it in a game, closed source ones included, as long as the copyright notice and the license travel with the font; a game that
ships `Weft.UI` includes them in its credits or documentation, with the notices of the Courier Prime fonts of RmlUi's debugger (see RmlUi above). The editor writes its own interface with the same Regular file, taken
from `Weft.UI.dll`: there is one copy.

## Editor icons

The editor (a tool, never part of an exported game) shows icons from three open icon sets, rendered to PNG files and embedded in `Weft.Editor.dll` (`Source/Weft.Editor/Resources/icons`; which icon is which, the upstream
commits they were taken from and how they were rendered are in `Docs/contributing/icons.md`). The full license texts are in `Legal/icons`, and travel with any copy of the editor that includes the icons.

- **Material Icon Theme** (https://github.com/material-extensions/vscode-material-icon-theme, commit `fc676cab6b20f7db908c22bebc518a51349bf8e0`, tag `v5.41.0`): the file-type icons. MIT License, "Copyright (c) 2025 Material Extensions"
  (`Legal/icons/material-icon-theme-LICENSE.txt`). Its README names Material Design Icons (Pictogrammers) and Material Symbols (Google) as the sources of the shapes; both are Apache-2.0.
- **Lucide** (https://github.com/lucide-icons/lucide, commit `2f44fd7ca3943a86f73de4416ab316c8261eb232`): the interface icons. ISC License, "Copyright (c) 2026 Lucide Icons and Contributors", and, for the icons
  derived from Feather that its `LICENSE` lists, the MIT License, "Copyright (c) 2013-present Cole Bemis" (both in `Legal/icons/lucide-LICENSE.txt`). The table in `Docs/contributing/icons.md` says which of the icons used is
  under which: the ISC and MIT notices permit redistribution and modification as long as the copyright and permission notices are kept with copies.
- **Material Design Icons** (https://github.com/Templarian/MaterialDesign, commit `2424e748e0cc63ab7b9c095a099b9fe239b737c0`), by the Pictogrammers: the two folder icons (`folder`, `folder-open`). Its Pictogrammers Free
  License (`Legal/icons/material-design-icons-LICENSE.txt`) puts the icons under the Apache License 2.0, whose full text is in the `LICENSE` file at the root of the repository.

The SVG sources under `Source/Weft.Editor/Resources/icons/source` are the upstream files, unmodified; the PNGs are renderings of them.

## GT7 tone mapping

The Gran Turismo 7 tone mapping curve in `Source/Weft.Rendering/Shaders/tonemap.slang` and its C# twin `Source/Weft.Rendering/Gt7ToneMapping.cs` is a port of Polyphony Digital's sample implementation,
`gt7_tone_mapping.cpp` (version 1.0, 2025-08-10, from the supplemental material of the SIGGRAPH 2025 course "Physically Based Shading in Theory and Practice":
https://blog.selfshadow.com/publications/s2025-shading-course/pdi/supplemental/gt7_tone_mapping.cpp). It is MIT-licensed, and its notice travels with the port:

> MIT License
>
> Copyright (c) 2025 Polyphony Digital Inc.
>
> Permission is hereby granted, free of charge, to any person obtaining a copy
> of this software and associated documentation files (the "Software"), to deal
> in the Software without restriction, including without limitation the rights
> to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
> copies of the Software, and to permit persons to whom the Software is
> furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all
> copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
> IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
> FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
> AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
> LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
> OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
> SOFTWARE.

A game that ships the renderer includes this notice in its credits or documentation.

## SDL

Windows, input and gamepads come from SDL 3 (`ThirdParty/sdl/LICENSE.txt`: zlib, "Copyright (C) 1997-2026 Sam Lantinga"), as its own shared library. The zlib licence asks for no notice in a binary.

## Flecs

The entity component system is Flecs (`ThirdParty/flecs/LICENSE.txt`: MIT, "Copyright (c) 2025 Sander Mertens; Portions Copyright (c) Meta Platforms, Inc. and affiliates"). A game that ships the `flecs` library includes the notice.

## Luau

Scripts run in Luau (`ThirdParty/luau/LICENSE.txt`: MIT, "Copyright (c) 2019-2026 Roblox Corporation"), which is derived from Lua (`ThirdParty/luau/lua_LICENSE.txt`: MIT, "Copyright (c) 1994-2019 Lua.org, PUC-Rio"). A game that
ships the `luau` library includes both notices.

## Vulkan headers, Vulkan Memory Allocator

The Vulkan bindings are generated from Khronos' headers (`ThirdParty/vulkan/LICENSE.md`: Apache-2.0 or MIT). GPU memory is managed by the Vulkan Memory Allocator (`ThirdParty/vma/LICENSE.txt`: MIT, "Copyright (c) 2017-2026 Advanced
Micro Devices, Inc."), compiled into the `vma` library. A game that ships it includes the notice.

## cgltf and meshoptimizer

glTF files are read by cgltf (`ThirdParty/cgltf/LICENSE.txt`: MIT, "Copyright (c) 2018-2021 Johannes Kuhlmann") and meshes are optimized and simplified by meshoptimizer (`ThirdParty/meshoptimizer/LICENSE.md`: MIT, "Copyright (c)
2016-2026 Arseny Kapoulkine"). A game that ships them includes the notices.

## libktx and Basis Universal

KTX2 textures are read, written and transcoded by libktx (`ThirdParty/ktx/LICENSE.md`: Apache-2.0, with parts under the licenses in `ThirdParty/ktx/LICENSES`), which carries Basis Universal (Apache-2.0,
Binomial LLC) and dfdutils (Apache-2.0, `ThirdParty/ktx/external/dfdutils/LICENSE.adoc`).

## Zstandard

Packs and textures are compressed with Zstandard (`ThirdParty/zstd/LICENSE`: BSD-3-Clause, "Copyright (c) Meta Platforms, Inc. and affiliates"). A game that ships the `zstd` library includes the notice, the conditions and the disclaimer.

## Slang

Shaders are compiled by Slang (`ThirdParty/slang/LICENSE`: Apache-2.0 with LLVM exception), whose binaries contain glslang, SPIRV-Tools, miniz, lz4, cmark and unordered_dense (`ThirdParty/slang/third-party-notices`). It is a part of
the editor and of the published runtime; an exported game loads compiled shaders and does not ship it.

## .NET

The editor comes with the .NET runtime, and the native runtime that games ship has parts of it compiled in (MIT, "Copyright (c) .NET Foundation and Contributors"). Its license and its own third-party notices are in `licenses/dotnet`.

## Sample assets

`Samples/Viewer/Assets` holds six models from [KhronosGroup/glTF-Sample-Assets](https://github.com/KhronosGroup/glTF-Sample-Assets), all
CC0-1.0 (WaterBottle, Lantern, BoomBox, NormalTangentTest, ToyCar, SheenChair). Each folder keeps its upstream `LICENSE.md` with the
authors; `Samples/Viewer/Assets/README.md` lists the commit and checksums. They are samples and are not part of the engine.
