namespace SqlDeploy.Api.Models;

public sealed class NotificationSubscription : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid UserId { get; init; }
    public string Kind { get; set; } = "*";
    public string Channel { get; init; } = "Inbox";
    public string EncryptedDestination { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

// Safe metadata only. The business transition and event are saved in one EF transaction.
public sealed class NotificationRecord : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public string ResourceType { get; init; } = "Deployment";
    public Guid ResourceId { get; init; }
    public string Kind { get; init; } = "";
    public string State { get; init; } = "";
    public string DedupeKey { get; init; } = "";
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? RoutedAtUtc { get; set; }
}

public sealed class NotificationDelivery : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid UserId { get; init; }
    public Guid SubscriptionId { get; init; }
    public Guid EventId { get; init; }
    public string DedupeKey { get; init; } = "";
    public string Status { get; set; } = "Pending";
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public string? ClaimNonce { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? DeliveredAtUtc { get; set; }
    public DateTime? ReadAtUtc { get; set; }
}

public sealed class NotificationDeliveryAttempt
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DeliveryId { get; init; }
    public int Number { get; init; }
    public string Outcome { get; set; } = "Started";
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? FinishedAtUtc { get; set; }
}
