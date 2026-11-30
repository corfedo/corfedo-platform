using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    private static App.CodeSymbolKind ToApplication(CodeDeclarationKind value) => value switch
    {
        CodeDeclarationKind.Function => App.CodeSymbolKind.Function,
        CodeDeclarationKind.Method => App.CodeSymbolKind.Method,
        CodeDeclarationKind.Class => App.CodeSymbolKind.Class,
        CodeDeclarationKind.Interface => App.CodeSymbolKind.Interface,
        CodeDeclarationKind.Struct => App.CodeSymbolKind.Struct,
        CodeDeclarationKind.Enum => App.CodeSymbolKind.Enum,
        CodeDeclarationKind.Variable => App.CodeSymbolKind.Variable,
        CodeDeclarationKind.Constant => App.CodeSymbolKind.Constant,
        CodeDeclarationKind.Type => App.CodeSymbolKind.Type,
        CodeDeclarationKind.Module => App.CodeSymbolKind.Module,
        CodeDeclarationKind.Trait => App.CodeSymbolKind.Trait,
        CodeDeclarationKind.Macro => App.CodeSymbolKind.Macro,
        CodeDeclarationKind.Resource => App.CodeSymbolKind.Resource,
        CodeDeclarationKind.Constructor => App.CodeSymbolKind.Constructor,
        CodeDeclarationKind.Property => App.CodeSymbolKind.Property,
        _ => throw ApiNumbers.Invalid(),
    };
    private static CodeDeclarationKind ToPublicDeclaration(App.CodeSymbolKind value) => value switch
    {
        App.CodeSymbolKind.Function => CodeDeclarationKind.Function,
        App.CodeSymbolKind.Method => CodeDeclarationKind.Method,
        App.CodeSymbolKind.Class => CodeDeclarationKind.Class,
        App.CodeSymbolKind.Interface => CodeDeclarationKind.Interface,
        App.CodeSymbolKind.Struct => CodeDeclarationKind.Struct,
        App.CodeSymbolKind.Enum => CodeDeclarationKind.Enum,
        App.CodeSymbolKind.Variable => CodeDeclarationKind.Variable,
        App.CodeSymbolKind.Constant => CodeDeclarationKind.Constant,
        App.CodeSymbolKind.Type => CodeDeclarationKind.Type,
        App.CodeSymbolKind.Module => CodeDeclarationKind.Module,
        App.CodeSymbolKind.Trait => CodeDeclarationKind.Trait,
        App.CodeSymbolKind.Macro => CodeDeclarationKind.Macro,
        App.CodeSymbolKind.Resource => CodeDeclarationKind.Resource,
        App.CodeSymbolKind.Constructor => CodeDeclarationKind.Constructor,
        App.CodeSymbolKind.Property => CodeDeclarationKind.Property,
        _ => throw ApiNumbers.Invalid(),
    };
    private static CodeSymbolKind ToPublic(App.CodeSymbolKind value) => value switch
    {
        App.CodeSymbolKind.Function => CodeSymbolKind.Function,
        App.CodeSymbolKind.Method => CodeSymbolKind.Method,
        App.CodeSymbolKind.Class => CodeSymbolKind.Class,
        App.CodeSymbolKind.Interface => CodeSymbolKind.Interface,
        App.CodeSymbolKind.Struct => CodeSymbolKind.Struct,
        App.CodeSymbolKind.Enum => CodeSymbolKind.Enum,
        App.CodeSymbolKind.Variable => CodeSymbolKind.Variable,
        App.CodeSymbolKind.Constant => CodeSymbolKind.Constant,
        App.CodeSymbolKind.Type => CodeSymbolKind.Type,
        App.CodeSymbolKind.Module => CodeSymbolKind.Module,
        App.CodeSymbolKind.Trait => CodeSymbolKind.Trait,
        App.CodeSymbolKind.Macro => CodeSymbolKind.Macro,
        App.CodeSymbolKind.Resource => CodeSymbolKind.Resource,
        App.CodeSymbolKind.Constructor => CodeSymbolKind.Constructor,
        App.CodeSymbolKind.Property => CodeSymbolKind.Property,
        App.CodeSymbolKind.Impl => CodeSymbolKind.Impl,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.CodeResultType ToApplication(CodeResultType value) => value switch
    {
        CodeResultType.File => App.CodeResultType.File, CodeResultType.Path => App.CodeResultType.Path, CodeResultType.Repository => App.CodeResultType.Repository,
        CodeResultType.Symbol => App.CodeResultType.Symbol, _ => throw ApiNumbers.Invalid()
    };
    private static CodeResultType ToPublic(App.CodeResultType value) => value switch
    {
        App.CodeResultType.File => CodeResultType.File, App.CodeResultType.Path => CodeResultType.Path, App.CodeResultType.Repository => CodeResultType.Repository,
        App.CodeResultType.Symbol => CodeResultType.Symbol, _ => throw ApiNumbers.Invalid()
    };
}
