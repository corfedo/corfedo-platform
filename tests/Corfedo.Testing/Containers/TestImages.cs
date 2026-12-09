namespace Corfedo.Testing.Containers;

/// <summary>Pinned images of the services that tests provision with Testcontainers.</summary>
public static class TestImages
{
    public const string Postgres = "postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328";
    public const string Keycloak = "quay.io/keycloak/keycloak:26.7.4@sha256:82a77884f3af238beab1e7afd63b5f530e1b5c0590bd7aa60b40a40463e29b2c";
    /// <summary>The S3-compatible server of the storage tests, a maintained MinIO fork.</summary>
    public const string Silo = "pgsty/silo:RELEASE.2026-11-12T00-00-00Z@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329";
    public const string Nginx = "nginx:1.30.5-alpine@sha256:0985e772fb9f729e6fa0980da05fca5d9c468e870eed43071545afa9d2e27d94";
}
