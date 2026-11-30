namespace Corfedo.Data.Entities.System;

public sealed class BrowserTicket
{
    public string TicketHash { get; set; } = "";
    public Guid SessionId { get; set; }
    public byte[] ProtectedTicket { get; set; } = [];
    public DateTimeOffset ExpiresAt { get; set; }
}
