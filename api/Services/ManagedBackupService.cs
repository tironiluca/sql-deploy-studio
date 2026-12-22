using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record BackupFile(string Path,long Bytes,string Sha256);
public sealed record BackupManifest(int FormatVersion,DateTime CreatedAtUtc,BackupFile[] Files);
public sealed record RecoveryResult(int CredentialsDecrypted,int MigrationFiles);

public sealed class ManagedBackupService(IDbContextFactory<AppDbContext> factory,CryptoService crypto,IWebHostEnvironment environment,IConfiguration? configuration=null)
{
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static readonly byte[] Magic=Encoding.ASCII.GetBytes("SQLDEPLOY-BACKUP-1\n");
    private const int MaximumArchive=64*1024*1024,MaximumExpanded=256*1024*1024;
    public string Root=>Path.GetFullPath(configuration?["Backups:Directory"] ?? Path.Combine(environment.ContentRootPath,"ManagedBackups"),environment.ContentRootPath);
    public string PathFor(Guid id)=>Path.Combine(Root,id.ToString("N")+".sdbak");
    private static void Passphrase(string value){if(string.IsNullOrWhiteSpace(value) || value.Length is <12 or >1024)throw new ArgumentException("Use a recovery passphrase of 12–1024 characters.");}
    internal static string BoundPath(string root,string relative)
    {
        var fullRoot=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;var full=Path.GetFullPath(Path.Combine(fullRoot,relative));
        if(!full.StartsWith(fullRoot,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))throw new InvalidOperationException("The archive path is outside its recovery directory.");return full;
    }
    private static bool ValidPath(string path)
    {
        if(path is "metadata.db" or "recovered-key.b64")return true;
        var parts=path.Split('/');if(parts.Length is <2 or >3 || parts.Any(p=>p.Length==0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny([':','\\','\0'])>=0))return false;
        var directory=parts.Length==2 && parts[0]=="Migrations" || parts.Length==3 && parts[0]=="WorkspaceMigrations" && parts[1].Length<=256 && parts[1].All(Uri.IsHexDigit);
        var file=parts[^1];var stem=file.Split('.')[0].ToUpperInvariant();var device=stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length==4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >='1' and <='9';
        return directory && !device && file.IndexOfAny(['*','?','<','>','|','"'])<0 && (file.EndsWith(".sql",StringComparison.OrdinalIgnoreCase) || file==".sql-deploy-metadata.json");
    }
    public async Task<ManagedBackup> CreateAsync(Guid actor,string passphrase,CancellationToken ct)
    {
        Passphrase(passphrase);await Gate.WaitAsync(ct);var record=new ManagedBackup{ActorUserId=actor};var work=BoundPath(Root,"work-"+record.Id.ToString("N"));
        try
        {
            Directory.CreateDirectory(Root);Directory.CreateDirectory(work);
            await using(var db=await factory.CreateDbContextAsync(ct)){db.ManagedBackups.Add(record);await db.SaveChangesAsync(ct);}
            byte[] zipped;
            lock(MigrationParser.FileAccessLock)
            {
                using var source=factory.CreateDbContext();var connection=(SqliteConnection)source.Database.GetDbConnection();var opened=connection.State!=System.Data.ConnectionState.Open;if(opened)connection.Open();
                try{using var destination=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(work,"metadata.db"),Pooling=false}.ToString());destination.Open();connection.BackupDatabase(destination);
                    // The copy includes unused pages, which still hold text that retention removed.
                    using var compact=destination.CreateCommand();compact.CommandText="VACUUM";compact.ExecuteNonQuery();}finally{if(opened)connection.Close();}
                var files=new Dictionary<string,byte[]>(StringComparer.Ordinal){{"metadata.db",ReadBounded(Path.Combine(work,"metadata.db"),MaximumExpanded)},{"recovered-key.b64",Encoding.UTF8.GetBytes(Convert.ToBase64String(crypto.ExportForRecovery()))}};
                foreach(var name in new[]{"Migrations","WorkspaceMigrations"})
                {
                    var directory=Path.Combine(environment.ContentRootPath,name);if(!Directory.Exists(directory))continue;
                    if((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Migration backups cannot follow linked directories.");
                    var options=new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=0};
                    foreach(var entry in Directory.EnumerateFileSystemEntries(directory,"*",options))
                    {
                        if((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Migration backups cannot follow linked files or directories.");if(Directory.Exists(entry))continue;
                        var relative=Path.GetRelativePath(environment.ContentRootPath,entry).Replace('\\','/');if(!ValidPath(relative))continue;
                        files.Add(relative,ReadBounded(entry,10*1024*1024));if(files.Count>10000 || files.Values.Sum(v=>(long)v.Length)>MaximumExpanded)throw new InvalidOperationException("Backup exceeds the supported file or expanded-size bound.");
                    }
                }
                if(files.Values.Sum(v=>(long)v.Length)>MaximumExpanded)throw new InvalidOperationException("The expanded backup exceeds its supported bound.");
                if(files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Count)throw new InvalidOperationException("Migration backup paths must be distinct across supported filesystems.");
                using var memory=new MemoryStream();using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true))
                {
                    foreach(var file in files.OrderBy(f=>f.Key,StringComparer.Ordinal)){var entry=zip.CreateEntry(file.Key,CompressionLevel.Optimal);using var stream=entry.Open();stream.Write(file.Value);}
                    var manifest=new BackupManifest(1,DateTime.UtcNow,files.Select(f=>new BackupFile(f.Key,f.Value.LongLength,Hash(f.Value))).OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray());using var metadata=zip.CreateEntry("manifest.json").Open();JsonSerializer.Serialize(metadata,manifest);
                }
                if(memory.Length>MaximumArchive)throw new InvalidOperationException("Compressed backup exceeds 64 MiB. Use a qualified external backup workflow for a larger store.");zipped=memory.ToArray();
            }
            var encrypted=Protect(zipped,passphrase);await File.WriteAllBytesAsync(PathFor(record.Id),encrypted,ct);
            await using(var db=await factory.CreateDbContextAsync(ct)){var saved=await db.ManagedBackups.SingleAsync(b=>b.Id==record.Id,ct);saved.Status="Ready";saved.Bytes=encrypted.LongLength;saved.Sha256=Hash(encrypted);await db.SaveChangesAsync(ct);return saved;}
        }
        catch{await using var db=await factory.CreateDbContextAsync(CancellationToken.None);await db.ManagedBackups.Where(b=>b.Id==record.Id).ExecuteUpdateAsync(s=>s.SetProperty(b=>b.Status,"Failed"));if(File.Exists(PathFor(record.Id)))File.Delete(PathFor(record.Id));throw;}
        finally{try{DeleteWork(Root,work);}finally{Gate.Release();}}
    }
    internal static byte[] Protect(byte[] zipped,string passphrase)
    {
        Passphrase(passphrase);var salt=RandomNumberGenerator.GetBytes(16);var nonce=RandomNumberGenerator.GetBytes(12);var key=Rfc2898DeriveBytes.Pbkdf2(passphrase,salt,600000,HashAlgorithmName.SHA256,32);var cipher=new byte[zipped.Length];var tag=new byte[16];
        try{using var aes=new AesGcm(key,16);aes.Encrypt(nonce,zipped,cipher,tag,Magic);return Magic.Concat(salt).Concat(nonce).Concat(tag).Concat(cipher).ToArray();}finally{CryptographicOperations.ZeroMemory(key);}
    }
    private static Dictionary<string,byte[]> Open(byte[] encrypted,string passphrase)
    {
        Passphrase(passphrase);var offset=Magic.Length;if(encrypted.Length<offset+44 || encrypted.Length>MaximumArchive+offset+44 || !encrypted.AsSpan(0,offset).SequenceEqual(Magic))throw new InvalidOperationException("This is not a supported bounded backup archive.");
        var key=Rfc2898DeriveBytes.Pbkdf2(passphrase,encrypted.AsSpan(offset,16),600000,HashAlgorithmName.SHA256,32);var zipped=new byte[encrypted.Length-offset-44];
        try{using var aes=new AesGcm(key,16);aes.Decrypt(encrypted.AsSpan(offset+16,12),encrypted.AsSpan(offset+44),encrypted.AsSpan(offset+28,16),zipped,Magic);}catch(CryptographicException){throw new InvalidOperationException("The backup passphrase or authentication tag is invalid.");}finally{CryptographicOperations.ZeroMemory(key);}
        using var zip=new ZipArchive(new MemoryStream(zipped),ZipArchiveMode.Read);if(zip.Entries.Count is <3 or >10001 || zip.Entries.Sum(e=>e.Length)>MaximumExpanded || zip.Entries.Any(e=>e.Length<0 || e.Length>MaximumExpanded))throw new InvalidOperationException("The archive exceeds recovery bounds.");
        var files=new Dictionary<string,byte[]>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        long expanded=0;foreach(var entry in zip.Entries){if(entry.FullName!="manifest.json" && !ValidPath(entry.FullName) || !files.TryAdd(entry.FullName,[]))throw new InvalidOperationException("The archive contains an unsupported or duplicate path.");using var stream=entry.Open();using var data=new MemoryStream();var buffer=new byte[81920];int read;while((read=stream.Read(buffer))>0){expanded+=read;if(expanded>MaximumExpanded || data.Length+read>entry.Length)throw new InvalidOperationException("An archive entry exceeded recovery bounds.");data.Write(buffer,0,read);}if(data.Length!=entry.Length)throw new InvalidOperationException("The archive entry length changed.");files[entry.FullName]=data.ToArray();}
        var manifest=JsonSerializer.Deserialize<BackupManifest>(files.GetValueOrDefault("manifest.json") ?? []) ?? throw new InvalidOperationException("The backup manifest is unavailable.");
        if(manifest.FormatVersion!=1 || manifest.Files.Length!=files.Count-1 || manifest.Files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=manifest.Files.Length || !files.ContainsKey("metadata.db") || !files.ContainsKey("recovered-key.b64"))throw new InvalidOperationException("The backup manifest is invalid.");
        foreach(var file in manifest.Files)if(!files.TryGetValue(file.Path,out var content) || content.LongLength!=file.Bytes || Hash(content)!=file.Sha256)throw new InvalidOperationException("A backup entry failed its integrity check.");
        if(Convert.FromBase64String(Encoding.UTF8.GetString(files["recovered-key.b64"])).Length!=32)throw new InvalidOperationException("The recovered encryption key is invalid.");files.Remove("manifest.json");return files;
    }
    public static RecoveryResult RestoreOffline(string archive,string destination,string passphrase)
    {
        var files=Open(ReadBounded(archive,MaximumArchive+Magic.Length+44),passphrase);var root=Path.GetFullPath(destination);
        if(Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() || File.Exists(root))throw new InvalidOperationException("Choose a new or empty recovery directory.");
        if(Directory.Exists(root) && (File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("The recovery directory cannot be a link.");Directory.CreateDirectory(root);
        foreach(var file in files){var path=BoundPath(root,file.Key.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(path)!);using(var created=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){if(file.Key!="recovered-key.b64")created.Write(file.Value);}if(file.Key=="recovered-key.b64"){RestrictKey(path);File.WriteAllBytes(path,file.Value);}}
        QuarantineRestored(root);return Check(root,files.Keys.Count(p=>p.EndsWith(".sql",StringComparison.OrdinalIgnoreCase)));
    }
    public async Task<BackupRecoveryEvidence> ExerciseAsync(Guid id,Guid actor,string passphrase,CancellationToken ct)
    {
        await Gate.WaitAsync(ct);var work=BoundPath(Root,"rehearsal-"+Guid.NewGuid().ToString("N"));
        try{await using var db=await factory.CreateDbContextAsync(ct);var backup=await db.ManagedBackups.SingleOrDefaultAsync(b=>b.Id==id && b.Status=="Ready",ct) ?? throw new InvalidOperationException("The managed backup is unavailable.");var content=ReadBounded(PathFor(id),MaximumArchive+Magic.Length+44);if(Hash(content)!=backup.Sha256)throw new InvalidOperationException("The stored encrypted backup hash changed.");var result=RestoreOffline(PathFor(id),work,passphrase);var evidence=new BackupRecoveryEvidence{BackupId=id,ActorUserId=actor,CredentialsDecrypted=result.CredentialsDecrypted,MigrationFiles=result.MigrationFiles,BackupSha256=backup.Sha256};db.BackupRecoveryEvidence.Add(evidence);await db.SaveChangesAsync(ct);return evidence;}
        finally{try{DeleteWork(Root,work);}finally{Gate.Release();}}
    }
    private static RecoveryResult Check(string root,int migrations)
    {
        var recovered=Convert.FromBase64String(File.ReadAllText(Path.Combine(root,"recovered-key.b64")));var cipher=new CryptoService(recovered);CryptographicOperations.ZeroMemory(recovered);
        using var connection=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"metadata.db"),Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());connection.Open();using(var command=connection.CreateCommand()){command.CommandText="PRAGMA integrity_check";if(command.ExecuteScalar()?.ToString()!="ok")throw new InvalidOperationException("The restored SQLite metadata failed its integrity check.");}
        using var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);var secrets=db.ConnectionProfiles.Select(p=>p.EncryptedSecret).ToArray().Concat(db.RepositoryCredentials.Select(p=>p.EncryptedSecret).ToArray()).Where(s=>s.Length>0).ToArray();foreach(var secret in secrets)cipher.Decrypt(secret);return new(secrets.Length,migrations);
    }
    private static void QuarantineRestored(string root)
    {
        using var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(new SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"metadata.db"),Pooling=false}.ToString()).Options);using var transaction=db.Database.BeginTransaction();var now=DateTime.UtcNow;
        db.Deployments.Where(d=>d.Status=="Queued" || d.Status=="Running" || d.Status=="PendingApproval" || d.Status=="Scheduled" || d.Status=="Blocked" || d.Status=="Observing" || d.Status=="AwaitingRelease").ExecuteUpdate(s=>s.SetProperty(d=>d.Status,"NeedsReconciliation"));
        db.DeploymentAttempts.Where(a=>a.State=="Running").ExecuteUpdate(s=>s.SetProperty(a=>a.State,"NeedsReconciliation").SetProperty(a=>a.FinishedAtUtc,now).SetProperty(a=>a.LeaseExpiresAtUtc,now));
        db.SchemaPollingTasks.ExecuteUpdate(s=>s.SetProperty(t=>t.Enabled,false));db.ConnectionProfiles.ExecuteUpdate(s=>s.SetProperty(p=>p.AllowBackgroundUse,false));db.RepositoryCredentials.ExecuteUpdate(s=>s.SetProperty(p=>p.AllowBackgroundUse,false));db.AutomationIdentities.ExecuteUpdate(s=>s.SetProperty(i=>i.Disabled,true));
        db.CloneJobs.Where(j=>j.ActiveDestinationKey!=null).ExecuteUpdate(s=>s.SetProperty(j=>j.Status,"Quarantined").SetProperty(j=>j.Phase,"Recovery review required").SetProperty(j=>j.ClaimNonce,(string?)null).SetProperty(j=>j.LeaseExpiresAtUtc,(DateTime?)null).SetProperty(j=>j.CleanupRequestedAtUtc,(DateTime?)null));
        db.NotificationDeliveries.Where(d=>d.Status=="Pending" || d.Status=="Delivering").ExecuteUpdate(s=>s.SetProperty(d=>d.Status,"Suppressed").SetProperty(d=>d.ClaimNonce,(string?)null));db.LegacyNotificationOutbox.Where(n=>n.Status=="Pending" || n.Status=="Delivering").ExecuteUpdate(s=>s.SetProperty(n=>n.Status,"Suppressed").SetProperty(n=>n.ClaimNonce,(string?)null));db.NotificationRecords.Where(n=>n.RoutedAtUtc==null).ExecuteUpdate(s=>s.SetProperty(n=>n.RoutedAtUtc,now));
        db.ManagedBackups.Where(b=>b.Status=="Preparing").ExecuteUpdate(s=>s.SetProperty(b=>b.Status,"Interrupted"));db.RecoveryHolds.Add(new());db.SaveChanges();transaction.Commit();
    }
    internal static void ReleaseHold(string database,string reviewFile)
    {
        var review=ReadBounded(reviewFile,4000);if(Encoding.UTF8.GetString(review).Trim().Length<20)throw new InvalidOperationException("Record the completed account, grant and database receipt review before releasing a recovery hold.");
        using var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(new SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(database),Pooling=false,Mode=SqliteOpenMode.ReadWrite}.ToString()).Options);using var transaction=db.Database.BeginTransaction();var now=DateTime.UtcNow;var hash=Hash(review);foreach(var hold in db.RecoveryHolds.Where(h=>h.ReviewedAtUtc==null)){hold.ReviewedAtUtc=now;hold.ReviewSha256=hash;}db.AuditEvents.Add(new(){Action="ReleaseOfflineRecoveryHold",ResourceType="RecoveryHold",ResourceId=hash});db.SaveChanges();transaction.Commit();
    }
    private static byte[] ReadBounded(string path,int maximum){var info=new FileInfo(path);if(info.Length>maximum)throw new InvalidOperationException("The backup input exceeds its supported size.");return File.ReadAllBytes(path);}
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void DeleteWork(string root,string work){var relative=Path.GetRelativePath(root,work);var checkedPath=BoundPath(root,relative);if(Directory.Exists(checkedPath))Directory.Delete(checkedPath,true);}
    private static void RestrictKey(string path)
    {
        if(OperatingSystem.IsWindows()){using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User ?? throw new InvalidOperationException("A key recovery file requires an operating-system identity.");var security=new System.Security.AccessControl.FileSecurity();security.SetAccessRuleProtection(true,false);security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid,System.Security.AccessControl.FileSystemRights.FullControl,System.Security.AccessControl.AccessControlType.Allow));new FileInfo(path).SetAccessControl(security);}
        else File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    }
}
