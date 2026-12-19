using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Weft.Build;

/// <summary>
/// <c>./build.sh docs [serve]</c>: builds the API reference pages, then the site. The C# API comes from DocFX (<c>Tools/docfx/docfx.json</c>, one Markdown page per type),
/// the Luau API from the runtime (<c>--luau-docs</c>); both go into <c>Docs/api</c>, where git ignores them, and MkDocs builds the whole of <c>Docs</c> into <c>Bin/site</c>. The version of the engine
/// (<c>Engine.props</c>) is on the namespaces page and in the footer of the site (<c>WEFT_DOCS_FOOTER</c>, which <c>mkdocs.yml</c> reads). Before anything is built it checks the pages for what MkDocs would
/// silently get wrong (<see cref="CheckHeadings"/>); <c>./build.sh docs check</c> only does that, which is what the static checks of CI run.
/// </summary>
public static class DocsCommand
{
    /// <summary>The environment variable that <c>mkdocs.yml</c> reads for the footer of the site.</summary>
    public const string FooterVariable = "WEFT_DOCS_FOOTER";

    /// <summary>The footer of the site: the engine's name and version.</summary>
    /// <param name="version">The version text of <c>Engine.props</c>.</param>
    public static string Footer(string version) => "Weft Engine " + version;

    public static int Run(string root, string[] args)
    {
        bool serve = args.Length == 1 && args[0] == "serve";
        bool checkOnly = args.Length == 1 && args[0] == "check";
        if (args.Length > 0 && !serve && !checkOnly)
        {
            Console.Error.WriteLine("Usage: ./build.sh docs [serve|check]");
            return 1;
        }

        try
        {
            List<string> problems = CheckHeadings(root);
            if (problems.Count > 0)
            {
                foreach (string problem in problems)
                {
                    Console.Error.WriteLine($"docs: {problem}");
                }

                return 1;
            }

            if (checkOnly)
            {
                return 0;
            }

            string version = EngineProps.Load(root).Text;
            Environment.SetEnvironmentVariable(FooterVariable, Footer(version));
            int status = CSharpApi(root, version);
            if (status == 0)
            {
                status = Start(root, "dotnet", "run", "--project", "Source/Weft.Runtime", "-c", "Release", "--", "--luau-docs", Path.Combine("Docs", "api", "luau"));
            }

            if (status == 0)
            {
                status = serve ? Start(root, "mkdocs", "serve") : Start(root, "mkdocs", "build", "--strict");
            }

            return status;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"docs: {e.Message}");
            return 1;
        }
    }

    /// <summary>
    /// The Markdown headings of <c>Docs</c> (not the generated <c>Docs/api</c>) that end in an unescaped <c>#</c>, as <c>file:line: message</c>. Python-Markdown, which MkDocs uses, reads trailing <c>#</c> characters of an
    /// ATX heading as the optional closing sequence and drops them, so <c>## From C#</c> is shown as "From C"; write <c>C\#</c> (or reword).
    /// </summary>
    /// <param name="root">The repository root.</param>
    public static List<string> CheckHeadings(string root)
    {
        string docs = Path.Combine(root, "Docs");
        string api = Path.Combine(docs, "api") + Path.DirectorySeparatorChar;
        var problems = new List<string>();
        if (!Directory.Exists(docs))
        {
            return problems;
        }

        foreach (string file in Directory.EnumerateFiles(docs, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (file.StartsWith(api, StringComparison.Ordinal))
            {
                continue;
            }

            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (int line in HeadingsEndingInHash(File.ReadAllText(file)))
            {
                problems.Add($"{name}:{line}: a heading ends in an unescaped '#', which Markdown drops (write C\\# for C#)");
            }
        }

        return problems;
    }

    /// <summary>The 1-based numbers of the lines of a Markdown text that are ATX headings ending in an unescaped <c>#</c>, outside fenced code blocks.</summary>
    /// <param name="markdown">The text of a page.</param>
    public static List<int> HeadingsEndingInHash(string markdown)
    {
        var lines = new List<int>();
        char fence = '\0';
        int number = 0;
        foreach (string raw in markdown.Split('\n'))
        {
            number++;
            string line = raw.TrimEnd('\r', ' ', '\t');
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = fence == '\0' ? trimmed[0] : fence == trimmed[0] ? '\0' : fence;
                continue;
            }

            if (fence != '\0' || line.Length == 0 || line[0] != '#')
            {
                continue;
            }

            string text = line.TrimStart('#');
            if (line.Length - text.Length > 6 || text.Trim(' ', '#').Length == 0)
            {
                continue;
            }

            if (text.EndsWith('#') && !text.EndsWith("\\#", StringComparison.Ordinal))
            {
                lines.Add(number);
            }
        }

        return lines;
    }

    private static int CSharpApi(string root, string version)
    {
        // DocFX reads the projects through MSBuild: the source generator that writes the reflection registry has to be built first, or every [WeftClass] misses its generated members.
        int status = Start(root, "dotnet", "build", Path.Combine("Source", "Weft.Runtime"), "-c", "Release", "--nologo", "-v", "q");
        if (status == 0)
        {
            status = Start(root, "dotnet", "tool", "restore");
        }
        if (status == 0)
        {
            status = Start(root, "dotnet", "docfx", "metadata", Path.Combine("Tools", "docfx", "docfx.json"));
        }

        if (status != 0)
        {
            return status;
        }

        string generated = Path.Combine(root, "Bin", "docfx", "csharp");
        string target = Path.Combine(root, "Docs", "api", "csharp");
        foreach (string stale in Directory.EnumerateFiles(target).Where(f => Path.GetFileName(f) != "index.md"))
        {
            File.Delete(stale);
        }

        foreach (string page in Directory.EnumerateFiles(generated, "*.md"))
        {
            File.Copy(page, Path.Combine(target, Path.GetFileName(page)), overwrite: true);
        }

        // The namespaces are the top level entries of DocFX's table of contents: "- name: Weft.Core".
        List<string> namespaces = [.. File.ReadLines(Path.Combine(generated, "toc.yml"))
            .Where(line => line.StartsWith("- name: ", StringComparison.Ordinal))
            .Select(line => line["- name: ".Length..].Trim())];
        File.WriteAllText(
            Path.Combine(target, "namespaces.md"),
            $"# Namespaces\n\nThe C# API of Weft {version}. Generated by DocFX from the XML documentation in `Source/`: do not edit.\n\n" +string.Concat(namespaces.Select(n => $"- [{n}]({n}.md)\n")));
        Console.WriteLine($"C# API: {namespaces.Count} namespaces");
        return 0;
    }

    private static int Start(string root, string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { WorkingDirectory = root };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(info) ?? throw new IOException($"Could not start {program}");
        process.WaitForExit();
        return process.ExitCode;
    }
}
