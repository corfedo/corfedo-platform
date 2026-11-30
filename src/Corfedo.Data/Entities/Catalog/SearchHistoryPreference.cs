namespace Corfedo.Data.Entities.Catalog;

/// <summary>
/// An actor's search history preference, shared by every workspace of the actor. An actor without a row keeps history and has no watermark.
/// </summary>
public sealed class SearchHistoryPreference
{
    public Guid ActorId { get; set; }
    public bool KeepSearchHistory { get; set; }
    /// <summary>When the actor last turned search history off. Listing shows only entries submitted after it; null shows every entry.</summary>
    public DateTimeOffset? SearchHistoryClearedAt { get; set; }
}
