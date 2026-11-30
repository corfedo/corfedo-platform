using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Corfedo.Testing.Application.Engine;

/// <summary>Schema version 1 <c>Dependencies</c> payloads in the engine's documented shape.</summary>
public static class DependencyPayloads
{
    /// <summary>
    /// A payload produced by the engine: a <c>corfedo-deps</c> golden payload; <c>outcomes</c>, an indexer build with non-UTF-8,
    /// oversized, malformed, unsupported and parsed dependency files; or <c>budget</c>, an indexer build of two npm v3 lockfiles
    /// with 55,000 packages each and a package.json, whose second lockfile does not fit the 16 MiB evidence budget. The 13 MB
    /// <c>budget</c> payload is stored Brotli-compressed as <c>budget.json.br</c>. The <c>pulumi</c> golden is from
    /// engine commit <c>f7a9dc0</c> (<c>crates/corfedo-deps/tests/golden/</c>), like every golden copy.
    /// </summary>
    public static JsonObject Engine(string name)
    {
        var assembly = typeof(DependencyPayloads).Assembly;
        var resource = $"Corfedo.Testing.Application.Engine.Payloads.{name}.json";
        using var stream = assembly.GetManifestResourceStream(resource) is { } plain ? plain
            : assembly.GetManifestResourceStream(resource + ".br") is { } compressed ? new BrotliStream(compressed, CompressionMode.Decompress)
            : throw new ArgumentException($"No engine payload named {name}.", nameof(name));
        return (JsonObject)JsonNode.Parse(stream)!;
    }

    public static JsonObject Empty() => (JsonObject)JsonNode.Parse("""
        { "schema_version": 1, "files": [], "packages": [], "requirements": [], "hashes": [], "published": [], "contexts": [] }
        """)!;

    /// <summary>
    /// A malformed manifest, a go.sum, an npm lockfile installing two versions of lodash and a git package, and the package.json
    /// beside it. One lockfile requirement stays unresolved; go.sum and the lockfile state hashes.
    /// </summary>
    public static JsonObject Sample() => (JsonObject)JsonNode.Parse("""
        {
          "schema_version": 1,
          "files": [
            { "path": "bad/package.json", "ecosystem": "npm", "kind": "manifest", "format": "package-json", "bytes": 12, "outcome": "malformed", "code": "syntax" },
            { "path": "go.sum", "ecosystem": "go", "kind": "checksums", "format": "go-sum", "bytes": 120, "outcome": "parsed", "code": null },
            { "path": "package-lock.json", "ecosystem": "npm", "kind": "lockfile", "format": "npm-lock-v3", "bytes": 2048, "outcome": "parsed", "code": null },
            { "path": "package.json", "ecosystem": "npm", "kind": "manifest", "format": "package-json", "bytes": 256, "outcome": "parsed", "code": null }
          ],
          "packages": [
            { "file": 2, "ecosystem": "npm", "namespace": null, "name": "lodash", "version": "4.17.21", "location": "node_modules/lodash", "directory": null,
              "dep_kind": "runtime", "is_direct": true, "source_kind": null, "source": null, "reference_kind": "version", "reference": null, "contexts": [] },
            { "file": 2, "ecosystem": "npm", "namespace": null, "name": "lodash", "version": "4.17.20", "location": "node_modules/a/node_modules/lodash", "directory": null,
              "dep_kind": "runtime", "is_direct": false, "source_kind": null, "source": null, "reference_kind": "version", "reference": null, "contexts": [] },
            { "file": 2, "ecosystem": "npm", "namespace": null, "name": "a", "version": "1.0.0", "location": "node_modules/a", "directory": null,
              "dep_kind": "dev", "is_direct": true, "source_kind": "git", "source": "https://github.com/x/a.git", "reference_kind": "commit",
              "reference": "4c129667e3a3f4f8d6d4c0b2d9c6f0a1b2c3e88f", "contexts": [] }
          ],
          "requirements": [
            { "file": 2, "from": null, "ecosystem": "npm", "namespace": null, "name": "lodash", "constraint": "^4.17.21", "dep_kind": "runtime",
              "resolved_to": 0, "resolution": "lockfile_path", "source_kind": "registry", "source": null, "reference_kind": "range", "reference": null, "context": null,
              "strength": "strict", "version": null, "supplied": null, "condition": null, "gap": null },
            { "file": 2, "from": 2, "ecosystem": "npm", "namespace": null, "name": "lodash", "constraint": "4.17.20", "dep_kind": "runtime",
              "resolved_to": 1, "resolution": "lockfile_path", "source_kind": "registry", "source": null, "reference_kind": "version", "reference": null, "context": null,
              "strength": "strict", "version": "4.17.20", "supplied": null, "condition": null, "gap": null },
            { "file": 2, "from": 2, "ecosystem": "npm", "namespace": null, "name": "left-pad", "constraint": "^1.3.0", "dep_kind": "optional",
              "resolved_to": null, "resolution": null, "source_kind": "registry", "source": null, "reference_kind": "range", "reference": null, "context": null,
              "strength": "strict", "version": null, "supplied": null, "condition": null, "gap": null },
            { "file": 3, "from": null, "ecosystem": "npm", "namespace": null, "name": "a", "constraint": "github:x/a#main", "dep_kind": "dev",
              "resolved_to": null, "resolution": null, "source_kind": "git", "source": "https://github.com/x/a", "reference_kind": "symbolic", "reference": "main", "context": null,
              "strength": null, "version": null, "supplied": null, "condition": null, "gap": null }
          ],
          "hashes": [
            { "file": 1, "package": null, "requirement": null, "name": "github.com/x/lib", "version": "v1.2.0", "kind": "go-module-h1",
              "algorithm": "sha256", "value": "h1:K4u0P6D4jC2Qm7Y3+zZ8Zg5vI7Zp3x0Q9b7p6Yy1x2w=" },
            { "file": 1, "package": null, "requirement": null, "name": "github.com/x/lib", "version": "v1.2.0", "kind": "go-mod-h1",
              "algorithm": "sha256", "value": "h1:Zm9vYmFyYmF6cXV4cXV1eGNvcmdlZ3JhdWx0Z2FycGx5PQ=" },
            { "file": 2, "package": 0, "requirement": null, "name": null, "version": null, "kind": "npm-integrity",
              "algorithm": "sha512", "value": "sha512-v2kDEe57lecTulaDIuNTPy3Ry4gLGJ6Z1O3vE1krgXZNrsQ+LFTGHVxVjcXPs17LhbZVGedAJv8XZ1tvj5FvSg==" },
            { "file": 2, "package": 0, "requirement": null, "name": null, "version": null, "kind": "npm-integrity",
              "algorithm": "sha1", "value": "sha1-4aKmCzUKhVF4Q4fZqUyJzK6tSHk=" }
          ],
          "published": [ { "file": 3, "ecosystem": "npm", "namespace": null, "name": "web", "source": "manifest_name" } ],
          "contexts": []
        }
        """)!;
}
