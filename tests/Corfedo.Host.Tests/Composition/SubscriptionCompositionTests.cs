using Corfedo.Host.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;
using Corfedo.Work;

namespace Corfedo.Host.Tests.Composition;

/// <summary>
/// The Host's generated subscription list names every subscription of the areas. Every profile that publishes registers each subscription's one
/// definition, so its publish requests the jobs of subscribers other processes run, and no subscription fills up unread: the combined profile,
/// which runs every role, runs every subscription.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SubscriptionCompositionTests
{
    private static readonly EventSubscriptions Subscriptions = (EventSubscriptions)typeof(PlatformHost).Assembly.GetType("Corfedo.Generated.Subscriptions")!
        .GetMethod("Create")!.Invoke(null, null)!;

    [Fact]
    public void The_generated_list_names_every_subscription_once_under_its_area()
    {
        Assert.Equal(
        [
            "events.ai.integrations.installation_revoked",
            "events.fleet.catalog.repository_deletion_requested", "events.fleet.indexing.build_accepted",
            "events.fleet.indexing.build_requested", "events.identity.catalog.repository_deletion_requested",
            "events.indexing.catalog.repository_deletion_requested", "events.integration_delivery.ai.conversation_deleted",
            "events.integration_delivery.integrations.account_unlinked",
            "events.integration_delivery.integrations.link_prompt_update", "events.integrations.access.membership_removed",
            "events.integrations.ai.conversation_deleted", "events.intelligence.catalog.repository_deletion_requested",
            "events.intelligence.indexing.build_accepted", "events.intelligence.serving.repository_build_published",
        ], Subscriptions.All.Select(x => x.Definition.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Publishing_profiles_register_every_subscription_and_the_combined_profile_runs_each()
    {
        var publishing = 0;
        foreach (var declared in CompositionExtensions.DeclaredProfiles<PlatformComposition>())
        {
            var builder = ServingProfiles.Builder(Path.GetTempPath(), declared.Name);
            var manifest = PlatformHost.Configure(builder, declared.Name);
            var definitions = builder.Services.Where(d => d.ServiceType == typeof(JobDefinitionRegistration))
                .Select(d => ((JobDefinitionRegistration)d.ImplementationInstance!).Definition).ToArray();
            if (!manifest.Composes<DurableEvents>())
            {
                Assert.DoesNotContain(definitions, x => x.Key.StartsWith(EventSubscriptions.KeyPrefix, StringComparison.Ordinal));
                continue;
            }
            publishing++;
            // The list's own instance, so every process stores the same policy.
            foreach (var subscription in Subscriptions.All)
                Assert.True(definitions.Count(x => ReferenceEquals(x, subscription.Definition)) == 1, $"{declared.Name}: {subscription.Definition.Key}");
            if (declared.Name != "combined") continue;
            var run = builder.Services.Where(d => d.ServiceType == typeof(LeaseSourceRegistration))
                .Select(d => ((LeaseSourceRegistration)d.ImplementationInstance!).Name).ToHashSet();
            Assert.All(Subscriptions.All, x => Assert.Contains(x.Definition.SourceName, run));
        }
        Assert.True(publishing > 1);
    }
}
