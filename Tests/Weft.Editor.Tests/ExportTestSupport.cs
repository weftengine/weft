using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Editor.Assets;
using Weft.Editor.Exporting;
using Weft.Export;

namespace Weft.Editor.Tests;

/// <summary>A pack key that is easy to find in a text: 64 hexadecimal digits.</summary>
internal static class TestKey
{
    public const string Hex = "9f2b6c1d9f2b6c1d9f2b6c1d9f2b6c1d9f2b6c1d9f2b6c1d9f2b6c1d9f2b6c1d";

    public const string Other = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>The environment of a process that has <c>WEFT_PACK_KEY</c> set to <paramref name="value"/>.</summary>
    public static Func<string, string?> Environment(string? value) => name => name == Weft.Content.Packs.PackKey.EnvironmentVariable ? value : null;
}

/// <summary>An <see cref="IExportHost"/> over a folder, for the tests: what the project would say is a field.</summary>
internal sealed class FakeExportHost(string gameFolder) : IExportHost
{
    public string GameFolder { get; } = gameFolder;

    public bool IsPlaying { get; set; }

    public bool SceneDirty { get; set; }

    public string? ScenePath { get; set; } = "res://scenes/main.wscn";

    public bool ImportBusy { get; set; }

    public ImportGate ImportGate { get; } = new();

    public VirtualFileSystem? Files { get; set; }

    public IReadOnlyList<IAssetImporter> Importers { get; set; } = [];

    public bool ManifestHasUnappliedEdits { get; set; }

    public int Saves { get; private set; }

    public string? SaveFails { get; set; }

    public bool TrySaveScene(out string? problem)
    {
        problem = SaveFails;
        if (SaveFails is null)
        {
            Saves++;
            SceneDirty = false;
        }

        return SaveFails is null;
    }
}

/// <summary>An importer for <c>.dat</c> files that needs no native library.</summary>
internal sealed class DatImporter : IAssetImporter
{
    public string Name => "dat";

    public IReadOnlyList<string> Extensions { get; } = [".dat"];

    public string Fingerprint => "1";

    public ImportResult? Import(ImportContext context) => new(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(context.Bytes).ToUpperInvariant()), ".up");
}

/// <summary>A temporary folder with a small game, a fake published runtime for linux-x64 and an output folder, and the dialog's model over them.</summary>
internal sealed class ExportRig : IDisposable
{
    public const string GameXml = "<Game name=\"Export Game\" organization=\"Test Studio\" version=\"1.2.3\" executable=\"ExportGame\" identifier=\"org.test.exportgame\"><EntryScene path=\"scenes/main.wscn\"/><Icon path=\"icon.png\"/></Game>";

    public ExportRig(bool icon = true)
    {
        Root = Directory.CreateTempSubdirectory("weft-export-editor-test-").FullName;
        Write("game/game.wgam", GameXml);
        Write("game/scenes/main.wscn", "<Scene/>");
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"/>");
        Write("game/packages/core/main.luau", "print('hi')");
        if (icon)
        {
            Write("game/icon.png", Png.Encode(256, 256, new byte[256 * 256 * 4]));
        }

