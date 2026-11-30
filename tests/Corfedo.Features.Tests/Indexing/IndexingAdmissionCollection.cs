namespace Corfedo.Features.Tests.Indexing;

// These tests assert process-wide admission limits or coordinate multiple claims against the process-wide production ingress gate.
[CollectionDefinition("Indexing admission", DisableParallelization = true)]
public sealed class IndexingAdmissionCollection;
