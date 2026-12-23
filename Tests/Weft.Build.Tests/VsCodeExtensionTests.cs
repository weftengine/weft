using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Weft.Build.Tests;

/// <summary>
/// The VS Code extension in <c>Tools/vscode-weft</c>: it is a <c>package.json</c> and one JavaScript file with no npm packages and no build step, so these checks need no Node.js; when Node.js is installed one
/// also runs the extension against a stand-in for VS Code's own module.
/// </summary>
public sealed partial class VsCodeExtensionTests
{
    private static readonly string[] BuiltInModules = ["vscode", "child_process", "path"];

    private static string Folder()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return Path.Combine(directory, "Tools", "vscode-weft");
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }

    private static JsonElement Manifest(out JsonDocument document)
    {
        document = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(), "package.json")));
        return document.RootElement;
    }

    [Fact]
    public void TheManifestRegistersTheWeftDebugTypeWithLaunchAndAttach()
    {
        JsonElement manifest = Manifest(out JsonDocument document);
        using (document)
        {
            Assert.Equal("Apache-2.0", manifest.GetProperty("license").GetString());
            Assert.Equal("./extension.js", manifest.GetProperty("main").GetString());
            Assert.True(File.Exists(Path.Combine(Folder(), "extension.js")));

            JsonElement contributes = manifest.GetProperty("contributes");
            JsonElement debugger = Assert.Single(contributes.GetProperty("debuggers").EnumerateArray());
            Assert.Equal("weft", debugger.GetProperty("type").GetString());
            JsonElement attributes = debugger.GetProperty("configurationAttributes");
            Assert.True(attributes.TryGetProperty("launch", out JsonElement launch));
            Assert.True(attributes.TryGetProperty("attach", out JsonElement attach));
            Assert.True(launch.GetProperty("properties").TryGetProperty("game", out _));
            Assert.True(launch.GetProperty("properties").TryGetProperty("port", out _));
            Assert.True(attach.GetProperty("properties").TryGetProperty("host", out _));
            Assert.True(attach.GetProperty("properties").TryGetProperty("port", out _));
            Assert.Equal(["launch", "attach"], debugger.GetProperty("initialConfigurations").EnumerateArray().Select(c => c.GetProperty("request").GetString()).ToArray());
            Assert.True(contributes.GetProperty("configuration").GetProperty("properties").TryGetProperty("weft.runtimePath", out _));
        }
    }

    [Fact]
    public void BreakpointsCanBeSetInLuauFilesAndTheLanguageIsDefined()
    {
        JsonElement manifest = Manifest(out JsonDocument document);
        using (document)
        {
            JsonElement contributes = manifest.GetProperty("contributes");
            Assert.Equal("luau", Assert.Single(contributes.GetProperty("breakpoints").EnumerateArray()).GetProperty("language").GetString());
            JsonElement language = Assert.Single(contributes.GetProperty("languages").EnumerateArray());
            Assert.Equal("luau", language.GetProperty("id").GetString());
            Assert.Contains(".luau", language.GetProperty("extensions").EnumerateArray().Select(e => e.GetString()));

            // The files the manifest points at are there and are JSON.
            foreach (string relative in new[] { language.GetProperty("configuration").GetString()!, contributes.GetProperty("grammars")[0].GetProperty("path").GetString()! })
            {
                using JsonDocument file = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(), relative)), new JsonDocumentOptions { AllowTrailingCommas = true });
                Assert.Equal(JsonValueKind.Object, file.RootElement.ValueKind);
            }
        }
    }

    [Fact]
    public void TheExtensionNeedsNothingButVsCodeAndNodesOwnModules()
    {
        string source = File.ReadAllText(Path.Combine(Folder(), "extension.js"));
        List<string> required = [.. RequireCall().Matches(source).Select(m => m.Groups[1].Value)];
        Assert.NotEmpty(required);
        Assert.All(required, name => Assert.Contains(name, BuiltInModules));
        Assert.Contains("Apache-2.0", source, StringComparison.Ordinal); // the licence header
        Assert.False(Directory.Exists(Path.Combine(Folder(), "node_modules")), "no npm packages");
        Assert.False(File.Exists(Path.Combine(Folder(), "package-lock.json")));
        Assert.True(File.Exists(Path.Combine(Folder(), "LICENSE")));
        Assert.True(File.Exists(Path.Combine(Folder(), "README.md")));
    }

    [GeneratedRegex(@"require\(\s*""([^""]+)""\s*\)")]
    private static partial Regex RequireCall();

    // Runs the extension with a stand-in for the "vscode" module, and checks what it registers and what a configuration turns into.
    private const string Smoke = """
        const Module = require("module");
        const path = require("path");
        const registered = {};
        class DebugAdapterServer { constructor(port, host) { this.port = port; this.host = host; } }
        const vscode = {
            DebugAdapterServer,
            debug: {
                registerDebugConfigurationProvider: (type, provider) => { registered.provider = [type, provider]; return { dispose() {} }; },
                registerDebugAdapterDescriptorFactory: (type, factory) => { registered.factory = [type, factory]; return { dispose() {} }; },
                onDidTerminateDebugSession: () => ({ dispose() {} }),
            },
            window: { createOutputChannel: () => ({ appendLine() {}, append() {}, dispose() {} }), showErrorMessage: async () => undefined },
            workspace: { getConfiguration: () => ({ get: () => undefined }) },
        };
        const load = Module._load;
        Module._load = function (request, parent, isMain) { return request === "vscode" ? vscode : load.apply(this, arguments); };
        const extension = require(path.resolve(process.argv[1], "extension.js"));
        const subscriptions = [];
        extension.activate({ subscriptions });
        const assert = require("assert");
        assert.strictEqual(registered.provider[0], "weft");
        assert.strictEqual(registered.factory[0], "weft");

        const filled = registered.provider[1].resolveDebugConfiguration({ uri: { fsPath: "/games/one" } }, {});
        assert.deepStrictEqual([filled.type, filled.request, filled.game, filled.port], ["weft", "launch", "/games/one", 4711]);
        const attach = registered.provider[1].resolveDebugConfiguration(undefined, { type: "weft", request: "attach", name: "x", port: "5005" });
        assert.deepStrictEqual([attach.host, attach.port], ["127.0.0.1", 5005]);

        assert.deepStrictEqual(extension.runtimeArguments({ game: "/g", port: 4711 }), ["--game", "/g", "--debug-port", "4711", "--debug-wait"]);
        assert.deepStrictEqual(extension.runtimeArguments({ game: "/g", port: 1, wait: false, user: "/u", args: ["--headless"] }), ["--game", "/g", "--debug-port", "1", "--user", "/u", "--headless"]);

        registered.factory[1].createDebugAdapterDescriptor({ id: "1", configuration: { request: "attach", host: "10.0.0.2", port: 5005 } }).then((descriptor) => {
            assert.ok(descriptor instanceof DebugAdapterServer);
            assert.deepStrictEqual([descriptor.host, descriptor.port], ["10.0.0.2", 5005]);
            extension.deactivate();
            console.log("ok");
        });
        """;

    [Fact]
    public void WhenNodeIsInstalledTheExtensionRunsAgainstAStandInForVsCode()
    {
        string? node = FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node");
        if (node is null)
        {
            Assert.Skip("Node.js is not installed.");
        }

        var info = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(Smoke);
        info.ArgumentList.Add(Folder());
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "node did not finish");
        Assert.True(process.ExitCode == 0, error);
        Assert.Equal("ok", output.Trim());
    }

    private static string? FindOnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(dir => Path.Combine(dir, program)).FirstOrDefault(File.Exists);
}
