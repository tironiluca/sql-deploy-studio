using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
namespace SqlDeploy.Api.Hubs {
  [Authorize(Policy = "ApplicationAccess")]
  public class LogsHub(Services.WorkspaceAccess access,Services.ConnectedLogUsers? connected=null) : Hub {
    public override async Task OnConnectedAsync() {
      if (access.UserId == Guid.Empty) throw new HubException("An authenticated workspace identity is required.");
      await Groups.AddToGroupAsync(Context.ConnectionId, "user:" + access.UserId);
      connected?.Connect(Context.ConnectionId,access.UserId);
      await base.OnConnectedAsync();
    }
    public override Task OnDisconnectedAsync(Exception? exception){connected?.Disconnect(Context.ConnectionId);return base.OnDisconnectedAsync(exception);}
  }
}
