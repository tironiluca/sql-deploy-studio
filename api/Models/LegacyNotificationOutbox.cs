namespace SqlDeploy.Api.Models;

public sealed class LegacyNotificationOutbox
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Channel { get; init; } = "";
    public string PayloadSha256 { get; init; } = "";
    public string EncryptedPayload { get; init; } = "";
    public string Status { get; set; } = "Pending";
    public int AttemptCount { get; set; }
    public string AttemptsJson { get; set; } = "[]";
    public string? ClaimNonce { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}
