using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Models;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task OnlyPlatformAdministratorsCanBackupAndExternalReceiptsRemainScopedReportedEvidence()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Recovery project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Administrator"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            const string passphrase="backup-http-fixture-passphrase";Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/backups",new{passphrase})).StatusCode);Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/backups")).StatusCode);
            response=await alice.PostAsJsonAsync("/api/backups",new{passphrase});Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());var backup=await response.Content.ReadFromJsonAsync<JsonElement>();var id=backup.GetProperty("id").GetGuid();Assert.DoesNotContain(passphrase,backup.GetRawText());(await alice.GetAsync($"/api/backups/{id}/archive")).EnsureSuccessStatusCode();(await alice.PostAsJsonAsync($"/api/backups/{id}/exercise",new{passphrase})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.BadRequest,(await alice.PostAsJsonAsync($"/api/backups/{id}/exercise",new{passphrase="wrong-passphrase"})).StatusCode);(await alice.DeleteAsync($"/api/backups/{id}")).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.NotFound,(await alice.GetAsync($"/api/backups/{id}/archive")).StatusCode);await using(var check=database.CreateDbContext()){Assert.Equal(2,await check.BackupRecoveryEvidence.CountAsync());Assert.Equal("Deleted",(await check.ManagedBackups.SingleAsync()).Status);}
            var target=new Target{WorkspaceId=scope,Environment="prod"};await using(var seed=database.CreateDbContext()){seed.Targets.Add(target);await seed.SaveChangesAsync();}response=await bob.PostAsJsonAsync("/api/external-backups",new{targetId=target.Id,kind="Restore",outcome="Succeeded",jobId="operator-reported-job",artifactSha256=new string('a',64),completedAtUtc=DateTime.UtcNow});response.EnsureSuccessStatusCode();var evidence=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();var receipts=await bob.GetFromJsonAsync<JsonElement>($"/api/external-backups?targetId={target.Id}");Assert.Contains("Operator-reported",receipts.GetProperty("verification").GetString());Assert.Single(receipts.GetProperty("items").EnumerateArray());
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="prod",rules=new PolicyRules(ActionGrants:[])})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync($"/api/external-backups?targetId={target.Id}")).StatusCode);await using var immutable=database.CreateDbContext();immutable.Remove(await immutable.ExternalBackupEvidence.SingleAsync(e=>e.Id==evidence));await Assert.ThrowsAsync<InvalidOperationException>(()=>immutable.SaveChangesAsync());
        }finally{await app.StopAsync();}
    }
}
