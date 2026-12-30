# FAQ

**Is Weft ready for production games?**
Not yet. It is pre-alpha and APIs still change, though every library is tested and documented.

**Why not Unity, Unreal, or Godot?**
Weft targets simulations with huge worlds, custom data layouts, and heavy per-frame math where general-purpose engine assumptions get in the way.

**Why C# for the engine and Luau for games?**
Modern C# (`unsafe`, spans, SIMD, NativeAOT) is fast to write and fast at runtime. Luau is the language of games and mods, giving them a sandboxed, hot-reloadable scripting language with strict time and memory limits (JavaScript runs only inside HTML UI pages, under its own limits).

**Which platforms are supported?**
Windows (x64), Linux (x64), and macOS (Apple silicon and Intel). Graphics use Vulkan 1.3 on Windows/Linux and Metal 3 on macOS (untested on hardware; [help wanted](../contributing/help-wanted.md)). No Direct3D 12, console, mobile, or web targets.

**Do I have to use Steam?**
No. `Weft.Steam` is separate and only initializes if you start it.

**Can I use FMOD or Wwise?**
Not out of the box—Weft ships only redistributable libraries (OpenAL Soft). Replace `Weft.Audio` in your own fork if needed.

**Do I have to credit Weft?**
Keep the Apache-2.0 license and `NOTICE` with redistributed engine copies, plus any required notices in [THIRD_PARTY_NOTICES.md](https://github.com/weftengine/weft/blob/main/Legal/THIRD_PARTY_NOTICES.md). No royalties or logo screens are required.

**Is the engine written with AI?**
Parts of it are, under maintainer review. See [AI-assisted development](https://github.com/weftengine/weft#ai-assisted-development).
