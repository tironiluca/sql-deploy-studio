using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DurableNotificationTests
{
    private sealed class LegacyHttp : HttpMessageHandler,IHttpClientFactory
    {
        public System.Net.HttpStatusCode Status {get;set;}=System.Net.HttpStatusCode.InternalServerError;
        public List<string> Keys {get;}=[];
        public HttpClient CreateClient(string name)=>new(this,false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){Keys.Add(request.Headers.GetValues("Idempotency-Key").Single());return Task.FromResult(new HttpResponseMessage(Status));}
    }
    [Fact]
    public async Task LegacyChannelsRouteTransactionalEventsAndRetainRetryAttempts()
    {
        using var factory=new TestAppDb();var crypto=TestAppDb.NewCrypto();using var http=new LegacyHttp();var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Notifications:WebhookUrl","https://legacy.example.test/private-secret"}}).Build();
        var service=new NotificationService(config,http,factory,crypto);var record=new NotificationRecord{WorkspaceId="legacy",Kind=NotificationKinds.DeploymentFinished,ResourceId=Guid.NewGuid(),State="Failed",DedupeKey="stable-legacy-key"};
        await using(var seed=factory.CreateDbContext()){seed.NotificationRecords.Add(record);await seed.SaveChangesAsync();}
        var router=new NotificationDeliveryWorker(factory,crypto,new Transport(),NullLogger<NotificationDeliveryWorker>.Instance,service);await router.RunOnceAsync(DateTime.UtcNow);service.QueuePersistedLegacy(record);
        await using(var check=factory.CreateDbContext()){var pending=await check.LegacyNotificationOutbox.SingleAsync();Assert.DoesNotContain("Failed",pending.EncryptedPayload);}
        var worker=new LegacyNotificationWorker(factory,crypto,service,NullLogger<LegacyNotificationWorker>.Instance);var now=DateTime.UtcNow;await worker.RunOnceAsync(now);http.Status=System.Net.HttpStatusCode.OK;worker=new(factory,crypto,service,NullLogger<LegacyNotificationWorker>.Instance);await worker.RunOnceAsync(now.AddMinutes(1));Assert.Equal(2,http.Keys.Count);Assert.Equal(http.Keys[0],http.Keys[1]);
        await using(var check=factory.CreateDbContext()){var delivery=await check.LegacyNotificationOutbox.SingleAsync();Assert.Equal("Delivered",delivery.Status);Assert.Equal(2,delivery.AttemptCount);Assert.DoesNotContain("secret",delivery.AttemptsJson);}
    }
    [Fact]
    public async Task RollbackDoesNotLeaveAnOrphanedNotification()
    {
        using var factory=new TestAppDb();await using(var db=factory.CreateDbContext()){await using var transaction=await db.Database.BeginTransactionAsync();db.Deployments.Add(new(){Status="Failed"});await db.SaveChangesAsync();Assert.Single(await db.NotificationRecords.ToArrayAsync());await transaction.RollbackAsync();}
        await using var check=factory.CreateDbContext();Assert.Empty(await check.NotificationRecords.ToArrayAsync());Assert.Empty(await check.Deployments.ToArrayAsync());
    }
    private sealed class Transport : IScopedNotificationTransport
    {
        public bool Fail {get;set;}
        public List<Guid> Sent {get;}=[];
        public Task SendAsync(string channel,string destination,NotificationEvent payload,Guid deliveryId,CancellationToken ct){Sent.Add(deliveryId);if(Fail)throw new InvalidOperationException("Do not store this endpoint secret or native error");Assert.DoesNotContain("secret",payload.Message);return Task.CompletedTask;}
    }
    [Fact]
    public async Task RetryExhaustionAndAnExplicitNewBudgetPreserveAttemptNumbers()
    {
        using var factory=new TestAppDb();var crypto=TestAppDb.NewCrypto();var user=new AppUser{IdentityKey="test:reader"};var scope="user:"+user.Id;var target=new Target{WorkspaceId=scope};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,target,new NotificationSubscription{WorkspaceId=scope,UserId=user.Id,Channel="Email",EncryptedDestination=crypto.Encrypt("reader@example.test"),CreatedAtUtc=DateTime.UtcNow.AddDays(-1)},new Deployment{WorkspaceId=scope,TargetIds=[target.Id],Status="Failed"});await seed.SaveChangesAsync();}
        var transport=new Transport{Fail=true};var worker=new NotificationDeliveryWorker(factory,crypto,transport,NullLogger<NotificationDeliveryWorker>.Instance);var now=DateTime.UtcNow;for(var i=0;i<6;i++)await worker.RunOnceAsync(now.AddMinutes(i*10));Assert.Equal(5,transport.Sent.Count);
        await using(var budget=factory.CreateDbContext()){var delivery=await budget.NotificationDeliveries.SingleAsync();Assert.Equal("Failed",delivery.Status);delivery.Status="Pending";delivery.MaxAttempts+=5;await budget.SaveChangesAsync();}
        transport.Fail=false;Assert.Equal(1,await worker.RunOnceAsync(now.AddHours(2)));await using var check=factory.CreateDbContext();Assert.Equal(6,(await check.NotificationDeliveryAttempts.MaxAsync(a=>a.Number)));Assert.Equal("Delivered",(await check.NotificationDeliveries.SingleAsync()).Status);
    }
    [Fact]
    public async Task OutboxRoutingSurvivesRestartRetriesAndDeduplicatesBusinessTransitions()
    {
        using var factory=new TestAppDb();var crypto=TestAppDb.NewCrypto();var user=new AppUser{IdentityKey="test:reader"};var scope="user:"+user.Id;var target=new Target{WorkspaceId=scope,Environment="dev"};var subscription=new NotificationSubscription{WorkspaceId=scope,UserId=user.Id,Channel="Email",EncryptedDestination=crypto.Encrypt("reader@example.test"),CreatedAtUtc=DateTime.UtcNow.AddDays(-1)};var deployment=new Deployment{WorkspaceId=scope,TargetIds=[target.Id],Status="Failed"};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,target,subscription,deployment);await seed.SaveChangesAsync();Assert.Single(await seed.NotificationRecords.ToArrayAsync());}
        var transport=new Transport{Fail=true};var now=DateTime.UtcNow;var worker=new NotificationDeliveryWorker(factory,crypto,transport,NullLogger<NotificationDeliveryWorker>.Instance);
        Assert.Equal(0,await worker.RunOnceAsync(now));Guid deliveryId;
        await using(var check=factory.CreateDbContext()){var delivery=await check.NotificationDeliveries.SingleAsync();deliveryId=delivery.Id;Assert.Equal("Pending",delivery.Status);Assert.Equal(1,delivery.AttemptCount);Assert.Equal("RetryableFailure",(await check.NotificationDeliveryAttempts.SingleAsync()).Outcome);Assert.DoesNotContain("secret",System.Text.Json.JsonSerializer.Serialize(await check.NotificationDeliveryAttempts.ToArrayAsync()));}
        transport.Fail=false;worker=new(factory,crypto,transport,NullLogger<NotificationDeliveryWorker>.Instance);Assert.Equal(1,await worker.RunOnceAsync(now.AddMinutes(1)));Assert.Equal(new[]{deliveryId,deliveryId},transport.Sent);
        await using(var duplicate=factory.CreateDbContext()){duplicate.AddNotification(scope,"Deployment",deployment.Id,NotificationKinds.DeploymentFinished,"Failed");await duplicate.SaveChangesAsync();}
        Assert.Equal(0,await worker.RunOnceAsync(now.AddMinutes(2)));await using var final=factory.CreateDbContext();Assert.Single(await final.NotificationDeliveries.ToArrayAsync());Assert.Equal(2,await final.NotificationDeliveryAttempts.CountAsync());
    }
    [Fact]
    public async Task RevokedMembershipSuppressesDeliveryBeforeExternalSend()
    {
        using var factory=new TestAppDb();var crypto=TestAppDb.NewCrypto();var user=new AppUser{IdentityKey="test:reader"};var project=new Project();var scope="project:"+project.Id;var target=new Target{WorkspaceId=scope};var membership=new ProjectMembership{ProjectId=project.Id,UserId=user.Id,Permissions=WorkspacePermission.View|WorkspacePermission.Query};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,project,target,membership,new NotificationSubscription{WorkspaceId=scope,UserId=user.Id,Channel="Email",CreatedAtUtc=DateTime.UtcNow.AddDays(-1),EncryptedDestination=crypto.Encrypt("reader@example.test")},new Deployment{WorkspaceId=scope,TargetIds=[target.Id],Status="Failed"});await seed.SaveChangesAsync();seed.Remove(membership);await seed.SaveChangesAsync();}
        var transport=new Transport();var worker=new NotificationDeliveryWorker(factory,crypto,transport,NullLogger<NotificationDeliveryWorker>.Instance);Assert.Equal(0,await worker.RunOnceAsync(DateTime.UtcNow));Assert.Empty(transport.Sent);await using var check=factory.CreateDbContext();Assert.Equal("Suppressed",(await check.NotificationDeliveries.SingleAsync()).Status);
    }
    [Fact]
    public async Task ExpiredClaimsAreRecoveredAndFanoutPagesBeyondTwoHundredSubscriptions()
    {
        using var factory=new TestAppDb();var crypto=TestAppDb.NewCrypto();var user=new AppUser{IdentityKey="test:reader"};var scope="user:"+user.Id;var target=new Target{WorkspaceId=scope};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,target,new Deployment{WorkspaceId=scope,TargetIds=[target.Id],Status="Failed"});for(var i=0;i<201;i++)seed.NotificationSubscriptions.Add(new(){WorkspaceId=scope,UserId=user.Id,CreatedAtUtc=DateTime.UtcNow.AddDays(-1)});await seed.SaveChangesAsync();}
        var transport=new Transport();var worker=new NotificationDeliveryWorker(factory,crypto,transport,NullLogger<NotificationDeliveryWorker>.Instance);var now=DateTime.UtcNow;await worker.RunOnceAsync(now);
        Guid id;await using(var check=factory.CreateDbContext()){Assert.Equal(201,await check.NotificationDeliveries.CountAsync());var delivery=await check.NotificationDeliveries.FirstAsync(d=>d.Status=="Pending");id=delivery.Id;delivery.Status="Delivering";delivery.ClaimNonce="old-worker";delivery.AttemptCount=1;delivery.NextAttemptAtUtc=now.AddDays(-1);delivery.LeaseExpiresAtUtc=now.AddSeconds(-1);check.NotificationDeliveryAttempts.Add(new(){DeliveryId=id,Number=1});await check.SaveChangesAsync();}
        await worker.RunOnceAsync(now.AddMinutes(1));await using var final=factory.CreateDbContext();Assert.Equal("Delivered",(await final.NotificationDeliveries.SingleAsync(d=>d.Id==id)).Status);Assert.Equal("Interrupted",(await final.NotificationDeliveryAttempts.SingleAsync(a=>a.DeliveryId==id && a.Number==1)).Outcome);
    }
}
