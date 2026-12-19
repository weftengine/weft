# Settings from C\#

The settings store outside a session. The file, the keys and the options menu are in [Settings](../../manual/settings/index.md).

```csharp
var files = new VirtualFileSystem();
files.Mount("user://", new DirectorySource(userFolder, writable: true));

SettingsStore settings = SettingsStore.Open(files);                       // user://settings.xml; a missing file means the defaults
EngineSettings.Register(settings, new EngineSettingDefaults(Width: 1920, Height: 1080));
settings.Define(SettingDef.OfInt("game.fov", 90, min: 60, max: 120));
settings.Bindings = inputMap;                                              // rebindings are kept in the file
EngineSettings.ConnectAudio(settings, audio);                              // audio.volume and audio.bus.* drive the mix

int fov = settings.GetInt("game.fov");
settings.Set("game.fov", Value.Int(100));                                  // Changed fires; IsDirty is true

// each frame:
settings.SaveIfDirty(TimeSpan.FromSeconds(1));
// at the end:
settings.Flush();
```

`ScriptSession` does all of this: `session.Settings` is the store, saved at the end of every frame it is due and when the session is disposed. `EngineSettingDefaults` takes the window from `game.wgam`. The
store belongs to the main thread. `new SettingsStore()` (and `Settings.new()` in a script) is the same store in memory, which is how the tests use it; a single script run with `--run` gets one too.
