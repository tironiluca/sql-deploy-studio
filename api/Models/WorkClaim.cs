namespace SqlDeploy.Api.Models;

// One leased unit of background work, shared by every process on a metadata
// store. A row exists only while work is claimed or after its owner died; an
// expired row is replaced in place by the next owner.
public sealed class WorkClaim
{
    public string Resource { get; set; } = "";
    // Identifies one acquisition, not one process: writes fenced with an old
    // token fail even when the same process claims the resource again.
    public string Token { get; set; } = "";
    public string Owner { get; set; } = "";
    public DateTime AcquiredAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
}
