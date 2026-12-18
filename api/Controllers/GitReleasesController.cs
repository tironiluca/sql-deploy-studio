using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/git-releases")]
public sealed class GitReleasesController(AppDbContext db,CryptoService crypto,MigrationParser parser,IWebHostEnvironment environment,IConfiguration configuration,IDbContextFactory<AppDbContext> factory) : ControllerBase
{
    private readonly GitReleaseService git=new(configuration);
    private async Task Recheck(Guid credentialId,string revision,WorkspacePermission permission) {
        await using var current=await factory.CreateDbContextAsync();await ExecutionAccess.ApplyAsync(current,db.ActiveWorkspace,db.ActorUserId,permission);
        if(!await current.RepositoryCredentials.AnyAsync(c=>c.Id==credentialId && !c.Disabled && c.Revision==revision))throw new UnauthorizedAccessException("The repository credential or execution grant changed.");
    }
    private async Task<RepositoryCredential> Credential(Guid id,string? revision=null) {
        var credential=await db.RepositoryCredentials.SingleOrDefaultAsync(c=>c.Id==id && !c.Disabled) ?? throw new UnauthorizedAccessException("The repository credential is unavailable.");
        GitReleaseService.ValidateUrl(credential.RepositoryUrl);
        if(revision is not null && credential.Revision!=revision)throw new InvalidOperationException("The repository credential changed. Prepare a new reviewed delivery.");
        await db.RecordCredentialUseAsync(credential.Id,"UseGitReleaseCredential");return credential;
    }
    public sealed record ImportRequest(Guid CredentialId,string Commit,string ManifestPath="release.json");
    [HttpPost("import")]
    public async Task<IActionResult> Import(ImportRequest request)
    {
        var submission=await ApiIdempotency.BeginAsync(db,HttpContext,"git-import",request);
        string? temporary=null;
        try {
            if(submission.ReplayId is {} previous){var saved=await ReleaseService.GetAsync(db,previous);return Ok(new{saved.Id,saved.Name,saved.Sha256,sourceRevision=ReleaseService.Read(saved).SourceRevision});}
            var credential=await Credential(request.CredentialId);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var captured=await git.ReadPinnedAsync(credential.RepositoryUrl,request.Commit,request.ManifestPath,crypto.Decrypt(credential.EncryptedSecret),timeout.Token);
            await Recheck(credential.Id,credential.Revision,WorkspacePermission.Deploy);
            temporary=Path.Combine(Path.GetTempPath(),"sqldeploy-import-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temporary);
            foreach(var file in captured.Files)await System.IO.File.WriteAllTextAsync(Path.Combine(temporary,file.Path),file.Content,new UTF8Encoding(false),timeout.Token);
            var release=await ReleaseService.FreezeAsync(db,parser,temporary,captured.Manifest.Release with {SourceRevision="git:"+credential.RepositoryUrl+"@"+request.Commit.ToLowerInvariant()+"#"+request.ManifestPath});
            var actual=await submission.CommitAsync(release.Id);if(actual!=release.Id)release=await ReleaseService.GetAsync(db,actual);
            return Ok(new{release.Id,release.Name,release.Sha256,sourceRevision=ReleaseService.Read(release).SourceRevision});
        }catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(JsonException){return BadRequest(new{message="The pinned release manifest has an invalid JSON shape."});}
        finally{if(temporary is not null)try{Directory.Delete(temporary,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    public sealed record SelectedMigration(string File,string Revision);
    public sealed record PrepareRequest(Guid CredentialId,string BaseCommit,string TargetBranch,string Title,SelectedMigration[] Files);
    [HttpPost("reviews")]
    public async Task<IActionResult> Prepare(PrepareRequest request)
    {
        try {
            GitReleaseService.ValidateCommit(request.BaseCommit);GitReleaseService.ValidateBranch(request.TargetBranch);
            if(string.IsNullOrWhiteSpace(request.Title) || request.Title.Length>200 || request.Title.Any(char.IsControl) || request.Files is not {Length:>0 and <=200})return BadRequest(new{message="Choose 1–200 unchanged migrations and a review title of at most 200 characters."});
            var credential=await Credential(request.CredentialId);GitReleaseService.PullRequestEndpoint(credential.RepositoryUrl);
            var files=new List<GitMigrationFile>();var path=db.MigrationPath(environment.ContentRootPath);
            lock(MigrationParser.FileAccessLock) {
                var metadata=MigrationMetadataStore.Read(path);
                foreach(var item in request.Files.DistinctBy(f=>f.File,StringComparer.OrdinalIgnoreCase)) {
                    GitReleaseService.ValidatePath(item.File);
                    if(item.File.Contains('/') || !item.File.EndsWith(".sql",StringComparison.OrdinalIgnoreCase))return BadRequest(new{message="Select workspace SQL migration file names."});
                    var full=Path.Combine(path,item.File);if(!System.IO.File.Exists(full))return NotFound();
                    var content=System.IO.File.ReadAllText(full);
                    if(MigrationMetadataStore.Revision(content,metadata.GetValueOrDefault(item.File) ?? MigrationMetadata.Empty)!=item.Revision)return Conflict(new{message="A selected migration changed. Refresh before preparing the review branch."});
                    files.Add(new("migrations/"+item.File,content));
                }
            }
            var manifest=new GitReleaseManifest(1,files.Select(f=>new GitFileReference(f.Path,ReleaseService.Hash(f.Content))).ToArray(),new FreezeReleaseRequest(request.Title.Trim()));
            files.Add(new("sql-deploy/release.json",JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true})));
            var json=JsonSerializer.Serialize(files);if(json.Length>8_000_000)return BadRequest(new{message="Selected migration payload exceeds 8 MB."});
            var delivery=new GitDelivery{ActorUserId=db.ActorUserId!.Value,CredentialId=credential.Id,CredentialRevision=credential.Revision,RepositoryUrl=credential.RepositoryUrl,
                BaseCommit=request.BaseCommit.ToLowerInvariant(),TargetBranch=request.TargetBranch,Title=request.Title.Trim(),EncryptedFilesJson=crypto.Encrypt(json),Fingerprint=ReleaseService.Hash(json)};
            delivery.ReviewBranch="sql-deploy/review/"+delivery.Id.ToString("N");db.GitDeliveries.Add(delivery);await db.SaveChangesAsync();return Ok(View(delivery));
        }catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
    }
    [HttpGet("reviews")]
    public async Task<IActionResult> Reviews()=>Ok((await db.GitDeliveries.AsNoTracking().OrderByDescending(d=>d.CreatedAtUtc).Take(100).ToArrayAsync()).Select(View));
    public sealed record PublishRequest(string Fingerprint);
    [HttpPost("reviews/{id:guid}/publish")]
    public async Task<IActionResult> Publish(Guid id,PublishRequest request)
    {
        var delivery=await db.GitDeliveries.SingleOrDefaultAsync(d=>d.Id==id);if(delivery is null)return NotFound();
        if(delivery.Fingerprint!=request.Fingerprint)return Conflict(new{message="Review the frozen migration payload before publishing."});
        var claim=Guid.NewGuid();var now=DateTime.UtcNow;
        try {
            var credential=await Credential(delivery.CredentialId,delivery.CredentialRevision);
            if(credential.RepositoryUrl!=delivery.RepositoryUrl)return Conflict(new{message="Repository binding changed. Prepare a new delivery."});
            if(delivery.Status=="Published")return Ok(View(delivery));
            if(await db.GitDeliveries.Where(d=>d.Id==id && (d.Status!="Publishing" || d.UpdatedAtUtc<now.AddMinutes(-5))).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"Publishing").SetProperty(d=>d.ClaimId,claim).SetProperty(d=>d.UpdatedAtUtc,now))!=1)return Conflict(new{message="This delivery is already publishing. Check its recorded status before retrying."});
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var files=JsonSerializer.Deserialize<GitMigrationFile[]>(crypto.Decrypt(delivery.EncryptedFilesJson))!;
            var token=crypto.Decrypt(credential.EncryptedSecret);
            var commit=await git.PublishBranchAsync(delivery.RepositoryUrl,delivery.BaseCommit,delivery.ReviewBranch,files,delivery.Title+"\n\nSQL-Deploy-Delivery: "+delivery.Id,delivery.CreatedAtUtc,token,timeout.Token,expectedTargetBranch:delivery.TargetBranch,beforePush:()=>Recheck(credential.Id,credential.Revision,WorkspacePermission.Deploy|WorkspacePermission.ManageConnections));
            await Recheck(credential.Id,credential.Revision,WorkspacePermission.Deploy|WorkspacePermission.ManageConnections);
            using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(60)};
            var url=await GitReleaseService.OpenPullRequestAsync(http,delivery.RepositoryUrl,delivery.ReviewBranch,delivery.TargetBranch,delivery.Title,token,timeout.Token);
            if(await db.GitDeliveries.Where(d=>d.Id==id && d.ClaimId==claim).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"Published").SetProperty(d=>d.CommitSha,commit).SetProperty(d=>d.PullRequestUrl,url).SetProperty(d=>d.UpdatedAtUtc,DateTime.UtcNow))!=1)throw new InvalidOperationException("The delivery claim changed. Inspect the recorded branch and PR before retrying.");
            db.AuditEvents.Add(new(){ActorUserId=db.ActorUserId,Action="PublishGitReviewBranch",ResourceType="GitDelivery",ResourceId=id.ToString()});await db.SaveChangesAsync();
            delivery.Status="Published";delivery.CommitSha=commit;delivery.PullRequestUrl=url;return Ok(View(delivery));
        }catch(UnauthorizedAccessException) {
            await db.GitDeliveries.Where(d=>d.Id==id && d.ClaimId==claim).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"RetryRequired").SetProperty(d=>d.UpdatedAtUtc,DateTime.UtcNow));throw;
        }catch(Exception ex) when(ex is InvalidOperationException or HttpRequestException or OperationCanceledException) {
            await db.GitDeliveries.Where(d=>d.Id==id && d.ClaimId==claim).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"RetryRequired").SetProperty(d=>d.UpdatedAtUtc,DateTime.UtcNow));
            return BadRequest(new{message=ex is InvalidOperationException?ex.Message:"Git delivery was interrupted. The review branch may exist; retry this same delivery ID after checking status."});
        }
    }
    private static object View(GitDelivery d)=>new{d.Id,d.Fingerprint,d.RepositoryUrl,d.BaseCommit,d.TargetBranch,d.ReviewBranch,d.Title,d.Status,d.CommitSha,d.PullRequestUrl,d.CreatedAtUtc};
}
