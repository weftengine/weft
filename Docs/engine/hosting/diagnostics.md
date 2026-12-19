# Logs and crash reports from C\#

What the log file and the crash reports are, and where they are written, is in [Logs and crash reports](../../manual/running/crashes.md); the log itself is `Log` in [Core](../core/core.md#logging).

`Weft.Runtime` and the editor do all of this themselves. A program of your own does the same in a few lines:

```csharp
var recent = new RecentLogSink();                       // the lines a report quotes
Log.AddSink(recent);
CrashHandler.Install(Path.Combine(userDirectory, "crashes"), recent);   // as early as possible

using FileLogSink logFile = RunDiagnostics.Start(userDirectory, "My Game", "1.2.0");  // checks the previous run, then opens <user>/logs/<run>.log
CrashHandler.SetContext("GPU", device.Name);            // any more lines for the reports
```

`RunDiagnostics.Start` also moves the reports to `<user>/crashes`; `ScriptSession.UserDirectoryFor` gives the same `<user>` that `StartGame` mounts as `user://`. Dispose the returned sink when the run
ends cleanly: until then the run counts as one that died.
