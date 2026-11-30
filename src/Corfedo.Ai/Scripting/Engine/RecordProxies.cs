using System.Collections.Concurrent;
using Corfedo.Tools.Records;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace Corfedo.Ai.Scripting.Engine;

/// <summary>
/// Wraps a parsed script record so that reading a field its record type does not declare throws a <c>TypeError</c> naming the type and its
/// fields. Declared fields, including absent optional ones, and inherited properties read as usual. The check runs in the engine, not as a
/// JavaScript <c>Proxy</c>, which costs about fifteen times as much over thousands of items.
/// </summary>
internal sealed class RecordProxies(Jint.Engine engine)
{
    private static readonly ConcurrentDictionary<Type, Shape> Shapes = new();

    public JsValue Seal(JsValue value, Type? record) => record is null ? value : Seal(value, Shape.Of(record));

    private JsValue Seal(JsValue value, Shape shape)
    {
        if (value is JsArray array)
        {
            for (uint i = 0; i < array.Length; i++) array.Set(i, Seal(array.Get(i), shape));
            return array;
        }
        if (value is not ObjectInstance item) return value;
        foreach (var (name, nested) in shape.Nested)
            if (item.Get(name) is { } field && !field.IsUndefined()) item.Set(name, Seal(field, nested));
        return engine.Advanced.CreateProxy(item, shape.Handler);
    }

    private sealed class Shape
    {
        public required ProxyHandler Handler { get; init; }
        public required List<(string Name, Shape Shape)> Nested { get; init; }

        public static Shape Of(Type record) => Shapes.GetOrAdd(record, type =>
        {
            var declared = RecordDeclarations.Of(type).Single(x => x.Type == type);
            var shape = new Shape { Handler = new Fields(type.Name, [.. declared.Fields.Select(x => x.Name)]), Nested = [] };
            // Record graphs are trees; a record type holds each nested type at most once on a path.
            shape.Nested.AddRange(declared.Fields.Where(x => x.Record is not null).Select(x => (x.Name, Of(x.Record!))));
            return shape;
        });
    }

    private sealed class Fields(string type, HashSet<string> fields) : ProxyHandler
    {
        private readonly string _list = string.Join(", ", fields);

        public override JsValue? Get(ObjectInstance target, JsValue property, JsValue receiver)
        {
            if (property is JsSymbol) return null;
            var name = property.ToString();
            if (fields.Contains(name) || target.HasProperty(property) || name is "then" or "toJSON") return null;
            throw new JavaScriptException(target.Engine.Intrinsics.TypeError, $"{type} has no field \"{name}\"; fields: {_list}");
        }
    }
}