        Runtime = MakeRuntime("runtime", new ExportTarget("linux", "x64"));
        Host = new FakeExportHost(Game);
    }

    public string Root { get; }

    public string Game => Path.Combine(Root, "game");

    public string Out => Path.Combine(Root, "out");

    public string Runtime { get; }

    public FakeExportHost Host { get; }

    public EditorPreferences Preferences { get; set; } = EditorPreferences.InMemory();

    public string Write(string relative, string text) => Write(relative, Encoding.UTF8.GetBytes(text));

    public string Write(string relative, byte[] data)
    {
        string full = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        return full;
    }

    /// <summary>The first bytes of a program for <paramref name="target"/> (an ELF or a PE header), then noise, the pack key slot and noise: what an export reads and patches.</summary>
    public static byte[] Program(ExportTarget target)
    {
        byte[] head = new byte[0x200];
        if (target.Os == "linux")
        {
            "\x7f"u8.CopyTo(head);
            "ELF"u8.CopyTo(head.AsSpan(1));
            head[4] = 2;
            head[5] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(18), (ushort)(target.Arch == "arm64" ? 0xB7 : 0x3E));
        }
        else if (target.Os == "win")
        {
            head[0] = (byte)'M';
            head[1] = (byte)'Z';
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(0x3C), 0x80);
            "PE\0\0"u8.CopyTo(head.AsSpan(0x80));
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(0x84), 0x8664);
        }

        byte[] noise = SHA512.HashData("noise"u8);
        return [.. head, .. noise, .. PackKeySlot.Template.ToArray(), .. noise];
    }

    /// <summary>A published runtime folder for a Linux target: the program, a native library and the compiled shaders.</summary>
    public string MakeRuntime(string folder, ExportTarget target)
    {
        Write($"{folder}/Weft.Runtime", Program(target));
        Write($"{folder}/libflecs.so", "a native library");
        Write($"{folder}/Shaders/imported/x.spv", "compiled shader");
        return Path.Combine(Root, folder);
    }

    /// <summary>The model over the game, with the runtime chosen and the output folder given.</summary>
    public ExportDialogModel Model(ExportKey? key = null, ExportRun? run = null, string? output = null, params string[] protectedFolders)
    {
        var model = new ExportDialogModel(Host, key ?? new ExportKey(TestKey.Environment(null)), Preferences, run, protectedFolders)
        {
            Target = new ExportTarget("linux", "x64"),
            RuntimeOverride = Runtime,
            OutputFolder = output ?? Out,
        };
        return model;
    }

    /// <summary>Waits for an export that was started to end (and fails the test when it does not).</summary>
    public static ExportJobReport Finish(ExportDialogModel model)
    {
        ExportJob job = model.Job ?? throw new InvalidOperationException("No export was started.");
        if (!job.Wait(TimeSpan.FromSeconds(60)))
        {
            throw new TimeoutException("The export did not end.");
        }

        return job.Report!;
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);   // a read-only file cannot be deleted on Windows
        }

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary folder is not a failure.
        }
    }

    /// <summary>Every file of a folder with a hash of its bytes, less the paths under <paramref name="skip"/> (relative, <c>/</c>): to tell whether anything changed.</summary>
    public static string Fingerprint(string folder, string? skip = null) => string.Join(
        "\n",
        Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(e => Path.GetRelativePath(folder, e).Replace('\\', '/') + (File.Exists(e) ? ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(e))) : "/"))
            .Where(line => skip is null || !line.StartsWith(skip, StringComparison.Ordinal)));
}

/// <summary>An exporter that does what the test says, on the worker.</summary>
internal sealed class FakeExporter
{
    public ManualResetEventSlim Entered { get; } = new();

    public ManualResetEventSlim Proceed { get; } = new(initialState: true);

    public int Thread { get; private set; }

    public ExportOptions? Options { get; private set; }

    public int Calls { get; private set; }

    public Func<ExportOptions, Action<string>, CancellationToken, ExportResult>? Body { get; set; }

    public ExportResult Run(ExportOptions options, Action<string> log, CancellationToken cancellation)
    {
        Calls++;
        Options = options;
        Thread = Environment.CurrentManagedThreadId;
        Entered.Set();
        if (!Proceed.Wait(TimeSpan.FromSeconds(60), cancellation))
        {
            throw new TimeoutException("The test did not let the exporter go on.");
        }

        if (Body is not null)
        {
            return Body(options, log, cancellation);
        }

        log($"Exporting Fake for {options.Target.Rid} into {options.OutputFolder}");
        return new ExportResult(Path.Combine(options.OutputFolder, "Fake"), options.OutputFolder, [], []);
    }
}
