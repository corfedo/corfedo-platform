using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Search.Query;

/// <summary>Resolves language names and aliases, case-insensitively, to the engine's language identifiers.</summary>
public static class CodeLanguages
{
    // The engine classifies files with these identifiers.
    public static IReadOnlyList<string> Identifiers { get; } =
    [
        "asciidoc", "assembly", "autoconf", "batch", "c", "clojure", "cmake", "cpp", "csharp", "css", "d", "dart", "diff",
        "dockerfile", "dotenv", "ejs", "elixir", "erlang", "fsharp", "gettext", "gitattributes", "go", "gomod", "graphql", "groovy",
        "handlebars", "haskell", "hcl", "html", "ignore", "ini", "java", "javascript", "jinja", "json", "julia", "kotlin", "latex",
        "less", "lua", "makefile", "markdown", "mermaid", "nim", "nix", "nunjucks", "objective-c", "objective-cpp", "ocaml", "perl", "php",
        "powershell", "prisma", "protobuf", "pug", "python", "r", "razor", "restructuredtext", "ruby", "rust", "sass", "scala",
        "scss", "shell", "sql", "starlark", "stylus", "svelte", "svg", "swift", "tcl", "text", "toml", "typescript", "typst", "vue",
        "xml", "yaml", "zig"
    ];

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["c#"] = "csharp", ["cs"] = "csharp", ["c++"] = "cpp", ["cxx"] = "cpp", ["golang"] = "go", ["ts"] = "typescript",
        ["tsx"] = "typescript", ["js"] = "javascript", ["jsx"] = "javascript", ["py"] = "python", ["rs"] = "rust", ["rb"] = "ruby",
        ["kt"] = "kotlin", ["f#"] = "fsharp", ["fs"] = "fsharp", ["objc"] = "objective-c", ["objective-c++"] = "objective-cpp",
        ["objc++"] = "objective-cpp", ["sh"] = "shell", ["bash"] = "shell", ["zsh"] = "shell", ["yml"] = "yaml", ["md"] = "markdown",
        ["terraform"] = "hcl", ["proto"] = "protobuf", ["protocol buffer"] = "protobuf", ["docker"] = "dockerfile", ["make"] = "makefile",
        ["pwsh"] = "powershell", ["tex"] = "latex", ["rst"] = "restructuredtext", ["bazel"] = "starlark", ["ex"] = "elixir",
        ["erl"] = "erlang", ["hs"] = "haskell", ["pl"] = "perl", ["asm"] = "assembly", ["plaintext"] = "text", ["txt"] = "text",
        ["cshtml"] = "razor", ["mmd"] = "mermaid",
    };

    public static string Resolve(string name)
    {
        if (Identifiers.Contains(name, StringComparer.OrdinalIgnoreCase)) return name.ToLowerInvariant();
        return Aliases.TryGetValue(name, out var identifier) ? identifier
            : throw new OperationFailure(FailureCode.InvalidArgument, $"Unknown language \"{name}\"; supported languages: " + string.Join(", ", Identifiers) + ".");
    }
}
