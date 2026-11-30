namespace Corfedo.Channel.Api;

// The kind of a symbol result. Impl is a block implementing the type it names, such as a Rust impl block, which declares nothing.
public enum CodeSymbolKind { Function = 1, Method, Class, Interface, Struct, Enum, Variable, Constant, Type, Module, Trait, Macro, Resource, Constructor, Property, Impl }
// The symbol kinds a request selects: every kind of a declaration.
public enum CodeDeclarationKind { Function = 1, Method, Class, Interface, Struct, Enum, Variable, Constant, Type, Module, Trait, Macro, Resource, Constructor, Property }
