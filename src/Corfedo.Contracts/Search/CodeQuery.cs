using System.Text.Json.Serialization;
using MessagePack;

namespace Corfedo.Contracts.Search;

public enum CodeQueryField { Content = 1, Path = 3, Filename = 4, Extension = 5, SymbolName = 6, Language = 8 }
// Pattern matching is case-insensitive unless Yes is selected.
public enum CodeCaseMode { No, Yes }
// File: files with content matches. Path: file names whose path matches. Repository: repositories whose name matches.
// Symbol: symbol declarations.
public enum CodeResultType { File = 1, Path, Repository, Symbol }
// Impl is a block implementing the type it names, such as a Rust impl block: listed symbols only, it declares nothing and no
// query takes it.
public enum CodeSymbolKind { Function = 1, Method, Class, Interface, Struct, Enum, Variable, Constant, Type, Module, Trait, Macro, Resource, Constructor, Property, Impl }
public enum CodeFilterKind { PathContains = 1, PathGlob, PathRegex, Language, SymbolKind, SymbolContains, SymbolExact, SymbolRegex }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(MatchAllCode), "all")]
[JsonDerivedType(typeof(AllCode), "and")]
[JsonDerivedType(typeof(AnyCode), "or")]
[JsonDerivedType(typeof(NotCode), "not")]
[JsonDerivedType(typeof(CodeLiteral), "literal")]
[JsonDerivedType(typeof(CodeRegex), "regex")]
[JsonDerivedType(typeof(CodeFilter), "filter")]
[JsonDerivedType(typeof(CodeText), "text")]
[Union(0, typeof(MatchAllCode))]
[Union(1, typeof(AllCode))]
[Union(2, typeof(AnyCode))]
[Union(3, typeof(NotCode))]
[Union(4, typeof(CodeLiteral))]
[Union(5, typeof(CodeRegex))]
[Union(6, typeof(CodeFilter))]
[Union(7, typeof(CodeText))]
public abstract record CodeQuery;
[MessagePackObject]
public sealed record MatchAllCode : CodeQuery;
[MessagePackObject]
public sealed record AllCode : CodeQuery { [Key(0)] public required IReadOnlyList<CodeQuery> Children { get; init; } }
[MessagePackObject]
public sealed record AnyCode : CodeQuery { [Key(0)] public required IReadOnlyList<CodeQuery> Children { get; init; } }
[MessagePackObject]
public sealed record NotCode : CodeQuery { [Key(0)] public required CodeQuery Inner { get; init; } }
[MessagePackObject]
public sealed record CodeLiteral : CodeQuery
{
    [Key(0)] public required string Text { get; init; }
    [Key(1)] public CodeQueryField Field { get; init; } = CodeQueryField.Content;
    [Key(2)] public CodeCaseMode CaseMode { get; init; }
}
[MessagePackObject]
public sealed record CodeRegex : CodeQuery
{
    [Key(0)] public required string Pattern { get; init; }
    [Key(1)] public CodeQueryField Field { get; init; } = CodeQueryField.Content;
    [Key(2)] public CodeCaseMode CaseMode { get; init; }
}
[MessagePackObject]
public sealed record CodeFilter : CodeQuery
{
    [Key(0)] public required CodeFilterKind Filter { get; init; }
    [Key(1)] public string? Text { get; init; }
    [Key(2)] public CodeSymbolKind? SymbolKind { get; init; }
    // Only symbol-name filters have a case option; path, language and kind filters have none.
    [Key(3)] public CodeCaseMode? CaseMode { get; init; }
    // Symbol-name filters only: the matching symbol's kind is one of SymbolKinds (any kind when absent) and none of
    // ExcludedSymbolKinds.
    [Key(4)] public IReadOnlyList<CodeSymbolKind>? SymbolKinds { get; init; }
    [Key(5)] public IReadOnlyList<CodeSymbolKind>? ExcludedSymbolKinds { get; init; }
}
// Bare words as written, single spaces between them. The engine analyses them into terms; a file matches when one of the
// terms has evidence in it.
[MessagePackObject]
public sealed record CodeText : CodeQuery { [Key(0)] public required string Text { get; init; } }
