namespace SqlDeploy.Api.Services;

public static class MaintenanceCli
{
    public static int Run(string[] args)
    {
        try{
            if(args is ["release-hold",var database,var reviewFile]){ManagedBackupService.ReleaseHold(database,reviewFile);Console.WriteLine("Recovery hold released. Background grants and jobs remain disabled until explicitly reviewed and enabled.");return 0;}
            if(args is not ["restore",var archive,var destination]){Console.Error.WriteLine("Usage: maintenance restore <archive.sdbak> <new-or-empty-directory>, or maintenance release-hold <metadata.db> <completed-review.txt>. Supply SQLDEPLOY_BACKUP_PASSPHRASE through the process environment for restore.");return 2;}
            var passphrase=Environment.GetEnvironmentVariable("SQLDEPLOY_BACKUP_PASSPHRASE") ?? throw new InvalidOperationException("A recovery passphrase is required.");var result=ManagedBackupService.RestoreOffline(archive,destination,passphrase);Console.WriteLine($"Restored application metadata and {result.MigrationFiles} migration files; verified decryption of {result.CredentialsDecrypted} stored credentials. The protected recovery key file is recovered-key.b64 inside the recovery directory. Startup is held until an offline identity, grant and database receipt review is recorded with maintenance release-hold.");return 0;}
        catch(Exception ex){Console.Error.WriteLine($"Offline recovery failed ({ex.GetType().Name}). Check the archive, passphrase, empty destination and file permissions.");return 1;}
    }
}
