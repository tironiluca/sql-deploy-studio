using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class IdempotencyConflictException():Exception("Idempotency-Key was already used with different request inputs.");
public sealed class IdempotencyKeyException(string message):Exception(message);
public sealed class ApiIdempotency
{
    private readonly AppDbContext db;
    private readonly ApiSubmission? submission;
    public Guid? ReplayId {get;private set;}
    private ApiIdempotency(AppDbContext db,ApiSubmission? submission){this.db=db;this.submission=submission;}
    public static async Task<ApiIdempotency> BeginAsync(AppDbContext db,HttpContext? http,string operation,object request)
    {
        if(http is null || !http.Request.Headers.TryGetValue("Idempotency-Key",out var header))return new(db,null);
        var key=header.ToString();
        if(header.Count!=1 || !Regex.IsMatch(key,"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}\\z") || db.ActorUserId is null || db.ActiveWorkspace is null)throw new IdempotencyKeyException("Use one Idempotency-Key of 1–128 ASCII letters, digits, '.', ':', '_' or '-' in an authenticated workspace.");
        var element=JsonSerializer.SerializeToElement(new{request,profiles=db.SelectedProfiles});
        using var buffer=new MemoryStream();using(var writer=new Utf8JsonWriter(buffer)){Canonical(writer,element);}
        var hash=ReleaseService.Hash(Encoding.UTF8.GetString(buffer.ToArray()));
        var row=new ApiSubmission{ActorUserId=db.ActorUserId.Value,Operation=operation,Key=key,RequestSha256=hash};
        var result=new ApiIdempotency(db,row);var existing=await db.ApiSubmissions.AsNoTracking().SingleOrDefaultAsync(s=>s.Operation==operation && s.Key==key);
        if(existing is not null){if(existing.RequestSha256!=hash)throw new IdempotencyConflictException();result.ReplayId=existing.ResourceId;http.Response.Headers["Idempotency-Replayed"]="true";}
        return result;
    }
    public async Task<Guid> CommitAsync(Guid resourceId)
    {
        if(submission is not null){submission.ResourceId=resourceId;db.ApiSubmissions.Add(submission);}
        try {await db.SaveChangesAsync();return resourceId;}
        catch(DbUpdateException ex) when(submission is not null && ex.InnerException is Microsoft.Data.Sqlite.SqliteException{SqliteErrorCode:19}) {
            db.ChangeTracker.Clear();
            var existing=await db.ApiSubmissions.AsNoTracking().SingleOrDefaultAsync(s=>s.Operation==submission.Operation && s.Key==submission.Key);
            if(existing is null)throw;
            if(existing.RequestSha256!=submission.RequestSha256)throw new IdempotencyConflictException();
            ReplayId=existing.ResourceId;return existing.ResourceId;
        }
    }
    private static void Canonical(Utf8JsonWriter writer,JsonElement value) {
        if(value.ValueKind==JsonValueKind.Object){writer.WriteStartObject();foreach(var property in value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)){writer.WritePropertyName(property.Name);Canonical(writer,property.Value);}writer.WriteEndObject();}
        else if(value.ValueKind==JsonValueKind.Array){writer.WriteStartArray();foreach(var item in value.EnumerateArray())Canonical(writer,item);writer.WriteEndArray();}
        else value.WriteTo(writer);
    }
}
