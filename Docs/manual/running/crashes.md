# Logs and crash reports

Every game run and editor session writes a local log file and generates plain-text crash reports on fatal errors. Nothing is uploaded automatically—players share these files manually when reporting bugs.

## File locations

Files live under the game's `user://` folder (`--user <dir>`, or `<local app data>/<organization>/<userFolder>` from [`game.wgam`](../packages/game-manifest.md#what-it-drives)):

| OS | `<local app data>` | Example |
| --- | --- | --- |
| Linux | `$XDG_DATA_HOME` or `~/.local/share` | `~/.local/share/Acme/Truck/logs/20261115-120000-4242.log` |
| Windows | `%LOCALAPPDATA%` | `C:\Users\you\AppData\Local\Acme\Truck\crashes\` |
| macOS | `~/Library/Application Support` | `~/Library/Application Support/Acme/Truck/crashes/` |

The editor stores its files in `<local app data>/Weft/Editor`; non-game CLI commands (`--pack`, `--import`, startup argument errors) write crash reports to `<local app data>/Weft/Runtime/crashes`.

## Log files

- **Naming & rotation:** `<user>/logs/<yyyyMMdd-HHmmss>-<pid>.log` (UTC). The newest **10** logs are kept; older ones are pruned on startup.
- **Format:** `HH:mm:ss.fff LVL [Category] message`, flushed after every line so tail output survives crashes. Header includes engine version, OS, and command line; clean shutdown appends `End of run.`.
- **Size cap:** Stops writing after **64 MiB** (`Log truncated`). Unwritable disks disable file logging without stopping the game.
- Single scripts run with `--run` enable the crash handler but do not create a log file.

## Crash reports

Written to `<user>/crashes/crash-<yyyyMMdd-HHmmss-fff>-<n>-<kind>.txt` (newest **20** kept). Each report includes UTC timestamp, engine version + git commit, .NET/NativeAOT mode, OS/CPU/RAM, game name/version, GPU adapter, thread/exception stack (when managed), and the last **200** log lines.

| Kind | Trigger | Outcome |
| --- | --- | --- |
| `unhandled` | Uncaught fatal exception | Logs path (also printed to stderr) and exits. |
| `task` | Unobserved background task exception | Writes report for the first occurrence and continues running. |
| `unclean-exit` | Previous run died without shutting down (native crash, `kill -9`, OOM, power loss) | Written on the **next** startup from the orphaned `<run>.running` marker and that run's last 200 log lines. |

> **Note:** Luau script errors are caught and logged normally—they do not produce crash reports. NativeAOT stack traces contain method names without source line numbers.

## Capturing native crash stacks

Weft intentionally does not intercept fatal OS signals (`SIGSEGV`, `SIGABRT`, SEH) so the OS crash collector and .NET runtime can handle them cleanly:

| OS | How to capture native stacks |
| --- | --- |
| **Linux** | Enable core dumps (`ulimit -c unlimited`), inspect with `coredumpctl gdb` + `thread apply all bt`. Keep `Weft.Runtime.dbg` from `./build.sh aot` and load with `symbol-file`. |
| **Windows** | Enable WER LocalDumps under `HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps` (`DumpFolder`, `DumpType = 2`). Open `.dmp` in Visual Studio / WinDbg with shipped `.pdb` files. |
| **macOS** | Read `.ips` reports in `~/Library/Logs/DiagnosticReports` (or Console.app) alongside archived `.dSYM` bundles. |
| **CoreCLR (editor / dev)** | Set `DOTNET_DbgEnableMiniDump=1` and inspect with `dotnet-dump analyze`. |

## Privacy

Logs and crash reports may include command-line arguments, filesystem paths (potentially containing OS usernames), GPU model, and game log output. Inform players before requesting these files.

**From C#:** [Logs and crash reports from C#](../../engine/hosting/diagnostics.md).
