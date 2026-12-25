# Releases

A release is a version of the engine that people can download: a tag, an archive per system with the editor and the runtime, and notes, on the [releases page](https://github.com/weftengine/weft/releases).

**To make one, change the version in `Engine.props` and push it to `main`.** CI does the rest: when everything is green, it tags that commit and publishes the archives it has just built and tested. Nobody tags by hand, so the version and
the tag cannot drift apart.

## When to release

**Every push to `main` that has a feature, a fix or a breaking change is a release.** Its last commit is the new version. What a game does not see (`docs`, `test`, `ci`, `build`, `chore`, `refactor`) does not need one: it goes out with the next.

A release is per push and not per commit, because it is 15 to 30 minutes of builds on four systems, and a page for people to read. A single commit is told apart anyway: `Weft.Editor --version`, the logs and the crash reports say
`0.2.1-alpha (abc1234)` ([Versions](../engine/core/versions.md)).

`./build.sh version due` says whether a release is due and which number is next. CI says the same as a warning on a push to `main` that forgot it.

| Since the last release | Before 1.0 | From 1.0 |
| --- | --- | --- |
| A breaking change (`feat!:`, `BREAKING CHANGE:`) | minor: 0.2.3 → 0.3.0 | major: 1.4.2 → 2.0.0 |
| A feature (`feat:`) | patch: 0.2.3 → 0.2.4 | minor: 1.4.2 → 1.5.0 |
| Fixes only (`fix:`, `perf:`) | patch: 0.2.3 → 0.2.4 | patch: 1.4.2 → 1.4.3 |

The minor may also go up for a milestone that is worth it. The status (`alpha`, `beta`, `rc<N>`, `stable`) is part of the version and stays until the engine is more finished: `0.3.0-alpha`, `0.3.0-beta`, `0.3.0-rc1`, `0.3.0`. A version with
a status is published as a pre-release. `WeftApiVersion` does not wait for a release: raise it in the commit that breaks the mods written for the level before.

## Making a release

1. `./build.sh version due`, for the number.
2. Change it in `Engine.props`, in a commit of its own, the last of the push:

   ```sh
   git commit -s -am "chore(release): 0.2.1-alpha"
   git push origin main
   ```

3. Wait for the run (*CI*). A release also has the checks that otherwise run at night (`nightly.yml`), and its last job, *Release* (`release.yml`), makes the tag and the page.

If a job fails, nothing is released. Fix it and push: the version has no tag yet, so that push is the release. If a download failed, `gh run rerun <id> --failed` is enough; a job that GitHub had no runner for is run again by itself (`rerun.yml`).

`git cliff --unreleased` shows the notes beforehand. They are written from the commits' first lines (`cliff.toml`): breaking changes, features, fixes and performance. So write those lines for the person who will read them there. There is no
changelog file: the releases page is the changelog.

`./build.sh aot`, `./build.sh dist` and `./build.sh test-dist` make and test the archive of your own system (`Bin/dist`), as CI does in every run.

## The version after a release

The commit after a release leaves `Engine.props` as it is: the version is that of the last release until the next bump. A development build is told apart from the release by its commit
(`0.2.1-alpha+abc1234`) and by `EngineVersion.Build`, which is 0 outside CI.

## What the check refuses

`./build.sh version check` (`Tools/Weft.Build/VersionCommand.cs`) fails when:

- `Engine.props` is missing or is not valid: a part that is not a number from 0 to 65535, a status other than `alpha`, `beta`, `rc<N>` and `stable`, a codename with a quote in it;
- `Directory.Build.props` no longer reads `Engine.props`;
- a project, a props or targets file other than the root `Directory.Build.props` sets `<Version>`, `<VersionPrefix>`, `<AssemblyVersion>`, `<FileVersion>` or `<InformationalVersion>`, or code has an
  `[assembly: AssemblyVersion(...)]` (`Bin/`, `obj/` and `ThirdParty/` are not looked at).
