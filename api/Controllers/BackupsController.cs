using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/backups"),Authorize(Policy="CanAdminister")]
public sealed class BackupsController(AppDbContext db,ManagedBackupService service):ControllerBase
{
    public sealed record RecoveryRequest(string Passphrase);
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)=>Ok(new{items=(await db.ManagedBackups.AsNoTracking().OrderByDescending(b=>b.CreatedAtUtc).Take(200).ToArrayAsync(ct)).Select(View),evidence=(await db.BackupRecoveryEvidence.AsNoTracking().OrderByDescending(e=>e.CreatedAtUtc).Take(200).ToArrayAsync(ct)).Select(e=>new{e.Id,e.BackupId,e.ActorUserId,e.Outcome,e.CredentialsDecrypted,e.MigrationFiles,e.BackupSha256,createdAtUtc=DateTime.SpecifyKind(e.CreatedAtUtc,DateTimeKind.Utc)})});
    private object View(ManagedBackup backup)=>new{backup.Id,backup.ActorUserId,backup.Status,backup.Sha256,backup.Bytes,createdAtUtc=DateTime.SpecifyKind(backup.CreatedAtUtc,DateTimeKind.Utc),archiveAvailable=System.IO.File.Exists(service.PathFor(backup.Id))};
    [HttpPost]
    public async Task<IActionResult> Create(RecoveryRequest request,CancellationToken ct)
    {
        try{var backup=await service.CreateAsync(db.ActorUserId!.Value,request.Passphrase,ct);db.AuditEvents.Add(new(){Action="CreateManagedBackup",ResourceType="ManagedBackup",ResourceId=backup.Id.ToString()});await db.SaveChangesAsync(ct);return Ok(View(backup));}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception){return BadRequest(new{message="Backup creation failed. Check the passphrase length, supported size and host file permissions."});}
    }
    [HttpPost("{id:guid}/exercise")]
    public async Task<IActionResult> Exercise(Guid id,RecoveryRequest request,CancellationToken ct)
    {
        var backup=await db.ManagedBackups.AsNoTracking().SingleOrDefaultAsync(b=>b.Id==id && b.Status=="Ready",ct);if(backup is null)return NotFound();
        try{var evidence=await service.ExerciseAsync(id,db.ActorUserId!.Value,request.Passphrase,ct);db.AuditEvents.Add(new(){Action="VerifyManagedRecovery",ResourceType="ManagedBackup",ResourceId=id.ToString()});await db.SaveChangesAsync(ct);return Ok(evidence);}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception){db.BackupRecoveryEvidence.Add(new(){BackupId=id,ActorUserId=db.ActorUserId!.Value,Outcome="Failed",BackupSha256=backup.Sha256});await db.SaveChangesAsync(ct);return BadRequest(new{message="Recovery rehearsal failed. Check the archive, passphrase, credential integrity and host file permissions."});}
    }
    [HttpGet("{id:guid}/archive")]
    public async Task<IActionResult> Archive(Guid id,CancellationToken ct)
    {
        var backup=await db.ManagedBackups.AsNoTracking().SingleOrDefaultAsync(b=>b.Id==id && b.Status=="Ready",ct);if(backup is null || !System.IO.File.Exists(service.PathFor(id)))return NotFound();var info=new FileInfo(service.PathFor(id));if(info.Length!=backup.Bytes)return Conflict(new{message="The encrypted archive length changed."});
        var bytes=await System.IO.File.ReadAllBytesAsync(service.PathFor(id),ct);if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()!=backup.Sha256)return Conflict(new{message="The encrypted archive hash changed."});return File(bytes,"application/octet-stream",id.ToString("N")+".sdbak");
    }
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var backup=await db.ManagedBackups.SingleOrDefaultAsync(b=>b.Id==id);if(backup is null)return NotFound();if(backup.Status=="Preparing")return Conflict(new{message="The backup is still being prepared."});var path=ManagedBackupService.BoundPath(service.Root,id.ToString("N")+".sdbak");if(System.IO.File.Exists(path))System.IO.File.Delete(path);backup.Status="Deleted";db.AuditEvents.Add(new(){Action="DeleteManagedBackupArchive",ResourceType="ManagedBackup",ResourceId=id.ToString()});await db.SaveChangesAsync();return NoContent();
    }
}
