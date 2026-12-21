# Contributing

Weft is maintained by one person for now: reviews take time, and scope is guarded. The rules are in [CONTRIBUTING.md](https://github.com/weftengine/weft/blob/main/CONTRIBUTING.md); in short:

- Open an issue or a [discussion](https://github.com/weftengine/weft/discussions) before a big change. Bugs need a minimal reproduction.
- Pull requests that drift from the engine's purpose (see the [Introduction](../about/introduction.md#what-weft-is-not)) are declined.
- Conventional Commits, and every commit signed off (`git commit -s`, the DCO).
- Every feature has tests and a page: in the Manual when it is something a game maker does, in Engine development when it is how the engine works. Warnings are errors; no runtime reflection in `Source/`.
- AI assistance is fine; submitting code you do not understand is not.

Contributing is part of [Engine development](../engine/index.md), which starts with the [Architecture](../engine/architecture.md). Pages for contributors: [Help wanted](help-wanted.md) (what we need and how to check your work), [Continuous integration](continuous-integration.md), [Releases](releases.md) and [Writing docs](writing-docs.md). A change that adds work to a frame adds a zone for it: see [Adding zones](../engine/core/tracy.md#adding-zones).
