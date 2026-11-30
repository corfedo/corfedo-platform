namespace Corfedo.Testing.Hosting.EndToEnd;

public sealed record EngineTestInputs(string Image, string ContainerHost, string WorkspaceRoot)
{
    public static EngineTestInputs Read()
    {
        static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Explicit engine end-to-end test requires {name}. Supply the engine image and Docker host workspace settings.");
        return new EngineTestInputs(Required("CORFEDO_TEST_ENGINE_IMAGE"), Required("CORFEDO_TEST_CONTAINER_HOST"), Required("CORFEDO_TEST_CONTAINER_WORKSPACE"));
    }
}
