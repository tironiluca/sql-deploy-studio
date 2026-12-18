using System.Collections.Concurrent;

namespace SqlDeploy.Api.Services;

public sealed class ConnectedLogUsers
{
    private readonly ConcurrentDictionary<string,Guid> connections=new();
    public Guid[] UserIds=>connections.Values.Distinct().ToArray();
    public void Connect(string connectionId,Guid userId)=>connections[connectionId]=userId;
    public void Disconnect(string connectionId)=>connections.TryRemove(connectionId,out _);
}
